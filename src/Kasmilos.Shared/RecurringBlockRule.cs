namespace Kasmilos.Shared;

/// <summary>Days of week as a bit mask: bit 0 = Monday ... bit 6 = Sunday.</summary>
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

/// <summary>Kind of deferred recurring-rule change (weakening applies after 24 hours).</summary>
public enum PendingRuleChangeKind
{
    Disable,
    Delete,
    Modify
}

/// <summary>
/// Deferred weakening of a recurring rule. Until <see cref="ApplyAtUtc"/> the rule
/// stays bound to its previous parameters.
/// </summary>
public sealed record PendingRecurringRuleChange(
    PendingRuleChangeKind Kind,
    DateTimeOffset ApplyAtUtc,
    int? NewDaysMask = null,
    int? NewStartMinuteOfDay = null,
    int? NewEndMinuteOfDay = null);

/// <summary>
/// Recurring block rule: a repeating interval in local time.
/// <see cref="StartMinuteOfDay"/>/<see cref="EndMinuteOfDay"/> are multiples of 30 in the 0..1410 range.
/// If <see cref="EndMinuteOfDay"/> &lt;= <see cref="StartMinuteOfDay"/> the interval wraps over midnight
/// (End == Start means exactly 24 hours; 00:00 -> 00:00 is the whole day).
/// </summary>
public sealed class RecurringBlockRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("D");

    /// <summary>Day-of-week bit mask, see <see cref="DaysOfWeekMask"/>.</summary>
    public int DaysMask { get; set; }

    public int StartMinuteOfDay { get; set; }
    public int EndMinuteOfDay { get; set; }

    public bool Enabled { get; set; } = true;

    /// <summary>Immutable creation timestamp: the grace period is counted from it.</summary>
    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>The rule has activated at least once since creation, closing the grace period.</summary>
    public bool HasTriggeredSinceCreation { get; set; }

    public PendingRecurringRuleChange? PendingChange { get; set; }
}

/// <summary>The nearest (or currently active) block event, recurring or one-off.</summary>
public sealed record NextBlockOccurrence(
    DateTime StartLocal,
    DateTime EndLocal,
    bool IsActive,
    bool IsRecurring,
    string SourceId,
    BlockKind Kind);
