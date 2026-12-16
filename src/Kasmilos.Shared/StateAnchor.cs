using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Kasmilos.Shared;

public sealed record StateAnchorData(
    DateOnly CurrentGameDay,
    double PlayedSecondsToday,
    DateTimeOffset LastVerifiedUtc);

public enum StateAnchorReadStatus
{
    Missing,
    Valid,
    Invalid
}

/// <summary>
/// Shadow state anchor in the protected service registry branch
/// (<c>HKLM\SYSTEM\CurrentControlSet\Services\KasmilosCore\Parameters</c>).
/// Stores the current game day, played seconds, last verified UTC time, and an
/// HMAC-SHA256 integrity hash keyed with a DPAPI (LocalMachine) protected key.
/// </summary>
public sealed class StateAnchor
{
    public const string GameDayValueName = "CurrentGameDay";
    public const string PlayedSecondsValueName = "PlayedSecondsToday";
    public const string LastVerifiedValueName = "LastVerifiedUtc";
    public const string IntegrityHashValueName = "IntegrityHash";
    public const string IntegrityKeyValueName = "IntegrityKey";

    private static readonly byte[] KeyEntropy = Encoding.UTF8.GetBytes("Kasmilos.StateAnchor.v1");
    private const string PayloadVersion = "v1";

    private readonly ILogger? _logger;
    private readonly string _registryPath;

    public StateAnchor(ILogger? logger = null)
        : this(logger, LimiterConstants.CoreServiceParametersRegistryPath)
    {
    }

    public StateAnchor(ILogger? logger, string registryPath)
    {
        _logger = logger;
        _registryPath = registryPath;
    }

    public StateAnchorReadStatus TryRead(out StateAnchorData? data)
    {
        data = null;

        RegistryKey? key;
        try
        {
            key = Registry.LocalMachine.OpenSubKey(_registryPath, writable: false);
        }
        catch (Exception ex) when (IsRegistryAccessError(ex))
        {
            _logger?.LogDebug(ex, "State anchor registry key is unavailable: {Path}", _registryPath);
            return StateAnchorReadStatus.Missing;
        }

        if (key is null)
        {
            return StateAnchorReadStatus.Missing;
        }

        using (key)
        {
            try
            {
                var rawDay = key.GetValue(GameDayValueName);
                var rawPlayed = key.GetValue(PlayedSecondsValueName);
                var rawLast = key.GetValue(LastVerifiedValueName);
                var rawHash = key.GetValue(IntegrityHashValueName);
                var rawKey = key.GetValue(IntegrityKeyValueName);

                if (rawDay is null && rawPlayed is null && rawLast is null && rawHash is null && rawKey is null)
                {
                    return StateAnchorReadStatus.Missing;
                }

                if (rawDay is not string dayText
                    || rawPlayed is not string playedText
                    || rawLast is not string lastText
                    || rawHash is not string hashHex
                    || rawKey is not byte[] protectedKey)
                {
                    _logger?.LogWarning("State anchor has incomplete or malformed values");
                    return StateAnchorReadStatus.Invalid;
                }

                if (!DateOnly.TryParseExact(
                        dayText, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    || !double.TryParse(
                        playedText, NumberStyles.Float, CultureInfo.InvariantCulture, out var played)
                    || double.IsNaN(played) || double.IsInfinity(played)
                    || !DateTimeOffset.TryParse(
                        lastText, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var last))
                {
                    _logger?.LogWarning("State anchor contains unparsable values");
                    return StateAnchorReadStatus.Invalid;
                }

                var keyBytes = ProtectedData.Unprotect(protectedKey, KeyEntropy, DataProtectionScope.LocalMachine);
                var expected = ComputeIntegrityHash(keyBytes, day, played, last);
                var actualBytes = TryParseHex(hashHex);
                if (actualBytes is null
                    || !CryptographicOperations.FixedTimeEquals(expected, actualBytes))
                {
                    _logger?.LogWarning("State anchor integrity hash mismatch");
                    return StateAnchorReadStatus.Invalid;
                }

                data = new StateAnchorData(day, Math.Max(0, played), last);
                return StateAnchorReadStatus.Valid;
            }
            catch (CryptographicException ex)
            {
                _logger?.LogWarning(ex, "State anchor protects key cannot be decrypted");
                return StateAnchorReadStatus.Invalid;
            }
            catch (Exception ex) when (IsRegistryAccessError(ex))
            {
                _logger?.LogDebug(ex, "State anchor values are unreadable");
                return StateAnchorReadStatus.Missing;
            }
        }
    }

    public bool Save(LimiterState state)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(_registryPath, writable: true);
            if (key is null)
            {
                _logger?.LogDebug("State anchor registry key could not be created: {Path}", _registryPath);
                return false;
            }

            var keyBytes = GetOrCreateIntegrityKey(key);
            if (keyBytes is null)
            {
                return false;
            }

            var day = state.CurrentGameDay;
            var played = Math.Max(0, state.PlayedSecondsToday);
            var last = state.LastVerifiedUtc;
            var hash = ComputeIntegrityHash(keyBytes, day, played, last);

            key.SetValue(GameDayValueName, day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                RegistryValueKind.String);
            key.SetValue(PlayedSecondsValueName, played.ToString("R", CultureInfo.InvariantCulture),
                RegistryValueKind.String);
            key.SetValue(LastVerifiedValueName, last.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
                RegistryValueKind.String);
            key.SetValue(IntegrityHashValueName, Convert.ToHexString(hash), RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (IsRegistryAccessError(ex) || ex is CryptographicException)
        {
            _logger?.LogWarning(ex, "Failed to write state anchor to {Path}", _registryPath);
            return false;
        }
    }

    private byte[]? GetOrCreateIntegrityKey(RegistryKey key)
    {
        try
        {
            if (key.GetValue(IntegrityKeyValueName) is byte[] protectedKey)
            {
                var existing = ProtectedData.Unprotect(protectedKey, KeyEntropy, DataProtectionScope.LocalMachine);
                if (existing.Length == 32)
                {
                    return existing;
                }
            }
        }
        catch (CryptographicException)
        {
            // Key is corrupted or was created on another machine; recreate it.
        }

        var keyBytes = RandomNumberGenerator.GetBytes(32);
        var protectedNew = ProtectedData.Protect(keyBytes, KeyEntropy, DataProtectionScope.LocalMachine);
        key.SetValue(IntegrityKeyValueName, protectedNew, RegistryValueKind.Binary);
        return keyBytes;
    }

    private static byte[] ComputeIntegrityHash(
        byte[] keyBytes, DateOnly day, double played, DateTimeOffset lastVerifiedUtc)
    {
        var payload = string.Concat(
            PayloadVersion,
            "|",
            day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            "|",
            played.ToString("R", CultureInfo.InvariantCulture),
            "|",
            lastVerifiedUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        return HMACSHA256.HashData(keyBytes, Encoding.UTF8.GetBytes(payload));
    }

    private static byte[]? TryParseHex(string text)
    {
        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsRegistryAccessError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ObjectDisposedException or PlatformNotSupportedException;
}
