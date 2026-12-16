using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Kasmilos.Core.Services;

/// <summary>
/// Запускает <c>Kasmilos.UiAgent.exe</c> в активной пользовательской сессии (Session 1+)
/// из системной службы (Session 0). Работает только когда процесс размещён как Windows-служба.
/// </summary>
public sealed class SessionLauncher(ILogger<SessionLauncher> logger)
{
    private const string UiAgentProcessName = "Kasmilos.UiAgent";
    private const uint InvalidSessionId = 0xFFFFFFFF;
    private const uint MaxAllowed = 0x02000000;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint NormalPriorityClass = 0x00000020;
    private const int ErrorNoToken = 1008;

    // Между реальными попытками запуска минимум 5 секунд, чтобы не спамить
    // на экране входа (Winlogon), когда токен пользователя ещё не готов.
    private const long LaunchThrottleMs = 5000;

    private long _nextLaunchAttemptAt;

    /// <summary>
    /// Убеждается, что в активной консольной сессии запущен UiAgent.
    /// В консольном режиме разработки (не служба) не делает ничего.
    /// </summary>
    public void EnsureUiAgentRunning(string uiAgentExePath)
    {
        if (!WindowsServiceHelpers.IsWindowsService())
        {
            return;
        }

        var activeSessionId = WTSGetActiveConsoleSessionId();
        if (activeSessionId == InvalidSessionId)
        {
            return;
        }

        if (IsUiAgentRunningInSession((int)activeSessionId, uiAgentExePath))
        {
            return;
        }

        if (Environment.TickCount64 < Volatile.Read(ref _nextLaunchAttemptAt))
        {
            return;
        }

        Volatile.Write(ref _nextLaunchAttemptAt, Environment.TickCount64 + LaunchThrottleMs);

        try
        {
            LaunchInSession((int)activeSessionId, uiAgentExePath);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to launch UiAgent in session {SessionId}", activeSessionId);
        }
    }

    private static bool IsUiAgentRunningInSession(int sessionId, string uiAgentExePath)
    {
        foreach (var process in Process.GetProcessesByName(UiAgentProcessName))
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != sessionId)
                    {
                        continue;
                    }

                    string? processPath = null;
                    try
                    {
                        processPath = process.MainModule?.FileName;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or UnauthorizedAccessException)
                    {
                        // Путь недоступен — ориентируемся только на имя процесса и сессию.
                    }

                    if (!string.IsNullOrEmpty(processPath) && !PathsEqual(processPath, uiAgentExePath))
                    {
                        continue;
                    }

                    return true;
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or Win32Exception or UnauthorizedAccessException)
                {
                    // Процесс уже завершился или недоступен — считаем, что его нет.
                }
            }
        }

        return false;
    }

    private static bool PathsEqual(string first, string second)
    {
        try
        {
            var a = Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var b = Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private void LaunchInSession(int sessionId, string uiAgentExePath)
    {
        if (!WTSQueryUserToken((uint)sessionId, out var userToken))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorNoToken)
            {
                // Пользователь ещё не вошёл (экран входа/Winlogon) — тихо выходим.
                return;
            }

            throw new Win32Exception(error, $"WTSQueryUserToken failed for session {sessionId}");
        }

        var primaryToken = IntPtr.Zero;
        var envBlock = IntPtr.Zero;
        var procInfo = default(PROCESS_INFORMATION);

        try
        {
            if (!DuplicateTokenEx(
                    userToken,
                    MaxAllowed,
                    IntPtr.Zero,
                    SecurityImpersonationLevel.SecurityImpersonation,
                    TokenType.TokenPrimary,
                    out primaryToken))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "DuplicateTokenEx failed");
            }

            if (!CreateEnvironmentBlock(out envBlock, primaryToken, false))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateEnvironmentBlock failed");
            }

            var startupInfo = new STARTUPINFO
            {
                cb = Marshal.SizeOf<STARTUPINFO>(),
                lpDesktop = "winsta0\\default"
            };

            var commandLine = new StringBuilder($"\"{uiAgentExePath}\" --tray");
            var workingDirectory = Path.GetDirectoryName(uiAgentExePath) ?? string.Empty;

            if (!CreateProcessAsUserW(
                    primaryToken,
                    uiAgentExePath,
                    commandLine,
                    IntPtr.Zero,
                    IntPtr.Zero,
                    bInheritHandles: false,
                    CreateUnicodeEnvironment | NormalPriorityClass,
                    envBlock,
                    workingDirectory,
                    ref startupInfo,
                    out procInfo))
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateProcessAsUserW failed");
            }

            logger.LogInformation("UiAgent launched in session {SessionId} (PID {Pid})", sessionId, procInfo.dwProcessId);
        }
        finally
        {
            if (procInfo.hThread != IntPtr.Zero)
            {
                CloseHandle(procInfo.hThread);
            }

            if (procInfo.hProcess != IntPtr.Zero)
            {
                CloseHandle(procInfo.hProcess);
            }

            if (envBlock != IntPtr.Zero)
            {
                DestroyEnvironmentBlock(envBlock);
            }

            if (primaryToken != IntPtr.Zero)
            {
                CloseHandle(primaryToken);
            }

            CloseHandle(userToken);
        }
    }

    private enum SecurityImpersonationLevel
    {
        SecurityIdentification = 1,
        SecurityImpersonation = 2
    }

    private enum TokenType
    {
        TokenPrimary = 1
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpReserved;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpDesktop;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQueryUserToken(uint sessionId, out IntPtr phToken);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(
        IntPtr hExistingToken,
        uint dwDesiredAccess,
        IntPtr lpTokenAttributes,
        SecurityImpersonationLevel impersonationLevel,
        TokenType tokenType,
        out IntPtr phNewToken);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool CreateEnvironmentBlock(out IntPtr lpEnvironment, IntPtr hToken, bool bInherit);

    [DllImport("userenv.dll", SetLastError = true)]
    private static extern bool DestroyEnvironmentBlock(IntPtr lpEnvironment);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessAsUserW")]
    private static extern bool CreateProcessAsUserW(
        IntPtr hToken,
        string? lpApplicationName,
        StringBuilder lpCommandLine,
        IntPtr lpProcessAttributes,
        IntPtr lpThreadAttributes,
        bool bInheritHandles,
        uint dwCreationFlags,
        IntPtr lpEnvironment,
        string lpCurrentDirectory,
        ref STARTUPINFO lpStartupInfo,
        out PROCESS_INFORMATION lpProcessInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
