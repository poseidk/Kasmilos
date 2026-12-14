using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Kasmilos.Core.Services;

/// <summary>
/// Реальное принудительное закрытие игровых процессов с двухступенчатой схемой:
/// мягкий WM_CLOSE через UiAgent, затем TerminateProcess, затем сворачивание окна.
/// </summary>
public sealed class ProcessEnforcer(ILogger<ProcessEnforcer> logger)
{
    private const uint ProcessTerminate = 0x0001;
    private const long SoftCloseTimeoutMs = 5000;

    private readonly object _gate = new();

    // PID -> TickCount64 отправки мягкого закрытия
    private readonly Dictionary<int, long> _softCloseSentAt = [];

    // PID, которые не удалось завершить (kernel-античит) — сворачиваем окно каждый тик
    private readonly HashSet<int> _protectedPids = [];

    /// <summary>
    /// Завершает процесс немедленно. Возвращает false, если нет прав (например, процесс защищен античитом).
    /// </summary>
    public bool KillImmediate(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        var handle = OpenProcess(ProcessTerminate, false, pid);
        if (handle == IntPtr.Zero)
        {
            logger.LogWarning(
                "OpenProcess(PROCESS_TERMINATE) denied for PID={Pid}, Win32 error {Error}", pid, Marshal.GetLastWin32Error());
            return false;
        }

        try
        {
            if (TerminateProcess(handle, 1))
            {
                logger.LogInformation("Terminated game process PID={Pid}", pid);
                return true;
            }

            logger.LogWarning(
                "TerminateProcess failed for PID={Pid}, Win32 error {Error}", pid, Marshal.GetLastWin32Error());
            return false;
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
            Prune(_softCloseSentAt, gamesByPid);
            Prune(_protectedPids, gamesByPid);

            softCloseBatch = [];

            foreach (var (pid, path) in gamesByPid)
            {
                if (_protectedPids.Contains(pid))
                {
                    continue;
                }

                if (_softCloseSentAt.TryGetValue(pid, out var sentAt))
                {
                    // Мягкое закрытие уже отправлено: ждем 5 c, потом завершаем принудительно.
                    if (now - sentAt < SoftCloseTimeoutMs)
                    {
                        continue;
                    }

                    _softCloseSentAt.Remove(pid);
                    if (!KillImmediate(pid))
                    {
                        MarkProtectedLocked(pid, path);
                    }

                    continue;
                }

                if (immediate)
                {
                    if (!KillImmediate(pid))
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
                _softCloseSentAt[pid] = now;
            }

            minimizeBatch = _protectedPids.ToList();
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
        if (!_protectedPids.Add(pid))
        {
            return;
        }

        _softCloseSentAt.Remove(pid);
        logger.LogWarning(
            "Cannot terminate PID={Pid} ({Path}) — process looks protected; falling back to window minimize", pid, path);
    }

    private static void Prune(Dictionary<int, long> map, Dictionary<int, string> gamesByPid)
    {
        foreach (var pid in map.Keys.Where(pid => !gamesByPid.ContainsKey(pid)).ToList())
        {
            map.Remove(pid);
        }
    }

    private static void Prune(HashSet<int> pids, Dictionary<int, string> gamesByPid)
    {
        pids.RemoveWhere(pid => !gamesByPid.ContainsKey(pid));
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

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
