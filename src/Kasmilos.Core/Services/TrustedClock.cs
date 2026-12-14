using System.Net;
using System.Net.Sockets;

namespace Kasmilos.Core.Services;

/// <summary>
/// Источник доверенного UTC-времени. После удачной NTP-синхронизации время
/// отсчитывается от якоря <see cref="Environment.TickCount64"/>, поэтому перевод
/// системных часов не влияет на игровые сутки и лимиты.
/// </summary>
public sealed class TrustedClock(ILogger<TrustedClock> logger)
{
    private const int NtpPort = 123;
    private const int NtpPacketSize = 48;
    private const long NtpEpochOffsetSeconds = 2_208_988_800L; // 1900-01-01 -> 1970-01-01

    private static readonly TimeSpan ServerTimeout = TimeSpan.FromSeconds(3);

    private static readonly string[] NtpServers =
    [
        "pool.ntp.org",
        "time.google.com",
        "time.cloudflare.com"
    ];

    private readonly object _gate = new();

    public bool IsNtpVerified { get; private set; }
    public DateTimeOffset? NtpUtc { get; private set; }
    public long TickAnchor { get; private set; }

    /// <summary>
    /// Пробует NTP-серверы по очереди. Возвращает true, если хотя бы один ответил.
    /// </summary>
    public async Task<bool> SyncWithNtpAsync(CancellationToken ct)
    {
        foreach (var server in NtpServers)
        {
            if (ct.IsCancellationRequested)
            {
                return IsNtpVerified;
            }

            try
            {
                var utc = await QueryNtpAsync(server, ct).ConfigureAwait(false);
                if (utc is null)
                {
                    logger.LogWarning("NTP sync with {Server} failed: no valid response", server);
                    continue;
                }

                lock (_gate)
                {
                    NtpUtc = utc.Value;
                    TickAnchor = Environment.TickCount64;
                    IsNtpVerified = true;
                }

                logger.LogInformation("NTP sync with {Server} succeeded: {Utc:O}", server, utc.Value);
                return true;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return IsNtpVerified;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "NTP sync with {Server} failed", server);
            }
        }

        logger.LogWarning("NTP sync failed for all servers: {Servers}", string.Join(", ", NtpServers));
        return false;
    }

    public DateTimeOffset GetTrustedUtcNow()
    {
        lock (_gate)
        {
            if (IsNtpVerified && NtpUtc is { } ntpUtc)
            {
                var elapsed = Environment.TickCount64 - TickAnchor;
                return ntpUtc + TimeSpan.FromMilliseconds(elapsed);
            }
        }

        return DateTimeOffset.UtcNow;
    }

    private static async Task<DateTimeOffset?> QueryNtpAsync(string host, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(ServerTimeout);
        var token = timeoutCts.Token;

        var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        var address = Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetwork)
                      ?? Array.Find(addresses, a => a.AddressFamily == AddressFamily.InterNetworkV6);
        if (address is null)
        {
            return null;
        }

        using var socket = new Socket(address.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        socket.Connect(new IPEndPoint(address, NtpPort));

        var request = new byte[NtpPacketSize];
        request[0] = 0x1B; // LI = 0, VN = 3, Mode = 3 (client)

        await socket.SendAsync(request.AsMemory(), SocketFlags.None, token).ConfigureAwait(false);

        var response = new byte[NtpPacketSize];
        var received = await socket.ReceiveAsync(response.AsMemory(), SocketFlags.None, token).ConfigureAwait(false);
        if (received < NtpPacketSize)
        {
            return null;
        }

        // LI = 3 — сервер не синхронизирован, ответу доверять нельзя; stratum 0 — kiss-o'-death.
        if ((response[0] >> 6) == 3 || response[1] == 0)
        {
            return null;
        }

        var seconds = (long)ReadUInt32BigEndian(response, 40);
        var fraction = ReadUInt32BigEndian(response, 44);
        if (seconds == 0)
        {
            return null;
        }

        var unixSeconds = seconds - NtpEpochOffsetSeconds + fraction / 4_294_967_296.0;
        return DateTimeOffset.UnixEpoch.AddSeconds(unixSeconds);
    }

    private static uint ReadUInt32BigEndian(byte[] buffer, int offset) =>
        ((uint)buffer[offset] << 24)
        | ((uint)buffer[offset + 1] << 16)
        | ((uint)buffer[offset + 2] << 8)
        | buffer[offset + 3];
}
