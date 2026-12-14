using System.Text.Json;
using System.Text.Json.Serialization;

namespace Kasmilos.Shared;

/// <summary>
/// Протокол обмена UiAgent ↔ CoreService по именованному каналу.
/// Формат — NDJSON: ровно один JSON-объект на строку, кодировка UTF-8.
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

    // Регулярные правила расписания
    public const string AddRecurringRule = "AddRecurringRule";
    public const string UpdateRecurringRule = "UpdateRecurringRule";
    public const string ToggleRecurringRule = "ToggleRecurringRule";
    public const string DeleteRecurringRule = "DeleteRecurringRule";
    public const string CancelRecurringRulePending = "CancelRecurringRulePending";

    public const string GetSnapshot = "GetSnapshot";

    // Экстренная разблокировка через длинную капчу
    public const string RequestEmergencyChallenge = "RequestEmergencyChallenge";
    public const string SubmitEmergencyChallenge = "SubmitEmergencyChallenge";

    // Мгновенная остановка служб и снятие защиты. Присутствует в DTO всегда,
    // но обрабатывается CoreService строго под #if DEV_KILLSWITCH.
    public const string DevForceStopServices = "DevForceStopServices";

    // Одноразовое сообщение от процесса, запущенного через IFEO-перехватчик
    public const string BlockedLaunchAttempt = "BlockedLaunchAttempt";

    // CoreService -> UiAgent
    public const string StatusSnapshot = "StatusSnapshot";
    public const string AlertEvent = "AlertEvent";
    public const string SoftClosePids = "SoftClosePids";
    public const string MinimizePids = "MinimizePids";
    public const string ShutdownAgent = "ShutdownAgent";
    public const string EmergencyChallengeIssued = "EmergencyChallengeIssued";
    public const string EmergencyUnlockResult = "EmergencyUnlockResult";

    // Понятная причина отклоненной команды (например, отмена блокировки уже запрещена по времени).
    public const string CommandError = "CommandError";
}

/// <summary>
/// Тексты, которыми CoreService отвечает на попытку экстренной разблокировки.
/// Вынесены в Shared, чтобы UiAgent мог различать исходы без разбора строк на месте.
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
/// Сыгранное время по одной игре за текущие игровые сутки.
/// <see cref="Name"/> — имя .exe без пути и расширения, в том же виде, что и активная игра в снимке.
/// </summary>
public sealed record GameUsageEntry(string Name, int Seconds);

/// <summary>
/// Сообщение от UiAgent к CoreService. Поля заполняются в зависимости от <see cref="Type"/>.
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
}

/// <summary>
/// Сообщение от CoreService к UiAgent. Поля заполняются в зависимости от <see cref="Type"/>.
/// </summary>
public sealed class ServerMessage
{
    public string Type { get; set; } = PipeMessageTypes.StatusSnapshot;

    // StatusSnapshot
    public int DailyLimitMinutes { get; set; }
    public double PlayedSecondsToday { get; set; }
    public double RemainingSeconds { get; set; }
    public double GraceRemainingSeconds { get; set; }
    public bool IsCurrentlyBlocked { get; set; }
    public DateTimeOffset? CurrentBlockEndsAtUtc { get; set; }
    public DateOnly CurrentGameDay { get; set; }
    public bool IsNtpVerified { get; set; }
    public bool IsAfk { get; set; }
    public List<string> ActiveGames { get; set; } = [];

    // Основной игровой сеанс: первая запущенная игра и время с момента ее обнаружения.
    // Дефолты (null/0) сохраняют совместимость с JSON от службы предыдущей версии.
    public string? PrimaryActiveGame { get; set; }
    public int ActiveSessionSeconds { get; set; }

    // Пассивная сводка по играм за текущие сутки: только игры с ненулевым временем,
    // по убыванию секунд, затем по имени. Пустой список сохраняет совместимость со старым Core.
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
}
