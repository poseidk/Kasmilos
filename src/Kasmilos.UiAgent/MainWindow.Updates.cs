using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Kasmilos.Shared;
using Kasmilos.UiAgent.Services;
using Brush = System.Windows.Media.Brush;

namespace Kasmilos.UiAgent;

/// <summary>
/// Вкладка «Обновления»: состояние версии, карточка релиза, прогресс/верификация,
/// автопроверка при запуске, dev-панель тестовых состояний и кнопка критического обновления.
/// </summary>
public partial class MainWindow
{
    private const int UpdateVerifyDotsIntervalMs = 320;
    private static readonly TimeSpan UpdateAutoCheckInterval = TimeSpan.FromDays(3);

    private readonly Brush _textPrimaryBrush;
    private readonly Brush _surfaceBaseBrush;
    private readonly Brush _controlBgBrush;
    private readonly Brush _onDangerBrush;
    private readonly DispatcherTimer _updateVerifyDotsTimer;
    private readonly DispatcherTimer _updateActionTimer;

    private readonly UpdateChecker _updateChecker = new();

    private UpdateStateSnapshot? _updateState;
    private UpdateStateSnapshot? _localUpdateState;
    private bool _updateDirectCheckInProgress;
    private DateTimeOffset _updateCheckCooldownUntilUtc = DateTimeOffset.MinValue;
#if DEBUG
    private UpdateStateSnapshot? _devUpdateState;
#endif
    private string? _lastUpdateRenderSignature;
    private string _lastUpdateReleaseKey = string.Empty;
    private UpdateStatus? _lastRenderedUpdateStatus;
    private bool _updateInfoExpanded;
    private bool _updateAutoCheckAttempted;
    private int _updateVerifyingDotCount = 1;
    private int _lastUpdateProgressPercent;

    private TextBlock? _criticalUpdateGlyph;
    private bool _criticalUpdatePulseActive;

    private void InitializeUpdatesUi()
    {
        CleanupStaleUpdateCache();
        _lastUpdateRenderSignature = null;
        RenderUpdatesIfChanged(force: true);

        CriticalUpdateButton.Loaded += (_, _) =>
        {
            if (CriticalUpdateBadge.Visibility == Visibility.Visible)
            {
                EnsureCriticalUpdateGlyph();
                StartCriticalUpdatePulse();
            }
        };
    }

    private void OnUpdateStateReceived(object? sender, UpdateStateSnapshot state)
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            return;
        }
#endif

        Dispatcher.InvokeAsync(() => ApplyCoreUpdateState(state));
    }

    private void ApplyCoreUpdateState(UpdateStateSnapshot state)
    {
#if DEBUG
        if (IsPassiveSimulation || _devUpdateState is not null)
        {
            return;
        }
#endif

        var previousStatus = _updateState?.Status;
        var previousLastCheckUtc = _updateState?.LastCheckUtc;
        _updateState = state;
        SyncUpdateCacheFromCoreState(state, previousStatus, previousLastCheckUtc);

        var releaseKey = BuildUpdateReleaseKey(state.AvailableUpdate);
        if (!string.Equals(releaseKey, _lastUpdateReleaseKey, StringComparison.Ordinal))
        {
            _lastUpdateReleaseKey = releaseKey;
            _updateInfoExpanded = false;
        }

        var checkCompleted = previousStatus == UpdateStatus.Checking && state.Status != UpdateStatus.Checking;
        if (checkCompleted)
        {
            _updateCheckCooldownUntilUtc = DateTimeOffset.UtcNow + UpdateCachePolicy.ActionWindow;
        }

        RenderUpdatesIfChanged(force: false);

        if (checkCompleted)
        {
            PlayUpdatesTabRefreshAnimation();
        }

        MaybeAutoCheckUpdates(state);
    }

    private void MaybeAutoCheckUpdates(UpdateStateSnapshot state)
    {
        if (_updateAutoCheckAttempted || !_connected
#if DEBUG
            || _devMode || IsPassiveSimulation
#endif
            )
        {
            return;
        }

        _updateAutoCheckAttempted = true;
        var lastCheck = state.LastCheckUtc;
        var due = lastCheck is null || DateTimeOffset.UtcNow - lastCheck.Value >= UpdateAutoCheckInterval;
        if (due)
        {
            _ = _pipeClient.SendCheckUpdatesAsync(manual: false);
        }
    }

    private UpdateStateSnapshot GetDisplayedUpdateState()
    {
#if DEBUG
        if (_devUpdateState is not null)
        {
            return _devUpdateState;
        }

        if (IsPassiveSimulation)
        {
            return _passiveSimulator.CreateUpdateState(GetAppVersionText());
        }
#endif

        var state = _localUpdateState ?? _updateState ?? new UpdateStateSnapshot
        {
            CurrentVersion = GetAppVersionText(),
            Status = UpdateStatus.Idle
        };

        return MergeUpdateCache(state);
    }

    private UpdateStateSnapshot MergeUpdateCache(UpdateStateSnapshot state)
    {
        var cache = _settingsStore.Current.UpdateCache;
        if (cache is null)
        {
            return state;
        }

        var currentVersion = string.IsNullOrWhiteSpace(state.CurrentVersion)
            ? GetAppVersionText()
            : state.CurrentVersion;

        var cachedRelease = cache.HasRelease && UpdateCachePolicy.IsNewer(cache.Version, currentVersion)
            ? cache.ToReleaseInfo()
            : null;

        var coreRelease = state.AvailableUpdate;
        var useCachedRelease = cachedRelease is not null
            && (coreRelease is null || UpdateCachePolicy.IsNewer(cachedRelease.Version, coreRelease.Version));
        var release = useCachedRelease ? cachedRelease : coreRelease;

        var lastCheckUtc = state.LastCheckUtc;
        if (cache.LastUpdateCheckUtc is { } cachedCheckUtc
            && (lastCheckUtc is null || cachedCheckUtc > lastCheckUtc.Value))
        {
            lastCheckUtc = cachedCheckUtc;
        }

        if (ReferenceEquals(release, coreRelease) && lastCheckUtc == state.LastCheckUtc)
        {
            return state;
        }

        return new UpdateStateSnapshot
        {
            CurrentVersion = state.CurrentVersion,
            Status = state.Status,
            ProgressPercent = state.ProgressPercent,
            AvailableUpdate = release,
            IsGameRunning = state.IsGameRunning,
            ErrorCode = state.ErrorCode,
            ErrorMessage = state.ErrorMessage,
            LastCheckUtc = lastCheckUtc
        };
    }

    private void CleanupStaleUpdateCache()
    {
#if DEBUG
        if (IsPassiveSimulation)
        {
            return;
        }
#endif

        var existing = _settingsStore.Current.UpdateCache;
        if (existing is null)
        {
            return;
        }

        var desired = UpdateCachePolicy.ClearStale(existing, GetAppVersionText());
        if (!UpdateCachePolicy.AreEqual(existing, desired))
        {
            _settingsStore.Update(settings => settings.UpdateCache = desired?.Clone());
        }
    }

    private void SyncUpdateCacheFromCoreState(
        UpdateStateSnapshot state,
        UpdateStatus? previousStatus,
        DateTimeOffset? previousLastCheckUtc)
    {
        var currentVersion = string.IsNullOrWhiteSpace(state.CurrentVersion)
            ? GetAppVersionText()
            : state.CurrentVersion;
        var existing = _settingsStore.Current.UpdateCache;
        var desired = existing;

        if (state.AvailableUpdate is { } release && UpdateCachePolicy.IsNewer(release.Version, currentVersion))
        {
            desired = UpdateCachePolicy.ApplyRelease(
                existing,
                release,
                currentVersion,
                state.LastCheckUtc ?? existing?.LastUpdateCheckUtc);
        }
        else if (existing is not null)
        {
            if (UpdateCachePolicy.IsInstalledOrStale(existing, currentVersion))
            {
                desired = null;
            }
            else if (state.LastCheckUtc is { } lastCheckUtc)
            {
                var checkObserved = previousStatus == UpdateStatus.Checking
                    || (previousLastCheckUtc is not null && lastCheckUtc > previousLastCheckUtc.Value);

                if (existing.HasRelease)
                {
                    if (checkObserved
                        && state.Status == UpdateStatus.Idle
                        && state.AvailableUpdate is null)
                    {
                        desired = new UpdateCache { LastUpdateCheckUtc = lastCheckUtc };
                    }
                    else if (existing.LastUpdateCheckUtc is null && checkObserved)
                    {
                        var copy = existing.Clone();
                        copy.LastUpdateCheckUtc = lastCheckUtc;
                        desired = copy;
                    }
                }
                else if (existing.LastUpdateCheckUtc is null || lastCheckUtc > existing.LastUpdateCheckUtc.Value)
                {
                    desired = new UpdateCache { LastUpdateCheckUtc = lastCheckUtc };
                }
            }
        }
        else if (state.LastCheckUtc is { } lastCheckUtc && state.AvailableUpdate is null)
        {
            desired = new UpdateCache { LastUpdateCheckUtc = lastCheckUtc };
        }

        if (!UpdateCachePolicy.AreEqual(existing, desired))
        {
            _settingsStore.Update(settings => settings.UpdateCache = desired?.Clone());
        }
    }

    private bool CanCheckForUpdates(UpdateStateSnapshot state, DateTimeOffset nowUtc, bool busy) =>
        UpdateCachePolicy.CanCheckForUpdates(state.LastCheckUtc, nowUtc, busy)
        && nowUtc >= _updateCheckCooldownUntilUtc;

    private void RenderUpdatesIfChanged(bool force)
    {
        var state = GetDisplayedUpdateState();
        var signature = BuildUpdateRenderSignature(state);
        if (!force && string.Equals(signature, _lastUpdateRenderSignature, StringComparison.Ordinal))
        {
            return;
        }

        _lastUpdateRenderSignature = signature;
        RenderUpdatesState(state);
    }

    private string BuildUpdateRenderSignature(UpdateStateSnapshot state)
    {
        var release = state.AvailableUpdate;
        var currentVersion = string.IsNullOrWhiteSpace(state.CurrentVersion)
            ? GetAppVersionText()
            : state.CurrentVersion;
        var nowUtc = DateTimeOffset.UtcNow;
        var busy = state.Status is UpdateStatus.Checking
            or UpdateStatus.Downloading
            or UpdateStatus.Verifying
            or UpdateStatus.Installing;
        var gameBlocked = state.IsGameRunning || state.Status == UpdateStatus.WaitingForGameExit;

        return string.Join(
            '|',
            state.CurrentVersion,
            state.Status,
            state.ProgressPercent,
            state.IsGameRunning,
            state.ErrorCode ?? string.Empty,
            state.ErrorMessage ?? string.Empty,
            release?.Version ?? string.Empty,
            release?.Severity ?? string.Empty,
            ResolveUpdateSummary(release),
            _updateInfoExpanded ? "1" : "0",
            UpdateCachePolicy.CanUpdate(release, currentVersion, state.LastCheckUtc, nowUtc, busy, gameBlocked)
                ? "u1"
                : "u0",
            CanCheckForUpdates(state, nowUtc, busy) ? "c1" : "c0",
            state.LastCheckUtc?.UtcTicks.ToString() ?? string.Empty,
            LocalizationManager.Current.CurrentLanguage);
    }

    private void RenderUpdatesState(UpdateStateSnapshot state)
    {
        var release = state.AvailableUpdate;
        var hasUpdate = release is not null;
        var currentVersion = string.IsNullOrWhiteSpace(state.CurrentVersion)
            ? GetAppVersionText()
            : state.CurrentVersion;

        CurrentVersionText.Text = FormatVersionLabel(currentVersion);
        var isOutdated = IsOutdatedUpdate(release);
        if (isOutdated)
        {
            ApplyUpdatePill(
                CurrentVersionStatusPill,
                CurrentVersionStatusText,
                UpdatePillKind.Gray,
                L("SettingsUpdatesOutdatedPill"));
            CurrentVersionSubtitleText.Text = L("SettingsUpdatesOutdatedNote");
        }
        else
        {
            ApplyUpdatePill(
                CurrentVersionStatusPill,
                CurrentVersionStatusText,
                UpdatePillKind.White,
                L("SettingsUpdatesActualPill"));
            CurrentVersionSubtitleText.Text = L("SettingsUpdatesUpToDate");
        }

        AvailableUpdateCard.Visibility = hasUpdate ? Visibility.Visible : Visibility.Collapsed;

        if (state.Status == UpdateStatus.Verifying && _lastRenderedUpdateStatus != UpdateStatus.Verifying)
        {
            _updateVerifyingDotCount = 1;
        }

        _lastRenderedUpdateStatus = state.Status;

        if (release is not null)
        {
            AvailableUpdateVersionText.Text = FormatVersionLabel(release.Version);
            switch (release.Severity?.Trim().ToLowerInvariant())
            {
                case UpdateSeverities.Critical:
                    ApplyUpdatePill(
                        AvailableUpdateStatusPill,
                        AvailableUpdateStatusText,
                        UpdatePillKind.Red,
                        L("SettingsUpdatesCriticalPill"));
                    break;

                case UpdateSeverities.Major:
                    ApplyUpdatePill(
                        AvailableUpdateStatusPill,
                        AvailableUpdateStatusText,
                        UpdatePillKind.White,
                        L("SettingsUpdatesActualPill"));
                    break;

                default:
                    ApplyUpdatePill(
                        AvailableUpdateStatusPill,
                        AvailableUpdateStatusText,
                        UpdatePillKind.Gray,
                        L("SettingsUpdatesOptionalPill"));
                    break;
            }

            RenderAvailableUpdateBody(state, release);
        }
        else
        {
            _lastUpdateProgressPercent = 0;
        }

        var hasUpdateError = state.Status == UpdateStatus.Error;
        UpdateCheckErrorText.Visibility = hasUpdateError ? Visibility.Visible : Visibility.Collapsed;
        if (hasUpdateError)
        {
            UpdateCheckErrorText.Text = ResolveUpdateErrorText(state.ErrorCode);
        }

        var busy = state.Status is UpdateStatus.Checking
            or UpdateStatus.Downloading
            or UpdateStatus.Verifying
            or UpdateStatus.Installing;
        var gameBlocked = state.IsGameRunning || state.Status == UpdateStatus.WaitingForGameExit;
        var nowUtc = DateTimeOffset.UtcNow;
        var canUpdate = UpdateCachePolicy.CanUpdate(
            release,
            currentVersion,
            state.LastCheckUtc,
            nowUtc,
            busy,
            gameBlocked);
        var canCheck = CanCheckForUpdates(state, nowUtc, busy);

        CheckUpdatesButton.IsEnabled = canCheck;
        UpdateNowButton.IsEnabled = canUpdate;

        UpdateCriticalUpdateButton(release);

        if (hasUpdate && state.Status == UpdateStatus.Verifying && !_updateInfoExpanded)
        {
            StartUpdateVerifyDotsTimer();
        }
        else
        {
            StopUpdateVerifyDotsTimer();
        }
    }

    private void RenderAvailableUpdateBody(UpdateStateSnapshot state, UpdateReleaseInfo release)
    {
        var summary = ResolveUpdateSummary(release);
        if (string.IsNullOrWhiteSpace(summary))
        {
            summary = L("SettingsUpdatesNoSummary");
        }

        UpdateSummaryText.Text = summary;

        if (_updateInfoExpanded)
        {
            ShowUpdateSummary();
            return;
        }

        if (state.IsGameRunning || state.Status == UpdateStatus.WaitingForGameExit)
        {
            ShowUpdateStatusText(L("SettingsUpdatesGameRunning"));
            return;
        }

        if (state.Status == UpdateStatus.Downloading)
        {
            ShowUpdateProgress(state.ProgressPercent);
            return;
        }

        if (state.Status == UpdateStatus.Verifying)
        {
            ShowUpdateStatusText(BuildVerifyingText());
            return;
        }

        ShowUpdateSummary();
    }

    private void ShowUpdateSummary()
    {
        UpdateStatusBlockText.BeginAnimation(OpacityProperty, null);
        UpdateStatusBlockText.Opacity = 1;
        UpdateSummaryText.Visibility = Visibility.Visible;
        UpdateProgressPanel.Visibility = Visibility.Collapsed;
        UpdateStatusBlockText.Visibility = Visibility.Collapsed;
    }

    private void ShowUpdateProgress(int percent)
    {
        _lastUpdateProgressPercent = Math.Clamp(percent, 0, 100);
        UpdateProgressPercentText.Text = $"{_lastUpdateProgressPercent}%";
        UpdateStatusBlockText.BeginAnimation(OpacityProperty, null);
        UpdateStatusBlockText.Opacity = 1;
        UpdateSummaryText.Visibility = Visibility.Collapsed;
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateStatusBlockText.Visibility = Visibility.Collapsed;
        UpdateProgressFillWidth();
        Dispatcher.InvokeAsync(UpdateProgressFillWidth, DispatcherPriority.Loaded);
    }

    private void ShowUpdateStatusText(string text)
    {
        UpdateStatusBlockText.BeginAnimation(OpacityProperty, null);
        UpdateStatusBlockText.Text = text;
        UpdateStatusBlockText.Opacity = 1;
        UpdateSummaryText.Visibility = Visibility.Collapsed;
        UpdateProgressPanel.Visibility = Visibility.Collapsed;
        UpdateStatusBlockText.Visibility = Visibility.Visible;
    }

    private string BuildVerifyingText() =>
        L("SettingsUpdatesVerifying") + new string('.', Math.Clamp(_updateVerifyingDotCount, 1, 3));

    private void StartUpdateVerifyDotsTimer()
    {
        if (!_updateVerifyDotsTimer.IsEnabled)
        {
            _updateVerifyDotsTimer.Start();
        }
    }

    private void StopUpdateVerifyDotsTimer()
    {
        if (_updateVerifyDotsTimer is not null && _updateVerifyDotsTimer.IsEnabled)
        {
            _updateVerifyDotsTimer.Stop();
        }
    }

    private void OnUpdateVerifyDotsTick()
    {
        if (!IsUpdatesTabVisible())
        {
            StopUpdateVerifyDotsTimer();
            return;
        }

        var state = GetDisplayedUpdateState();
        if (state.AvailableUpdate is null
            || state.Status != UpdateStatus.Verifying
            || _updateInfoExpanded
            || UpdateStatusBlockText.Visibility != Visibility.Visible)
        {
            StopUpdateVerifyDotsTimer();
            return;
        }

        _updateVerifyingDotCount = _updateVerifyingDotCount >= 3 ? 1 : _updateVerifyingDotCount + 1;
        UpdateStatusBlockText.Text = BuildVerifyingText();
        UpdateStatusBlockText.BeginAnimation(OpacityProperty, null);
        UpdateStatusBlockText.Opacity = 0.55;
        UpdateStatusBlockText.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.55, 1, TimeSpan.FromMilliseconds(240))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            });
    }

    private bool IsUpdatesTabVisible() =>
        SettingsOverlay.Visibility == Visibility.Visible
        && SettingsUpdatesPanel.Visibility == Visibility.Visible;

    private void StartUpdateActionTimer()
    {
        if (!_updateActionTimer.IsEnabled)
        {
            _updateActionTimer.Start();
        }
    }

    private void StopUpdateActionTimer()
    {
        if (_updateActionTimer is not null && _updateActionTimer.IsEnabled)
        {
            _updateActionTimer.Stop();
        }
    }

    private void OnUpdateActionTimerTick()
    {
        if (!IsUpdatesTabVisible())
        {
            StopUpdateActionTimer();
            return;
        }

        RenderUpdatesIfChanged(force: false);
    }

    private void PlayUpdatesTabRefreshAnimation()
    {
        if (!IsUpdatesTabVisible())
        {
            return;
        }

        SlideSettingsTabElements(GetSettingsTabAnimatedElements(SettingsUpdatesPanel), 1);
    }

    private void UpdateProgressTrack_SizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateProgressFillWidth();

    private void UpdateProgressFillWidth()
    {
        if (UpdateProgressTrack is null || UpdateProgressFill is null)
        {
            return;
        }

        var trackWidth = UpdateProgressTrack.ActualWidth;
        UpdateProgressFill.Width = trackWidth <= 0
            ? 0
            : trackWidth * Math.Clamp(_lastUpdateProgressPercent, 0, 100) / 100d;
    }

    private void ApplyUpdatePill(Border pill, TextBlock text, UpdatePillKind kind, string label)
    {
        switch (kind)
        {
            case UpdatePillKind.White:
                pill.Background = _textPrimaryBrush;
                text.Foreground = _surfaceBaseBrush;
                break;

            case UpdatePillKind.Red:
                pill.Background = _dangerBrush;
                text.Foreground = _onDangerBrush;
                break;

            default:
                pill.Background = _controlBgBrush;
                text.Foreground = _textSecondaryBrush;
                break;
        }

        text.Text = label;
    }

    private static string ResolveUpdateSummary(UpdateReleaseInfo? release)
    {
        if (release?.Summary is null || release.Summary.Count == 0)
        {
            return string.Empty;
        }

        var codes = new[]
        {
            LocalizationManager.Current.CurrentLanguage,
            LocalizationManager.Current.EffectiveLanguage,
            LanguageConstants.English,
            LanguageConstants.Russian
        };

        foreach (var code in codes)
        {
            if (string.IsNullOrWhiteSpace(code))
            {
                continue;
            }

            foreach (var pair in release.Summary)
            {
                if (string.Equals(pair.Key, code, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(pair.Value))
                {
                    return pair.Value;
                }
            }
        }

        return release.Summary.Values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?? string.Empty;
    }

    private static string FormatVersionLabel(string? version)
    {
        var value = version?.Trim().TrimStart('v', 'V') ?? string.Empty;
        return value.Length == 0 ? "v?" : $"v{value}";
    }

    private static string BuildUpdateReleaseKey(UpdateReleaseInfo? release) =>
        release is null ? string.Empty : $"{release.Version}|{release.Severity}";

    private static bool IsOutdatedUpdate(UpdateReleaseInfo? release) =>
        release is not null
        && (string.Equals(release.Severity, UpdateSeverities.Major, StringComparison.OrdinalIgnoreCase)
            || string.Equals(release.Severity, UpdateSeverities.Critical, StringComparison.OrdinalIgnoreCase));

    private static bool IsUpdateCheckErrorCode(string? errorCode) =>
        string.IsNullOrWhiteSpace(errorCode)
        || string.Equals(errorCode, "check_failed", StringComparison.Ordinal)
        || errorCode.StartsWith("manifest_", StringComparison.Ordinal);

    private static string ResolveUpdateErrorText(string? errorCode)
    {
        if (string.Equals(errorCode, "manifest_signature_invalid", StringComparison.Ordinal))
        {
            return L("SettingsUpdatesSignatureFailed");
        }

        if (string.Equals(errorCode, "manifest_invalid", StringComparison.Ordinal))
        {
            return L("SettingsUpdatesManifestInvalid");
        }

        return L(IsUpdateCheckErrorCode(errorCode)
            ? "SettingsUpdatesCheckFailed"
            : "SettingsUpdatesUpdateFailed");
    }

    // ---- Кнопка критического обновления ----

    private void UpdateCriticalUpdateButton(UpdateReleaseInfo? release)
    {
        var show = release is not null
            && string.Equals(release.Severity, UpdateSeverities.Critical, StringComparison.OrdinalIgnoreCase);

        if (!show)
        {
            StopCriticalUpdatePulse();
            CriticalUpdateBadge.Visibility = Visibility.Collapsed;
            CriticalUpdateButton.Visibility = Visibility.Collapsed;
            return;
        }

        CriticalUpdateBadge.Visibility = Visibility.Visible;
        CriticalUpdateButton.Visibility = Visibility.Visible;
        EnsureCriticalUpdateGlyph();
        StartCriticalUpdatePulse();
    }

    private void EnsureCriticalUpdateGlyph()
    {
        if (_criticalUpdateGlyph is not null)
        {
            return;
        }

        CriticalUpdateButton.ApplyTemplate();
        _criticalUpdateGlyph = CriticalUpdateButton.Template.FindName(
            "CriticalUpdateGlyph", CriticalUpdateButton) as TextBlock;
    }

    private void StartCriticalUpdatePulse()
    {
        if (_criticalUpdatePulseActive)
        {
            return;
        }

        EnsureCriticalUpdateGlyph();
        if (_criticalUpdateGlyph is null)
        {
            return;
        }

        _criticalUpdatePulseActive = true;
        _criticalUpdateGlyph.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0.45, 1.0, TimeSpan.FromMilliseconds(1500))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            });
    }

    private void StopCriticalUpdatePulse()
    {
        if (!_criticalUpdatePulseActive)
        {
            return;
        }

        _criticalUpdatePulseActive = false;
        if (_criticalUpdateGlyph is not null)
        {
            _criticalUpdateGlyph.BeginAnimation(OpacityProperty, null);
            _criticalUpdateGlyph.Opacity = 1;
        }
    }

    // ---- Действия вкладки ----

    private void RefreshUpdatesPanel()
    {
        CleanupStaleUpdateCache();

#if DEBUG
        if (!IsPassiveSimulation && _connected)
#else
        if (_connected)
#endif
        {
            _ = _pipeClient.SendGetUpdateStateAsync();
        }

        _lastUpdateRenderSignature = null;
        RenderUpdatesIfChanged(force: true);
    }

    private void CheckUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        if (!CheckUpdatesButton.IsEnabled)
        {
            return;
        }

#if DEBUG
        if (IsPassiveSimulation)
        {
            _ = RunPassiveUpdateCheckAsync();
            return;
        }

        if (_devMode && _devUpdateState is not null)
        {
            _devUpdateState = null;
            _updateInfoExpanded = false;
            _lastUpdateReleaseKey = string.Empty;
            _lastRenderedUpdateStatus = null;
            _lastUpdateRenderSignature = null;
            RenderUpdatesIfChanged(force: true);
        }
#endif

        _ = RunDirectUpdateCheckAsync();
    }

    private async Task RunDirectUpdateCheckAsync()
    {
        if (_updateDirectCheckInProgress)
        {
            return;
        }

        _updateDirectCheckInProgress = true;
        var currentVersion = GetAppVersionText();
        var cached = _settingsStore.Current.UpdateCache;
        var cachedRelease = cached is { HasRelease: true }
            && UpdateCachePolicy.IsNewer(cached.Version, currentVersion)
            ? cached.ToReleaseInfo()
            : null;

        try
        {
            _localUpdateState = new UpdateStateSnapshot
            {
                CurrentVersion = currentVersion,
                Status = UpdateStatus.Checking,
                AvailableUpdate = cachedRelease,
                LastCheckUtc = cached?.LastUpdateCheckUtc
            };
            _lastUpdateRenderSignature = null;
            RenderUpdatesIfChanged(force: true);

            UpdateCheckResult result;
            try
            {
                result = await _updateChecker.CheckForUpdatesAsync(currentVersion);
            }
            catch (Exception ex)
            {
                result = UpdateCheckResult.Failed("check_failed", ex.Message);
            }

            if (result.Success)
            {
                var nowUtc = DateTimeOffset.UtcNow;
                ApplyLocalUpdateCheckSuccess(result.Release, currentVersion, nowUtc);
                _updateCheckCooldownUntilUtc = nowUtc + UpdateCachePolicy.ActionWindow;

                var release = result.Release ?? cachedRelease;
                var releaseKey = BuildUpdateReleaseKey(release);
                if (!string.Equals(releaseKey, _lastUpdateReleaseKey, StringComparison.Ordinal))
                {
                    _lastUpdateReleaseKey = releaseKey;
                    _updateInfoExpanded = false;
                }

                _localUpdateState = new UpdateStateSnapshot
                {
                    CurrentVersion = currentVersion,
                    Status = result.Release is not null ? UpdateStatus.Available : UpdateStatus.Idle,
                    AvailableUpdate = result.Release,
                    LastCheckUtc = nowUtc
                };
                _lastRenderedUpdateStatus = null;
                _lastUpdateRenderSignature = null;
                RenderUpdatesIfChanged(force: true);
                PlayUpdatesTabRefreshAnimation();
            }
            else
            {
                _localUpdateState = new UpdateStateSnapshot
                {
                    CurrentVersion = currentVersion,
                    Status = UpdateStatus.Error,
                    AvailableUpdate = cachedRelease,
                    ErrorCode = result.ErrorCode ?? "check_failed",
                    ErrorMessage = result.ErrorMessage,
                    LastCheckUtc = cached?.LastUpdateCheckUtc
                };
                _lastUpdateRenderSignature = null;
                RenderUpdatesIfChanged(force: true);
            }
        }
        finally
        {
            _updateDirectCheckInProgress = false;
        }
    }

    private void ApplyLocalUpdateCheckSuccess(
        UpdateReleaseInfo? release,
        string currentVersion,
        DateTimeOffset nowUtc)
    {
        var existing = _settingsStore.Current.UpdateCache;
        UpdateCache desired;

        if (release is not null && UpdateCachePolicy.IsNewer(release.Version, currentVersion))
        {
            if (existing is { HasRelease: true }
                && !UpdateCachePolicy.IsNewer(release.Version, existing.Version))
            {
                desired = existing.Clone();
                desired.LastUpdateCheckUtc = nowUtc;
            }
            else
            {
                desired = UpdateCache.FromRelease(release, nowUtc);
            }
        }
        else
        {
            desired = new UpdateCache { LastUpdateCheckUtc = nowUtc };
        }

        _settingsStore.Update(settings => settings.UpdateCache = desired.Clone());
    }

#if DEBUG
    private async Task RunPassiveUpdateCheckAsync()
    {
        if (!IsPassiveSimulation || !CheckUpdatesButton.IsEnabled)
        {
            return;
        }

        _devUpdateState = null;
        _updateInfoExpanded = false;
        _lastUpdateReleaseKey = string.Empty;
        _lastRenderedUpdateStatus = null;

        var currentVersion = GetAppVersionText();
        _passiveSimulator.BeginSimulatedUpdateCheck(currentVersion);
        _lastUpdateRenderSignature = null;
        RenderUpdatesIfChanged(force: true);

        // Короткая имитация сетевой проверки, чтобы состояние Checking было видно в UI.
        await Task.Delay(350);
        if (!IsPassiveSimulation)
        {
            return;
        }

        _passiveSimulator.CompleteSimulatedUpdateCheck(currentVersion);
        _updateCheckCooldownUntilUtc = DateTimeOffset.UtcNow + UpdateCachePolicy.ActionWindow;
        _lastUpdateReleaseKey = string.Empty;
        _lastRenderedUpdateStatus = null;
        _lastUpdateRenderSignature = null;
        RenderUpdatesIfChanged(force: true);
        PlayUpdatesTabRefreshAnimation();
    }
#endif

    private void UpdateNow_Click(object sender, RoutedEventArgs e)
    {
        if (!UpdateNowButton.IsEnabled)
        {
            return;
        }

#if DEBUG
        if (_devMode && _devUpdateState is not null)
        {
            return;
        }
#endif

        if (!_connected)
        {
            return;
        }

        _ = _pipeClient.SendStartUpdateAsync();
        UpdateNowButton.IsEnabled = false;
    }

    private void UpdateInfoButton_Click(object sender, RoutedEventArgs e)
    {
        _updateInfoExpanded = !_updateInfoExpanded;
        RenderUpdatesIfChanged(force: true);
    }

    private void CriticalUpdateButton_Click(object sender, RoutedEventArgs e) =>
        OpenSettings(openUpdatesTab: true);

    // ---- Dev-панель тестовых состояний ----

#if DEBUG
    private void UpdatesDevState_Checked(object sender, RoutedEventArgs e)
    {
        if (!_devMode || sender is not FrameworkElement { Tag: string tag })
        {
            return;
        }

        ApplyDevUpdateState(tag);
    }

    private void ApplyDevUpdateState(string stateName)
    {
        var state = CreateDevUpdateState(stateName);
        _devUpdateState = state;
        _updateInfoExpanded = false;
        _lastUpdateReleaseKey = BuildUpdateReleaseKey(state.AvailableUpdate);
        _lastUpdateRenderSignature = null;
        _lastRenderedUpdateStatus = null;
        RenderUpdatesIfChanged(force: true);
    }

    private UpdateStateSnapshot CreateDevUpdateState(string stateName)
    {
        var current = GetAppVersionText();
        var optionalSummary = new Dictionary<string, string>
        {
            ["ru"] = "Улучшена стабильность и исправлены мелкие ошибки.",
            ["en"] = "Improved stability and minor bug fixes."
        };
        var majorSummary = new Dictionary<string, string>
        {
            ["ru"] = "Обновленный интерфейс расписания и ускоренный поиск игр.",
            ["en"] = "Updated schedule UI and faster game detection."
        };
        var criticalSummary = new Dictionary<string, string>
        {
            ["ru"] = "Критическое исправление безопасности. Рекомендуется установить как можно скорее.",
            ["en"] = "Critical security fix. Recommended to install as soon as possible."
        };

        static UpdateReleaseInfo Release(string version, string severity, Dictionary<string, string> summary) =>
            new()
            {
                Version = version,
                Severity = severity,
                Summary = new Dictionary<string, string>(summary)
            };

        switch (stateName.Trim().ToLowerInvariant())
        {
            case "optional":
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.Available,
                    AvailableUpdate = Release("1.1.0", UpdateSeverities.Optional, optionalSummary)
                };

            case "major":
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.Available,
                    AvailableUpdate = Release("1.2.0", UpdateSeverities.Major, majorSummary)
                };

            case "critical":
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.Available,
                    AvailableUpdate = Release("1.0.1", UpdateSeverities.Critical, criticalSummary)
                };

            case "dl":
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.Downloading,
                    ProgressPercent = 64,
                    AvailableUpdate = Release("1.1.0", UpdateSeverities.Optional, optionalSummary)
                };

            case "chk":
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.Verifying,
                    ProgressPercent = 100,
                    AvailableUpdate = Release("1.1.0", UpdateSeverities.Optional, optionalSummary)
                };

            case "game":
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.WaitingForGameExit,
                    IsGameRunning = true,
                    AvailableUpdate = Release("1.1.0", UpdateSeverities.Optional, optionalSummary)
                };

            default:
                return new UpdateStateSnapshot
                {
                    CurrentVersion = current,
                    Status = UpdateStatus.Idle
                };
        }
    }
#else
    private void UpdatesDevState_Checked(object sender, RoutedEventArgs e)
    {
    }
#endif

    private enum UpdatePillKind
    {
        White,
        Gray,
        Red
    }
}
