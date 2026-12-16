using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Forms = System.Windows.Forms;

namespace Kasmilos.UiAgent;

public partial class App : System.Windows.Application
{
    private const string SingleInstanceMutexName = @"Global\Kasmilos_UiAgent_SingleInstance";
    private const string SingleInstanceMutexFallbackName = @"Local\Kasmilos_UiAgent_SingleInstance";
    private const string ShowWindowEventName = @"Global\Kasmilos_UiAgent_ShowWindow";
    private const string ShowWindowEventFallbackName = @"Local\Kasmilos_UiAgent_ShowWindow";
    private const int MaxTrayTextLength = 63;
    private const int MaxBlockedLaunchPathLength = 512;
    private const string BlockedLaunchArgument = "--blocked";
    private const string TrayArgument = "--tray";
#if DEBUG
    private const string DevModeArgument = "--dev";
    private const string ScreenArgument = "--screen=";
    private const string LanguageArgument = "--lang=";
    private const string DemoPowArgument = "--demo-pow";
#endif
    private static readonly TimeSpan BlockedLaunchPipeTimeout = TimeSpan.FromMilliseconds(1500);

    private Mutex? _instanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private Thread? _showWindowWaiter;
    private volatile bool _shuttingDown;
    private bool _ownsMutex;
#if DEBUG
    private bool _isDevMode;
#else
    private const bool _isDevMode = false;
#endif
    private bool _startInTray;
    private bool _shutdownFromServiceRequested;
    private PipeClient? _pipeClient;
    private RealtekAudioNotifier? _audioNotifier;
    private MainWindow? _mainWindow;
    private OverlayBannerWindow? _bannerWindow;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _trayOpenItem;
    private Forms.ToolStripMenuItem? _trayExitItem;
    private Forms.ToolStripSeparator? _trayExitSeparator;
#if DEBUG
    private Forms.ToolStripMenuItem? _devStopPassiveItem;
    private Forms.ToolStripMenuItem? _devResetPassiveItem;
#endif
    private System.Drawing.Icon? _trayIconImage;
    private Stream? _trayIconStream;
    private StatusSnapshot? _lastSnapshot;

    private TrayIconRenderer? _trayRenderer;
    private DispatcherTimer? _trayAnimationTimer;
    private Stopwatch? _trayAnimationClock;
    private StatusSnapshot? _traySnapshot;
    private TrayIconState? _lastTrayState;
    private int _lastTrayRatioStep = -1;
    private int _lastTrayPulseFrame = -1;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Процесс запущен через IFEO-перехватчик: сообщаем службе о попытке запуска и сразу выходим.
        var blockedIndex = Array.IndexOf(e.Args, BlockedLaunchArgument);
        if (blockedIndex >= 0)
        {
            NotifyBlockedLaunchAttempt(e.Args.ElementAtOrDefault(blockedIndex + 1) ?? string.Empty);
            Shutdown(0);
            return;
        }

        _startInTray = e.Args.Contains(TrayArgument, StringComparer.OrdinalIgnoreCase);

#if DEBUG
        _isDevMode = e.Args.Contains(DevModeArgument, StringComparer.OrdinalIgnoreCase);
        var devScreen = e.Args
            .FirstOrDefault(a => a.StartsWith(ScreenArgument, StringComparison.OrdinalIgnoreCase))?
            [ScreenArgument.Length..];
        var demoPowRuns = ParseDemoPowRuns(e.Args);

        // --screen=status-active, --screen=block-grace и --demo-pow стартуют в passive:
        // живой канал службы не открываем вообще.
        var startPassiveDev = _isDevMode
            && (string.Equals(devScreen?.Trim(), "status-active", StringComparison.OrdinalIgnoreCase)
                || string.Equals(devScreen?.Trim(), "block-grace", StringComparison.OrdinalIgnoreCase)
                || string.Equals(devScreen?.Trim(), "status-block-grace", StringComparison.OrdinalIgnoreCase)
                || demoPowRuns > 0);

        // --lang=<ru|en|zh> работает только вместе с --dev и перекрывает файл настроек и реестр.
        var forcedLanguage = _isDevMode
            ? e.Args
                .FirstOrDefault(a => a.StartsWith(LanguageArgument, StringComparison.OrdinalIgnoreCase))?
                [LanguageArgument.Length..]
                .Trim()
            : null;
#else
        const bool startPassiveDev = false;
        const string? forcedLanguage = null;
#endif

        // Событие «показать окно» создаем до мьютекса: второй экземпляр должен найти его сразу.
        _showWindowEvent = CreateShowWindowEvent();

        _instanceMutex = CreateInstanceMutex(out var createdNew);
        if (!createdNew)
        {
            // Уже работает другой UiAgent: просим его развернуть окно и выходим молча.
            SignalRunningInstance();
            _instanceMutex.Dispose();
            _instanceMutex = null;
            _showWindowEvent?.Dispose();
            _showWindowEvent = null;
            Shutdown();
            return;
        }

        _ownsMutex = true;

        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        StartShowWindowListener();

        var uiSettingsStore = new UiSettingsStore();

        // Язык определяется до создания окна: DynamicResource в XAML должен увидеть словарь сразу.
        LocalizationManager.Current.Initialize();
        LocalizationManager.Current.ApplyLanguage(
            string.IsNullOrWhiteSpace(forcedLanguage)
                ? ResolveInitialLanguage(uiSettingsStore, startPassiveDev)
                : forcedLanguage);

        _pipeClient = new PipeClient();
        _audioNotifier = new RealtekAudioNotifier(uiSettingsStore);
        _bannerWindow = new OverlayBannerWindow();
        _mainWindow = new MainWindow(
            _pipeClient, _audioNotifier, _bannerWindow, uiSettingsStore, _isDevMode, startPassiveDev);

#if DEBUG
        if (demoPowRuns > 0)
        {
            _mainWindow.PrepareDevPowerSurgeDemo();
        }
#endif

        LocalizationManager.Current.LanguageChanged += OnLanguageChanged;

        _pipeClient.SnapshotReceived += OnSnapshotReceived;
        _pipeClient.AlertReceived += OnAlertReceived;
        _pipeClient.ConnectionChanged += OnConnectionChanged;
        _pipeClient.SoftCloseRequested += OnSoftCloseRequested;
        _pipeClient.MinimizeRequested += OnMinimizeRequested;
        _pipeClient.ShutdownRequested += OnShutdownRequested;

        // Трей питается тем же снимком, что и окно (в passive-режиме источник — симулятор).
        _mainWindow.SnapshotRendered += OnSnapshotRendered;
        _traySnapshot = _mainWindow.CurrentSnapshot;

        if (!startPassiveDev)
        {
            _pipeClient.Start();
        }

        // При автозапуске от службы (--tray) тихо висим в трее;
        // при ручном запуске (без --tray) сразу открываем главное окно.
        CreateTrayIcon();

        // Для проверки баннеров по скриншотам главное окно не мешает: оно остается скрытым.
#if DEBUG
        var bannerPreview = _isDevMode
            && devScreen?.StartsWith("banner", StringComparison.OrdinalIgnoreCase) == true;
#else
        const bool bannerPreview = false;
#endif

        if (!_startInTray && !bannerPreview)
        {
            ShowMainWindow();
        }

#if DEBUG
        if (_isDevMode && !string.IsNullOrWhiteSpace(devScreen))
        {
            _mainWindow.OpenDevScreen(devScreen);
        }

        if (_isDevMode && demoPowRuns > 0)
        {
            var demoWindow = _mainWindow;
            demoWindow.Dispatcher.BeginInvoke(
                DispatcherPriority.ApplicationIdle,
                new Action(() => _ = demoWindow.RunDevPowerSurgeDemoAsync(demoPowRuns)));
        }
#endif
    }

#if DEBUG
    private int ParseDemoPowRuns(string[] args)
    {
        if (!_isDevMode)
        {
            return 0;
        }

        foreach (var arg in args)
        {
            if (string.Equals(arg, DemoPowArgument, StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (arg.StartsWith(DemoPowArgument + "=", StringComparison.OrdinalIgnoreCase))
            {
                var value = arg[(DemoPowArgument.Length + 1)..].Trim();
                return int.TryParse(value, out var runs) && runs > 0
                    ? Math.Min(runs, 10)
                    : 1;
            }
        }

        return 0;
    }
#endif

    protected override void OnExit(ExitEventArgs e)
    {
        _shuttingDown = true;
        try
        {
            _showWindowEvent?.Set();
        }
        catch (ObjectDisposedException)
        {
            // событие уже закрыто
        }

        _showWindowWaiter?.Join(TimeSpan.FromMilliseconds(500));

        _pipeClient?.SnapshotReceived -= OnSnapshotReceived;
        _pipeClient?.AlertReceived -= OnAlertReceived;
        _pipeClient?.ConnectionChanged -= OnConnectionChanged;
        _pipeClient?.SoftCloseRequested -= OnSoftCloseRequested;
        _pipeClient?.MinimizeRequested -= OnMinimizeRequested;
        _pipeClient?.ShutdownRequested -= OnShutdownRequested;

        if (_mainWindow is not null)
        {
#if DEBUG
            _mainWindow.DevRunModeChanged -= OnDevRunModeChanged;
#endif
            _mainWindow.SnapshotRendered -= OnSnapshotRendered;
        }

        _trayAnimationTimer?.Stop();
        _trayAnimationTimer = null;

        LocalizationManager.Current.LanguageChanged -= OnLanguageChanged;

        DisposeTrayIcon();

        _trayRenderer?.Dispose();
        _trayRenderer = null;

        try
        {
            _pipeClient?.StopAsync().Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception ex) when (ex is AggregateException or OperationCanceledException)
        {
            // завершение не должно падать из-за остановки клиента
        }

        _audioNotifier?.Dispose();
        _audioNotifier = null;

        _showWindowEvent?.Dispose();
        _showWindowEvent = null;

        if (_ownsMutex)
        {
            try
            {
                _instanceMutex?.ReleaseMutex();
            }
            catch (ApplicationException)
            {
                // мьютекс уже не принадлежит процессу
            }
        }

        _instanceMutex?.Dispose();
        _instanceMutex = null;

        base.OnExit(e);
    }

    /// <summary>
    /// Мьютекс единственного экземпляра. Если глобальное имя недоступно обычному пользователю,
    /// используется локальный аналог.
    /// </summary>
    private static Mutex CreateInstanceMutex(out bool createdNew)
    {
        try
        {
            return new Mutex(initiallyOwned: true, SingleInstanceMutexName, out createdNew);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            return new Mutex(initiallyOwned: true, SingleInstanceMutexFallbackName, out createdNew);
        }
    }

    /// <summary>
    /// Именованное событие для пробуждения окна работающего экземпляра.
    /// Если глобальное имя недоступно, используется локальный аналог.
    /// </summary>
    private static EventWaitHandle? CreateShowWindowEvent()
    {
        foreach (var name in new[] { ShowWindowEventName, ShowWindowEventFallbackName })
        {
            try
            {
                return new EventWaitHandle(
                    initialState: false,
                    mode: EventResetMode.AutoReset,
                    name: name,
                    createdNew: out _);
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or ArgumentException)
            {
                // пробуем локальное имя
            }
        }

        return null;
    }

    /// <summary>Второй экземпляр просит работающий показать окно.</summary>
    private static void SignalRunningInstance()
    {
        foreach (var name in new[] { ShowWindowEventName, ShowWindowEventFallbackName })
        {
            try
            {
                using var handle = EventWaitHandle.OpenExisting(name);
                handle.Set();
                return;
            }
            catch (WaitHandleCannotBeOpenedException)
            {
                // события нет - пробуем следующий вариант имени
            }
            catch (UnauthorizedAccessException)
            {
                // нет прав на запись - пробуем следующий вариант имени
            }
        }
    }

    private void StartShowWindowListener()
    {
        if (_showWindowEvent is null)
        {
            return;
        }

        _showWindowWaiter = new Thread(() =>
        {
            while (!_shuttingDown)
            {
                try
                {
                    _showWindowEvent.WaitOne();
                }
                catch (ObjectDisposedException)
                {
                    return;
                }

                if (_shuttingDown)
                {
                    return;
                }

                InvokeOnUiThread(ShowMainWindow);
            }
        })
        {
            IsBackground = true,
            Name = "UiAgent.ShowWindowListener"
        };

        _showWindowWaiter.Start();
    }

    private void CreateTrayIcon()
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Opening += (_, _) => UpdateTrayExitVisibility();

        var openItem = new Forms.ToolStripMenuItem(L("TrayOpen"));
        openItem.Click += (_, _) => ShowMainWindow();

        _trayOpenItem = openItem;
        menu.Items.Add(openItem);

        _trayExitSeparator = new Forms.ToolStripSeparator();
        menu.Items.Add(_trayExitSeparator);

        var exitItem = new Forms.ToolStripMenuItem(L("TrayExit"));
        exitItem.Click += (_, _) =>
        {
            if (_mainWindow?.IsProtectionActive() == true)
            {
                return;
            }

            ShutdownApplication();
        };
        _trayExitItem = exitItem;
        menu.Items.Add(exitItem);

        // Пункты passive-симуляции: видны только в dev-режиме passive.
#if DEBUG
        if (_isDevMode)
        {
            menu.Items.Add(new Forms.ToolStripSeparator());

            _devStopPassiveItem = new Forms.ToolStripMenuItem("Остановить защиту (passive)");
            _devStopPassiveItem.Click += (_, _) => _mainWindow?.DevStopPassiveProtection();
            menu.Items.Add(_devStopPassiveItem);

            _devResetPassiveItem = new Forms.ToolStripMenuItem("Сбросить temp (passive)");
            _devResetPassiveItem.Click += (_, _) => _mainWindow?.DevResetPassiveState();
            menu.Items.Add(_devResetPassiveItem);

            if (_mainWindow is not null)
            {
                _mainWindow.DevRunModeChanged += OnDevRunModeChanged;
            }

            UpdateDevTrayMenu();
        }
#endif

        _trayIcon = new Forms.NotifyIcon
        {
            Icon = LoadTrayIcon(),
            Text = "Kasmilos",
            Visible = true,
            ContextMenuStrip = menu
        };

        // Динамическая иконка: процедурное кольцо остатка и силуэт. При сбое остается статичная app.ico.
        try
        {
            _trayRenderer = new TrayIconRenderer();
        }
        catch (Exception)
        {
            _trayRenderer = null;
        }

        _trayIcon.MouseClick += (_, args) =>
        {
            if (args.Button == Forms.MouseButtons.Left)
            {
                ShowMainWindow();
            }
        };

        UpdateTrayText();
    }

    private void UpdateTrayExitVisibility()
    {
        var protectionActive = _mainWindow?.IsProtectionActive() == true;

        if (_trayExitSeparator is not null)
        {
            _trayExitSeparator.Visible = !protectionActive;
        }

        if (_trayExitItem is not null)
        {
            _trayExitItem.Visible = !protectionActive;
        }
    }

#if DEBUG
    private void OnDevRunModeChanged(object? sender, EventArgs e)
    {
        // Источник снимка сменился: старые данные не должны мигать в трее.
        _traySnapshot = null;
        UpdateDevTrayMenu();
        UpdateTrayText();
    }

    private void UpdateDevTrayMenu()
    {
        var passive = _mainWindow?.IsPassiveDevMode == true;

        if (_devStopPassiveItem is not null)
        {
            _devStopPassiveItem.Visible = passive;
        }

        if (_devResetPassiveItem is not null)
        {
            _devResetPassiveItem.Visible = passive;
        }
    }
#endif

    /// <summary>Статичная иконка трея: тот же Assets/app.ico, что у окна и исполняемого файла.</summary>
    private System.Drawing.Icon LoadTrayIcon()
    {
        try
        {
            var resource = System.Windows.Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/app.ico"));

            if (resource?.Stream is not null)
            {
                // Icon читает данные из потока при отрисовке, поэтому поток живет до выхода из приложения.
                _trayIconStream = resource.Stream;
                _trayIconImage = new System.Drawing.Icon(_trayIconStream);
                return _trayIconImage;
            }
        }
        catch (Exception ex) when (ex is IOException or ArgumentException)
        {
            _trayIconImage?.Dispose();
            _trayIconImage = null;
            _trayIconStream?.Dispose();
            _trayIconStream = null;
        }

        return System.Drawing.SystemIcons.Application;
    }

    /// <summary>Освобождает NotifyIcon, процедурную иконку и исходный поток app.ico.</summary>
    private void DisposeTrayIcon()
    {
        if (_trayIcon is not null)
        {
            var currentIcon = _trayIcon.Icon;
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
            _trayIcon = null;

            if (_trayRenderer is not null
                && currentIcon is not null
                && !ReferenceEquals(currentIcon, _trayIconImage))
            {
                currentIcon.Dispose();
            }
        }

        _trayIconImage?.Dispose();
        _trayIconImage = null;
        _trayIconStream?.Dispose();
        _trayIconStream = null;
    }

    /// <summary>Показывает и поднимает главное окно на передний план (в т.ч. по сигналу второго экземпляра).</summary>
    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();

        // Пара Topmost на мгновение поднимает окно поверх остальных,
        // даже когда фоновый процесс не владеет фокусом.
        _mainWindow.Topmost = true;
        _mainWindow.Topmost = false;

        _mainWindow.Focus();
    }

    internal void ShutdownApplication()
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;
        _mainWindow?.PrepareForShutdown();
        _bannerWindow?.HideBanner();
        _trayAnimationTimer?.Stop();
        DisposeTrayIcon();
        Shutdown(0);
    }

    private void OnSnapshotReceived(object? sender, StatusSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        InvokeOnUiThread(() =>
        {
            _mainWindow?.ApplySnapshot(snapshot);
            _bannerWindow?.ApplySnapshot(snapshot);
            UpdateTrayText();
        });
    }

    private void OnAlertReceived(object? sender, AlertEvent alert)
    {
        _ = PlayAlertSoundAsync(alert.Kind);

        // Реальное оповещение важнее проверки: тестовый отсчет «Настроек» останавливаем сразу.
        InvokeOnUiThread(() =>
        {
            _mainWindow?.CancelPreviewAlerts();
            ShowAlertBanner(alert);
        });
    }

    private void OnConnectionChanged(object? sender, bool connected)
    {
        InvokeOnUiThread(() =>
        {
            _mainWindow?.SetConnectionState(connected);
            UpdateTrayText();
        });
    }

    private static void OnSoftCloseRequested(object? sender, IReadOnlyList<int> pids) =>
        WindowCommandExecutor.RequestSoftClose(pids);

    private static void OnMinimizeRequested(object? sender, IReadOnlyList<int> pids) =>
        WindowCommandExecutor.Minimize(pids);

    private void OnShutdownRequested(object? sender, EventArgs e) =>
        InvokeOnUiThread(ShutdownFromService);

    private void ShutdownFromService()
    {
        if (_shutdownFromServiceRequested)
        {
            return;
        }

        _shutdownFromServiceRequested = true;

        _mainWindow?.PrepareForShutdown();
        _bannerWindow?.HideBanner();

        _trayAnimationTimer?.Stop();

        DisposeTrayIcon();

        Shutdown(0);
    }

    /// <summary>
    /// Одноразовое подключение к CoreService из процесса, запущенного IFEO-перехватчиком.
    /// </summary>
    private static void NotifyBlockedLaunchAttempt(string executablePath)
    {
        var boundedPath = executablePath.Length > MaxBlockedLaunchPathLength
            ? executablePath[..MaxBlockedLaunchPathLength]
            : executablePath;

        try
        {
            using var timeoutCts = new CancellationTokenSource(BlockedLaunchPipeTimeout);
            using var stream = new NamedPipeClientStream(
                ".", LimiterConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

            stream.ConnectAsync(timeoutCts.Token).GetAwaiter().GetResult();

            using var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true
            };

            var payload = JsonSerializer.Serialize(
                new ClientMessage { Type = PipeMessageTypes.BlockedLaunchAttempt, ExecutablePath = boundedPath },
                PipeJson.Options);

            writer.WriteLineAsync(payload.AsMemory(), timeoutCts.Token).GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            // Служба недоступна или не ответила вовремя: попытку запуска все равно не пропускаем.
        }
    }

    private async Task PlayAlertSoundAsync(string kind)
    {
        try
        {
            if (_audioNotifier is not null)
            {
                await _audioNotifier.PlayAlertAsync(kind).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // звук не должен ломать оповещение в UI
        }
    }

    private void ShowAlertBanner(AlertEvent alert)
    {
        _bannerWindow ??= new OverlayBannerWindow();
        AlertBannerPresenter.Show(_bannerWindow, alert, _lastSnapshot?.RemainingSeconds ?? 0, snapshot: _lastSnapshot);
    }

    private void UpdateTrayText()
    {
        UpdateTrayVisual();
        UpdateTrayExitVisibility();

        if (_trayIcon is null)
        {
            return;
        }

        if (_mainWindow?.IsPassiveDevMode == true)
        {
            _trayIcon.Text = "Kasmilos · passive (симуляция)";
            return;
        }

        var text = _pipeClient?.IsConnected != true
            ? L("TrayNoService")
            : _lastSnapshot is null
                ? L("TrayConnected")
                : _lastSnapshot.IsCurrentlyBlocked
                    ? L("TrayBlocked")
                    : L("TrayRemaining", LocalizedFormatting.Remaining(_lastSnapshot.RemainingSeconds));

        _trayIcon.Text = text.Length > MaxTrayTextLength ? text[..MaxTrayTextLength] : text;
    }

    private void OnSnapshotRendered(object? sender, StatusSnapshot snapshot)
    {
        _traySnapshot = snapshot;
        UpdateTrayVisual();
        UpdateTrayExitVisibility();
    }

    /// <summary>
    /// Пересобирает иконку трея из последнего снимка. Пульсация включается только во время игры,
    /// статичные состояния перерисовываются лишь при смене состояния или квантованного остатка.
    /// </summary>
    private void UpdateTrayVisual(bool force = false)
    {
        if (_trayIcon is null || _trayRenderer is null)
        {
            return;
        }

        var passive = _mainWindow?.IsPassiveDevMode == true;
        var connected = passive || _pipeClient?.IsConnected == true;
        var snapshot = _traySnapshot;

        var gameRunning = snapshot is not null
            && (!string.IsNullOrWhiteSpace(snapshot.PrimaryActiveGame) || snapshot.ActiveGames.Count > 0);
        var blocked = snapshot?.IsCurrentlyBlocked == true;
        var remainingSeconds = snapshot?.RemainingSeconds ?? 0d;
        var limitSeconds = Math.Max(1d, (snapshot?.DailyLimitMinutes ?? 0) * 60d);

        var state = TrayIconRenderer.ResolveState(
            connected, blocked, gameRunning, remainingSeconds);
        var ratio = TrayIconRenderer.QuantizeRatio(remainingSeconds / limitSeconds);
        var ratioStep = (int)Math.Round(ratio * TrayIconRenderer.RatioSteps);

        var animated = TrayIconRenderer.IsAnimated(state);
        if (!animated)
        {
            _trayAnimationClock = null;
        }

        var pulseFrame = -1;
        var pulsePhase = 0d;
        if (animated)
        {
            var clock = _trayAnimationClock ??= Stopwatch.StartNew();
            var frameInterval = TrayIconRenderer.AnimationFrameInterval(state).TotalMilliseconds;
            pulseFrame = frameInterval > 0d
                ? (int)Math.Round(clock.Elapsed.TotalMilliseconds / frameInterval)
                : 0;

            var cycle = TrayIconRenderer.PulseCycleSeconds(state);
            pulsePhase = cycle > 0d ? (clock.Elapsed.TotalSeconds % cycle) / cycle : 0d;
        }

        if (!force
            && _lastTrayState == state
            && _lastTrayRatioStep == ratioStep
            && _lastTrayPulseFrame == pulseFrame)
        {
            UpdateTrayAnimation(state);
            return;
        }

        var icon = _trayRenderer.CreateIcon(state, ratio, pulsePhase);
        var previous = _trayIcon.Icon;
        _trayIcon.Icon = icon;

        if (previous is not null && !ReferenceEquals(previous, icon))
        {
            if (ReferenceEquals(previous, _trayIconImage))
            {
                _trayIconImage = null;
            }

            previous.Dispose();
        }

        _lastTrayState = state;
        _lastTrayRatioStep = ratioStep;
        _lastTrayPulseFrame = pulseFrame;

        UpdateTrayAnimation(state);
    }

    /// <summary>Пульсация точки работает только в игре; в остальных состояниях таймер остановлен.</summary>
    private void UpdateTrayAnimation(TrayIconState state)
    {
        if (_trayRenderer is null || !TrayIconRenderer.IsAnimated(state))
        {
            _trayAnimationTimer?.Stop();
            return;
        }

        _trayAnimationTimer ??= CreateTrayAnimationTimer();

        var interval = TrayIconRenderer.AnimationFrameInterval(state);
        if (_trayAnimationTimer.Interval != interval)
        {
            _trayAnimationTimer.Interval = interval;
        }

        if (!_trayAnimationTimer.IsEnabled)
        {
            _trayAnimationTimer.Start();
        }
    }

    private DispatcherTimer CreateTrayAnimationTimer()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TrayIconRenderer.AnimationFrameInterval(TrayIconState.InGameNormal)
        };

        timer.Tick += (_, _) => UpdateTrayVisual();
        return timer;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (_trayOpenItem is not null)
        {
            _trayOpenItem.Text = L("TrayOpen");
        }

        // dev-пункты passive-симуляции остаются русскими: это внутренние пометки разработчика.
        if (_trayExitItem is not null)
        {
            _trayExitItem.Text = L("TrayExit");
        }

        UpdateTrayText();
    }

    /// <summary>
    /// Приоритет языка при старте: сохраненный пользователем выбор -> язык, записанный
    /// Setup при установке (HKLM) -> автовыбор по языку ОС.
    /// </summary>
    private static string ResolveInitialLanguage(UiSettingsStore settingsStore, bool passive)
    {
        var userLanguage = passive ? ReadPassiveUserLanguage() : settingsStore.Current.Language;
        if (!string.IsNullOrWhiteSpace(userLanguage))
        {
            return userLanguage;
        }

        var setupLanguage = ReadSetupLanguage();
        if (!string.IsNullOrWhiteSpace(setupLanguage))
        {
            return setupLanguage;
        }

        return LocalizationManager.DetectSystemLanguage();
    }

    /// <summary>Язык, сохраненный в настройках passive-симуляции (%TEMP%\Kasmilos.UiAgent.dev-passive.json).</summary>
    private static string? ReadPassiveUserLanguage()
    {
        try
        {
            var path = Path.Combine(Path.GetTempPath(), "Kasmilos.UiAgent.dev-passive.json");
            if (!File.Exists(path))
            {
                return null;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            return document.RootElement.TryGetProperty("Audio", out var audio)
                   && audio.TryGetProperty("Language", out var language)
                ? language.GetString()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Язык, который Kasmilos.Setup записал в HKLM\SOFTWARE\Kasmilos при установке.</summary>
    private static string? ReadSetupLanguage()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(LanguageConstants.RegistryKeyPath);
            return key?.GetValue(LanguageConstants.RegistryValueName) as string;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            return null;
        }
    }

    private static string L(string key) => LocalizationManager.Current.GetText(key);

    private static string L(string key, params object?[] args) => LocalizationManager.Current.GetText(key, args);

    private void InvokeOnUiThread(Action action)
    {
        try
        {
            Dispatcher.InvokeAsync(action);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher уже остановлен при выходе
        }
    }
}
