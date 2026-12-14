using System.Runtime.InteropServices;
using Kasmilos.Shared;

namespace Kasmilos.UiAgent.Services;

/// <summary>
/// Простой пользователя определяется только по вводу с клавиатуры/мыши
/// (никакие фоновые процессы и звук не считаются активностью).
/// </summary>
public static class AfkMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = false)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    /// <summary>
    /// Время с последнего ввода в секундах. Ноль, если получить его не удалось
    /// (fail-closed: неизвестный простой трактуется как активность).
    /// </summary>
    public static int GetIdleSeconds()
    {
        var info = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (!GetLastInputInfo(ref info))
        {
            return 0;
        }

        // dwTime - 32-битный tick; unchecked-разность корректна и при переполнении счетчика.
        var idleMs = unchecked((uint)Environment.TickCount - info.dwTime);
        var seconds = idleMs / 1000u;
        return seconds > int.MaxValue ? int.MaxValue : (int)seconds;
    }

    public static bool IsAfk => GetIdleSeconds() >= LimiterConstants.AfkThresholdSeconds;
}
