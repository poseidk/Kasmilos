using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Kasmilos.Setup.Localization;

namespace Kasmilos.Setup;

/// <summary>Классический установщик Kasmilos: приветствие, прогресс и экран завершения.</summary>
public partial class MainWindow : Window
{
    private static LocalizationManager Loc => LocalizationManager.Current;

    private readonly SetupEngine _engine;
    private readonly DevSetupState? _dev;
    private readonly StringBuilder _log = new();

    private SetupStatus _status = new(false, false, false, string.Empty, string.Empty);
    private Func<Task>? _confirmAction;
    private Action? _progressBackAction;
    private bool _busy;
    private bool _autoUninstallStarted;

    // Ключи текущего состояния экранов: по ним надписи перерисовываются при смене языка.
    private string? _progressTitleKey;
    private string _progressHintKey = "ProgressHintKeepingOpen";
    private string _progressBackKey = "BackButtonText";
    private string? _failureTitleKey;
    private (string Title, string Body, string Warning, string Accept, bool Destructive)? _confirmKeys;

    /// <param name="devState">Виртуальная модель dev-режима. null включает реальные системные операции.</param>
    /// <param name="showFinishScreen">Сразу открыть экран завершения.</param>
    /// <param name="uninstallRequested">Запуск из «Приложений и возможностей»: сразу начать удаление.</param>
    internal MainWindow(DevSetupState? devState, bool showFinishScreen, bool uninstallRequested = false)
    {
        InitializeComponent();
        _dev = devState;
        _engine = new SetupEngine(devState);
        ComponentsText.Text = BuildComponentsText();

        Loc.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => Loc.LanguageChanged -= OnLanguageChanged;

        if (_dev is not null)
        {
            // Панель сценариев добавляет отдельную строку: окно подрастает только в dev-режиме.
            Height += 92;
            DevPanel.Visibility = Visibility.Visible;
            UpdateDevPanel();
        }

        if (showFinishScreen)
        {
            ShowScreen(ScreenFinish);
            return;
        }

        ShowScreen(ScreenWelcome);

        if (_dev?.Scenario == "error")
        {
            ShowDevErrorPreview();
            return;
        }

        Loaded += (_, _) => RefreshWelcome();

        if (uninstallRequested)
        {
            Loaded += (_, _) => AutoUninstall();
        }
    }

    private static string BuildComponentsText() => string.Join(
        Environment.NewLine,
        Loc.GetText("ComponentsCore"),
        Loc.GetText("ComponentsGuard"),
        Loc.GetText("ComponentsUi"));

    private Brush SuccessBrush => (Brush)FindResource("StatusOkBrush");

    private Brush DangerBrush => (Brush)FindResource("StatusDangerBrush");

    private Brush SecondaryBrush => (Brush)FindResource("TextSecondaryBrush");

    // ---- Экран 1 ----

    private void RefreshWelcome()
    {
        _status = _engine.Detect(checkWriteAccess: _dev is null);
        RenderWelcome();
    }

    private void RenderWelcome()
    {
        WelcomeTitle.Text = Loc.GetText(_status.Installed ? "WelcomeTitleInstalled" : "WelcomeTitleDefault");
        StateText.Text = _status.StateText;
        StateText.Foreground = _status.Blocked
            ? DangerBrush
            : _status.Installed ? SuccessBrush : SecondaryBrush;
        InstallButton.Visibility = _status.Installed ? Visibility.Collapsed : Visibility.Visible;
        UninstallButton.Visibility = _status.Installed ? Visibility.Visible : Visibility.Collapsed;
        UninstallButton.Margin = _status.Installed ? new Thickness(0) : new Thickness(10, 0, 0, 0);
        PurgeDataCheck.Visibility = _status.Installed ? Visibility.Visible : Visibility.Collapsed;
        BlockedPanel.Visibility = _status.Blocked ? Visibility.Visible : Visibility.Collapsed;
        BlockedText.Text = _status.BlockedReason;

        // В заблокированном состоянии список компонентов скрыт, чтобы экран оставался плотным.
        var componentsVisibility = _status.Blocked ? Visibility.Collapsed : Visibility.Visible;
        ComponentsTitle.Visibility = componentsVisibility;
        ComponentsText.Visibility = componentsVisibility;

        InstallButton.IsEnabled = !_status.Blocked && !_status.Installed;
        UninstallButton.IsEnabled = _status.CanUninstall;
        PurgeDataCheck.IsEnabled = _status.CanUninstall;

        UpdateDevPanel();
    }

    // ---- Экран 2 ----

    private void PrepareProgressScreen(string titleKey)
    {
        _log.Clear();
        LogText.Text = string.Empty;
        ProgressBackButton.Visibility = Visibility.Collapsed;
        _progressBackAction = null;
        _progressTitleKey = titleKey;
        _progressHintKey = "ProgressHintKeepingOpen";
        _progressBackKey = "BackButtonText";
        _failureTitleKey = null;
        RenderProgressTexts();
        ProgressTitle.Foreground = (Brush)FindResource("TextPrimaryBrush");
        ProgressStageText.Text = Loc.GetText("ProgressStagePreparing");
        ProgressStageText.Foreground = SecondaryBrush;
        AnimateProgress(0);
        ShowScreen(ScreenProgress);
    }

    /// <summary>Перерисовывает статичные надписи экрана прогресса из сохраненных ключей.</summary>
    private void RenderProgressTexts()
    {
        ProgressTitle.Text = Loc.GetText(_progressTitleKey ?? "ProgressTitleInstalling");
        ProgressBackButton.Content = Loc.GetText(_progressBackKey);
        ProgressHint.Text = Loc.GetText(_progressHintKey);

        if (_failureTitleKey is not null)
        {
            ProgressStageText.Text = Loc.GetText(_failureTitleKey);
        }
    }

    private void OnSetupProgress(SetupProgress progress)
    {
        AnimateProgress(progress.Percent);
        ProgressStageText.Text = progress.Message;
        if (progress.AppendToLog)
        {
            AppendLog(progress.Message);
        }
    }

    private void AppendLog(string message)
    {
        if (_log.Length > 0)
        {
            _log.AppendLine();
        }

        _log.Append(message);
        LogText.Text = _log.ToString();
        LogScroll.ScrollToEnd();
    }

    private void AnimateProgress(double value)
    {
        var animation = new DoubleAnimation(value, TimeSpan.FromMilliseconds(240))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };
        ProgressBar.BeginAnimation(ProgressBar.ValueProperty, animation);
    }

    private void ShowProgressFailure(string titleKey, Exception exception)
    {
        _failureTitleKey = titleKey;
        _progressHintKey = "ProgressHintFailed";
        _progressBackKey = "BackButtonText";
        ProgressStageText.Text = Loc.GetText(titleKey);
        ProgressStageText.Foreground = DangerBrush;
        AppendLog(Loc.GetText("LogErrorPrefix", exception.Message));
        ProgressHint.Text = Loc.GetText(_progressHintKey);
        ProgressBackButton.Content = Loc.GetText(_progressBackKey);
        ProgressBackButton.Visibility = Visibility.Visible;
        _progressBackAction = () =>
        {
            RefreshWelcome();
            ShowScreen(ScreenWelcome);
        };
    }

    // ---- Действия ----

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        PrepareProgressScreen("ProgressTitleInstall");
        try
        {
            await _engine.InstallAsync(new Progress<SetupProgress>(OnSetupProgress));
            AnimateProgress(100);
            ShowScreen(ScreenFinish);
        }
        catch (Exception ex)
        {
            ShowProgressFailure("InstallInterruptedTitle", ex);
        }
        finally
        {
            _busy = false;
            UpdateDevPanel();
        }
    }

    private void Uninstall_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        var purge = PurgeDataCheck.IsChecked == true;
        ShowConfirm(
            "ConfirmUninstallTitle",
            purge ? "ConfirmUninstallBodyPurge" : "ConfirmUninstallBodyKeep",
            "ConfirmUninstallWarning",
            "UninstallButtonText",
            destructive: true,
            () => RunUninstallAsync(purge));
    }

    /// <summary>
    /// Автозапуск удаления для --uninstall: пользователь уже нажал «Удалить» в «Приложениях и
    /// возможностях», поэтому подтверждение пропускается, а антиобходная проверка выполняется
    /// внутри <see cref="SetupEngine.UninstallAsync"/> точно так же, как при обычном запуске.
    /// </summary>
    private async void AutoUninstall()
    {
        if (_autoUninstallStarted)
        {
            return;
        }

        _autoUninstallStarted = true;
        await RunUninstallAsync(purge: false);
    }

    private async Task RunUninstallAsync(bool purge)
    {
        _busy = true;
        PrepareProgressScreen("ProgressTitleUninstall");
        try
        {
            await _engine.UninstallAsync(purge, new Progress<SetupProgress>(OnSetupProgress));
            AnimateProgress(100);
            _progressTitleKey = "ProgressTitleUninstalled";
            _progressHintKey = "ProgressHintUninstalled";
            _progressBackKey = "CloseButtonText";
            _failureTitleKey = null;
            RenderProgressTexts();
            ProgressTitle.Foreground = SuccessBrush;
            ProgressBackButton.Visibility = Visibility.Visible;
            _progressBackAction = Close;
        }
        catch (Exception ex)
        {
            ShowProgressFailure("UninstallInterruptedTitle", ex);
        }
        finally
        {
            _busy = false;
            UpdateDevPanel();
        }
    }

    private void Finish_Click(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        if (_dev is not null)
        {
            // Dev-режим: ярлыки не создаются, установленный UiAgent не запускается.
            UpdateDevPanel("Dev-режим: ярлыки и запуск пропущены.");
            Close();
            return;
        }

        var problems = new List<string>();
        if (DesktopShortcutCheck.IsChecked == true)
        {
            var result = _engine.CreateShortcut(SetupEngine.DesktopShortcutPath);
            if (!result.Success)
            {
                problems.Add(result.Message);
            }
        }

        if (StartMenuShortcutCheck.IsChecked == true)
        {
            var result = _engine.CreateShortcut(SetupEngine.StartMenuShortcutPath);
            if (!result.Success)
            {
                problems.Add(result.Message);
            }
        }

        if (OpenUiCheck.IsChecked == true)
        {
            var result = _engine.LaunchApplication();
            if (!result.Success)
            {
                problems.Add(result.Message);
            }
        }

        if (problems.Count > 0)
        {
            MessageBox.Show(
                this,
                string.Join(Environment.NewLine, problems),
                "Kasmilos",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }

        Close();
    }

    // ---- Встроенное подтверждение ----

    private void ShowConfirm(
        string titleKey,
        string bodyKey,
        string? warningKey,
        string acceptKey,
        bool destructive,
        Func<Task> action)
    {
        _confirmKeys = (titleKey, bodyKey, warningKey ?? string.Empty, acceptKey, destructive);
        RenderConfirm();

        _confirmAction = action;
        ConfirmOverlay.Visibility = Visibility.Visible;
    }

    private void RenderConfirm()
    {
        if (_confirmKeys is not { } keys)
        {
            return;
        }

        ConfirmTitleText.Text = Loc.GetText(keys.Title);
        ConfirmBodyText.Text = Loc.GetText(keys.Body);
        ConfirmWarnText.Text = keys.Warning.Length == 0 ? string.Empty : Loc.GetText(keys.Warning);
        ConfirmWarnPanel.Visibility = keys.Warning.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        ConfirmAcceptButton.Content = Loc.GetText(keys.Accept);
        ConfirmAcceptButton.Style = (Style)FindResource(keys.Destructive ? "DangerButtonStyle" : "PrimaryButtonStyle");
    }

    private async void ConfirmAccept_Click(object sender, RoutedEventArgs e)
    {
        ConfirmOverlay.Visibility = Visibility.Collapsed;
        var action = _confirmAction;
        _confirmAction = null;
        if (action is not null)
        {
            await action();
        }
    }

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e)
    {
        _confirmAction = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;
    }

    // ---- Оформление окна ----

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    // ---- Локализация ----

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        ComponentsText.Text = BuildComponentsText();

        if (ScreenProgress.Visibility == Visibility.Visible)
        {
            RenderProgressTexts();
        }
        else if (ScreenWelcome.Visibility == Visibility.Visible)
        {
            // Статус хоста хранится уже переведенным текстом, поэтому его нужно запросить заново.
            RefreshWelcome();
        }

        if (ConfirmOverlay.Visibility == Visibility.Visible)
        {
            RenderConfirm();
        }

        UpdateDevPanel();
    }

    private void ProgressBack_Click(object sender, RoutedEventArgs e)
    {
        var action = _progressBackAction;
        if (action is not null)
        {
            action();
        }
    }

    private void ShowScreen(FrameworkElement screen)
    {
        ScreenWelcome.Visibility = ReferenceEquals(screen, ScreenWelcome) ? Visibility.Visible : Visibility.Collapsed;
        ScreenProgress.Visibility = ReferenceEquals(screen, ScreenProgress) ? Visibility.Visible : Visibility.Collapsed;
        ScreenFinish.Visibility = ReferenceEquals(screen, ScreenFinish) ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- Dev-режим ----

    private void DevScenario_Click(object sender, RoutedEventArgs e)
    {
        if (_dev is null || sender is not FrameworkElement element || element.Tag is not string scenario)
        {
            return;
        }

        _dev.ApplyScenario(scenario);
        _confirmAction = null;
        ConfirmOverlay.Visibility = Visibility.Collapsed;

        if (_dev.Scenario == "error")
        {
            ShowDevErrorPreview();
            return;
        }

        ShowScreen(ScreenWelcome);
        RefreshWelcome();
    }

    private void ShowDevErrorPreview()
    {
        PrepareProgressScreen("ProgressTitleInstall");
        ShowProgressFailure(
            "InstallInterruptedTitle",
            new InvalidOperationException(Loc.GetText("ErrorPayloadCorrupted")));
        UpdateDevPanel();
    }

    private void UpdateDevPanel(string? statusOverride = null)
    {
        if (_dev is null)
        {
            return;
        }

        DevStatusText.Text = statusOverride ?? _dev.Describe();
    }
}
