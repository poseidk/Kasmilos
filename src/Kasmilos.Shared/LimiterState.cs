namespace Kasmilos.Shared;

/// <summary>Block kind: determines whether and how late it can be cancelled.</summary>
public enum BlockKind
{
    /// <summary>Tomorrow block (07:00–07:00): cancellable no later than 6 hours before the start.</summary>
    Tomorrow,

    /// <summary>Arbitrary date/interval: cancellable no later than 24 hours before the start.</summary>
    CustomDate,

    /// <summary>Instant block: cannot be cancelled before it expires.</summary>
    Instant
}

/// <summary>A single block period: games are forbidden in [<see cref="StartUtc"/>, <see cref="EndUtc"/>).</summary>
public sealed record BlockedPeriod(
    Guid Id,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string Label,
    BlockKind Kind = BlockKind.CustomDate);

/// <summary>Deferred removal of a custom game folder, taking effect at <see cref="ApplyAtUtc"/>.</summary>
public sealed record PendingFolderRemoval(string Path, DateTimeOffset ApplyAtUtc);

public sealed class LimiterState
{
    public int DailyLimitMinutes { get; set; } = LimiterConstants.DefaultDailyLimitMinutes;

    // Protection mode and configurable friction timers (in hours).
    // Defaults to Soft; an explicitly persisted Hard is kept as-is.
    public ProtectionMode ProtectionMode { get; set; } = ProtectionMode.Soft;
    public int LimitIncreaseDelayHours { get; set; } = LimiterConstants.IncreaseDelayHours;
    public int ScheduleWeakeningDelayHours { get; set; } = LimiterConstants.RecurringWeakeningDelayHours;
    public int BlockCancelCutoffHours { get; set; } = LimiterConstants.CustomDateCancelCutoffHours;

    // Soft-mode settings. In Hard the reset hour is fixed and the unlock timer is disabled.
    public int ResetHourLocal { get; set; } = LimiterConstants.ResetHourLocal;
    public int SoftUnlockDelayHours { get; set; } = LimiterConstants.DefaultSoftUnlockDelayHours;
    public int GracePeriodMinutes { get; set; } = LimiterConstants.DefaultGracePeriodMinutes;

    public int? PendingLimitMinutes { get; set; }
    public DateTimeOffset? PendingLimitApplyAtUtc { get; set; }

    public List<BlockedPeriod> BlockedPeriods { get; set; } = [];

    // Recurring schedule rules (day-of-week mask + interval in local time).
    public List<RecurringBlockRule> RecurringRules { get; set; } = [];

    // User's custom game folders (normalized full paths) and their deferred removals.
    public List<string> CustomGameRoots { get; set; } = [];
    public List<PendingFolderRemoval> PendingFolderRemovals { get; set; } = [];

    public DateTimeOffset? MaintenanceUnlockAtUtc { get; set; }

    // A game day starts at 07:00 of the given date and runs until 07:00 the next day.
    public DateOnly CurrentGameDay { get; set; }
    public double PlayedSecondsToday { get; set; }

    // Seconds played per game for the current game day.
    // Key is the .exe name without path and extension; the dictionary is case-insensitive
    // but preserves the original spelling.
    public Dictionary<string, int> TodayGameUsageSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public double GraceRemainingSeconds { get; set; } = LimiterConstants.GracePeriodSeconds;

    // Remaining 5-minute block grace for games already running when a block starts.
    // A missing field in an old state.bin reads as 0 (fail-closed).
    public double BlockGraceRemainingSeconds { get; set; }

    // Flags so alerts are not repeated after a restart.
    public bool Warned60Min { get; set; }
    public bool Warned15Min { get; set; }
    public bool Warned5Min { get; set; }
    public bool Warned1Min { get; set; }

    // Normalized full .exe paths of every game GameDetector has ever seen.
    // Needed for targeted IFEO blocking so unrelated .exe files in game folders are left alone.
    public List<string> KnownGameExecutables { get; set; } = [];

    // Anchor of the last verified UTC time (guards against clock rollback).
    public DateTimeOffset LastVerifiedUtc { get; set; }

    // Time of the last update check (for the UI's 3-day auto-check interval).
    public DateTimeOffset? LastUpdateCheckUtc { get; set; }

    public int GetEffectiveGracePeriodSeconds() =>
        LimiterConstants.GetGracePeriodSeconds(ProtectionMode, GracePeriodMinutes);

    public static DateOnly GetGameDay(DateTime localTime) =>
        GetGameDay(localTime, LimiterConstants.ResetHourLocal);

    public static DateOnly GetGameDay(DateTime localTime, int resetHourLocal)
    {
        var resetHour = Math.Clamp(resetHourLocal, 0, 23);
        return localTime.Hour < resetHour
            ? DateOnly.FromDateTime(localTime.AddDays(-1))
            : DateOnly.FromDateTime(localTime);
    }

    /// <summary>
    /// Clamps policy fields to valid ranges, including after deserializing an old
    /// state.bin or a manual file edit.
    /// </summary>
    public void NormalizePolicy()
    {
        if (!Enum.IsDefined(ProtectionMode))
        {
            ProtectionMode = ProtectionMode.Soft;
        }

        DailyLimitMinutes = Math.Clamp(
            DailyLimitMinutes, LimiterConstants.MinDailyLimitMinutes, LimiterConstants.MaxDailyLimitMinutes);
        ResetHourLocal = Math.Clamp(ResetHourLocal, 0, 23);
        SoftUnlockDelayHours = Math.Clamp(SoftUnlockDelayHours, 0, LimiterConstants.MaxFrictionHours);
        GracePeriodMinutes = Math.Clamp(
            GracePeriodMinutes, LimiterConstants.MinGracePeriodMinutes, LimiterConstants.MaxGracePeriodMinutes);
        if (ProtectionMode == ProtectionMode.Hard)
        {
            GracePeriodMinutes = LimiterConstants.DefaultGracePeriodMinutes;
        }

        var minHours = ProtectionMode == ProtectionMode.Hard
            ? LimiterConstants.MinFrictionHoursHard
            : LimiterConstants.MinFrictionHoursSoft;

        LimitIncreaseDelayHours = Math.Clamp(LimitIncreaseDelayHours, minHours, LimiterConstants.MaxFrictionHours);
        ScheduleWeakeningDelayHours = Math.Clamp(
            ScheduleWeakeningDelayHours, minHours, LimiterConstants.MaxFrictionHours);
        BlockCancelCutoffHours = Math.Clamp(BlockCancelCutoffHours, minHours, LimiterConstants.MaxFrictionHours);
    }

    /// <summary>
    /// Accumulates seconds for a game in the current day, preserving the existing
    /// spelling of a known name.
    /// </summary>
    public static void AddGameUsageSeconds(Dictionary<string, int> usage, string? gameName, double seconds)
    {
        if (string.IsNullOrWhiteSpace(gameName) || double.IsNaN(seconds) || seconds <= 0)
        {
            return;
        }

        // Manual lookup: the deserializer may have created the dictionary with a different comparer.
        foreach (var key in usage.Keys)
        {
            if (string.Equals(key, gameName, StringComparison.OrdinalIgnoreCase))
            {
                usage[key] = (int)Math.Round(usage[key] + seconds);
                return;
            }
        }

        usage[gameName] = (int)Math.Round(seconds);
    }
}