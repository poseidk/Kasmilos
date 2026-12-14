namespace Kasmilos.Shared;

/// <summary>
/// Чистая математика расписания регулярных блокировок. Не зависит от Core/UiAgent,
/// чтобы одинаково использоваться везде, где нужно понять, действует ли правило сейчас.
/// </summary>
public static class RecurringScheduleEvaluator
{
    private const int MinutesPerDay = 24 * 60;
    private const int SlotsPerDay = 48;
    private const int MaxMinuteOfDay = 1410;

    /// <summary>Индекс дня недели в маске: Пн = 0 ... Вс = 6.</summary>
    public static int DayIndex(DayOfWeek day) => ((int)day + 6) % 7;

    public static bool IsDayEnabled(int daysMask, DayOfWeek day) => (daysMask & (1 << DayIndex(day))) != 0;

    /// <summary>Действует ли правило в указанный локальный момент времени.</summary>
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

        // Переход через полночь (в т.ч. Start == End — ровно 24 часа).
        var yesterdayInMask = IsDayEnabled(rule.DaysMask, localNow.AddDays(-1).DayOfWeek);
        return (todayInMask && minute >= rule.StartMinuteOfDay)
            || (yesterdayInMask && minute < rule.EndMinuteOfDay);
    }

    /// <summary>
    /// Возвращает локальные границы текущего активного окна правила (если оно активно в <paramref name="localNow"/>).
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
    /// Изменение мгновенное (не ослабление), если каждый активный получасовой слот текущего правила
    /// остаётся активным и в новом состоянии (например, при расширении или включении правила).
    /// Если потерян хотя бы один ранее защищённый слот, правило выключается или удаляется — это ослабление.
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
    /// Grace period: правило создано менее 3 минут назад, ещё ни разу не срабатывало
    /// и сейчас не активно — правки и удаление применяются мгновенно.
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
    /// Ближайшее (или текущее активное) событие блокировки по объединению регулярных правил и разовых блокировок.
    /// Горизонт поиска — не менее 8 дней вперёд (плюс вчерашний день для окон, перешедших через полночь).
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

    /// <summary>Проверяет валидность расписания: непустая маска и шаг 30 минут в диапазоне 0..1410.</summary>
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
