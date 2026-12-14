using System.IO;
using System.Text.Json;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>Режим работы dev-билда: боевой (живой CoreService) или пассивная UI-симуляция.</summary>
public enum DevRunMode
{
    Active,
    Passive
}

/// <summary>Результат смены суточного лимита в симуляции: применено сразу или отложено.</summary>
public sealed record DevLimitChangeResult(bool Applied, DateTimeOffset? ApplyAtUtc);

/// <summary>
/// Пассивная UI-симуляция защиты. Единственный источник состояния -
/// <c>%TEMP%\Kasmilos.UiAgent.dev-passive.json</c>: служба, named pipe и ProgramData не используются.
/// </summary>
public sealed class DevPassiveSimulator
{
    public const string SimulatedGameName = "Counter-Strike 2";

    private const int SegmentCount = 24;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true
    };

    private readonly object _gate = new();
    private Model _model;

    public DevPassiveSimulator()
    {
        FilePath = Path.Combine(Path.GetTempPath(), "Kasmilos.UiAgent.dev-passive.json");
        _model = Load();
        Normalize(_model);
    }

    public string FilePath { get; }

    public bool IsProtectionActive
    {
        get
        {
            lock (_gate)
            {
                return _model.IsProtectionActive;
            }
        }
    }

    public bool IsGameRunning
    {
        get
        {
            lock (_gate)
            {
                return _model.PrimaryActiveGame is not null;
            }
        }
    }

    /// <summary>Настройки оповещений и громкости, сохраненные в том же временном файле.</summary>
    public UiSettings AudioSettings
    {
        get
        {
            lock (_gate)
            {
                return _model.Audio.Clone();
            }
        }
    }

    public void UpdateAudio(Action<UiSettings> mutate)
    {
        lock (_gate)
        {
            mutate(_model.Audio);
            NormalizeAudio(_model.Audio);
            Save();
        }
    }

    /// <summary>Стартовое состояние для <c>--screen=status-active</c>: защита включена, игра идет.</summary>
    public void PrepareStatusPreview()
    {
        lock (_gate)
        {
            _model.IsProtectionActive = true;
            _model.DailyLimitMinutes = LimiterConstants.DefaultDailyLimitMinutes;
            _model.PlayedSecondsToday = 25 * 60d;
            _model.TodayGameUsageSeconds.Clear();
            _model.TodayGameUsageSeconds[SimulatedGameName] = 25 * 60;
            _model.PrimaryActiveGame = SimulatedGameName;
            _model.ActiveSessionSeconds = 4440;
            _model.PendingLimitMinutes = null;
            _model.PendingLimitApplyAtUtc = null;
            Save();
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _model = new Model();
            Normalize(_model);
            Save();
        }
    }

    public void SetProtectionActive(bool active)
    {
        lock (_gate)
        {
            _model.IsProtectionActive = active;
            Save();
        }
    }

    /// <summary>sim_g: включает или выключает тестовую игру.</summary>
    public void SetGameRunning(bool running)
    {
        lock (_gate)
        {
            if (running)
            {
                if (_model.PrimaryActiveGame is null)
                {
                    _model.PrimaryActiveGame = SimulatedGameName;
                    _model.ActiveSessionSeconds = 0;
                }
            }
            else
            {
                _model.PrimaryActiveGame = null;
                _model.ActiveSessionSeconds = 0;
            }

            Save();
        }
    }

    /// <summary>
    /// brn_pb: сжигает ровно одно деление шкалы. Если игра не имитируется, она включается,
    /// чтобы сразу было видно строку «Уже ...».
    /// </summary>
    public int BurnSegment()
    {
        lock (_gate)
        {
            var segmentSeconds = (int)Math.Round(_model.DailyLimitMinutes * 60d / SegmentCount);
            var limitSeconds = _model.DailyLimitMinutes * 60d;

            _model.PlayedSecondsToday = Math.Min(limitSeconds, _model.PlayedSecondsToday + segmentSeconds);
            LimiterState.AddGameUsageSeconds(
                _model.TodayGameUsageSeconds, _model.PrimaryActiveGame ?? SimulatedGameName, segmentSeconds);

            if (_model.PlayedSecondsToday >= limitSeconds)
            {
                // Остаток сгорел до нуля: сеанс закрывается, UI уходит в состояние блокировки.
                StopGameCore();
                Save();
                return segmentSeconds;
            }

            if (_model.PrimaryActiveGame is null)
            {
                _model.PrimaryActiveGame = SimulatedGameName;
                _model.ActiveSessionSeconds = 0;
            }

            _model.ActiveSessionSeconds += segmentSeconds;
            Save();
            return segmentSeconds;
        }
    }

    /// <summary>unk: возвращает полный остаток, снимает активные блокировки и обнуляет сеанс.</summary>
    public void UnlockAll()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            _model.PlayedSecondsToday = 0;
            _model.TodayGameUsageSeconds.Clear();
            _model.ActiveSessionSeconds = 0;
            _model.BlockedPeriods.RemoveAll(
                period => period.Kind == BlockKind.Instant || (period.StartUtc <= now && now < period.EndUtc));
            Save();
        }
    }

    public DevLimitChangeResult ApplyDailyLimit(int minutes)
    {
        lock (_gate)
        {
            var limit = Math.Clamp(
                minutes,
                LimiterConstants.MinDailyLimitMinutes,
                LimiterConstants.MaxDailyLimitMinutes);

            if (limit <= _model.DailyLimitMinutes)
            {
                _model.DailyLimitMinutes = limit;
                _model.PendingLimitMinutes = null;
                _model.PendingLimitApplyAtUtc = null;
                Save();
                return new DevLimitChangeResult(true, null);
            }

            var applyAtUtc = DateTimeOffset.UtcNow.AddHours(LimiterConstants.IncreaseDelayHours);
            _model.PendingLimitMinutes = limit;
            _model.PendingLimitApplyAtUtc = applyAtUtc;
            Save();
            return new DevLimitChangeResult(false, applyAtUtc);
        }
    }

    public void AddBlockPeriod(BlockedPeriod period)
    {
        lock (_gate)
        {
            _model.BlockedPeriods.Add(period);
            Save();
        }
    }

    public void RemoveBlockPeriod(Guid periodId)
    {
        lock (_gate)
        {
            _model.BlockedPeriods.RemoveAll(period => period.Id == periodId);
            Save();
        }
    }

    public void AddCustomRoot(string path)
    {
        lock (_gate)
        {
            if (!_model.CustomGameRoots.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _model.CustomGameRoots.Add(path);
            }

            _model.PendingFolderRemovals.RemoveAll(
                removal => string.Equals(removal.Path, path, StringComparison.OrdinalIgnoreCase));
            Save();
        }
    }

    /// <summary>Снятие папки планируется через те же 24 часа, что и в службе.</summary>
    public DateTimeOffset RequestCustomRootRemoval(string path)
    {
        lock (_gate)
        {
            var applyAtUtc = DateTimeOffset.UtcNow.AddHours(LimiterConstants.FolderRemovalDelayHours);
            _model.PendingFolderRemovals.RemoveAll(
                removal => string.Equals(removal.Path, path, StringComparison.OrdinalIgnoreCase));
            _model.PendingFolderRemovals.Add(new PendingFolderRemoval(path, applyAtUtc));
            Save();
            return applyAtUtc;
        }
    }

    /// <summary>Добавляет регулярное правило: усиление защиты действует сразу, отложенных изменений нет.</summary>
    public string AddRecurringRule(int daysMask, int startMinuteOfDay, int endMinuteOfDay)
    {
        lock (_gate)
        {
            var rule = new RecurringBlockRule
            {
                Id = Guid.NewGuid().ToString("D"),
                DaysMask = daysMask,
                StartMinuteOfDay = startMinuteOfDay,
                EndMinuteOfDay = endMinuteOfDay,
                Enabled = true,
                CreatedAtUtc = DateTimeOffset.UtcNow,
                HasTriggeredSinceCreation = false
            };

            _model.RecurringRules.Add(rule);
            Save();
            return rule.Id;
        }
    }

    /// <summary>Правка правила: grace period и усиление - сразу, ослабление - через 24 часа.</summary>
    public void UpdateRecurringRule(
        string ruleId, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled)
    {
        lock (_gate)
        {
            var rule = FindRule(ruleId);
            if (rule is null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;

            if (!_model.IsProtectionActive || RecurringScheduleEvaluator.IsInGracePeriod(rule, now))
            {
                ApplyRule(rule, daysMask, startMinuteOfDay, endMinuteOfDay, enabled);
            }
            else if (rule.Enabled && !enabled)
            {
                rule.PendingChange = new PendingRecurringRuleChange(
                    PendingRuleChangeKind.Disable,
                    now.AddHours(LimiterConstants.RecurringWeakeningDelayHours));
            }
            else if (RecurringScheduleEvaluator.IsStrengtheningOrEqual(
                rule, daysMask, startMinuteOfDay, endMinuteOfDay, enabled))
            {
                ApplyRule(rule, daysMask, startMinuteOfDay, endMinuteOfDay, enabled);
            }
            else
            {
                rule.PendingChange = new PendingRecurringRuleChange(
                    PendingRuleChangeKind.Modify,
                    now.AddHours(LimiterConstants.RecurringWeakeningDelayHours),
                    daysMask,
                    startMinuteOfDay,
                    endMinuteOfDay);
            }

            Save();
        }
    }

    /// <summary>Включение применяется сразу, выключение действующего правила - через 24 часа.</summary>
    public void ToggleRecurringRule(string ruleId, bool enabled)
    {
        lock (_gate)
        {
            var rule = FindRule(ruleId);
            if (rule is null)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;

            if (!_model.IsProtectionActive)
            {
                ApplyRule(rule, rule.DaysMask, rule.StartMinuteOfDay, rule.EndMinuteOfDay, enabled);
            }
            else if (enabled)
            {
                ApplyRule(rule, rule.DaysMask, rule.StartMinuteOfDay, rule.EndMinuteOfDay, enabled: true);
            }
            else if (!rule.Enabled)
            {
                // уже выключено
            }
            else if (RecurringScheduleEvaluator.IsInGracePeriod(rule, now))
            {
                ApplyRule(rule, rule.DaysMask, rule.StartMinuteOfDay, rule.EndMinuteOfDay, enabled: false);
            }
            else
            {
                rule.PendingChange = new PendingRecurringRuleChange(
                    PendingRuleChangeKind.Disable,
                    now.AddHours(LimiterConstants.RecurringWeakeningDelayHours));
            }

            Save();
        }
    }

    /// <summary>Удаление: выключенное правило и grace period - сразу, действующее - через 24 часа.</summary>
    public void DeleteRecurringRule(string ruleId)
    {
        lock (_gate)
        {
            var rule = FindRule(ruleId);
            if (rule is null)
            {
                return;
            }

            if (!_model.IsProtectionActive
                || !rule.Enabled
                || RecurringScheduleEvaluator.IsInGracePeriod(rule, DateTimeOffset.UtcNow))
            {
                _model.RecurringRules.Remove(rule);
            }
            else
            {
                rule.PendingChange = new PendingRecurringRuleChange(
                    PendingRuleChangeKind.Delete,
                    DateTimeOffset.UtcNow.AddHours(LimiterConstants.RecurringWeakeningDelayHours));
            }

            Save();
        }
    }

    /// <summary>Мгновенно отменяет отложенное изменение правила.</summary>
    public void CancelRecurringRulePending(string ruleId)
    {
        lock (_gate)
        {
            var rule = FindRule(ruleId);
            if (rule is null || rule.PendingChange is null)
            {
                return;
            }

            rule.PendingChange = null;
            Save();
        }
    }

    public DateTimeOffset RequestMaintenance()
    {
        lock (_gate)
        {
            var unlockAtUtc = DateTimeOffset.UtcNow.AddHours(LimiterConstants.MaintenanceDelayHours);
            _model.MaintenanceUnlockAtUtc = unlockAtUtc;
            Save();
            return unlockAtUtc;
        }
    }

    public void CancelMaintenance()
    {
        lock (_gate)
        {
            _model.MaintenanceUnlockAtUtc = null;
            Save();
        }
    }

    /// <summary>Секундный шаг симуляции: отложенные правила и живой сеанс игры.</summary>
    public void Advance(TimeSpan delta)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var seconds = Math.Max(0, delta.TotalSeconds);
            var changed = ApplyPendingChanges(now);

            // Сброс суток по тем же правилам, что в CoreService: лимит и сводка по играм обнуляются.
            var gameDay = LimiterState.GetGameDay(DateTime.Now);
            if (_model.GameDay != gameDay)
            {
                _model.GameDay = gameDay;
                _model.PlayedSecondsToday = 0;
                _model.TodayGameUsageSeconds.Clear();
                changed = true;
            }

            if (_model.PendingLimitMinutes is int pending
                && _model.PendingLimitApplyAtUtc is { } applyAtUtc
                && applyAtUtc <= now)
            {
                _model.DailyLimitMinutes = Math.Clamp(
                    pending,
                    LimiterConstants.MinDailyLimitMinutes,
                    LimiterConstants.MaxDailyLimitMinutes);
                _model.PendingLimitMinutes = null;
                _model.PendingLimitApplyAtUtc = null;
                changed = true;
            }

            foreach (var removal in _model.PendingFolderRemovals.Where(r => r.ApplyAtUtc <= now).ToList())
            {
                _model.PendingFolderRemovals.Remove(removal);
                _model.CustomGameRoots.RemoveAll(
                    root => string.Equals(root, removal.Path, StringComparison.OrdinalIgnoreCase));
                changed = true;
            }

            changed |= MarkRecurringRulesTriggered(now);

            if (_model.PrimaryActiveGame is not null)
            {
                if (_model.IsProtectionActive && IsCurrentlyBlocked(now))
                {
                    // Лимит исчерпан: сеанс закрывается, как это делает реальная служба.
                    StopGameCore();
                }
                else
                {
                    _model.ActiveSessionSeconds += (int)Math.Round(seconds);

                    if (_model.IsProtectionActive)
                    {
                        var limitSeconds = _model.DailyLimitMinutes * 60d;
                        _model.PlayedSecondsToday = Math.Min(limitSeconds, _model.PlayedSecondsToday + seconds);
                        LimiterState.AddGameUsageSeconds(
                            _model.TodayGameUsageSeconds, _model.PrimaryActiveGame, seconds);

                        if (_model.PlayedSecondsToday >= limitSeconds)
                        {
                            StopGameCore();
                        }
                    }
                }

                changed = true;
            }

            if (changed)
            {
                Save();
            }
        }
    }

    public StatusSnapshot CreateSnapshot()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            var limitSeconds = _model.DailyLimitMinutes * 60d;
            var remainingSeconds = Math.Max(0, limitSeconds - _model.PlayedSecondsToday);
            var activeBlockEnd = GetActiveBlockEnd(now);
            var hasGame = _model.PrimaryActiveGame is not null;

            return new StatusSnapshot(
                _model.DailyLimitMinutes,
                _model.PlayedSecondsToday,
                remainingSeconds,
                LimiterConstants.GracePeriodSeconds,
                activeBlockEnd is not null || remainingSeconds <= 0,
                activeBlockEnd,
                LimiterState.GetGameDay(DateTime.Now),
                _model.IsProtectionActive,
                IsAfk: false,
                hasGame ? [_model.PrimaryActiveGame!] : [],
                _model.PrimaryActiveGame,
                _model.ActiveSessionSeconds,
                _model.PendingLimitMinutes,
                _model.PendingLimitApplyAtUtc,
                _model.BlockedPeriods.ToArray(),
                _model.RecurringRules.Select(CloneRule).ToArray(),
                LimiterConstants.DefaultGameRoots,
                _model.CustomGameRoots.ToArray(),
                _model.PendingFolderRemovals.ToArray(),
                _model.MaintenanceUnlockAtUtc,
                _model.TodayGameUsageSeconds
                    .Where(pair => pair.Value > 0)
                    .OrderByDescending(pair => pair.Value)
                    .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                    .Select(pair => new GameUsageEntry(pair.Key, pair.Value))
                    .ToArray(),
                now);
        }
    }

    private void StopGameCore()
    {
        _model.PrimaryActiveGame = null;
        _model.ActiveSessionSeconds = 0;
    }

    private bool IsCurrentlyBlocked(DateTimeOffset nowUtc) =>
        GetActiveBlockEnd(nowUtc) is not null
        || _model.PlayedSecondsToday >= _model.DailyLimitMinutes * 60d;

    private DateTimeOffset? GetActiveBlockEnd(DateTimeOffset nowUtc)
    {
        DateTimeOffset? endsAt = null;

        foreach (var period in _model.BlockedPeriods)
        {
            if (period.StartUtc <= nowUtc && nowUtc < period.EndUtc
                && (endsAt is null || period.EndUtc > endsAt))
            {
                endsAt = period.EndUtc;
            }
        }

        var localNow = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneInfo.Local).DateTime;

        foreach (var rule in _model.RecurringRules)
        {
            if (!RecurringScheduleEvaluator.TryGetActiveWindow(rule, localNow, out _, out var endLocal))
            {
                continue;
            }

            var endUtc = new DateTimeOffset(endLocal, TimeZoneInfo.Local.GetUtcOffset(endLocal)).ToUniversalTime();
            if (endUtc > nowUtc && (endsAt is null || endUtc > endsAt))
            {
                endsAt = endUtc;
            }
        }

        return endsAt;
    }

    /// <summary>Отложенные изменения: ослабление правил применяется по достижении ApplyAtUtc.</summary>
    private bool ApplyPendingChanges(DateTimeOffset nowUtc)
    {
        var changed = false;

        foreach (var rule in _model.RecurringRules.ToList())
        {
            if (rule.PendingChange is not { } pending || nowUtc < pending.ApplyAtUtc)
            {
                continue;
            }

            switch (pending.Kind)
            {
                case PendingRuleChangeKind.Delete:
                    _model.RecurringRules.Remove(rule);
                    break;

                case PendingRuleChangeKind.Disable:
                    rule.Enabled = false;
                    rule.PendingChange = null;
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
                    break;
            }

            changed = true;
        }

        var expired = _model.BlockedPeriods.RemoveAll(period => period.EndUtc <= nowUtc);
        return changed || expired > 0;
    }

    /// <summary>Правило хотя бы раз сработало - grace period закрывается навсегда.</summary>
    private bool MarkRecurringRulesTriggered(DateTimeOffset nowUtc)
    {
        if (_model.RecurringRules.Count == 0)
        {
            return false;
        }

        var localNow = TimeZoneInfo.ConvertTime(nowUtc, TimeZoneInfo.Local).DateTime;
        var triggered = false;

        foreach (var rule in _model.RecurringRules)
        {
            if (rule.HasTriggeredSinceCreation || !RecurringScheduleEvaluator.IsRuleActiveAt(rule, localNow))
            {
                continue;
            }

            rule.HasTriggeredSinceCreation = true;
            triggered = true;
        }

        return triggered;
    }

    private RecurringBlockRule? FindRule(string ruleId) =>
        string.IsNullOrWhiteSpace(ruleId)
            ? null
            : _model.RecurringRules.FirstOrDefault(
                rule => string.Equals(rule.Id, ruleId, StringComparison.OrdinalIgnoreCase));

    private static void ApplyRule(
        RecurringBlockRule rule, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled)
    {
        rule.DaysMask = daysMask;
        rule.StartMinuteOfDay = startMinuteOfDay;
        rule.EndMinuteOfDay = endMinuteOfDay;
        rule.Enabled = enabled;
        rule.PendingChange = null;
    }

    private static RecurringBlockRule CloneRule(RecurringBlockRule rule) => new()
    {
        Id = rule.Id,
        DaysMask = rule.DaysMask,
        StartMinuteOfDay = rule.StartMinuteOfDay,
        EndMinuteOfDay = rule.EndMinuteOfDay,
        Enabled = rule.Enabled,
        CreatedAtUtc = rule.CreatedAtUtc,
        HasTriggeredSinceCreation = rule.HasTriggeredSinceCreation,
        PendingChange = rule.PendingChange
    };

    private Model Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new Model();
            }

            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<Model>(json, JsonOptions) ?? new Model();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return new Model();
        }
    }

    private void Save()
    {
        try
        {
            var json = JsonSerializer.Serialize(_model, JsonOptions);
            var tempPath = FilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Симуляция не критична: при ошибке записи действуют значения в памяти.
        }
    }

    private static void Normalize(Model model)
    {
        model.DailyLimitMinutes = Math.Clamp(
            model.DailyLimitMinutes,
            LimiterConstants.MinDailyLimitMinutes,
            LimiterConstants.MaxDailyLimitMinutes);
        model.PlayedSecondsToday = Math.Max(0, model.PlayedSecondsToday);
        model.ActiveSessionSeconds = Math.Max(0, model.ActiveSessionSeconds);
        model.BlockedPeriods ??= [];
        model.RecurringRules ??= [];
        model.RecurringRules.RemoveAll(rule => string.IsNullOrWhiteSpace(rule.Id));
        model.CustomGameRoots ??= [];
        model.PendingFolderRemovals ??= [];
        model.TodayGameUsageSeconds = new Dictionary<string, int>(
            (model.TodayGameUsageSeconds ?? []).Where(pair => pair.Value > 0),
            StringComparer.OrdinalIgnoreCase);

        if (model.GameDay == default)
        {
            model.GameDay = LimiterState.GetGameDay(DateTime.Now);
        }
        model.Audio ??= new UiSettings();
        NormalizeAudio(model.Audio);
    }

    private static void NormalizeAudio(UiSettings audio)
    {
        audio.PrimaryDeviceId ??= string.Empty;
        audio.PrimaryVolumePercent = UiSettingsStore.NormalizeVolume(audio.PrimaryVolumePercent);
        audio.PrimaryAlertMode = UiSettingsStore.NormalizeAlertMode(audio.PrimaryAlertMode);
        audio.SecondaryAlertMode = UiSettingsStore.NormalizeAlertMode(audio.SecondaryAlertMode);
        audio.Language = UiSettingsStore.NormalizeLanguage(audio.Language);

        if (string.IsNullOrWhiteSpace(audio.SecondaryDeviceId)
            || (UiSettingsStore.IsRealDeviceId(audio.PrimaryDeviceId)
                && UiSettingsStore.IsRealDeviceId(audio.SecondaryDeviceId)
                && string.Equals(audio.SecondaryDeviceId, audio.PrimaryDeviceId, StringComparison.OrdinalIgnoreCase)))
        {
            audio.SecondaryDeviceId = null;
        }
    }

    private sealed class Model
    {
        public int DailyLimitMinutes { get; set; } = LimiterConstants.DefaultDailyLimitMinutes;
        public double PlayedSecondsToday { get; set; }
        public DateOnly GameDay { get; set; }
        public bool IsProtectionActive { get; set; }
        public string? PrimaryActiveGame { get; set; }
        public int ActiveSessionSeconds { get; set; }
        public int? PendingLimitMinutes { get; set; }
        public DateTimeOffset? PendingLimitApplyAtUtc { get; set; }
        public List<BlockedPeriod> BlockedPeriods { get; set; } = [];
        public List<RecurringBlockRule> RecurringRules { get; set; } = [];
        public List<string> CustomGameRoots { get; set; } = [];
        public List<PendingFolderRemoval> PendingFolderRemovals { get; set; } = [];
        public Dictionary<string, int> TodayGameUsageSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset? MaintenanceUnlockAtUtc { get; set; }
        public UiSettings Audio { get; set; } = new();
    }
}
