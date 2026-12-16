using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Controls;
using Kasmilos.UiAgent.Services;
using Color = System.Windows.Media.Color;

namespace Kasmilos.UiAgent;

/// <summary>Карточки блокировок: быстрая блокировка с пресетами, сводка расписания, диалог даты и модальное окно расписания.</summary>
public partial class MainWindow
{
    // Кисти кнопки быстрой блокировки: собственные экземпляры, чтобы анимировать их цвет.
    private SolidColorBrush? _instantBlockBackground;
    private SolidColorBrush? _instantBlockBorder;
    private SolidColorBrush? _instantBlockText;
    private bool? _instantBlockAccentApplied;
    private bool? _quickBlockControlsEnabled;

    // ---- Быстрая блокировка: пресеты и горизонтальные степперы ----

    private void InstantHoursUp_Click(object sender, RoutedEventArgs e) => ShiftInstantHours(1);

    private void InstantHoursDown_Click(object sender, RoutedEventArgs e) => ShiftInstantHours(-1);

    private void InstantMinutesUp_Click(object sender, RoutedEventArgs e) => ShiftInstantMinutes(1);

    private void InstantMinutesDown_Click(object sender, RoutedEventArgs e) => ShiftInstantMinutes(-1);

    // Колесо над строкой степпера крутит значение и снимает активный пресет, как ручной клик.
    private void InstantHours_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || !IsQuickBlockInteractionEnabled)
        {
            return;
        }

        ShiftInstantHours(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    private void InstantMinutes_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta == 0 || !IsQuickBlockInteractionEnabled)
        {
            return;
        }

        ShiftInstantMinutes(e.Delta > 0 ? 1 : -1);
        e.Handled = true;
    }

    /// <summary>Пресет только подсвечивает чип и подставляет длительность: запуск - отдельной кнопкой.</summary>
    private void QuickPreset_Click(object sender, RoutedEventArgs e)
    {
        switch ((sender as FrameworkElement)?.Tag as string)
        {
            case "30":
                SetQuickDuration(0, 30);
                break;

            case "60":
                SetQuickDuration(1, 0);
                break;

            case "120":
                SetQuickDuration(2, 0);
                break;

            case "morning":
                SetQuickUntilMorning();
                break;
        }
    }

    private void SetQuickDuration(int hours, int minutes)
    {
        _quickUntilMorning = false;
        _quickMorningEndUtc = null;
        _instantHours = Math.Clamp(hours, 0, 24);
        _instantMinutes = Math.Clamp(minutes, 0, 59);
        RefreshQuickBlockCard();
    }

    private void SetQuickUntilMorning()
    {
        _quickMorningEndUtc = ComputeMorningEndUtc();
        _quickUntilMorning = true;
        ApplyQuickDurationFromTarget();
        RefreshQuickBlockCard();
    }

    /// <summary>Степперы показывают расчетную длительность, точное время конца хранится отдельно.</summary>
    private void ApplyQuickDurationFromTarget()
    {
        if (!_quickUntilMorning || _quickMorningEndUtc is not { } endUtc)
        {
            return;
        }

        var totalMinutes = Math.Max(0, (int)Math.Ceiling((endUtc - DateTimeOffset.UtcNow).TotalMinutes));
        _instantHours = Math.Min(24, totalMinutes / 60);
        _instantMinutes = totalMinutes % 60;
    }

    /// <summary>Целевое время пресета «До утра»: ближайший час сброса суток, но не раньше чем через 30 минут.</summary>
    private DateTimeOffset ComputeMorningEndUtc()
    {
        var nowLocal = DateTime.Now;
        var target = nowLocal.Date.AddHours(CurrentResetHourLocal);

        if (target - nowLocal < TimeSpan.FromMinutes(QuickBlockMorningThresholdMinutes))
        {
            target = target.AddDays(1);
        }

        return ToUtcOffset(target);
    }

    private void ShiftInstantHours(int delta)
    {
        ClearQuickPreset();
        _instantHours = Math.Clamp(_instantHours + delta, 0, 24);

        if (_instantHours == 24)
        {
            _instantMinutes = 0;
        }

        RefreshQuickBlockCard();
    }

    private void ShiftInstantMinutes(int steps)
    {
        ClearQuickPreset();
        var total = Math.Clamp(
            (_instantHours * 60) + _instantMinutes + (steps * InstantBlockMinuteStep),
            0,
            QuickBlockMaxMinutes);

        _instantHours = total / 60;
        _instantMinutes = total % 60;
        RefreshQuickBlockCard();
    }

    /// <summary>Ручная правка снимает подсветку пресета и сбрасывает цель «До утра».</summary>
    private void ClearQuickPreset()
    {
        _quickUntilMorning = false;
        _quickMorningEndUtc = null;
        QuickPreset30Button.IsChecked = false;
        QuickPreset60Button.IsChecked = false;
        QuickPreset120Button.IsChecked = false;
        QuickPresetMorningButton.IsChecked = false;
    }

    private void RefreshQuickBlockCard()
    {
        if (InstantHoursText is null || InstantBlockButton is null)
        {
            return;
        }

        if (_quickUntilMorning)
        {
            ApplyQuickDurationFromTarget();
        }

        InstantHoursText.Text = _instantHours.ToString("00");
        InstantMinutesText.Text = _instantMinutes.ToString("00");

        var totalMinutes = (_instantHours * 60) + _instantMinutes;

        if (_quickUntilMorning && _quickMorningEndUtc is { } endUtc && totalMinutes > 0)
        {
            InstantBlockButton.Content = L("QuickBlockRunUntil", endUtc.ToLocalTime().ToString("HH:mm"));
            UpdateInstantBlockState();
            return;
        }

        InstantBlockButton.Content = totalMinutes > 0
            ? L("QuickBlockRunFor", LocalizedFormatting.CompactDuration(totalMinutes))
            : L("QuickBlockRun");
        UpdateInstantBlockState();
    }

    // ---- Кнопка «Заблокировать на ...»: серая пауза и янтарная защита ----

    /// <summary>
    /// Кнопка быстрой блокировки активна только при работающей защите: в паузе она серая,
    /// при активации плавно переходит в янтарный акцент вместе с панелью защиты.
    /// </summary>
    private void UpdateInstantBlockState(bool immediate = false)
    {
        if (InstantBlockButton is null)
        {
            return;
        }

        EnsureInstantBlockBrushes();

        var totalMinutes = (_instantHours * 60) + _instantMinutes;
        var protectionActive = IsQuickBlockInteractionEnabled;
        var accent = totalMinutes > 0 && protectionActive;

        UpdateQuickBlockControlsEnabled(protectionActive, !immediate && _instantBlockAccentApplied is not null);
        InstantBlockButton.IsEnabled = accent;

        if (_instantBlockAccentApplied == accent)
        {
            return;
        }

        // Первое применение мгновенное: при старте окна кнопка не «разгорается» из серого.
        var animate = !immediate && _instantBlockAccentApplied is not null;
        _instantBlockAccentApplied = accent;

        var duration = animate ? TimeSpan.FromMilliseconds(ProtectionTransitionDurationMs) : TimeSpan.Zero;
        AnimateInstantBlockColor(_instantBlockBackground, accent ? "AccentPrimaryBrush" : "ControlDisabledBgBrush", duration);
        AnimateInstantBlockColor(_instantBlockBorder, accent ? "AccentPrimaryBrush" : "BorderSubtleBrush", duration);
        AnimateInstantBlockColor(_instantBlockText, accent ? "TextOnAccentBrush" : "ControlDisabledTextBrush", duration);
    }

    private bool IsQuickBlockInteractionEnabled => IsProtectionActive() && !_poweredOffVisual;

    /// <summary>
    /// Все пресеты и степперы карточки «Быстрая блокировка» активны только при работающей защите;
    /// при включении плавно проявляются, при выключении становятся неактивными и серыми.
    /// </summary>
    private void UpdateQuickBlockControlsEnabled(bool enabled, bool animate)
    {
        if (_quickBlockControlsEnabled == enabled)
        {
            return;
        }

        var animateTransition = animate && _quickBlockControlsEnabled is not null;
        _quickBlockControlsEnabled = enabled;

        FrameworkElement[] controls =
        [
            QuickPreset30Button,
            QuickPreset60Button,
            QuickPreset120Button,
            QuickPresetMorningButton,
            InstantHoursDownButton,
            InstantHoursUpButton,
            InstantMinutesDownButton,
            InstantMinutesUpButton
        ];

        foreach (var control in controls)
        {
            if (control is null)
            {
                continue;
            }

            control.IsEnabled = enabled;
            control.BeginAnimation(OpacityProperty, null);
            control.Opacity = 1d;

            if (!animateTransition)
            {
                continue;
            }

            var fade = new DoubleAnimation(
                enabled ? 0.55d : 0.85d,
                1d,
                TimeSpan.FromMilliseconds(ProtectionTransitionDurationMs))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            fade.Completed += (_, _) =>
            {
                control.BeginAnimation(OpacityProperty, null);
                control.Opacity = 1d;
            };
            control.BeginAnimation(OpacityProperty, fade);
        }
    }

    /// <summary>
    /// Кисти кнопки живут локально: только собственный экземпляр SolidColorBrush
    /// можно анимировать по Color, не задевая общие кисти темы.
    /// </summary>
    private void EnsureInstantBlockBrushes()
    {
        if (_instantBlockBackground is not null && _instantBlockBorder is not null && _instantBlockText is not null)
        {
            return;
        }

        _instantBlockBackground = new SolidColorBrush(ThemeBrushColor("ControlDisabledBgBrush"));
        _instantBlockBorder = new SolidColorBrush(ThemeBrushColor("BorderSubtleBrush"));
        _instantBlockText = new SolidColorBrush(ThemeBrushColor("ControlDisabledTextBrush"));

        InstantBlockButton.Background = _instantBlockBackground;
        InstantBlockButton.BorderBrush = _instantBlockBorder;
        InstantBlockButton.Foreground = _instantBlockText;
    }

    private static Color ThemeBrushColor(string key) =>
        ThemeResources.GetBrush(key) is SolidColorBrush brush ? brush.Color : default;

    private static void AnimateInstantBlockColor(SolidColorBrush? brush, string themeKey, TimeSpan duration)
    {
        if (brush is null)
        {
            return;
        }

        var target = ThemeBrushColor(themeKey);

        // Текущее (возможно анимированное) значение фиксируется как базовое: переход идет без рывка.
        var current = brush.Color;
        brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
        brush.Color = current;

        if (duration <= TimeSpan.Zero)
        {
            brush.Color = target;
            return;
        }

        var animation = new ColorAnimation(target, duration)
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
        };

        animation.Completed += (_, _) =>
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = target;
        };

        brush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    private void InstantBlock_Click(object sender, RoutedEventArgs e)
    {
        var startUtc = DateTimeOffset.UtcNow;
        DateTimeOffset endUtc;

        if (_quickUntilMorning && _quickMorningEndUtc is { } target && target > startUtc)
        {
            endUtc = target;
        }
        else
        {
            var minutes = (_instantHours * 60) + _instantMinutes;
            if (minutes <= 0)
            {
                return;
            }

            endUtc = startUtc.AddMinutes(minutes);
        }

        ShowBlockConfirmation(
            L("ConfirmTypeInstant"),
            L("ConfirmTypeInstant"),
            startUtc,
            endUtc,
            BlockKind.Instant,
            L("BlockRuleInstant"));
    }

    // ---- Заблокировать завтра ----

    private void BlockTomorrow_Click(object sender, RoutedEventArgs e) => ShowTomorrowBlockConfirmation();

    private void ShowTomorrowBlockConfirmation()
    {
        var tomorrow = DateTime.Today.AddDays(1);
        var startLocal = new DateTime(
            tomorrow.Year, tomorrow.Month, tomorrow.Day, CurrentResetHourLocal, 0, 0, DateTimeKind.Unspecified);
        var endLocal = startLocal.AddDays(1);

        ShowBlockConfirmation(
            L("ConfirmTypeTomorrow"),
            L("ConfirmTypeTomorrow"),
            ToUtcOffset(startLocal),
            ToUtcOffset(endLocal),
            BlockKind.Tomorrow,
            L("BlockRuleTomorrow", CurrentBlockCancelCutoffHours));
    }

    // ---- Блокировка на дату ----

    private void OpenCustomBlockOverlay()
    {
        CustomBlockCalendar.SelectedDate = DateTime.Today;
        _blockStartDate = DateTime.Today;
        _blockEndDate = DateTime.Today;
        SyncCustomBlockPreset();
        UpdateCustomBlockInfo();
        ShowOverlay(CustomBlockOverlay);
    }

    private void CustomBlockCancel_Click(object sender, RoutedEventArgs e) =>
        HideOverlay(CustomBlockOverlay);

    private void CustomBlockOverlayBackground_Click(object sender, MouseButtonEventArgs e) =>
        HideOverlay(CustomBlockOverlay);

    private void CustomBlockCalendar_SelectedDatesChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (CustomBlockCalendar?.SelectedDates is not { Count: > 0 } dates)
        {
            return;
        }

        _blockStartDate = dates.Min();
        _blockEndDate = dates.Max();
        UpdateCustomBlockInfo();
    }

    /// <summary>Степперы начала и конца двигают время шагом 30 минут по кругу суток.</summary>
    private void ShiftCustomBlockTime(bool start, int delta)
    {
        const int minutesPerDay = 24 * 60;
        var step = LimiterConstants.RecurringStepMinutes;

        if (start)
        {
            _startMinute = (_startMinute + delta + minutesPerDay) % minutesPerDay;
            _startMinute -= _startMinute % step;
        }
        else
        {
            _endMinute = (_endMinute + delta + minutesPerDay) % minutesPerDay;
            _endMinute -= _endMinute % step;
        }

        ClearCustomBlockPreset();
        UpdateCustomBlockInfo();
    }

    private void StartTimeUp_Click(object sender, RoutedEventArgs e) =>
        ShiftCustomBlockTime(start: true, LimiterConstants.RecurringStepMinutes);

    private void StartTimeDown_Click(object sender, RoutedEventArgs e) =>
        ShiftCustomBlockTime(start: true, -LimiterConstants.RecurringStepMinutes);

    private void EndTimeUp_Click(object sender, RoutedEventArgs e) =>
        ShiftCustomBlockTime(start: false, LimiterConstants.RecurringStepMinutes);

    private void EndTimeDown_Click(object sender, RoutedEventArgs e) =>
        ShiftCustomBlockTime(start: false, -LimiterConstants.RecurringStepMinutes);

    private void StartBlock_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ShiftCustomBlockTime(start: true, e.Delta > 0 ? LimiterConstants.RecurringStepMinutes : -LimiterConstants.RecurringStepMinutes);
        e.Handled = true;
    }

    private void EndBlock_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ShiftCustomBlockTime(start: false, e.Delta > 0 ? LimiterConstants.RecurringStepMinutes : -LimiterConstants.RecurringStepMinutes);
        e.Handled = true;
    }

    /// <summary>Быстрый шаблон интервала: подсвечивается выбранный, ручная правка снимает подсветку.</summary>
    private void CustomBlockPreset_Checked(object sender, RoutedEventArgs e)
    {
        if (_updatingCustomBlockPreset)
        {
            return;
        }

        switch ((sender as FrameworkElement)?.Tag as string)
        {
            case "night":
                _startMinute = 22 * 60;
                _endMinute = 7 * 60;
                break;

            case "allday":
                _startMinute = 0;
                _endMinute = 0;
                break;

            case "evening":
                _startMinute = 18 * 60;
                _endMinute = 23 * 60;
                break;

            default:
                return;
        }

        UpdateCustomBlockInfo();
    }

    private void ClearCustomBlockPreset()
    {
        _updatingCustomBlockPreset = true;

        try
        {
            CustomPresetNight.IsChecked = false;
            CustomPresetAllDay.IsChecked = false;
            CustomPresetEvening.IsChecked = false;
        }
        finally
        {
            _updatingCustomBlockPreset = false;
        }
    }

    private void SyncCustomBlockPreset()
    {
        _updatingCustomBlockPreset = true;

        try
        {
            CustomPresetNight.IsChecked = _startMinute == 22 * 60 && _endMinute == 7 * 60;
            CustomPresetAllDay.IsChecked = _startMinute == 0 && _endMinute == 0;
            CustomPresetEvening.IsChecked = _startMinute == 18 * 60 && _endMinute == 23 * 60;
        }
        finally
        {
            _updatingCustomBlockPreset = false;
        }
    }

    private (DateTimeOffset StartUtc, DateTimeOffset EndUtc) ComputeCustomBlockRange()
    {
        var startLocal = new DateTime(
            _blockStartDate.Year,
            _blockStartDate.Month,
            _blockStartDate.Day,
            _startMinute / 60,
            _startMinute % 60,
            0,
            DateTimeKind.Unspecified);
        var endLocal = new DateTime(
            _blockEndDate.Year,
            _blockEndDate.Month,
            _blockEndDate.Day,
            _endMinute / 60,
            _endMinute % 60,
            0,
            DateTimeKind.Unspecified);

        // Конец не позже начала означает переход через полночь: конец всегда на следующий день.
        if (endLocal <= startLocal)
        {
            endLocal = endLocal.AddDays(1);
        }

        return (ToUtcOffset(startLocal), ToUtcOffset(endLocal));
    }

    private void UpdateCustomBlockInfo()
    {
        if (InfoStartText is null)
        {
            return;
        }

        var (start, end) = ComputeCustomBlockRange();
        var localStart = start.ToLocalTime();

        StartTimeText.Text = LocalizedFormatting.Clock(_startMinute);
        EndTimeText.Text = LocalizedFormatting.Clock(_endMinute);
        CustomBlockNextDayBadge.Visibility =
            _endMinute <= _startMinute ? Visibility.Visible : Visibility.Collapsed;

        InfoStartText.Text = L("ConfirmStart", localStart.ToString("dd.MM.yyyy HH:mm"));
        InfoEndText.Text = L("ConfirmEnd", end.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
        InfoDurationText.Text = L("ConfirmDuration", FormatDuration(end - start));

        var cutoffHours = CurrentBlockCancelCutoffHours;
        var cutoff = TimeSpan.FromHours(cutoffHours);
        var deadline = localStart.DateTime.AddHours(-cutoffHours);
        CancelDeadlineText.Text = L("CustomBlockCancelUntil", LocalizedFormatting.DayMonthTime(deadline));
        CancelWarningText.Visibility =
            !IsOfflineMode && localStart.DateTime - DateTime.Now < cutoff
                ? Visibility.Visible
                : Visibility.Collapsed;
    }

    private void CustomBlockApply_Click(object sender, RoutedEventArgs e)
    {
        var (startUtc, endUtc) = ComputeCustomBlockRange();
        ShowBlockConfirmation(
            L("ConfirmTypeDate"),
            L("ConfirmTypeDate"),
            startUtc,
            endUtc,
            BlockKind.CustomDate,
            L("BlockRuleDate", CurrentBlockCancelCutoffHours));
    }

    // ---- Подтверждение перед любой блокировкой ----

    private void ShowBlockConfirmation(
        string title,
        string label,
        DateTimeOffset startUtc,
        DateTimeOffset endUtc,
        BlockKind kind,
        string rule)
    {
        _pendingBlock = new PendingBlockRequest(label, startUtc, endUtc, kind);
        _pendingLimitMinutes = null;

        ConfirmTitleText.Text = L("ConfirmBlockTitle");
        ConfirmTypeText.Text = title;
        ConfirmStartText.Text = L("ConfirmStart", startUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
        ConfirmEndText.Text = L("ConfirmEnd", endUtc.ToLocalTime().ToString("dd.MM.yyyy HH:mm"));
        ConfirmDurationText.Text = L("ConfirmDuration", FormatDuration(endUtc - startUtc));
        ConfirmDurationText.Visibility = Visibility.Visible;
        ConfirmRuleText.Text = IsOfflineMode
            ? $"{rule} {L("ConfirmOfflineNote")}"
            : rule;

        ShowOverlay(ConfirmOverlay);
    }

    private void ConfirmOverlayBackground_Click(object sender, MouseButtonEventArgs e) => CloseConfirmation();

    private void ConfirmCancel_Click(object sender, RoutedEventArgs e) => CloseConfirmation();

    private void CloseConfirmation()
    {
        HideOverlay(ConfirmOverlay);
        _pendingBlock = null;
        _pendingLimitMinutes = null;
    }

    private async void ConfirmOk_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingLimitMinutes is int minutes)
        {
            ConfirmOkButton.IsEnabled = false;
            try
            {
                CloseConfirmation();
                await ApplyLimitAsync(minutes);
            }
            finally
            {
                ConfirmOkButton.IsEnabled = true;
                _pendingLimitMinutes = null;
            }

            return;
        }

        if (_pendingBlock is not { } pending)
        {
            CloseConfirmation();
            return;
        }

        ConfirmOkButton.IsEnabled = false;
        try
        {
            CloseConfirmation();
            await ApplyBlockAsync(pending);
        }
        finally
        {
            ConfirmOkButton.IsEnabled = true;
            _pendingBlock = null;
        }
    }

    private async Task ApplyBlockAsync(PendingBlockRequest request)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.AddBlockPeriod(new BlockedPeriod(
                Guid.NewGuid(), request.StartUtc, request.EndUtc, request.Label, request.Kind));
            HideOverlay(CustomBlockOverlay);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            if (TryUpdateOfflineBlockState(
                    state => state.BlockedPeriods.Add(new BlockedPeriod(
                        Guid.NewGuid(), request.StartUtc, request.EndUtc, request.Label, request.Kind))))
            {
                HideOverlay(CustomBlockOverlay);
            }

            return;
        }

        await _pipeClient.SendBlockPeriodAsync(
            request.StartUtc, request.EndUtc, request.Label, request.Kind);

        HideOverlay(CustomBlockOverlay);
    }

    // ---- Расписание: сводка регулярных правил и ближайшая блокировка ----

    private void UpdateBlocksCard()
    {
        RefreshQuickBlockCard();
        UpdateScheduleCard();
    }

    private void UpdateScheduleCard()
    {
        if (ScheduleRulesPanel is null)
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var nowLocal = DateTime.Now;
        var scheduleSource = _onboardingDemoSnapshot ?? _snapshot;
        var allRules = scheduleSource?.RecurringRules ?? [];
        var activeRules = allRules.Where(rule => rule.Enabled && rule.DaysMask != 0).ToList();
        var oneOff = (scheduleSource?.BlockedPeriods ?? []).Where(period => period.EndUtc > nowUtc).ToList();

        var signature = $"{activeRules.Count}#{LocalizationManager.Current.EffectiveLanguage}#"
            + string.Join("|", activeRules.Take(ScheduleShownRules).Select(
                rule => $"{rule.Id}:{rule.DaysMask}:{rule.StartMinuteOfDay}:{rule.EndMinuteOfDay}"));

        if (!string.Equals(signature, _scheduleRulesSignature, StringComparison.Ordinal))
        {
            _scheduleRulesSignature = signature;
            ScheduleRulesPanel.Children.Clear();

            foreach (var rule in activeRules.Take(ScheduleShownRules))
            {
                ScheduleRulesPanel.Children.Add(CreateScheduleRuleRow(rule));
            }
        }

        ScheduleRulesEmptyText.Visibility =
            activeRules.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var hidden = Math.Max(0, activeRules.Count - ScheduleShownRules);
        ScheduleRulesMoreText.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        ScheduleRulesMoreText.Text = hidden > 0 ? L("ScheduleMoreRules", hidden) : string.Empty;

        if (!_onboardingQueuedCounterAnimating)
        {
            ScheduleQueuedText.Text = L("ScheduleQueued", oneOff.Count(period => period.Kind != BlockKind.Instant));
        }

        UpdateScheduleNearest(allRules, oneOff, nowLocal);
    }

    private UIElement CreateScheduleRuleRow(RecurringBlockRule rule)
    {
        var row = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var days = new TextBlock
        {
            Text = LocalizedFormatting.DaysMask(rule.DaysMask),
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        days.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeCaption");
        days.SetResourceReference(TextBlock.ForegroundProperty, "TextPrimaryBrush");

        var interval = new TextBlock
        {
            Text = LocalizedFormatting.MinuteInterval(rule.StartMinuteOfDay, rule.EndMinuteOfDay),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };
        interval.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeCaption");
        interval.SetResourceReference(TextBlock.FontFamilyProperty, "FontFamilyMono");
        interval.SetResourceReference(TextBlock.ForegroundProperty, "TextSecondaryBrush");
        Grid.SetColumn(interval, 1);

        row.Children.Add(days);
        row.Children.Add(interval);
        return row;
    }

    private void UpdateScheduleNearest(
        IReadOnlyList<RecurringBlockRule> rules,
        IReadOnlyList<BlockedPeriod> oneOff,
        DateTime nowLocal)
    {
        var next = RecurringScheduleEvaluator.FindNextOccurrence(rules, oneOff, nowLocal);

        if (next is null)
        {
            ScheduleNearestText.Text = L("ScheduleLine", L("ScheduleNone"));
            ScheduleNearestText.Foreground = _textMutedBrush;
            return;
        }

        if (next.IsActive)
        {
            ScheduleNearestText.Text = L(
                "ScheduleLine", L("ScheduleActiveUntil", next.EndLocal.ToString("HH:mm")));
            ScheduleNearestText.Foreground = _warnBrush;
            return;
        }

        var moment = L(
            "ScheduleAtTime",
            LocalizedFormatting.DayWord(next.StartLocal, nowLocal),
            next.StartLocal.ToString("HH:mm"));
        var remaining = next.StartLocal - nowLocal;

        var detail = next.IsRecurring
            ? L("ScheduleEta", moment, LocalizedFormatting.Relative(remaining))
            : L("ScheduleOneOff", moment);

        ScheduleNearestText.Text = L("ScheduleLine", detail);
        ScheduleNearestText.Foreground =
            remaining < TimeSpan.FromHours(ScheduleAccentWindowHours) ? _warnBrush : _textMutedBrush;
    }

    // ---- Модальное окно «Расписание и блокировки» ----

    private void OpenScheduleModal_Click(object sender, RoutedEventArgs e) => OpenScheduleModal();

    private void OpenScheduleModal()
    {
        ShowOverlay(ScheduleModalControl);
        ScheduleModalControl.Tick(DateTimeOffset.UtcNow);
    }

    private static DateTimeOffset ToUtcOffset(DateTime local) =>
        new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUniversalTime();

    private sealed record PendingBlockRequest(
        string Label,
        DateTimeOffset StartUtc,
        DateTimeOffset EndUtc,
        BlockKind Kind);

    // ---- IScheduleModalHost: действия окна расписания в трех режимах ----

    StatusSnapshot? IScheduleModalHost.Snapshot => _onboardingDemoSnapshot ?? _snapshot;

    bool IScheduleModalHost.IsOffline => IsOfflineMode;

    bool IScheduleModalHost.IsPassive => IsPassiveSimulation;

    bool IScheduleModalHost.IsProtectionActive => IsProtectionActive();

    void IScheduleModalHost.ShowTomorrowBlockConfirmation() => ShowTomorrowBlockConfirmation();

    void IScheduleModalHost.OpenCustomDateDialog()
    {
        // Диалог даты открывается сразу после закрытия модалки: без наложения двух затемнений.
        ScheduleModalControl.BeginAnimation(OpacityProperty, null);
        ScheduleModalControl.Opacity = 0;
        ScheduleModalControl.Visibility = Visibility.Collapsed;
        OpenCustomBlockOverlay();
    }

    void IScheduleModalHost.CloseScheduleModal() => HideOverlay(ScheduleModalControl);

    async Task IScheduleModalHost.AddRecurringRuleAsync(
        int daysMask, int startMinuteOfDay, int endMinuteOfDay)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.AddRecurringRule(daysMask, startMinuteOfDay, endMinuteOfDay);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            TryUpdateOfflineBlockState(
                state => state.RecurringRules.Add(new RecurringBlockRule
                {
                    Id = Guid.NewGuid().ToString("D"),
                    DaysMask = daysMask,
                    StartMinuteOfDay = startMinuteOfDay,
                    EndMinuteOfDay = endMinuteOfDay,
                    Enabled = true,
                    CreatedAtUtc = DateTimeOffset.UtcNow,
                    HasTriggeredSinceCreation = false
                }));
            return;
        }

        await _pipeClient.SendAddRecurringRuleAsync(daysMask, startMinuteOfDay, endMinuteOfDay);
    }

    async Task IScheduleModalHost.UpdateRecurringRuleAsync(
        string ruleId, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.UpdateRecurringRule(ruleId, daysMask, startMinuteOfDay, endMinuteOfDay, enabled);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            // Оффлайн-режим: службы нет, отложенные ослабления не нужны - правка сохраняется сразу.
            TryUpdateOfflineBlockState(
                state =>
                {
                    var rule = state.RecurringRules.FirstOrDefault(item => item.Id == ruleId);
                    if (rule is null)
                    {
                        return;
                    }

                    rule.DaysMask = daysMask;
                    rule.StartMinuteOfDay = startMinuteOfDay;
                    rule.EndMinuteOfDay = endMinuteOfDay;
                    rule.Enabled = enabled;
                    rule.PendingChange = null;
                });
            return;
        }

        await _pipeClient.SendUpdateRecurringRuleAsync(ruleId, daysMask, startMinuteOfDay, endMinuteOfDay, enabled);
    }

    async Task IScheduleModalHost.ToggleRecurringRuleAsync(string ruleId, bool enabled)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.ToggleRecurringRule(ruleId, enabled);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            TryUpdateOfflineBlockState(
                state =>
                {
                    var rule = state.RecurringRules.FirstOrDefault(item => item.Id == ruleId);
                    if (rule is null)
                    {
                        return;
                    }

                    rule.Enabled = enabled;
                    rule.PendingChange = null;
                });
            return;
        }

        await _pipeClient.SendToggleRecurringRuleAsync(ruleId, enabled);
    }

    async Task IScheduleModalHost.DeleteRecurringRuleAsync(string ruleId)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.DeleteRecurringRule(ruleId);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            TryUpdateOfflineBlockState(state => state.RecurringRules.RemoveAll(item => item.Id == ruleId));
            return;
        }

        await _pipeClient.SendDeleteRecurringRuleAsync(ruleId);
    }

    async Task IScheduleModalHost.CancelRecurringRulePendingAsync(string ruleId)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.CancelRecurringRulePending(ruleId);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            TryUpdateOfflineBlockState(
                state =>
                {
                    var rule = state.RecurringRules.FirstOrDefault(item => item.Id == ruleId);
                    if (rule is not null)
                    {
                        rule.PendingChange = null;
                    }
                });
            return;
        }

        await _pipeClient.SendCancelRecurringRulePendingAsync(ruleId);
    }

    async Task IScheduleModalHost.RemoveOneOffBlockAsync(Guid periodId)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.RemoveBlockPeriod(periodId);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }
#endif

        if (IsOfflineMode)
        {
            TryUpdateOfflineBlockState(state => state.BlockedPeriods.RemoveAll(period => period.Id == periodId));
            return;
        }

        await _pipeClient.SendUnblockPeriodAsync(periodId);
    }

    private bool TryUpdateOfflineBlockState(Action<LimiterState> mutate)
    {
        if (TryUpdateOfflineState(mutate, out var error))
        {
            return true;
        }

        System.Windows.MessageBox.Show(
            this,
            string.IsNullOrWhiteSpace(error) ? L("ErrorSaveState") : error,
            "Kasmilos",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }
}
