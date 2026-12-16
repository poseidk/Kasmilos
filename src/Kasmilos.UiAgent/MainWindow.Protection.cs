using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Color = System.Windows.Media.Color;

namespace Kasmilos.UiAgent;

/// <summary>
/// Вкладка «Ограничения»: переключатель Soft/Hard, параметры Soft-режима,
/// три таймера трения и применение политики через службу, симулятор или state.bin.
/// </summary>
public partial class MainWindow
{
    private const int PolicySoftBlockFadeDurationMs = 170;
    private const double PolicySoftBlockDisabledOpacity = 0.45;
    private const int PolicyModeSwitchSlideDurationMs = 180;
    private const int PolicyHardConfirmAnimationMs = 190;
    private const double PolicyHardConfirmSlideOffsetPx = 8;
    private const int PolicyStatusVisibleSeconds = 6;

    private const string PolicyStepperResetHour = "ResetHour";
    private const string PolicyStepperSoftUnlock = "SoftUnlock";
    private const string PolicyStepperGracePeriod = "GracePeriod";
    private const string PolicyStepperLimitIncrease = "LimitIncrease";
    private const string PolicyStepperScheduleWeakening = "ScheduleWeakening";
    private const string PolicyStepperBlockCancel = "BlockCancel";

    private sealed record ProtectionPolicyValues(
        ProtectionMode Mode,
        int LimitIncreaseDelayHours,
        int ScheduleWeakeningDelayHours,
        int BlockCancelCutoffHours,
        int ResetHourLocal,
        int SoftUnlockDelayHours,
        int GracePeriodMinutes);

    private readonly DispatcherTimer _policyStatusTimer =
        new() { Interval = TimeSpan.FromSeconds(PolicyStatusVisibleSeconds) };

    private ProtectionPolicyValues? _policyBaseline;
    private ProtectionPolicyValues? _policyPendingApplied;
    private DateTimeOffset _policyPendingAppliedAtUtc;
    private bool _policyInitialized;
    private ProtectionMode _policyDraftMode = ProtectionMode.Soft;
    private int _policyDraftLimitIncreaseHours = LimiterConstants.IncreaseDelayHours;
    private int _policyDraftScheduleWeakeningHours = LimiterConstants.RecurringWeakeningDelayHours;
    private int _policyDraftBlockCancelHours = LimiterConstants.CustomDateCancelCutoffHours;
    private int _policyDraftResetHourLocal = LimiterConstants.ResetHourLocal;
    private int _policyDraftSoftUnlockDelayHours = LimiterConstants.DefaultSoftUnlockDelayHours;
    private int _policyDraftGracePeriodMinutes = LimiterConstants.DefaultGracePeriodMinutes;
    private bool _policyApplying;
    private bool? _policyModeSwitchState;
    private bool? _policySoftBlockState;
    private bool _policyHardConfirmVisible;
    private int _policyHardConfirmAnimVersion;
    private bool _policyOnboardingDemoActive;
    private ProtectionPolicyValues? _policyOnboardingSavedDraft;

    private void ResetPolicyView()
    {
        _policyBaseline = null;
        _policyInitialized = false;
        _policyDraftMode = ProtectionMode.Soft;
        _policyDraftLimitIncreaseHours = LimiterConstants.IncreaseDelayHours;
        _policyDraftScheduleWeakeningHours = LimiterConstants.RecurringWeakeningDelayHours;
        _policyDraftBlockCancelHours = LimiterConstants.CustomDateCancelCutoffHours;
        _policyDraftResetHourLocal = LimiterConstants.ResetHourLocal;
        _policyDraftSoftUnlockDelayHours = LimiterConstants.DefaultSoftUnlockDelayHours;
        _policyDraftGracePeriodMinutes = LimiterConstants.DefaultGracePeriodMinutes;
        _policyPendingApplied = null;
        _policyModeSwitchState = null;
        _policySoftBlockState = null;
        CollapsePolicyHardConfirm(animate: false);
        ClearPolicyStatus();
    }

    private void UpdatePolicyPanel(StatusSnapshot? snapshot)
    {
        if (ApplyPolicyButton is null)
        {
            return;
        }

        if (snapshot is not null)
        {
            var baseline = new ProtectionPolicyValues(
                snapshot.ProtectionMode,
                snapshot.LimitIncreaseDelayHours,
                snapshot.ScheduleWeakeningDelayHours,
                snapshot.BlockCancelCutoffHours,
                snapshot.ResetHourLocal,
                snapshot.SoftUnlockDelayHours,
                snapshot.GracePeriodMinutes);

            // Сразу после применения держим примененные значения, пока служба не подтвердит их снимком.
            if (_policyPendingApplied is { } pending)
            {
                if (baseline == pending
                    || DateTimeOffset.UtcNow - _policyPendingAppliedAtUtc > TimeSpan.FromSeconds(2))
                {
                    _policyPendingApplied = null;
                }
                else
                {
                    baseline = pending;
                }
            }

            var first = !_policyInitialized;
            var hadChanges = !first && _policyBaseline is { } previous && !DraftMatches(previous);
            var baselineChanged = _policyBaseline != baseline;

            if (first || (!hadChanges && baselineChanged))
            {
                ApplyBaselineToDraft(baseline);
            }

            _policyBaseline = baseline;
            _policyInitialized = true;
        }
        else if (!_policyInitialized)
        {
            var fallback = new ProtectionPolicyValues(
                ProtectionMode.Soft,
                LimiterConstants.IncreaseDelayHours,
                LimiterConstants.RecurringWeakeningDelayHours,
                LimiterConstants.CustomDateCancelCutoffHours,
                LimiterConstants.ResetHourLocal,
                LimiterConstants.DefaultSoftUnlockDelayHours,
                LimiterConstants.DefaultGracePeriodMinutes);
            ApplyBaselineToDraft(fallback);
            _policyBaseline = fallback;
            _policyInitialized = true;
        }

        NormalizePolicyDraft();
        if (_policyHardConfirmVisible && !IsSoftToHardTransition())
        {
            CollapsePolicyHardConfirm(animate: false);
        }

        RefreshPolicyUi(animate: false);
    }

    private void ApplyBaselineToDraft(ProtectionPolicyValues values)
    {
        _policyDraftMode = values.Mode;
        _policyDraftLimitIncreaseHours = values.LimitIncreaseDelayHours;
        _policyDraftScheduleWeakeningHours = values.ScheduleWeakeningDelayHours;
        _policyDraftBlockCancelHours = values.BlockCancelCutoffHours;
        _policyDraftResetHourLocal = values.ResetHourLocal;
        _policyDraftSoftUnlockDelayHours = values.SoftUnlockDelayHours;
        _policyDraftGracePeriodMinutes = values.GracePeriodMinutes;
    }

    private bool DraftMatches(ProtectionPolicyValues values) =>
        _policyDraftMode == values.Mode
        && _policyDraftLimitIncreaseHours == values.LimitIncreaseDelayHours
        && _policyDraftScheduleWeakeningHours == values.ScheduleWeakeningDelayHours
        && _policyDraftBlockCancelHours == values.BlockCancelCutoffHours
        && _policyDraftResetHourLocal == values.ResetHourLocal
        && _policyDraftSoftUnlockDelayHours == values.SoftUnlockDelayHours
        && _policyDraftGracePeriodMinutes == values.GracePeriodMinutes;

    private bool HasPolicyChanges()
    {
        if (_policyBaseline is not { } baseline)
        {
            return false;
        }

        if (_policyDraftMode != baseline.Mode)
        {
            return true;
        }

        if (_policyDraftLimitIncreaseHours != baseline.LimitIncreaseDelayHours
            || _policyDraftScheduleWeakeningHours != baseline.ScheduleWeakeningDelayHours
            || _policyDraftBlockCancelHours != baseline.BlockCancelCutoffHours)
        {
            return true;
        }

        // В Hard параметры Soft не действуют и не должны подсвечивать «Применить».
        if (_policyDraftMode != ProtectionMode.Soft)
        {
            return false;
        }

        return _policyDraftResetHourLocal != baseline.ResetHourLocal
            || _policyDraftSoftUnlockDelayHours != baseline.SoftUnlockDelayHours
            || _policyDraftGracePeriodMinutes != baseline.GracePeriodMinutes;
    }

    private void NormalizePolicyDraft()
    {
        var protectionActive = IsProtectionActive() && !_policyOnboardingDemoActive;

        if (protectionActive && _policyBaseline?.Mode == ProtectionMode.Hard)
        {
            _policyDraftMode = ProtectionMode.Hard;
        }

        _policyDraftLimitIncreaseHours = Math.Clamp(
            _policyDraftLimitIncreaseHours,
            MinFrictionTimerValue(_policyBaseline?.LimitIncreaseDelayHours ?? 0),
            LimiterConstants.MaxFrictionHours);
        _policyDraftScheduleWeakeningHours = Math.Clamp(
            _policyDraftScheduleWeakeningHours,
            MinFrictionTimerValue(_policyBaseline?.ScheduleWeakeningDelayHours ?? 0),
            LimiterConstants.MaxFrictionHours);
        _policyDraftBlockCancelHours = Math.Clamp(
            _policyDraftBlockCancelHours,
            MinFrictionTimerValue(_policyBaseline?.BlockCancelCutoffHours ?? 0),
            LimiterConstants.MaxFrictionHours);

        _policyDraftResetHourLocal = Math.Clamp(
            _policyDraftResetHourLocal,
            LimiterConstants.MinResetHourLocal,
            LimiterConstants.MaxResetHourLocal);

        if (protectionActive && _policyBaseline is { Mode: ProtectionMode.Hard } hardBaseline)
        {
            _policyDraftResetHourLocal = hardBaseline.ResetHourLocal;
        }

        _policyDraftSoftUnlockDelayHours = Math.Clamp(
            _policyDraftSoftUnlockDelayHours, 0, LimiterConstants.MaxFrictionHours);

        _policyDraftGracePeriodMinutes = Math.Clamp(
            _policyDraftGracePeriodMinutes,
            LimiterConstants.MinGracePeriodMinutes,
            LimiterConstants.MaxGracePeriodMinutes);
        if (_policyDraftMode == ProtectionMode.Hard)
        {
            _policyDraftGracePeriodMinutes = LimiterConstants.DefaultGracePeriodMinutes;
        }
    }

    private int MinFrictionTimerValue(int baselineValue)
    {
        var minimum = _policyDraftMode == ProtectionMode.Hard
            ? LimiterConstants.MinFrictionHoursHard
            : LimiterConstants.MinFrictionHoursSoft;

        if (IsProtectionActive() && !_policyOnboardingDemoActive)
        {
            minimum = Math.Max(minimum, baselineValue);
        }

        return minimum;
    }

    private void RefreshPolicyUi(bool animate)
    {
        if (ApplyPolicyButton is null)
        {
            return;
        }

        var hard = _policyDraftMode == ProtectionMode.Hard;
        var hardLocked = IsProtectionActive()
            && _policyBaseline?.Mode == ProtectionMode.Hard
            && !_policyOnboardingDemoActive;

        if (_policyModeSwitchState != hard)
        {
            ApplyProtectionModeSwitch(hard, animate && _policyModeSwitchState.HasValue);
            _policyModeSwitchState = hard;
        }

        ProtectionModeSwitch.IsEnabled = !hardLocked;
        ProtectionModeSwitch.Cursor = hardLocked ? System.Windows.Input.Cursors.Arrow : System.Windows.Input.Cursors.Hand;
        ProtectionModeSwitch.ToolTip = hardLocked
            ? L("SettingsModeHardLockedTooltip")
            : L("SettingsModeSwitchTooltip");

        ProtectionModeSwitch.ApplyTemplate();
        var softLabel = ProtectionModeSwitch.Template?.FindName("ProtectionModeSoftLabel", ProtectionModeSwitch) as TextBlock;
        var hardLabel = ProtectionModeSwitch.Template?.FindName("ProtectionModeHardLabel", ProtectionModeSwitch) as TextBlock;
        if (softLabel is not null)
        {
            softLabel.Foreground = hard ? _textMutedBrush : ThemeResources.GetBrush("TextPrimaryBrush");
        }

        if (hardLabel is not null)
        {
            hardLabel.Foreground = hard ? ThemeResources.GetBrush("TextOnAccentBrush") : _textMutedBrush;
        }

        if (_policySoftBlockState != hard)
        {
            AnimatePolicySoftBlocks(hard, animate && _policySoftBlockState.HasValue);
            _policySoftBlockState = hard;
        }

        ResetHourValueText.Text = $"{_policyDraftResetHourLocal:00}:00";
        SoftUnlockValueText.Text = _policyDraftSoftUnlockDelayHours.ToString();
        GracePeriodValueText.Text = _policyDraftGracePeriodMinutes.ToString();
        LimitIncreaseValueText.Text = _policyDraftLimitIncreaseHours.ToString();
        ScheduleWeakeningValueText.Text = _policyDraftScheduleWeakeningHours.ToString();
        BlockCancelValueText.Text = _policyDraftBlockCancelHours.ToString();

        // Сброс суток листается по кругу, поэтому его стрелки всегда активны в Soft-колонке.
        ResetHourDownButton.IsEnabled = true;
        ResetHourUpButton.IsEnabled = true;
        SoftUnlockDownButton.IsEnabled = _policyDraftSoftUnlockDelayHours > 0;
        SoftUnlockUpButton.IsEnabled =
            _policyDraftSoftUnlockDelayHours < LimiterConstants.MaxFrictionHours;
        GracePeriodDownButton.IsEnabled =
            _policyDraftGracePeriodMinutes > LimiterConstants.MinGracePeriodMinutes;
        GracePeriodUpButton.IsEnabled =
            _policyDraftGracePeriodMinutes < LimiterConstants.MaxGracePeriodMinutes;

        var minLimitIncrease = MinFrictionTimerValue(_policyBaseline?.LimitIncreaseDelayHours ?? 0);
        var minScheduleWeakening = MinFrictionTimerValue(_policyBaseline?.ScheduleWeakeningDelayHours ?? 0);
        var minBlockCancel = MinFrictionTimerValue(_policyBaseline?.BlockCancelCutoffHours ?? 0);

        LimitIncreaseDownButton.IsEnabled = _policyDraftLimitIncreaseHours > minLimitIncrease;
        LimitIncreaseUpButton.IsEnabled = _policyDraftLimitIncreaseHours < LimiterConstants.MaxFrictionHours;
        ScheduleWeakeningDownButton.IsEnabled = _policyDraftScheduleWeakeningHours > minScheduleWeakening;
        ScheduleWeakeningUpButton.IsEnabled = _policyDraftScheduleWeakeningHours < LimiterConstants.MaxFrictionHours;
        BlockCancelDownButton.IsEnabled = _policyDraftBlockCancelHours > minBlockCancel;
        BlockCancelUpButton.IsEnabled = _policyDraftBlockCancelHours < LimiterConstants.MaxFrictionHours;

        UpdatePolicyApplyButtonState(!_policyApplying && HasPolicyChanges());
    }

    private void AnimatePolicySoftBlocks(bool hard, bool animate)
    {
        // В Hard гаснут и параметры Soft, и блок снятия защиты по таймеру; активна только капча.
        AnimatePolicySoftBlock(SoftModeSettingsBlock, hard, animate);
        AnimatePolicySoftBlock(SoftUnlockBlock, hard, animate);
    }

    private void AnimatePolicySoftBlock(FrameworkElement? element, bool hard, bool animate)
    {
        if (element is null)
        {
            return;
        }

        var target = hard ? PolicySoftBlockDisabledOpacity : 1d;
        element.IsEnabled = !hard;

        var current = element.Opacity;
        element.BeginAnimation(OpacityProperty, null);
        element.Opacity = current;

        if (!animate)
        {
            element.Opacity = target;
            return;
        }

        var fade = new DoubleAnimation(current, target, TimeSpan.FromMilliseconds(PolicySoftBlockFadeDurationMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        fade.Completed += (_, _) =>
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = target;
        };
        element.BeginAnimation(OpacityProperty, fade);
    }

    private void ApplyProtectionModeSwitch(bool hard, bool animate)
    {
        if (ProtectionModeSwitch is null)
        {
            return;
        }

        ProtectionModeSwitch.ApplyTemplate();
        var track = ProtectionModeSwitch.Template?.FindName("ProtectionModeTrack", ProtectionModeSwitch) as Border;
        var thumb = ProtectionModeSwitch.Template?.FindName("ProtectionModeThumb", ProtectionModeSwitch) as Border;
        if (track is null || thumb is null)
        {
            return;
        }

        if (thumb.RenderTransform is not TranslateTransform shift)
        {
            shift = new TranslateTransform();
            thumb.RenderTransform = shift;
        }

        var duration = animate ? TimeSpan.FromMilliseconds(PolicyModeSwitchSlideDurationMs) : TimeSpan.Zero;

        AnimatePolicyBrushColor(
            track,
            Border.BackgroundProperty,
            ResolveThemeColor(hard ? "AccentSubtleBrush" : "SurfaceInputBrush"),
            duration);
        AnimatePolicyBrushColor(
            track,
            Border.BorderBrushProperty,
            ResolveThemeColor(hard ? "AccentPrimaryBrush" : "BorderSubtleBrush"),
            duration);
        AnimatePolicyBrushColor(
            thumb,
            Border.BackgroundProperty,
            ResolveThemeColor(hard ? "AccentPrimaryBrush" : "ControlBgBrush"),
            duration);

        var width = ProtectionModeSwitch.ActualWidth > 0 ? ProtectionModeSwitch.ActualWidth : ProtectionModeSwitch.Width;
        if (double.IsNaN(width) || width <= 0)
        {
            width = 132;
        }

        // Внутренняя сетка уже рамки (1 px) и отступов трека (4 px с каждой стороны);
        // бегунок занимает ровно половину сетки и сдвигается на её ширину.
        var innerWidth = Math.Max(0, width - 10);
        var target = hard ? innerWidth / 2d : 0d;

        SlidePolicyThumb(shift, target, duration);
    }

    private void ProtectionModeSwitch_Loaded(object sender, RoutedEventArgs e)
    {
        if (_policyModeSwitchState is { } hard)
        {
            ApplyProtectionModeSwitch(hard, animate: false);
        }
    }

    private void ProtectionModeSwitch_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && _policyModeSwitchState is { } hard)
        {
            ApplyProtectionModeSwitch(hard, animate: false);
        }
    }

    private void ProtectionModeSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_policyApplying)
        {
            return;
        }

        if (IsProtectionActive() && _policyBaseline?.Mode == ProtectionMode.Hard)
        {
            return;
        }

        SetPolicyDraftMode(_policyDraftMode == ProtectionMode.Hard ? ProtectionMode.Soft : ProtectionMode.Hard);
    }

    private bool IsSoftToHardTransition() =>
        _policyBaseline?.Mode == ProtectionMode.Soft && _policyDraftMode == ProtectionMode.Hard;

    private void ShowPolicyHardConfirm()
    {
        if (PolicyHardConfirmPanel is null || _policyHardConfirmVisible)
        {
            return;
        }

        ClearPolicyStatus();
        _policyHardConfirmVisible = true;
        UpdatePolicyApplyButtonState(!_policyApplying && HasPolicyChanges());

        var version = ++_policyHardConfirmAnimVersion;
        PolicyHardConfirmPanel.BeginAnimation(OpacityProperty, null);
        PolicyHardConfirmPanel.BeginAnimation(WidthProperty, null);
        PolicyHardConfirmPanel.Visibility = Visibility.Visible;
        PolicyHardConfirmPanel.Opacity = 0;
        PolicyHardConfirmPanel.Width = 0;

        PolicyHardConfirmContent.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var targetWidth = PolicyHardConfirmContent.DesiredSize.Width;

        var shift = PolicyHardConfirmShift;
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.X = -PolicyHardConfirmSlideOffsetPx;

        if (targetWidth <= 0)
        {
            PolicyHardConfirmPanel.Width = double.NaN;
            PolicyHardConfirmPanel.Opacity = 1;
            shift.X = 0;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(PolicyHardConfirmAnimationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var widthAnimation = new DoubleAnimation(0, targetWidth, duration) { EasingFunction = ease };
        var opacityAnimation = new DoubleAnimation(0, 1, duration) { EasingFunction = ease };
        var shiftAnimation = new DoubleAnimation(-PolicyHardConfirmSlideOffsetPx, 0, duration)
        {
            EasingFunction = ease
        };

        widthAnimation.Completed += (_, _) =>
        {
            if (_policyHardConfirmAnimVersion != version)
            {
                return;
            }

            PolicyHardConfirmPanel.BeginAnimation(WidthProperty, null);
            PolicyHardConfirmPanel.Width = double.NaN;
            PolicyHardConfirmPanel.BeginAnimation(OpacityProperty, null);
            PolicyHardConfirmPanel.Opacity = 1;
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.X = 0;
        };

        PolicyHardConfirmPanel.BeginAnimation(WidthProperty, widthAnimation);
        PolicyHardConfirmPanel.BeginAnimation(OpacityProperty, opacityAnimation);
        shift.BeginAnimation(TranslateTransform.XProperty, shiftAnimation);
    }

    private void CollapsePolicyHardConfirm(bool animate)
    {
        if (PolicyHardConfirmPanel is null)
        {
            _policyHardConfirmVisible = false;
            return;
        }

        var wasVisible = _policyHardConfirmVisible;
        if (!wasVisible && PolicyHardConfirmPanel.Visibility == Visibility.Visible)
        {
            // Сворачивание уже идет: не перезапускаем анимацию повторным кликом.
            return;
        }

        _policyHardConfirmVisible = false;
        var version = ++_policyHardConfirmAnimVersion;

        if (PolicyHardConfirmPanel.Visibility != Visibility.Visible)
        {
            if (wasVisible && ApplyPolicyButton is not null)
            {
                UpdatePolicyApplyButtonState(!_policyApplying && HasPolicyChanges());
            }

            return;
        }

        var shift = PolicyHardConfirmShift;
        var currentWidth = PolicyHardConfirmPanel.ActualWidth;
        var currentOpacity = PolicyHardConfirmPanel.Opacity;
        var currentShift = shift.X;

        PolicyHardConfirmPanel.BeginAnimation(WidthProperty, null);
        PolicyHardConfirmPanel.Width = currentWidth;
        PolicyHardConfirmPanel.BeginAnimation(OpacityProperty, null);
        PolicyHardConfirmPanel.Opacity = currentOpacity;
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.X = currentShift;

        if (!animate)
        {
            CompletePolicyHardConfirmCollapse(version, shift);
        }
        else
        {
            var duration = TimeSpan.FromMilliseconds(PolicyHardConfirmAnimationMs);
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };

            var widthAnimation = new DoubleAnimation(currentWidth, 0, duration) { EasingFunction = ease };
            var opacityAnimation = new DoubleAnimation(currentOpacity, 0, duration) { EasingFunction = ease };
            var shiftAnimation = new DoubleAnimation(currentShift, -PolicyHardConfirmSlideOffsetPx, duration)
            {
                EasingFunction = ease
            };

            widthAnimation.Completed += (_, _) => CompletePolicyHardConfirmCollapse(version, shift);

            PolicyHardConfirmPanel.BeginAnimation(WidthProperty, widthAnimation);
            PolicyHardConfirmPanel.BeginAnimation(OpacityProperty, opacityAnimation);
            shift.BeginAnimation(TranslateTransform.XProperty, shiftAnimation);
        }

        if (ApplyPolicyButton is not null)
        {
            UpdatePolicyApplyButtonState(!_policyApplying && HasPolicyChanges());
        }
    }

    private void CompletePolicyHardConfirmCollapse(int version, TranslateTransform shift)
    {
        if (_policyHardConfirmAnimVersion != version || _policyHardConfirmVisible)
        {
            return;
        }

        PolicyHardConfirmPanel.BeginAnimation(WidthProperty, null);
        PolicyHardConfirmPanel.Width = double.NaN;
        PolicyHardConfirmPanel.BeginAnimation(OpacityProperty, null);
        PolicyHardConfirmPanel.Opacity = 0;
        shift.BeginAnimation(TranslateTransform.XProperty, null);
        shift.X = -PolicyHardConfirmSlideOffsetPx;
        PolicyHardConfirmPanel.Visibility = Visibility.Collapsed;
    }

    private void SettingsModalCard_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!_policyHardConfirmVisible)
        {
            return;
        }

        var source = e.OriginalSource as DependencyObject;
        if (IsVisualDescendantOf(source, PolicyHardConfirmPanel)
            || IsVisualDescendantOf(source, ApplyPolicyButton))
        {
            return;
        }

        CollapsePolicyHardConfirm(animate: true);
    }

    private static bool IsVisualDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, ancestor))
            {
                return true;
            }

            source = source switch
            {
                Visual visual => VisualTreeHelper.GetParent(visual),
                System.Windows.Media.Media3D.Visual3D visual3D => VisualTreeHelper.GetParent(visual3D),
                _ => LogicalTreeHelper.GetParent(source)
            };
        }

        return false;
    }

    private void SetPolicyDraftMode(ProtectionMode mode, bool animate = true)
    {
        if (_policyDraftMode == mode)
        {
            RefreshPolicyUi(animate: false);
            return;
        }

        CollapsePolicyHardConfirm(animate: true);
        _policyDraftMode = mode;

        if (mode == ProtectionMode.Hard)
        {
            _policyDraftLimitIncreaseHours = Math.Max(
                _policyDraftLimitIncreaseHours, LimiterConstants.MinFrictionHoursHard);
            _policyDraftScheduleWeakeningHours = Math.Max(
                _policyDraftScheduleWeakeningHours, LimiterConstants.MinFrictionHoursHard);
            _policyDraftBlockCancelHours = Math.Max(
                _policyDraftBlockCancelHours, LimiterConstants.MinFrictionHoursHard);
        }

        NormalizePolicyDraft();
        RefreshPolicyUi(animate);
    }

    // ---- Живое демо переключения Soft/Hard в обучении ----

    private void BeginPolicyOnboardingDemoDraft()
    {
        _policyOnboardingSavedDraft = new ProtectionPolicyValues(
            _policyDraftMode,
            _policyDraftLimitIncreaseHours,
            _policyDraftScheduleWeakeningHours,
            _policyDraftBlockCancelHours,
            _policyDraftResetHourLocal,
            _policyDraftSoftUnlockDelayHours,
            _policyDraftGracePeriodMinutes);
        _policyOnboardingDemoActive = true;
    }

    private void SetPolicyOnboardingDemoMode(ProtectionMode mode, bool animate = true)
    {
        if (_policyOnboardingSavedDraft is null)
        {
            return;
        }

        SetPolicyDraftMode(mode, animate);
    }

    private void RestorePolicyOnboardingDemoDraft(bool animate)
    {
        _policyOnboardingDemoActive = false;
        if (_policyOnboardingSavedDraft is { } saved)
        {
            ApplyBaselineToDraft(saved);
        }
        else
        {
            var defaults = new LimiterState();
            ApplyBaselineToDraft(new ProtectionPolicyValues(
                defaults.ProtectionMode,
                defaults.LimitIncreaseDelayHours,
                defaults.ScheduleWeakeningDelayHours,
                defaults.BlockCancelCutoffHours,
                defaults.ResetHourLocal,
                defaults.SoftUnlockDelayHours,
                defaults.GracePeriodMinutes));
        }

        _policyOnboardingSavedDraft = null;
        NormalizePolicyDraft();
        ClearPolicyStatus();
        RefreshPolicyUi(animate);
    }

    private void PolicyStepperUp_Click(object sender, RoutedEventArgs e) =>
        ShiftPolicyStepper((sender as FrameworkElement)?.Tag as string, 1);

    private void PolicyStepperDown_Click(object sender, RoutedEventArgs e) =>
        ShiftPolicyStepper((sender as FrameworkElement)?.Tag as string, -1);

    private void PolicyStepper_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || sender is not FrameworkElement element || !element.IsEnabled)
        {
            return;
        }

        ShiftPolicyStepper(element.Tag as string, e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void ShiftPolicyStepper(string? tag, int delta)
    {
        if (tag is null || _policyApplying)
        {
            return;
        }

        CollapsePolicyHardConfirm(animate: true);

        switch (tag)
        {
            case PolicyStepperResetHour:
                if (_policyDraftMode == ProtectionMode.Hard)
                {
                    return;
                }

                var resetSpan = LimiterConstants.MaxResetHourLocal - LimiterConstants.MinResetHourLocal + 1;
                var resetOffset =
                    (_policyDraftResetHourLocal - LimiterConstants.MinResetHourLocal + delta) % resetSpan;
                if (resetOffset < 0)
                {
                    resetOffset += resetSpan;
                }

                _policyDraftResetHourLocal = LimiterConstants.MinResetHourLocal + resetOffset;
                break;

            case PolicyStepperSoftUnlock:
                if (_policyDraftMode == ProtectionMode.Hard)
                {
                    return;
                }

                _policyDraftSoftUnlockDelayHours = Math.Clamp(
                    _policyDraftSoftUnlockDelayHours + delta, 0, LimiterConstants.MaxFrictionHours);
                break;

            case PolicyStepperGracePeriod:
                if (_policyDraftMode == ProtectionMode.Hard)
                {
                    return;
                }

                _policyDraftGracePeriodMinutes = Math.Clamp(
                    _policyDraftGracePeriodMinutes + delta,
                    LimiterConstants.MinGracePeriodMinutes,
                    LimiterConstants.MaxGracePeriodMinutes);
                break;

            case PolicyStepperLimitIncrease:
                _policyDraftLimitIncreaseHours = ClampFrictionDraft(
                    _policyDraftLimitIncreaseHours,
                    delta,
                    _policyBaseline?.LimitIncreaseDelayHours ?? 0);
                break;

            case PolicyStepperScheduleWeakening:
                _policyDraftScheduleWeakeningHours = ClampFrictionDraft(
                    _policyDraftScheduleWeakeningHours,
                    delta,
                    _policyBaseline?.ScheduleWeakeningDelayHours ?? 0);
                break;

            case PolicyStepperBlockCancel:
                _policyDraftBlockCancelHours = ClampFrictionDraft(
                    _policyDraftBlockCancelHours,
                    delta,
                    _policyBaseline?.BlockCancelCutoffHours ?? 0);
                break;
        }

        NormalizePolicyDraft();
        RefreshPolicyUi(animate: false);
    }

    private void ResetPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (_policyApplying)
        {
            return;
        }

        CollapsePolicyHardConfirm(animate: true);

        var defaults = new LimiterState();
        _policyDraftMode = defaults.ProtectionMode;
        _policyDraftLimitIncreaseHours = defaults.LimitIncreaseDelayHours;
        _policyDraftScheduleWeakeningHours = defaults.ScheduleWeakeningDelayHours;
        _policyDraftBlockCancelHours = defaults.BlockCancelCutoffHours;
        _policyDraftResetHourLocal = defaults.ResetHourLocal;
        _policyDraftSoftUnlockDelayHours = defaults.SoftUnlockDelayHours;
        _policyDraftGracePeriodMinutes = defaults.GracePeriodMinutes;

        NormalizePolicyDraft();
        ClearPolicyStatus();
        RefreshPolicyUi(animate: true);
    }

    private int ClampFrictionDraft(int current, int delta, int baselineValue) =>
        Math.Clamp(current + delta, MinFrictionTimerValue(baselineValue), LimiterConstants.MaxFrictionHours);

    private async void ApplyPolicy_Click(object sender, RoutedEventArgs e)
    {
        if (_policyApplying || !HasPolicyChanges())
        {
            return;
        }

        if (IsSoftToHardTransition() && !_policyHardConfirmVisible)
        {
            ShowPolicyHardConfirm();
            return;
        }

        await ApplyPolicyAsync();
    }

    private async void PolicyHardConfirmYes_Click(object sender, RoutedEventArgs e)
    {
        if (_policyApplying)
        {
            return;
        }

        CollapsePolicyHardConfirm(animate: true);
        await ApplyPolicyAsync();
    }

    private async Task ApplyPolicyAsync()
    {
        if (_policyApplying || !HasPolicyChanges())
        {
            return;
        }

        NormalizePolicyDraft();
        var mode = _policyDraftMode;
        var limitIncrease = _policyDraftLimitIncreaseHours;
        var scheduleWeakening = _policyDraftScheduleWeakeningHours;
        var blockCancel = _policyDraftBlockCancelHours;
        var resetHour = _policyDraftResetHourLocal;
        var softUnlockDelay = _policyDraftSoftUnlockDelayHours;
        var gracePeriod = _policyDraftGracePeriodMinutes;

        _policyApplying = true;
        ClearPolicyStatus();
        RefreshPolicyUi(animate: false);

        try
        {
#if DEBUG
            if (IsPassiveSimulation)
            {
                if (!_passiveSimulator.UpdateProtectionPolicy(
                        mode, limitIncrease, scheduleWeakening, blockCancel, resetHour, softUnlockDelay,
                        gracePeriod, out var reason))
                {
                    ShowPolicyStatus(reason);
                    return;
                }

                RenderSnapshot(_passiveSimulator.CreateSnapshot());
                CommitAppliedPolicy(new ProtectionPolicyValues(
                    mode, limitIncrease, scheduleWeakening, blockCancel, resetHour, softUnlockDelay, gracePeriod));
                return;
            }
#endif

            if (IsOfflineMode)
            {
                var ok = TryUpdateOfflineState(
                    state =>
                    {
                        state.ProtectionMode = mode;
                        state.LimitIncreaseDelayHours = limitIncrease;
                        state.ScheduleWeakeningDelayHours = scheduleWeakening;
                        state.BlockCancelCutoffHours = blockCancel;
                        state.ResetHourLocal = resetHour;
                        state.SoftUnlockDelayHours = softUnlockDelay;
                        state.GracePeriodMinutes = gracePeriod;

                        if (mode == ProtectionMode.Hard)
                        {
                            state.MaintenanceUnlockAtUtc = null;
                        }

                        state.NormalizePolicy();
                    },
                    out var error);

                if (!ok)
                {
                    ShowPolicyStatus(error);
                    return;
                }

                CommitAppliedPolicy(new ProtectionPolicyValues(
                    mode, limitIncrease, scheduleWeakening, blockCancel, resetHour, softUnlockDelay, gracePeriod));
                return;
            }

            var sent = await _pipeClient.SendUpdateProtectionPolicyAsync(
                mode, limitIncrease, scheduleWeakening, blockCancel, resetHour, softUnlockDelay, gracePeriod);

            if (!sent)
            {
                ShowPolicyStatus(L("SettingsPolicyApplyErrorNoService"));
                return;
            }

            CommitAppliedPolicy(new ProtectionPolicyValues(
                mode, limitIncrease, scheduleWeakening, blockCancel, resetHour, softUnlockDelay, gracePeriod));
        }
        finally
        {
            _policyApplying = false;
            RefreshPolicyUi(animate: false);
        }
    }

    private void CommitAppliedPolicy(ProtectionPolicyValues values)
    {
        _policyBaseline = values;
        _policyInitialized = true;
        _policyPendingApplied = values;
        _policyPendingAppliedAtUtc = DateTimeOffset.UtcNow;
        RefreshPolicyUi(animate: false);
        PlaySettingsUnlockRefreshAnimation();
    }

    private void ShowPolicyStatus(string text)
    {
        if (PolicyStatusText is null)
        {
            return;
        }

        PolicyStatusText.Text = text;
        PolicyStatusText.Foreground = _dangerBrush;
        PolicyStatusText.Visibility = Visibility.Visible;
        _policyStatusTimer.Stop();
        _policyStatusTimer.Start();
    }

    private void ClearPolicyStatus()
    {
        _policyStatusTimer.Stop();

        if (PolicyStatusText is null)
        {
            return;
        }

        PolicyStatusText.Text = string.Empty;
        PolicyStatusText.Visibility = Visibility.Collapsed;
    }

    private static Color ResolveThemeColor(string key) =>
        ThemeResources.GetBrush(key) is SolidColorBrush brush ? brush.Color : Colors.Transparent;

    private static void AnimatePolicyBrushColor(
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

    private static void SlidePolicyThumb(TranslateTransform shift, double target, TimeSpan duration)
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
}
