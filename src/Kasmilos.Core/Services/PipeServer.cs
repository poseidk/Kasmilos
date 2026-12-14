using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

/// <summary>
/// NDJSON-сервер именованного канала для UiAgent.
/// Держит одно активное соединение; при отключении клиента снова ждет подключения,
/// поэтому перезапуск UiAgent не требует перезапуска службы.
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
    IHostApplicationLifetime hostApplicationLifetime) : IAsyncDisposable
{
    private static readonly TimeSpan SnapshotInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ShutdownSendTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly long HeartbeatFreshnessMs = LimiterConstants.HeartbeatFreshnessSeconds * 1000L;

    private readonly object _clientGate = new();

    private CancellationTokenSource? _runCts;
    private Task? _acceptLoop;

    // Служба держит несколько коротких соединений (UiAgent + одноразовые --blocked),
    // поэтому предупреждения рассылаются всем активным сессиям.
    private readonly List<ClientSession> _sessions = [];
    private long _lastHeartbeatTick = long.MinValue;
    private bool _heartbeatAfk;

#if DEV_KILLSWITCH
    private int _devForceStopRequested;
#endif

    private int _emergencyUnlockStarted;

    /// <summary>
    /// true после принятия экстренной капчи: Worker не переустанавливает защиту
    /// и не перезапускает UiAgent, пока служба штатно останавливается.
    /// </summary>
    public bool IsUnlockStarted => Volatile.Read(ref _emergencyUnlockStarted) == 1;

    /// <summary>
    /// true только если клиент подключен, heartbeat свежий (≤ 5 c) и в нем IsAfk == true.
    /// Любое сомнение трактуется как «не AFK» (fail-closed: игра считается активной).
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
                // normal shutdown
            }
        }

        cts?.Dispose();
        logger.LogInformation("Named pipe server stopped");
    }

    /// <summary>
    /// Рассылает AlertEvent активным клиентам. Если клиентов нет — сообщение отбрасывается.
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

    /// <summary>Просит UiAgent отправить WM_CLOSE окнам указанных процессов.</summary>
    public Task SendSoftCloseAsync(IReadOnlyCollection<int> pids, CancellationToken ct = default) =>
        SendPidCommandAsync(PipeMessageTypes.SoftClosePids, pids, ct);

    /// <summary>Просит UiAgent свернуть окна указанных процессов (фолбэк для защищенных античитом игр).</summary>
    public Task SendMinimizeAsync(IReadOnlyCollection<int> pids, CancellationToken ct = default) =>
        SendPidCommandAsync(PipeMessageTypes.MinimizePids, pids, ct);

    /// <summary>
    /// Просит UiAgent штатно завершиться при плановой остановке службы.
    /// Короткий таймаут: остановка службы не должна ждать клиента.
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

#if DEV_KILLSWITCH
    /// <summary>
    /// true ровно один раз после получения DevForceStopServices от UiAgent.
    /// Worker забирает флаг и выполняет мгновенную остановку.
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

            logger.LogInformation("Client connected to pipe '{PipeName}'", LimiterConstants.PipeName);

            // Соединения обрабатываются параллельно: короткое подключение --blocked
            // не должно блокировать основной канал UiAgent.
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
            // normal shutdown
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
                try
                {
                    line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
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
                // connection closed while sending snapshots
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
            // normal shutdown / client disconnect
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

            case PipeMessageTypes.DevForceStopServices:
#if DEV_KILLSWITCH
                Interlocked.Exchange(ref _devForceStopRequested, 1);
                logger.LogWarning("Dev force-stop requested from UiAgent");
                return;
#else
                logger.LogDebug("DevForceStopServices ignored (DEV_KILLSWITCH disabled)");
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
    /// Перехваченный IFEO-запуск: сообщаем подключенному UiAgent, почему игру не пустили.
    /// Отправитель — короткоживущий процесс-заглушка, который сразу завершается.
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
    /// Выдает новую фразу капчи. Предыдущая активная задача при этом перестает действовать.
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
    /// Проверяет ответ капчи. При успехе снимает защиту, останавливает Watchdog,
    /// просит UiAgent завершиться (иначе он держит файлы в Program Files) и останавливает службу.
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
            // Повторная отправка уже после принятой капчи: служба и так останавливается.
            await session.SendAsync(EmergencyResultMessage(true, EmergencyChallengeMessages.Accepted), ct)
                .ConfigureAwait(false);
            return;
        }

        logger.LogWarning("Emergency captcha accepted: disabling protection and stopping services");

        await session.SendAsync(EmergencyResultMessage(true, result.Message), ct).ConfigureAwait(false);

        stateStore.Save(policyEngine.State);
        ifeoBlocker.RemoveAllHooks();

        await securityHardener.ExecuteFullUnlockAndStopAsync(stopWatchdog: true, logger).ConfigureAwait(false);
        // Даем пользователю увидеть итоговый статус, затем закрываем UiAgent и останавливаемся.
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

            case PipeMessageTypes.UnblockPeriod:
                if (message.PeriodId is { } unblockPeriodId)
                {
                    if (!policyEngine.TryCancelBlockPeriod(unblockPeriodId, nowUtc, out var reason))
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
                policyEngine.RequestMaintenance(nowUtc);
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
            s.CurrentGameDay,
            s.PendingLimitMinutes,
            s.PendingLimitApplyAtUtc,
            s.MaintenanceUnlockAtUtc,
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
            IsCurrentlyBlocked = state.CurrentBlockEndsAtUtc is not null,
            CurrentBlockEndsAtUtc = state.CurrentBlockEndsAtUtc,
            CurrentGameDay = state.CurrentGameDay,
            IsNtpVerified = clock.IsNtpVerified,
            IsAfk = isAfk,
            ActiveGames = activeGames.Select(g => g.Path).ToList(),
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
            MaintenanceUnlockAtUtc = state.MaintenanceUnlockAtUtc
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

        // Неповышенный UiAgent должен подключаться к службе, запущенной от SYSTEM/администратора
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

    private static async Task DelayQuietlyAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // normal shutdown
        }
    }

    /// <summary>
    /// Одно соединение с клиентом: сериализует запись строк NDJSON.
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
                // клиент пропал или перестал читать — соединение будет закрыто читающим циклом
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
                // ignore
            }

            _writeLock.Dispose();
        }
    }
}
