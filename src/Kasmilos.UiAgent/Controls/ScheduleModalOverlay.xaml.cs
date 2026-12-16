using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using Color = System.Windows.Media.Color;
using Point = System.Windows.Point;
using UserControl = System.Windows.Controls.UserControl;

namespace Kasmilos.UiAgent.Controls;

/// <summary>
/// Данные и операции главного окна, которые нужны модальному окну расписания.
/// Окно не знает, работает ли служба, passive-симулятор или оффлайн state.bin.
/// </summary>
public interface IScheduleModalHost
{
    StatusSnapshot? Snapshot { get; }

    bool IsOffline { get; }

    bool IsPassive { get; }

    bool IsProtectionActive { get; }

    Task AddRecurringRuleAsync(int daysMask, int startMinuteOfDay, int endMinuteOfDay);

    Task UpdateRecurringRuleAsync(string ruleId, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled);

    Task ToggleRecurringRuleAsync(string ruleId, bool enabled);

    Task DeleteRecurringRuleAsync(string ruleId);

    Task CancelRecurringRulePendingAsync(string ruleId);

    Task RemoveOneOffBlockAsync(Guid periodId);

    void ShowTomorrowBlockConfirmation();

    void OpenCustomDateDialog();

    void CloseScheduleModal();
}

/// <summary>Текст героя: ключи локализации одинаково нужны строкам списка и самому окну.</summary>
internal static class ScheduleText
{
    public static string L(string key) => LocalizationManager.Current.GetText(key);

    public static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);
}

internal sealed class ScheduleDayCell : INotifyPropertyChanged
{
    private bool _isActive;

    public ScheduleDayCell(string text) => Text = text;

    public string Text { get; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (_isActive == value)
            {
                return;
            }

            _isActive = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsActive)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Строка списка регулярных правил: интервал, дни недели и отложенное ослабление.</summary>
internal sealed class RecurringRuleRow : INotifyPropertyChanged
{
    private string _intervalText;
    private bool _isEnabled;
    private PendingRuleChangeKind? _pendingKind;
    private string _pendingText = string.Empty;
    private Visibility _pendingVisibility = Visibility.Collapsed;

    public RecurringRuleRow(RecurringBlockRule rule)
    {
        RuleId = rule.Id;
        _intervalText = FormatInterval(rule);
        _isEnabled = rule.Enabled;
        ApplyInterval(rule);

        for (var day = 0; day < 7; day++)
        {
            Days.Add(new ScheduleDayCell(ScheduleModalOverlay.DayName(day))
            {
                IsActive = (rule.DaysMask & (1 << day)) != 0
            });
        }
    }

    public string RuleId { get; }

    /// <summary>Параметры правила из последнего снимка: редактор открывается по данным строки.</summary>
    public int DaysMask { get; private set; }

    public int StartMinuteOfDay { get; private set; }

    public int EndMinuteOfDay { get; private set; }

    public ObservableCollection<ScheduleDayCell> Days { get; } = [];

    public string IntervalText
    {
        get => _intervalText;
        private set
        {
            if (_intervalText == value)
            {
                return;
            }

            _intervalText = value;
            Raise(nameof(IntervalText));
        }
    }

    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            if (_isEnabled == value)
            {
                return;
            }

            _isEnabled = value;
            Raise(nameof(IsEnabled));
        }
    }

    public string PendingText
    {
        get => _pendingText;
        private set
        {
            if (_pendingText == value)
            {
                return;
            }

            _pendingText = value;
            Raise(nameof(PendingText));
        }
    }

    /// <summary>Тип отложенного изменения, который сейчас видит пользователь.</summary>
    public PendingRuleChangeKind? PendingKind => _pendingKind;

    public Visibility PendingVisibility
    {
        get => _pendingVisibility;
        private set
        {
            if (_pendingVisibility == value)
            {
                return;
            }

            _pendingVisibility = value;
            Raise(nameof(PendingVisibility));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(RecurringBlockRule rule, DateTimeOffset nowUtc)
    {
        IntervalText = FormatInterval(rule);
        IsEnabled = rule.Enabled;
        ApplyInterval(rule);

        for (var day = 0; day < Days.Count; day++)
        {
            Days[day].IsActive = (rule.DaysMask & (1 << day)) != 0;
        }

        ApplyPending(rule.PendingChange, nowUtc);
    }

    private void ApplyInterval(RecurringBlockRule rule)
    {
        DaysMask = rule.DaysMask;
        StartMinuteOfDay = rule.StartMinuteOfDay;
        EndMinuteOfDay = rule.EndMinuteOfDay;
    }

    /// <summary>Включение или мгновенное отключение: карточка показывает результат сразу, не дожидаясь снимка.</summary>
    public void ApplyEnabled(bool enabled)
    {
        IsEnabled = enabled;

        if (!enabled)
        {
            ClearPending();
        }
    }

    /// <summary>Отложенное изменение показывается сразу после клика: снимок службы придет следом.</summary>
    public void ShowPending(PendingRuleChangeKind kind, DateTimeOffset applyAtUtc, DateTimeOffset nowUtc) =>
        ApplyPending(new PendingRecurringRuleChange(kind, applyAtUtc), nowUtc);

    public void ClearPending() => ApplyPending(null, DateTimeOffset.UtcNow);

    private void ApplyPending(PendingRecurringRuleChange? pending, DateTimeOffset nowUtc)
    {
        _pendingKind = pending?.Kind;

        if (pending is null)
        {
            PendingText = string.Empty;
            PendingVisibility = Visibility.Collapsed;
            return;
        }

        var remaining = pending.ApplyAtUtc - nowUtc;
        if (remaining < TimeSpan.Zero)
        {
            remaining = TimeSpan.Zero;
        }

        var key = pending.Kind switch
        {
            PendingRuleChangeKind.Disable => "SchedulePendingDisable",
            PendingRuleChangeKind.Delete => "SchedulePendingDelete",
            _ => "SchedulePendingModify"
        };

        PendingText = ScheduleText.L(key, LocalizedFormatting.Relative(remaining));
        PendingVisibility = Visibility.Visible;
    }

    private static string FormatInterval(RecurringBlockRule rule)
    {
        var interval = LocalizedFormatting.MinuteInterval(rule.StartMinuteOfDay, rule.EndMinuteOfDay);
        var minutes = rule.EndMinuteOfDay > rule.StartMinuteOfDay
            ? rule.EndMinuteOfDay - rule.StartMinuteOfDay
            : (24 * 60) - rule.StartMinuteOfDay + rule.EndMinuteOfDay;

        var duration = LocalizedFormatting.CompactDuration(minutes);

        return rule.EndMinuteOfDay <= rule.StartMinuteOfDay
            ? $"{interval} ({ScheduleText.L("TimeNextDayBadge")}) \u00B7 {duration}"
            : $"{interval} \u00B7 {duration}";
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>Строка списка разовых блокировок: бейдж типа, интервал, отсчет и окно отмены.</summary>
internal sealed class OneOffBlockRow : INotifyPropertyChanged
{
    private readonly BlockedPeriod _period;
    private string _statusText = string.Empty;
    private bool _amber;
    private bool _canRemove;

    public OneOffBlockRow(BlockedPeriod period)
    {
        _period = period;
        KindBadge = ScheduleText.L(KindKey(period.Kind));
        PeriodText = FormatPeriod(period);
    }

    public Guid PeriodId => _period.Id;

    public string KindBadge { get; }

    public string PeriodText { get; }

    public string StatusText
    {
        get => _statusText;
        private set
        {
            if (_statusText == value)
            {
                return;
            }

            _statusText = value;
            Raise(nameof(StatusText));
        }
    }

    public bool Amber
    {
        get => _amber;
        private set
        {
            if (_amber == value)
            {
                return;
            }

            _amber = value;
            Raise(nameof(Amber));
        }
    }

    public bool CanRemove
    {
        get => _canRemove;
        private set
        {
            if (_canRemove == value)
            {
                return;
            }

            _canRemove = value;
            Raise(nameof(CanRemove));
            Raise(nameof(RemoveVisibility));
            Raise(nameof(LockVisibility));
        }
    }

    public Visibility RemoveVisibility => _canRemove ? Visibility.Visible : Visibility.Collapsed;

    public Visibility LockVisibility => _canRemove ? Visibility.Collapsed : Visibility.Visible;

    public string LockTooltip => ScheduleText.L("ScheduleOneOffLockTooltip");

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Update(DateTimeOffset nowUtc, bool offline, int blockCancelCutoffHours)
    {
        var cutoff = TimeSpan.FromHours(blockCancelCutoffHours);
        var canRemoveByTime = _period.Kind switch
        {
            BlockKind.Tomorrow => _period.StartUtc - nowUtc >= cutoff,
            BlockKind.CustomDate => _period.StartUtc - nowUtc > cutoff,
            _ => false
        };

        if (nowUtc >= _period.StartUtc && nowUtc < _period.EndUtc)
        {
            StatusText = ScheduleText.L(
                "ScheduleOneOffActive", _period.EndUtc.ToLocalTime().ToString("dd.MM HH:mm"));
            Amber = true;
            CanRemove = offline;
            return;
        }

        if (_period.StartUtc <= nowUtc)
        {
            StatusText = ScheduleText.L("ScheduleOneOffClosed", LocalizedFormatting.Relative(TimeSpan.Zero));
            Amber = false;
            CanRemove = offline;
            return;
        }

        var remaining = _period.StartUtc - nowUtc;
        CanRemove = offline || canRemoveByTime;

        if (!CanRemove)
        {
            StatusText = ScheduleText.L("ScheduleOneOffClosed", LocalizedFormatting.Relative(remaining));
            Amber = false;
            return;
        }

        if (offline)
        {
            StatusText = ScheduleText.L(
                "ScheduleOneOffCountdownOffline", LocalizedFormatting.Relative(remaining));
            Amber = true;
            return;
        }

        var windowLeft = _period.StartUtc - nowUtc - cutoff;

        StatusText = ScheduleText.L(
            "ScheduleOneOffCountdown",
            LocalizedFormatting.Relative(remaining),
            LocalizedFormatting.Relative(windowLeft < TimeSpan.Zero ? TimeSpan.Zero : windowLeft));
        Amber = windowLeft < cutoff;
    }

    private static string KindKey(BlockKind kind) => kind switch
    {
        BlockKind.Tomorrow => "BlockKindTomorrow",
        BlockKind.Instant => "BlockKindInstant",
        _ => "BlockKindDate"
    };

    private static string FormatPeriod(BlockedPeriod period)
    {
        var minutes = (int)Math.Round((period.EndUtc - period.StartUtc).TotalMinutes);
        var range = LocalizedFormatting.CompactRange(period.StartUtc.ToLocalTime(), period.EndUtc.ToLocalTime());
        return $"{range} ({LocalizedFormatting.CompactDuration(Math.Max(1, minutes))})";
    }

    private void Raise(string property) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
}

/// <summary>
/// Модальное окно «Расписание и блокировки»: вкладка регулярных правил с редактором
/// и вкладка разовых блокировок. Все действия идут через <see cref="IScheduleModalHost"/>.
/// </summary>
public partial class ScheduleModalOverlay : UserControl
{
    private const int MinutesPerDay = 24 * 60;
    private const int MaxStartMinute = MinutesPerDay - LimiterConstants.RecurringStepMinutes;

    // Анимация переключения вкладок и перехода «список - редактор»: короткая и без рывков.
    private const int ContentFadeDurationMs = 160;
    private const int ContentSlideOffsetPx = 12;

    /// <summary>Тот же темп, что у скользящей плашки вкладок модалки настроек.</summary>
    private const int TabIndicatorDurationMs = 190;
    private const string RowsSignatureReset = "\u0001reset";
    private const double OpenScaleFrom = 0.985;

    // Переключатель правила: бегунок едет тем же темпом, что плашка вкладок настроек.
private const int RuleSwitchSlideDurationMs = TabIndicatorDurationMs;
    private const double RuleSwitchThumbInsetPx = 3;
    private const string RuleSwitchRootName = "RuleSwitch";
    private const string RuleSwitchTrackTag = "RuleSwitchTrack";
    private const string RuleSwitchThumbTag = "RuleSwitchThumb";

    /// <summary>Снимок службы приходит асинхронно: короткий повторный тик показывает фактическое состояние.</summary>
    private const int ActionRefreshDelayMs = 350;

    /// <summary>Окно, в котором карточка держит ожидаемое состояние до подтверждения снимком.</summary>
    private const int OptimisticWindowMs = 2000;

    private readonly ObservableCollection<RecurringRuleRow> _ruleRows = [];
    private readonly ObservableCollection<OneOffBlockRow> _oneOffRows = [];
    private readonly Dictionary<string, DateTimeOffset> _optimisticUntil = [];
    private readonly HashSet<string> _togglingRuleIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<ToggleButton> _dayToggles = [];
    private readonly Brush _mutedBrush;
    private readonly Brush _warnBrush;

    private string _rulesSignature = string.Empty;
    private string _oneOffSignature = string.Empty;
    private bool _editorOpen;
    private string? _editingRuleId;
    private int _tabIndex = -1;
    private bool _applyingState;
    private int _daysMask = (int)DaysOfWeekMask.All;
    private int _startMinute = 22 * 60;
    private int _endMinute = 7 * 60;

    public ScheduleModalOverlay()
    {
        InitializeComponent();

        _mutedBrush = ThemeResources.GetBrush("TextMutedBrush");
        _warnBrush = ThemeResources.GetBrush("StatusWarningBrush");

        RulesList.ItemsSource = _ruleRows;
        OneOffList.ItemsSource = _oneOffRows;

        _dayToggles.AddRange(
        [
            DayToggle0, DayToggle1, DayToggle2, DayToggle3, DayToggle4, DayToggle5, DayToggle6
        ]);

        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        IsVisibleChanged += OnIsVisibleChanged;
        ApplyLocalization();
    }

    /// <summary>Короткое имя дня недели на языке приложения: «Пн» или «Mon».</summary>
    public static string DayName(int dayIndex)
    {
        var culture = string.Equals(
            LocalizationManager.Current.EffectiveLanguage, LanguageConstants.English, StringComparison.Ordinal)
            ? new CultureInfo("en-US")
            : new CultureInfo("ru-RU");

        var name = culture.DateTimeFormat.AbbreviatedDayNames[(int)((DayOfWeek)((dayIndex + 1) % 7))];
        return culture.TextInfo.ToTitleCase(name);
    }

    /// <summary>Вызывается раз в секунду из главного окна: обновляет только открытое окно.</summary>
    public void Tick(DateTimeOffset nowUtc)
    {
        if (!IsVisible)
        {
            return;
        }

        SyncRules(nowUtc);
        SyncOneOff(nowUtc);
        UpdateBlockTomorrowButtonText();
        UpdateTabCounters();
    }

    /// <summary>Esc сначала закрывает редактор правила, и только потом все окно.</summary>
    public bool HandleEscape()
    {
        if (!IsVisible)
        {
            return false;
        }

        if (_editorOpen)
        {
            CloseEditor();
            return true;
        }

        return false;
    }

    // ---- Точки входа для spotlight-обучения ----

    /// <summary>Сбрасывает анимации открытия/слайда, чтобы вырез считался по финальным координатам.</summary>
    public void SettleAnimationsForOnboarding()
    {
        if (ModalCardScale is not null)
        {
            ModalCardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            ModalCardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            ModalCardScale.ScaleX = 1;
            ModalCardScale.ScaleY = 1;
        }

        if (ModalCardShift is not null)
        {
            ModalCardShift.BeginAnimation(TranslateTransform.YProperty, null);
            ModalCardShift.Y = 0;
        }

        ResetContentPanel(RecurringPanel);
        ResetContentPanel(OneOffPanel);
        ResetContentPanel(RulesView);
        ResetContentPanel(EditorView);
    }

    /// <summary>Плавно гасит/возвращает видимую панель расписания для очистки демо-данных обучения.</summary>
    public void AnimateContentOpacity(double targetOpacity, int durationMs, Action? completed = null)
    {
        var panels = new List<FrameworkElement>();
        if (RecurringPanel is not null && RecurringPanel.Visibility == Visibility.Visible)
        {
            panels.Add(RecurringPanel);
        }

        if (OneOffPanel is not null && OneOffPanel.Visibility == Visibility.Visible)
        {
            panels.Add(OneOffPanel);
        }

        if (panels.Count == 0)
        {
            completed?.Invoke();
            return;
        }

        var remaining = panels.Count;
        foreach (var panel in panels)
        {
            var current = panel.Opacity;
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = current;

            if (durationMs <= 0)
            {
                panel.Opacity = targetOpacity;
                if (--remaining == 0)
                {
                    completed?.Invoke();
                }

                continue;
            }

            var fade = new DoubleAnimation(current, targetOpacity, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                panel.BeginAnimation(OpacityProperty, null);
                panel.Opacity = targetOpacity;
                if (--remaining == 0)
                {
                    completed?.Invoke();
                }
            };
            panel.BeginAnimation(OpacityProperty, fade);
        }
    }

    public void SelectRecurringTab()
    {
        if (TabRecurring is not null)
        {
            TabRecurring.IsChecked = true;
        }
    }

    public void SelectOneOffTab()
    {
        if (TabOneOff is not null)
        {
            TabOneOff.IsChecked = true;
        }
    }

    public FrameworkElement ModalCardTarget => ModalCard;

    public FrameworkElement HeaderTitleTarget => TitleText;

    public FrameworkElement TabStripTarget => TabStrip;

    public FrameworkElement AddRuleButtonTarget => AddRuleButton;

    public FrameworkElement BlockTomorrowButtonTarget => BlockTomorrowButton;

    public FrameworkElement PickDateButtonTarget => PickDateButton;

    public FrameworkElement RecurringTabTarget => TabRecurring;

    public FrameworkElement OneOffTabTarget => TabOneOff;

    public FrameworkElement RecurringContentTarget => RecurringPanel;

    public FrameworkElement OneOffContentTarget => OneOffPanel;

    private IScheduleModalHost? Host => Window.GetWindow(this) as IScheduleModalHost;

    private static string L(string key) => LocalizationManager.Current.GetText(key);

    private static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        LocalizationManager.Current.LanguageChanged -= OnLanguageChanged;
        LocalizationManager.Current.LanguageChanged += OnLanguageChanged;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) =>
        LocalizationManager.Current.LanguageChanged -= OnLanguageChanged;

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        ApplyLocalization();
        RebuildRows();
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
        {
            return;
        }

        // Первое открытие ставит вкладку и индикатор на место без анимации: карточка сама плавно садится.
        _applyingState = true;
        try
        {
            CloseEditor();
            _rulesSignature = RowsSignatureReset;
            _oneOffSignature = RowsSignatureReset;
            _tabIndex = -1;
            TabRecurring.IsChecked = true;
            RecurringPanel.Visibility = Visibility.Visible;
            OneOffPanel.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _applyingState = false;
        }

        MoveTabIndicator(animate: false);
        PlayOpenAnimation();
        Tick(DateTimeOffset.UtcNow);

        // После раскладки плашка встает под вкладку с учетом свежих счетчиков, языка и шрифта.
        Dispatcher.InvokeAsync(
            () =>
            {
                UpdateTabCounters();
                MoveTabIndicator(animate: false);
            },
            DispatcherPriority.ContextIdle);
    }

    private void ApplyLocalization()
    {
        UpdateTabCounters();
        UpdateBlockTomorrowButtonText();

        for (var day = 0; day < _dayToggles.Count; day++)
        {
            _dayToggles[day].Content = DayName(day);
        }

        if (_editorOpen)
        {
            EditorTitleText.Text = L(_editingRuleId is null ? "ScheduleEditorNewTitle" : "ScheduleEditorEditTitle");
            UpdateEditorHint();
        }
    }

    private void UpdateBlockTomorrowButtonText()
    {
        var resetHour = Host?.Snapshot?.ResetHourLocal ?? LimiterConstants.ResetHourLocal;
        var clock = $"{resetHour:00}:00";
        var text = L("ScheduleBlockTomorrowAt", clock, clock);
        if (!string.Equals(BlockTomorrowButton.Content as string, text, StringComparison.Ordinal))
        {
            BlockTomorrowButton.Content = text;
        }
    }

    private void UpdateTabCounters()
    {
        // Счетчик берется из уже собранных строк и меняется только при другой подписи:
        // секундный тик не дергает содержимое вкладок и не вызывает лишнюю раскладку.
        var recurring = L("ScheduleTabRecurring", _ruleRows.Count);
        if (!string.Equals(TabRecurring.Content as string, recurring, StringComparison.Ordinal))
        {
            TabRecurring.Content = recurring;
        }

        var oneOff = L("ScheduleTabOneOff", _oneOffRows.Count);
        if (!string.Equals(TabOneOff.Content as string, oneOff, StringComparison.Ordinal))
        {
            TabOneOff.Content = oneOff;
        }
    }

    private void SyncRules(DateTimeOffset nowUtc)
    {
        var rules = Host?.Snapshot?.RecurringRules ?? [];

        // Строки пересоздаются только при смене состава правил. Иначе WPF пересобирает контролы
        // внутри DataTemplate между MouseDown и MouseUp, и кнопки карточки перестают срабатывать.
        var ids = string.Join("|", rules.Select((rule, index) => $"{index}:{rule.Id}"));
        if (!string.Equals(ids, _rulesSignature, StringComparison.Ordinal))
        {
            _rulesSignature = ids;
            RebuildRuleRows(rules);
        }

        foreach (var row in _ruleRows)
        {
            var rule = rules.FirstOrDefault(item => item.Id == row.RuleId);
            if (rule is null)
            {
                continue;
            }

            // Сразу после клика карточка держит ожидаемое состояние: снимок службы приходит с задержкой,
            // поэтому до подтверждения (или конца окна) строку не перетираем устаревшими данными.
            if (_optimisticUntil.TryGetValue(row.RuleId, out var until))
            {
                var confirmed = rule.Enabled == row.IsEnabled && rule.PendingChange?.Kind == row.PendingKind;
                if (confirmed || nowUtc >= until)
                {
                    _optimisticUntil.Remove(row.RuleId);
                }
                else
                {
                    continue;
                }
            }

            row.Update(rule, nowUtc);
        }

        RemoveExpiredOptimistic(nowUtc);
        SetVisible(RulesEmptyText, _ruleRows.Count == 0);
        UpdateTabCounters();
    }

    private void RemoveExpiredOptimistic(DateTimeOffset nowUtc)
    {
        if (_optimisticUntil.Count == 0)
        {
            return;
        }

        foreach (var ruleId in _optimisticUntil
                     .Where(pair => nowUtc >= pair.Value)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            _optimisticUntil.Remove(ruleId);
        }
    }

    private void RebuildRuleRows(IReadOnlyList<RecurringBlockRule> rules)
    {
        foreach (var row in _ruleRows)
        {
            row.PropertyChanged -= OnRuleRowPropertyChanged;
        }

        _ruleRows.Clear();

        foreach (var rule in rules)
        {
            var row = new RecurringRuleRow(rule);
            row.PropertyChanged += OnRuleRowPropertyChanged;
            _ruleRows.Add(row);
        }
    }

    private void SyncOneOff(DateTimeOffset nowUtc)
    {
        var periods = Host?.Snapshot?.BlockedPeriods
            .Where(period => period.EndUtc > nowUtc)
            .OrderBy(period => period.StartUtc)
            .ToList();

        var signature = periods is null
            ? string.Empty
            : string.Join("|", periods.Select(period => $"{period.Id}:{period.Kind}:{period.StartUtc.UtcTicks}:{period.EndUtc.UtcTicks}"));

        if (!string.Equals(signature, _oneOffSignature, StringComparison.Ordinal))
        {
            _oneOffSignature = signature;
            _oneOffRows.Clear();

            foreach (var period in periods ?? [])
            {
                _oneOffRows.Add(new OneOffBlockRow(period));
            }
        }

        var offline = Host?.IsOffline == true;
        var cutoffHours = Host?.Snapshot?.BlockCancelCutoffHours
            ?? LimiterConstants.CustomDateCancelCutoffHours;
        foreach (var row in _oneOffRows)
        {
            row.Update(nowUtc, offline, cutoffHours);
        }

        SetVisible(OneOffEmptyText, _oneOffRows.Count == 0);
        UpdateTabCounters();
    }

    private static void SetVisible(UIElement element, bool visible)
    {
        var value = visible ? Visibility.Visible : Visibility.Collapsed;
        if (element.Visibility != value)
        {
            element.Visibility = value;
        }
    }

    private void RebuildRows()
    {
        _rulesSignature = RowsSignatureReset;
        _oneOffSignature = RowsSignatureReset;
        Tick(DateTimeOffset.UtcNow);
    }

    /// <summary>Принудительно пересобирает коллекции строк и счетчики вкладок из текущего снимка (в т.ч. скрыто).</summary>
    public void RefreshFromSnapshot(DateTimeOffset nowUtc)
    {
        CloseEditor();
        _rulesSignature = RowsSignatureReset;
        _oneOffSignature = RowsSignatureReset;
        SyncRules(nowUtc);
        SyncOneOff(nowUtc);
        UpdateTabCounters();
    }

    private void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (RecurringPanel is null || OneOffPanel is null)
        {
            return;
        }

        var recurring = ReferenceEquals(sender, TabRecurring);
        var index = recurring ? 0 : 1;
        var previous = _tabIndex;
        _tabIndex = index;

        var panel = recurring ? (FrameworkElement)RecurringPanel : OneOffPanel;
        var other = recurring ? (FrameworkElement)OneOffPanel : RecurringPanel;

        other.Visibility = Visibility.Collapsed;
        ResetContentPanel(other);

        panel.Visibility = Visibility.Visible;

        if (!recurring)
        {
            CloseEditor();
        }

        // Строки синхронизируются по идентификаторам: переключение вкладки не пересоздает список.
        Tick(DateTimeOffset.UtcNow);

        var animate = !_applyingState && IsVisible && previous >= 0 && previous != index;
        if (animate)
        {
            PlayContentIn(panel, index > previous ? ContentSlideOffsetPx : -ContentSlideOffsetPx, 0);
        }

        MoveTabIndicator(animate);
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Host?.CloseScheduleModal();

    private void Background_Click(object sender, MouseButtonEventArgs e) => Host?.CloseScheduleModal();

    // ---- Редактор правила ----

    private void AddRule_Click(object sender, RoutedEventArgs e) =>
        OpenEditor(null, (int)DaysOfWeekMask.All, 22 * 60, 7 * 60);

    private void RuleEdit_Click(object sender, RoutedEventArgs e)
    {
        // Редактор открывается по данным строки: клик срабатывает даже без свежего снимка службы.
        if ((sender as FrameworkElement)?.DataContext is not RecurringRuleRow row)
        {
            return;
        }

        OpenEditor(row.RuleId, row.DaysMask, row.StartMinuteOfDay, row.EndMinuteOfDay);
    }

    private void OpenEditor(string? ruleId, int daysMask, int startMinute, int endMinute)
    {
        _editingRuleId = ruleId;
        _daysMask = daysMask;
        _startMinute = startMinute;
        _endMinute = endMinute;
        _editorOpen = true;

        EditorTitleText.Text = L(_editingRuleId is null ? "ScheduleEditorNewTitle" : "ScheduleEditorEditTitle");
        DeleteRuleButton.Visibility = _editingRuleId is null ? Visibility.Collapsed : Visibility.Visible;

        // Редактор полностью заменяет список правил и кнопку добавления: прокрутка не нужна.
        RulesView.Visibility = Visibility.Collapsed;
        EditorView.Visibility = Visibility.Visible;
        CloseFooterButton.Visibility = Visibility.Collapsed;
        EditorFooter.Visibility = Visibility.Visible;

        UpdateEditorView();

        if (IsVisible)
        {
            PlayContentIn(EditorView, 0, ContentSlideOffsetPx);
        }
    }

    private void CloseEditor()
    {
        if (!_editorOpen)
        {
            return;
        }

        _editorOpen = false;
        _editingRuleId = null;

        ResetContentPanel(EditorView);
        EditorView.Visibility = Visibility.Collapsed;
        EditorFooter.Visibility = Visibility.Collapsed;
        CloseFooterButton.Visibility = Visibility.Visible;
        RulesView.Visibility = Visibility.Visible;

        if (IsVisible && !_applyingState)
        {
            PlayContentIn(RulesView, 0, ContentSlideOffsetPx);
        }
    }

    // ---- Анимации: открытие карточки, смена вкладок и переход «список - редактор» ----

    /// <summary>Плавное появление карточки: лёгкий сдвиг вверх и почти незаметный масштаб.</summary>
    private void PlayOpenAnimation()
    {
        if (ModalCard is null || ModalCardScale is null || ModalCardShift is null)
        {
            return;
        }

        var duration = TimeSpan.FromMilliseconds(ContentFadeDurationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        ModalCardScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        ModalCardScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        ModalCardShift.BeginAnimation(TranslateTransform.YProperty, null);

        ModalCardScale.ScaleX = ModalCardScale.ScaleY = OpenScaleFrom;
        ModalCardShift.Y = ContentSlideOffsetPx;

        ModalCardScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
        ModalCardScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(1, duration) { EasingFunction = ease });
        ModalCardShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, duration) { EasingFunction = ease });
    }

    private static void PlayContentIn(FrameworkElement element, double offsetX, double offsetY)
    {
        var transform = EnsureSlideTransform(element);

        element.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);

        element.Opacity = 0;
        transform.X = offsetX;
        transform.Y = offsetY;

        var duration = TimeSpan.FromMilliseconds(ContentFadeDurationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var fade = new DoubleAnimation(1, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            element.Opacity = 1;
            element.BeginAnimation(OpacityProperty, null);
        };
        element.BeginAnimation(OpacityProperty, fade);

        var slideX = new DoubleAnimation(0, duration) { EasingFunction = ease };
        slideX.Completed += (_, _) =>
        {
            transform.X = 0;
            transform.BeginAnimation(TranslateTransform.XProperty, null);
        };
        transform.BeginAnimation(TranslateTransform.XProperty, slideX);

        var slideY = new DoubleAnimation(0, duration) { EasingFunction = ease };
        slideY.Completed += (_, _) =>
        {
            transform.Y = 0;
            transform.BeginAnimation(TranslateTransform.YProperty, null);
        };
        transform.BeginAnimation(TranslateTransform.YProperty, slideY);
    }

    private static void ResetContentPanel(FrameworkElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;

        var transform = EnsureSlideTransform(element);
        transform.BeginAnimation(TranslateTransform.XProperty, null);
        transform.BeginAnimation(TranslateTransform.YProperty, null);
        transform.X = 0;
        transform.Y = 0;
    }

    private static TranslateTransform EnsureSlideTransform(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform existing)
        {
            return existing;
        }

        var transform = new TranslateTransform();
        element.RenderTransform = transform;
        return transform;
    }

    /// <summary>
    /// Ставит плашку под активную вкладку. При animate=false позиция выставляется мгновенно,
    /// чтобы индикатор не «прилетал» с левого края при открытии модалки.
    /// </summary>
    private void MoveTabIndicator(bool animate)
    {
        if (TabIndicator is null || TabStrip is null || TabIndicatorShift is null)
        {
            return;
        }

        var tab = TabRecurring.IsChecked == true ? TabRecurring : TabOneOff;
        if (tab is null || tab.ActualWidth <= 0)
        {
            return;
        }

        var origin = tab.TransformToAncestor(TabStrip).Transform(new Point(0, 0));

        if (!animate)
        {
            TabIndicatorShift.BeginAnimation(TranslateTransform.XProperty, null);
            TabIndicatorShift.X = origin.X;
            TabIndicator.BeginAnimation(WidthProperty, null);
            TabIndicator.Width = tab.ActualWidth;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(TabIndicatorDurationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        TabIndicatorShift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(origin.X, duration) { EasingFunction = ease });
        TabIndicator.BeginAnimation(
            WidthProperty,
            new DoubleAnimation(tab.ActualWidth, duration) { EasingFunction = ease });
    }

    private void TabStrip_SizeChanged(object sender, SizeChangedEventArgs e) =>
        MoveTabIndicator(animate: false);

    private void UpdateEditorView()
    {
        for (var day = 0; day < _dayToggles.Count; day++)
        {
            _dayToggles[day].IsChecked = (_daysMask & (1 << day)) != 0;
        }

        EditorStartText.Text = LocalizedFormatting.Clock(_startMinute);
        EditorEndText.Text = LocalizedFormatting.Clock(_endMinute);
        EditorEndBadge.Visibility = _endMinute <= _startMinute ? Visibility.Visible : Visibility.Collapsed;
        SaveRuleButton.IsEnabled = _daysMask != 0;
        UpdateEditorHint();
    }

    private void UpdateEditorHint()
    {
        if (!_editorOpen)
        {
            return;
        }

        var host = Host;
        var rule = _editingRuleId is { } id
            ? host?.Snapshot?.RecurringRules.FirstOrDefault(item => item.Id == id)
            : null;

        string key;
        var warn = false;

        if (host is null)
        {
            key = "ScheduleHintImmediate";
        }
        else if (host.IsOffline)
        {
            key = "ScheduleHintOffline";
        }
        else if (host.IsPassive && !host.IsProtectionActive)
        {
            key = "ScheduleHintImmediate";
        }
        else if (rule is null)
        {
            key = "ScheduleHintImmediate";
        }
        else if (RecurringScheduleEvaluator.IsInGracePeriod(rule, DateTimeOffset.UtcNow))
        {
            key = "ScheduleHintGrace";
        }
        else if (RecurringScheduleEvaluator.IsStrengtheningOrEqual(
            rule, _daysMask, _startMinute, _endMinute, rule.Enabled))
        {
            key = "ScheduleHintImmediate";
        }
        else
        {
            key = "ScheduleHintDelayed";
            warn = true;
        }

        var weakeningDelayHours = host?.Snapshot?.ScheduleWeakeningDelayHours
            ?? LimiterConstants.RecurringWeakeningDelayHours;

        EditorHintText.BeginAnimation(OpacityProperty, null);
        EditorHintText.Opacity = 1;
        EditorHintText.Text = key == "ScheduleHintDelayed"
            ? L(key, weakeningDelayHours)
            : L(key);
        EditorHintText.Foreground = warn ? _warnBrush : _mutedBrush;
    }

    private void ShowEditorWarning(string text)
    {
        EditorHintText.BeginAnimation(OpacityProperty, null);
        EditorHintText.Text = text;
        EditorHintText.Foreground = _warnBrush;
        EditorHintText.Opacity = 0;

        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(ContentFadeDurationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            EditorHintText.BeginAnimation(OpacityProperty, null);
            EditorHintText.Opacity = 1;
        };
        EditorHintText.BeginAnimation(OpacityProperty, fade);
    }

    private bool HasDuplicateRule(IScheduleModalHost host) =>
        host.Snapshot?.RecurringRules.Any(item =>
            !string.Equals(item.Id, _editingRuleId, StringComparison.OrdinalIgnoreCase)
            && item.DaysMask == _daysMask
            && item.StartMinuteOfDay == _startMinute
            && item.EndMinuteOfDay == _endMinute) == true;

    private void DayToggle_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string tag || !int.TryParse(tag, out var day))
        {
            return;
        }

        if ((sender as ToggleButton)?.IsChecked == true)
        {
            _daysMask |= 1 << day;
        }
        else
        {
            _daysMask &= ~(1 << day);
        }

        UpdateEditorView();
    }

    private void PresetDays_Click(object sender, RoutedEventArgs e)
    {
        _daysMask = ((sender as FrameworkElement)?.Tag as string) switch
        {
            "weekdays" => (int)(DaysOfWeekMask.Monday | DaysOfWeekMask.Tuesday | DaysOfWeekMask.Wednesday
                | DaysOfWeekMask.Thursday | DaysOfWeekMask.Friday),
            "weekends" => (int)(DaysOfWeekMask.Saturday | DaysOfWeekMask.Sunday),
            _ => (int)DaysOfWeekMask.All
        };

        UpdateEditorView();
    }

    private void StartUp_Click(object sender, RoutedEventArgs e) => ShiftStart(LimiterConstants.RecurringStepMinutes);

    private void StartDown_Click(object sender, RoutedEventArgs e) => ShiftStart(-LimiterConstants.RecurringStepMinutes);

    private void EndUp_Click(object sender, RoutedEventArgs e) => ShiftEnd(LimiterConstants.RecurringStepMinutes);

    private void EndDown_Click(object sender, RoutedEventArgs e) => ShiftEnd(-LimiterConstants.RecurringStepMinutes);

    // Колесо над любым элементом степпера крутит время на шаг и не отдает событие родительскому ScrollViewer.
    private void EditorStart_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        ShiftStart(e.Delta > 0 ? LimiterConstants.RecurringStepMinutes : -LimiterConstants.RecurringStepMinutes);
        e.Handled = true;
    }

    private void EditorEnd_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0)
        {
            return;
        }

        ShiftEnd(e.Delta > 0 ? LimiterConstants.RecurringStepMinutes : -LimiterConstants.RecurringStepMinutes);
        e.Handled = true;
    }

    private void ShiftStart(int delta) =>
        SetStart(((_startMinute + delta) % MinutesPerDay + MinutesPerDay) % MinutesPerDay);

    private void ShiftEnd(int delta) =>
        SetEnd(((_endMinute + delta) % MinutesPerDay + MinutesPerDay) % MinutesPerDay);

    private void SetStart(int minute)
    {
        _startMinute = Math.Clamp(minute, 0, MaxStartMinute);
        UpdateEditorView();
    }

    private void SetEnd(int minute)
    {
        _endMinute = Math.Clamp(minute, 0, MaxStartMinute);
        UpdateEditorView();
    }

    private void Template_Click(object sender, RoutedEventArgs e)
    {
        if (((sender as FrameworkElement)?.Tag as string) == "allday")
        {
            _startMinute = 0;
            _endMinute = 0;
        }
        else
        {
            _startMinute = 22 * 60;
            _endMinute = 7 * 60;
        }

        UpdateEditorView();
    }

    private async void SaveRule_Click(object sender, RoutedEventArgs e)
    {
        if (_daysMask == 0 || Host is not { } host)
        {
            return;
        }

        if (HasDuplicateRule(host))
        {
            ShowEditorWarning(L("ScheduleHintDuplicate"));
            return;
        }

        SaveRuleButton.IsEnabled = false;

        try
        {
            if (_editingRuleId is { } ruleId)
            {
                var rule = host.Snapshot?.RecurringRules.FirstOrDefault(item => item.Id == ruleId);
                await host.UpdateRecurringRuleAsync(ruleId, _daysMask, _startMinute, _endMinute, rule?.Enabled ?? true);
            }
            else
            {
                await host.AddRecurringRuleAsync(_daysMask, _startMinute, _endMinute);
            }

            CloseEditor();
            Tick(DateTimeOffset.UtcNow);
            ScheduleRefresh();
        }
        finally
        {
            SaveRuleButton.IsEnabled = _daysMask != 0;
        }
    }

    private void EditorCancel_Click(object sender, RoutedEventArgs e) => CloseEditor();

    private async void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        if (_editingRuleId is not { } ruleId || Host is not { } host)
        {
            return;
        }

        CloseEditor();
        await host.DeleteRecurringRuleAsync(ruleId);
        Tick(DateTimeOffset.UtcNow);
        ScheduleRefresh();
    }

    private async void RuleSwitch_Click(object sender, RoutedEventArgs e) =>
        await ToggleRuleAsync(sender);

    /// <summary>
    /// Клик по переключателю строки. Целевое действие определяется по живому состоянию строки,
    /// а не по устаревшему снимку службы; повторный вход на время await блокируется.
    /// </summary>
    private async Task ToggleRuleAsync(object? sender)
    {
        var ruleId = RuleIdFromSender(sender);
        if (ruleId is null || Host is not { } host || !_togglingRuleIds.Add(ruleId))
        {
            return;
        }

        try
        {
            var row = _ruleRows.FirstOrDefault(item => item.RuleId == ruleId);
            if (row is null)
            {
                return;
            }

            var rule = host.Snapshot?.RecurringRules.FirstOrDefault(item => item.Id == ruleId);
            var nowUtc = DateTimeOffset.UtcNow;

            if (!row.IsEnabled)
            {
                row.ApplyEnabled(true);
                HoldOptimisticState(ruleId);
                await host.ToggleRecurringRuleAsync(ruleId, true);
            }
            else if (row.PendingKind == PendingRuleChangeKind.Disable)
            {
                row.ClearPending();
                HoldOptimisticState(ruleId);
                await host.CancelRecurringRulePendingAsync(ruleId);
            }
            else if (row.PendingKind is null)
            {
                var immediate = host.IsOffline
                    || (host.IsPassive && !host.IsProtectionActive)
                    || (rule is not null && RecurringScheduleEvaluator.IsInGracePeriod(rule, nowUtc));

                if (immediate)
                {
                    row.ApplyEnabled(false);
                }
                else
                {
                    var weakeningDelayHours = host.Snapshot?.ScheduleWeakeningDelayHours
                        ?? LimiterConstants.RecurringWeakeningDelayHours;
                    row.ShowPending(
                        PendingRuleChangeKind.Disable,
                        nowUtc.AddHours(weakeningDelayHours),
                        nowUtc);
                }

                HoldOptimisticState(ruleId);
                await host.ToggleRecurringRuleAsync(ruleId, false);
            }
            else
            {
                return;
            }

            ScheduleRefresh();
        }
        finally
        {
            _togglingRuleIds.Remove(ruleId);
        }
    }

    private async void RuleCancelPending_Click(object sender, RoutedEventArgs e)
    {
        var ruleId = RuleIdFromSender(sender);
        if (ruleId is null || Host is not { } host)
        {
            return;
        }

        _ruleRows.FirstOrDefault(row => row.RuleId == ruleId)?.ClearPending();
        HoldOptimisticState(ruleId);
        await host.CancelRecurringRulePendingAsync(ruleId);
        ScheduleRefresh();
    }

    /// <summary>Держит ожидаемое состояние строки, пока снимок службы его не подтвердит.</summary>
    private void HoldOptimisticState(string ruleId) =>
        _optimisticUntil[ruleId] = DateTimeOffset.UtcNow.AddMilliseconds(OptimisticWindowMs);

    /// <summary>
    /// Снимок службы приходит асинхронно: повторный тик через короткую паузу показывает
    /// фактическое состояние карточки, не дожидаясь следующего секундного обновления.
    /// </summary>
    private void ScheduleRefresh() => _ = RefreshAfterActionAsync();

    private async Task RefreshAfterActionAsync()
    {
        await Task.Delay(ActionRefreshDelayMs);
        Tick(DateTimeOffset.UtcNow);
    }

    // ---- Переключатель вкл/выкл строки правила ----

    private void RuleSwitch_Loaded(object sender, RoutedEventArgs e)
    {
        // Первое открытие ставит бегунок на место без анимации: он не «прилетает» с левого края.
        if (sender is FrameworkElement root && root.DataContext is RecurringRuleRow row)
        {
            ApplyRuleSwitch(root, row.IsEnabled, animate: false);
        }
    }

    private void RuleSwitch_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        // Раскладка сообщает точную ширину трека: позиция бегунка пересчитывается без анимации.
        if (sender is FrameworkElement root && root.ActualWidth > 0 && root.DataContext is RecurringRuleRow row)
        {
            ApplyRuleSwitch(root, row.IsEnabled, animate: false);
        }
    }

    private void OnRuleRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RecurringRuleRow.IsEnabled) || sender is not RecurringRuleRow row)
        {
            return;
        }

        if (FindRuleSwitch(row) is { } root)
        {
            ApplyRuleSwitch(root, row.IsEnabled, animate: true);
        }
    }

    private FrameworkElement? FindRuleSwitch(RecurringRuleRow row) =>
        RulesList.ItemContainerGenerator.ContainerFromItem(row) is DependencyObject container
            ? FindByName<Button>(container, RuleSwitchRootName)
            : null;

    private static T? FindByName<T>(DependencyObject root, string name)
        where T : FrameworkElement
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();

            if (current is T element && string.Equals(element.Name, name, StringComparison.Ordinal))
            {
                return element;
            }

            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(current); index++)
            {
                pending.Enqueue(VisualTreeHelper.GetChild(current, index));
            }
        }

        return null;
    }

    private static T? FindByTag<T>(DependencyObject root, string tag)
        where T : FrameworkElement
    {
        var pending = new Queue<DependencyObject>();
        pending.Enqueue(root);

        while (pending.Count > 0)
        {
            var current = pending.Dequeue();

            if (current is T element && element.Tag is string value && value == tag)
            {
                return element;
            }

            for (var index = 0; index < VisualTreeHelper.GetChildrenCount(current); index++)
            {
                pending.Enqueue(VisualTreeHelper.GetChild(current, index));
            }
        }

        return null;
    }

    /// <summary>
    /// Ставит бегунок в позицию «Вкл»/«Выкл» и перекрашивает трек.
    /// При animate=false все значения выставляются мгновенно: без «перелёта» при первом показе.
    /// </summary>
    private static void ApplyRuleSwitch(FrameworkElement root, bool isOn, bool animate)
    {
        if (root is not Button
            || FindByTag<Border>(root, RuleSwitchTrackTag) is not { } track
            || FindByTag<Border>(root, RuleSwitchThumbTag) is not { } thumb
            || thumb.RenderTransform is not TranslateTransform shift)
        {
            return;
        }

        var duration = animate ? TimeSpan.FromMilliseconds(RuleSwitchSlideDurationMs) : TimeSpan.Zero;

        AnimateBrushColor(
            track,
            Border.BackgroundProperty,
            ThemeColor(isOn ? "AccentSubtleBrush" : "SurfaceElevatedBrush"),
            duration);
        AnimateBrushColor(
            track,
            Border.BorderBrushProperty,
            ThemeColor(isOn ? "AccentPrimaryBrush" : "ControlBorderBrush"),
            duration);
        AnimateBrushColor(
            thumb,
            Border.BackgroundProperty,
            ThemeColor(isOn ? "AccentPrimaryBrush" : "TextPrimaryBrush"),
            duration);

        var trackWidth = root.ActualWidth > 0 ? root.ActualWidth : root.Width;
        var target = isOn
            ? Math.Max(RuleSwitchThumbInsetPx, trackWidth - RuleSwitchThumbInsetPx - thumb.Width)
            : RuleSwitchThumbInsetPx;

        SlideThumb(shift, target, duration);
    }

    private static Color ThemeColor(string key) =>
        ThemeResources.GetBrush(key) is SolidColorBrush brush ? brush.Color : Colors.Transparent;

    private static void AnimateBrushColor(
        Border element, DependencyProperty property, Color target, TimeSpan duration)
    {
        var current = element.GetValue(property) is SolidColorBrush existing ? existing.Color : target;
        var brush = new SolidColorBrush(current);
        element.SetValue(property, brush);

        if (duration <= TimeSpan.Zero)
        {
            brush.Color = target;
            return;
        }

        var animation = new ColorAnimation(target, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        animation.Completed += (_, _) =>
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = target;
        };

        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    private static void SlideThumb(TranslateTransform shift, double target, TimeSpan duration)
    {
        var current = shift.X;
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.X = current;

        if (duration <= TimeSpan.Zero)
        {
            shift.X = target;
            return;
        }

        var slide = new DoubleAnimation(target, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        slide.Completed += (_, _) =>
        {
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.X = target;
        };

        shift.BeginAnimation(TranslateTransform.XProperty, slide);
    }

    /// <summary>
    /// Идентификатор правила строки: приходит через Tag элемента DataTemplate,
    /// поэтому обработчик не зависит от DataContext и работает для любой вложенности.
    /// </summary>
    private static string? RuleIdFromSender(object? sender)
    {
        if (sender is not FrameworkElement element)
        {
            return null;
        }

        if (element.Tag is string { Length: > 0 } tag)
        {
            return tag;
        }

        return element.DataContext is RecurringRuleRow row ? row.RuleId : null;
    }

    // ---- Разовые блокировки ----

    private void BlockTomorrow_Click(object sender, RoutedEventArgs e) => Host?.ShowTomorrowBlockConfirmation();

    private void PickDate_Click(object sender, RoutedEventArgs e) => Host?.OpenCustomDateDialog();

    private async void RemoveOneOff_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not OneOffBlockRow row
            || !row.CanRemove
            || Host is not { } host)
        {
            return;
        }

        await host.RemoveOneOffBlockAsync(row.PeriodId);
        Tick(DateTimeOffset.UtcNow);
    }
}
