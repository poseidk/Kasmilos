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
    private const string SimulatedBlockLabel = "dev-block-grace";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true
    };

    private readonly object _gate = new();
    private Model _model;
    private DateTimeOffset? _lastUpdateCheckUtc;
    private UpdateReleaseInfo? _simulatedUpdate;

    public DevPassiveSimulator()
        : this(Path.Combine(Path.GetTempPath(), "Kasmilos.UiAgent.dev-passive.json"))
    {
    }

    internal DevPassiveSimulator(string filePath)
    {
        FilePath = filePath;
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
            _model.BlockedPeriods.RemoveAll(period => period.Label == SimulatedBlockLabel);
            _model.BlockGraceRemainingSeconds = 0;
            _model.WasBlockActive = false;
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

    /// <summary>
    /// Стартовое состояние для <c>--screen=block-grace</c>: активная блокировка,
    /// запущенная игра и полный <see cref="LimiterConstants.BlockGraceSeconds"/>-грейс.
    /// </summary>
    public void PrepareBlockGracePreview()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            _model.IsProtectionActive = true;
            _model.DailyLimitMinutes = LimiterConstants.DefaultDailyLimitMinutes;
            _model.PlayedSecondsToday = 25 * 60d;
            _model.TodayGameUsageSeconds.Clear();
            _model.TodayGameUsageSeconds[SimulatedGameName] = 25 * 60;
            _model.PrimaryActiveGame = SimulatedGameName;
            _model.ActiveSessionSeconds = 4440;
            _model.PendingLimitMinutes = null;
            _model.PendingLimitApplyAtUtc = null;
            _model.BlockedPeriods.RemoveAll(period => period.Label == SimulatedBlockLabel);
            _model.BlockedPeriods.Add(new BlockedPeriod(
                Guid.NewGuid(),
                now.AddSeconds(-1),
                now.AddHours(1),
                SimulatedBlockLabel,
                BlockKind.CustomDate));
            _model.BlockGraceRemainingSeconds = LimiterConstants.BlockGraceSeconds;
            _model.WasBlockActive = true;
            Save();
        }
    }

    /// <summary>Dev-кнопка: запускает активную блокировку с уже запущенной игрой и 5-минутным грейсом.</summary>
    public void StartBlockWithGrace()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            _model.IsProtectionActive = true;

            if (_model.PrimaryActiveGame is null)
            {
                _model.PrimaryActiveGame = SimulatedGameName;
                _model.ActiveSessionSeconds = 0;
            }

            _model.BlockedPeriods.RemoveAll(period => period.Label == SimulatedBlockLabel);
            _model.BlockedPeriods.Add(new BlockedPeriod(
                Guid.NewGuid(),
                now.AddSeconds(-1),
                now.AddHours(1),
                SimulatedBlockLabel,
                BlockKind.CustomDate));
            _model.BlockGraceRemainingSeconds = LimiterConstants.BlockGraceSeconds;
            _model.WasBlockActive = true;
            Save();
        }
    }

    public void ResetAll()
    {
        lock (_gate)
        {
            _model = new Model();
            _lastUpdateCheckUtc = null;
            _simulatedUpdate = null;
            Normalize(_model);
            Save();
        }
    }

    /// <summary>Текущее состояние simulated-обновлений: до первого клика LastCheckUtc == null.</summary>
    public UpdateStateSnapshot CreateUpdateState(string currentVersion)
    {
        lock (_gate)
        {
            return new UpdateStateSnapshot
            {
                CurrentVersion = currentVersion,
                Status = _simulatedUpdate is null ? UpdateStatus.Idle : UpdateStatus.Available,
                AvailableUpdate = _simulatedUpdate is null ? null : CloneRelease(_simulatedUpdate),
                LastCheckUtc = _lastUpdateCheckUtc
            };
        }
    }

    public UpdateStateSnapshot BeginSimulatedUpdateCheck(string currentVersion)
    {
        lock (_gate)
        {
            return new UpdateStateSnapshot
            {
                CurrentVersion = currentVersion,
                Status = UpdateStatus.Checking,
                AvailableUpdate = _simulatedUpdate is null ? null : CloneRelease(_simulatedUpdate),
                LastCheckUtc = _lastUpdateCheckUtc
            };
        }
    }

    public UpdateStateSnapshot CompleteSimulatedUpdateCheck(string currentVersion)
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            _lastUpdateCheckUtc = now;
            _simulatedUpdate = CreateSimulatedRelease(currentVersion);
            return new UpdateStateSnapshot
            {
                CurrentVersion = currentVersion,
                Status = UpdateStatus.Available,
                AvailableUpdate = CloneRelease(_simulatedUpdate),
                LastCheckUtc = now
            };
        }
    }

    private static UpdateReleaseInfo CreateSimulatedRelease(string currentVersion)
    {
        var version = "1.1.0";
        if (UpdateVersion.TryParse(currentVersion, out var current))
        {
            version = $"{current.Major}.{current.Minor}.{current.Build + 1}";
        }

        return new UpdateReleaseInfo
        {
            Version = version,
            Severity = UpdateSeverities.Optional,
            Summary = new Dictionary<string, string>
            {
                [LanguageConstants.Russian] = "Демонстрационное обновление (dev-симуляция).",
                [LanguageConstants.English] = "Simulated update (dev preview)."
            },
            DownloadUrl = "https://example.com/KasmilosSetup.exe",
            Sha256 = new string('0', 64),
            InstallerSignature = "dev-simulated-installer",
            ManifestSignature = "dev-simulated-manifest"
        };
    }

    private static UpdateReleaseInfo CloneRelease(UpdateReleaseInfo release) => new()
    {
        Version = release.Version,
        Severity = release.Severity,
        Summary = new Dictionary<string, string>(release.Summary),
        DownloadUrl = release.DownloadUrl,
        Sha256 = release.Sha256,
        InstallerSignature = release.InstallerSignature,
        ManifestSignature = release.ManifestSignature
    };

    public void SetProtectionActive(bool active)
    {
        lock (_gate)
        {
            _model.IsProtectionActive = active;
            if (!active)
            {
                _model.BlockGraceRemainingSeconds = 0;
                _model.WasBlockActive = false;
            }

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

                // Запуск игры во время уже действующей блокировки не даёт грейс.
                if (_model.IsProtectionActive && GetActiveBlockEnd(DateTimeOffset.UtcNow) is not null)
                {
                    _model.WasBlockActive = true;
                    _model.BlockGraceRemainingSeconds = 0;
                }
            }
            else
            {
                _model.PrimaryActiveGame = null;
                _model.ActiveSessionSeconds = 0;
                _model.BlockGraceRemainingSeconds = 0;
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
            _model.BlockGraceRemainingSeconds = 0;
            _model.WasBlockActive = false;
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

            var applyAtUtc = DateTimeOffset.UtcNow.AddHours(_model.LimitIncreaseDelayHours);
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
                    now.AddHours(_model.ScheduleWeakeningDelayHours));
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
                    now.AddHours(_model.ScheduleWeakeningDelayHours),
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
                    now.AddHours(_model.ScheduleWeakeningDelayHours));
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
                    DateTimeOffset.UtcNow.AddHours(_model.ScheduleWeakeningDelayHours));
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

    public bool TryRequestMaintenance(out DateTimeOffset unlockAtUtc, out string reason)
    {
        lock (_gate)
        {
            if (_model.ProtectionMode == ProtectionMode.Hard)
            {
                reason = "В режиме Hard таймер снятия защиты/обслуживания запрещён: используйте разблокировку через капчу.";
                unlockAtUtc = default;
                return false;
            }

            var delayHours = Math.Clamp(_model.SoftUnlockDelayHours, 0, LimiterConstants.MaxFrictionHours);
            unlockAtUtc = DateTimeOffset.UtcNow.AddHours(delayHours);
            _model.MaintenanceUnlockAtUtc = unlockAtUtc;
            Save();
            reason = string.Empty;
            return true;
        }
    }

    public bool CancelPendingLimit()
    {
        lock (_gate)
        {
            if (_model.PendingLimitMinutes is null && _model.PendingLimitApplyAtUtc is null)
            {
                return false;
            }

            _model.PendingLimitMinutes = null;
            _model.PendingLimitApplyAtUtc = null;
            Save();
            return true;
        }
    }

    public bool UpdateProtectionPolicy(
        ProtectionMode? mode,
        int? limitIncreaseDelayHours,
        int? scheduleWeakeningDelayHours,
        int? blockCancelCutoffHours,
        int? resetHourLocal,
        int? softUnlockDelayHours,
        out string reason) =>
        UpdateProtectionPolicy(
            mode,
            limitIncreaseDelayHours,
            scheduleWeakeningDelayHours,
            blockCancelCutoffHours,
            resetHourLocal,
            softUnlockDelayHours,
            null,
            out reason);

    public bool UpdateProtectionPolicy(
        ProtectionMode? mode,
        int? limitIncreaseDelayHours,
        int? scheduleWeakeningDelayHours,
        int? blockCancelCutoffHours,
        int? resetHourLocal,
        int? softUnlockDelayHours,
        int? gracePeriodMinutes,
        out string reason)
    {
        lock (_gate)
        {
            var currentMode = _model.ProtectionMode;
            var targetMode = mode ?? currentMode;

            if (currentMode == ProtectionMode.Hard && targetMode == ProtectionMode.Soft && _model.IsProtectionActive)
            {
                reason = "Переход из режима Hard в Soft запрещён.";
                return false;
            }

            var minHours = targetMode == ProtectionMode.Hard
                ? LimiterConstants.MinFrictionHoursHard
                : LimiterConstants.MinFrictionHoursSoft;

            var newLimitIncrease = Math.Clamp(
                limitIncreaseDelayHours ?? _model.LimitIncreaseDelayHours,
                minHours, LimiterConstants.MaxFrictionHours);
            var newScheduleWeakening = Math.Clamp(
                scheduleWeakeningDelayHours ?? _model.ScheduleWeakeningDelayHours,
                minHours, LimiterConstants.MaxFrictionHours);
            var newBlockCancel = Math.Clamp(
                blockCancelCutoffHours ?? _model.BlockCancelCutoffHours,
                minHours, LimiterConstants.MaxFrictionHours);

            if (newLimitIncrease < _model.LimitIncreaseDelayHours
                || newScheduleWeakening < _model.ScheduleWeakeningDelayHours
                || newBlockCancel < _model.BlockCancelCutoffHours)
            {
                reason = "Уменьшение таймеров трения при активной защите запрещено.";
                return false;
            }

            var newResetHour = Math.Clamp(
                resetHourLocal ?? _model.ResetHourLocal,
                LimiterConstants.MinResetHourLocal, LimiterConstants.MaxResetHourLocal);
            if (currentMode == ProtectionMode.Hard && newResetHour != _model.ResetHourLocal)
            {
                reason = "В режиме Hard час сброса фиксируется после старта защиты и не может быть изменён.";
                return false;
            }

            _model.ProtectionMode = targetMode;
            _model.LimitIncreaseDelayHours = newLimitIncrease;
            _model.ScheduleWeakeningDelayHours = newScheduleWeakening;
            _model.BlockCancelCutoffHours = newBlockCancel;
            _model.ResetHourLocal = newResetHour;
            _model.SoftUnlockDelayHours = Math.Clamp(
                softUnlockDelayHours ?? _model.SoftUnlockDelayHours,
                0, LimiterConstants.MaxFrictionHours);
            _model.GracePeriodMinutes = targetMode == ProtectionMode.Soft
                ? Math.Clamp(
                    gracePeriodMinutes ?? _model.GracePeriodMinutes,
                    LimiterConstants.MinGracePeriodMinutes,
                    LimiterConstants.MaxGracePeriodMinutes)
                : LimiterConstants.DefaultGracePeriodMinutes;

            if (targetMode == ProtectionMode.Hard)
            {
                _model.MaintenanceUnlockAtUtc = null;
            }

            Save();
            reason = string.Empty;
            return true;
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
            var gameDay = LimiterState.GetGameDay(DateTime.Now, _model.ResetHourLocal);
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

            var periodBlockActive = _model.IsProtectionActive && GetActiveBlockEnd(now) is not null;
            var limitExhausted = _model.PlayedSecondsToday >= _model.DailyLimitMinutes * 60d;

            if (_model.PrimaryActiveGame is not null)
            {
                if (periodBlockActive)
                {
                    if (!_model.WasBlockActive)
                    {
                        _model.BlockGraceRemainingSeconds = limitExhausted
                            ? 0
                            : LimiterConstants.BlockGraceSeconds;
                        changed = true;
                    }
                    else if (_model.BlockGraceRemainingSeconds > 0)
                    {
                        _model.BlockGraceRemainingSeconds =
                            Math.Max(0, _model.BlockGraceRemainingSeconds - seconds);
                        changed = true;
                    }

                    if (_model.BlockGraceRemainingSeconds <= 0)
                    {
                        // Грейс блокировки истек: сеанс закрывается, как это делает реальная служба.
                        StopGameCore();
                    }
                    else
                    {
                        _model.ActiveSessionSeconds += (int)Math.Round(seconds);
                    }

                    changed = true;
                }
                else if (_model.IsProtectionActive && limitExhausted)
                {
                    // Лимит исчерпан: сеанс закрывается сразу.
                    StopGameCore();
                    changed = true;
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

                    changed = true;
                }
            }
            else if (_model.BlockGraceRemainingSeconds != 0)
            {
                _model.BlockGraceRemainingSeconds = 0;
                changed = true;
            }

            _model.WasBlockActive = periodBlockActive;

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
            var blockGrace = _model.IsProtectionActive && activeBlockEnd is not null && hasGame
                ? Math.Clamp(_model.BlockGraceRemainingSeconds, 0, LimiterConstants.BlockGraceSeconds)
                : 0;

            return new StatusSnapshot(
                _model.DailyLimitMinutes,
                _model.PlayedSecondsToday,
                remainingSeconds,
                LimiterConstants.GetGracePeriodSeconds(_model.ProtectionMode, _model.GracePeriodMinutes),
                blockGrace,
                activeBlockEnd is not null && blockGrace > 0,
                activeBlockEnd is not null || remainingSeconds <= 0,
                activeBlockEnd,
                LimiterState.GetGameDay(DateTime.Now, _model.ResetHourLocal),
                _model.IsProtectionActive,
                IsAfk: false,
                hasGame ? [_model.PrimaryActiveGame!] : [],
                _model.PrimaryActiveGame,
                _model.ActiveSessionSeconds,
                _model.PendingLimitMinutes,
                _model.PendingLimitApplyAtUtc,
                _model.ProtectionMode,
                _model.LimitIncreaseDelayHours,
                _model.ScheduleWeakeningDelayHours,
                _model.BlockCancelCutoffHours,
                _model.ResetHourLocal,
                _model.SoftUnlockDelayHours,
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
                now,
                _model.GracePeriodMinutes);
        }
    }

    private void StopGameCore()
    {
        _model.PrimaryActiveGame = null;
        _model.ActiveSessionSeconds = 0;
        _model.BlockGraceRemainingSeconds = 0;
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
        if (!Enum.IsDefined(model.ProtectionMode))
        {
            model.ProtectionMode = ProtectionMode.Soft;
        }

        model.ResetHourLocal = Math.Clamp(
            model.ResetHourLocal, LimiterConstants.MinResetHourLocal, LimiterConstants.MaxResetHourLocal);
        model.SoftUnlockDelayHours = Math.Clamp(
            model.SoftUnlockDelayHours, 0, LimiterConstants.MaxFrictionHours);
        model.GracePeriodMinutes = Math.Clamp(
            model.GracePeriodMinutes,
            LimiterConstants.MinGracePeriodMinutes,
            LimiterConstants.MaxGracePeriodMinutes);
        if (model.ProtectionMode == ProtectionMode.Hard)
        {
            model.GracePeriodMinutes = LimiterConstants.DefaultGracePeriodMinutes;
        }
        var minHours = model.ProtectionMode == ProtectionMode.Hard
            ? LimiterConstants.MinFrictionHoursHard
            : LimiterConstants.MinFrictionHoursSoft;
        model.LimitIncreaseDelayHours = Math.Clamp(
            model.LimitIncreaseDelayHours, minHours, LimiterConstants.MaxFrictionHours);
        model.ScheduleWeakeningDelayHours = Math.Clamp(
            model.ScheduleWeakeningDelayHours, minHours, LimiterConstants.MaxFrictionHours);
        model.BlockCancelCutoffHours = Math.Clamp(
            model.BlockCancelCutoffHours, minHours, LimiterConstants.MaxFrictionHours);
        model.PlayedSecondsToday = Math.Max(0, model.PlayedSecondsToday);
        model.ActiveSessionSeconds = Math.Max(0, model.ActiveSessionSeconds);
        model.BlockGraceRemainingSeconds = double.IsFinite(model.BlockGraceRemainingSeconds)
            ? Math.Clamp(model.BlockGraceRemainingSeconds, 0, LimiterConstants.BlockGraceSeconds)
            : 0;
        if (model.PrimaryActiveGame is null)
        {
            model.BlockGraceRemainingSeconds = 0;
        }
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
            model.GameDay = LimiterState.GetGameDay(DateTime.Now, model.ResetHourLocal);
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
        public double BlockGraceRemainingSeconds { get; set; }
        public bool WasBlockActive { get; set; }
        public int? PendingLimitMinutes { get; set; }
        public DateTimeOffset? PendingLimitApplyAtUtc { get; set; }
        public ProtectionMode ProtectionMode { get; set; } = ProtectionMode.Soft;
        public int LimitIncreaseDelayHours { get; set; } = LimiterConstants.IncreaseDelayHours;
        public int ScheduleWeakeningDelayHours { get; set; } = LimiterConstants.RecurringWeakeningDelayHours;
        public int BlockCancelCutoffHours { get; set; } = LimiterConstants.CustomDateCancelCutoffHours;
        public int ResetHourLocal { get; set; } = LimiterConstants.ResetHourLocal;
        public int SoftUnlockDelayHours { get; set; } = LimiterConstants.DefaultSoftUnlockDelayHours;
        public int GracePeriodMinutes { get; set; } = LimiterConstants.DefaultGracePeriodMinutes;
        public List<BlockedPeriod> BlockedPeriods { get; set; } = [];
        public List<RecurringBlockRule> RecurringRules { get; set; } = [];
        public List<string> CustomGameRoots { get; set; } = [];
        public List<PendingFolderRemoval> PendingFolderRemovals { get; set; } = [];
        public Dictionary<string, int> TodayGameUsageSeconds { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public DateTimeOffset? MaintenanceUnlockAtUtc { get; set; }
        public UiSettings Audio { get; set; } = new();
    }
}
