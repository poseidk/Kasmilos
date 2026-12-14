using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Kasmilos.Shared;

/// <summary>
/// Хранит <see cref="LimiterState"/> в защищенном (DPAPI LocalMachine) файле.
/// Нечитаемое состояние трактуется по принципу fail-closed: лимит считается исчерпанным.
/// Живет в Shared, чтобы UiAgent мог напрямую читать/изменять state.bin в оффлайн-режиме,
/// когда CoreService остановлен.
/// </summary>
public sealed class StateStore(ILogger<StateStore> logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    private readonly object _gate = new();

    public string StatePath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Kasmilos",
        "state.bin");

    public LimiterState Load()
    {
        lock (_gate)
        {
            if (!File.Exists(StatePath))
            {
                logger.LogInformation("State file {Path} not found, creating fresh state", StatePath);
                return new LimiterState { CurrentGameDay = LimiterState.GetGameDay(DateTime.Now) };
            }

            try
            {
                var protectedBytes = File.ReadAllBytes(StatePath);
                var plainBytes = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.LocalMachine);
                var state = JsonSerializer.Deserialize<LimiterState>(plainBytes, JsonOptions)
                            ?? throw new JsonException("State payload is empty");

                // Обратная совместимость со старыми state.bin без новых полей.
                state.BlockedPeriods ??= [];
                state.RecurringRules ??= [];

                // Десериализатор создает словарь с компаратором по умолчанию - возвращаем регистронезависимость.
                state.TodayGameUsageSeconds = new Dictionary<string, int>(
                    state.TodayGameUsageSeconds ?? [], StringComparer.OrdinalIgnoreCase);

                logger.LogInformation(
                    "State loaded: limit={Limit}min, played={Played}s, gameDay={GameDay}, blockedPeriods={Blocked}",
                    state.DailyLimitMinutes, state.PlayedSecondsToday, state.CurrentGameDay, state.BlockedPeriods.Count);

                return state;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or CryptographicException or JsonException or NotSupportedException)
            {
                logger.LogCritical(ex, "State file {Path} is corrupted or unreadable, failing closed", StatePath);

                var failClosed = new LimiterState { CurrentGameDay = LimiterState.GetGameDay(DateTime.Now) };
                failClosed.PlayedSecondsToday = failClosed.DailyLimitMinutes * 60;
                failClosed.GraceRemainingSeconds = 0;
                return failClosed;
            }
        }
    }

    /// <summary>Сохраняет состояние; false означает, что изменения не записаны на диск.</summary>
    public bool Save(LimiterState state)
    {
        lock (_gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(StatePath)!);

                var plainBytes = JsonSerializer.SerializeToUtf8Bytes(state, JsonOptions);
                var protectedBytes = ProtectedData.Protect(plainBytes, null, DataProtectionScope.LocalMachine);

                var tempPath = StatePath + ".tmp";
                File.WriteAllBytes(tempPath, protectedBytes);
                File.Move(tempPath, StatePath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to save state to {Path}", StatePath);
                return false;
            }
        }
    }
}
