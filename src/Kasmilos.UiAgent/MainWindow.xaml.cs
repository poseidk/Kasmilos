using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Controls;
using Kasmilos.UiAgent.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;

namespace Kasmilos.UiAgent;

/// <summary>
/// Главное окно UiAgent: статус, суточный лимит, блокировки и настройки.
/// Пока служба остановлена, окно работает в оффлайн-режиме и пишет состояние напрямую в state.bin.
/// </summary>
public partial class MainWindow : Window, IScheduleModalHost
{
    private const int SnapshotFreshnessSeconds = 6;
    private const int InstantBlockMinuteStep = 5;

    /// <summary>Верхняя граница быстрой блокировки: 24 часа.</summary>
    private const int QuickBlockMaxMinutes = 24 * 60;

    /// <summary>Пресет «До утра» не целится в ближайшие 07:00, если до них меньше 30 минут.</summary>
    private const int QuickBlockMorningThresholdMinutes = 30;

    /// <summary>Сколько регулярных правил помещается в сводку карточки «Расписание».</summary>
    private const int ScheduleShownRules = 3;

    /// <summary>Ближайшее событие внутри суток выделяется акцентом.</summary>
    private const int ScheduleAccentWindowHours = 24;

    /// <summary>Длительность сеанса показывается только начиная с 5 минут.</summary>
    private const int MinVisibleSessionSeconds = 300;

    /// <summary>Сколько верхних игр помещается в пассивную сводку под шкалой.</summary>
    private const int StatusUsageChipLimit = 3;

    /// <summary>
    /// Единая длительность перехода защиты paused &lt;-&gt; active: карточка «Защита», ее слот кнопок,
    /// нижний слот «Статуса» и цвет кнопки быстрой блокировки идут одним кадром.
    /// </summary>
    private const int ProtectionTransitionDurationMs = 240;

    /// <summary>Рабочая высота нижнего слота карточки «Статус»: ровно две строки текста.</summary>
    private const double StatusSlotHeightPx = 38;

    // Плавные переходы двухстрочного слота статуса под линейкой.
    private const int StatusGameFadeMs = 200;
    private const int StatusSessionFadeMs = 200;

    private const int SettingsTabIndicatorDurationMs = 190;
    private const int OverlayFadeInDurationMs = 140;
    private const int OverlayFadeOutDurationMs = 120;

    private readonly PipeClient _pipeClient;
    private readonly RealtekAudioNotifier _audioNotifier;
    private readonly OverlayBannerWindow _bannerWindow;
    private readonly UiSettingsStore _settingsStore;

    private readonly ObservableCollection<CustomFolderRow> _customFolderRows = [];
    private readonly Dictionary<string, CustomFolderRow> _customFolderById = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<AudioDeviceOption> _audioDevices = [];

    private readonly DispatcherTimer _ticker;
    private readonly DispatcherTimer _limitStatusTimer;
    private readonly DispatcherTimer _pendingLimitBannerTimer;
    private readonly DispatcherTimer _previewCountdownTimer;
    private readonly bool _devMode;
    private readonly DevPassiveSimulator _passiveSimulator = new();

    private readonly Dictionary<FrameworkElement, int> _overlayFadeVersions = [];

    private DevRunMode _devRunMode = DevRunMode.Active;
    private bool _devModeSwitching;
    private bool _devSimGameUpdating;
    private int _devModeSwitchVersion;
    private Task _devModeStopTask = Task.CompletedTask;

    private readonly Brush _textSecondaryBrush;
    private readonly Brush _textMutedBrush;
    private readonly Brush _borderDefaultBrush;
    private readonly Brush _successBrush;
    private readonly Brush _warnBrush;
    private readonly Brush _dangerBrush;
    private readonly Brush _okSubtleBrush;
    private readonly Brush _okSubtleBorderBrush;
    private readonly Brush _warnSubtleBrush;
    private readonly Brush _warnSubtleBorderBrush;

    private StateStore? _offlineStore;
    private LimiterState? _offlineState;
    private StatusSnapshot? _snapshot;
    private DateTimeOffset _lastSnapshotAt = DateTimeOffset.MinValue;
    private int _currentLimitMinutes = -1;
    private bool _connected;
    private bool _offlineMode;
    private bool _limitInitialized;
    private bool _limitDirty;
    private bool _updatingSlider;
    private bool _allowClose;
    private bool _startInProgress;
    private bool _startButtonConsumed;
    private int _previewRemainingSeconds;

#if DEV_KILLSWITCH
    private Button? _devForceStopButton;
    private TextBlock? _devForceStopStatusText;
#endif

    private int _instantHours = 1;
    private int _instantMinutes;
    private bool _quickUntilMorning;
    private DateTimeOffset? _quickMorningEndUtc;
    private DateTime _blockStartDate = DateTime.Today;
    private DateTime _blockEndDate = DateTime.Today;
    private int _startMinute = 22 * 60;
    private int _endMinute = 7 * 60;
    private bool _updatingCustomBlockPreset;
    private PendingBlockRequest? _pendingBlock;
    private int? _pendingLimitMinutes;

    private bool _updatingDeviceCombos;
    private bool _updatingAlertModes;
    private SolidColorBrush? _currentLimitFlashBrush;
    private int _currentLimitFlashVersion;
    private int _pendingLimitBannerVersion;
    private bool _pendingLimitBannerActive;
    private bool _pendingLimitHasPending;
    private int _volumePercent = LimiterConstants.DefaultAlertVolumePercent;
    private DateTimeOffset _unlockStatusUntil = DateTimeOffset.MinValue;

    private Guid? _captchaChallengeId;
    private string _captchaExpectedText = string.Empty;
    private string _captchaPreviousText = string.Empty;
    private bool _captchaUpdatingText;
    private bool _captchaSubmitPending;

    // Единое состояние перехода защиты: какие слоты раскрыты и версия текущей анимации.
    private bool? _protectionCardSlotExpanded;
    private bool? _protectionStatusSlotExpanded;
    private bool _protectionTransitionInitialized;
    private int _protectionTransitionVersion;

    // Логический слой, отрисованный слой и версия fade-анимации слота статуса.
    private StatusSlotLayer _statusLayerTarget = StatusSlotLayer.None;
    private StatusSlotLayer _statusLayerRendered = StatusSlotLayer.None;
    private int _statusLayerFadeVersion;
    private bool _activeSessionTarget;
    private int _activeSessionFadeVersion;

    private bool _settingsOpening = true;
    private string _scheduleRulesSignature = string.Empty;

    public MainWindow(
        PipeClient pipeClient,
        RealtekAudioNotifier audioNotifier,
        OverlayBannerWindow bannerWindow,
        UiSettingsStore settingsStore,
        bool devMode = false,
        bool startPassiveDev = false)
    {
        _pipeClient = pipeClient;
        _audioNotifier = audioNotifier;
        _bannerWindow = bannerWindow;
        _settingsStore = settingsStore;
        _devMode = devMode;
        _devRunMode = startPassiveDev ? DevRunMode.Passive : DevRunMode.Active;

        InitializeComponent();

        // В dev-режиме к футеру добавляется моноширинная приставка с версией сборки.
        var appVersion = GetAppVersionText();
        AppTitleDevText.Text = $"(dev, v{appVersion})";
        AppTitleDevText.Visibility = _devMode ? Visibility.Visible : Visibility.Collapsed;
        Title = _devMode ? $"Kasmilos (dev, v{appVersion})" : "Kasmilos";

        AppVersionText.Text = L("SettingsUpdatesCurrent", GetAppVersionText());

        // Четыре вкладки шире трех: короткая подпись громкости не наезжает на переключатель вкладок.
        VolumeLabelText.Text = L("SettingsVolumeShort");

        _textSecondaryBrush = ThemeResources.GetBrush("TextSecondaryBrush");
        _textMutedBrush = ThemeResources.GetBrush("TextMutedBrush");
        _borderDefaultBrush = ThemeResources.GetBrush("BorderDefaultBrush");
        _successBrush = ThemeResources.GetBrush("StatusOkBrush");
        _warnBrush = ThemeResources.GetBrush("StatusWarningBrush");
        _dangerBrush = ThemeResources.GetBrush("StatusDangerBrush");
        _okSubtleBrush = ThemeResources.GetBrush("StatusOkSubtleBrush");
        _okSubtleBorderBrush = ThemeResources.GetBrush("StatusOkSubtleBorderBrush");
        _warnSubtleBrush = ThemeResources.GetBrush("StatusWarningSubtleBrush");
        _warnSubtleBorderBrush = ThemeResources.GetBrush("StatusWarningSubtleBorderBrush");

        CustomFoldersList.ItemsSource = _customFolderRows;

        CustomBlockCalendar.DisplayDate = DateTime.Today;
        CustomBlockCalendar.BlackoutDates.Add(new CalendarDateRange(DateTime.MinValue, DateTime.Today.AddDays(-1)));
        CustomBlockCalendar.SelectedDate = DateTime.Today;

        UpdateCustomBlockInfo();
        RefreshQuickBlockCard();

        ApplyCalendarLanguage();

        // Смена языка из капсулы или passive-настроек перерисовывает C#-тексты окна.
        LocalizationManager.Current.LanguageChanged += OnLocalizationChanged;
        Closed += (_, _) => LocalizationManager.Current.LanguageChanged -= OnLocalizationChanged;

        _ticker = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _ticker.Tick += (_, _) => OnTick();
        _ticker.Start();

        _limitStatusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _limitStatusTimer.Tick += (_, _) =>
        {
            _limitStatusTimer.Stop();
            LimitStatusText.Visibility = Visibility.Collapsed;
        };

        _pendingLimitBannerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3500) };
        _pendingLimitBannerTimer.Tick += (_, _) => EndPendingLimitBanner();

        _previewCountdownTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _previewCountdownTimer.Tick += (_, _) => OnPreviewCountdownTick();

        _pipeClient.ConnectionChanged += OnConnectionChanged;
        _pipeClient.EmergencyChallengeReceived += OnEmergencyChallengeReceived;
        _pipeClient.EmergencyUnlockResultReceived += OnEmergencyUnlockResultReceived;

        // Капча вводится только вручную: блокируем вставку на уровне DataObject и команд редактора.
        System.Windows.DataObject.AddPastingHandler(CaptchaAnswerBox, OnCaptchaPaste);
        CommandManager.AddPreviewExecutedHandler(CaptchaAnswerBox, OnCaptchaPreviewExecuted);

        SetConnectionState(_pipeClient.IsConnected);

#if DEV_KILLSWITCH
        BuildDevForceStopControls();
#endif

        InitializeDevMode();
        EnsurePrimaryAudioDevice();
    }

    private StateStore OfflineStore => _offlineStore ??= new StateStore(NullLogger<StateStore>.Instance);

    /// <summary>Оффлайн-режим: нет соединения и служба действительно остановлена (не просто еще не подключились).</summary>
    internal bool IsOfflineMode =>
        !IsPassiveSimulation && !_connected && !ServiceStatusHelper.IsServiceRunningCached();

    /// <summary>Снимок, который окно показывает сейчас, включая passive-симуляцию; null до первого рендера.</summary>
    internal StatusSnapshot? CurrentSnapshot => _snapshot;

    /// <summary>Любой рендер снимка, в том числе из DevPassiveSimulator: трей берет состояние отсюда.</summary>
    internal event EventHandler<StatusSnapshot>? SnapshotRendered;

    /// <summary>Готовит окно к завершению приложения (крестик вместо этого только скрывает его).</summary>
    public void PrepareForShutdown()
    {
        _allowClose = true;
        _ticker.Stop();
        _limitStatusTimer.Stop();
        _pendingLimitBannerTimer.Stop();
        _previewCountdownTimer.Stop();

        System.Windows.DataObject.RemovePastingHandler(CaptchaAnswerBox, OnCaptchaPaste);
        CommandManager.RemovePreviewExecutedHandler(CaptchaAnswerBox, OnCaptchaPreviewExecuted);

        _pipeClient.ConnectionChanged -= OnConnectionChanged;
        _pipeClient.EmergencyChallengeReceived -= OnEmergencyChallengeReceived;
        _pipeClient.EmergencyUnlockResultReceived -= OnEmergencyUnlockResultReceived;
    }

    /// <summary>
    /// Немедленно останавливает тестовый отсчет «Настроек», чтобы он не спорил с реальными оповещениями.
    /// </summary>
    public void CancelPreviewAlerts() => _previewCountdownTimer.Stop();

    public void SetConnectionState(bool connected)
    {
        // В passive-симуляции состояние приходит из временного файла, а не из pipe.
        if (IsPassiveSimulation)
        {
            return;
        }

        _connected = connected;

        if (connected)
        {
            _offlineMode = false;
            _offlineState = null;
        }

        UpdateProtectionIndicators();
    }

    public void ApplySnapshot(StatusSnapshot snapshot)
    {
        // Снимки живой службы игнорируются в passive-симуляции: источники не смешиваются.
        if (IsPassiveSimulation)
        {
            return;
        }

        _lastSnapshotAt = DateTimeOffset.UtcNow;
        _offlineMode = false;
        _offlineState = null;
        RenderSnapshot(snapshot);
    }

    // ---- Плавное появление и скрытие модальных оверлеев ----

    /// <summary>Показывает оверлей быстрым затуханием; версия гасит гонки при частых открытиях.</summary>
    private void ShowOverlay(FrameworkElement overlay)
    {
        var version = NextOverlayFadeVersion(overlay);

        overlay.BeginAnimation(OpacityProperty, null);
        overlay.Opacity = 0;
        overlay.Visibility = Visibility.Visible;

        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(OverlayFadeInDurationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        fade.Completed += (_, _) =>
        {
            if (!IsOverlayFadeCurrent(overlay, version))
            {
                return;
            }

            overlay.BeginAnimation(OpacityProperty, null);
            overlay.Opacity = 1;
        };

        overlay.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Скрывает оверлей затуханием; Visibility сбрасывается только после анимации.</summary>
    private void HideOverlay(FrameworkElement overlay)
    {
        if (overlay.Visibility != Visibility.Visible)
        {
            overlay.Opacity = 0;
            return;
        }

        var version = NextOverlayFadeVersion(overlay);
        var from = overlay.Opacity;

        var fade = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(OverlayFadeOutDurationMs))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };

        fade.Completed += (_, _) =>
        {
            if (!IsOverlayFadeCurrent(overlay, version))
            {
                return;
            }

            overlay.BeginAnimation(OpacityProperty, null);
            overlay.Opacity = 0;
            overlay.Visibility = Visibility.Collapsed;
        };

        overlay.BeginAnimation(OpacityProperty, fade);
    }

    private int NextOverlayFadeVersion(FrameworkElement overlay)
    {
        var version = _overlayFadeVersions.TryGetValue(overlay, out var current) ? current + 1 : 1;
        _overlayFadeVersions[overlay] = version;
        return version;
    }

    private bool IsOverlayFadeCurrent(FrameworkElement overlay, int version) =>
        _overlayFadeVersions.TryGetValue(overlay, out var current) && current == version;

    /// <summary>
    /// Версия берется из метаданных сборки: информационная версия без суффикса «+gitHash»,
    /// а при ее отсутствии - AssemblyName.Version в формате Major.Minor.Build.
    /// </summary>
    private static string GetAppVersionText()
    {
        var assembly = typeof(MainWindow).Assembly;

        var informational = assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;

        if (!string.IsNullOrWhiteSpace(informational))
        {
            var plusIndex = informational.IndexOf('+', StringComparison.Ordinal);
            var value = plusIndex >= 0 ? informational[..plusIndex] : informational;

            if (Version.TryParse(value, out var parsed))
            {
                return $"{parsed.Major}.{parsed.Minor}.{Math.Max(0, parsed.Build)}";
            }

            return value;
        }

        var version = assembly.GetName().Version;
        return version is null
            ? "0.9.0"
            : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }

    /// <summary>Esc закрывает верхний открытый оверлей через ту же анимацию затухания.</summary>
    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        // Открытый выпадающий список сам обрабатывает Esc.
        if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox { IsDropDownOpen: true })
        {
            return;
        }

        if (EmergencyCaptchaOverlay.Visibility == Visibility.Visible)
        {
            HideEmergencyCaptcha();
        }
        else if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            HideOverlay(SettingsOverlay);
        }
        else if (ConfirmOverlay.Visibility == Visibility.Visible)
        {
            CloseConfirmation();
        }
        else if (ScheduleModalControl.Visibility == Visibility.Visible)
        {
            if (!ScheduleModalControl.HandleEscape())
            {
                HideOverlay(ScheduleModalControl);
            }
        }
        else if (CustomBlockOverlay.Visibility == Visibility.Visible)
        {
            HideOverlay(CustomBlockOverlay);
        }
        else
        {
            return;
        }

        e.Handled = true;
    }

    /// <summary>Открывает нужный экран для проверки верстки (<c>--dev --screen=...</c>).</summary>
    internal void OpenDevScreen(string screen)
    {
        switch (screen.Trim().ToLowerInvariant())
        {
            case "status-active":
                ShowPassiveStatusPreview();
                break;

            case "settings":
            case "settings-notifications":
            case "settings-sound":
            case "settings-test":
                OpenSettings();
                break;

            case "settings-folders":
                OpenSettings();
                SettingsTabFolders.IsChecked = true;
                UpdateFoldersPanel(force: true);
                break;

            case "settings-unlock":
                OpenSettings();
                SettingsTabUnlock.IsChecked = true;
                UpdateMaintenancePanel();
                break;

            case "settings-updates":
                OpenSettings();
                SettingsTabUpdates.IsChecked = true;
                break;

            case "planned":
            case "planned-blocks":
                OpenScheduleModal();
                break;

            case "confirm":
            case "block-confirm":
                ShowTomorrowBlockConfirmation();
                break;

            case "custom":
            case "custom-block":
                OpenCustomBlockOverlay();
                break;

            case "captcha":
                OpenEmergencyCaptcha();
                break;

            case "banner-limit":
            case "banner-0min":
                ShowAlertPreview(AlertKinds.LimitReached);
                break;

            case "banner-1min":
            case "banner-final":
                ShowAlertPreview(AlertKinds.Warn1Min);
                break;
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;

            if (!IsProtectionActive())
            {
                if (System.Windows.Application.Current is App app)
                {
                    app.ShutdownApplication();
                }
                else
                {
                    PrepareForShutdown();
                    System.Windows.Application.Current?.Shutdown();
                }
            }
            else
            {
                Hide();
            }
        }

        base.OnClosing(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || IsInsideButton(e.OriginalSource as DependencyObject))
        {
            return;
        }

        DragMove();
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is System.Windows.Controls.Primitives.ButtonBase)
            {
                return true;
            }

            source = VisualTreeHelper.GetParent(source);
        }

        return false;
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState.Minimized;

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    /// <summary>Клип повторяет скругление рамки окна: затемнения оверлеев не выходят острыми углами.</summary>
    private void RootGrid_SizeChanged(object sender, SizeChangedEventArgs e) =>
        RootClip.Rect = new Rect(0, 0, RootGrid.ActualWidth, RootGrid.ActualHeight);

    private void OnConnectionChanged(object? sender, bool connected) =>
        Dispatcher.InvokeAsync(() => SetConnectionState(connected));

    private void OnTick()
    {
        var nowUtc = DateTimeOffset.UtcNow;

        // Passive-симуляция ведет себя как живая служба: сеанс и остаток тикают каждую секунду.
        if (IsPassiveSimulation)
        {
            _passiveSimulator.Advance(TimeSpan.FromSeconds(1));

            // Исчерпанный лимит закрывает симулируемую игру - переключатель sim_g должен это отражать.
            if (DevSimGameButton.IsChecked != _passiveSimulator.IsGameRunning)
            {
                SyncDevSimGameToggle();
            }

            _lastSnapshotAt = nowUtc;
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }

        RefreshOfflineMode();
        UpdateProtectionIndicators();
        UpdateBlocksCard();
        ScheduleModalControl.Tick(nowUtc);
        UpdateMaintenancePanel();

        if (!_offlineMode
            && _snapshot is not null
            && nowUtc - _lastSnapshotAt > TimeSpan.FromSeconds(SnapshotFreshnessSeconds))
        {
            FuelGauge.HasData = false;
            FuelGauge.GameDay = "-";
            ActiveGamesText.Text = string.Empty;
            ResetStatusSlotInstant();
        }
    }

    /// <summary>
    /// В оффлайн-режиме снимок строится из state.bin и обновляется раз в секунду,
    /// чтобы истекшие блокировки и смена суток отображались без службы.
    /// </summary>
    private void RefreshOfflineMode()
    {
        if (!IsOfflineMode)
        {
            if (!_offlineMode)
            {
                return;
            }

            _offlineMode = false;
            _offlineState = null;
            return;
        }

        _offlineMode = true;

        try
        {
            _offlineState = OfflineStore.Load();
        }
        catch (Exception)
        {
            _offlineState ??= new LimiterState { CurrentGameDay = LimiterState.GetGameDay(DateTime.Now) };
        }

        if (_offlineState is { } state)
        {
            RenderSnapshot(CreateOfflineSnapshot(state));
        }
    }

    private static StatusSnapshot CreateOfflineSnapshot(LimiterState state)
    {
        var nowUtc = DateTimeOffset.UtcNow;
        var limitSeconds = state.DailyLimitMinutes * 60d;
        var remaining = Math.Max(0, limitSeconds - state.PlayedSecondsToday);
        var activeBlockEnd = GetActiveBlockEnd(state, nowUtc);

        return new StatusSnapshot(
            state.DailyLimitMinutes,
            state.PlayedSecondsToday,
            remaining,
            state.GraceRemainingSeconds,
            activeBlockEnd is not null || remaining <= 0,
            activeBlockEnd,
            state.CurrentGameDay,
            IsNtpVerified: false,
            IsAfk: false,
            ActiveGames: [],
            PrimaryActiveGame: null,
            ActiveSessionSeconds: 0,
            PendingLimitMinutes: null,
            PendingLimitApplyAtUtc: null,
            state.BlockedPeriods.ToArray(),
            state.RecurringRules.ToArray(),
            LimiterConstants.DefaultGameRoots,
            state.CustomGameRoots.ToArray(),
            state.PendingFolderRemovals.ToArray(),
            state.MaintenanceUnlockAtUtc,
            state.TodayGameUsageSeconds
                .Where(pair => pair.Value > 0)
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new GameUsageEntry(pair.Key, pair.Value))
                .ToArray(),
            nowUtc);
    }

    private static DateTimeOffset? GetActiveBlockEnd(LimiterState state, DateTimeOffset nowUtc)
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

        return endsAt;
    }

    /// <summary>
    /// Изменение state.bin напрямую (оффлайн). Возвращает false и текст ошибки, если запись не удалась.
    /// </summary>
    private bool TryUpdateOfflineState(Action<LimiterState> mutate, out string error)
    {
        error = string.Empty;

        try
        {
            var store = OfflineStore;
            var state = store.Load();
            mutate(state);

            if (!store.Save(state))
            {
                error = L("ErrorSaveState");
                return false;
            }

            _offlineState = state;
            RenderSnapshot(CreateOfflineSnapshot(state));
            return true;
        }
        catch (Exception ex)
        {
            error = L("ErrorMutateState", ex.Message);
            return false;
        }
    }

    private void RenderSnapshot(StatusSnapshot snapshot)
    {
        _snapshot = snapshot;
        SnapshotRendered?.Invoke(this, snapshot);

        FuelGauge.ApplyStatus(
            snapshot.DailyLimitMinutes,
            snapshot.RemainingSeconds,
            snapshot.IsCurrentlyBlocked,
            hasData: !_offlineMode,
            FormatGameDay(snapshot.CurrentGameDay));

        var primaryGame = _offlineMode
            ? null
            : string.IsNullOrWhiteSpace(snapshot.PrimaryActiveGame) && snapshot.ActiveGames.Count > 0
                ? Path.GetFileNameWithoutExtension(snapshot.ActiveGames[0])
                : snapshot.PrimaryActiveGame;

        UpdateStatusSlot(snapshot, primaryGame);

        if (_offlineMode)
        {
            CurrentLimitText.Text = L("LimitCurrentOffline", LocalizedFormatting.Minutes(snapshot.DailyLimitMinutes));
        }
        else
        {
            CurrentLimitText.Text = L("LimitCurrent", LocalizedFormatting.Minutes(snapshot.DailyLimitMinutes));
        }

        UpdatePendingLimit(snapshot);

        UpdateLimitSlider(snapshot.DailyLimitMinutes);
        UpdateBlocksCard();
        ScheduleModalControl.Tick(DateTimeOffset.UtcNow);
        UpdateFoldersPanel();
        UpdateMaintenancePanel();
        UpdateProtectionIndicators();
    }

    // ---- Слот статуса: активная игра, блокировка дня и пассивная сводка игр ----

    /// <summary>Слой, который занимает двухстрочный слот под шкалой.</summary>
    private enum StatusSlotLayer
    {
        None,
        Game,
        Blocked,
        Usage
    }

    /// <summary>
    /// Слои взаимоисключающие: блокировка дня в приоритете, затем живая игра, затем пассивная сводка.
    /// Переходы идут через fade, поэтому строки не наезжают друг на друга даже в момент смены.
    /// </summary>
    private void UpdateStatusSlot(StatusSnapshot snapshot, string? primaryGame)
    {
        // Строгое правило: пока ядро оффлайн, под шкалой ничего нет. Слот остается резервным по высоте.
        if (_offlineMode)
        {
            SetStatusLayer(StatusSlotLayer.None);
            return;
        }

        var blocked = snapshot.IsCurrentlyBlocked;
        var hasActiveGame = !string.IsNullOrWhiteSpace(primaryGame);
        var showGame = hasActiveGame && !blocked;
        var showSession = showGame && snapshot.ActiveSessionSeconds >= MinVisibleSessionSeconds;

        if (hasActiveGame)
        {
            ActiveGamesText.Text = L("StatusInGame", primaryGame);
        }

        if (showGame)
        {
            ActiveSessionText.Text = LocalizedFormatting.ActiveSession(snapshot.ActiveSessionSeconds);
            SetActiveSessionShown(showSession);
        }
        else
        {
            ResetActiveSessionInstant();
        }

        if (blocked)
        {
            UpdateBlockedContent(snapshot);
            SetStatusLayer(StatusSlotLayer.Blocked);
            return;
        }

        if (showGame)
        {
            SetStatusLayer(StatusSlotLayer.Game);
            return;
        }

        // Оффлайн отсекается выше: слот всегда остается пустым, но той же высоты.
        UpdatePassiveUsageContent(snapshot);
        SetStatusLayer(StatusSlotLayer.Usage);
    }

    /// <summary>Исчерпанный дневной лимит дополняется приглушенной сводкой игр, на которые ушло время.</summary>
    private void UpdateBlockedContent(StatusSnapshot snapshot)
    {
        if (snapshot.CurrentBlockEndsAtUtc is { } end)
        {
            // Строка блокировки периода живет как раньше: переносится на две строки слота.
            DayBlockedText.TextWrapping = TextWrapping.Wrap;
            DayBlockedText.Text = L("StatusPeriodBlocked", end.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
            DayBlockedUsageText.Text = string.Empty;
            DayBlockedUsageText.Visibility = Visibility.Collapsed;
            return;
        }

        // Исчерпанный лимит оставляет место под вторую строку со сводкой игр.
        DayBlockedText.TextWrapping = TextWrapping.NoWrap;
        DayBlockedText.Text = L("StatusDailyLimitExhausted", $"{LimiterConstants.ResetHourLocal}:00");

        var summary = FormatUsageSummary(TodayUsageEntries(snapshot));
        DayBlockedUsageText.Text = summary;
        DayBlockedUsageText.Visibility = summary.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Пассивная сводка: мини-чипы верхних игр либо спокойная приглушенная строка.</summary>
    private void UpdatePassiveUsageContent(StatusSnapshot snapshot)
    {
        TodayUsageChipsPanel.Children.Clear();

        var usage = TodayUsageEntries(snapshot);

        if (usage.Count == 0)
        {
            TodayUsageLabelText.Text = L("StatusTodayNoGames", LimiterConstants.ResetHourLocal);
            TodayUsageChipsPanel.Visibility = Visibility.Collapsed;
            TodayUsageMoreText.Text = string.Empty;
            TodayUsageMoreText.Visibility = Visibility.Collapsed;
            return;
        }

        TodayUsageLabelText.Text = L("StatusTodayLabel");
        TodayUsageChipsPanel.Visibility = Visibility.Visible;

        foreach (var entry in usage.Take(StatusUsageChipLimit))
        {
            TodayUsageChipsPanel.Children.Add(CreateUsageChip(entry));
        }

        var hidden = usage.Count - StatusUsageChipLimit;
        TodayUsageMoreText.Text = hidden > 0 ? L("StatusTodayMore", hidden) : string.Empty;
        TodayUsageMoreText.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Игры сегодняшнего дня: сверху самые долгие, имя без пути и расширения.</summary>
    private static List<GameUsageEntry> TodayUsageEntries(StatusSnapshot snapshot) =>
        snapshot.TodayGameUsage
            .Where(entry => entry.Seconds > 0)
            .OrderByDescending(entry => entry.Seconds)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => entry with { Name = GameDisplayName(entry.Name) })
            .ToList();

    private static string GameDisplayName(string name)
    {
        var trimmed = name.Trim();
        return Path.HasExtension(trimmed) ? Path.GetFileNameWithoutExtension(trimmed) : trimmed;
    }

    /// <summary>Компактная строка сводки: «CS2 45м · RDR2 15м · + ещё 2».</summary>
    private static string FormatUsageSummary(IReadOnlyList<GameUsageEntry> usage)
    {
        if (usage.Count == 0)
        {
            return string.Empty;
        }

        var parts = usage
            .Take(StatusUsageChipLimit)
            .Select(entry => $"{entry.Name} {LocalizedFormatting.Playtime(entry.Seconds)}")
            .ToList();

        var hidden = usage.Count - StatusUsageChipLimit;
        if (hidden > 0)
        {
            parts.Add(L("StatusTodayMore", hidden));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>Некликабельный мини-чип игры: только текст в рамке, без обработчиков.</summary>
    private Border CreateUsageChip(GameUsageEntry entry) =>
        new()
        {
            Background = ThemeResources.GetBrush("SurfaceInputBrush"),
            BorderBrush = ThemeResources.GetBrush("BorderSubtleBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = (CornerRadius)FindResource("CornerRadiusBadge"),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(0, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{entry.Name} {LocalizedFormatting.Playtime(entry.Seconds)}",
                FontSize = (double)FindResource("FontSizeCaptionSmall"),
                Foreground = _textSecondaryBrush,
                TextWrapping = TextWrapping.NoWrap
            }
        };

    private void SetStatusLayer(StatusSlotLayer layer)
    {
        if (_statusLayerTarget == layer)
        {
            return;
        }

        _statusLayerTarget = layer;
        var version = ++_statusLayerFadeVersion;
        var current = StatusLayerPanel(_statusLayerRendered);

        if (current is null || current.Visibility != Visibility.Visible)
        {
            _statusLayerRendered = StatusSlotLayer.None;
            ShowStatusLayer(layer, version);
            return;
        }

        var from = TakeSlotOpacity(current);
        var fadeOut = CreateSlotFade(from, 0, StatusGameFadeMs, EasingMode.EaseIn);
        fadeOut.Completed += (_, _) =>
        {
            if (version != _statusLayerFadeVersion)
            {
                return;
            }

            current.Opacity = 1;
            current.BeginAnimation(OpacityProperty, null);
            current.Visibility = Visibility.Collapsed;
            _statusLayerRendered = StatusSlotLayer.None;
            ShowStatusLayer(layer, version);
        };
        current.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void ShowStatusLayer(StatusSlotLayer layer, int version)
    {
        var panel = StatusLayerPanel(layer);
        if (panel is null)
        {
            _statusLayerRendered = StatusSlotLayer.None;
            return;
        }

        panel.BeginAnimation(OpacityProperty, null);
        panel.Opacity = 0;
        panel.Visibility = Visibility.Visible;
        _statusLayerRendered = layer;

        var fade = CreateSlotFade(0, 1, StatusGameFadeMs, EasingMode.EaseOut);
        fade.Completed += (_, _) =>
        {
            if (version != _statusLayerFadeVersion)
            {
                return;
            }

            panel.Opacity = 1;
            panel.BeginAnimation(OpacityProperty, null);
        };
        panel.BeginAnimation(OpacityProperty, fade);
    }

    private FrameworkElement? StatusLayerPanel(StatusSlotLayer layer) => layer switch
    {
        StatusSlotLayer.Game => ActiveGamesPanel,
        StatusSlotLayer.Blocked => DayBlockedPanel,
        StatusSlotLayer.Usage => TodayUsagePanel,
        _ => null
    };

    private void SetActiveSessionShown(bool show)
    {
        if (_activeSessionTarget == show)
        {
            return;
        }

        _activeSessionTarget = show;
        var version = ++_activeSessionFadeVersion;

        if (show)
        {
            var from = ActiveSessionText.Visibility == Visibility.Visible ? TakeSlotOpacity(ActiveSessionText) : 0d;
            ActiveSessionText.BeginAnimation(OpacityProperty, null);
            ActiveSessionText.Opacity = from;
            ActiveSessionText.Visibility = Visibility.Visible;

            var fade = CreateSlotFade(from, 1, StatusSessionFadeMs, EasingMode.EaseOut);
            fade.Completed += (_, _) =>
            {
                if (version != _activeSessionFadeVersion)
                {
                    return;
                }

                ActiveSessionText.Opacity = 1;
                ActiveSessionText.BeginAnimation(OpacityProperty, null);
            };
            ActiveSessionText.BeginAnimation(OpacityProperty, fade);
            return;
        }

        if (ActiveSessionText.Visibility != Visibility.Visible)
        {
            ActiveSessionText.Opacity = 1;
            ActiveSessionText.BeginAnimation(OpacityProperty, null);
            return;
        }

        var current = TakeSlotOpacity(ActiveSessionText);
        var fadeOut = CreateSlotFade(current, 0, StatusSessionFadeMs, EasingMode.EaseIn);
        fadeOut.Completed += (_, _) =>
        {
            if (version != _activeSessionFadeVersion)
            {
                return;
            }

            ActiveSessionText.Opacity = 1;
            ActiveSessionText.BeginAnimation(OpacityProperty, null);
            ActiveSessionText.Visibility = Visibility.Collapsed;
        };
        ActiveSessionText.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void ResetActiveSessionInstant()
    {
        _activeSessionFadeVersion++;
        _activeSessionTarget = false;
        ActiveSessionText.BeginAnimation(OpacityProperty, null);
        ActiveSessionText.Opacity = 1;
        ActiveSessionText.Visibility = Visibility.Collapsed;
    }

    /// <summary>Мгновенный сброс слота статуса: смена источника данных не должна «догонять» старые анимации.</summary>
    private void ResetStatusSlotInstant()
    {
        _statusLayerFadeVersion++;
        _statusLayerTarget = StatusSlotLayer.None;
        _statusLayerRendered = StatusSlotLayer.None;

        foreach (var panel in new FrameworkElement[] { ActiveGamesPanel, DayBlockedPanel, TodayUsagePanel })
        {
            panel.BeginAnimation(OpacityProperty, null);
            panel.Opacity = 1;
            panel.Visibility = Visibility.Collapsed;
        }

        _protectionStatusSlotExpanded = false;
        StatusSlotHost.BeginAnimation(HeightProperty, null);
        StatusSlotHost.BeginAnimation(OpacityProperty, null);
        StatusSlotHost.Height = 0;
        StatusSlotHost.Opacity = 0;

        ResetActiveSessionInstant();
    }
    private static DoubleAnimation CreateSlotFade(double from, double to, int durationMs, EasingMode easingMode) =>
        new(from, to, TimeSpan.FromMilliseconds(durationMs))
        {
            EasingFunction = new CubicEase { EasingMode = easingMode }
        };

    /// <summary>Текущее (анимированное) значение фиксируется как базовое: следующий fade стартует без рывка.</summary>
    private static double TakeSlotOpacity(FrameworkElement element)
    {
        var current = element.Opacity;
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = current;
        return current;
    }

    private static string FormatGameDay(DateOnly day) =>
        day == default ? "-" : day.ToString("dd.MM", CultureInfo.InvariantCulture);

    internal bool IsProtectionActive()
    {
        if (IsPassiveSimulation)
        {
            return _passiveSimulator.IsProtectionActive;
        }

        return !_offlineMode
            && _connected
            && _snapshot is not null
            && DateTimeOffset.UtcNow - _lastSnapshotAt <= TimeSpan.FromSeconds(SnapshotFreshnessSeconds);
    }

    private void UpdateProtectionIndicators()
    {
        var active = IsProtectionActive();
        AnimateProtectionTransition(active, immediate: false);
    }

    /// <summary>
    /// Единственный вход перехода защиты paused &lt;-&gt; active: карточка «Защита», ее слот кнопок,
    /// нижний слот «Статуса» и цвет кнопки быстрой блокировки стартуют в одном кадре с одной
    /// длительностью и одной кривой плавности. Карточка анимируется реальным Height от текущего
    /// ActualHeight до точной целевой высоты, поэтому начало движения не съедается запасом.
    /// </summary>
    private void AnimateProtectionTransition(bool active, bool immediate)
    {
        UpdateGuardShieldVisuals(active);

        if (GuardShieldPanel is null || GuardActionSlot is null || StatusSlotHost is null)
        {
            return;
        }

        var slotNeeded = IsGuardActionSlotNeeded(active);
        var statusExpanded = active;

        var stateChanged = _protectionCardSlotExpanded != slotNeeded
            || _protectionStatusSlotExpanded != statusExpanded;
        var animate = !immediate && _protectionTransitionInitialized && stateChanged;

        _protectionTransitionInitialized = true;
        _protectionCardSlotExpanded = slotNeeded;
        _protectionStatusSlotExpanded = statusExpanded;

        // Состояние не изменилось: не трогаем раскладку, чтобы секундный тик
        // не обрывал еще идущую анимацию.
        if (!stateChanged || immediate)
        {
            if (immediate)
            {
                ApplyProtectionLayout(slotNeeded, statusExpanded);
            }

            UpdateInstantBlockState();
            return;
        }

        var cardStart = GuardShieldPanel.ActualHeight;
        if (!animate || cardStart <= 0)
        {
            ApplyProtectionLayout(slotNeeded, statusExpanded);
            UpdateInstantBlockState();
            return;
        }

        var slotStart = GuardActionSlot.ActualHeight;
        var slotOpacityStart = GuardActionSlot.Opacity;
        var statusStart = StatusSlotHost.ActualHeight;
        var statusOpacityStart = StatusSlotHost.Opacity;

        // Целевую высоту карточки дает сама раскладка: меряем финальное состояние и возвращаемся к старту.
        var cardTarget = MeasureProtectionCardHeight(slotNeeded, statusExpanded);
        var slotTarget = slotNeeded ? GuardActionSlot.ActualHeight : 0d;
        var statusTarget = statusExpanded ? StatusSlotHeightPx : 0d;

        RestoreProtectionStart(cardStart, slotStart, slotOpacityStart, statusStart, statusOpacityStart);

        var version = ++_protectionTransitionVersion;
        var duration = TimeSpan.FromMilliseconds(ProtectionTransitionDurationMs);
        var easing = new CubicEase { EasingMode = EasingMode.EaseInOut };

        var cardAnimation = new DoubleAnimation(cardTarget, duration) { EasingFunction = easing };
        cardAnimation.Completed += (_, _) =>
        {
            if (version != _protectionTransitionVersion)
            {
                return;
            }

            ApplyProtectionLayout(slotNeeded, statusExpanded);
        };

        GuardShieldPanel.BeginAnimation(HeightProperty, cardAnimation);
        GuardActionSlot.BeginAnimation(HeightProperty, new DoubleAnimation(slotTarget, duration) { EasingFunction = easing });
        GuardActionSlot.BeginAnimation(OpacityProperty, new DoubleAnimation(slotNeeded ? 1d : 0d, duration) { EasingFunction = easing });
        StatusSlotHost.BeginAnimation(HeightProperty, new DoubleAnimation(statusTarget, duration) { EasingFunction = easing });
        StatusSlotHost.BeginAnimation(OpacityProperty, new DoubleAnimation(statusExpanded ? 1d : 0d, duration) { EasingFunction = easing });

        // Цвет кнопки быстрой блокировки стартует здесь же, в том же кадре.
        UpdateInstantBlockState();
    }

    private static bool IsGuardActionSlotNeeded(bool active)
    {
#if DEV_KILLSWITCH
        return true;
#else
        return !active;
#endif
    }

    /// <summary>Финальная (неанимированная) раскладка перехода защиты: натуральные высоты и прозрачности.</summary>
    private void ApplyProtectionLayout(bool slotNeeded, bool statusExpanded)
    {
        GuardShieldPanel.BeginAnimation(HeightProperty, null);
        GuardShieldPanel.Height = double.NaN;

        GuardActionSlot.BeginAnimation(HeightProperty, null);
        GuardActionSlot.BeginAnimation(OpacityProperty, null);
        GuardActionSlot.MaxHeight = double.PositiveInfinity;
        GuardActionSlot.Height = double.NaN;
        GuardActionSlot.Opacity = 1;
        GuardActionSlot.Visibility = slotNeeded ? Visibility.Visible : Visibility.Collapsed;

        StatusSlotHost.BeginAnimation(HeightProperty, null);
        StatusSlotHost.BeginAnimation(OpacityProperty, null);
        StatusSlotHost.Height = statusExpanded ? StatusSlotHeightPx : 0d;
        StatusSlotHost.Opacity = statusExpanded ? 1d : 0d;
    }

    private double MeasureProtectionCardHeight(bool slotNeeded, bool statusExpanded)
    {
        ApplyProtectionLayout(slotNeeded, statusExpanded);
        UpdateLayout();
        return GuardShieldPanel.ActualHeight;
    }

    private void RestoreProtectionStart(
        double cardHeight, double slotHeight, double slotOpacity, double statusHeight, double statusOpacity)
    {
        GuardShieldPanel.BeginAnimation(HeightProperty, null);
        GuardShieldPanel.Height = cardHeight;

        GuardActionSlot.BeginAnimation(HeightProperty, null);
        GuardActionSlot.BeginAnimation(OpacityProperty, null);
        GuardActionSlot.Height = slotHeight;
        GuardActionSlot.Opacity = slotOpacity;
        GuardActionSlot.Visibility = Visibility.Visible;

        StatusSlotHost.BeginAnimation(HeightProperty, null);
        StatusSlotHost.BeginAnimation(OpacityProperty, null);
        StatusSlotHost.Height = statusHeight;
        StatusSlotHost.Opacity = statusOpacity;
    }

    private void UpdateGuardShieldVisuals(bool active)
    {
        if (GuardShieldPanel is null)
        {
            return;
        }

        // Рамка карточки защиты: янтарная в паузе и обычная тема в активном режиме.
        GuardShieldPanel.BorderBrush = active ? _borderDefaultBrush : _warnBrush;
        GuardPausedIcon.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        GuardActiveIcon.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        GuardShieldTitle.Text = active ? L("GuardShieldTitleActive") : L("GuardShieldTitlePaused");
        GuardShieldTitle.Foreground = active ? _successBrush : _warnBrush;

        GuardCoreValue.Text = active ? L("GuardCoreOn") : L("GuardCoreOff");
        ApplyPill(GuardCorePill, GuardCoreDot, GuardCoreValue, active);

        var ntpOnline = active && _snapshot?.IsNtpVerified == true;
        GuardNtpValue.Text = ntpOnline ? L("GuardNtpOnline") : L("GuardNtpOffline");
        ApplyPill(GuardNtpPill, GuardNtpDot, GuardNtpValue, ntpOnline);

        StartServiceButton.IsEnabled = !_startInProgress;

        if (active)
        {
            GuardStatusText.Visibility = Visibility.Collapsed;
        }

#if DEV_KILLSWITCH
        StartServiceButton.Visibility = active ? Visibility.Collapsed : Visibility.Visible;
        DevForceStopHost.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
#else
        StartServiceButton.Visibility = Visibility.Visible;
        DevForceStopHost.Visibility = Visibility.Collapsed;
#endif
    }

    private void ApplyPill(Border pill, System.Windows.Shapes.Ellipse dot, TextBlock text, bool ok)
    {
        pill.Background = ok ? _okSubtleBrush : _warnSubtleBrush;
        pill.BorderBrush = ok ? _okSubtleBorderBrush : _warnSubtleBorderBrush;

        var brush = ok ? _successBrush : _warnBrush;
        dot.Fill = brush;
        text.Foreground = brush;
    }

    private void UpdateLimitSlider(int dailyLimitMinutes)
    {
        _currentLimitMinutes = dailyLimitMinutes;

        // Выбор пользователя не перетираем снимком, пока он не применен или не сброшен лимитом.
        if (_limitInitialized && (_limitDirty || Math.Abs(LimitSlider.Value - dailyLimitMinutes) < 0.5))
        {
            UpdateApplyLimitButton();
            return;
        }

        _updatingSlider = true;
        try
        {
            LimitSlider.Value = Math.Clamp(
                dailyLimitMinutes,
                LimiterConstants.MinDailyLimitMinutes,
                LimiterConstants.MaxDailyLimitMinutes);
        }
        finally
        {
            _updatingSlider = false;
        }

        _limitInitialized = true;
        UpdateLimitValueText();
        UpdateApplyLimitButton();
    }

    /// <summary>Подпись значения слайдера: «120 мин» / «120 min» по языку приложения.</summary>
    private void UpdateLimitValueText()
    {
        if (LimitValueText is null)
        {
            return;
        }

        LimitValueText.Text = LocalizedFormatting.Minutes((int)Math.Round(LimitSlider.Value));
    }

    /// <summary>«Применить» активна, только пока значение слайдера отличается от действующего лимита.</summary>
    private void UpdateApplyLimitButton()
    {
        if (ApplyLimitButton is null)
        {
            return;
        }

        var minutes = (int)Math.Round(LimitSlider.Value / 15.0) * 15;
        ApplyLimitButton.IsEnabled = _limitInitialized && minutes != _currentLimitMinutes;
    }

    private void UpdatePendingLimit(StatusSnapshot snapshot)
    {
        if (snapshot.PendingLimitMinutes is int pending && snapshot.PendingLimitApplyAtUtc is { } applyAtUtc)
        {
            _pendingLimitHasPending = true;
            UpdatePendingLimitTexts(pending, applyAtUtc - DateTimeOffset.UtcNow);

            if (_pendingLimitBannerActive)
            {
                return;
            }

            ShowPendingLimitSummaryImmediate();
            return;
        }

        var hadPending = _pendingLimitHasPending || _pendingLimitBannerActive;
        _pendingLimitHasPending = false;

        if (!hadPending)
        {
            return;
        }

        HidePendingLimitIndicator();
    }

    private void UpdatePendingLimitTexts(int pendingMinutes, TimeSpan remaining)
    {
        var relative = LocalizedFormatting.Relative(remaining);
        PendingLimitCompactText.Text = L("LimitPendingCompact", pendingMinutes, relative);
        PendingLimitBannerText.Text = L("LimitPendingScheduled", relative);
    }

    private void ShowPendingLimitSummaryImmediate()
    {
        ++_pendingLimitBannerVersion;

        if (PendingLimitBannerText.Visibility == Visibility.Visible)
        {
            PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
            PendingLimitBannerText.Opacity = 0;
            PendingLimitBannerText.Visibility = Visibility.Collapsed;
        }

        if (LimitSummaryLayer.Visibility != Visibility.Visible || LimitSummaryLayer.Opacity < 0.999)
        {
            LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
            LimitSummaryLayer.Opacity = 1;
            LimitSummaryLayer.Visibility = Visibility.Visible;
        }

        if (PendingLimitCompactText.Visibility != Visibility.Visible || PendingLimitCompactText.Opacity < 0.999)
        {
            PendingLimitCompactText.BeginAnimation(OpacityProperty, null);
            PendingLimitCompactText.Opacity = 1;
            PendingLimitCompactText.Visibility = Visibility.Visible;
        }
    }

    private void BeginPendingLimitBanner(int pendingMinutes, DateTimeOffset applyAtUtc)
    {
        _pendingLimitHasPending = true;
        _pendingLimitBannerActive = true;
        _pendingLimitBannerTimer.Stop();

        UpdatePendingLimitTexts(pendingMinutes, applyAtUtc - DateTimeOffset.UtcNow);

        var version = ++_pendingLimitBannerVersion;

        if (LimitSummaryLayer.Visibility == Visibility.Visible)
        {
            var from = LimitSummaryLayer.Opacity;
            LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
            LimitSummaryLayer.Opacity = from;
            var fadeOut = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (version != _pendingLimitBannerVersion)
                {
                    return;
                }

                LimitSummaryLayer.Visibility = Visibility.Collapsed;
            };
            LimitSummaryLayer.BeginAnimation(OpacityProperty, fadeOut);
        }
        else
        {
            LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
            LimitSummaryLayer.Opacity = 0;
        }

        var bannerFrom = PendingLimitBannerText.Visibility == Visibility.Visible
            ? PendingLimitBannerText.Opacity
            : 0d;
        PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
        PendingLimitBannerText.Opacity = bannerFrom;
        PendingLimitBannerText.Visibility = Visibility.Visible;

        var fadeIn = new DoubleAnimation(bannerFrom, 1, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeIn.Completed += (_, _) =>
        {
            if (version != _pendingLimitBannerVersion)
            {
                return;
            }

            PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
            PendingLimitBannerText.Opacity = 1;
        };
        PendingLimitBannerText.BeginAnimation(OpacityProperty, fadeIn);

        _pendingLimitBannerTimer.Start();
    }

    private void EndPendingLimitBanner()
    {
        _pendingLimitBannerTimer.Stop();

        if (!_pendingLimitBannerActive)
        {
            return;
        }

        var version = ++_pendingLimitBannerVersion;

        var from = PendingLimitBannerText.Opacity;
        PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
        PendingLimitBannerText.Opacity = from;
        var fadeOut = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fadeOut.Completed += (_, _) =>
        {
            if (version != _pendingLimitBannerVersion)
            {
                return;
            }

            PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
            PendingLimitBannerText.Opacity = 0;
            PendingLimitBannerText.Visibility = Visibility.Collapsed;

            if (!_pendingLimitHasPending)
            {
                _pendingLimitBannerActive = false;
                return;
            }

            PendingLimitCompactText.BeginAnimation(OpacityProperty, null);
            PendingLimitCompactText.Opacity = 1;
            PendingLimitCompactText.Visibility = Visibility.Visible;

            LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
            LimitSummaryLayer.Opacity = 0;
            LimitSummaryLayer.Visibility = Visibility.Visible;
            var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeIn.Completed += (_, _) =>
            {
                if (version != _pendingLimitBannerVersion)
                {
                    return;
                }

                LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
                LimitSummaryLayer.Opacity = 1;
                _pendingLimitBannerActive = false;
            };
            LimitSummaryLayer.BeginAnimation(OpacityProperty, fadeIn);
        };
        PendingLimitBannerText.BeginAnimation(OpacityProperty, fadeOut);
    }

    private void HidePendingLimitIndicator()
    {
        _pendingLimitBannerTimer.Stop();

        var bannerWasVisible = PendingLimitBannerText.Visibility == Visibility.Visible;
        _pendingLimitBannerActive = false;
        var version = ++_pendingLimitBannerVersion;

        if (bannerWasVisible)
        {
            PendingLimitCompactText.BeginAnimation(OpacityProperty, null);
            PendingLimitCompactText.Opacity = 1;
            PendingLimitCompactText.Visibility = Visibility.Collapsed;

            var from = PendingLimitBannerText.Opacity;
            PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
            PendingLimitBannerText.Opacity = from;
            var fadeOut = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(200))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (version != _pendingLimitBannerVersion)
                {
                    return;
                }

                PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
                PendingLimitBannerText.Opacity = 0;
                PendingLimitBannerText.Visibility = Visibility.Collapsed;

                LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
                LimitSummaryLayer.Opacity = 0;
                LimitSummaryLayer.Visibility = Visibility.Visible;
                var fadeIn = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                };
                fadeIn.Completed += (_, _) =>
                {
                    if (version != _pendingLimitBannerVersion)
                    {
                        return;
                    }

                    LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
                    LimitSummaryLayer.Opacity = 1;
                };
                LimitSummaryLayer.BeginAnimation(OpacityProperty, fadeIn);
            };
            PendingLimitBannerText.BeginAnimation(OpacityProperty, fadeOut);
            return;
        }

        if (PendingLimitCompactText.Visibility == Visibility.Visible)
        {
            var from = PendingLimitCompactText.Opacity;
            PendingLimitCompactText.BeginAnimation(OpacityProperty, null);
            PendingLimitCompactText.Opacity = from;
            var fadeOut = new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(220))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fadeOut.Completed += (_, _) =>
            {
                if (version != _pendingLimitBannerVersion)
                {
                    return;
                }

                PendingLimitCompactText.BeginAnimation(OpacityProperty, null);
                PendingLimitCompactText.Opacity = 1;
                PendingLimitCompactText.Visibility = Visibility.Collapsed;
            };
            PendingLimitCompactText.BeginAnimation(OpacityProperty, fadeOut);
        }

        if (LimitSummaryLayer.Visibility != Visibility.Visible || LimitSummaryLayer.Opacity < 0.999)
        {
            LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
            LimitSummaryLayer.Opacity = 1;
            LimitSummaryLayer.Visibility = Visibility.Visible;
        }
    }

    private void ResetPendingLimitDisplay()
    {
        _pendingLimitBannerTimer.Stop();
        _pendingLimitBannerActive = false;
        _pendingLimitHasPending = false;
        ++_pendingLimitBannerVersion;

        PendingLimitBannerText.BeginAnimation(OpacityProperty, null);
        PendingLimitBannerText.Opacity = 0;
        PendingLimitBannerText.Visibility = Visibility.Collapsed;

        PendingLimitCompactText.BeginAnimation(OpacityProperty, null);
        PendingLimitCompactText.Opacity = 1;
        PendingLimitCompactText.Text = string.Empty;
        PendingLimitCompactText.Visibility = Visibility.Collapsed;

        LimitSummaryLayer.BeginAnimation(OpacityProperty, null);
        LimitSummaryLayer.Opacity = 1;
        LimitSummaryLayer.Visibility = Visibility.Visible;
    }

    private void LimitSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LimitValueText is null)
        {
            return;
        }

        LimitValueText.Text = LocalizedFormatting.Minutes((int)Math.Round(e.NewValue));

        if (_updatingSlider || LimitStatusText is null)
        {
            return;
        }

        _limitDirty = true;
        LimitStatusText.Visibility = Visibility.Collapsed;
        UpdateApplyLimitButton();
    }

    private void ApplyLimit_Click(object sender, RoutedEventArgs e)
    {
        var minutes = (int)Math.Round(LimitSlider.Value / 15.0) * 15;
        minutes = Math.Clamp(minutes, LimiterConstants.MinDailyLimitMinutes, LimiterConstants.MaxDailyLimitMinutes);

        if (minutes == _currentLimitMinutes)
        {
            return;
        }

        ShowLimitConfirmation(minutes);
    }

    /// <summary>Подтверждение изменения лимита: тот же оверлей, но без строк времени блокировки.</summary>
    private void ShowLimitConfirmation(int minutes)
    {
        _pendingBlock = null;
        _pendingLimitMinutes = minutes;

        ConfirmTitleText.Text = L("ConfirmLimitTitle");
        ConfirmTypeText.Text = L("ConfirmLimitType");
        ConfirmStartText.Text = L("ConfirmLimitCurrent", LocalizedFormatting.Minutes(_currentLimitMinutes));
        ConfirmEndText.Text = L("ConfirmLimitNew", LocalizedFormatting.Minutes(minutes));
        ConfirmDurationText.Visibility = Visibility.Collapsed;
        ConfirmRuleText.Text = LimitChangeRuleText(minutes);
        ShowOverlay(ConfirmOverlay);
    }

    private string LimitChangeRuleText(int minutes)
    {
        if (IsOfflineMode)
        {
            return L("LimitRuleOffline");
        }

        return minutes < _currentLimitMinutes
            ? L("LimitRuleDecrease")
            : L("LimitRuleIncrease", LimiterConstants.IncreaseDelayHours);
    }

    private async Task ApplyLimitAsync(int minutes)
    {
        ApplyLimitButton.IsEnabled = false;
        try
        {
            if (IsPassiveSimulation)
            {
                var result = _passiveSimulator.ApplyDailyLimit(minutes);
                _limitDirty = false;

                if (!result.Applied && result.ApplyAtUtc is { } applyAtUtc)
                {
                    BeginPendingLimitBanner(minutes, applyAtUtc);
                }

                RenderSnapshot(_passiveSimulator.CreateSnapshot());
                ClearLimitStatus();

                if (result.Applied)
                {
                    FlashCurrentLimit();
                }

                return;
            }

            if (IsOfflineMode)
            {
                var ok = TryUpdateOfflineState(state => state.DailyLimitMinutes = minutes, out var error);
                if (ok)
                {
                    _limitDirty = false;
                    UpdateLimitSlider(minutes);
                    ClearLimitStatus();
                    FlashCurrentLimit();
                }
                else
                {
                    ShowLimitStatus(error, success: false);
                }

                return;
            }

            var previousLimit = _currentLimitMinutes;
            var sent = await _pipeClient.SendSetDailyLimitAsync(minutes);
            if (sent)
            {
                _limitDirty = false;
                _currentLimitMinutes = minutes;
                ClearLimitStatus();

                if (minutes > previousLimit)
                {
                    BeginPendingLimitBanner(
                        minutes,
                        DateTimeOffset.UtcNow.AddHours(LimiterConstants.IncreaseDelayHours));
                }
                else
                {
                    FlashCurrentLimit();
                }
            }
            else
            {
                ShowLimitStatus(L("ErrorNoServiceLimit"), success: false);
            }
        }
        finally
        {
            UpdateApplyLimitButton();
        }
    }

    private void ShowLimitStatus(string text, bool success)
    {
        LimitStatusText.Text = text;
        LimitStatusText.Foreground = success ? _successBrush : _dangerBrush;
        LimitStatusText.Visibility = Visibility.Visible;
        _limitStatusTimer.Stop();
        _limitStatusTimer.Start();
    }

    private void ClearLimitStatus()
    {
        _limitStatusTimer.Stop();
        LimitStatusText.Text = string.Empty;
        LimitStatusText.Visibility = Visibility.Collapsed;
    }

    private void FlashCurrentLimit()
    {
        if (CurrentLimitText is null)
        {
            return;
        }

        var baseColor = ThemeBrushColor("TextSecondaryBrush");
        var okColor = ThemeBrushColor("StatusOkBrush");

        if (_currentLimitFlashBrush is null
            || !ReferenceEquals(CurrentLimitText.Foreground, _currentLimitFlashBrush))
        {
            _currentLimitFlashBrush = new SolidColorBrush(baseColor);
            CurrentLimitText.Foreground = _currentLimitFlashBrush;
        }

        var brush = _currentLimitFlashBrush;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        brush.Color = okColor;

        var version = ++_currentLimitFlashVersion;
        var animation = new ColorAnimation(baseColor, TimeSpan.FromMilliseconds(850))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        animation.Completed += (_, _) =>
        {
            if (version != _currentLimitFlashVersion)
            {
                return;
            }

            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = baseColor;
        };

        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    private void StartService_Click(object sender, RoutedEventArgs e) => _ = StartServiceAsync();

    private async Task StartServiceAsync()
    {
        if (_startInProgress || _startButtonConsumed || IsProtectionActive())
        {
            return;
        }

        // passive: вместо UAC и запуска службы включаем симулируемую защиту.
        if (IsPassiveSimulation)
        {
            await StartPassiveProtectionAsync();
            return;
        }

        var confirm = System.Windows.MessageBox.Show(
            this,
            L("GuardStartConfirm"),
            L("GuardStartCaption"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes)
        {
            return;
        }

        _startInProgress = true;
        StartServiceButton.IsEnabled = false;
        StartServiceButton.Content = L("GuardStarting");
        ShowGuardStatus(L("GuardStartUac"), _warnBrush);

        try
        {
            var started = await ServiceStatusHelper.StartServicesElevatedAsync();
            if (!started)
            {
                ShowGuardStatus(L("GuardStartCancelled"), _dangerBrush);
                return;
            }

            ShowGuardStatus(L("GuardStartWaiting"), _warnBrush);

            if (!await WaitForConnectionAsync(TimeSpan.FromSeconds(20)))
            {
                ShowGuardStatus(L("GuardStartNoConnection"), _dangerBrush);
                return;
            }

            _startButtonConsumed = true;
            GuardStatusText.Visibility = Visibility.Collapsed;
        }
        finally
        {
            _startInProgress = false;
            StartServiceButton.IsEnabled = true;
            StartServiceButton.Content = L("GuardStartButton");
            UpdateProtectionIndicators();
        }
    }

    private void ShowGuardStatus(string text, Brush foreground)
    {
        GuardStatusText.Text = text;
        GuardStatusText.Foreground = foreground;
        GuardStatusText.Visibility = Visibility.Visible;
    }

    private async Task<bool> WaitForConnectionAsync(TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (_connected)
            {
                return true;
            }

            await Task.Delay(400);
        }

        return _connected;
    }

    private async void TestAlert_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.Tag is not string kind)
        {
            return;
        }

        // Любая новая проверка отменяет прежний тестовый отсчет.
        CancelPreviewAlerts();

        if (string.Equals(kind, AlertKinds.Warn1Min, StringComparison.Ordinal))
        {
            StartPreviewMinuteCountdown();
        }
        else
        {
            ShowAlertPreview(kind);
        }

        button.IsEnabled = false;
        try
        {
            await PlayPreviewAlertAsync(kind);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    /// <summary>Кнопка «1 мин»: посекундный отсчет 60 → 0, на нуле сразу баннер «0 минут» на 15 секунд.</summary>
    private void StartPreviewMinuteCountdown()
    {
        ShowAlertPreview(AlertKinds.Warn1Min, driveFinalMinuteCountdown: false);
        _previewRemainingSeconds = LimiterConstants.GracePeriodSeconds;
        _previewCountdownTimer.Start();
    }

    private async void OnPreviewCountdownTick()
    {
        _previewRemainingSeconds -= 1;

        if (_previewRemainingSeconds > 0)
        {
            _bannerWindow.UpdateFinalMinute(_previewRemainingSeconds);
            return;
        }

        _previewCountdownTimer.Stop();
        _bannerWindow.UpdateFinalMinute(0);
        await PlayPreviewAlertAsync(AlertKinds.LimitReached);
    }

    private void ShowAlertPreview(string kind, bool driveFinalMinuteCountdown = true) =>
        AlertBannerPresenter.Show(
            _bannerWindow,
            AlertBannerPresenter.CreatePreview(kind),
            _snapshot?.RemainingSeconds ?? AlertBannerPresenter.PreviewRemainingSeconds,
            driveFinalMinuteCountdown);

    private async Task PlayPreviewAlertAsync(string kind)
    {
        try
        {
            await _audioNotifier.PlayAlertAsync(kind);
        }
        catch (Exception)
        {
            // Проверка оповещения не должна ломать UI: результат на вкладке «Тест» не выводится.
        }
    }

    private void RequestMaintenance_Click(object sender, RoutedEventArgs e) => _ = RequestMaintenanceAsync();

    private async Task RequestMaintenanceAsync()
    {
        if (IsPassiveSimulation)
        {
            var unlockAtUtc = _passiveSimulator.RequestMaintenance();
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            ShowUnlockStatus(
                L("UnlockRequestedPassive", unlockAtUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm")),
                success: true);
            return;
        }

        if (IsOfflineMode)
        {
            ShowUnlockStatus(L("UnlockOffline"), success: true);
            return;
        }

        RequestMaintenanceButton.IsEnabled = false;
        try
        {
            var sent = await _pipeClient.SendRequestMaintenanceAsync();
            if (!sent)
            {
                ShowUnlockStatus(L("ErrorNoServiceUnlock"), success: false);
            }
            else
            {
                ShowUnlockStatus(L("UnlockRequested"), success: true);
            }
        }
        finally
        {
            RequestMaintenanceButton.IsEnabled = true;
        }
    }

    private async void CancelMaintenance_Click(object sender, RoutedEventArgs e)
    {
        if (IsPassiveSimulation)
        {
            _passiveSimulator.CancelMaintenance();
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            ShowUnlockStatus(L("UnlockCancelledPassive"), success: true);
            return;
        }

        if (IsOfflineMode)
        {
            var ok = TryUpdateOfflineState(state => state.MaintenanceUnlockAtUtc = null, out var error);
            ShowUnlockStatus(ok ? L("UnlockCancelledOffline") : error, ok);
            return;
        }

        var sent = await _pipeClient.SendCancelMaintenanceAsync();
        ShowUnlockStatus(
            sent ? L("UnlockCancelled") : L("ErrorNoServiceUnlockCancel"),
            sent);
    }

#if DEV_KILLSWITCH
    /// <summary>Кнопка «Остановить» создается только в dev-сборке: в Release ее нет в дереве элементов.</summary>
    private void BuildDevForceStopControls()
    {
        _devForceStopButton = new Button
        {
            Content = "Остановить",
            Style = (Style)FindResource("SecondaryButtonStyle"),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _devForceStopButton.Click += DevForceStop_Click;

        _devForceStopStatusText = new TextBlock
        {
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = ThemeResources.GetFontSize("FontSizeCaptionSmall"),
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed
        };
        _devForceStopStatusText.SetResourceReference(TextBlock.ForegroundProperty, "StatusWarningBrush");

        DevForceStopHost.Children.Add(_devForceStopButton);
        DevForceStopHost.Children.Add(_devForceStopStatusText);
        DevForceStopHost.Visibility = Visibility.Collapsed;
    }

    private async void DevForceStop_Click(object sender, RoutedEventArgs e)
    {
        if (_devForceStopButton is null || _devForceStopStatusText is null)
        {
            return;
        }

        _devForceStopButton.IsEnabled = false;
        try
        {
            if (IsPassiveSimulation)
            {
                _passiveSimulator.SetProtectionActive(false);
                RenderSnapshot(_passiveSimulator.CreateSnapshot());

                _devForceStopStatusText.Visibility = Visibility.Visible;
                _devForceStopStatusText.Foreground = _successBrush;
                _devForceStopStatusText.Text = "Защита приостановлена (passive).";
                return;
            }

            var sent = await _pipeClient.SendDevForceStopServicesAsync();

            _devForceStopStatusText.Visibility = Visibility.Visible;
            _devForceStopStatusText.Foreground = sent ? _successBrush : _dangerBrush;
            _devForceStopStatusText.Text = sent
                ? "Команда остановки отправлена - службы и защита отключаются."
                : "Нет связи с CoreService - команда не отправлена.";

            await Task.Delay(TimeSpan.FromSeconds(2));
            UpdateProtectionIndicators();
        }
        finally
        {
            _devForceStopButton.IsEnabled = true;
        }
    }
#endif

    private void ShowUnlockStatus(string text, bool success)
    {
        MaintenanceCountdownText.Visibility = Visibility.Visible;
        MaintenanceCountdownText.Foreground = success ? _successBrush : _dangerBrush;
        MaintenanceCountdownText.Text = text;
        _unlockStatusUntil = DateTimeOffset.UtcNow.AddSeconds(6);
    }

    private void UpdateMaintenancePanel()
    {
        if (MaintenanceCountdownText is null)
        {
            return;
        }

        if (DateTimeOffset.UtcNow < _unlockStatusUntil)
        {
            return;
        }

        if (_snapshot?.MaintenanceUnlockAtUtc is { } unlock && unlock > DateTimeOffset.UtcNow)
        {
            var remaining = unlock - DateTimeOffset.UtcNow;
            RequestMaintenanceButton.Visibility = Visibility.Collapsed;
            CancelMaintenanceButton.Visibility = Visibility.Visible;
            MaintenanceCountdownText.Visibility = Visibility.Visible;
            MaintenanceCountdownText.Foreground = _warnBrush;
            MaintenanceCountdownText.Text =
                L("UnlockCountdown", FormatCountdown(remaining), unlock.ToLocalTime().ToString("dd.MM HH:mm"));
            return;
        }

        RequestMaintenanceButton.Visibility = Visibility.Visible;
        CancelMaintenanceButton.Visibility = Visibility.Collapsed;
        MaintenanceCountdownText.Visibility = Visibility.Collapsed;
    }

    private void OpenEmergencyCaptcha_Click(object sender, RoutedEventArgs e) => OpenEmergencyCaptcha();

    private void OpenEmergencyCaptcha()
    {
        ShowOverlay(EmergencyCaptchaOverlay);
        ResetCaptchaChallenge();
        CaptchaImage.Source = null;
        CaptchaProgressText.Text = L("CaptchaProgressNone");
        CaptchaProgressText.Foreground = _textSecondaryBrush;
        CaptchaStatusText.Foreground = _textSecondaryBrush;
        CaptchaStatusText.Text = L("CaptchaRequesting");
        CaptchaNewPhraseButton.IsEnabled = true;
        CaptchaCancelButton.IsEnabled = true;
        _ = RequestNewCaptchaAsync();
    }

    private async Task RequestNewCaptchaAsync()
    {
        ResetCaptchaChallenge();

        // passive: фразу выдаем локально, служба не участвует.
        if (IsPassiveSimulation)
        {
            var phrase = CreatePassiveCaptchaPhrase();
            _captchaChallengeId = Guid.NewGuid();
            _captchaExpectedText = phrase;

            CaptchaImage.Source = CaptchaImageRenderer.Render(
                phrase,
                CaptchaImage.Width,
                CaptchaImage.Height,
                VisualTreeHelper.GetDpi(this).DpiScaleX);

            CaptchaAnswerBox.Clear();
            UpdateCaptchaProgress(string.Empty);

            CaptchaStatusText.Foreground = _textSecondaryBrush;
            CaptchaStatusText.Text = L("CaptchaSimulated");
            return;
        }

        if (IsOfflineMode)
        {
            CaptchaStatusText.Foreground = _dangerBrush;
            CaptchaStatusText.Text = L("CaptchaOffline");
            return;
        }

        var sent = await _pipeClient.SendRequestEmergencyChallengeAsync();
        if (!sent)
        {
            CaptchaStatusText.Foreground = _dangerBrush;
            CaptchaStatusText.Text = L("CaptchaNoService");
        }
    }

    private void ResetCaptchaChallenge()
    {
        _captchaChallengeId = null;
        _captchaExpectedText = string.Empty;
        _captchaSubmitPending = false;

        _captchaUpdatingText = true;
        try
        {
            _captchaPreviousText = string.Empty;
            CaptchaAnswerBox.Clear();
        }
        finally
        {
            _captchaUpdatingText = false;
        }

        UpdateCaptchaProgress(string.Empty);
    }

    private void HideEmergencyCaptcha()
    {
        if (EmergencyCaptchaOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        HideOverlay(EmergencyCaptchaOverlay);
        ResetCaptchaChallenge();
        CaptchaImage.Source = null;
    }

    private void OnEmergencyChallengeReceived(object? sender, EmergencyChallengeInfo challenge) =>
        Dispatcher.InvokeAsync(() => ApplyEmergencyChallenge(challenge));

    private void ApplyEmergencyChallenge(EmergencyChallengeInfo challenge)
    {
        if (EmergencyCaptchaOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        _captchaChallengeId = challenge.ChallengeId;
        _captchaExpectedText = challenge.ChallengeText;
        _captchaSubmitPending = false;
        _captchaPreviousText = string.Empty;

        CaptchaImage.Source = CaptchaImageRenderer.Render(
            challenge.ChallengeText,
            CaptchaImage.Width,
            CaptchaImage.Height,
            VisualTreeHelper.GetDpi(this).DpiScaleX);

        CaptchaAnswerBox.Clear();
        UpdateCaptchaProgress(string.Empty);

        CaptchaStatusText.Foreground = _textSecondaryBrush;
        CaptchaStatusText.Text = challenge.ExpiresAtUtc is { } expiresAt
            ? L("CaptchaExpires", expiresAt.ToLocalTime().ToString("HH:mm"), challenge.MinTypingSeconds)
            : L("CaptchaMinTyping", challenge.MinTypingSeconds);
    }

    private void OnEmergencyUnlockResultReceived(object? sender, EmergencyUnlockResult result) =>
        Dispatcher.InvokeAsync(() => ApplyEmergencyUnlockResult(result));

    private void ApplyEmergencyUnlockResult(EmergencyUnlockResult result)
    {
        _captchaSubmitPending = false;

        if (result.Success)
        {
            CaptchaStatusText.Foreground = _successBrush;
            CaptchaStatusText.Text = result.Message;
            CaptchaConfirmButton.IsEnabled = false;
            CaptchaNewPhraseButton.IsEnabled = false;
            CaptchaCancelButton.IsEnabled = false;
            return;
        }

        CaptchaStatusText.Foreground =
            string.Equals(result.Message, EmergencyChallengeMessages.TooFast, StringComparison.Ordinal)
                ? _warnBrush
                : _dangerBrush;
        CaptchaStatusText.Text = result.Message;

        if (string.Equals(result.Message, EmergencyChallengeMessages.TextMismatch, StringComparison.Ordinal))
        {
            // CoreService сбросил неверную фразу: сразу запрашиваем новую.
            _ = RequestNewCaptchaAsync();
            return;
        }

        UpdateCaptchaProgress(CaptchaAnswerBox.Text ?? string.Empty);
    }

    private void CaptchaNewPhrase_Click(object sender, RoutedEventArgs e)
    {
        CaptchaStatusText.Foreground = _textSecondaryBrush;
        CaptchaStatusText.Text = L("CaptchaRequestingNew");
        _ = RequestNewCaptchaAsync();
    }

    private void CaptchaCancel_Click(object sender, RoutedEventArgs e) => HideEmergencyCaptcha();

    private async void CaptchaConfirm_Click(object sender, RoutedEventArgs e)
    {
        if (_captchaChallengeId is not { } challengeId)
        {
            return;
        }

        var answer = CaptchaAnswerBox.Text ?? string.Empty;

        if (IsPassiveSimulation)
        {
            _captchaSubmitPending = false;

            if (!string.Equals(answer, _captchaExpectedText, StringComparison.Ordinal))
            {
                CaptchaStatusText.Foreground = _dangerBrush;
                CaptchaStatusText.Text = EmergencyChallengeMessages.TextMismatch;
                _ = RequestNewCaptchaAsync();
                return;
            }

            _passiveSimulator.SetProtectionActive(false);
            ApplyEmergencyUnlockResult(new EmergencyUnlockResult(
                true, EmergencyChallengeMessages.Accepted, DateTimeOffset.UtcNow));
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }

        _captchaSubmitPending = true;
        UpdateCaptchaProgress(answer);

        try
        {
            CaptchaStatusText.Foreground = _textSecondaryBrush;
            CaptchaStatusText.Text = L("CaptchaChecking");

            var sent = await _pipeClient.SendSubmitEmergencyChallengeAsync(challengeId, answer);
            if (sent)
            {
                return;
            }

            _captchaSubmitPending = false;
            CaptchaStatusText.Foreground = _dangerBrush;
            CaptchaStatusText.Text = L("CaptchaNoServiceSubmit");
            UpdateCaptchaProgress(answer);
        }
        catch (Exception)
        {
            _captchaSubmitPending = false;
            CaptchaStatusText.Foreground = _dangerBrush;
            CaptchaStatusText.Text = L("CaptchaSubmitFailed");
            UpdateCaptchaProgress(answer);
        }
    }

    private void CaptchaAnswerBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_captchaUpdatingText)
        {
            return;
        }

        var newText = CaptchaAnswerBox.Text ?? string.Empty;

        // Программная вставка целым блоком: откатываем к предыдущему состоянию.
        if (newText.Length - _captchaPreviousText.Length > 3)
        {
            _captchaUpdatingText = true;
            try
            {
                CaptchaAnswerBox.Text = _captchaPreviousText;
                CaptchaAnswerBox.CaretIndex = _captchaPreviousText.Length;
            }
            finally
            {
                _captchaUpdatingText = false;
            }

            CaptchaStatusText.Foreground = _warnBrush;
            CaptchaStatusText.Text = L("CaptchaPasteDisabled");
            newText = _captchaPreviousText;
        }

        _captchaPreviousText = newText;
        UpdateCaptchaProgress(newText);
    }

    private void CaptchaAnswerBox_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var control = (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;

        if ((control && e.Key is Key.V or Key.X) || (shift && e.Key == Key.Insert))
        {
            e.Handled = true;
            CaptchaStatusText.Foreground = _warnBrush;
            CaptchaStatusText.Text = L("CaptchaCopyDisabled");
        }
    }

    private static readonly string[] PassiveCaptchaWords =
        ["камень", "ветер", "лампа", "море", "север", "трава", "город", "зима"];

    private static string CreatePassiveCaptchaPhrase() =>
        string.Join(
            ' ',
            Enumerable.Range(0, 3).Select(_ => PassiveCaptchaWords[Random.Shared.Next(PassiveCaptchaWords.Length)]));

    private static void OnCaptchaPaste(object sender, DataObjectPastingEventArgs e) => e.CancelCommand();

    private static void OnCaptchaPreviewExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command == ApplicationCommands.Paste || e.Command == ApplicationCommands.Cut)
        {
            e.Handled = true;
        }
    }

    private void UpdateCaptchaProgress(string typed)
    {
        var expected = _captchaExpectedText;

        if (expected.Length == 0)
        {
            CaptchaProgressText.Text = L("CaptchaProgressNone");
            CaptchaProgressText.Foreground = _textSecondaryBrush;
            CaptchaConfirmButton.IsEnabled = false;
            return;
        }

        var matched = 0;
        while (matched < typed.Length && matched < expected.Length && typed[matched] == expected[matched])
        {
            matched++;
        }

        var hasError = matched < typed.Length;

        CaptchaProgressText.Text = hasError
            ? L("CaptchaProgressError", matched, expected.Length, matched + 1)
            : L("CaptchaProgress", matched, expected.Length);

        CaptchaProgressText.Foreground = hasError
            ? _dangerBrush
            : matched == expected.Length ? _successBrush : _textSecondaryBrush;

        CaptchaConfirmButton.IsEnabled = !_captchaSubmitPending && !hasError && typed.Length == expected.Length;
    }

    internal static string FormatCountdown(TimeSpan remaining) =>
        LocalizedFormatting.Countdown(remaining);

    internal static string FormatDuration(TimeSpan duration) =>
        LocalizedFormatting.Duration(duration);

    private void OnLocalizationChanged(object? sender, EventArgs e) => RefreshLocalizedTexts();

    private static string L(string key) => LocalizationManager.Current.GetText(key);

    private static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);
}
