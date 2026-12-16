using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Microsoft.Win32;
using Point = System.Windows.Point;

namespace Kasmilos.UiAgent;

/// <summary>Модалка настроек: звук, папки игр, проверка оповещений и разблокировка.</summary>
public partial class MainWindow
{
    // Карусель вкладок: новая панель въезжает с той стороны, куда уходит порядок вкладок.
    private const int SettingsTabSlideOffsetPx = 24;
    private const int SettingsTabSlideDurationMs = 190;
    private const double SettingsModalDefaultHeight = 440;
    private const double SettingsModalDevUpdatesHeight = 492;

    private int _settingsTabIndex = -1;
    private bool _foldersStatusIsHint = true;

    // ---- Открытие и вкладки ----

    private void OpenSettings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings(bool openUpdatesTab = false)
    {
        _settingsOpening = true;
        ShowOverlay(SettingsOverlay);
        CleanupStaleUpdateCache();
        _lastUpdateRenderSignature = null;
        RenderUpdatesIfChanged(force: true);
        UpdateLanguagePill();

        if (openUpdatesTab)
        {
            SettingsTabUpdates.IsChecked = true;
            ShowSettingsTab(SettingsUpdatesPanel);
        }
        else
        {
            SettingsTabNotifications.IsChecked = true;
            ShowSettingsTab(SettingsNotificationsPanel);
        }

        RefreshAudioSettings();
        UpdateFoldersPanel(force: true);
        UpdateMaintenancePanel();
        ClearPolicyStatus();
        CollapsePolicyHardConfirm(animate: false);
        UpdatePolicyPanel(_snapshot);

        // После раскладки ставим индикатор на активную вкладку без слайда с левого края.
        Dispatcher.InvokeAsync(
            () =>
            {
                _settingsOpening = false;
                MoveSettingsTabIndicator(animate: false);
            },
            DispatcherPriority.ContextIdle);
    }

    private void SettingsClose_Click(object sender, RoutedEventArgs e)
    {
        StopUpdateVerifyDotsTimer();
        StopUpdateActionTimer();
        CollapsePolicyHardConfirm(animate: false);
        HideOverlay(SettingsOverlay);
    }

    private void SettingsOverlayBackground_Click(object sender, MouseButtonEventArgs e)
    {
        StopUpdateVerifyDotsTimer();
        StopUpdateActionTimer();
        CollapsePolicyHardConfirm(animate: false);
        HideOverlay(SettingsOverlay);
    }

    private void FeedbackLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(L("SettingsFeedbackUrl")) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // Браузер или системный обработчик ссылок недоступен.
        }
    }

    // ---- Выбор языка: выдвижная капсула RU/EN в шапке модалки ----

    /// <summary>Список кодов для капсулы: zh поддерживается загрузчиком, но скрыт из UI.</summary>
    private void UpdateLanguagePill()
    {
        if (LanguagePill is null)
        {
            return;
        }

        var codes = LocalizationManager.Current.VisibleLanguages.Select(option => option.Code).ToList();
        LanguagePill.CurrentLanguage = LocalizationManager.Current.CurrentLanguage;
        LanguagePill.LanguageCodes = codes;
    }

    private void UpdateExperimentalWarningText()
    {
        if (UpdatesExperimentalWarningText is not null)
        {
            UpdatesExperimentalWarningText.Text = L(
                "SettingsUpdatesExperimentalWarning",
                $"v{GetAppVersionText()}");
        }
    }

    private void LanguagePill_LanguageSelected(object sender, Kasmilos.Controls.LanguagePillSelectionEventArgs e)
    {
        var language = e.Code;

        if (string.Equals(language, LocalizationManager.Current.CurrentLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Выбор живет в тех же настройках, что и звук: в passive-режиме - во временном JSON.
        UpdateAudioSettings(settings => settings.Language = language);
        LocalizationManager.Current.ApplyLanguage(language);
        RefreshLocalizedTexts();
    }

    /// <summary>Перерисовка текстов, собранных в C#: после смены языка они не обновляются сами.</summary>
    private void RefreshLocalizedTexts()
    {
        UpdateLanguagePill();
        ApplyCalendarLanguage();

        RenderUpdatesIfChanged(force: true);
        UpdateExperimentalWarningText();
        UpdateLimitValueText();

        if (VolumeLabelText is not null)
        {
            VolumeLabelText.Text = L("SettingsVolumeShort");
        }

        if (_foldersStatusIsHint)
        {
            UpdateFoldersStatusHintText();
        }

        if (SettingsOverlay.Visibility == Visibility.Visible)
        {
            RefreshAudioSettings();
            UpdateFoldersPanel(force: true);
            UpdateMaintenancePanel();
            UpdatePolicyPanel(_snapshot);
            Dispatcher.InvokeAsync(UpdatePolicyZoneSplit, DispatcherPriority.Loaded);
        }

        UpdateBlocksCard();
        UpdateCustomBlockInfo();

        // Слот статуса и сводка игр собираются в C#: перерисовываем их на новом языке.
        if (_snapshot is { } snapshot)
        {
            RenderSnapshot(snapshot);
        }
    }

    /// <summary>
    /// Календарь берет названия месяцев и дней из своей Culture, а не из языка приложения:
    /// поэтому культура и XmlLanguage выставляются явно при каждой смене языка.
    /// </summary>
    private void ApplyCalendarLanguage()
    {
        var culture = new System.Globalization.CultureInfo(
            LocalizationManager.Current.EffectiveLanguage switch
            {
                LanguageConstants.English => "en-US",
                LanguageConstants.Chinese => "zh-CN",
                _ => "ru-RU"
            });

        System.Globalization.CultureInfo.CurrentCulture = culture;
        System.Globalization.CultureInfo.CurrentUICulture = culture;

        if (CustomBlockCalendar is null)
        {
            return;
        }

        CustomBlockCalendar.Language = System.Windows.Markup.XmlLanguage.GetLanguage(culture.IetfLanguageTag);
        CustomBlockCalendar.FirstDayOfWeek = culture.DateTimeFormat.FirstDayOfWeek;
        CustomBlockCalendar.SelectedDate = CustomBlockCalendar.SelectedDate ?? DateTime.Today;

        // WPF кэширует подписи календаря: принудительная смена шаблона заставляет их перечитать.
        CustomBlockCalendar.Template = CustomBlockCalendar.Template;
    }

    private void SettingsTab_Checked(object sender, RoutedEventArgs e)
    {
        if (SettingsNotificationsPanel is null)
        {
            return;
        }

        if (ReferenceEquals(sender, SettingsTabFolders))
        {
            ShowSettingsTab(SettingsFoldersPanel);
            UpdateFoldersPanel(force: true);
        }
        else if (ReferenceEquals(sender, SettingsTabUnlock))
        {
            ShowSettingsTab(SettingsUnlockPanel);
            UpdatePolicyPanel(_snapshot);
            UpdateMaintenancePanel();
        }
        else if (ReferenceEquals(sender, SettingsTabUpdates))
        {
            ShowSettingsTab(SettingsUpdatesPanel);
        }
        else
        {
            ShowSettingsTab(SettingsNotificationsPanel);
            RefreshAudioSettings();
        }
    }

    private void SettingsTabStrip_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        MoveSettingsTabIndicator(animate: false);
        UpdatePolicyZoneSplit();
    }

    private void SettingsTabContentHost_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdatePolicyZoneSplit();

    /// <summary>
    /// Делит вкладку «Ограничения» по правой кромке одноимённого таба:
    /// левая зона получает ширину до этой кромки, правая занимает остаток.
    /// </summary>
    private void UpdatePolicyZoneSplit()
    {
        if (PolicyContentGrid is null || SettingsTabUnlock is null || SettingsTabContentHost is null)
        {
            return;
        }

        if (SettingsTabUnlock.ActualWidth <= 0 || SettingsTabContentHost.ActualWidth <= 0)
        {
            return;
        }

        if (SettingsTabContentHost.Parent is not FrameworkElement modalGrid)
        {
            return;
        }

        var tabEdge = SettingsTabUnlock.TransformToAncestor(modalGrid)
            .Transform(new Point(SettingsTabUnlock.ActualWidth, 0)).X;
        var hostOrigin = SettingsTabContentHost.TransformToAncestor(modalGrid)
            .Transform(new Point(0, 0)).X;
        var edge = tabEdge - hostOrigin;
        var maxLeft = Math.Max(120d, SettingsTabContentHost.ActualWidth - 260d);
        var leftWidth = Math.Clamp(edge, 120d, maxLeft);

        PolicyContentGrid.ColumnDefinitions[0].Width = new GridLength(leftWidth);
    }

    private void ShowSettingsTab(UIElement panel)
    {
        var notificationsVisible = ReferenceEquals(panel, SettingsNotificationsPanel);
        var foldersVisible = ReferenceEquals(panel, SettingsFoldersPanel);
        var unlockVisible = ReferenceEquals(panel, SettingsUnlockPanel);
        var updatesVisible = ReferenceEquals(panel, SettingsUpdatesPanel);

        var tabIndex = GetSettingsTabIndex(panel);
        var previousIndex = _settingsTabIndex;
        _settingsTabIndex = tabIndex;

        foreach (var other in new UIElement[]
                 {
                     SettingsNotificationsPanel, SettingsFoldersPanel, SettingsUnlockPanel, SettingsUpdatesPanel
                 })
        {
            if (!ReferenceEquals(other, panel))
            {
                ResetSettingsTabElements(GetSettingsTabAnimatedElements(other), hidePanel: true);
            }
        }

        ((FrameworkElement)panel).Visibility = Visibility.Visible;
        SettingsModalCard.Height = _devMode && updatesVisible
            ? SettingsModalDevUpdatesHeight
            : SettingsModalDefaultHeight;

        // Громкость живет в шапке модалки и нужна только на вкладке «Уведомления».
        VolumePanel.Visibility = notificationsVisible ? Visibility.Visible : Visibility.Collapsed;
        CheckUpdatesButton.Visibility = updatesVisible ? Visibility.Visible : Visibility.Collapsed;

        // Подтверждение перехода в Hard сворачивается при уходе с вкладки «Ограничения».
        if (!unlockVisible)
        {
            CollapsePolicyHardConfirm(animate: false);
        }

        // Переключатель Soft/Hard и кнопки «Применить»/«Сбросить» принадлежат только вкладке «Ограничения».
        ProtectionModeSwitch.Visibility = unlockVisible ? Visibility.Visible : Visibility.Collapsed;
        ApplyPolicyButton.Visibility = unlockVisible ? Visibility.Visible : Visibility.Collapsed;
        ResetPolicyButton.Visibility = unlockVisible ? Visibility.Visible : Visibility.Collapsed;
        UnlockExperimentalHint.Visibility = unlockVisible ? Visibility.Visible : Visibility.Collapsed;

        if (unlockVisible)
        {
            Dispatcher.InvokeAsync(UpdatePolicyZoneSplit, DispatcherPriority.Loaded);
        }
        else
        {
            ClearPolicyStatus();
        }

        // Левая кнопка футера принадлежит только своей вкладке, справа «Закрыть» остается всегда.
        CheckSoundButton.Visibility = notificationsVisible ? Visibility.Visible : Visibility.Collapsed;
        SoundCheckResultText.Visibility = notificationsVisible ? Visibility.Visible : Visibility.Collapsed;
        AddFolderButton.Visibility = foldersVisible ? Visibility.Visible : Visibility.Collapsed;
        FoldersStatusText.Visibility = foldersVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdateNowButton.Visibility = updatesVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdatesFeedbackText.Visibility = updatesVisible ? Visibility.Visible : Visibility.Collapsed;
        UpdatesDevPanel.Visibility = updatesVisible && _devMode ? Visibility.Visible : Visibility.Collapsed;

        if (updatesVisible)
        {
            RefreshUpdatesPanel();
            StartUpdateActionTimer();
        }
        else
        {
            StopUpdateVerifyDotsTimer();
            StopUpdateActionTimer();
        }

        // Первое открытие модалки показывает вкладку сразу на месте, без бокового слайда.
        var animatedElements = GetSettingsTabAnimatedElements(panel);
        if (_settingsOpening || previousIndex < 0 || previousIndex == tabIndex)
        {
            ResetSettingsTabElements(animatedElements, hidePanel: false);
        }
        else
        {
            SlideSettingsTabElements(animatedElements, tabIndex > previousIndex ? 1 : -1);
        }

        MoveSettingsTabIndicator(animate: !_settingsOpening);
    }

    /// <summary>
    /// Сбрасывает слайд вкладки и синхронизирует разбиение зоны ограничений, чтобы spotlight-вырез
    /// считался по финальным координатам сразу после переключения.
    /// </summary>
    internal void SettleSettingsAnimationsForOnboarding()
    {
        foreach (var panel in new UIElement[]
                 {
                     SettingsNotificationsPanel, SettingsFoldersPanel, SettingsUnlockPanel, SettingsUpdatesPanel
                 })
        {
            if (panel is FrameworkElement element && element.Visibility == Visibility.Visible)
            {
                ResetSettingsTabElements(GetSettingsTabAnimatedElements(panel), hidePanel: false);
            }
        }

        UpdateLayout();
        UpdatePolicyZoneSplit();
    }

    /// <summary>
    /// Элементы вкладки, которые едут вместе с ее свайпом. Статичны только заголовок «Настройки»,
    /// полоса вкладок, выбор языка и кнопка «Закрыть».
    /// </summary>
    private FrameworkElement[] GetSettingsTabAnimatedElements(UIElement panel)
    {
        var elements = new List<FrameworkElement>();

        if (panel is FrameworkElement panelElement)
        {
            elements.Add(panelElement);
        }

        if (ReferenceEquals(panel, SettingsNotificationsPanel))
        {
            elements.Add(VolumePanel);
            elements.Add(CheckSoundButton);
            elements.Add(SoundCheckResultText);
        }
        else if (ReferenceEquals(panel, SettingsFoldersPanel))
        {
            elements.Add(AddFolderButton);
            elements.Add(FoldersStatusText);
        }
        else if (ReferenceEquals(panel, SettingsUnlockPanel))
        {
            elements.Add(ProtectionModeSwitch);
            elements.Add(ApplyPolicyButton);
            elements.Add(ResetPolicyButton);
            elements.Add(UnlockExperimentalHint);
            elements.Add(PolicyStatusText);
        }
        else if (ReferenceEquals(panel, SettingsUpdatesPanel))
        {
            elements.Add(CheckUpdatesButton);
            elements.Add(UpdateNowButton);
            elements.Add(UpdatesFeedbackText);
        }

        return elements.ToArray();
    }

    /// <summary>Повторяет слайд-обновление активной вкладки «Ограничения» после применения настроек.</summary>
    private void PlaySettingsUnlockRefreshAnimation()
    {
        if (SettingsUnlockPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        SlideSettingsTabElements(GetSettingsTabAnimatedElements(SettingsUnlockPanel), 1);
    }

    private int GetSettingsTabIndex(UIElement panel) =>
        ReferenceEquals(panel, SettingsNotificationsPanel) ? 0
        : ReferenceEquals(panel, SettingsFoldersPanel) ? 1
        : ReferenceEquals(panel, SettingsUnlockPanel) ? 2
        : 3;

    /// <summary>
    /// Классическая карусель: панель и элементы вкладки выезжают из стороны,
    /// противоположной движению по ленте (вправо - слева, влево - справа).
    /// </summary>
    private static void SlideSettingsTabElements(IEnumerable<FrameworkElement> elements, int direction)
    {
        foreach (var element in elements)
        {
            if (element.Visibility == Visibility.Visible)
            {
                SlideSettingsTabElement(element, direction);
            }
        }
    }

    private static void SlideSettingsTabElement(FrameworkElement element, int direction)
    {
        var transform = EnsureSettingsTabTransform(element);

        // Отменяем недоделанные анимации, чтобы элемент не залип со сдвигом или полупрозрачностью.
        element.BeginAnimation(OpacityProperty, null);
        transform.BeginAnimation(TranslateTransform.XProperty, null);

        transform.X = direction * SettingsTabSlideOffsetPx;
        element.Opacity = 0;

        var duration = TimeSpan.FromMilliseconds(SettingsTabSlideDurationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        var slide = new DoubleAnimation(0, duration) { EasingFunction = ease };
        slide.Completed += (_, _) =>
        {
            transform.X = 0;
            transform.BeginAnimation(TranslateTransform.XProperty, null);
        };
        transform.BeginAnimation(TranslateTransform.XProperty, slide);

        var fade = new DoubleAnimation(1, duration) { EasingFunction = ease };
        fade.Completed += (_, _) =>
        {
            element.Opacity = 1;
            element.BeginAnimation(OpacityProperty, null);
        };
        element.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Мгновенно возвращает элементы вкладки в исходное положение и при необходимости прячет панель.</summary>
    private static void ResetSettingsTabElements(IEnumerable<FrameworkElement> elements, bool hidePanel)
    {
        foreach (var element in elements)
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1;

            var transform = EnsureSettingsTabTransform(element);
            transform.BeginAnimation(TranslateTransform.XProperty, null);
            transform.X = 0;

            if (hidePanel)
            {
                element.Visibility = Visibility.Collapsed;
            }
        }
    }

    private static TranslateTransform EnsureSettingsTabTransform(FrameworkElement element)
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
    /// Ставит скользящий индикатор под активную вкладку. При animate=false позиция
    /// выставляется мгновенно: так индикатор не «прилетает» при первом открытии модалки.
    /// </summary>
    private void MoveSettingsTabIndicator(bool animate)
    {
        if (SettingsTabIndicator is null || SettingsTabStrip is null || SettingsTabIndicatorTransform is null)
        {
            return;
        }

        var tab = new[] { SettingsTabNotifications, SettingsTabFolders, SettingsTabUnlock, SettingsTabUpdates }
            .FirstOrDefault(button => button?.IsChecked == true && button.Visibility == Visibility.Visible);

        if (tab is null || tab.ActualWidth <= 0)
        {
            return;
        }

        var origin = tab.TransformToAncestor(SettingsTabStrip).Transform(new Point(0, 0));

        if (!animate)
        {
            SettingsTabIndicatorTransform.BeginAnimation(TranslateTransform.XProperty, null);
            SettingsTabIndicatorTransform.X = origin.X;
            SettingsTabIndicator.BeginAnimation(WidthProperty, null);
            SettingsTabIndicator.Width = tab.ActualWidth;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(SettingsTabIndicatorDurationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        SettingsTabIndicatorTransform.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(origin.X, duration) { EasingFunction = ease });
        SettingsTabIndicator.BeginAnimation(WidthProperty, new DoubleAnimation(tab.ActualWidth, duration) { EasingFunction = ease });
    }

    // ---- Вкладка «Уведомления» ----

    private void EnsurePrimaryAudioDevice()
    {
        var settings = GetAudioSettings();
        if (!string.IsNullOrWhiteSpace(settings.PrimaryDeviceId))
        {
            return;
        }

        var defaultDevice = _audioNotifier.GetDefaultRenderDevice();
        if (defaultDevice is null)
        {
            return;
        }

        UpdateAudioSettings(audio =>
        {
            if (string.IsNullOrWhiteSpace(audio.PrimaryDeviceId))
            {
                audio.PrimaryDeviceId = defaultDevice.Id;
            }
        });
    }

    private void RefreshAudioSettings()
    {
        if (PrimaryDeviceCombo is null)
        {
            return;
        }

        EnsurePrimaryAudioDevice();
        var settings = GetAudioSettings();
        _volumePercent = UiSettingsStore.NormalizeVolume(settings.PrimaryVolumePercent);

        _audioDevices.Clear();
        _audioDevices.AddRange(_audioNotifier
            .GetActiveRenderDevices()
            .Select(device => new AudioDeviceOption(device.Id, device.FriendlyName)));

        _updatingDeviceCombos = true;
        var selectedPrimary = default(AudioDeviceOption);
        try
        {
            var primary = new List<AudioDeviceOption>
            {
                new(UiSettingsStore.DisabledDeviceId, L("SettingsAudioDeviceNone"))
            };
            primary.AddRange(_audioDevices);
            PrimaryDeviceCombo.ItemsSource = primary;

            selectedPrimary = primary.FirstOrDefault(
                o => string.Equals(o.Id, settings.PrimaryDeviceId, StringComparison.OrdinalIgnoreCase));

            if (selectedPrimary is null)
            {
                var defaultDevice = _audioNotifier.GetDefaultRenderDevice();
                selectedPrimary = (defaultDevice is not null
                        ? primary.FirstOrDefault(o =>
                            UiSettingsStore.IsRealDeviceId(o.Id)
                            && string.Equals(o.Id, defaultDevice.Id, StringComparison.OrdinalIgnoreCase))
                        : null)
                    ?? primary.FirstOrDefault(o => UiSettingsStore.IsRealDeviceId(o.Id))
                    ?? primary[0];
            }

            PrimaryDeviceCombo.SelectedItem = selectedPrimary;
        }
        finally
        {
            _updatingDeviceCombos = false;
        }

        RefreshSecondaryDeviceOptions(selectedPrimary?.Id ?? settings.PrimaryDeviceId);

        UpdateVolumeText();
        SelectAlertMode(settings.PrimaryAlertMode, settings.SecondaryAlertMode);
        SoundCheckResultText.Foreground = _textSecondaryBrush;
        SoundCheckResultText.Text = _audioDevices.Count == 0
            ? L("SettingsNoDevices")
            : L("SettingsSoundUnchecked");
    }

    private void RefreshSecondaryDeviceOptions(string? primaryDeviceId)
    {
        var secondaryDeviceId = GetAudioSettings().SecondaryDeviceId;
        var options = new List<AudioDeviceOption>
        {
            new(UiSettingsStore.DisabledDeviceId, L("SettingsAudioDeviceNone"))
        };
        options.AddRange(_audioDevices.Where(device =>
            !UiSettingsStore.IsRealDeviceId(primaryDeviceId)
            || !string.Equals(device.Id, primaryDeviceId, StringComparison.OrdinalIgnoreCase)));

        _updatingDeviceCombos = true;
        try
        {
            SecondaryDeviceCombo.ItemsSource = options;
            SecondaryDeviceCombo.SelectedItem =
                options.FirstOrDefault(o => string.Equals(o.Id, secondaryDeviceId, StringComparison.OrdinalIgnoreCase))
                ?? options[0];
        }
        finally
        {
            _updatingDeviceCombos = false;
        }
    }

    private void PrimaryDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDeviceCombos || PrimaryDeviceCombo.SelectedItem is not AudioDeviceOption option)
        {
            return;
        }

        UpdateAudioSettings(settings =>
        {
            settings.PrimaryDeviceId = option.Id;
            if (UiSettingsStore.IsRealDeviceId(option.Id)
                && string.Equals(settings.SecondaryDeviceId, option.Id, StringComparison.OrdinalIgnoreCase))
            {
                settings.SecondaryDeviceId = null;
            }
        });
        RefreshSecondaryDeviceOptions(option.Id);
    }

    private void SecondaryDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDeviceCombos || SecondaryDeviceCombo.SelectedItem is not AudioDeviceOption option)
        {
            return;
        }

        UpdateAudioSettings(settings => settings.SecondaryDeviceId = option.Id);
    }

    // ---- Режим оповещения: «Голос и звук» / «Звук» / «Нет» для каждого устройства ----

    private void PrimaryAlertMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_updatingAlertModes || sender is not System.Windows.Controls.RadioButton { Tag: AudioAlertMode mode })
        {
            return;
        }

        UpdateAudioSettings(settings => settings.PrimaryAlertMode = mode);
        MoveAlertModeThumbs(animate: true);
    }

    private void SecondaryAlertMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_updatingAlertModes || sender is not System.Windows.Controls.RadioButton { Tag: AudioAlertMode mode })
        {
            return;
        }

        UpdateAudioSettings(settings => settings.SecondaryAlertMode = mode);
        MoveAlertModeThumbs(animate: true);
    }

    private void SelectAlertMode(AudioAlertMode primary, AudioAlertMode secondary)
    {
        primary = UiSettingsStore.NormalizeAlertMode(primary);
        secondary = UiSettingsStore.NormalizeAlertMode(secondary);

        _updatingAlertModes = true;
        try
        {
            PrimaryModeVoice.IsChecked = primary == AudioAlertMode.VoiceAndSound;
            PrimaryModeSound.IsChecked = primary == AudioAlertMode.SoundOnly;
            PrimaryModeNone.IsChecked = primary == AudioAlertMode.None;

            SecondaryModeVoice.IsChecked = secondary == AudioAlertMode.VoiceAndSound;
            SecondaryModeSound.IsChecked = secondary == AudioAlertMode.SoundOnly;
            SecondaryModeNone.IsChecked = secondary == AudioAlertMode.None;
        }
        finally
        {
            _updatingAlertModes = false;
        }

        // Открытие настроек ставит ползунок на текущий режим сразу, без «прилёта» слева.
        MoveAlertModeThumbs(animate: false);
    }

    private void AlertModeStrip_SizeChanged(object sender, SizeChangedEventArgs e) =>
        MoveAlertModeThumbs(animate: false);

    private void MoveAlertModeThumbs(bool animate)
    {
        MoveSegmentedThumb(
            PrimaryModeStrip,
            PrimaryModeThumb,
            PrimaryModeThumbShift,
            SelectedModeSegment(PrimaryModeVoice, PrimaryModeSound, PrimaryModeNone),
            animate);

        MoveSegmentedThumb(
            SecondaryModeStrip,
            SecondaryModeThumb,
            SecondaryModeThumbShift,
            SelectedModeSegment(SecondaryModeVoice, SecondaryModeSound, SecondaryModeNone),
            animate);
    }

    private static FrameworkElement? SelectedModeSegment(
        System.Windows.Controls.RadioButton first,
        System.Windows.Controls.RadioButton second,
        System.Windows.Controls.RadioButton third) =>
        first.IsChecked == true ? first
        : second.IsChecked == true ? second
        : third.IsChecked == true ? third
        : null;

    /// <summary>
    /// Ставит скользящую плашку под выбранный сегмент. При animate=false позиция выставляется
    /// мгновенно: так ползунок не «прилетает» с левого края при открытии модалки или смене языка.
    /// </summary>
    private void MoveSegmentedThumb(
        Grid? strip,
        Border? thumb,
        TranslateTransform? shift,
        FrameworkElement? segment,
        bool animate)
    {
        if (strip is null || thumb is null || shift is null || segment is null || segment.ActualWidth <= 0)
        {
            return;
        }

        var origin = segment.TransformToAncestor(strip).Transform(new Point(0, 0));

        if (!animate)
        {
            shift.BeginAnimation(TranslateTransform.XProperty, null);
            shift.X = origin.X;
            thumb.BeginAnimation(WidthProperty, null);
            thumb.Width = segment.ActualWidth;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(SettingsTabIndicatorDurationMs);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };

        shift.BeginAnimation(
            TranslateTransform.XProperty,
            new DoubleAnimation(origin.X, duration) { EasingFunction = ease });
        thumb.BeginAnimation(
            WidthProperty,
            new DoubleAnimation(segment.ActualWidth, duration) { EasingFunction = ease });
    }

    private void PrimaryVolumeUp_Click(object sender, RoutedEventArgs e) => ChangeVolume(UiSettingsStore.VolumeStepPercent);

    private void PrimaryVolumeDown_Click(object sender, RoutedEventArgs e) => ChangeVolume(-UiSettingsStore.VolumeStepPercent);

    private void PrimaryVolume_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        ChangeVolume(e.Delta > 0 ? UiSettingsStore.VolumeStepPercent : -UiSettingsStore.VolumeStepPercent);
        e.Handled = true;
    }

    private void ChangeVolume(int delta)
    {
        if (PrimaryVolumeText is null)
        {
            return;
        }

        var value = UiSettingsStore.NormalizeVolume(_volumePercent + delta);
        _volumePercent = value;
        UpdateAudioSettings(settings => settings.PrimaryVolumePercent = value);
        UpdateVolumeText();
    }

    private void UpdateVolumeText()
    {
        PrimaryVolumeText.Text = $"{_volumePercent}%";
    }

    private async void CheckSound_Click(object sender, RoutedEventArgs e)
    {
        CheckSoundButton.IsEnabled = false;
        SoundCheckResultText.Foreground = _textSecondaryBrush;
        SoundCheckResultText.Text = L("SettingsSoundPlaying");

        try
        {
            var result = await _audioNotifier.PlayAlertAsync(AlertKinds.Warn15);

            if (result.Played)
            {
                SoundCheckResultText.Foreground = _textSecondaryBrush;
                SoundCheckResultText.Text = L("SettingsSoundPlayed");
            }
            else
            {
                SoundCheckResultText.Foreground = _dangerBrush;
                SoundCheckResultText.Text = L("SettingsSoundFailed", result.Note ?? L("SettingsDeviceNotFound"));
            }
        }
        catch (Exception)
        {
            SoundCheckResultText.Foreground = _dangerBrush;
            SoundCheckResultText.Text = L("SettingsSoundError");
        }
        finally
        {
            CheckSoundButton.IsEnabled = true;
        }
    }

    // ---- Вкладка «Папки игр» ----

    private void UpdateFoldersPanel(bool force = false)
    {
        if (NoCustomFoldersText is null)
        {
            return;
        }

        if (!force && SettingsOverlay.Visibility != Visibility.Visible)
        {
            return;
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var customRoots = _snapshot?.CustomGameRoots ?? [];
        var pending = _snapshot?.PendingFolderRemovals ?? [];

        foreach (var path in _customFolderById.Keys.Where(
                     path => customRoots.All(root => !string.Equals(root, path, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            var row = _customFolderById[path];
            _customFolderById.Remove(path);
            _customFolderRows.Remove(row);
        }

        foreach (var root in customRoots.Where(
                     root => !_customFolderById.ContainsKey(root)).OrderBy(root => root, StringComparer.OrdinalIgnoreCase))
        {
            var row = new CustomFolderRow(root);
            _customFolderById[root] = row;
            _customFolderRows.Add(row);
        }

        foreach (var row in _customFolderRows)
        {
            var removal = pending.FirstOrDefault(
                p => string.Equals(p.Path, row.FolderPath, StringComparison.OrdinalIgnoreCase));
            row.Update(removal, IsOfflineMode, nowUtc);
        }

        NoCustomFoldersText.Visibility = _customFolderRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void AddFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = L("SettingsAddFolderTitle"),
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            return;
        }

        var path = dialog.FolderName.TrimEnd('\\');

#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.AddCustomRoot(path);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            UpdateFoldersPanel(force: true);
            ShowFoldersStatus(L("FolderAddedPassive", path), success: true);
            return;
        }
#endif

        if (IsOfflineMode)
        {
            var ok = TryUpdateOfflineState(
                state =>
                {
                    if (!state.CustomGameRoots.Contains(path, StringComparer.OrdinalIgnoreCase))
                    {
                        state.CustomGameRoots.Add(path);
                    }

                    state.PendingFolderRemovals.RemoveAll(
                        r => string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase));
                },
                out var error);

            ShowFoldersStatus(ok ? L("FolderAdded", path) : error, ok);
            return;
        }

        var sent = await _pipeClient.SendAddGameFolderAsync(path);
        ShowFoldersStatus(
            sent ? L("FolderAdded", path) : L("ErrorNoServiceFolder"),
            sent);
    }

    private async void RemoveFolder_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not CustomFolderRow row)
        {
            return;
        }

#if DEBUG
        if (IsPassiveSimulation)
        {
            var applyAtUtc = _passiveSimulator.RequestCustomRootRemoval(row.FolderPath);
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            UpdateFoldersPanel(force: true);
            ShowFoldersStatus(
                L(
                    "FolderRemovalPassive",
                    LimiterConstants.FolderRemovalDelayHours,
                    applyAtUtc.ToLocalTime().ToString("dd.MM HH:mm")),
                success: true);
            return;
        }
#endif

        if (IsOfflineMode)
        {
            var ok = TryUpdateOfflineState(
                state =>
                {
                    state.CustomGameRoots.RemoveAll(p => string.Equals(p, row.FolderPath, StringComparison.OrdinalIgnoreCase));
                    state.PendingFolderRemovals.RemoveAll(p => string.Equals(p.Path, row.FolderPath, StringComparison.OrdinalIgnoreCase));
                },
                out var error);

            ShowFoldersStatus(ok ? L("FolderRemoved", row.FolderPath) : error, ok);
            return;
        }

        var sent = await _pipeClient.SendRemoveGameFolderAsync(row.FolderPath);
        ShowFoldersStatus(
            sent
                ? L("FolderRemovalSent", LimiterConstants.FolderRemovalDelayHours)
                : L("ErrorNoServiceFolderRemoval"),
            sent);
    }

    private void UpdateFoldersStatusHintText() =>
        FoldersStatusText.Text = L("SettingsFolderRemovalHint", LimiterConstants.FolderRemovalDelayHours);

    private void ShowFoldersStatus(string text, bool success)
    {
        _foldersStatusIsHint = false;
        FoldersStatusText.Foreground = success ? _successBrush : _dangerBrush;
        FoldersStatusText.Text = text;
    }

    /// <summary>Строка списка кастомных папок: живой статус запланированного снятия.</summary>
    public sealed class CustomFolderRow(string folderPath) : INotifyPropertyChanged
    {
        private string _statusText = L("FolderRemovalPending", LimiterConstants.FolderRemovalDelayHours);
        private bool _canRemove = true;

        public string FolderPath { get; } = folderPath;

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
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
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
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CanRemove)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void Update(PendingFolderRemoval? pending, bool offline, DateTimeOffset nowUtc)
        {
            if (pending is null)
            {
                StatusText = offline
                    ? L("FolderRemovalOffline")
                    : L("FolderRemovalPending", LimiterConstants.FolderRemovalDelayHours);
                CanRemove = true;
                return;
            }

            var remaining = pending.ApplyAtUtc - nowUtc;
            StatusText = remaining <= TimeSpan.Zero
                ? L("FolderRemovalApplying")
                : L(
                    "FolderRemovalScheduled",
                    FormatCountdown(remaining),
                    pending.ApplyAtUtc.ToLocalTime().ToString("dd.MM HH:mm"));
            CanRemove = false;
        }
    }

    /// <summary>Устройство вывода для выпадающих списков настроек звука.</summary>
    public sealed record AudioDeviceOption(string Id, string Name);
}
