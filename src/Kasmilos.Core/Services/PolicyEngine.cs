using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

public sealed class TickResult
{
    public bool HasActiveGame { get; init; }
    public bool Warn60 { get; init; }
    public bool Warn15 { get; init; }
    public bool Warn5 { get; init; }
    public bool Warn1Min { get; init; }

    /// <summary>Период блокировки только что начал действовать при запущенной игре.</summary>
    public bool PeriodBlocked { get; init; }

    /// <summary>Грейс-период только что истек (событие срабатывает ровно один раз).</summary>
    public bool LimitReached { get; init; }

    /// <summary>Регулярное правило впервые сработало (закрылся grace period) — состояние нужно сохранить.</summary>
    public bool RecurringRuleTriggered { get; init; }

    public bool IsCurrentlyBlocked { get; init; }
    public DateTimeOffset? CurrentBlockEndsAtUtc { get; init; }
    public bool ShouldKillGames { get; init; }
    public double RemainingSeconds { get; init; }
    public double GraceRemainingSeconds { get; init; }

    /// <summary>Истекли 48 часов режима обслуживания: пора снимать защиту (разовый флаг).</summary>
    public bool MaintenanceUnlockDue { get; init; }

    public bool HasAnyEvent => Warn60 || Warn15 || Warn5 || Warn1Min || PeriodBlocked || LimitReached || MaintenanceUnlockDue || RecurringRuleTriggered;
}

/// <summary>
/// Потокобезопасная логика лимитов поверх <see cref="LimiterState"/>.
/// Время принимается снаружи (<see cref="TrustedClock"/>), состояние мутируется только здесь.
/// </summary>
public sealed class PolicyEngine
{
    private readonly object _gate = new();
    private readonly ILogger<PolicyEngine> _logger;
    private readonly LimiterState _state;

    // Переход "нет активного периода" -> "период активен": событие PeriodBlocked шлем один раз.
    private bool _periodBlockActive;

    public PolicyEngine(StateStore stateStore, ILogger<PolicyEngine> logger)
    {
        _logger = logger;
        _state = stateStore.Load();
    }

    public LimiterState State
    {
        get
        {
            lock (_gate)
            {
                return _state;
            }
        }
    }

    /// <summary>
    /// Читает состояние под блокировкой (безопасно копировать коллекции из другого потока).
    /// </summary>
    public T ReadState<T>(Func<LimiterState, T> reader)
    {
        lock (_gate)
        {
            return reader(_state);
        }
    }

    /// <summary>
    /// Запоминает нормализованный путь запущенной игры (без дублей) для точечной IFEO-блокировки.
    /// Возвращает true, если путь действительно новый.
    /// </summary>
    public bool RememberKnownExecutable(string path)
    {
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _logger.LogWarning(ex, "Cannot remember game executable with invalid path: {Path}", path);
            return false;
        }

        lock (_gate)
        {
            if (_state.KnownGameExecutables.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }

            _state.KnownGameExecutables.Add(fullPath);
            return true;
        }
    }

    public TickResult Tick(
        TimeSpan delta,
        bool hasActiveGame,
        bool isAfk,
        DateTimeOffset nowUtc,
        bool isNtpVerified,
        string? activeGameName = null)
    {
        lock (_gate)
        {
            if (isNtpVerified && nowUtc >= _state.LastVerifiedUtc)
            {
                _state.LastVerifiedUtc = nowUtc;
                ApplyPendingChanges(nowUtc);
                RollGameDayIfNeeded(nowUtc);
            }

            // Истекли 48 часов режима обслуживания — разблокировка срабатывает ровно один раз.
            var maintenanceUnlockDue = false;
            if (isNtpVerified && _state.MaintenanceUnlockAtUtc is { } unlockAt && nowUtc >= unlockAt)
            {
                _state.MaintenanceUnlockAtUtc = null;
                maintenanceUnlockDue = true;
                _logger.LogInformation("Maintenance unlock window reached; protection will be removed");
            }

            var recurringTriggered = MarkRecurringRulesTriggered(nowUtc);
            var remaining = _state.DailyLimitMinutes * 60.0 - _state.PlayedSecondsToday;
            var blockEndsAt = GetActiveBlockEndsAt(_state, nowUtc);

            if (blockEndsAt is { } activeBlockEnd)
            {
                var periodBlocked = hasActiveGame && !_periodBlockActive;
                _periodBlockActive = true;

                return new TickResult
                {
                    HasActiveGame = hasActiveGame,
                    PeriodBlocked = periodBlocked,
                    IsCurrentlyBlocked = true,
                    CurrentBlockEndsAtUtc = activeBlockEnd,
                    ShouldKillGames = hasActiveGame,
                    RemainingSeconds = remaining,
                    GraceRemainingSeconds = 0,
                    MaintenanceUnlockDue = maintenanceUnlockDue,
                    RecurringRuleTriggered = recurringTriggered
                };
            }

            _periodBlockActive = false;

            if (!hasActiveGame || isAfk)
            {
                return new TickResult
                {
                    HasActiveGame = hasActiveGame,
                    RemainingSeconds = remaining,
                    GraceRemainingSeconds = _state.GraceRemainingSeconds,
                    MaintenanceUnlockDue = maintenanceUnlockDue,
                    RecurringRuleTriggered = recurringTriggered
                };
            }

            if (remaining > 0)
            {
                _state.PlayedSecondsToday += delta.TotalSeconds;

                // Сводка по играм ведется строго синхронно с расходом дневного лимита.
                LimiterState.AddGameUsageSeconds(_state.TodayGameUsageSeconds, activeGameName, delta.TotalSeconds);

                var remainingAfter = _state.DailyLimitMinutes * 60.0 - _state.PlayedSecondsToday;

                var result = new TickResult
                {
                    HasActiveGame = true,
                    RemainingSeconds = remainingAfter,
                    GraceRemainingSeconds = _state.GraceRemainingSeconds,
                    RecurringRuleTriggered = recurringTriggered
                };

                if (remainingAfter <= 0)
                {
                    // Основное время закончилось на этом тике; грейс-период стартует на следующем.
                    result = new TickResult
                    {
                        HasActiveGame = true,
                        RemainingSeconds = remainingAfter,
                        GraceRemainingSeconds = _state.GraceRemainingSeconds,
                        MaintenanceUnlockDue = maintenanceUnlockDue,
                        RecurringRuleTriggered = recurringTriggered
                    };
                    return result;
                }

                var warn60 = !_state.Warned60Min && remainingAfter <= 3600;
                var warn15 = !_state.Warned15Min && remainingAfter <= 900;
                var warn5 = !_state.Warned5Min && remainingAfter <= 300;

                _state.Warned60Min |= warn60;
                _state.Warned15Min |= warn15;
                _state.Warned5Min |= warn5;

                return new TickResult
                {
                    HasActiveGame = true,
                    Warn60 = warn60,
                    Warn15 = warn15,
                    Warn5 = warn5,
                    RemainingSeconds = remainingAfter,
                    GraceRemainingSeconds = _state.GraceRemainingSeconds,
                    MaintenanceUnlockDue = maintenanceUnlockDue,
                    RecurringRuleTriggered = recurringTriggered
                };
            }

            var warn1Min = false;
            if (!_state.Warned1Min)
            {
                _state.Warned1Min = true;
                warn1Min = true;
            }

            var graceBefore = _state.GraceRemainingSeconds;
            _state.GraceRemainingSeconds -= delta.TotalSeconds;
            var shouldKill = _state.GraceRemainingSeconds <= 0;
            var limitReached = shouldKill && graceBefore > 0;

            return new TickResult
            {
                HasActiveGame = true,
                Warn1Min = warn1Min,
                LimitReached = limitReached,
                ShouldKillGames = shouldKill,
                RemainingSeconds = remaining,
                GraceRemainingSeconds = _state.GraceRemainingSeconds,
                MaintenanceUnlockDue = maintenanceUnlockDue,
                RecurringRuleTriggered = recurringTriggered
            };
        }
    }

    /// <summary>
    /// Уменьшение лимита применяется сразу, увеличение — через 48 часов.
    /// Значение вне [<see cref="LimiterConstants.MinDailyLimitMinutes"/>, <see cref="LimiterConstants.MaxDailyLimitMinutes"/>]
    /// отклоняется целиком. Возвращает true, если запрос принят.
    /// </summary>
    public bool RequestLimitChange(int newMinutes, DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            if (newMinutes < LimiterConstants.MinDailyLimitMinutes || newMinutes > LimiterConstants.MaxDailyLimitMinutes)
            {
                _logger.LogWarning(
                    "Rejected daily limit change to {Minutes} min: allowed range is {Min}-{Max} min",
                    newMinutes, LimiterConstants.MinDailyLimitMinutes, LimiterConstants.MaxDailyLimitMinutes);
                return false;
            }

            var minutes = newMinutes;

            if (minutes < _state.DailyLimitMinutes)
            {
                _state.DailyLimitMinutes = minutes;
                _state.PendingLimitMinutes = null;
                _state.PendingLimitApplyAtUtc = null;
                _logger.LogInformation("Daily limit decreased immediately to {Minutes} min", minutes);
            }
            else if (minutes > _state.DailyLimitMinutes)
            {
                _state.PendingLimitMinutes = minutes;
                _state.PendingLimitApplyAtUtc = nowUtc.AddHours(LimiterConstants.IncreaseDelayHours);
                _logger.LogInformation(
                    "Daily limit increase to {Minutes} min scheduled for {ApplyAt:O}", minutes, _state.PendingLimitApplyAtUtc);
            }
            else
            {
                _state.PendingLimitMinutes = null;
                _state.PendingLimitApplyAtUtc = null;
            }

            return true;
        }
    }

    /// <summary>
    /// Запрос на разблокировку обслуживания/удаления: вступает в силу через 48 часов.
    /// </summary>
    public void RequestMaintenance(DateTimeOffset nowUtc)
    {
        lock (_gate)
        {
            _state.MaintenanceUnlockAtUtc = nowUtc.AddHours(LimiterConstants.MaintenanceDelayHours);
            _logger.LogInformation("Maintenance unlock scheduled for {UnlockAt:O}", _state.MaintenanceUnlockAtUtc);
        }
    }

    /// <summary>
    /// Отменяет ожидающую разблокировку обслуживания (действует сразу).
    /// </summary>
    public void CancelMaintenance()
    {
        lock (_gate)
        {
            if (_state.MaintenanceUnlockAtUtc is null)
            {
                return;
            }

            _state.MaintenanceUnlockAtUtc = null;
            _logger.LogInformation("Maintenance unlock cancelled");
        }
    }

    /// <summary>
    /// Добавляет регулярное правило мгновенно: валидирует шаг 30 минут и непустую маску,
    /// ставит <see cref="RecurringBlockRule.CreatedAtUtc"/> = nowUtc и включает его.
    /// </summary>
    public Guid? AddRecurringRule(int daysMask, int startMinuteOfDay, int endMinuteOfDay, DateTimeOffset nowUtc)
    {
        if (!RecurringScheduleEvaluator.IsValidSchedule(daysMask, startMinuteOfDay, endMinuteOfDay))
        {
            _logger.LogWarning(
                "Rejected recurring rule: daysMask={Mask}, start={Start}, end={End}",
                daysMask, startMinuteOfDay, endMinuteOfDay);
            return null;
        }

        var rule = new RecurringBlockRule
        {
            Id = Guid.NewGuid().ToString("D"),
            DaysMask = daysMask,
            StartMinuteOfDay = startMinuteOfDay,
            EndMinuteOfDay = endMinuteOfDay,
            Enabled = true,
            CreatedAtUtc = nowUtc,
            HasTriggeredSinceCreation = false
        };

        lock (_gate)
        {
            _state.RecurringRules.Add(rule);
        }

        _logger.LogInformation(
            "Recurring rule {Id} added: mask={Mask}, {Start}..{End}",
            rule.Id, daysMask, startMinuteOfDay, endMinuteOfDay);

        return Guid.Parse(rule.Id);
    }

    /// <summary>
    /// Обновляет регулярное правило. Усиление защиты и правки в grace period применяются сразу,
    /// ослабление — через 24 часа (отложенный <see cref="PendingRecurringRuleChange"/>).
    /// </summary>
    public bool UpdateRecurringRule(
        string? ruleId, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled,
        DateTimeOffset nowUtc, out string reason)
    {
        lock (_gate)
        {
            var rule = FindRecurringRule(ruleId);
            if (rule is null)
            {
                reason = "Регулярное правило не найдено.";
                return false;
            }

            if (!RecurringScheduleEvaluator.IsValidSchedule(daysMask, startMinuteOfDay, endMinuteOfDay))
            {
                reason = "Некорректное расписание: шаг 30 минут и непустая маска дней.";
                return false;
            }

            if (RecurringScheduleEvaluator.IsInGracePeriod(rule, nowUtc))
            {
                ApplyRecurringRule(rule, daysMask, startMinuteOfDay, endMinuteOfDay, enabled);
                _logger.LogInformation("Recurring rule {Id} updated immediately (grace period)", rule.Id);
                reason = string.Empty;
                return true;
            }

            if (rule.Enabled && !enabled)
            {
                rule.PendingChange = new PendingRecurringRuleChange(
                    PendingRuleChangeKind.Disable,
                    nowUtc.AddHours(LimiterConstants.RecurringWeakeningDelayHours));
                _logger.LogInformation(
                    "Recurring rule {Id} disable scheduled for {ApplyAt:O}", rule.Id, rule.PendingChange.ApplyAtUtc);
                reason = string.Empty;
                return true;
            }

            if (RecurringScheduleEvaluator.IsStrengtheningOrEqual(
                    rule, daysMask, startMinuteOfDay, endMinuteOfDay, enabled))
            {
                ApplyRecurringRule(rule, daysMask, startMinuteOfDay, endMinuteOfDay, enabled);
                _logger.LogInformation("Recurring rule {Id} strengthened/applied immediately", rule.Id);
                reason = string.Empty;
                return true;
            }

            var applyAt = nowUtc.AddHours(LimiterConstants.RecurringWeakeningDelayHours);
            rule.PendingChange = new PendingRecurringRuleChange(
                PendingRuleChangeKind.Modify, applyAt, daysMask, startMinuteOfDay, endMinuteOfDay);
            _logger.LogInformation("Recurring rule {Id} weakening scheduled for {ApplyAt:O}", rule.Id, applyAt);
            reason = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Включает/выключает регулярное правило. Включение и правки в grace period — сразу,
    /// выключение — через 24 часа, если правило действует.
    /// </summary>
    public bool ToggleRecurringRule(string? ruleId, bool enabled, DateTimeOffset nowUtc, out string reason)
    {
        lock (_gate)
        {
            var rule = FindRecurringRule(ruleId);
            if (rule is null)
            {
                reason = "Регулярное правило не найдено.";
                return false;
            }

            if (enabled)
            {
                // Включение (или подтверждение) — усиление защиты, применяется сразу и снимает pending.
                ApplyRecurringRule(rule, rule.DaysMask, rule.StartMinuteOfDay, rule.EndMinuteOfDay, enabled: true);
                _logger.LogInformation("Recurring rule {Id} enabled immediately", rule.Id);
                reason = string.Empty;
                return true;
            }

            if (!rule.Enabled)
            {
                reason = string.Empty;
                return true;
            }

            if (RecurringScheduleEvaluator.IsInGracePeriod(rule, nowUtc))
            {
                ApplyRecurringRule(rule, rule.DaysMask, rule.StartMinuteOfDay, rule.EndMinuteOfDay, enabled: false);
                _logger.LogInformation("Recurring rule {Id} disabled immediately (grace period)", rule.Id);
                reason = string.Empty;
                return true;
            }

            rule.PendingChange = new PendingRecurringRuleChange(
                PendingRuleChangeKind.Disable,
                nowUtc.AddHours(LimiterConstants.RecurringWeakeningDelayHours));
            _logger.LogInformation(
                "Recurring rule {Id} disable scheduled for {ApplyAt:O}", rule.Id, rule.PendingChange.ApplyAtUtc);
            reason = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Удаляет регулярное правило. Выключенное правило и правило в grace period удаляются сразу,
    /// действующее — через 24 часа.
    /// </summary>
    public bool DeleteRecurringRule(string? ruleId, DateTimeOffset nowUtc, out string reason)
    {
        lock (_gate)
        {
            var rule = FindRecurringRule(ruleId);
            if (rule is null)
            {
                reason = "Регулярное правило не найдено.";
                return false;
            }

            if (!rule.Enabled || RecurringScheduleEvaluator.IsInGracePeriod(rule, nowUtc))
            {
                _state.RecurringRules.Remove(rule);
                _logger.LogInformation("Recurring rule {Id} deleted immediately", rule.Id);
                reason = string.Empty;
                return true;
            }

            rule.PendingChange = new PendingRecurringRuleChange(
                PendingRuleChangeKind.Delete,
                nowUtc.AddHours(LimiterConstants.RecurringWeakeningDelayHours));
            _logger.LogInformation(
                "Recurring rule {Id} deletion scheduled for {ApplyAt:O}", rule.Id, rule.PendingChange.ApplyAtUtc);
            reason = string.Empty;
            return true;
        }
    }

    /// <summary>Мгновенно отменяет отложенное изменение регулярного правила.</summary>
    public bool CancelRecurringRulePending(string? ruleId, out string reason)
    {
        lock (_gate)
        {
            var rule = FindRecurringRule(ruleId);
            if (rule is null)
            {
                reason = "Регулярное правило не найдено.";
                return false;
            }

            rule.PendingChange = null;
            _logger.LogInformation("Pending change cancelled for recurring rule {Id}", rule.Id);
            reason = string.Empty;
            return true;
        }
    }

    private RecurringBlockRule? FindRecurringRule(string? ruleId) =>
        string.IsNullOrWhiteSpace(ruleId)
            ? null
            : _state.RecurringRules.FirstOrDefault(
                r => string.Equals(r.Id, ruleId, StringComparison.OrdinalIgnoreCase));

    private static void ApplyRecurringRule(
        RecurringBlockRule rule, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled)
    {
        rule.DaysMask = daysMask;
        rule.StartMinuteOfDay = startMinuteOfDay;
        rule.EndMinuteOfDay = endMinuteOfDay;
        rule.Enabled = enabled;
        rule.PendingChange = null;
    }

    /// <summary>Отмечает правила, сработавшие в текущем тике: grace period закрывается навсегда.</summary>
    private bool MarkRecurringRulesTriggered(DateTimeOffset nowUtc)
    {
        if (_state.RecurringRules.Count == 0)
        {
            return false;
        }

        var localNow = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneInfo.Local).DateTime;
        var triggered = false;

        foreach (var rule in _state.RecurringRules)
        {
            if (rule.HasTriggeredSinceCreation || !RecurringScheduleEvaluator.IsRuleActiveAt(rule, localNow))
            {
                continue;
            }

            rule.HasTriggeredSinceCreation = true;
            triggered = true;
            _logger.LogInformation("Recurring rule {Id} triggered; grace period closed", rule.Id);
        }

        return triggered;
    }

    /// <summary>
    /// Блокировка периода применяется сразу. Возвращает id созданного периода или null, если интервал некорректен.
    /// </summary>
    public Guid? BlockPeriod(DateTimeOffset startUtc, DateTimeOffset endUtc, string label, BlockKind kind)
    {
        if (endUtc <= startUtc)
        {
            _logger.LogWarning(
                "Rejected block period {Start:O}..{End:O}: end must be after start", startUtc, endUtc);
            return null;
        }

        var period = new BlockedPeriod(Guid.NewGuid(), startUtc, endUtc, label ?? string.Empty, kind);

        lock (_gate)
        {
            _state.BlockedPeriods.Add(period);
            _logger.LogInformation(
                "Period {Id} blocked immediately: {Start:O}..{End:O} ({Label}, kind={Kind})",
                period.Id, startUtc, endUtc, period.Label, kind);
        }

        return period.Id;
    }

    /// <summary>
    /// Отмена блокировки по новым правилам: либо снимается мгновенно (до дедлайна), либо запрещена.
    /// Возвращает false с понятной причиной в <paramref name="reason"/>, если отменить нельзя.
    /// </summary>
    public bool TryCancelBlockPeriod(Guid periodId, DateTimeOffset nowUtc, out string reason)
    {
        lock (_gate)
        {
            var period = _state.BlockedPeriods.FirstOrDefault(p => p.Id == periodId);
            if (period is null)
            {
                reason = "Период блокировки не найден.";
                return false;
            }

            switch (period.Kind)
            {
                case BlockKind.Tomorrow:
                    if (period.StartUtc - nowUtc < TimeSpan.FromHours(LimiterConstants.TomorrowCancelCutoffHours))
                    {
                        reason = "Блокировку на завтра нельзя снять менее чем за 6 часов до начала.";
                        return false;
                    }

                    break;

                case BlockKind.CustomDate:
                    if (period.StartUtc - nowUtc <= TimeSpan.FromHours(LimiterConstants.CustomDateCancelCutoffHours))
                    {
                        reason = "Блокировку на дату нельзя снять менее чем за 24 часа до начала.";
                        return false;
                    }

                    break;

                case BlockKind.Instant:
                default:
                    reason = "Мгновенную блокировку нельзя отменить до истечения времени.";
                    return false;
            }

            _state.BlockedPeriods.RemoveAll(p => p.Id == periodId);
            _logger.LogInformation("Period {Id} unblocked immediately on request", periodId);

            reason = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Добавляет кастомную игровую папку мгновенно (без дублей), отменяя её отложенное снятие, если оно было.
    /// </summary>
    public void AddCustomGameRoot(string path)
    {
        var normalized = NormalizeRoot(path);
        if (normalized is null)
        {
            _logger.LogWarning("Rejected invalid custom game root: {Path}", path);
            return;
        }

        lock (_gate)
        {
            if (!_state.CustomGameRoots.Contains(normalized, StringComparer.OrdinalIgnoreCase))
            {
                _state.CustomGameRoots.Add(normalized);
                _logger.LogInformation("Custom game root added: {Path}", normalized);
            }

            var removed = _state.PendingFolderRemovals.RemoveAll(
                r => string.Equals(r.Path, normalized, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                _logger.LogInformation("Cancelled pending removal of custom game root: {Path}", normalized);
            }
        }
    }

    /// <summary>
    /// Запланировать снятие кастомной игровой папки через 24 часа.
    /// </summary>
    public void RequestRemoveCustomGameRoot(string path, DateTimeOffset nowUtc)
    {
        var normalized = NormalizeRoot(path);
        if (normalized is null)
        {
            _logger.LogWarning("Rejected invalid custom game root for removal: {Path}", path);
            return;
        }

        lock (_gate)
        {
            if (_state.PendingFolderRemovals.Any(
                    r => string.Equals(r.Path, normalized, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            _state.PendingFolderRemovals.Add(new PendingFolderRemoval(
                normalized, nowUtc.AddHours(LimiterConstants.FolderRemovalDelayHours)));
            _logger.LogInformation("Custom game root removal scheduled for {Path} at {ApplyAt:O}",
                normalized, nowUtc.AddHours(LimiterConstants.FolderRemovalDelayHours));
        }
    }

    /// <summary>
    /// Возвращает максимальное время окончания среди активных в <paramref name="nowUtc"/> блокировок:
    /// разовых периодов и активных регулярных правил (логическое ИЛИ).
    /// </summary>
    public static DateTimeOffset? GetActiveBlockEndsAt(LimiterState state, DateTimeOffset nowUtc)
    {
        DateTimeOffset? endsAt = null;

        foreach (var period in state.BlockedPeriods)
        {
            if (period.StartUtc <= nowUtc && nowUtc < period.EndUtc
                && (endsAt is null || period.EndUtc > endsAt))
            {
                endsAt = period.EndUtc;
            }
        }

        if (state.RecurringRules.Count > 0)
        {
            var localNow = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneInfo.Local).DateTime;

            foreach (var rule in state.RecurringRules)
            {
                if (!RecurringScheduleEvaluator.TryGetActiveWindow(rule, localNow, out _, out var endLocal))
                {
                    continue;
                }

                var endUtc = new DateTimeOffset(
                    DateTime.SpecifyKind(endLocal, DateTimeKind.Unspecified),
                    TimeZoneInfo.Local.GetUtcOffset(endLocal));

                if (endsAt is null || endUtc > endsAt)
                {
                    endsAt = endUtc;
                }
            }
        }

        return endsAt;
    }

    public DateTimeOffset? GetActiveBlockEndsAt(DateTimeOffset nowUtc) =>
        ReadState(s => GetActiveBlockEndsAt(s, nowUtc));

    private void ApplyPendingChanges(DateTimeOffset nowUtc)
    {
        if (_state.PendingLimitMinutes is int pendingLimit
            && _state.PendingLimitApplyAtUtc is { } pendingLimitAt
            && nowUtc >= pendingLimitAt)
        {
            _state.DailyLimitMinutes = Math.Clamp(
                pendingLimit, LimiterConstants.MinDailyLimitMinutes, LimiterConstants.MaxDailyLimitMinutes);
            _state.PendingLimitMinutes = null;
            _state.PendingLimitApplyAtUtc = null;
            _logger.LogInformation("Pending daily limit applied: {Minutes} min", _state.DailyLimitMinutes);
        }

        foreach (var removal in _state.PendingFolderRemovals.Where(r => nowUtc >= r.ApplyAtUtc).ToList())
        {
            _state.PendingFolderRemovals.Remove(removal);

            var removed = _state.CustomGameRoots.RemoveAll(
                p => string.Equals(p, removal.Path, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                _logger.LogInformation("Custom game root removed as scheduled: {Path}", removal.Path);
            }
        }

        // Отложенные изменения регулярных правил (ослабление применяется через 24 часа).
        foreach (var rule in _state.RecurringRules.ToList())
        {
            if (rule.PendingChange is not { } pending || nowUtc < pending.ApplyAtUtc)
            {
                continue;
            }

            switch (pending.Kind)
            {
                case PendingRuleChangeKind.Delete:
                    _state.RecurringRules.Remove(rule);
                    _logger.LogInformation("Recurring rule {Id} deleted as scheduled", rule.Id);
                    break;

                case PendingRuleChangeKind.Disable:
                    rule.Enabled = false;
                    rule.PendingChange = null;
                    _logger.LogInformation("Recurring rule {Id} disabled as scheduled", rule.Id);
                    break;

                case PendingRuleChangeKind.Modify:
                    if (pending.NewDaysMask is int newMask)
                    {
                        rule.DaysMask = newMask;
                    }

                    if (pending.NewStartMinuteOfDay is int newStart)
                    {
                        rule.StartMinuteOfDay = newStart;
                    }

                    if (pending.NewEndMinuteOfDay is int newEnd)
                    {
                        rule.EndMinuteOfDay = newEnd;
                    }

                    rule.PendingChange = null;
                    _logger.LogInformation("Recurring rule {Id} modified as scheduled", rule.Id);
                    break;
            }
        }

        // Периоды, которые уже закончились, больше не нужны.
        var expired = _state.BlockedPeriods.RemoveAll(p => p.EndUtc <= nowUtc);
        if (expired > 0)
        {
            _logger.LogInformation("Removed {Count} expired blocked period(s)", expired);
        }
    }

    private static string? NormalizeRoot(string path)
    {
        try
        {
            var full = Path.GetFullPath(path);
            return full.EndsWith(Path.DirectorySeparatorChar) ? full : full + Path.DirectorySeparatorChar;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private void RollGameDayIfNeeded(DateTimeOffset nowUtc)
    {
        var gameDay = LimiterState.GetGameDay(nowUtc.ToLocalTime().DateTime);
        if (gameDay <= _state.CurrentGameDay)
        {
            return;
        }

        _logger.LogInformation("Game day rolled over: {Old} -> {New}", _state.CurrentGameDay, gameDay);

        _state.CurrentGameDay = gameDay;
        _state.PlayedSecondsToday = 0;
        _state.TodayGameUsageSeconds.Clear();
        _state.GraceRemainingSeconds = LimiterConstants.GracePeriodSeconds;
        _state.Warned60Min = false;
        _state.Warned15Min = false;
        _state.Warned5Min = false;
        _state.Warned1Min = false;
    }
}
