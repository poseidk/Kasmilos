using System.IO;
using System.Windows;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;

namespace Kasmilos.UiAgent;

/// <summary>
/// Dev-режим: переключатель active/passive, dev-панель в футере и пассивная UI-симуляция,
/// которая не трогает CoreService, named pipe, службы Windows и ProgramData.
/// </summary>
public partial class MainWindow
{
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

        _unlockStatusUntil = DateTimeOffset.MinValue;
        MaintenanceCountdownText.Visibility = Visibility.Collapsed;

#if DEV_KILLSWITCH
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
            gameDay: "-");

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
            DevBurnSegmentButton.IsEnabled = passive;
            DevUnlockButton.IsEnabled = passive;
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

    /// <summary>
    /// «Запустить» в passive: короткая асинхронная пауза, затем защита включается
    /// и запускается та же двухфазная анимация сжатия карточки, что и с живой службой.
    /// </summary>
    private async Task StartPassiveProtectionAsync()
    {
        _startInProgress = true;
        StartServiceButton.IsEnabled = false;
        StartServiceButton.Content = L("GuardStarting");
        ShowGuardStatus("Запуск защиты (симуляция)…", _warnBrush);

        try
        {
            await Task.Delay(170);
            _passiveSimulator.SetProtectionActive(true);

            RenderSnapshot(_passiveSimulator.CreateSnapshot());
        }
        finally
        {
            _startInProgress = false;
            StartServiceButton.IsEnabled = true;
            StartServiceButton.Content = L("GuardStartButton");
            UpdateProtectionIndicators();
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

    private UiSettings GetAudioSettings() =>
        IsPassiveSimulation ? _passiveSimulator.AudioSettings : _settingsStore.Current;

    private void UpdateAudioSettings(Action<UiSettings> mutate)
    {
        if (IsPassiveSimulation)
        {
            _passiveSimulator.UpdateAudio(mutate);
            return;
        }

        _settingsStore.Update(mutate);
    }
}
