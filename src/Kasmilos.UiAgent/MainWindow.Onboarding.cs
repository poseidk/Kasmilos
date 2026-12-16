using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Controls;
using Kasmilos.UiAgent.Services;
using Point = System.Windows.Point;

namespace Kasmilos.UiAgent;

/// <summary>Пошаговое обучение: подготовка экранов, spotlight-цели, живые демо и сохранение факта прохождения.</summary>
public partial class MainWindow
{
    private const int OnboardingAutoStartDelayMs = 180;
    private const double HeaderWindowButtonsWidth = 88d;
    private const double OnboardingGaugeDemoRatio = 0.58;
    private const double MinOnboardingCardWidth = 260d;

    private bool _onboardingActive;
    private bool _onboardingClosing;
    private bool _onboardingAutoStartAttempted;
    private bool _devScreenRequested = false;
    private int _onboardingStepIndex = -1;

    private bool _onboardingGaugeDemoActive;
    private CancellationTokenSource? _step1DemoCts;

    private bool _onboardingStep21CascadePlayed;
    private int _scheduleTileCascadeVersion;
    private bool _onboardingQueuedCounterAnimating;
    private List<RecurringBlockRule>? _onboardingDemoRules;
    private List<BlockedPeriod>? _onboardingDemoBlocks;
    private StatusSnapshot? _onboardingDemoSnapshot;
    private int _scheduleDemoCleanupVersion;
    private bool _onboardingScheduleCleanupInProgress;

    private int _policyDemoVersion;
    private CancellationTokenSource? _policyDemoCts;

    private bool _scheduleSettingsTransitionActive;
    private int _scheduleSettingsTransitionVersion;
    private int _scheduleSettingsTransitionTargetIndex = -1;
    private CancellationTokenSource? _scheduleSettingsTransitionCts;

    private void InitializeOnboarding()
    {
        OnboardingView.NextRequested += OnboardingNextRequested;
        OnboardingView.BackRequested += OnboardingBackRequested;
        OnboardingView.SkipRequested += OnboardingSkipRequested;
        OnboardingView.Closed += OnboardingClosed;
        Loaded += MainWindow_OnLoaded;
    }

    private async void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_onboardingAutoStartAttempted)
        {
            return;
        }

        _onboardingAutoStartAttempted = true;

        // В --dev обучение запускается только вручную с Dev-панели.
        if (_devMode || _devScreenRequested
            || _settingsStore.Current.CompletedOnboardingRevision >= UiSettingsStore.CurrentOnboardingRevision
            || IsProtectionActive())
        {
            return;
        }

        await Task.Delay(OnboardingAutoStartDelayMs);

        if (_devMode || _devScreenRequested || _onboardingActive || IsProtectionActive())
        {
            return;
        }

        StartOnboardingTour();
    }

    internal void StartOnboardingTour() => StartOnboardingTour(0);

    internal void StartOnboardingTour(int stepIndex)
    {
        if (_onboardingActive)
        {
            return;
        }

        if (stepIndex < 0 || stepIndex >= OnboardingTour.Steps.Count)
        {
            stepIndex = 0;
        }

        ResetOnboardingDemoStateForTourStart();

        _onboardingActive = true;
        _onboardingClosing = false;
        _onboardingStepIndex = stepIndex;

        var screen = OnboardingTour.Steps[stepIndex].Screen;
        if (IsScheduleScreen(screen))
        {
            ActivateOnboardingScheduleDemo();
        }

        PrepareScreenForOnboardingStep(stepIndex);
        UpdateLayout();

        var target = GetOnboardingTarget(stepIndex);
        OnboardingView.SetDragZone(GetHeaderDragZone());
        OnboardingView.Begin(CreateOnboardingView(stepIndex), target);

        if (screen == OnboardingScreen.StatusPanel)
        {
            StartStep1OnboardingDemo();
        }
        else if (screen == OnboardingScreen.ScheduleTile)
        {
            PlayScheduleTileCascadeOnce();
        }
        else if (screen == OnboardingScreen.RestrictionsModes)
        {
            StartPolicyOnboardingDemo();
        }
    }

    private void OnboardingNextRequested(object? sender, EventArgs e)
    {
        if (!_onboardingActive || _onboardingClosing || _onboardingStepIndex < 0)
        {
            return;
        }

        if (_scheduleSettingsTransitionActive)
        {
            CompleteScheduleToSettingsTransitionImmediately();
            return;
        }

        if (_onboardingStepIndex >= OnboardingTour.Steps.Count - 1)
        {
            FinishOnboarding();
            return;
        }

        var nextIndex = _onboardingStepIndex + 1;
        var currentScreen = OnboardingTour.Steps[_onboardingStepIndex].Screen;
        var nextScreen = OnboardingTour.Steps[nextIndex].Screen;
        if (currentScreen == OnboardingScreen.ScheduleOneOff && nextScreen == OnboardingScreen.NotificationsDevices)
        {
            BeginScheduleToSettingsTransition(nextIndex);
            return;
        }

        GoToOnboardingStep(nextIndex);
    }

    private void OnboardingBackRequested(object? sender, EventArgs e)
    {
        if (!_onboardingActive || _onboardingClosing || _onboardingStepIndex <= 0)
        {
            return;
        }

        if (_scheduleSettingsTransitionActive)
        {
            CancelScheduleToSettingsTransitionForBack();
            return;
        }

        GoToOnboardingStep(_onboardingStepIndex - 1);
    }

    private void OnboardingSkipRequested(object? sender, EventArgs e) => FinishOnboarding();

    private void OnboardingClosed(object? sender, EventArgs e)
    {
        _onboardingActive = false;
        _onboardingClosing = false;
        _onboardingStepIndex = -1;

        CancelScheduleToSettingsTransitionCore();
        _policyDemoVersion++;
        _policyDemoCts?.Cancel();
        _policyDemoCts?.Dispose();
        _policyDemoCts = null;
        if (_policyOnboardingDemoActive || _policyOnboardingSavedDraft is not null)
        {
            RestorePolicyOnboardingDemoDraft(animate: false);
        }

        _step1DemoCts?.Cancel();
        _step1DemoCts?.Dispose();
        _step1DemoCts = null;
        _onboardingGaugeDemoActive = false;
        OnboardingView.HideVirtualCursor(animate: false);

        if (_onboardingDemoSnapshot is not null || _onboardingScheduleCleanupInProgress)
        {
            CompleteOnboardingScheduleCleanupImmediate();
        }
        else
        {
            _onboardingDemoRules = null;
            _onboardingDemoBlocks = null;
        }
    }

    private void GoToOnboardingStep(int index)
    {
        if (index < 0 || index >= OnboardingTour.Steps.Count)
        {
            return;
        }

        var nextStep = OnboardingTour.Steps[index];
        var previousStep = _onboardingStepIndex >= 0 && _onboardingStepIndex < OnboardingTour.Steps.Count
            ? OnboardingTour.Steps[_onboardingStepIndex]
            : null;

        if (previousStep is not null)
        {
            if (previousStep.Screen == OnboardingScreen.StatusPanel && nextStep.Screen != OnboardingScreen.StatusPanel)
            {
                StopStep1OnboardingDemo(restoreGauge: true);
            }

            if (previousStep.Screen == OnboardingScreen.RestrictionsModes && nextStep.Screen != OnboardingScreen.RestrictionsModes)
            {
                CancelPolicyOnboardingDemo();
            }

            if (previousStep.Screen == OnboardingScreen.ScheduleTile && nextStep.Screen != OnboardingScreen.ScheduleTile)
            {
                CancelScheduleTileCascade(settle: true);
            }
        }

        if (!IsScheduleScreen(nextStep.Screen))
        {
            CancelScheduleTileCascade(settle: true);
        }

        var nextIsSchedule = IsScheduleScreen(nextStep.Screen);
        if (nextIsSchedule)
        {
            ActivateOnboardingScheduleDemo();
        }
        else if (previousStep is not null && IsScheduleScreen(previousStep.Screen) && !_scheduleSettingsTransitionActive)
        {
            BeginOnboardingScheduleCleanup(animate: true);
        }

        _onboardingStepIndex = index;
        PrepareScreenForOnboardingStep(index);
        UpdateLayout();

        var target = GetOnboardingTarget(index);
        OnboardingView.SetDragZone(GetHeaderDragZone());
        OnboardingView.GoToStep(CreateOnboardingView(index), target);

        if (nextStep.Screen == OnboardingScreen.StatusPanel)
        {
            StartStep1OnboardingDemo();
        }
        else if (nextStep.Screen == OnboardingScreen.ScheduleTile)
        {
            PlayScheduleTileCascadeOnce();
        }
        else if (nextStep.Screen == OnboardingScreen.RestrictionsModes)
        {
            StartPolicyOnboardingDemo();
        }
    }

    private void FinishOnboarding()
    {
        if (_onboardingClosing)
        {
            return;
        }

        _onboardingClosing = true;
        _settingsStore.Update(settings => settings.CompletedOnboardingRevision = UiSettingsStore.CurrentOnboardingRevision);

        CancelScheduleToSettingsTransitionCore();
        StopStep1OnboardingDemo(restoreGauge: true);
        CancelPolicyOnboardingDemo();

        if (_onboardingDemoSnapshot is not null)
        {
            CancelScheduleTileCascade(settle: true);
            BeginOnboardingScheduleCleanup(animate: true);
        }

        OnboardingView.Close();
    }

    internal bool HandleOnboardingEscape()
    {
        if (!_onboardingActive)
        {
            return false;
        }

        FinishOnboarding();
        return true;
    }

    private OnboardingStepView CreateOnboardingView(int index)
    {
        var step = OnboardingTour.Steps[index];
        double? maxCardWidth = null;
        Rect? placementBounds = null;

        if (step.Screen is OnboardingScreen.ScheduleRecurring or OnboardingScreen.ScheduleOneOff
            && ScheduleModalControl is not null)
        {
            var tabStrip = GetElementBounds(ScheduleModalControl.TabStripTarget);
            if (tabStrip.Width > 0 && tabStrip.Height > 0 && RootGrid.ActualWidth > 0)
            {
                placementBounds = new Rect(
                    tabStrip.Right,
                    0,
                    Math.Max(0, RootGrid.ActualWidth - tabStrip.Right),
                    tabStrip.Bottom);
            }
        }

        Rect? containerBounds = null;
        var matchSpotlightHeight = false;
        var matchSpotlightWidth = false;

        if (step.Screen is OnboardingScreen.RestrictionsModes
            or OnboardingScreen.RestrictionsTimers
            or OnboardingScreen.RestrictionsUnlock)
        {
            var settingsBounds = GetElementBounds(SettingsModalCard);
            if (!settingsBounds.IsEmpty && settingsBounds.Width > 0 && settingsBounds.Height > 0)
            {
                containerBounds = settingsBounds;
            }

            matchSpotlightHeight = step.Screen is OnboardingScreen.RestrictionsTimers
                or OnboardingScreen.RestrictionsUnlock;
        }
        else if (step.Screen == OnboardingScreen.GuardStart)
        {
            matchSpotlightWidth = true;
        }

        return new OnboardingStepView(
            step.TitleKey,
            step.BodyKey,
            step.DotIndex,
            step.EpisodeIndex,
            step.EpisodeCount,
            index == 0,
            index == OnboardingTour.Steps.Count - 1,
            step.Placement,
            maxCardWidth,
            placementBounds,
            containerBounds,
            matchSpotlightHeight,
            matchSpotlightWidth);
    }

    private void PrepareScreenForOnboardingStep(int index)
    {
        var screen = OnboardingTour.Steps[index].Screen;

        switch (screen)
        {
            case OnboardingScreen.StatusPanel:
            case OnboardingScreen.ScheduleTile:
                CloseOverlayInstant(SettingsOverlay);
                CloseOverlayInstant(ScheduleModalControl);
                break;

            case OnboardingScreen.ScheduleRecurring:
                CloseOverlayInstant(SettingsOverlay);
                ShowScheduleForOnboarding();
                ScheduleModalControl.SelectRecurringTab();
                ScheduleModalControl.SettleAnimationsForOnboarding();
                break;

            case OnboardingScreen.ScheduleOneOff:
                CloseOverlayInstant(SettingsOverlay);
                ShowScheduleForOnboarding();
                ScheduleModalControl.SelectOneOffTab();
                ScheduleModalControl.SettleAnimationsForOnboarding();
                break;

            case OnboardingScreen.NotificationsDevices:
            case OnboardingScreen.NotificationsAlerts:
                if (ScheduleModalControl.Visibility == Visibility.Visible)
                {
                    HideOverlay(ScheduleModalControl);
                }

                if (SettingsOverlay.Visibility != Visibility.Visible)
                {
                    OpenSettings();
                }

                SettingsTabNotifications.IsChecked = true;
                SettleSettingsAnimationsForOnboarding();
                break;

            case OnboardingScreen.RestrictionsModes:
            case OnboardingScreen.RestrictionsTimers:
            case OnboardingScreen.RestrictionsUnlock:
                if (ScheduleModalControl.Visibility == Visibility.Visible)
                {
                    HideOverlay(ScheduleModalControl);
                }

                if (SettingsOverlay.Visibility != Visibility.Visible)
                {
                    OpenSettings();
                }

                SettingsTabUnlock.IsChecked = true;
                SettleSettingsAnimationsForOnboarding();
                break;

            case OnboardingScreen.GuardStart:
                if (SettingsOverlay.Visibility == Visibility.Visible)
                {
                    HideOverlay(SettingsOverlay);
                }

                CloseOverlayInstant(ScheduleModalControl);
                break;
        }
    }

    private void ShowScheduleForOnboarding()
    {
        if (ScheduleModalControl.Visibility != Visibility.Visible || ScheduleModalControl.Opacity < 0.999)
        {
            ShowOverlayInstant(ScheduleModalControl);
        }

        ScheduleModalControl.Tick(DateTimeOffset.UtcNow);
    }

    private Rect GetOnboardingTarget(int index)
    {
        var screen = OnboardingTour.Steps[index].Screen;
        Rect target = screen switch
        {
            OnboardingScreen.StatusPanel => GetUnionBounds(StatusPanelCard, LimitPanelCard),
            OnboardingScreen.ScheduleTile => GetElementBounds(SchedulePanelCard),
            OnboardingScreen.ScheduleRecurring => GetElementBounds(ScheduleModalControl.RecurringContentTarget),
            OnboardingScreen.ScheduleOneOff => GetElementBounds(ScheduleModalControl.OneOffContentTarget),
            OnboardingScreen.NotificationsDevices => GetUnionBounds(VolumePanel, PrimaryDeviceCombo, SecondaryDeviceCombo),
            OnboardingScreen.NotificationsAlerts => GetUnionBounds(
                SettingsTestTitleText, SettingsTestButtonsPanel, SettingsTestHintText, CheckSoundButton),
            OnboardingScreen.RestrictionsModes => GetElementBounds(ProtectionModeSwitch),
            OnboardingScreen.RestrictionsTimers => GetElementBounds(SettingsPolicyTimersGrid),
            OnboardingScreen.RestrictionsUnlock => GetElementBounds(SettingsPolicyUnlockColumn),
            OnboardingScreen.GuardStart => GetElementBounds(GuardShieldPanel),
            _ => Rect.Empty
        };

        return target.IsEmpty || target.Width <= 0 || target.Height <= 0
            ? new Rect(40, 80, 300, 160)
            : target;
    }

    private Rect GetElementBounds(FrameworkElement? element)
    {
        if (element is null || !element.IsVisible || element.ActualWidth <= 0 || element.ActualHeight <= 0)
        {
            return Rect.Empty;
        }

        var transform = element.TransformToAncestor(RootGrid);
        return transform.TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
    }

    private Rect GetUnionBounds(params FrameworkElement?[] elements)
    {
        var result = Rect.Empty;
        foreach (var element in elements)
        {
            var bounds = GetElementBounds(element);
            if (bounds.IsEmpty || bounds.Width <= 0 || bounds.Height <= 0)
            {
                continue;
            }

            result = result.IsEmpty ? bounds : Rect.Union(result, bounds);
        }

        return result;
    }

    private Rect GetHeaderDragZone()
    {
        if (HeaderBar.ActualWidth <= 0 || HeaderBar.ActualHeight <= 0)
        {
            return new Rect(14, 7, Math.Max(0, RootGrid.ActualWidth - 120), 34);
        }

        var origin = HeaderBar.TransformToVisual(RootGrid).Transform(new Point(0, 0));
        var width = Math.Max(0, HeaderBar.ActualWidth - HeaderWindowButtonsWidth);
        return new Rect(origin.X, origin.Y, width, HeaderBar.ActualHeight);
    }

    private void CloseOverlayInstant(FrameworkElement overlay)
    {
        if (overlay.Visibility != Visibility.Visible)
        {
            overlay.Opacity = 0;
            return;
        }

        NextOverlayFadeVersion(overlay);
        overlay.BeginAnimation(OpacityProperty, null);
        overlay.Opacity = 0;
        overlay.Visibility = Visibility.Collapsed;
    }

    private void ShowOverlayInstant(FrameworkElement overlay)
    {
        NextOverlayFadeVersion(overlay);
        overlay.BeginAnimation(OpacityProperty, null);
        overlay.Opacity = 1;
        overlay.Visibility = Visibility.Visible;
    }

    // ---- Общие помощники демо-сцен ----

    private static bool IsScheduleScreen(OnboardingScreen screen) =>
        screen is OnboardingScreen.ScheduleTile
            or OnboardingScreen.ScheduleRecurring
            or OnboardingScreen.ScheduleOneOff;

    private static int FindOnboardingStepIndex(OnboardingScreen screen)
    {
        for (var i = 0; i < OnboardingTour.Steps.Count; i++)
        {
            if (OnboardingTour.Steps[i].Screen == screen)
            {
                return i;
            }
        }

        return -1;
    }

    private void ResetOnboardingDemoStateForTourStart()
    {
        StopStep1OnboardingDemo(restoreGauge: true);
        CancelPolicyOnboardingDemo();
        CompleteOnboardingScheduleCleanupImmediate();
        CancelScheduleToSettingsTransitionCore();
        _onboardingStep21CascadePlayed = false;
        _onboardingQueuedCounterAnimating = false;
        _onboardingDemoRules = null;
        _onboardingDemoBlocks = null;
        _onboardingDemoSnapshot = null;
        OnboardingView.HideVirtualCursor(animate: false);
    }

    // ---- Шаг 1: демо-прогресс-бар и виртуальный курсор ----

    private StatusSnapshot GetSnapshotForOnboardingDemo()
    {
        if (_snapshot is not null)
        {
            return _snapshot;
        }

        var state = _offlineState ?? new LimiterState
        {
            CurrentGameDay = LimiterState.GetGameDay(DateTime.Now)
        };
        return CreateOfflineSnapshot(state);
    }

    private void ApplyFuelGaugeForSnapshot(
        StatusSnapshot snapshot,
        bool allowOnboardingDemo,
        bool animateColorTransition = false)
    {
        if (allowOnboardingDemo && _onboardingGaugeDemoActive)
        {
            var limit = snapshot.DailyLimitMinutes > 0
                ? snapshot.DailyLimitMinutes
                : LimiterConstants.DefaultDailyLimitMinutes;
            var remaining = limit * 60d * OnboardingGaugeDemoRatio;
            FuelGauge.ApplyStatusAnimated(
                limit,
                remaining,
                false,
                hasData: true,
                FormatGameDay(snapshot.CurrentGameDay),
                snapshot.ResetHourLocal,
                null,
                blockGraceActive: false);
            return;
        }

        var blockGraceActive = !_offlineMode
            && snapshot.IsBlockGraceActive
            && snapshot.BlockGraceRemainingSeconds > 0;

        if (animateColorTransition)
        {
            FuelGauge.ApplyStatusAnimated(
                snapshot.DailyLimitMinutes,
                snapshot.RemainingSeconds,
                snapshot.IsCurrentlyBlocked,
                hasData: !_offlineMode,
                FormatGameDay(snapshot.CurrentGameDay),
                snapshot.ResetHourLocal,
                snapshot.CurrentBlockEndsAtUtc,
                blockGraceActive,
                snapshot.BlockGraceRemainingSeconds);
            return;
        }

        FuelGauge.ApplyStatus(
            snapshot.DailyLimitMinutes,
            snapshot.RemainingSeconds,
            snapshot.IsCurrentlyBlocked,
            hasData: !_offlineMode,
            FormatGameDay(snapshot.CurrentGameDay),
            snapshot.ResetHourLocal,
            snapshot.CurrentBlockEndsAtUtc,
            blockGraceActive,
            snapshot.BlockGraceRemainingSeconds);
    }

    private void StartStep1OnboardingDemo()
    {
        if (!_onboardingActive)
        {
            return;
        }

        _step1DemoCts?.Cancel();
        _step1DemoCts = new CancellationTokenSource();
        _onboardingGaugeDemoActive = true;
        ApplyFuelGaugeForSnapshot(GetSnapshotForOnboardingDemo(), allowOnboardingDemo: true);
        _ = RunStep1OnboardingDemoLoopAsync(_step1DemoCts.Token);
    }

    private async Task RunStep1OnboardingDemoLoopAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(550, token);
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseOut };
            var easeOut = new CubicEase { EasingMode = EasingMode.EaseInOut };

            while (!token.IsCancellationRequested && _onboardingActive && _onboardingGaugeDemoActive)
            {
                var rect = GetElementBounds(FuelGauge);
                if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0)
                {
                    await Task.Delay(200, token);
                    continue;
                }

                var start = new Point(rect.Left + rect.Width * 0.78, rect.Top + rect.Height + 12);
                var target = new Point(rect.Left + rect.Width * 0.48, rect.Top + 22);

                OnboardingView.ShowVirtualCursor(start, animate: true);
                await Task.Delay(160, token);

                OnboardingView.MoveVirtualCursor(target, 650, easeIn);
                await Task.Delay(650, token);
                if (token.IsCancellationRequested)
                {
                    break;
                }

                FuelGauge.SetOnboardingHovered(true);
                await Task.Delay(1400, token);
                if (token.IsCancellationRequested)
                {
                    break;
                }

                OnboardingView.MoveVirtualCursor(start, 550, easeOut);
                FuelGauge.SetOnboardingHovered(false);
                await Task.Delay(550, token);
                await Task.Delay(900, token);
                if (token.IsCancellationRequested)
                {
                    break;
                }

                OnboardingView.HideVirtualCursor(animate: true);
                await Task.Delay(250, token);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void StopStep1OnboardingDemo(bool restoreGauge)
    {
        _step1DemoCts?.Cancel();
        _step1DemoCts = null;
        OnboardingView.HideVirtualCursor(animate: false);
        FuelGauge.SetOnboardingHovered(false);

        if (!_onboardingGaugeDemoActive)
        {
            return;
        }

        _onboardingGaugeDemoActive = false;
        if (restoreGauge)
        {
            ApplyFuelGaugeForSnapshot(
                GetSnapshotForOnboardingDemo(),
                allowOnboardingDemo: false,
                animateColorTransition: true);
        }
    }

    // ---- Шаг 2: временные демо-данные расписания ----

    private void EnsureOnboardingDemoData()
    {
        if (_onboardingDemoRules is not null && _onboardingDemoBlocks is not null)
        {
            return;
        }

        var weekdayMask = (int)(DaysOfWeekMask.Monday
            | DaysOfWeekMask.Tuesday
            | DaysOfWeekMask.Wednesday
            | DaysOfWeekMask.Thursday
            | DaysOfWeekMask.Friday);
        var weekendMask = (int)(DaysOfWeekMask.Saturday | DaysOfWeekMask.Sunday);
        var createdAt = DateTimeOffset.UtcNow.AddDays(-2);

        _onboardingDemoRules =
        [
            new RecurringBlockRule
            {
                Id = "onboarding-demo-weeknight",
                DaysMask = weekdayMask,
                StartMinuteOfDay = 22 * 60,
                EndMinuteOfDay = 7 * 60,
                Enabled = true,
                CreatedAtUtc = createdAt,
                HasTriggeredSinceCreation = true
            },
            new RecurringBlockRule
            {
                Id = "onboarding-demo-weekday-study",
                DaysMask = weekdayMask,
                StartMinuteOfDay = 9 * 60,
                EndMinuteOfDay = 15 * 60,
                Enabled = true,
                CreatedAtUtc = createdAt,
                HasTriggeredSinceCreation = true
            },
            new RecurringBlockRule
            {
                Id = "onboarding-demo-weekend-night",
                DaysMask = weekendMask,
                StartMinuteOfDay = 23 * 60,
                EndMinuteOfDay = 9 * 60,
                Enabled = true,
                CreatedAtUtc = createdAt,
                HasTriggeredSinceCreation = true
            },
            new RecurringBlockRule
            {
                Id = "onboarding-demo-evening",
                DaysMask = (int)DaysOfWeekMask.All,
                StartMinuteOfDay = 18 * 60,
                EndMinuteOfDay = 20 * 60,
                Enabled = true,
                CreatedAtUtc = createdAt,
                HasTriggeredSinceCreation = true
            }
        ];

        var offsets = new List<int>();
        while (offsets.Count < 2)
        {
            var offset = Random.Shared.Next(1, 15);
            if (!offsets.Contains(offset))
            {
                offsets.Add(offset);
            }
        }

        offsets.Sort();
        var blocks = new List<BlockedPeriod>();
        var today = DateTime.Today;
        foreach (var offset in offsets)
        {
            var startLocal = today.AddDays(offset).AddHours(Random.Shared.Next(17, 21));
            var durationHours = Random.Shared.Next(2, 5);
            var endLocal = startLocal.AddHours(durationHours);
            blocks.Add(new BlockedPeriod(
                Guid.NewGuid(),
                ToUtcOffset(startLocal),
                ToUtcOffset(endLocal),
                "Kasmilos onboarding",
                BlockKind.CustomDate));
        }

        _onboardingDemoBlocks = blocks.OrderBy(block => block.StartUtc).ToList();
    }

    private void ActivateOnboardingScheduleDemo()
    {
        EnsureOnboardingDemoData();
        if (_onboardingDemoSnapshot is not null)
        {
            return;
        }

        var baseSnapshot = GetSnapshotForOnboardingDemo();
        _onboardingDemoSnapshot = baseSnapshot with
        {
            RecurringRules = _onboardingDemoRules!.ToArray(),
            BlockedPeriods = _onboardingDemoBlocks!.ToArray()
        };

        UpdateBlocksCard();
        ScheduleModalControl.Tick(DateTimeOffset.UtcNow);
    }

    private void PlayScheduleTileCascadeOnce()
    {
        if (!_onboardingActive || _onboardingStep21CascadePlayed || _onboardingDemoSnapshot is null)
        {
            return;
        }

        _onboardingStep21CascadePlayed = true;
        _ = PlayScheduleTileCascadeAsync();
    }

    private async Task PlayScheduleTileCascadeAsync()
    {
        var version = ++_scheduleTileCascadeVersion;
        UpdateLayout();

        var rows = new List<FrameworkElement>();
        if (ScheduleRulesPanel is not null)
        {
            rows.AddRange(ScheduleRulesPanel.Children.OfType<FrameworkElement>());
        }

        if (ScheduleRulesMoreText is not null && ScheduleRulesMoreText.Visibility == Visibility.Visible)
        {
            rows.Add(ScheduleRulesMoreText);
        }

        if (ScheduleNearestText is not null)
        {
            rows.Add(ScheduleNearestText);
        }

        _onboardingQueuedCounterAnimating = true;
        if (ScheduleQueuedText is not null)
        {
            ResetElementAnimation(ScheduleQueuedText);
            ScheduleQueuedText.Text = L("ScheduleQueued", 0);
        }

        const int staggerMs = 90;
        const int rowDurationMs = 240;
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            var shift = EnsureOnboardingTranslate(row);
            row.Opacity = 0;
            shift.Y = -4;
            row.BeginAnimation(
                OpacityProperty,
                new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(rowDurationMs))
                {
                    BeginTime = TimeSpan.FromMilliseconds(i * staggerMs),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
            shift.BeginAnimation(
                TranslateTransform.YProperty,
                new DoubleAnimation(-4, 0, TimeSpan.FromMilliseconds(rowDurationMs))
                {
                    BeginTime = TimeSpan.FromMilliseconds(i * staggerMs),
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                });
        }

        try
        {
            var waitMs = Math.Max(0, rows.Count - 1) * staggerMs + rowDurationMs + 80;
            await Task.Delay(waitMs);
            if (version != _scheduleTileCascadeVersion || !_onboardingActive || _onboardingDemoSnapshot is null)
            {
                return;
            }

            if (ScheduleQueuedText is not null)
            {
                var counterShift = EnsureOnboardingTranslate(ScheduleQueuedText);
                var outAnim = new DoubleAnimation(ScheduleQueuedText.Opacity, 0, TimeSpan.FromMilliseconds(90))
                {
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn }
                };
                outAnim.Completed += (_, _) =>
                {
                    if (version != _scheduleTileCascadeVersion)
                    {
                        return;
                    }
                };
                ScheduleQueuedText.BeginAnimation(OpacityProperty, outAnim);
                await Task.Delay(95);
                if (version != _scheduleTileCascadeVersion || _onboardingDemoSnapshot is null)
                {
                    return;
                }

                var count = _onboardingDemoSnapshot.BlockedPeriods.Count(
                    period => period.EndUtc > DateTimeOffset.UtcNow && period.Kind != BlockKind.Instant);
                ScheduleQueuedText.BeginAnimation(OpacityProperty, null);
                ScheduleQueuedText.Text = L("ScheduleQueued", count);
                ScheduleQueuedText.Opacity = 0;
                counterShift.BeginAnimation(TranslateTransform.YProperty, null);
                counterShift.Y = 4;
                _onboardingQueuedCounterAnimating = false;

                ScheduleQueuedText.BeginAnimation(
                    OpacityProperty,
                    new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                counterShift.BeginAnimation(
                    TranslateTransform.YProperty,
                    new DoubleAnimation(4, 0, TimeSpan.FromMilliseconds(160))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
                    });
                await Task.Delay(170);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelScheduleTileCascade(bool settle)
    {
        _scheduleTileCascadeVersion++;
        _onboardingQueuedCounterAnimating = false;
        if (!settle)
        {
            return;
        }

        if (ScheduleRulesPanel is not null)
        {
            foreach (var child in ScheduleRulesPanel.Children.OfType<FrameworkElement>())
            {
                ResetElementAnimation(child);
            }
        }

        if (ScheduleNearestText is not null)
        {
            ResetElementAnimation(ScheduleNearestText);
        }

        if (ScheduleQueuedText is not null)
        {
            ResetElementAnimation(ScheduleQueuedText);
            if (_onboardingDemoSnapshot is not null)
            {
                var count = _onboardingDemoSnapshot.BlockedPeriods.Count(
                    period => period.EndUtc > DateTimeOffset.UtcNow && period.Kind != BlockKind.Instant);
                ScheduleQueuedText.Text = L("ScheduleQueued", count);
            }
        }
    }

    private static TranslateTransform EnsureOnboardingTranslate(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform existing)
        {
            return existing;
        }

        var transform = new TranslateTransform();
        element.RenderTransform = transform;
        return transform;
    }

    private static void ResetElementAnimation(FrameworkElement element)
    {
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = 1;
        if (element.RenderTransform is TranslateTransform transform)
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = 0;
        }
    }

    private static void AnimateElementsOpacity(
        IReadOnlyList<FrameworkElement> elements,
        double target,
        int durationMs,
        Action? completed = null)
    {
        var remaining = elements.Count;
        if (remaining == 0)
        {
            completed?.Invoke();
            return;
        }

        foreach (var element in elements)
        {
            var current = element.Opacity;
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = current;

            if (durationMs <= 0)
            {
                element.Opacity = target;
                if (--remaining == 0)
                {
                    completed?.Invoke();
                }

                continue;
            }

            var fade = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(durationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                element.BeginAnimation(OpacityProperty, null);
                element.Opacity = target;
                if (--remaining == 0)
                {
                    completed?.Invoke();
                }
            };
            element.BeginAnimation(OpacityProperty, fade);
        }
    }

    private void BeginOnboardingScheduleCleanup(bool animate, Action? onCompleted = null)
    {
        CancelScheduleTileCascade(settle: true);
        if (_onboardingDemoSnapshot is null)
        {
            onCompleted?.Invoke();
            return;
        }

        var version = ++_scheduleDemoCleanupVersion;
        _onboardingScheduleCleanupInProgress = true;
        var tileElements = new FrameworkElement[]
        {
            ScheduleRulesPanel,
            ScheduleNearestText,
            ScheduleQueuedText
        };

        void FinishClear()
        {
            if (version != _scheduleDemoCleanupVersion)
            {
                return;
            }

            _onboardingDemoSnapshot = null;
            _onboardingDemoRules = null;
            _onboardingDemoBlocks = null;
            _onboardingQueuedCounterAnimating = false;
            UpdateBlocksCard();
            ScheduleModalControl.RefreshFromSnapshot(DateTimeOffset.UtcNow);
            _onboardingScheduleCleanupInProgress = false;

            if (animate)
            {
                AnimateElementsOpacity(tileElements, 1d, 180);
                ScheduleModalControl.AnimateContentOpacity(1d, 180);
            }
            else
            {
                foreach (var element in tileElements)
                {
                    ResetElementAnimation(element);
                }

                ScheduleModalControl.AnimateContentOpacity(1d, 0);
            }

            onCompleted?.Invoke();
        }

        if (!animate)
        {
            FinishClear();
            return;
        }

        var pending = 2;
        void StepDone()
        {
            if (--pending == 0)
            {
                FinishClear();
            }
        }

        AnimateElementsOpacity(tileElements, 0d, 160, StepDone);
        ScheduleModalControl.AnimateContentOpacity(0d, 160, StepDone);
    }

    private void CompleteOnboardingScheduleCleanupImmediate()
    {
        _scheduleDemoCleanupVersion++;
        CancelScheduleTileCascade(settle: true);
        _onboardingDemoSnapshot = null;
        _onboardingDemoRules = null;
        _onboardingDemoBlocks = null;
        _onboardingQueuedCounterAnimating = false;
        _onboardingScheduleCleanupInProgress = false;

        if (ScheduleRulesPanel is not null)
        {
            ResetElementAnimation(ScheduleRulesPanel);
        }

        if (ScheduleNearestText is not null)
        {
            ResetElementAnimation(ScheduleNearestText);
        }

        if (ScheduleQueuedText is not null)
        {
            ResetElementAnimation(ScheduleQueuedText);
        }

        if (ScheduleModalControl is not null)
        {
            ScheduleModalControl.AnimateContentOpacity(1d, 0);
            ScheduleModalControl.RefreshFromSnapshot(DateTimeOffset.UtcNow);
        }

        UpdateBlocksCard();
    }

    private void CancelOnboardingScheduleCleanup()
    {
        _scheduleDemoCleanupVersion++;
        _onboardingScheduleCleanupInProgress = false;
        if (ScheduleRulesPanel is not null)
        {
            ResetElementAnimation(ScheduleRulesPanel);
        }

        if (ScheduleNearestText is not null)
        {
            ResetElementAnimation(ScheduleNearestText);
        }

        if (ScheduleQueuedText is not null)
        {
            ResetElementAnimation(ScheduleQueuedText);
        }

        ScheduleModalControl.AnimateContentOpacity(1d, 0);
    }

    // ---- Шаг 4.1: живое демо Soft/Hard ----

    private void StartPolicyOnboardingDemo()
    {
        if (!_onboardingActive)
        {
            return;
        }

        _policyDemoVersion++;
        _policyDemoCts?.Cancel();
        _policyDemoCts = new CancellationTokenSource();
        var version = _policyDemoVersion;
        _ = RunPolicyOnboardingDemoAsync(version, _policyDemoCts.Token);
    }

    private async Task RunPolicyOnboardingDemoAsync(int version, CancellationToken token)
    {
        bool IsCurrent() =>
            token.IsCancellationRequested
            || !_onboardingActive
            || _onboardingClosing
            || version != _policyDemoVersion
            || _onboardingStepIndex < 0
            || _onboardingStepIndex >= OnboardingTour.Steps.Count
            || OnboardingTour.Steps[_onboardingStepIndex].Screen != OnboardingScreen.RestrictionsModes;

        try
        {
            BeginPolicyOnboardingDemoDraft();
            SetPolicyOnboardingDemoMode(ProtectionMode.Soft, animate: false);
            await Task.Delay(650, token);
            if (IsCurrent())
            {
                return;
            }

            OnboardingView.SetDemoPresentation(clear: true, durationMs: 260);
            await Task.Delay(780, token);
            if (IsCurrent())
            {
                return;
            }

            SetPolicyOnboardingDemoMode(ProtectionMode.Hard);
            await Task.Delay(780, token);
            if (IsCurrent())
            {
                return;
            }

            SetPolicyOnboardingDemoMode(ProtectionMode.Soft);
            await Task.Delay(780, token);
            if (IsCurrent())
            {
                return;
            }

            RestorePolicyOnboardingDemoDraft(animate: false);
            OnboardingView.SetDemoPresentation(clear: false, durationMs: 300);
            await Task.Delay(300, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CancelPolicyOnboardingDemo()
    {
        _policyDemoVersion++;
        _policyDemoCts?.Cancel();
        _policyDemoCts = null;

        if (_policyOnboardingDemoActive || _policyOnboardingSavedDraft is not null)
        {
            RestorePolicyOnboardingDemoDraft(animate: _onboardingActive && !_onboardingClosing);
        }

        if (_onboardingActive && !_onboardingClosing)
        {
            OnboardingView.SetDemoPresentation(clear: false, durationMs: 180);
        }
    }

    // ---- Бесшовный мост 2.3 -> 3.1 через кнопку «Настройки» ----

    private void BeginScheduleToSettingsTransition(int targetIndex)
    {
        if (_scheduleSettingsTransitionActive)
        {
            return;
        }

        _scheduleSettingsTransitionVersion++;
        _scheduleSettingsTransitionCts?.Cancel();
        _scheduleSettingsTransitionCts = new CancellationTokenSource();
        _scheduleSettingsTransitionActive = true;
        _scheduleSettingsTransitionTargetIndex = targetIndex;
        var version = _scheduleSettingsTransitionVersion;
        var token = _scheduleSettingsTransitionCts.Token;

        var previousTarget = GetOnboardingTarget(_onboardingStepIndex);
        UpdateLayout();
        var settingsRect = GetElementBounds(SettingsButton);
        if (settingsRect.IsEmpty || settingsRect.Width <= 0 || settingsRect.Height <= 0)
        {
            settingsRect = new Rect(24, Math.Max(0, RootGrid.ActualHeight - 48), 120, 34);
        }

        CancelScheduleTileCascade(settle: true);
        OnboardingView.AnimateCardOpacity(0, 160);
        BeginOnboardingScheduleCleanup(animate: true);
        HideOverlay(ScheduleModalControl);
        OnboardingView.MoveSpotlightTo(settingsRect, 240);

        _ = RunScheduleToSettingsTransitionAsync(version, targetIndex, previousTarget, settingsRect, token);
    }

    private async Task RunScheduleToSettingsTransitionAsync(
        int version,
        int targetIndex,
        Rect previousTarget,
        Rect settingsRect,
        CancellationToken token)
    {
        bool IsCurrent() =>
            token.IsCancellationRequested
            || !_scheduleSettingsTransitionActive
            || version != _scheduleSettingsTransitionVersion
            || !_onboardingActive;

        try
        {
            await Task.Delay(120, token);
            if (IsCurrent())
            {
                return;
            }

            var startCenter = new Point(
                previousTarget.Left + previousTarget.Width / 2d,
                previousTarget.Top + previousTarget.Height / 2d);
            var endCenter = new Point(
                settingsRect.Left + settingsRect.Width / 2d,
                settingsRect.Top + settingsRect.Height / 2d);

            OnboardingView.ShowVirtualCursor(startCenter, animate: true);
            await Task.Delay(130, token);
            if (IsCurrent())
            {
                return;
            }

            OnboardingView.MoveVirtualCursor(
                endCenter,
                300,
                new CubicEase { EasingMode = EasingMode.EaseInOut });
            await Task.Delay(300, token);
            if (IsCurrent())
            {
                return;
            }

            OnboardingView.PulseVirtualCursor();
            await Task.Delay(90, token);
            if (IsCurrent())
            {
                return;
            }

            _onboardingStepIndex = targetIndex;
            PrepareScreenForOnboardingStep(targetIndex);
            UpdateLayout();

            var target = GetOnboardingTarget(targetIndex);
            OnboardingView.SetDragZone(GetHeaderDragZone());
            OnboardingView.GoToStep(CreateOnboardingView(targetIndex), target);

            await Task.Delay(220, token);
            if (version != _scheduleSettingsTransitionVersion)
            {
                return;
            }

            OnboardingView.HideVirtualCursor(animate: true);
            _scheduleSettingsTransitionActive = false;
            _scheduleSettingsTransitionTargetIndex = -1;
            _scheduleSettingsTransitionCts = null;
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void CompleteScheduleToSettingsTransitionImmediately()
    {
        if (!_scheduleSettingsTransitionActive)
        {
            return;
        }

        var targetIndex = _scheduleSettingsTransitionTargetIndex;
        CancelScheduleToSettingsTransitionCore();
        CloseOverlayInstant(ScheduleModalControl);
        CompleteOnboardingScheduleCleanupImmediate();

        if (targetIndex < 0 || targetIndex >= OnboardingTour.Steps.Count)
        {
            return;
        }

        _onboardingStepIndex = targetIndex;
        PrepareScreenForOnboardingStep(targetIndex);
        UpdateLayout();

        var target = GetOnboardingTarget(targetIndex);
        OnboardingView.SetDragZone(GetHeaderDragZone());
        OnboardingView.GoToStep(CreateOnboardingView(targetIndex), target);
    }

    private void CancelScheduleToSettingsTransitionCore()
    {
        _scheduleSettingsTransitionVersion++;
        _scheduleSettingsTransitionCts?.Cancel();
        _scheduleSettingsTransitionCts = null;
        _scheduleSettingsTransitionActive = false;
        _scheduleSettingsTransitionTargetIndex = -1;
        OnboardingView.HideVirtualCursor(animate: false);
    }

    private void CancelScheduleToSettingsTransitionForBack()
    {
        if (!_scheduleSettingsTransitionActive)
        {
            return;
        }

        CancelScheduleToSettingsTransitionCore();
        CancelOnboardingScheduleCleanup();

        var oneOffIndex = FindOnboardingStepIndex(OnboardingScreen.ScheduleOneOff);
        if (oneOffIndex < 0)
        {
            return;
        }

        _onboardingStepIndex = oneOffIndex;
        ActivateOnboardingScheduleDemo();
        PrepareScreenForOnboardingStep(oneOffIndex);
        UpdateLayout();

        var target = GetOnboardingTarget(oneOffIndex);
        OnboardingView.SetDragZone(GetHeaderDragZone());
        OnboardingView.GoToStep(CreateOnboardingView(oneOffIndex), target);
    }
}
