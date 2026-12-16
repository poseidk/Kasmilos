using System.IO;
using System.Windows;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;

namespace Kasmilos.UiAgent;

/// <summary>
/// Dev-режим: переключатель active/passive, dev-панель в футере и пассивная UI-симуляция,
/// которая не трогает CoreService, named pipe, службы Windows и ProgramData.
/// </summary>
public partial class MainWindow
{
#if DEBUG
    private const int DemoPowBetweenRunsPauseMs = 450;
    private const int DemoPowResetSettleMs = ProtectionTransitionDurationMs + 80;
    private const int PassiveStartDelayMs = 1000;

    // Вторая строка dev-панели: Height="34" переключателя + Margin top 6.
    private const double DevToolbarSecondRowHeight = 40;

    /// <summary>Режим сменился: трей обновляет dev-пункты меню.</summary>
    internal event EventHandler? DevRunModeChanged;

    internal bool IsPassiveDevMode => IsPassiveSimulation;

    private bool IsPassiveSimulation => _devMode && _devRunMode == DevRunMode.Passive;

    private void InitializeDevMode()
    {
        if (!_devMode)
        {
            return;
        }

        DevToolbarPanel.Visibility = Visibility.Visible;
        DevModeSwitchPanel.Visibility = Visibility.Visible;

        // Двухстрочная dev-панель занимает дополнительную строку внизу окна.
        if (!double.IsNaN(Height))
        {
            Height += DevToolbarSecondRowHeight;
        }

        // passive-симуляция использует настройки звука из своего временного файла.
        _audioNotifier.SettingsProvider = GetAudioSettings;

        UpdateDevToolbarState();

        if (IsPassiveSimulation)
        {
            _passiveSimulator.PrepareStatusPreview();
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
        }
    }

    /// <summary>Состояние для <c>--dev --screen=status-active</c>: passive с активной защитой.</summary>
    private void ShowPassiveStatusPreview()
    {
        if (!_devMode)
        {
            return;
        }

        _passiveSimulator.PrepareStatusPreview();

        if (_devRunMode != DevRunMode.Passive)
        {
            SetDevRunMode(DevRunMode.Passive);
            return;
        }

        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    /// <summary>
    /// Состояние для <c>--dev --screen=block-grace</c>: активная блокировка,
    /// запущенная игра и 5-минутный грейс для проверки мигания первого деления и hover-текста.
    /// </summary>
    private void ShowPassiveBlockGracePreview()
    {
        if (!_devMode)
        {
            return;
        }

        _passiveSimulator.PrepareBlockGracePreview();

        if (_devRunMode != DevRunMode.Passive)
        {
            SetDevRunMode(DevRunMode.Passive);
            return;
        }

        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    private void DevModeOption_Checked(object sender, RoutedEventArgs e)
    {
        if (!_devMode || _devModeSwitching)
        {
            return;
        }

        SetDevRunMode(ReferenceEquals(sender, DevModePassiveOption) ? DevRunMode.Passive : DevRunMode.Active);
    }

    private void SetDevRunMode(DevRunMode mode)
    {
        if (!_devMode || _devRunMode == mode)
        {
            return;
        }

        _devRunMode = mode;
        UpdateDevToolbarState();
        DevRunModeChanged?.Invoke(this, EventArgs.Empty);
        _ = ApplyDevRunModeAsync(mode);
    }

    private async Task ApplyDevRunModeAsync(DevRunMode mode)
    {
        var version = ++_devModeSwitchVersion;

        // Статусы и подсказки прошлого источника не должны переезжать в новый режим.
        ClearTransientStatusTexts();

        if (mode == DevRunMode.Passive)
        {
            // Живой канал закрываем полностью: в passive обращений к CoreService быть не должно.
            _devModeStopTask = _pipeClient.StopAsync();

            try
            {
                await _devModeStopTask;
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
            {
                // остановка канала не должна ломать переключение
            }

            if (version != _devModeSwitchVersion)
            {
                return;
            }

            _connected = false;
            _offlineMode = false;
            _offlineState = null;
            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            return;
        }

        // Возврат в active: ждем закрытия канала предыдущего passive, чтобы не плодить циклы опроса.
        try
        {
            await _devModeStopTask;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or IOException)
        {
            // остановка канала не должна мешать возврату в active
        }

        if (version != _devModeSwitchVersion)
        {
            return;
        }

        ResetLiveView();
        _pipeClient.Start();
    }

    private void ClearTransientStatusTexts()
    {
        _limitStatusTimer.Stop();
        LimitStatusText.Text = string.Empty;
        LimitStatusText.Visibility = Visibility.Collapsed;
        ResetPendingLimitDisplay();

        FoldersStatusText.Visibility = Visibility.Collapsed;

        GuardStatusText.Text = string.Empty;
        GuardStatusText.Visibility = Visibility.Collapsed;

        ClearPolicyStatus();

        _unlockStatusUntil = DateTimeOffset.MinValue;
        MaintenanceCountdownText.Visibility = Visibility.Collapsed;

#if DEBUG
        if (_devForceStopStatusText is not null)
        {
            _devForceStopStatusText.Text = string.Empty;
            _devForceStopStatusText.Visibility = Visibility.Collapsed;
        }
#endif
    }

    /// <summary>Полная перерисовка из живого источника: старые данные пассивной симуляции убираются.</summary>
    private void ResetLiveView()
    {
        _snapshot = null;
        _connected = false;
        _offlineMode = false;
        _offlineState = null;
        _lastSnapshotAt = DateTimeOffset.MinValue;

        FuelGauge.ApplyStatus(
            LimiterConstants.DefaultDailyLimitMinutes,
            0,
            isBlocked: false,
            hasData: false,
            gameDay: "-",
            LimiterConstants.ResetHourLocal,
            blockEndsAtUtc: null);

        ResetStatusSlotInstant();
        ActiveGamesText.Text = string.Empty;
        ActiveSessionText.Text = string.Empty;
        CurrentLimitText.Text = L("LimitCurrentNone");
        ResetPendingLimitDisplay();

        UpdateProtectionIndicators();
        UpdateBlocksCard();
        ScheduleModalControl.Tick(DateTimeOffset.UtcNow);
        UpdateFoldersPanel(force: true);
        UpdateMaintenancePanel();
        ResetPolicyView();
        UpdatePolicyPanel(null);
    }

    private void UpdateDevToolbarState()
    {
        var passive = _devRunMode == DevRunMode.Passive;

        _devModeSwitching = true;
        try
        {
            DevModeActiveOption.IsChecked = !passive;
            DevModePassiveOption.IsChecked = passive;

            // В active dev-кнопки неактивны: нельзя вмешиваться в состояние живой службы.
            DevSimGameButton.IsEnabled = passive;
            DevBlockGraceButton.IsEnabled = passive;
            DevBurnSegmentButton.IsEnabled = passive;
            DevUnlockButton.IsEnabled = passive;
            DevPowButton.IsEnabled = passive;
            SyncDevSimGameToggle();
        }
        finally
        {
            _devModeSwitching = false;
        }
    }

    private void DevSimGame_Checked(object sender, RoutedEventArgs e) => SetSimulatedGame(running: true);

    private void DevSimGame_Unchecked(object sender, RoutedEventArgs e) => SetSimulatedGame(running: false);

    private void SetSimulatedGame(bool running)
    {
        // Программная синхронизация и active-режим не должны менять состояние симуляции.
        if (_devModeSwitching || _devSimGameUpdating || !IsPassiveSimulation
            || _passiveSimulator.IsGameRunning == running)
        {
            SyncDevSimGameToggle();
            return;
        }

        _passiveSimulator.SetGameRunning(running);
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    private void SyncDevSimGameToggle()
    {
        _devSimGameUpdating = true;
        try
        {
            DevSimGameButton.IsChecked = IsPassiveSimulation && _passiveSimulator.IsGameRunning;
        }
        finally
        {
            _devSimGameUpdating = false;
        }
    }

    private void DevBlockGrace_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.StartBlockWithGrace();
        SyncDevSimGameToggle();
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    private void DevBurnSegment_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.BurnSegment();
        SyncDevSimGameToggle();
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    private void DevUnlock_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.UnlockAll();
        SyncDevSimGameToggle();
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    private void DevOnboarding_Click(object sender, RoutedEventArgs e) => StartOnboardingTour();

    /// <summary>
    /// «Запустить» в passive: короткая асинхронная пауза, затем защита включается
    /// и запускается та же двухфазная связка «Фаза 1 -> Power Surge», что и с живой службой.
    /// </summary>
    private async Task StartPassiveProtectionAsync()
    {
        if (_startInProgress || _protectionStartupRunning)
        {
            return;
        }

        _startInProgress = true;
        _protectionStartPending = true;
        FuelGauge.BeginPowerSurge();
        StartServiceButton.IsEnabled = false;
        StartServiceButton.Content = L("GuardStarting");
        ShowGuardStatus("Запуск защиты (симуляция)…", _warnBrush);

        var confirmed = false;
        try
        {
            // Намеренная задержка ответа службы, близкая к реальной системе.
            await Task.Delay(PassiveStartDelayMs);
            _passiveSimulator.SetProtectionActive(true);

            RenderSnapshot(_passiveSimulator.CreateSnapshot());
            confirmed = true;
        }
        finally
        {
            _startInProgress = false;
            StartServiceButton.IsEnabled = true;
            StartServiceButton.Content = L("GuardStartButton");

            if (!confirmed)
            {
                _protectionStartPending = false;
                FuelGauge.EndPowerSurge();
            }
        }

        if (confirmed)
        {
            await RunProtectionStartupSequenceAsync();
        }
    }

    private async void DevPowerSurge_Click(object sender, RoutedEventArgs e)
    {
        if (!IsPassiveSimulation || _protectionStartupRunning)
        {
            return;
        }

        DevPowButton.IsEnabled = false;
        try
        {
            await RunDevPowerSurgeOnceAsync();
        }
        finally
        {
            DevPowButton.IsEnabled = IsPassiveSimulation && !_protectionStartupRunning;
        }
    }

    /// <summary>Готовит passive-симуляцию к автопрогону <c>--demo-pow</c>: исходное состояние без защиты.</summary>
    internal void PrepareDevPowerSurgeDemo()
    {
        if (!_devMode || !IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.SetProtectionActive(false);
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
        UpdateProtectionIndicators();
    }

    /// <summary>Автопрогон демо: несколько последовательных запусков с паузой и сбросом между ними.</summary>
    internal async Task RunDevPowerSurgeDemoAsync(int runs)
    {
        if (!_devMode || runs <= 0 || !IsPassiveSimulation)
        {
            return;
        }

        for (var i = 0; i < runs; i++)
        {
            if (i > 0)
            {
                await Task.Delay(DemoPowBetweenRunsPauseMs);
            }

            await RunDevPowerSurgeOnceAsync();
        }
    }

    private async Task RunDevPowerSurgeOnceAsync()
    {
        if (!_devMode || !IsPassiveSimulation || _protectionStartupRunning)
        {
            return;
        }

        await ResetPassiveProtectionForDemoAsync();
        await StartPassiveProtectionAsync();
    }

    private async Task ResetPassiveProtectionForDemoAsync()
    {
        if (!IsPassiveSimulation)
        {
            return;
        }

        _poweredOffVisual = false;
        var wasActive = IsProtectionActive();

        _passiveSimulator.SetProtectionActive(false);
        RenderSnapshot(_passiveSimulator.CreateSnapshot());

        if (wasActive)
        {
            // Обратная перестройка layout должна завершиться до старта нового прогона.
            await Task.Delay(DemoPowResetSettleMs);
        }
        else
        {
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Render);
        }
    }

    /// <summary>Трей: «Остановить защиту (passive)» - вернуть симуляцию в паузу без перезапуска.</summary>
    internal void DevStopPassiveProtection()
    {
        if (!IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.SetProtectionActive(false);
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

    /// <summary>Трей: «Сбросить temp (passive)» - чистое состояние симуляции в %TEMP%.</summary>
    internal void DevResetPassiveState()
    {
        if (!IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.ResetAll();
        UpdateDevToolbarState();
        RenderSnapshot(_passiveSimulator.CreateSnapshot());
    }

#else
    private const bool IsPassiveSimulation = false;

    internal event EventHandler? DevRunModeChanged
    {
        add { }
        remove { }
    }

    internal bool IsPassiveDevMode => false;

    private void InitializeDevMode()
    {
        DevToolbarPanel.Visibility = Visibility.Collapsed;
        DevModeSwitchPanel.Visibility = Visibility.Collapsed;
    }

    private void DevModeOption_Checked(object sender, RoutedEventArgs e)
    {
    }

    private void DevSimGame_Checked(object sender, RoutedEventArgs e)
    {
    }

    private void DevSimGame_Unchecked(object sender, RoutedEventArgs e)
    {
    }

    private void DevBlockGrace_Click(object sender, RoutedEventArgs e)
    {
    }

    private void DevBurnSegment_Click(object sender, RoutedEventArgs e)
    {
    }

    private void DevUnlock_Click(object sender, RoutedEventArgs e)
    {
    }

    private void DevPowerSurge_Click(object sender, RoutedEventArgs e)
    {
    }

    private void DevOnboarding_Click(object sender, RoutedEventArgs e)
    {
    }

    internal void PrepareDevPowerSurgeDemo()
    {
    }

    internal Task RunDevPowerSurgeDemoAsync(int runs) => Task.CompletedTask;

    internal void DevStopPassiveProtection()
    {
    }

    internal void DevResetPassiveState()
    {
    }
#endif

    private UiSettings GetAudioSettings() =>
#if DEBUG
        IsPassiveSimulation ? _passiveSimulator.AudioSettings : _settingsStore.Current;
#else
        _settingsStore.Current;
#endif

    private void UpdateAudioSettings(Action<UiSettings> mutate)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            _passiveSimulator.UpdateAudio(mutate);
            return;
        }
#endif

        _settingsStore.Update(mutate);
    }
}
