namespace Kasmilos.Shared;

/// <summary>Дни недели в виде битовой маски: бит 0 = Понедельник ... бит 6 = Воскресенье.</summary>
[Flags]
public enum DaysOfWeekMask
{
    None = 0,
    Monday = 1 << 0,
    Tuesday = 1 << 1,
    Wednesday = 1 << 2,
    Thursday = 1 << 3,
    Friday = 1 << 4,
    Saturday = 1 << 5,
    Sunday = 1 << 6,
    All = Monday | Tuesday | Wednesday | Thursday | Friday | Saturday | Sunday
}

/// <summary>Тип отложенного изменения регулярного правила (ослабление применяется через 24 часа).</summary>
public enum PendingRuleChangeKind
{
    Disable,
    Delete,
    Modify
}

/// <summary>
/// Отложенное ослабление регулярного правила. Пока <see cref="ApplyAtUtc"/> не наступил,
/// правило действует строго по старым параметрам.
/// </summary>
public sealed record PendingRecurringRuleChange(
    PendingRuleChangeKind Kind,
    DateTimeOffset ApplyAtUtc,
    int? NewDaysMask = null,
    int? NewStartMinuteOfDay = null,
    int? NewEndMinuteOfDay = null);

/// <summary>
/// Регулярное правило блокировки: повторяющийся интервал в локальном времени.
/// <see cref="StartMinuteOfDay"/>/<see cref="EndMinuteOfDay"/> кратны 30 минутам, диапазон 0..1410.
/// Если <see cref="EndMinuteOfDay"/> &lt;= <see cref="StartMinuteOfDay"/>, интервал переходит через полночь
/// (End == Start — ровно 24 часа; 00:00 -> 00:00 — весь день).
/// </summary>
public sealed class RecurringBlockRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("D");

    /// <summary>Битовая маска дней недели, см. <see cref="DaysOfWeekMask"/>.</summary>
    public int DaysMask { get; set; }

    public int StartMinuteOfDay { get; set; }
    public int EndMinuteOfDay { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Неизменяемая метка создания: от неё отсчитывается grace period.</summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>Правило хотя бы раз активировалось после создания — grace period закрыт.</summary>
    public bool HasTriggeredSinceCreation { get; set; }

    public PendingRecurringRuleChange? PendingChange { get; set; }
}

/// <summary>Ближайшее (или текущее активное) событие блокировки — регулярное или разовое.</summary>
public sealed record NextBlockOccurrence(
    DateTime StartLocal,
    DateTime EndLocal,
    bool IsActive,
    bool IsRecurring,
    string SourceId,
    BlockKind Kind);
