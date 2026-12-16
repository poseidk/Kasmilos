using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kasmilos.Shared;

/// <summary>
/// UiAgent ↔ CoreService protocol over the named pipe.
/// Format is NDJSON: exactly one JSON object per line, UTF-8.
/// </summary>
public static class PipeMessageTypes
{
    // UiAgent -> CoreService
    public const string Heartbeat = "Heartbeat";
    public const string SetDailyLimit = "SetDailyLimit";
    public const string BlockPeriod = "BlockPeriod";
    public const string UnblockPeriod = "UnblockPeriod";
    public const string AddGameFolder = "AddGameFolder";
    public const string RemoveGameFolder = "RemoveGameFolder";
    public const string RequestMaintenance = "RequestMaintenance";
    public const string CancelMaintenance = "CancelMaintenance";

    // Recurring schedule rules
    public const string AddRecurringRule = "AddRecurringRule";
    public const string UpdateRecurringRule = "UpdateRecurringRule";
    public const string ToggleRecurringRule = "ToggleRecurringRule";
    public const string DeleteRecurringRule = "DeleteRecurringRule";
    public const string CancelRecurringRulePending = "CancelRecurringRulePending";

    public const string GetSnapshot = "GetSnapshot";
    public const string UpdateProtectionPolicy = "UpdateProtectionPolicy";
    public const string CancelPendingLimit = "CancelPendingLimit";

    // Emergency unlock via the long captcha
    public const string RequestEmergencyChallenge = "RequestEmergencyChallenge";
    public const string SubmitEmergencyChallenge = "SubmitEmergencyChallenge";

    // Update system
    public const string CheckUpdates = "CheckUpdates";
    public const string StartUpdate = "StartUpdate";
    public const string GetUpdateState = "GetUpdateState";

    // Immediate service stop and protection removal. Always present in the DTO,
    // but CoreService handles it strictly under #if DEBUG.
    public const string DevForceStopServices = "DevForceStopServices";

    // One-shot message from a process spawned by the IFEO interceptor
    public const string BlockedLaunchAttempt = "BlockedLaunchAttempt";

    // CoreService -> UiAgent
    public const string StatusSnapshot = "StatusSnapshot";
    public const string AlertEvent = "AlertEvent";
    public const string SoftClosePids = "SoftClosePids";
    public const string MinimizePids = "MinimizePids";
    public const string ShutdownAgent = "ShutdownAgent";
    public const string EmergencyChallengeIssued = "EmergencyChallengeIssued";
    public const string EmergencyUnlockResult = "EmergencyUnlockResult";
    public const string UpdateState = "UpdateState";

    // Human-readable reason for a rejected command (e.g. the block can no longer be cancelled).
    public const string CommandError = "CommandError";
}

/// <summary>
/// Texts CoreService returns for emergency unlock attempts.
/// Kept in Shared so UiAgent can distinguish outcomes without parsing strings locally.
/// </summary>
public static class EmergencyChallengeMessages
{
    public const string Accepted = "Случайный текст принят. Защита снимается, службы останавливаются.";
    public const string TooFast = "Слишком быстрый ввод. Подождите несколько секунд и подтвердите снова.";
    public const string TextMismatch = "Текст не совпадает. Запросите новую фразу.";
    public const string ChallengeUnknown = "Задача не найдена или устарела. Запросите новую фразу.";
    public const string ChallengeExpired = "Срок действия фразы истек. Запросите новую фразу.";
}

public static class AlertKinds
{
    public const string GameStarted = "GameStarted";
    public const string Warn60 = "Warn60";
    public const string Warn15 = "Warn15";
    public const string Warn5 = "Warn5";
    public const string Warn1Min = "Warn1Min";
    public const string PeriodBlocked = "PeriodBlocked";
    public const string LimitReached = "LimitReached";
}

public static class PipeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };
}

/// <summary>
/// Play time for one game in the current game day.
/// <see cref="Name"/> is the .exe name without path or extension, matching the active game in the snapshot.
/// </summary>
public sealed record GameUsageEntry(string Name, int Seconds);

/// <summary>
/// Message from UiAgent to CoreService. Populated fields depend on <see cref="Type"/>.
/// </summary>
public sealed class ClientMessage
{
    public string Type { get; set; } = PipeMessageTypes.GetSnapshot;

    // Heartbeat
    public bool IsAfk { get; set; }
    public int IdleSeconds { get; set; }

    // SetDailyLimit
    public int? Minutes { get; set; }

    // BlockPeriod / UnblockPeriod
    public DateTimeOffset? StartUtc { get; set; }
    public DateTimeOffset? EndUtc { get; set; }
    public string? Label { get; set; }
    public BlockKind Kind { get; set; }
    public Guid? PeriodId { get; set; }

    // AddGameFolder / RemoveGameFolder
    public string? Path { get; set; }

    // AddRecurringRule / UpdateRecurringRule / ToggleRecurringRule / DeleteRecurringRule / CancelRecurringRulePending
    public string? RuleId { get; set; }
    public int? DaysMask { get; set; }
    public int? StartMinuteOfDay { get; set; }
    public int? EndMinuteOfDay { get; set; }
    public bool? Enabled { get; set; }

    // BlockedLaunchAttempt
    public string? ExecutablePath { get; set; }

    // SubmitEmergencyChallenge
    public Guid? ChallengeId { get; set; }
    public string? Answer { get; set; }

    // UpdateProtectionPolicy (null = keep current value)
    public ProtectionMode? ProtectionMode { get; set; }
    public int? LimitIncreaseDelayHours { get; set; }
    public int? ScheduleWeakeningDelayHours { get; set; }
    public int? BlockCancelCutoffHours { get; set; }
    public int? ResetHourLocal { get; set; }
    public int? SoftUnlockDelayHours { get; set; }
    public int? GracePeriodMinutes { get; set; }

    // CheckUpdates: true forces a manual check bypassing the 3-day interval.
    public bool? Manual { get; set; }
}

/// <summary>
/// Message from CoreService to UiAgent. Populated fields depend on <see cref="Type"/>.
/// </summary>
public sealed class ServerMessage
{
    public string Type { get; set; } = PipeMessageTypes.StatusSnapshot;

    // StatusSnapshot
    public int DailyLimitMinutes { get; set; }
    public double PlayedSecondsToday { get; set; }
    public double RemainingSeconds { get; set; }
    public double GraceRemainingSeconds { get; set; }

    // Grace period of an active block (5 minutes for games already running).
    // Defaults of 0/false keep compatibility with JSON from the previous service version.
    public double BlockGraceRemainingSeconds { get; set; }
    public bool IsBlockGraceActive { get; set; }

    public bool IsCurrentlyBlocked { get; set; }
    public DateTimeOffset? CurrentBlockEndsAtUtc { get; set; }
    public DateOnly CurrentGameDay { get; set; }
    public bool IsNtpVerified { get; set; }
    public bool IsAfk { get; set; }
    public List<string> ActiveGames { get; set; } = [];

    // Protection policy. Initializers keep compatibility with an older Core.
    public ProtectionMode ProtectionMode { get; set; } = ProtectionMode.Soft;
    public int LimitIncreaseDelayHours { get; set; } = LimiterConstants.IncreaseDelayHours;
    public int ScheduleWeakeningDelayHours { get; set; } = LimiterConstants.RecurringWeakeningDelayHours;
    public int BlockCancelCutoffHours { get; set; } = LimiterConstants.CustomDateCancelCutoffHours;
    public int ResetHourLocal { get; set; } = LimiterConstants.ResetHourLocal;
    public int SoftUnlockDelayHours { get; set; } = LimiterConstants.DefaultSoftUnlockDelayHours;
    public int GracePeriodMinutes { get; set; } = LimiterConstants.DefaultGracePeriodMinutes;

    // Primary game session: the first game launched and the time since it was detected.
    // Defaults (null/0) keep compatibility with JSON from the previous service version.
    public string? PrimaryActiveGame { get; set; }
    public int ActiveSessionSeconds { get; set; }

    // Per-game summary for the current day: only games with non-zero time, sorted by
    // seconds descending, then by name. An empty list keeps compatibility with an older Core.
    public List<GameUsageEntry> TodayGameUsage { get; set; } = [];

    public int? PendingLimitMinutes { get; set; }
    public DateTimeOffset? PendingLimitApplyAtUtc { get; set; }
    public List<BlockedPeriod> BlockedPeriods { get; set; } = [];
    public List<RecurringBlockRule> RecurringRules { get; set; } = [];
    public List<string> BuiltInGameRoots { get; set; } = [];
    public List<string> CustomGameRoots { get; set; } = [];
    public List<PendingFolderRemoval> PendingFolderRemovals { get; set; } = [];
    public DateTimeOffset? MaintenanceUnlockAtUtc { get; set; }

    // AlertEvent
    public string? Kind { get; set; }
    public string? GameName { get; set; }
    public DateTimeOffset? BlockEndsAtUtc { get; set; }

    // SoftClosePids / MinimizePids
    public List<int> Pids { get; set; } = [];

    // EmergencyChallengeIssued
    public Guid ChallengeId { get; set; }
    public string? ChallengeText { get; set; }
    public int MinTypingSeconds { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }

    // EmergencyUnlockResult
    public bool Success { get; set; }
    public string? Message { get; set; }

    // UpdateState / StatusSnapshot
    public UpdateStateSnapshot? Update { get; set; }
}
