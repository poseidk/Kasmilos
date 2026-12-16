using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.ServiceProcess;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Проверяет состояние службы KasmilosCore и умеет поднять защиту из UI
/// через UAC-запуск <c>Kasmilos.Core.exe --start-protection</c>.
/// </summary>
public static class ServiceStatusHelper
{
    private const int ErrorCancelled = 1223;
    private static readonly TimeSpan StatusCacheLifetime = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartCompletionTimeout = TimeSpan.FromSeconds(20);

    private static readonly object CacheGate = new();
    private static bool _cachedRunning;
    private static DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private static string? _cachedExecutablePath;

    public static bool IsServiceInstalled()
    {
        try
        {
            using var controller = new ServiceController(LimiterConstants.CoreServiceName);
            _ = controller.Status;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public static bool IsServiceRunning()
    {
        try
        {
            using var controller = new ServiceController(LimiterConstants.CoreServiceName);
            return controller.Status == ServiceControllerStatus.Running;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Короткоживущий кэш, чтобы секундный тик UI не опрашивал SCM каждый раз.</summary>
    public static bool IsServiceRunningCached()
    {
        lock (CacheGate)
        {
            if (DateTimeOffset.UtcNow - _cachedAt < StatusCacheLifetime)
            {
                return _cachedRunning;
            }

            _cachedRunning = IsServiceRunning();
            _cachedAt = DateTimeOffset.UtcNow;
            return _cachedRunning;
        }
    }

    /// <summary>Свежий запрос состояния службы в обход кэша (перед оффлайн-записью в state.bin).</summary>
    public static bool IsServiceRunningFresh()
    {
        var running = IsServiceRunning();

        lock (CacheGate)
        {
            _cachedRunning = running;
            _cachedAt = DateTimeOffset.UtcNow;
        }

        return running;
    }

    /// <summary>
    /// Запускает защиту от имени администратора. Возвращает false, если пользователь отменил UAC
    /// (<see cref="ErrorCancelled"/>) или запуск невозможен.
    /// </summary>
    public static async Task<bool> StartServicesElevatedAsync()
    {
        var executablePath = ResolveCoreServicePath();
        if (executablePath is null)
        {
            return false;
        }

        try
        {
            var startInfo = new ProcessStartInfo(executablePath, "--start-protection")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(executablePath) ?? AppContext.BaseDirectory
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            using var timeout = new CancellationTokenSource(StartCompletionTimeout);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);

            lock (CacheGate)
            {
                _cachedAt = DateTimeOffset.MinValue;
            }

            return process.ExitCode == 0;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            // Пользователь отменил запрос UAC - защита остается выключенной.
            return false;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException
                                       or OperationCanceledException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Возвращает проверенный путь Kasmilos.Core.exe для UAC-запуска.
    /// В Release допустим только путь строго внутри доверенного каталога установки.
    /// </summary>
    private static string? ResolveCoreServicePath()
    {
        if (_cachedExecutablePath is not null && File.Exists(_cachedExecutablePath))
        {
            return _cachedExecutablePath;
        }

        var installDir = Path.GetFullPath(LimiterConstants.InstallDirectory)
            .TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var installedCore = Path.GetFullPath(Path.Combine(LimiterConstants.InstallDirectory, "Kasmilos.Core.exe"));
        var trustedInstallPath = installedCore.StartsWith(installDir, StringComparison.OrdinalIgnoreCase)
            ? installedCore
            : null;

#if DEBUG
        string[] candidates =
        [
            Path.Combine(AppContext.BaseDirectory, "Kasmilos.Core.exe"),
            trustedInstallPath ?? string.Empty
        ];
#else
        string[] candidates =
        [
            trustedInstallPath ?? string.Empty
        ];
#endif

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrEmpty(candidate) && File.Exists(candidate))
            {
                _cachedExecutablePath = candidate;
                return candidate;
            }
        }

        return null;
    }
}
