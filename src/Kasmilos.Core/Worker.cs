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
    IHostApplicationLifetime hostApplicationLifetime) : BackgroundService
{
    private static readonly long TickIntervalMs = 1000;
    private static readonly long NtpResyncIntervalMs = (long)TimeSpan.FromMinutes(15).TotalMilliseconds;
    private static readonly long StateSaveIntervalMs = (long)TimeSpan.FromSeconds(30).TotalMilliseconds;
    private static readonly long StatusLogIntervalMs = (long)TimeSpan.FromSeconds(10).TotalMilliseconds;
    private static readonly long UiAgentCheckIntervalMs = 2500;
    private static readonly long WatchdogCheckIntervalMs = 5000;

    private const string UiAgentExecutableName = "Kasmilos.UiAgent.exe";
    private const string WatchdogExecutableName = "Kasmilos.Guard.exe";

    private readonly Dictionary<int, string> _loggedGames = [];

    // Грейс-период истек до текущего тика: убиваем сразу, без мягкого закрытия.
    private bool _graceExpired;
    private string? _ifeoSyncSignature;
    private string? _uiAgentPath;
    private bool _uiAgentPathLogged;

#if DEV_KILLSWITCH
    // Мгновенная остановка (DEV) не должна ронять UiAgent: в finally НЕ шлём ShutdownAgent.
    private bool _skipAgentShutdownOnExit;
#endif

    // После старта разблокировки не трогаем Watchdog из основного цикла.
    private bool _unlockStarted;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Kasmilos Core starting (stage 4: self-protection + guard + maintenance)");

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

        var lastTickUtc = clock.GetTrustedUtcNow();

        // Все внутренние интервалы монотонны и не зависят от системных часов.
        var nextNtpSyncAt = Environment.TickCount64 + NtpResyncIntervalMs;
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

                    nextNtpSyncAt = Environment.TickCount64 + NtpResyncIntervalMs;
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

                // Основной сеанс отслеживается по PID и обновляется каждый тик,
                // чтобы таймер не зависел от наличия подключенного UiAgent.
                var session = gameSessionTracker.Update(activeGames);

                var result = policyEngine.Tick(
                    delta, hasActiveGame, pipeServer.IsClientAfk(), nowUtc, clock.IsNtpVerified, session.Game);

                if (result.MaintenanceUnlockDue)
                {
                    await HandleMaintenanceUnlockAsync();
                    break;
                }

#if DEV_KILLSWITCH
                if (pipeServer.ConsumeDevForceStopRequest())
                {
                    await HandleDevForceStopAsync();
                    break;
                }
#endif

                if (pipeServer.IsUnlockStarted)
                {
                    // Экстренная капча принята: защиту не переустанавливаем, Watchdog и UiAgent
                    // не перезапускаем — PipeServer сам останавливает приложение.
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
                    // Активный период блокировки или уже истекший грейс — убиваем сразу.
                    // Тик, на котором грейс только что закончился, дает игре 5 секунд на мягкое закрытие.
                    await processEnforcer.EnforceKill(
                        activeGames,
                        immediate: result.IsCurrentlyBlocked || _graceExpired,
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
            // normal shutdown
        }
        finally
        {
            gameDetector.GameProcessStarted -= OnGameProcessStarted;

            logger.LogInformation("Kasmilos Core stopping, saving state");
            stateStore.Save(policyEngine.State);

#if DEV_KILLSWITCH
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

    /// <summary>
    /// В боевом режиме: убирает устаревший флаг разблокировки и применяет самозащиту
    /// (Service DACL, SCM recovery, NTFS ACL, задача-страховщик).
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
    /// Истекли 48 часов обслуживания: сохраняем состояние, снимаем IFEO, полностью
    /// разблокируем и останавливаем Watchdog, просим UiAgent завершиться и останавливаемся.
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

#if DEV_KILLSWITCH
    /// <summary>
    /// Дев-кнопка: мгновенно снимает защиту и останавливает службы, НЕ закрывая UiAgent.
    /// </summary>
    private async Task HandleDevForceStopAsync()
    {
        logger.LogWarning("Dev force-stop: disabling protection and stopping services");
        _unlockStarted = true;

        // КРИТИЧНО: UiAgent должен остаться работать, поэтому finally не шлёт ShutdownAgent.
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

            // Сразу сворачиваем все активные игры и показываем центральный баннер последней минуты.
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
    /// Новый игровой процесс: запоминаем путь, уведомляем UI о запуске
    /// и, если действует жесткая блокировка, гасим немедленно.
    /// </summary>
    private void OnGameProcessStarted(int pid, string path)
    {
        try
        {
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

            var terminated = processEnforcer.KillImmediate(pid);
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
        if (!policyEngine.RememberKnownExecutable(path))
        {
            return;
        }

        logger.LogInformation("Known game executable remembered: {Path}", path);
        stateStore.Save(policyEngine.State);
    }

    /// <summary>
    /// Держит IFEO-перехват в соответствии с текущим статусом жесткой блокировки.
    /// Ключи переписываются только при смене статуса или набора известных exe-файлов.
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

        var signature = (hardBlocked ? "1|" : "0|")
            + string.Join(';', knownExecutables.OrderBy(p => p, StringComparer.OrdinalIgnoreCase));

        if (string.Equals(signature, _ifeoSyncSignature, StringComparison.Ordinal))
        {
            return;
        }

        if (!hardBlocked)
        {
            _ifeoSyncSignature = signature;
            ifeoBlocker.RemoveAllHooks();
            return;
        }

        var uiAgentPath = ResolveUiAgentPath();
        if (uiAgentPath is null)
        {
            // В dev-режиме перехватчика рядом нет: не падаем, повторяем на следующем тике.
            return;
        }

        _ifeoSyncSignature = signature;

        try
        {
            ifeoBlocker.SyncBlockedExecutables(knownExecutables, uiAgentPath, blockActive: true);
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
    /// Следит, чтобы UiAgent работал в активной пользовательской сессии.
    /// В консольном режиме разработки SessionLauncher не делает ничего.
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
