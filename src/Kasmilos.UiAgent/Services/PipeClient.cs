using System.IO.Pipes;
using System.IO;
using System.Text;
using System.Text.Json;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>Снимок состояния, полученный от CoreService.</summary>
public sealed record StatusSnapshot(
    int DailyLimitMinutes,
    double PlayedSecondsToday,
    double RemainingSeconds,
    double GraceRemainingSeconds,
    double BlockGraceRemainingSeconds,
    bool IsBlockGraceActive,
    bool IsCurrentlyBlocked,
    DateTimeOffset? CurrentBlockEndsAtUtc,
    DateOnly CurrentGameDay,
    bool IsNtpVerified,
    bool IsAfk,
    IReadOnlyList<string> ActiveGames,
    string? PrimaryActiveGame,
    int ActiveSessionSeconds,
    int? PendingLimitMinutes,
    DateTimeOffset? PendingLimitApplyAtUtc,
    ProtectionMode ProtectionMode,
    int LimitIncreaseDelayHours,
    int ScheduleWeakeningDelayHours,
    int BlockCancelCutoffHours,
    int ResetHourLocal,
    int SoftUnlockDelayHours,
    IReadOnlyList<BlockedPeriod> BlockedPeriods,
    IReadOnlyList<RecurringBlockRule> RecurringRules,
    IReadOnlyList<string> BuiltInGameRoots,
    IReadOnlyList<string> CustomGameRoots,
    IReadOnlyList<PendingFolderRemoval> PendingFolderRemovals,
    DateTimeOffset? MaintenanceUnlockAtUtc,
    IReadOnlyList<GameUsageEntry> TodayGameUsage,
    DateTimeOffset ReceivedAtUtc,
    int GracePeriodMinutes = LimiterConstants.DefaultGracePeriodMinutes,
    UpdateStateSnapshot? Update = null)
{
    internal static StatusSnapshot FromMessage(ServerMessage message) => new(
        message.DailyLimitMinutes,
        message.PlayedSecondsToday,
        message.RemainingSeconds,
        message.GraceRemainingSeconds,
        message.BlockGraceRemainingSeconds,
        message.IsBlockGraceActive,
        message.IsCurrentlyBlocked,
        message.CurrentBlockEndsAtUtc,
        message.CurrentGameDay,
        message.IsNtpVerified,
        message.IsAfk,
        message.ActiveGames.ToArray(),
        message.PrimaryActiveGame,
        message.ActiveSessionSeconds,
        message.PendingLimitMinutes,
        message.PendingLimitApplyAtUtc,
        message.ProtectionMode,
        message.LimitIncreaseDelayHours,
        message.ScheduleWeakeningDelayHours,
        message.BlockCancelCutoffHours,
        message.ResetHourLocal,
        message.SoftUnlockDelayHours,
        message.BlockedPeriods.ToArray(),
        message.RecurringRules.ToArray(),
        message.BuiltInGameRoots.ToArray(),
        message.CustomGameRoots.ToArray(),
        message.PendingFolderRemovals.ToArray(),
        message.MaintenanceUnlockAtUtc,
        message.TodayGameUsage.ToArray(),
        DateTimeOffset.UtcNow,
        message.GracePeriodMinutes,
        message.Update);
}

/// <summary>Событие предупреждения: <see cref="Kind"/> из <see cref="AlertKinds"/>.</summary>
public sealed record AlertEvent(
    string Kind,
    double GraceRemainingSeconds,
    string? GameName,
    DateTimeOffset? BlockEndsAtUtc,
    DateTimeOffset ReceivedAtUtc);

/// <summary>Выданная CoreService фраза экстренной разблокировки.</summary>
public sealed record EmergencyChallengeInfo(
    Guid ChallengeId,
    string ChallengeText,
    int MinTypingSeconds,
    DateTimeOffset? ExpiresAtUtc,
    DateTimeOffset ReceivedAtUtc);

/// <summary>Ответ CoreService на попытку экстренной разблокировки.</summary>
public sealed record EmergencyUnlockResult(bool Success, string Message, DateTimeOffset ReceivedAtUtc);

/// <summary>
/// Фоновый NDJSON-клиент именованного канала: авто-переподключение, heartbeat раз в секунду,
/// прием снимков статуса и предупреждений, отправка команд.
/// </summary>
public sealed class PipeClient : IAsyncDisposable
{
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan SendTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ReadInactivityTimeout = TimeSpan.FromSeconds(15);

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private CancellationTokenSource? _cts;
    private Task? _runLoop;
    private volatile StreamWriter? _writer;
    private volatile bool _connected;

    public event EventHandler<StatusSnapshot>? SnapshotReceived;
    public event EventHandler<AlertEvent>? AlertReceived;
    public event EventHandler<bool>? ConnectionChanged;

    /// <summary>CoreService просит отправить WM_CLOSE окнам указанных процессов.</summary>
    public event EventHandler<IReadOnlyList<int>>? SoftCloseRequested;

    /// <summary>CoreService просит свернуть окна указанных процессов (фолбэк для античит-защищенных игр).</summary>
    public event EventHandler<IReadOnlyList<int>>? MinimizeRequested;

    /// <summary>CoreService штатно останавливается - UiAgent должен завершиться без перезапуска.</summary>
    public event EventHandler? ShutdownRequested;

    /// <summary>CoreService выдал фразу капчи для экстренной разблокировки.</summary>
    public event EventHandler<EmergencyChallengeInfo>? EmergencyChallengeReceived;

    /// <summary>CoreService ответил на попытку экстренной разблокировки.</summary>
    public event EventHandler<EmergencyUnlockResult>? EmergencyUnlockResultReceived;

    /// <summary>CoreService отклонил команду с понятной причиной (например, отмена блокировки запрещена по времени).</summary>
    public event EventHandler<string>? CommandErrorReceived;

    /// <summary>CoreService прислал обновленное состояние системы обновлений.</summary>
    public event EventHandler<UpdateStateSnapshot>? UpdateStateReceived;

    public bool IsConnected => _connected;

    public void Start()
    {
        if (_runLoop is not null)
        {
            return;
        }

        _cts = new CancellationTokenSource();
        _runLoop = Task.Run(() => RunAsync(_cts.Token), CancellationToken.None);
    }

    public async Task StopAsync()
    {
        var cts = _cts;
        var loop = _runLoop;
        _cts = null;
        _runLoop = null;

        cts?.Cancel();

        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                // normal shutdown
            }
        }

        cts?.Dispose();
        _writer = null;
        SetConnected(false);
    }

    public Task<bool> SendSetDailyLimitAsync(int minutes) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.SetDailyLimit, Minutes = minutes });

    public Task<bool> SendBlockPeriodAsync(DateTimeOffset startUtc, DateTimeOffset endUtc, string label, BlockKind kind) =>
        TrySendAsync(new ClientMessage
        {
            Type = PipeMessageTypes.BlockPeriod,
            StartUtc = startUtc,
            EndUtc = endUtc,
            Label = label,
            Kind = kind
        });

    public Task<bool> SendUnblockPeriodAsync(Guid periodId) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.UnblockPeriod, PeriodId = periodId });

    public Task<bool> SendAddGameFolderAsync(string path) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.AddGameFolder, Path = path });

    public Task<bool> SendRemoveGameFolderAsync(string path) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.RemoveGameFolder, Path = path });

    public Task<bool> SendRequestMaintenanceAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.RequestMaintenance });

    public Task<bool> SendCancelMaintenanceAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.CancelMaintenance });

    public Task<bool> SendUpdateProtectionPolicyAsync(
        ProtectionMode? mode = null,
        int? limitIncreaseDelayHours = null,
        int? scheduleWeakeningDelayHours = null,
        int? blockCancelCutoffHours = null,
        int? resetHourLocal = null,
        int? softUnlockDelayHours = null,
        int? gracePeriodMinutes = null) =>
        TrySendAsync(new ClientMessage
        {
            Type = PipeMessageTypes.UpdateProtectionPolicy,
            ProtectionMode = mode,
            LimitIncreaseDelayHours = limitIncreaseDelayHours,
            ScheduleWeakeningDelayHours = scheduleWeakeningDelayHours,
            BlockCancelCutoffHours = blockCancelCutoffHours,
            ResetHourLocal = resetHourLocal,
            SoftUnlockDelayHours = softUnlockDelayHours,
            GracePeriodMinutes = gracePeriodMinutes
        });

    public Task<bool> SendCancelPendingLimitAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.CancelPendingLimit });

    public Task<bool> SendAddRecurringRuleAsync(int daysMask, int startMinuteOfDay, int endMinuteOfDay) =>
        TrySendAsync(new ClientMessage
        {
            Type = PipeMessageTypes.AddRecurringRule,
            DaysMask = daysMask,
            StartMinuteOfDay = startMinuteOfDay,
            EndMinuteOfDay = endMinuteOfDay
        });

    public Task<bool> SendUpdateRecurringRuleAsync(
        string ruleId, int daysMask, int startMinuteOfDay, int endMinuteOfDay, bool enabled) =>
        TrySendAsync(new ClientMessage
        {
            Type = PipeMessageTypes.UpdateRecurringRule,
            RuleId = ruleId,
            DaysMask = daysMask,
            StartMinuteOfDay = startMinuteOfDay,
            EndMinuteOfDay = endMinuteOfDay,
            Enabled = enabled
        });

    public Task<bool> SendToggleRecurringRuleAsync(string ruleId, bool enabled) =>
        TrySendAsync(new ClientMessage
        {
            Type = PipeMessageTypes.ToggleRecurringRule,
            RuleId = ruleId,
            Enabled = enabled
        });

    public Task<bool> SendDeleteRecurringRuleAsync(string ruleId) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.DeleteRecurringRule, RuleId = ruleId });

    public Task<bool> SendCancelRecurringRulePendingAsync(string ruleId) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.CancelRecurringRulePending, RuleId = ruleId });

    public Task<bool> SendRequestEmergencyChallengeAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.RequestEmergencyChallenge });

    public Task<bool> SendSubmitEmergencyChallengeAsync(Guid challengeId, string answer) =>
        TrySendAsync(new ClientMessage
        {
            Type = PipeMessageTypes.SubmitEmergencyChallenge,
            ChallengeId = challengeId,
            Answer = answer
        });

    public Task<bool> SendCheckUpdatesAsync(bool manual = true) =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.CheckUpdates, Manual = manual });

    public Task<bool> SendStartUpdateAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.StartUpdate });

    public Task<bool> SendGetUpdateStateAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.GetUpdateState });

#if DEBUG
    /// <summary>Дев-кнопка: мгновенная остановка CoreService + Watchdog без закрытия UiAgent.</summary>
    public Task<bool> SendDevForceStopServicesAsync() =>
        TrySendAsync(new ClientMessage { Type = PipeMessageTypes.DevForceStopServices });
#endif

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            NamedPipeClientStream? stream = null;

            try
            {
                stream = new NamedPipeClientStream(
                    ".", LimiterConstants.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);

                using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    connectCts.CancelAfter(ConnectTimeout);
                    await stream.ConnectAsync(connectCts.Token).ConfigureAwait(false);
                }

                var writer = new StreamWriter(stream, new UTF8Encoding(false), 4096, leaveOpen: true)
                {
                    AutoFlush = true
                };

                _writer = writer;
                SetConnected(true);

                await SendCoreAsync(new ClientMessage { Type = PipeMessageTypes.GetSnapshot }, ct).ConfigureAwait(false);

                using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var heartbeatLoop = HeartbeatLoopAsync(sessionCts.Token);

                try
                {
                    await ReadLoopAsync(stream, sessionCts.Token).ConfigureAwait(false);
                }
                finally
                {
                    sessionCts.Cancel();

                    try
                    {
                        await heartbeatLoop.ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
                    {
                        // соединение закрывается
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception)
            {
                // служба недоступна, соединение оборвалось или канал закрыт - просто пробуем снова
            }
            finally
            {
                _writer = null;
                SetConnected(false);
                stream?.Dispose();
            }

            try
            {
                await Task.Delay(ReconnectDelay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task ReadLoopAsync(NamedPipeClientStream stream, CancellationToken ct)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false), false, 4096, leaveOpen: true);

        while (!ct.IsCancellationRequested)
        {
            string? line;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                readCts.CancelAfter(ReadInactivityTimeout);
                try
                {
                    line = await reader.ReadLineAsync(readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // Служба молчит дольше допустимого: рвем зависшее соединение и переподключаемся.
                    throw new TimeoutException("Pipe read inactivity timeout");
                }
            }

            if (line is null)
            {
                return;
            }

            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            ServerMessage? message;
            try
            {
                message = JsonSerializer.Deserialize<ServerMessage>(line, PipeJson.Options);
            }
            catch (JsonException)
            {
                continue;
            }

            if (message is not null)
            {
                Dispatch(message);
            }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var idleSeconds = AfkMonitor.GetIdleSeconds();
            var heartbeat = new ClientMessage
            {
                Type = PipeMessageTypes.Heartbeat,
                IsAfk = idleSeconds >= LimiterConstants.AfkThresholdSeconds,
                IdleSeconds = idleSeconds
            };

            await SendCoreAsync(heartbeat, ct).ConfigureAwait(false);
            await Task.Delay(HeartbeatInterval, ct).ConfigureAwait(false);
        }
    }

    private void Dispatch(ServerMessage message)
    {
        switch (message.Type)
        {
            case PipeMessageTypes.StatusSnapshot:
                SnapshotReceived?.Invoke(this, StatusSnapshot.FromMessage(message));
                break;

            case PipeMessageTypes.AlertEvent:
                AlertReceived?.Invoke(this, new AlertEvent(
                    message.Kind ?? string.Empty,
                    message.GraceRemainingSeconds,
                    message.GameName,
                    message.BlockEndsAtUtc,
                    DateTimeOffset.UtcNow));
                break;

            case PipeMessageTypes.SoftClosePids:
                SoftCloseRequested?.Invoke(this, message.Pids);
                break;

            case PipeMessageTypes.MinimizePids:
                MinimizeRequested?.Invoke(this, message.Pids);
                break;

            case PipeMessageTypes.ShutdownAgent:
                ShutdownRequested?.Invoke(this, EventArgs.Empty);
                break;

            case PipeMessageTypes.EmergencyChallengeIssued:
                EmergencyChallengeReceived?.Invoke(this, new EmergencyChallengeInfo(
                    message.ChallengeId,
                    message.ChallengeText ?? string.Empty,
                    message.MinTypingSeconds,
                    message.ExpiresAtUtc,
                    DateTimeOffset.UtcNow));
                break;

            case PipeMessageTypes.EmergencyUnlockResult:
                EmergencyUnlockResultReceived?.Invoke(this, new EmergencyUnlockResult(
                    message.Success,
                    message.Message ?? string.Empty,
                    DateTimeOffset.UtcNow));
                break;

            case PipeMessageTypes.CommandError:
                CommandErrorReceived?.Invoke(this, message.Message ?? string.Empty);
                break;

            case PipeMessageTypes.UpdateState:
                if (message.Update is not null)
                {
                    UpdateStateReceived?.Invoke(this, message.Update);
                }

                break;
        }
    }

    private async Task<bool> TrySendAsync(ClientMessage message)
    {
        if (!_connected)
        {
            return false;
        }

        try
        {
            await SendCoreAsync(message, CancellationToken.None).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException
            or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Пишет одну NDJSON-строку; при сбое бросает исключение (сессия переподключится).</summary>
    private async Task SendCoreAsync(ClientMessage message, CancellationToken ct)
    {
        var writer = _writer ?? throw new InvalidOperationException("Нет соединения с CoreService");

        var json = JsonSerializer.Serialize(message, PipeJson.Options);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(SendTimeout);

        await _writeLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
        try
        {
            await writer.WriteLineAsync(json.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private void SetConnected(bool connected)
    {
        if (_connected == connected)
        {
            return;
        }

        _connected = connected;
        ConnectionChanged?.Invoke(this, connected);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);
}
