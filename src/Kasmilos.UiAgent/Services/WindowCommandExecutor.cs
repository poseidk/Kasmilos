using System.Runtime.InteropServices;
using System.Text;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Воздействие на окна игровых процессов по команде CoreService:
/// мягкое закрытие (WM_CLOSE) или сворачивание (SW_MINIMIZE).
/// </summary>
internal static class WindowCommandExecutor
{
    private const uint WmClose = 0x0010;
    private const int SwMinimize = 6;
    private const int MinAllowedPid = 5;

    private static readonly string[] ProtectedWindowClasses = ["Shell_TrayWnd", "Progman", "WorkerW"];

    public static void RequestSoftClose(IReadOnlyList<int>? pids) =>
        ForEachWindow(pids, hwnd => PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero));

    public static void Minimize(IReadOnlyList<int>? pids) =>
        ForEachWindow(pids, hwnd => ShowWindowAsync(hwnd, SwMinimize));

    private static void ForEachWindow(IReadOnlyList<int>? pids, Action<IntPtr> action)
    {
        if (pids is null || pids.Count == 0)
        {
            return;
        }

        var selfPid = Environment.ProcessId;
        var targets = new HashSet<int>();

        foreach (var pid in pids)
        {
            if (pid < MinAllowedPid || pid == selfPid)
            {
                continue;
            }

            targets.Add(pid);
        }

        if (targets.Count == 0)
        {
            return;
        }

        EnumWindows(
            (hwnd, _) =>
            {
                if (IsProtectedWindow(hwnd))
                {
                    return true;
                }

                GetWindowThreadProcessId(hwnd, out var windowPid);
                if (targets.Contains((int)windowPid))
                {
                    action(hwnd);
                }

                return true;
            },
            IntPtr.Zero);
    }

    private static bool IsProtectedWindow(IntPtr hwnd)
    {
        var buffer = new StringBuilder(64);
        if (GetClassName(hwnd, buffer, buffer.Capacity) <= 0)
        {
            return false;
        }

        var className = buffer.ToString();
        foreach (var protectedClass in ProtectedWindowClasses)
        {
            if (string.Equals(className, protectedClass, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hwnd, StringBuilder className, int maxCount);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(IntPtr hwnd, int nCmdShow);
}
