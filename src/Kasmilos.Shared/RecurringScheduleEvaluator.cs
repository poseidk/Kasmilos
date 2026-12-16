namespace Kasmilos.Shared;

/// <summary>
/// Pure math for recurring block schedules. Independent of Core/UiAgent so every
/// caller evaluates whether a rule is active the same way.
/// </summary>
public static class RecurringScheduleEvaluator
{
    private const int MinutesPerDay = 24 * 60;
    private const int SlotsPerDay = 48;
    private const int MaxMinuteOfDay = 1410;

    /// <summary>Day index in the mask: Mon = 0 ... Sun = 6.</summary>
    public static int DayIndex(DayOfWeek day) => ((int)day + 6) % 7;

    public static bool IsDayEnabled(int daysMask, DayOfWeek day) => (daysMask & (1 << DayIndex(day))) != 0;

    /// <summary>Whether the rule is active at the given local time.</summary>
    public static bool IsRuleActiveAt(RecurringBlockRule rule, DateTime localNow)
    {
        if (!rule.Enabled || rule.DaysMask == 0)
        {
            return false;
        }

        var minute = localNow.Hour * 60 + localNow.Minute;
        var todayInMask = IsDayEnabled(rule.DaysMask, localNow.DayOfWeek);

        if (rule.EndMinuteOfDay > rule.StartMinuteOfDay)
        {
            return todayInMask
                && minute >= rule.StartMinuteOfDay
                && minute < rule.EndMinuteOfDay;
        }

        // Wraps over midnight (including Start == End, meaning exactly 24 hours).
        var yesterdayInMask = IsDayEnabled(rule.DaysMask, localNow.AddDays(-1).DayOfWeek);
        return (todayInMask && minute >= rule.StartMinuteOfDay)
            || (yesterdayInMask && minute < rule.EndMinuteOfDay);
    }

    /// <summary>
    /// Returns the local bounds of the rule's currently active window, if it is active at <paramref name="localNow"/>.
    /// </summary>
    public static bool TryGetActiveWindow(RecurringBlockRule rule, DateTime localNow, out DateTime startLocal, out DateTime endLocal)
    {
        startLocal = default;
        endLocal = default;

        if (!IsRuleActiveAt(rule, localNow))
        {
            return false;
        }

        var today = localNow.Date;
        var minute = localNow.Hour * 60 + localNow.Minute;

        if (rule.EndMinuteOfDay > rule.StartMinuteOfDay)
        {
            startLocal = today.AddMinutes(rule.StartMinuteOfDay);
            endLocal = today.AddMinutes(rule.EndMinuteOfDay);
            return true;
        }

        if (minute >= rule.StartMinuteOfDay)
        {
            startLocal = today.AddMinutes(rule.StartMinuteOfDay);
            endLocal = today.AddDays(1).AddMinutes(rule.EndMinuteOfDay);
        }
        else
        {
            startLocal = today.AddDays(-1).AddMinutes(rule.StartMinuteOfDay);
            endLocal = today.AddMinutes(rule.EndMinuteOfDay);
        }

        return true;
    }

    /// <summary>
    /// A change is instant (not a weakening) if every active half-hour slot of the current rule
    /// stays active in the new state, for example when extending or enabling the rule.
    /// Losing even one previously protected slot counts as weakening.
    /// </summary>
    public static bool IsStrengtheningOrEqual(
        RecurringBlockRule current, int newDaysMask, int newStart, int newEnd, bool newEnabled)
    {
        for (var day = 0; day < 7; day++)
        {
            for (var slot = 0; slot < SlotsPerDay; slot++)
            {
                var wasActive = current.Enabled
                    && IsSlotActive(current.DaysMask, current.StartMinuteOfDay, current.EndMinuteOfDay, day, slot);
                if (!wasActive)
                {
                    continue;
                }

                var willBeActive = newEnabled
                    && IsSlotActive(newDaysMask, newStart, newEnd, day, slot);
                if (!willBeActive)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Grace period: the rule was created under 3 minutes ago, has never triggered,
    /// and is not active now, so edits and deletion apply instantly.
    /// </summary>
    public static bool IsInGracePeriod(RecurringBlockRule rule, DateTimeOffset utcNow)
    {
        if (rule.HasTriggeredSinceCreation)
        {
            return false;
        }

        if (utcNow - rule.CreatedAtUtc > TimeSpan.FromMinutes(LimiterConstants.RecurringGracePeriodMinutes))
        {
            return false;
        }

        var localNow = TimeZoneInfo.ConvertTime(utcNow, TimeZoneInfo.Local).DateTime;
        return !IsRuleActiveAt(rule, localNow);
    }

    /// <summary>
    /// Nearest (or currently active) block event across recurring rules and one-off blocks.
    /// The search horizon is at least 8 days ahead, plus yesterday for windows that wrap over midnight.
    /// </summary>
    public static NextBlockOccurrence? FindNextOccurrence(
        IEnumerable<RecurringBlockRule>? recurringRules,
        IEnumerable<BlockedPeriod>? oneOffBlocks,
        DateTime localNow)
    {
        NextBlockOccurrence? best = null;

        if (recurringRules is not null)
        {
            var today = localNow.Date;
            for (var offset = -1; offset <= 8; offset++)
            {
                var day = today.AddDays(offset);
                foreach (var rule in recurringRules)
                {
                    if (!rule.Enabled || rule.DaysMask == 0 || !IsDayEnabled(rule.DaysMask, day.DayOfWeek))
                    {
                        continue;
                    }

                    var duration = rule.EndMinuteOfDay > rule.StartMinuteOfDay
                        ? rule.EndMinuteOfDay - rule.StartMinuteOfDay
                        : MinutesPerDay - rule.StartMinuteOfDay + rule.EndMinuteOfDay;

                    var start = day.AddMinutes(rule.StartMinuteOfDay);
                    var end = start.AddMinutes(duration);
                    var isActive = start <= localNow && localNow < end;

                    best = Consider(best, new NextBlockOccurrence(
                        start, end, isActive, IsRecurring: true, rule.Id, BlockKind.CustomDate), localNow);
                }
            }
        }

        if (oneOffBlocks is not null)
        {
            foreach (var block in oneOffBlocks)
            {
                var start = TimeZoneInfo.ConvertTime(block.StartUtc, TimeZoneInfo.Local).DateTime;
                var end = TimeZoneInfo.ConvertTime(block.EndUtc, TimeZoneInfo.Local).DateTime;
                var isActive = start <= localNow && localNow < end;

                best = Consider(best, new NextBlockOccurrence(
                    start, end, isActive, IsRecurring: false, block.Id.ToString("D"), block.Kind), localNow);
            }
        }

        return best;
    }

    /// <summary>Validates a schedule: non-empty mask and 30-minute steps in the 0..1410 range.</summary>
    public static bool IsValidSchedule(int daysMask, int startMinuteOfDay, int endMinuteOfDay)
    {
        if (daysMask <= 0 || (daysMask & ~0x7F) != 0)
        {
            return false;
        }

        if (startMinuteOfDay < 0 || startMinuteOfDay > MaxMinuteOfDay
            || endMinuteOfDay < 0 || endMinuteOfDay > MaxMinuteOfDay)
        {
            return false;
        }

        return startMinuteOfDay % LimiterConstants.RecurringStepMinutes == 0
            && endMinuteOfDay % LimiterConstants.RecurringStepMinutes == 0;
    }

    private static bool IsSlotActive(int daysMask, int start, int end, int dayIndex, int slot)
    {
        var minute = slot * 30;
        var dayInMask = (daysMask & (1 << dayIndex)) != 0;

        if (end > start)
        {
            return dayInMask && minute >= start && minute < end;
        }

        var previousInMask = (daysMask & (1 << ((dayIndex + 6) % 7))) != 0;
        return (dayInMask && minute >= start) || (previousInMask && minute < end);
    }

    private static NextBlockOccurrence? Consider(NextBlockOccurrence? best, NextBlockOccurrence candidate, DateTime localNow)
    {
        if (candidate.EndLocal <= localNow)
        {
            return best;
        }

        if (best is null)
        {
            return candidate;
        }

        if (candidate.IsActive != best.IsActive)
        {
            return candidate.IsActive ? candidate : best;
        }

        if (candidate.IsActive)
        {
            return candidate.EndLocal < best.EndLocal ? candidate : best;
        }

        return candidate.StartLocal < best.StartLocal ? candidate : best;
    }
}
