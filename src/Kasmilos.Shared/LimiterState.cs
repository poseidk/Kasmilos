namespace Kasmilos.Shared;

/// <summary>Тип блокировки: определяет, можно ли её отменить и за какой срок.</summary>
public enum BlockKind
{
    /// <summary>Блокировка на завтра (07:00–07:00): отмена не позднее чем за 6 часов до начала.</summary>
    Tomorrow,

    /// <summary>Произвольная дата/интервал: отмена не позднее чем за 24 часа до начала.</summary>
    CustomDate,

    /// <summary>Мгновенная блокировка: отменить до истечения нельзя.</summary>
    Instant
}

/// <summary>Точечный период блокировки: игры запрещены в интервале [<see cref="StartUtc"/>, <see cref="EndUtc"/>).</summary>
public sealed record BlockedPeriod(
    Guid Id,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string Label,
    BlockKind Kind = BlockKind.CustomDate);

/// <summary>Отложенное снятие кастомной игровой папки (вступает в силу в <see cref="ApplyAtUtc"/>).</summary>
public sealed record PendingFolderRemoval(string Path, DateTimeOffset ApplyAtUtc);

public sealed class LimiterState
{
    public int DailyLimitMinutes { get; set; } = LimiterConstants.DefaultDailyLimitMinutes;

    public int? PendingLimitMinutes { get; set; }
    public DateTimeOffset? PendingLimitApplyAtUtc { get; set; }

    public List<BlockedPeriod> BlockedPeriods { get; set; } = [];

    // Регулярные правила расписания (битовая маска дней + интервал в локальном времени).
    public List<RecurringBlockRule> RecurringRules { get; set; } = [];

    // Кастомные игровые папки пользователя (нормализованные полные пути) и их отложенное снятие.
    public List<string> CustomGameRoots { get; set; } = [];
    public List<PendingFolderRemoval> PendingFolderRemovals { get; set; } = [];

    public DateTimeOffset? MaintenanceUnlockAtUtc { get; set; }

    // Игровые сутки начинаются в 07:00 указанной даты и идут до 07:00 следующего дня
    public DateOnly CurrentGameDay { get; set; }
    public double PlayedSecondsToday { get; set; }

    // Сыгранные секунды по играм за текущие игровые сутки.
    // Ключ - имя .exe без пути и расширения; словарь нечувствителен к регистру, но хранит исходное написание.
    public Dictionary<string, int> TodayGameUsageSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public double GraceRemainingSeconds { get; set; } = LimiterConstants.GracePeriodSeconds;

    // Флаги, чтобы оповещения не дублировались при перезапуске
    public bool Warned60Min { get; set; }
    public bool Warned15Min { get; set; }
    public bool Warned5Min { get; set; }
    public bool Warned1Min { get; set; }

    // Нормализованные полные пути .exe всех игр, которые когда-либо детектил GameDetector.
    // Нужны для точечной IFEO-блокировки, чтобы не трогать посторонние .exe в папках игр.
    public List<string> KnownGameExecutables { get; set; } = [];

    // Якорь последнего подтвержденного UTC-времени (защита от перевода часов назад)
    public DateTimeOffset LastVerifiedUtc { get; set; }

    public static DateOnly GetGameDay(DateTime localTime) =>
        localTime.Hour < LimiterConstants.ResetHourLocal
            ? DateOnly.FromDateTime(localTime.AddDays(-1))
            : DateOnly.FromDateTime(localTime);

    /// <summary>
    /// Накапливает секунды по игре за текущие сутки, сохраняя исходное написание уже известного имени.
    /// </summary>
    public static void AddGameUsageSeconds(Dictionary<string, int> usage, string? gameName, double seconds)
    {
        if (string.IsNullOrWhiteSpace(gameName) || double.IsNaN(seconds) || seconds <= 0)
        {
            return;
        }

        // Сравнение вручную: словарь мог быть создан десериализатором с другим компаратором.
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