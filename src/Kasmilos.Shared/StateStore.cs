using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kasmilos.Shared;

/// <summary>
/// Persists <see cref="LimiterState"/> in a DPAPI (LocalMachine) protected file.
/// An unreadable state fails closed: the limit is treated as exhausted.
/// Key fields are also mirrored to the protected registry shadow anchor so deleting
/// or rolling back state.bin cannot reset play time.
/// Lives in Shared so UiAgent can read and edit state.bin offline while CoreService is stopped.
/// </summary>
public sealed class StateStore(ILogger<StateStore> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    private readonly object _gate = new();
    private readonly StateAnchor _anchor = new(logger);

    public string StatePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Kasmilos",
        "state.bin");

    public LimiterState Load()
    {
        lock (_gate)
        {
            var anchorStatus = _anchor.TryRead(out var anchor);
            var hasValidAnchor = anchorStatus == StateAnchorReadStatus.Valid && anchor is not null;

            if (!File.Exists(StatePath))
            {
                if (hasValidAnchor)
                {
                    logger.LogWarning(
                        "State file {Path} not found; restoring anchor values (gameDay={GameDay}, played={Played}s)",
                        StatePath, anchor!.CurrentGameDay, anchor.PlayedSecondsToday);
                    return CreateFromAnchor(anchor);
                }

                if (anchorStatus == StateAnchorReadStatus.Invalid)
                {
                    logger.LogCritical("State file {Path} is missing and state anchor is corrupted, failing closed",
                        StatePath);
                    return CreateFailClosedState();
                }

                logger.LogInformation("State file {Path} not found, creating fresh state", StatePath);
                return new LimiterState { CurrentGameDay = LimiterState.GetGameDay(DateTime.Now) };
            }

            try
            {
                var protectedBytes = File.ReadAllBytes(StatePath);
                var plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.LocalMachine);
                var state = JsonSerializer.Deserialize<LimiterState>(plainBytes, JsonOptions)
                            ?? throw new JsonException("State payload is empty");

                // Backwards compatibility with older state.bin files missing new fields.
                NormalizeState(state);

                if (hasValidAnchor)
                {
                    ApplyAnchorIfRolledBack(state, anchor!);
                }
                else if (anchorStatus == StateAnchorReadStatus.Invalid)
                {
                    // A corrupted anchor does not overwrite a valid state.bin and is not
                    // trusted as a recovery source either.
                    logger.LogWarning("State anchor is invalid; keeping state.bin as source of truth");
                }

                logger.LogInformation(
                    "State loaded: limit={Limit}min, played={Played}s, gameDay={GameDay}, blockedPeriods={Blocked}, mode={Mode}",
                    state.DailyLimitMinutes, state.PlayedSecondsToday, state.CurrentGameDay,
                    state.BlockedPeriods.Count, state.ProtectionMode);

                return state;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or CryptographicException or JsonException or NotSupportedException)
            {
                if (hasValidAnchor)
                {
                    logger.LogWarning(
                        ex,
                        "State file {Path} is corrupted or unreadable; restoring anchor values (gameDay={GameDay}, played={Played}s)",
                        StatePath, anchor!.CurrentGameDay, anchor.PlayedSecondsToday);
                    return CreateFromAnchor(anchor);
                }

                logger.LogCritical(ex, "State file {Path} is corrupted or unreadable, failing closed", StatePath);
                return CreateFailClosedState();
            }
        }
    }

    /// <summary>Saves the state; false means the changes did not reach disk.</summary>
    public bool Save(LimiterState state)
    {
        lock (_gate)
        {
            var saved = false;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);

                var plainBytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
                var protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.LocalMachine);

                var tempPath = StatePath + ".tmp";
                File.WriteAllBytes(tempPath, protectedBytes);
                File.Move(tempPath, StatePath, overwrite: true);
                saved = true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to save state to {Path}", StatePath);
            }

            if (saved)
            {
                _anchor.Save(state);
            }

            return saved;
        }
    }

    private LimiterState CreateFromAnchor(StateAnchorData anchor)
    {
        var state = new LimiterState
        {
            CurrentGameDay = anchor.CurrentGameDay,
            PlayedSecondsToday = Math.Max(0, anchor.PlayedSecondsToday),
            LastVerifiedUtc = anchor.LastVerifiedUtc
        };

        NormalizeState(state);

        // If the restored data already exhausts the limit, do not grant extra grace.
        if (state.PlayedSecondsToday >= state.DailyLimitMinutes * 60.0)
        {
            state.GraceRemainingSeconds = 0;
        }

        return state;
    }

    private static LimiterState CreateFailClosedState()
    {
        var failClosed = new LimiterState { CurrentGameDay = LimiterState.GetGameDay(DateTime.Now) };
        failClosed.PlayedSecondsToday = failClosed.DailyLimitMinutes * 60;
        failClosed.GraceRemainingSeconds = 0;
        return failClosed;
    }

    private void ApplyAnchorIfRolledBack(LimiterState state, StateAnchorData anchor)
    {
        var rolledBack = false;

        if (state.CurrentGameDay < anchor.CurrentGameDay)
        {
            rolledBack = true;
            state.CurrentGameDay = anchor.CurrentGameDay;
            state.PlayedSecondsToday = Math.Max(0, anchor.PlayedSecondsToday);
        }
        else if (state.CurrentGameDay == anchor.CurrentGameDay)
        {
            if (state.PlayedSecondsToday < anchor.PlayedSecondsToday)
            {
                rolledBack = true;
                state.PlayedSecondsToday = Math.Max(0, anchor.PlayedSecondsToday);
            }
        }

        if (state.LastVerifiedUtc < anchor.LastVerifiedUtc)
        {
            rolledBack = true;
            state.LastVerifiedUtc = anchor.LastVerifiedUtc;
        }

        if (!rolledBack)
        {
            return;
        }

        logger.LogWarning(
            "Detected state rollback against registry anchor; restored gameDay={GameDay}, played={Played}s, lastVerified={LastVerified:O}",
            state.CurrentGameDay, state.PlayedSecondsToday, state.LastVerifiedUtc);
        NormalizeState(state);
        if (state.PlayedSecondsToday >= state.DailyLimitMinutes * 60.0)
        {
            state.GraceRemainingSeconds = 0;
        }
    }

    private static void NormalizeState(LimiterState state)
    {
        state.BlockedPeriods ??= [];
        state.RecurringRules ??= [];
        state.CustomGameRoots ??= [];
        state.PendingFolderRemovals ??= [];
        state.KnownGameExecutables ??= [];

        // The deserializer builds the dictionary with the default comparer; restore case-insensitivity.
        state.TodayGameUsageSeconds = new Dictionary<string, int>(
            state.TodayGameUsageSeconds ?? [], StringComparer.OrdinalIgnoreCase);

        state.BlockGraceRemainingSeconds = double.IsFinite(state.BlockGraceRemainingSeconds)
            ? Math.Clamp(state.BlockGraceRemainingSeconds, 0, LimiterConstants.BlockGraceSeconds)
            : 0;

        state.NormalizePolicy();
    }
}
