using Kasmilos.Core.Services;
using Kasmilos.Shared;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Kasmilos.Core;

public sealed class Worker(
    ILogger<Worker> logger,
    TrustedClock clock,
    StateStore stateStore,
    GameDetector gameDetector,
    GameSessionTracker gameSessionTracker,
    PolicyEngine policyEngine,
    PipeServer pipeServer,
    ProcessEnforcer processEnforcer,
    IfeoBlocker ifeoBlocker,
    SessionLauncher sessionLauncher,
    SecurityHardener securityHardener,
    UpdateService updateService,
    IHostApplicationLifetime hostApplicationLifetime) : BackgroundService
{
    private static readonly long TickIntervalMs = 1000;
    private static readonly long StateSaveIntervalMs = (long)TimeSpan.FromSeconds(30).TotalMilliseconds;
    private static readonly long StatusLogIntervalMs = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
    private static readonly long UiAgentCheckIntervalMs = 2500;
    private static readonly long WatchdogCheckIntervalMs = 5000;
    private static readonly long IfeoForceSyncIntervalMs = 60_000;

    private const string UiAgentExecutableName = "Kasmilos.UiAgent.exe";
    private const string WatchdogExecutableName = "Kasmilos.Guard.exe";

    private readonly Dictionary<int, string> _loggedGames = [];

    // Grace expired before this tick: kill immediately, no soft close.
    private bool _graceExpired;
    private string? _ifeoSyncSignature;
    private long _lastIfeoForceSyncAt;
    private string? _uiAgentPath;
    private bool _uiAgentPathLogged;

#if DEBUG
    // Dev force-stop must not take UiAgent down: the finally block skips ShutdownAgent.
    private bool _skipAgentShutdownOnExit;
#endif

    // Once unlocking starts, the main loop leaves Watchdog alone.
    private bool _unlockStarted;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Kasmilos Core starting (stage 4: self-protection + guard + maintenance)");

        // Until the first valid NTP reply, time runs off a monotonic anchor so dual-boot
        // clock skew cannot move limits backwards.
        clock.InitializeMonotonicAnchor(policyEngine.State.LastVerifiedUtc);

        await clock.SyncWithNtpAsync(stoppingToken);
        LogStartupState();

        ApplyStartupSelfProtection();

        gameDetector.GameProcessStarted += OnGameProcessStarted;
        gameDetector.UpdateCustomRoots(policyEngine.ReadState(s => s.CustomGameRoots.ToList()));
        gameDetector.Start();

        foreach (var game in gameDetector.GetActiveGames())
        {
            logger.LogInformation("Game already running: PID={Pid} ({Path})", game.Pid, game.Path);
            _loggedGames[game.Pid] = game.Path;
            RememberGame(game.Path);
        }

        pipeServer.Start(stoppingToken);

        updateService.StateChanged += OnUpdateStateChanged;
        updateService.Start(stoppingToken);

        var lastTickUtc = clock.GetTrustedUtcNow();

        // All internal intervals are monotonic and independent of the system clock.
        var nextNtpSyncAt = Environment.TickCount64 + (long)clock.GetNextSyncDelay().TotalMilliseconds;
        var lastSaveAt = Environment.TickCount64;
        var lastStatusLogAt = Environment.TickCount64 - StatusLogIntervalMs;
        var lastUiAgentCheckAt = Environment.TickCount64 - UiAgentCheckIntervalMs;
        var lastWatchdogCheckAt = Environment.TickCount64 - WatchdogCheckIntervalMs;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(TickIntervalMs), stoppingToken);

                if (Environment.TickCount64 >= nextNtpSyncAt)
                {
                    if (await clock.SyncWithNtpAsync(stoppingToken))
                    {
                        logger.LogInformation("NTP resync OK, trusted UTC now {Now:O}", clock.GetTrustedUtcNow());
                    }

                    nextNtpSyncAt = Environment.TickCount64 + (long)clock.GetNextSyncDelay().TotalMilliseconds;
                    lastTickUtc = clock.GetTrustedUtcNow();
                }

                var nowUtc = clock.GetTrustedUtcNow();
                var delta = nowUtc - lastTickUtc;
                lastTickUtc = nowUtc;
                if (delta < TimeSpan.Zero)
                {
                    delta = TimeSpan.Zero;
                }

                var activeGames = gameDetector.GetActiveGames();
                var hasActiveGame = activeGames.Count > 0;

                updateService.Tick(hasActiveGame);

                // The primary session is tracked by PID every tick, so the timer does not
                // depend on a connected UiAgent.
                var session = gameSessionTracker.Update(activeGames);

                var result = policyEngine.Tick(
                    delta, hasActiveGame, pipeServer.IsClientAfk(), nowUtc, clock.IsNtpVerified, session.Game);

                if (result.MaintenanceUnlockDue)
                {
                    await HandleMaintenanceUnlockAsync();
                    break;
                }

#if DEBUG
                if (pipeServer.ConsumeDevForceStopRequest())
                {
                    await HandleDevForceStopAsync();
                    break;
                }
#endif

                if (pipeServer.IsUnlockStarted)
                {
                    // Emergency captcha accepted: do not reapply protection or restart Watchdog
                    // or UiAgent; PipeServer stops the application itself.
                    continue;
                }

                LogGameTransitions(activeGames);
                await LogPolicyEventsAsync(result, activeGames);

                if (hasActiveGame && Environment.TickCount64 - lastStatusLogAt >= StatusLogIntervalMs)
                {
                    LogStatus(activeGames, result);
                    lastStatusLogAt = Environment.TickCount64;
                }

                if (result.ShouldKillGames)
                {
                    // Active block period or already expired grace: kill immediately.
                    // The tick on which grace (daily or block) just ended gives the game
                    // 5 seconds for a soft close.
                    await processEnforcer.EnforceKill(
                        activeGames,
                        immediate: (result.IsCurrentlyBlocked && !result.BlockGraceExpired) || _graceExpired,
                        pids => pipeServer.SendSoftCloseAsync(pids),
                        pids => pipeServer.SendMinimizeAsync(pids));

                    _graceExpired = !result.IsCurrentlyBlocked;
                }
                else
                {
                    _graceExpired = false;
                }

                SyncIfeoHooks();

                if (!_unlockStarted && Environment.TickCount64 - lastWatchdogCheckAt >= WatchdogCheckIntervalMs)
                {
                    securityHardener.EnsureServiceRunning(LimiterConstants.WatchdogServiceName);
                    lastWatchdogCheckAt = Environment.TickCount64;
                }

                if (Environment.TickCount64 - lastUiAgentCheckAt >= UiAgentCheckIntervalMs)
                {
                    EnsureUiAgentRunning();
                    lastUiAgentCheckAt = Environment.TickCount64;
                }

                if (result.HasAnyEvent || result.ShouldKillGames || Environment.TickCount64 - lastSaveAt >= StateSaveIntervalMs)
                {
                    stateStore.Save(policyEngine.State);
                    lastSaveAt = Environment.TickCount64;
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            gameDetector.GameProcessStarted -= OnGameProcessStarted;
            updateService.StateChanged -= OnUpdateStateChanged;

            logger.LogInformation("Kasmilos Core stopping, saving state");
            stateStore.Save(policyEngine.State);

#if DEBUG
            if (!_skipAgentShutdownOnExit)
            {
                await pipeServer.SendShutdownAgentAsync();
            }
#else
            await pipeServer.SendShutdownAgentAsync();
#endif

            await pipeServer.StopAsync();
        }
    }

    private void OnUpdateStateChanged(UpdateStateSnapshot snapshot)
    {
        _ = pipeServer.BroadcastUpdateStateAsync(snapshot);
    }

    /// <summary>
    /// In production: clears a stale unlocking flag and applies self-protection
    /// (service DACL, SCM recovery, NTFS ACL, guardian task).
    /// </summary>
    private void ApplyStartupSelfProtection()
    {
        var productionService = WindowsServiceHelpers.IsWindowsService() && SecurityHardener.IsInstalledProductionPath();
        if (!productionService)
        {
            logger.LogInformation("Self-protection skipped (console/dev context)");
            return;
        }

        try
        {
            if (File.Exists(LimiterConstants.UnlockingFlagPath))
            {
                File.Delete(LimiterConstants.UnlockingFlagPath);
                logger.LogInformation("Removed stale unlocking flag {Path}", LimiterConstants.UnlockingFlagPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to remove stale unlocking flag {Path}", LimiterConstants.UnlockingFlagPath);
        }

        try
        {
            securityHardener.EnsureServiceParametersKey(LimiterConstants.CoreServiceName, locked: true);
            securityHardener.SetServiceProtection(LimiterConstants.CoreServiceName, locked: true);
            securityHardener.SetServiceProtection(LimiterConstants.WatchdogServiceName, locked: true);
            securityHardener.ConfigureServiceRecovery(LimiterConstants.CoreServiceName, enableAutoRestart: true);
            securityHardener.ConfigureServiceRecovery(LimiterConstants.WatchdogServiceName, enableAutoRestart: true);
            securityHardener.SetDirectoryProtection(
                LimiterConstants.InstallDirectory, LimiterConstants.DataDirectory, locked: true);

            var watchdogExePath = Path.Combine(AppContext.BaseDirectory, WatchdogExecutableName);
            securityHardener.EnsureGuardianTask(watchdogExePath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Startup self-protection failed");
        }
    }

    /// <summary>
    /// The 48-hour maintenance window expired: save state, clear IFEO, fully unlock and
    /// stop Watchdog, ask UiAgent to exit, and stop.
    /// </summary>
    private async Task HandleMaintenanceUnlockAsync()
    {
        logger.LogInformation("Maintenance unlock due: disabling protection and shutting down");
        _unlockStarted = true;

        stateStore.Save(policyEngine.State);
        IfeoBlocker.ClearAll(message => logger.LogInformation("{Message}", message));

        await securityHardener.ExecuteFullUnlockAndStopAsync(stopWatchdog: true, logger);

        await pipeServer.SendShutdownAgentAsync();
        hostApplicationLifetime.StopApplication();
    }

#if DEBUG
    /// <summary>
    /// Dev button: immediately removes protection and stops services without closing UiAgent.
    /// </summary>
    private async Task HandleDevForceStopAsync()
    {
        logger.LogWarning("Dev force-stop: disabling protection and stopping services");
        _unlockStarted = true;

        // UiAgent must stay alive, so the finally block skips ShutdownAgent.
        _skipAgentShutdownOnExit = true;

        stateStore.Save(policyEngine.State);
        IfeoBlocker.ClearAll(message => logger.LogInformation("{Message}", message));

        await securityHardener.ExecuteFullUnlockAndStopAsync(stopWatchdog: true, logger);

        hostApplicationLifetime.StopApplication();
    }
#endif

    private void LogStartupState()
    {
        var state = policyEngine.State;

        logger.LogInformation(
            "NTP verified: {Verified} (NTP UTC: {NtpUtc}, trusted now: {TrustedNow:O})",
            clock.IsNtpVerified,
            clock.NtpUtc?.ToString("O") ?? "n/a",
            clock.GetTrustedUtcNow());

        logger.LogInformation(
            "State: limit={Limit}min, played={Played:F0}s, grace={Grace:F0}s, gameDay={GameDay}, blockedPeriods={Blocked}, knownExes={Known}",
            state.DailyLimitMinutes,
            state.PlayedSecondsToday,
            state.GraceRemainingSeconds,
            state.CurrentGameDay,
            state.BlockedPeriods.Count,
            state.KnownGameExecutables.Count);

        if (state.PendingLimitMinutes is int pending)
        {
            logger.LogInformation("Pending limit change: {Minutes} min at {ApplyAt:O}", pending, state.PendingLimitApplyAtUtc);
        }
    }

    private void LogGameTransitions(IReadOnlyCollection<(int Pid, string Path)> activeGames)
    {
        foreach (var game in activeGames)
        {
            if (!_loggedGames.ContainsKey(game.Pid))
            {
                logger.LogInformation("Game started/entered: PID={Pid} ({Path})", game.Pid, game.Path);
            }

            _loggedGames[game.Pid] = game.Path;
        }

        var activePids = activeGames.Select(g => g.Pid).ToHashSet();
        foreach (var pid in _loggedGames.Keys.Where(pid => !activePids.Contains(pid)).ToList())
        {
            logger.LogInformation("Game exited/left: PID={Pid} ({Path})", pid, _loggedGames[pid]);
            _loggedGames.Remove(pid);
        }
    }

    private async Task LogPolicyEventsAsync(
        TickResult result,
        IReadOnlyCollection<(int Pid, string Path)> activeGames)
    {
        var grace = result.GraceRemainingSeconds;

        if (result.Warn60)
        {
            logger.LogWarning("60 minutes of game time remaining");
            await pipeServer.SendAlertAsync(AlertKinds.Warn60, grace);
        }

        if (result.Warn15)
        {
            logger.LogWarning("15 minutes of game time remaining");
            await pipeServer.SendAlertAsync(AlertKinds.Warn15, grace);
        }

        if (result.Warn5)
        {
            logger.LogWarning("5 minutes of game time remaining");
            await pipeServer.SendAlertAsync(AlertKinds.Warn5, grace);
        }

        if (result.Warn1Min)
        {
            logger.LogWarning("Daily limit reached, {Grace:F0} seconds to save the game", policyEngine.State.GraceRemainingSeconds);

            // Minimize all active games right away and show the central final-minute banner.
            await pipeServer.SendAlertAsync(AlertKinds.Warn1Min, grace);
            await pipeServer.SendMinimizeAsync(activeGames.Select(g => g.Pid).ToList());
        }

        if (result.PeriodBlocked)
        {
            logger.LogWarning("Blocked period is active until {EndsAt:O}", result.CurrentBlockEndsAtUtc);
            await pipeServer.SendAlertAsync(AlertKinds.PeriodBlocked, 0, null, result.CurrentBlockEndsAtUtc);
        }

        if (result.LimitReached)
        {
            logger.LogWarning("Grace period expired, forcing game shutdown");
            await pipeServer.SendAlertAsync(AlertKinds.LimitReached, 0, null, result.CurrentBlockEndsAtUtc);
        }
    }

    private void LogStatus(IReadOnlyCollection<(int Pid, string Path)> activeGames, TickResult result)
    {
        var minutes = Math.Max(result.RemainingSeconds, 0) / 60.0;
        logger.LogInformation(
            "Status: {Count} active game(s), remaining={Minutes:F1}min, grace={Grace:F0}s, blocked={Blocked}",
            activeGames.Count,
            minutes,
            result.GraceRemainingSeconds,
            result.IsCurrentlyBlocked);
    }

    /// <summary>
    /// New game process: remember its path, notify the UI on launch, and kill it
    /// immediately if a hard block is active.
    /// </summary>
    private void OnGameProcessStarted(int pid, string path)
    {
        try
        {
            if (LimiterConstants.IsAntiCheatProcess(path))
            {
                logger.LogDebug("Anti-cheat process ignored for hard block: PID={Pid} ({Path})", pid, path);
                return;
            }

            RememberGame(path);

            var gameName = Path.GetFileNameWithoutExtension(path);
            var blockEndsAtUtc = policyEngine.GetActiveBlockEndsAt(clock.GetTrustedUtcNow());
            var isLimitExhausted = policyEngine.ReadState(
                s => s.DailyLimitMinutes * 60.0 - s.PlayedSecondsToday <= 0 && s.GraceRemainingSeconds <= 0);

            if (blockEndsAtUtc is null && !isLimitExhausted)
            {
                _ = pipeServer.SendAlertAsync(AlertKinds.GameStarted, gameName: gameName);
                return;
            }

            var terminated = processEnforcer.KillImmediate(pid, path);
            logger.LogWarning(
                "Game started during hard block: PID={Pid} ({Path}), terminate {Result}",
                pid,
                path,
                terminated ? "succeeded" : "denied");

            _ = blockEndsAtUtc is { } blockEnd
                ? pipeServer.SendAlertAsync(AlertKinds.PeriodBlocked, 0, gameName, blockEnd)
                : pipeServer.SendAlertAsync(AlertKinds.LimitReached, 0, gameName);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to enforce hard block for PID={Pid} ({Path})", pid, path);
        }
    }

    private void RememberGame(string path)
    {
        if (LimiterConstants.IsAntiCheatProcess(path))
        {
            return;
        }

        if (!policyEngine.RememberKnownExecutable(path))
        {
            return;
        }

        logger.LogInformation("Known game executable remembered: {Path}", path);
        stateStore.Save(policyEngine.State);
    }

    /// <summary>
    /// Keeps IFEO hooks in sync with the current hard-block status.
    /// Keys are rewritten only when the status or the set of known executables changes.
    /// </summary>
    private void SyncIfeoHooks()
    {
        var (hardBlocked, knownExecutables) = policyEngine.ReadState(s =>
        {
            var remaining = s.DailyLimitMinutes * 60.0 - s.PlayedSecondsToday;
            var blocked = PolicyEngine.GetActiveBlockEndsAt(s, clock.GetTrustedUtcNow()) is not null
                || (remaining <= 0 && s.GraceRemainingSeconds <= 0);
            return (blocked, s.KnownGameExecutables.ToList());
        });

        var eligibleExecutables = knownExecutables
            .Where(gameDetector.IsEligibleGameExecutable)
            .ToList();

        var signature = (hardBlocked ? "1|" : "0|")
            + string.Join(';', eligibleExecutables.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));
        var signatureChanged = !string.Equals(signature, _ifeoSyncSignature, StringComparison.Ordinal);

        if (!hardBlocked)
        {
            if (!signatureChanged)
            {
                return;
            }

            _ifeoSyncSignature = signature;
            ifeoBlocker.RemoveAllHooks();
            return;
        }

        var now = Environment.TickCount64;
        if (!signatureChanged && now - _lastIfeoForceSyncAt < IfeoForceSyncIntervalMs)
        {
            return;
        }

        var uiAgentPath = ResolveUiAgentPath();
        if (uiAgentPath is null)
        {
            // In dev mode there is no interceptor alongside; retry on the next tick instead of failing.
            return;
        }

        _ifeoSyncSignature = signature;
        _lastIfeoForceSyncAt = now;

        try
        {
            ifeoBlocker.SyncBlockedExecutables(eligibleExecutables, uiAgentPath, blockActive: true);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "IFEO synchronization failed");
        }
    }

    private string? ResolveUiAgentPath()
    {
        if (_uiAgentPath is not null)
        {
            return _uiAgentPath;
        }

        var candidate = Path.Combine(AppContext.BaseDirectory, UiAgentExecutableName);
        if (File.Exists(candidate))
        {
            _uiAgentPath = candidate;
            return candidate;
        }

        if (!_uiAgentPathLogged)
        {
            _uiAgentPathLogged = true;
            logger.LogWarning(
                "{Exe} not found next to {Base}; IFEO blocking is skipped (dev mode)",
                UiAgentExecutableName,
                AppContext.BaseDirectory);
        }

        return null;
    }

    /// <summary>
    /// Keeps UiAgent running in the active user session.
    /// In a console dev run SessionLauncher is a no-op.
    /// </summary>
    private void EnsureUiAgentRunning()
    {
        var uiAgentPath = ResolveUiAgentPath();
        if (uiAgentPath is null)
        {
            return;
        }

        sessionLauncher.EnsureUiAgentRunning(uiAgentPath);
    }
}
