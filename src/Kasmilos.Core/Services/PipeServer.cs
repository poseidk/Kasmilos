using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Kasmilos.Shared;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Kasmilos.Core.Services;

/// <summary>
/// NDJSON named pipe server for UiAgent.
/// Keeps one active connection and waits again on disconnect, so restarting UiAgent
/// does not require restarting the service.
/// </summary>
public sealed class PipeServer(
    ILogger<PipeServer> logger,
    StateStore stateStore,
    PolicyEngine policyEngine,
    GameDetector gameDetector,
    GameSessionTracker gameSessionTracker,
    TrustedClock clock,
    EmergencyChallengeService emergencyChallenges,
    IfeoBlocker ifeoBlocker,
    SecurityHardener securityHardener,
    UpdateService updateService,
    IHostApplicationLifetime hostApplicationLifetime) : IAsyncDisposable
{
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownSendTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ManualUpdateCheckCooldown = TimeSpan.FromSeconds(15);
    private static readonly long HeartbeatFreshnessMs = LimiterConstants.HeartbeatFreshnessSeconds * 1000L;

    private const int MaxLineLengthChars = 64 * 1024;
    private const int MaxConcurrentClients = 16;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const string UiAgentExecutableName = "Kasmilos.UiAgent.exe";

    private readonly object _clientGate = new();
    private long _lastManualUpdateCheckTick = long.MinValue;

    private CancellationTokenSource? _runCts;
    private Task? _acceptLoop;

    // The service holds several short-lived connections (UiAgent + one-shot --blocked),
    // so alerts are broadcast to all active sessions.
    private readonly List<ClientSession> _sessions = [];
    private long _lastHeartbeatTick = long.MinValue;
    private bool _heartbeatAfk;

#if DEBUG
    private int _devForceStopRequested;
#endif

    private int _emergencyUnlockStarted;

    /// <summary>
    /// True after the emergency captcha is accepted: Worker does not reapply protection
    /// or restart UiAgent while the service shuts down cleanly.
    /// </summary>
    public bool IsUnlockStarted => Volatile.Read(ref _emergencyUnlockStarted) == 1;

    /// <summary>
    /// True only if a client is connected, its heartbeat is fresh (≤ 5 s), and it reports
    /// IsAfk == true. Any doubt counts as not AFK (fail-closed: the game counts as active).
    /// </summary>
    public bool IsClientAfk()
    {
        lock (_clientGate)
        {
            if (_sessions.Count == 0 || _lastHeartbeatTick == long.MinValue)
            {
                return false;
            }

            var elapsedMs = Environment.TickCount64 - _lastHeartbeatTick;
            if (elapsedMs < 0 || elapsedMs > HeartbeatFreshnessMs)
            {
                return false;
            }

            return _heartbeatAfk;
        }
    }

    public void Start(CancellationToken stoppingToken)
    {
        lock (_clientGate)
        {
            if (_acceptLoop is not null)
            {
                return;
            }

            _runCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var token = _runCts.Token;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(token), CancellationToken.None);
        }

        logger.LogInformation("Named pipe server listening on '{PipeName}'", LimiterConstants.PipeName);
    }

    public async Task StopAsync()
    {
        Task? acceptLoop;
        CancellationTokenSource? cts;

        lock (_clientGate)
        {
            acceptLoop = _acceptLoop;
            cts = _runCts;
            _acceptLoop = null;
            _runCts = null;
        }

        cts?.Cancel();

        if (acceptLoop is not null)
        {
            try
            {
                await acceptLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        cts?.Dispose();
        logger.LogInformation("Named pipe server stopped");
    }

    /// <summary>
    /// Broadcasts AlertEvent to active clients. The message is dropped if there are none.
    /// </summary>
    public async Task SendAlertAsync(
        string kind,
        double graceSeconds = 0,
        string? gameName = null,
        DateTimeOffset? blockEndsAtUtc = null,
        CancellationToken ct = default)
    {
        await BroadcastAsync(new ServerMessage
        {
            Type = PipeMessageTypes.AlertEvent,
            Kind = kind,
            GraceRemainingSeconds = graceSeconds,
            GameName = gameName,
            BlockEndsAtUtc = blockEndsAtUtc
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Asks UiAgent to send WM_CLOSE to windows of the given processes.</summary>
    public Task SendSoftCloseAsync(IReadOnlyCollection<int> pids, CancellationToken ct = default) =>
        SendPidCommandAsync(PipeMessageTypes.SoftClosePids, pids, ct);

    /// <summary>Asks UiAgent to minimize windows of the given processes (fallback for anti-cheat protected games).</summary>
    public Task SendMinimizeAsync(IReadOnlyCollection<int> pids, CancellationToken ct = default) =>
        SendPidCommandAsync(PipeMessageTypes.MinimizePids, pids, ct);

    /// <summary>
    /// Asks UiAgent to exit cleanly during a planned service stop.
    /// Short timeout: the service stop must not wait on the client.
    /// </summary>
    public async Task SendShutdownAgentAsync()
    {
        ClientSession[] sessions;

        lock (_clientGate)
        {
            if (_sessions.Count == 0)
            {
                return;
            }

            sessions = [.. _sessions];
        }

        var message = new ServerMessage { Type = PipeMessageTypes.ShutdownAgent };

        foreach (var session in sessions)
        {
            await session.SendAsync(message, CancellationToken.None, ShutdownSendTimeout).ConfigureAwait(false);
        }
    }

#if DEBUG
    /// <summary>
    /// True exactly once after receiving DevForceStopServices from UiAgent.
    /// Worker consumes the flag and performs an immediate stop.
    /// </summary>
    public bool ConsumeDevForceStopRequest() =>
        Interlocked.Exchange(ref _devForceStopRequested, 0) == 1;
#endif

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream stream;

            try
            {
                stream = CreatePipeStream();
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Failed to create named pipe server '{PipeName}'; retrying", LimiterConstants.PipeName);
                await DelayQuietlyAsync(TimeSpan.FromSeconds(2), ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                await stream.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Named pipe connection wait failed; recreating server stream");
                await stream.DisposeAsync().ConfigureAwait(false);
                await DelayQuietlyAsync(TimeSpan.FromMilliseconds(500), ct).ConfigureAwait(false);
                continue;
            }

            if (IsProductionService() && !IsExpectedUiAgentClient(stream))
            {
                await stream.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            int activeClients;
            lock (_clientGate)
            {
                activeClients = _sessions.Count;
            }

            if (activeClients >= MaxConcurrentClients)
            {
                logger.LogWarning(
                    "Rejected pipe client: active connection limit reached ({Count}/{Max})",
                    activeClients, MaxConcurrentClients);
                await stream.DisposeAsync().ConfigureAwait(false);
                continue;
            }

            logger.LogInformation("Client connected to pipe '{PipeName}'", LimiterConstants.PipeName);

            // Connections are handled in parallel so a short --blocked connection
            // cannot block the main UiAgent channel.
            _ = RunConnectionTaskAsync(stream, ct);
        }
    }

    private async Task RunConnectionTaskAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        try
        {
            await RunConnectionAsync(stream, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pipe client session failed");
        }
        finally
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            logger.LogInformation("Client disconnected from pipe '{PipeName}'", LimiterConstants.PipeName);
        }
    }

    private async Task RunConnectionAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        var session = new ClientSession(stream);

        lock (_clientGate)
        {
            _sessions.Add(session);
        }

        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var snapshotLoop = SnapshotLoopAsync(session, sessionCts.Token);

        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);

            while (!ct.IsCancellationRequested)
            {
                string? line;
                bool tooLong;
                try
                {
                    (line, tooLong) = await ReadLineLimitedAsync(reader, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                    break;
                }

                if (tooLong)
                {
                    logger.LogWarning(
                        "Pipe client sent a line exceeding {Limit} characters; closing connection", MaxLineLengthChars);
                    break;
                }

                if (line is null)
                {
                    break;
                }

                await HandleLineAsync(session, line, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            sessionCts.Cancel();

            try
            {
                await snapshotLoop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // Connection closed while sending snapshots.
            }

            lock (_clientGate)
            {
                _sessions.Remove(session);
                if (_sessions.Count == 0)
                {
                    _lastHeartbeatTick = long.MinValue;
                    _heartbeatAfk = false;
                }
            }

            session.Dispose();
        }
    }

    private async Task SnapshotLoopAsync(ClientSession session, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                await session.SendAsync(BuildSnapshot(), ct).ConfigureAwait(false);
                await Task.Delay(SnapshotInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task HandleLineAsync(ClientSession session, string line, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        ClientMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<ClientMessage>(line, PipeJson.Options);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "Ignoring malformed pipe line");
            return;
        }

        if (message is null || string.IsNullOrEmpty(message.Type))
        {
            logger.LogDebug("Ignoring pipe line without message type");
            return;
        }

        switch (message.Type)
        {
            case PipeMessageTypes.Heartbeat:
                lock (_clientGate)
                {
                    _lastHeartbeatTick = Environment.TickCount64;
                    _heartbeatAfk = message.IsAfk;
                }

                return;

            case PipeMessageTypes.GetSnapshot:
                break;

            case PipeMessageTypes.GetUpdateState:
                await session.SendAsync(new ServerMessage
                {
                    Type = PipeMessageTypes.UpdateState,
                    Update = updateService.GetState()
                }, ct).ConfigureAwait(false);
                return;

            case PipeMessageTypes.CheckUpdates:
                var manualCheck = message.Manual ?? true;
                if (manualCheck && !TryAcquireManualUpdateCheck())
                {
                    logger.LogWarning(
                        "Manual update check ignored: cooldown of {Seconds}s active", ManualUpdateCheckCooldown.TotalSeconds);
                }
                else
                {
                    _ = updateService.CheckForUpdatesAsync(manualCheck);
                }

                await session.SendAsync(new ServerMessage
                {
                    Type = PipeMessageTypes.UpdateState,
                    Update = updateService.GetState()
                }, ct).ConfigureAwait(false);
                return;

            case PipeMessageTypes.StartUpdate:
                updateService.RequestUserUpdate();
                await session.SendAsync(new ServerMessage
                {
                    Type = PipeMessageTypes.UpdateState,
                    Update = updateService.GetState()
                }, ct).ConfigureAwait(false);
                return;

#if DEBUG
            case PipeMessageTypes.DevForceStopServices:
                Interlocked.Exchange(ref _devForceStopRequested, 1);
                logger.LogWarning("Dev force-stop requested from UiAgent");
                return;
#endif

            case PipeMessageTypes.BlockedLaunchAttempt:
                await HandleBlockedLaunchAttemptAsync(message.ExecutablePath, ct).ConfigureAwait(false);
                return;

            case PipeMessageTypes.RequestEmergencyChallenge:
                await IssueEmergencyChallengeAsync(session, ct).ConfigureAwait(false);
                return;

            case PipeMessageTypes.SubmitEmergencyChallenge:
                await HandleEmergencySubmitAsync(session, message.ChallengeId, message.Answer, ct).ConfigureAwait(false);
                return;

            case PipeMessageTypes.SetDailyLimit:
            case PipeMessageTypes.BlockPeriod:
            case PipeMessageTypes.UnblockPeriod:
            case PipeMessageTypes.AddGameFolder:
            case PipeMessageTypes.RemoveGameFolder:
            case PipeMessageTypes.RequestMaintenance:
            case PipeMessageTypes.CancelMaintenance:
            case PipeMessageTypes.UpdateProtectionPolicy:
            case PipeMessageTypes.CancelPendingLimit:
            case PipeMessageTypes.AddRecurringRule:
            case PipeMessageTypes.UpdateRecurringRule:
            case PipeMessageTypes.ToggleRecurringRule:
            case PipeMessageTypes.DeleteRecurringRule:
            case PipeMessageTypes.CancelRecurringRulePending:
                var error = ApplySettingsCommand(message);
                stateStore.Save(policyEngine.State);
                if (error is not null)
                {
                    await session.SendAsync(new ServerMessage
                    {
                        Type = PipeMessageTypes.CommandError,
                        Message = error
                    }, ct).ConfigureAwait(false);
                }

                break;

            default:
                logger.LogDebug("Ignoring unknown pipe message type {Type}", message.Type);
                return;
        }

        await session.SendAsync(BuildSnapshot(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Intercepted IFEO launch: tell the connected UiAgent why the game was blocked.
    /// The sender is a short-lived stub process that exits immediately.
    /// </summary>
    private async Task HandleBlockedLaunchAttemptAsync(string? executablePath, CancellationToken ct)
    {
        var blockEndsAtUtc = policyEngine.GetActiveBlockEndsAt(clock.GetTrustedUtcNow());
        var kind = blockEndsAtUtc is not null ? AlertKinds.PeriodBlocked : AlertKinds.LimitReached;

        logger.LogWarning(
            "Blocked launch attempt: {Path} ({Kind})", string.IsNullOrWhiteSpace(executablePath) ? "<unknown>" : executablePath, kind);

        await SendAlertAsync(
            kind,
            0,
            string.IsNullOrWhiteSpace(executablePath) ? null : Path.GetFileNameWithoutExtension(executablePath),
            blockEndsAtUtc,
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Issues a new captcha phrase, invalidating the previous active challenge.
    /// </summary>
    private async Task IssueEmergencyChallengeAsync(ClientSession session, CancellationToken ct)
    {
        if (IsUnlockStarted)
        {
            await session.SendAsync(new ServerMessage
            {
                Type = PipeMessageTypes.EmergencyUnlockResult,
                Success = true,
                Message = EmergencyChallengeMessages.Accepted
            }, ct).ConfigureAwait(false);
            return;
        }

        var challenge = emergencyChallenges.Issue();
        logger.LogWarning("Emergency challenge issued: {ChallengeId}", challenge.ChallengeId);

        await session.SendAsync(new ServerMessage
        {
            Type = PipeMessageTypes.EmergencyChallengeIssued,
            ChallengeId = challenge.ChallengeId,
            ChallengeText = challenge.Text,
            MinTypingSeconds = challenge.MinTypingSeconds,
            ExpiresAtUtc = challenge.ExpiresAtUtc
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates the captcha answer. On success it removes protection, stops Watchdog,
    /// asks UiAgent to exit (otherwise it holds files in Program Files), and stops the service.
    /// </summary>
    private async Task HandleEmergencySubmitAsync(
        ClientSession session, Guid? challengeId, string? answer, CancellationToken ct)
    {
        if (challengeId is not { } id)
        {
            await session.SendAsync(EmergencyResultMessage(false, EmergencyChallengeMessages.ChallengeUnknown), ct)
                .ConfigureAwait(false);
            return;
        }

        var result = emergencyChallenges.ValidateAndConsume(id, answer);

        if (!result.Success)
        {
            logger.LogWarning(
                "Emergency challenge rejected: {Message} (invalidated: {Invalidate})", result.Message, result.Invalidate);

            await session.SendAsync(EmergencyResultMessage(false, result.Message), ct).ConfigureAwait(false);
            return;
        }

        if (Interlocked.Exchange(ref _emergencyUnlockStarted, 1) == 1)
        {
            // Resubmission after the captcha was accepted: the service is stopping anyway.
            await session.SendAsync(EmergencyResultMessage(true, EmergencyChallengeMessages.Accepted), ct)
                .ConfigureAwait(false);
            return;
        }

        logger.LogWarning("Emergency captcha accepted: disabling protection and stopping services");

        await session.SendAsync(EmergencyResultMessage(true, result.Message), ct).ConfigureAwait(false);

        stateStore.Save(policyEngine.State);
        ifeoBlocker.RemoveAllHooks();

        await securityHardener.ExecuteFullUnlockAndStopAsync(stopWatchdog: true, logger).ConfigureAwait(false);
        // Let the user see the final status, then close UiAgent and stop.
        await Task.Delay(1500).ConfigureAwait(false);
        await SendShutdownAgentAsync().ConfigureAwait(false);
        hostApplicationLifetime.StopApplication();
    }

    private static ServerMessage EmergencyResultMessage(bool success, string message) => new()
    {
        Type = PipeMessageTypes.EmergencyUnlockResult,
        Success = success,
        Message = message
    };

    private Task SendPidCommandAsync(string type, IReadOnlyCollection<int> pids, CancellationToken ct)
    {
        if (pids.Count == 0)
        {
            return Task.CompletedTask;
        }

        return BroadcastAsync(new ServerMessage { Type = type, Pids = pids.ToList() }, ct);
    }

    public Task BroadcastUpdateStateAsync(UpdateStateSnapshot snapshot, CancellationToken ct = default) =>
        BroadcastAsync(new ServerMessage
        {
            Type = PipeMessageTypes.UpdateState,
            Update = snapshot
        }, ct);

    private async Task BroadcastAsync(ServerMessage message, CancellationToken ct)
    {
        ClientSession[] sessions;

        lock (_clientGate)
        {
            if (_sessions.Count == 0)
            {
                return;
            }

            sessions = [.. _sessions];
        }

        foreach (var session in sessions)
        {
            await session.SendAsync(message, ct).ConfigureAwait(false);
        }
    }

    private string? ApplySettingsCommand(ClientMessage message)
    {
        var nowUtc = clock.GetTrustedUtcNow();

        switch (message.Type)
        {
            case PipeMessageTypes.SetDailyLimit:
                if (message.Minutes is int minutes)
                {
                    policyEngine.RequestLimitChange(minutes, nowUtc);
                }
                else
                {
                    logger.LogWarning("SetDailyLimit without Minutes ignored");
                }

                break;

            case PipeMessageTypes.BlockPeriod:
                if (message.StartUtc is { } blockStart && message.EndUtc is { } blockEnd)
                {
                    policyEngine.BlockPeriod(blockStart, blockEnd, message.Label ?? string.Empty, message.Kind);
                }
                else
                {
                    logger.LogWarning("BlockPeriod without StartUtc/EndUtc ignored");
                }

                break;

            case PipeMessageTypes.UpdateProtectionPolicy:
                if (!policyEngine.UpdateProtectionPolicy(
                        message.ProtectionMode,
                        message.LimitIncreaseDelayHours,
                        message.ScheduleWeakeningDelayHours,
                        message.BlockCancelCutoffHours,
                        message.ResetHourLocal,
                        message.SoftUnlockDelayHours,
                        message.GracePeriodMinutes,
                        out var policyReason))
                {
                    return policyReason;
                }

                break;

            case PipeMessageTypes.CancelPendingLimit:
                policyEngine.CancelPendingLimit();
                break;

            case PipeMessageTypes.UnblockPeriod:
                if (message.PeriodId is { } unblockPeriodId)
                {
                    if (!policyEngine.TryCancelBlockPeriod(
                            unblockPeriodId, nowUtc, clock.IsNtpVerified, out var reason))
                    {
                        return reason;
                    }
                }
                else
                {
                    logger.LogWarning("UnblockPeriod without PeriodId ignored");
                }

                break;

            case PipeMessageTypes.AddGameFolder:
                if (!string.IsNullOrWhiteSpace(message.Path))
                {
                    policyEngine.AddCustomGameRoot(message.Path);
                    gameDetector.UpdateCustomRoots(policyEngine.State.CustomGameRoots);
                }
                else
                {
                    logger.LogWarning("AddGameFolder without Path ignored");
                }

                break;

            case PipeMessageTypes.RemoveGameFolder:
                if (!string.IsNullOrWhiteSpace(message.Path))
                {
                    policyEngine.RequestRemoveCustomGameRoot(message.Path, nowUtc);
                }
                else
                {
                    logger.LogWarning("RemoveGameFolder without Path ignored");
                }

                break;

            case PipeMessageTypes.RequestMaintenance:
                if (!policyEngine.TryRequestMaintenance(nowUtc, out var maintenanceReason))
                {
                    return maintenanceReason;
                }

                break;

            case PipeMessageTypes.CancelMaintenance:
                policyEngine.CancelMaintenance();
                break;

            case PipeMessageTypes.AddRecurringRule:
                if (message.DaysMask is int addDaysMask
                    && message.StartMinuteOfDay is int addStart
                    && message.EndMinuteOfDay is int addEnd)
                {
                    if (policyEngine.AddRecurringRule(addDaysMask, addStart, addEnd, nowUtc) is null)
                    {
                        return "Некорректное регулярное правило: шаг 30 минут и непустая маска дней.";
                    }
                }
                else
                {
                    logger.LogWarning("AddRecurringRule without DaysMask/StartMinuteOfDay/EndMinuteOfDay ignored");
                }

                break;

            case PipeMessageTypes.UpdateRecurringRule:
                if (message.DaysMask is int updateDaysMask
                    && message.StartMinuteOfDay is int updateStart
                    && message.EndMinuteOfDay is int updateEnd)
                {
                    if (!policyEngine.UpdateRecurringRule(
                            message.RuleId, updateDaysMask, updateStart, updateEnd,
                            message.Enabled ?? true, nowUtc, out var updateReason))
                    {
                        return updateReason;
                    }
                }
                else
                {
                    logger.LogWarning("UpdateRecurringRule without DaysMask/StartMinuteOfDay/EndMinuteOfDay ignored");
                }

                break;

            case PipeMessageTypes.ToggleRecurringRule:
                if (!policyEngine.ToggleRecurringRule(message.RuleId, message.Enabled ?? false, nowUtc, out var toggleReason))
                {
                    return toggleReason;
                }

                break;

            case PipeMessageTypes.DeleteRecurringRule:
                if (!policyEngine.DeleteRecurringRule(message.RuleId, nowUtc, out var deleteReason))
                {
                    return deleteReason;
                }

                break;

            case PipeMessageTypes.CancelRecurringRulePending:
                if (!policyEngine.CancelRecurringRulePending(message.RuleId, out var cancelReason))
                {
                    return cancelReason;
                }

                break;
        }

        return null;
    }

    private ServerMessage BuildSnapshot()
    {
        var activeGames = gameDetector.GetActiveGames();
        var session = gameSessionTracker.Update(activeGames);

        var nowUtc = clock.GetTrustedUtcNow();

        var state = policyEngine.ReadState(s => new
        {
            s.DailyLimitMinutes,
            s.PlayedSecondsToday,
            s.GraceRemainingSeconds,
            s.BlockGraceRemainingSeconds,
            s.CurrentGameDay,
            s.PendingLimitMinutes,
            s.PendingLimitApplyAtUtc,
            s.MaintenanceUnlockAtUtc,
            s.ProtectionMode,
            s.LimitIncreaseDelayHours,
            s.ScheduleWeakeningDelayHours,
            s.BlockCancelCutoffHours,
            s.ResetHourLocal,
            s.SoftUnlockDelayHours,
            s.GracePeriodMinutes,
            CurrentBlockEndsAtUtc = PolicyEngine.GetActiveBlockEndsAt(s, nowUtc),
            BlockedPeriods = s.BlockedPeriods.ToList(),
            RecurringRules = s.RecurringRules.ToList(),
            CustomGameRoots = s.CustomGameRoots.ToList(),
            PendingFolderRemovals = s.PendingFolderRemovals.ToList(),
            TodayGameUsage = s.TodayGameUsageSeconds
                .Where(pair => pair.Value > 0)
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
                .Select(pair => new GameUsageEntry(pair.Key, pair.Value))
                .ToList()
        });

        bool isAfk;
        lock (_clientGate)
        {
            isAfk = _heartbeatAfk;
        }

        return new ServerMessage
        {
            Type = PipeMessageTypes.StatusSnapshot,
            DailyLimitMinutes = state.DailyLimitMinutes,
            PlayedSecondsToday = state.PlayedSecondsToday,
            RemainingSeconds = Math.Max(0, state.DailyLimitMinutes * 60.0 - state.PlayedSecondsToday),
            GraceRemainingSeconds = Math.Max(0, state.GraceRemainingSeconds),
            BlockGraceRemainingSeconds = state.CurrentBlockEndsAtUtc is not null
                ? Math.Max(0, state.BlockGraceRemainingSeconds)
                : 0,
            IsBlockGraceActive = state.CurrentBlockEndsAtUtc is not null && state.BlockGraceRemainingSeconds > 0,
            IsCurrentlyBlocked = state.CurrentBlockEndsAtUtc is not null,
            CurrentBlockEndsAtUtc = state.CurrentBlockEndsAtUtc,
            CurrentGameDay = state.CurrentGameDay,
            IsNtpVerified = clock.IsNtpVerified,
            IsAfk = isAfk,
            ActiveGames = activeGames.Select(g => g.Path).ToList(),
            ProtectionMode = state.ProtectionMode,
            LimitIncreaseDelayHours = state.LimitIncreaseDelayHours,
            ScheduleWeakeningDelayHours = state.ScheduleWeakeningDelayHours,
            BlockCancelCutoffHours = state.BlockCancelCutoffHours,
            ResetHourLocal = state.ResetHourLocal,
            SoftUnlockDelayHours = state.SoftUnlockDelayHours,
            GracePeriodMinutes = state.GracePeriodMinutes,
            PrimaryActiveGame = session.Game,
            ActiveSessionSeconds = session.Seconds,
            TodayGameUsage = state.TodayGameUsage,
            PendingLimitMinutes = state.PendingLimitMinutes,
            PendingLimitApplyAtUtc = state.PendingLimitApplyAtUtc,
            BlockedPeriods = state.BlockedPeriods,
            RecurringRules = state.RecurringRules,
            BuiltInGameRoots = gameDetector.BuiltInRoots.ToList(),
            CustomGameRoots = state.CustomGameRoots,
            PendingFolderRemovals = state.PendingFolderRemovals,
            MaintenanceUnlockAtUtc = state.MaintenanceUnlockAtUtc,
            Update = updateService.GetState()
        };
    }

    private static NamedPipeServerStream CreatePipeStream()
    {
        var security = new PipeSecurity();

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        // An unelevated UiAgent must be able to connect to a service running as SYSTEM/administrator.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            LimiterConstants.PipeName,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            0,
            0,
            security);
    }

    private static async Task<(string? Line, bool TooLong)> ReadLineLimitedAsync(
        StreamReader reader, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var single = new char[1];

        while (true)
        {
            var read = await reader.ReadAsync(single.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (read == 0)
            {
                return builder.Length == 0 ? (null, false) : (builder.ToString(), false);
            }

            var c = single[0];
            if (c == '\n')
            {
                if (builder.Length > 0 && builder[^1] == '\r')
                {
                    builder.Length--;
                }

                return (builder.ToString(), false);
            }

            if (builder.Length >= MaxLineLengthChars)
            {
                return (null, true);
            }

            builder.Append(c);
        }
    }

    private bool TryAcquireManualUpdateCheck()
    {
        var now = Environment.TickCount64;
        while (true)
        {
            var last = Volatile.Read(ref _lastManualUpdateCheckTick);
            if (last != long.MinValue
                && now - last < (long)ManualUpdateCheckCooldown.TotalMilliseconds)
            {
                return false;
            }

            if (Interlocked.CompareExchange(ref _lastManualUpdateCheckTick, now, last) == last)
            {
                return true;
            }
        }
    }

    private static bool IsProductionService() =>
        SecurityHardener.IsInstalledProductionPath() && WindowsServiceHelpers.IsWindowsService();

    private bool IsExpectedUiAgentClient(NamedPipeServerStream stream)
    {
        try
        {
            if (!GetNamedPipeClientProcessId(stream.SafePipeHandle.DangerousGetHandle(), out var pid) || pid == 0)
            {
                logger.LogWarning("Cannot resolve pipe client process id; connection rejected");
                return false;
            }

            var clientPath = TryGetProcessImagePath((int)pid);
            var expectedPath = Path.GetFullPath(Path.Combine(LimiterConstants.InstallDirectory, UiAgentExecutableName));
            if (string.IsNullOrEmpty(clientPath)
                || !string.Equals(Path.GetFullPath(clientPath), expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning(
                    "Rejected pipe client process pid={Pid} path={Path}; expected {Expected}",
                    pid, clientPath ?? "<unknown>", expectedPath);
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Pipe client process verification failed; connection rejected");
            return false;
        }
    }

    private static string? TryGetProcessImagePath(int pid)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var buffer = new StringBuilder(1024);
            uint size = (uint)buffer.Capacity;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size)
                ? buffer.ToString(0, (int)size)
                : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(IntPtr pipe, out uint clientProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// One client connection: serializes NDJSON line writes.
    /// </summary>
    private sealed class ClientSession : IDisposable
    {
        private readonly StreamWriter _writer;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public ClientSession(Stream stream)
        {
            _writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true)
            {
                AutoFlush = true
            };
        }

        public async Task SendAsync(ServerMessage message, CancellationToken ct, TimeSpan? timeout = null)
        {
            string json;
            try
            {
                json = JsonSerializer.Serialize(message, PipeJson.Options);
            }
            catch (NotSupportedException)
            {
                return;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(timeout ?? SendTimeout);

            try
            {
                await _writeLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }

            try
            {
                await _writer.WriteLineAsync(json.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // Client vanished or stopped reading; the read loop will close the connection.
            }
            finally
            {
                _writeLock.Release();
            }
        }

        public void Dispose()
        {
            try
            {
                _writer.Dispose();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
            }

            _writeLock.Dispose();
        }
    }
}
