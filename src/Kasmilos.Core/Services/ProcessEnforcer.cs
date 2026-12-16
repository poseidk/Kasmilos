using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Kasmilos.Shared;

namespace Kasmilos.Core.Services;

/// <summary>
/// Реальное принудительное закрытие игровых процессов с двухступенчатой схемой:
/// мягкий WM_CLOSE через UiAgent, затем TerminateProcess, затем сворачивание окна.
/// </summary>
public sealed class ProcessEnforcer(ILogger<ProcessEnforcer> logger)
{
    private const uint ProcessTerminate = 0x0001;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const long SoftCloseTimeoutMs = 5000;
    private const int ImagePathBufferChars = 4096;

    private enum KillOutcome
    {
        Terminated,
        Denied,
        Refused
    }

    private static readonly HashSet<string> CriticalSystemProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "csrss.exe", "lsass.exe", "smss.exe", "wininit.exe", "winlogon.exe",
        "services.exe", "svchost.exe", "explorer.exe", "dwm.exe"
    };

    private static readonly string[] ProtectedDirectories = BuildProtectedDirectories();

    private readonly object _gate = new();

    // PID -> (путь игры, TickCount64 отправки мягкого закрытия)
    private readonly Dictionary<int, (string Path, long SentAt)> _softCloseSentAt = [];

    // PID -> путь образа процесса, который не удалось завершить (kernel-античит) — сворачиваем окно каждый тик.
    // Путь хранится, чтобы переиспользование PID не распространяло защиту на другой процесс.
    private readonly Dictionary<int, string> _protectedPids = [];

    /// <summary>
    /// Завершает процесс немедленно. Возвращает false, если нет прав, путь образа не совпал
    /// с ожидаемым или процесс защищён (системный/античит).
    /// </summary>
    public bool KillImmediate(int pid, string? expectedPath = null) =>
        KillImmediateCore(pid, expectedPath) == KillOutcome.Terminated;

    private KillOutcome KillImmediateCore(int pid, string? expectedPath)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            logger.LogWarning("Refusing to terminate protected system/self PID={Pid}", pid);
            return KillOutcome.Refused;
        }

        var handle = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate, false, pid);
        if (handle == IntPtr.Zero)
        {
            logger.LogWarning(
                "OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION|PROCESS_TERMINATE) denied for PID={Pid}, Win32 error {Error}",
                pid, Marshal.GetLastWin32Error());
            return KillOutcome.Denied;
        }

        try
        {
            var imagePath = TryGetProcessImagePath(handle, out var pathError);
            if (string.IsNullOrEmpty(imagePath))
            {
                logger.LogWarning(
                    "Refusing to terminate PID={Pid}: failed to read process image path, Win32 error {Error}",
                    pid, pathError);
                return KillOutcome.Refused;
            }

            if (!string.IsNullOrWhiteSpace(expectedPath)
                && !PathsEqual(imagePath, expectedPath))
            {
                logger.LogWarning(
                    "Refusing to terminate PID={Pid}: image path {Actual} does not match expected {Expected} (PID reuse guard)",
                    pid, imagePath, expectedPath);
                return KillOutcome.Refused;
            }

            if (IsProtectedProcess(pid, imagePath))
            {
                logger.LogWarning("Refusing to terminate protected process PID={Pid} ({Path})", pid, imagePath);
                return KillOutcome.Refused;
            }

            if (TerminateProcess(handle, 1))
            {
                logger.LogInformation("Terminated game process PID={Pid} ({Path})", pid, imagePath);
                return KillOutcome.Terminated;
            }

            logger.LogWarning(
                "TerminateProcess failed for PID={Pid} ({Path}), Win32 error {Error}",
                pid, imagePath, Marshal.GetLastWin32Error());
            return KillOutcome.Denied;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    /// <summary>
    /// Применяет политику закрытия к текущим игровым процессам.
    /// </summary>
    /// <param name="games">Текущие игровые процессы.</param>
    /// <param name="immediate">
    /// true — жесткая блокировка (заблокированный день или грейс уже истек): новые PID убиваются сразу.
    /// false — грейс только что истек: новым PID сначала отправляется мягкое закрытие.
    /// </param>
    public async Task EnforceKill(
        IReadOnlyCollection<(int Pid, string Path)> games,
        bool immediate,
        Func<List<int>, Task> requestSoftCloseAsync,
        Func<List<int>, Task> requestMinimizeFallbackAsync)
    {
        var now = Environment.TickCount64;
        var gamesByPid = games.ToDictionary(g => g.Pid, g => g.Path);

        List<int> softCloseBatch;
        List<int> minimizeBatch;

        lock (_gate)
        {
            PruneSoftClose(gamesByPid);
            PruneProtected(gamesByPid);

            softCloseBatch = [];

            foreach (var (pid, path) in gamesByPid)
            {
                if (_protectedPids.TryGetValue(pid, out var protectedPath) && PathsEqual(protectedPath, path))
                {
                    continue;
                }

                if (_softCloseSentAt.TryGetValue(pid, out var pending))
                {
                    if (!PathsEqual(pending.Path, path))
                    {
                        _softCloseSentAt.Remove(pid);
                    }
                    else if (now - pending.SentAt < SoftCloseTimeoutMs)
                    {
                        // Мягкое закрытие уже отправлено: ждем 5 c, потом завершаем принудительно.
                        continue;
                    }
                    else
                    {
                        _softCloseSentAt.Remove(pid);
                        if (KillImmediateCore(pid, path) == KillOutcome.Denied)
                        {
                            MarkProtectedLocked(pid, path);
                        }

                        continue;
                    }
                }

                if (immediate)
                {
                    if (KillImmediateCore(pid, path) == KillOutcome.Denied)
                    {
                        MarkProtectedLocked(pid, path);
                    }
                }
                else if (IsProcessAlive(pid))
                {
                    softCloseBatch.Add(pid);
                }
            }

            foreach (var pid in softCloseBatch)
            {
                _softCloseSentAt[pid] = (gamesByPid[pid], now);
            }

            minimizeBatch = _protectedPids.Keys.ToList();
        }

        if (softCloseBatch.Count > 0)
        {
            logger.LogInformation("Requesting soft close (WM_CLOSE) for PID(s) {Pids}", string.Join(", ", softCloseBatch));
            await SafeInvokeAsync(requestSoftCloseAsync, softCloseBatch).ConfigureAwait(false);
        }

        if (minimizeBatch.Count > 0)
        {
            logger.LogDebug("Minimizing window(s) of protected PID(s) {Pids}", string.Join(", ", minimizeBatch));
            await SafeInvokeAsync(requestMinimizeFallbackAsync, minimizeBatch).ConfigureAwait(false);
        }
    }

    private void MarkProtectedLocked(int pid, string path)
    {
        if (!_protectedPids.TryAdd(pid, NormalizeForCompare(path)))
        {
            return;
        }

        _softCloseSentAt.Remove(pid);
        logger.LogWarning(
            "Cannot terminate PID={Pid} ({Path}) — process looks protected; falling back to window minimize", pid, path);
    }

    private void PruneSoftClose(Dictionary<int, string> gamesByPid)
    {
        foreach (var pid in _softCloseSentAt.Keys.ToList())
        {
            if (!gamesByPid.TryGetValue(pid, out var path) || !PathsEqual(_softCloseSentAt[pid].Path, path))
            {
                _softCloseSentAt.Remove(pid);
            }
        }
    }

    private void PruneProtected(Dictionary<int, string> gamesByPid)
    {
        foreach (var pid in _protectedPids.Keys.ToList())
        {
            if (!gamesByPid.TryGetValue(pid, out var path) || !PathsEqual(_protectedPids[pid], path))
            {
                _protectedPids.Remove(pid);
            }
        }
    }

    private static string? TryGetProcessImagePath(IntPtr handle, out int error)
    {
        var buffer = new StringBuilder(ImagePathBufferChars);
        uint size = (uint)buffer.Capacity;
        if (QueryFullProcessImageNameW(handle, 0, buffer, ref size))
        {
            error = 0;
            return buffer.ToString(0, (int)size);
        }

        error = Marshal.GetLastWin32Error();
        return null;
    }

    private static bool IsProtectedProcess(int pid, string imagePath)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
        {
            return true;
        }

        if (CriticalSystemProcessNames.Contains(Path.GetFileName(imagePath)))
        {
            return true;
        }

        if (LimiterConstants.IsAntiCheatProcess(imagePath))
        {
            return true;
        }

        foreach (var directory in ProtectedDirectories)
        {
            if (IsSameOrUnder(imagePath, directory))
            {
                return true;
            }
        }

        return false;
    }

    private static string[] BuildProtectedDirectories()
    {
        var directories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        AddCandidate(directories, Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        AddCandidate(directories, Environment.GetEnvironmentVariable("SystemRoot"));
        AddCandidate(directories, Environment.GetEnvironmentVariable("windir"));
        AddCandidate(directories, @"C:\Windows");
        AddCandidate(directories, LimiterConstants.InstallDirectory);
        AddCandidate(directories, LimiterConstants.DataDirectory);
        return directories.ToArray();
    }

    private static void AddCandidate(HashSet<string> set, string? directory)
    {
        if (!string.IsNullOrWhiteSpace(directory))
        {
            set.Add(directory);
        }
    }

    private static bool PathsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(NormalizeForCompare(left), NormalizeForCompare(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSameOrUnder(string path, string directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        var normalizedPath = NormalizeForCompare(path);
        var normalizedDirectory = NormalizeForCompare(directory);
        if (string.Equals(normalizedPath, normalizedDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var prefix = normalizedDirectory.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedDirectory
            : normalizedDirectory + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeForCompare(string path)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return Path.TrimEndingDirectorySeparator(path);
        }
    }

    private static async Task SafeInvokeAsync(Func<List<int>, Task> action, List<int> pids)
    {
        try
        {
            await action(pids).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // UiAgent недоступен: канал связи восстановится сам, тик повторяет попытку
        }
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW")]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
