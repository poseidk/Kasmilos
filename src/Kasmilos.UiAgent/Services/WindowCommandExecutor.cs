using System.Runtime.InteropServices;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Воздействие на окна игровых процессов по команде CoreService:
/// мягкое закрытие (WM_CLOSE) или сворачивание (SW_MINIMIZE).
/// </summary>
internal static class WindowCommandExecutor
{
    private const uint WmClose = 0x0010;
    private const int SwMinimize = 6;

    public static void RequestSoftClose(IReadOnlyList<int> pids) =>
        ForEachWindow(pids, hwnd => PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero));

    public static void Minimize(IReadOnlyList<int> pids) =>
        ForEachWindow(pids, hwnd => ShowWindow(hwnd, SwMinimize));

    private static void ForEachWindow(IReadOnlyList<int> pids, Action<IntPtr> action)
    {
        if (pids.Count == 0)
        {
            return;
        }

        var targets = new HashSet<int>(pids);

        EnumWindows(
            (hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out var windowPid);
                if (targets.Contains((int)windowPid))
                {
                    action(hwnd);
                }

                return true;
            },
            IntPtr.Zero);
    }

    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);
}
