using System.Security.Cryptography;
using System.Text;
using Kasmilos.Shared;
using Microsoft.Win32;

namespace Kasmilos.Core.Services;

/// <summary>
/// Targeted launch blocking through Image File Execution Options.
/// Only known game .exe files and our own <c>Kasmilos_*</c> subkeys are touched, in both
/// registry views: 32-bit Steam reads the WOW64 view.
/// </summary>
public sealed class IfeoBlocker(ILogger<IfeoBlocker> logger)
{
    private const string IfeoRootPath = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Image File Execution Options";
    private const string HookPrefix = "Kasmilos_";
    private const string UseFilterValueName = "UseFilter";
    private const string FilterFullPathValueName = "FilterFullPath";
    private const string DebuggerValueName = "Debugger";
    private const string BlockedArgument = "--blocked";

    private static readonly RegistryView[] RegistryViews = [RegistryView.Registry64, RegistryView.Registry32];

    private static readonly HashSet<string> ForbiddenExecutableNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe",
        "winlogon.exe",
        "lsass.exe",
        "csrss.exe",
        "smss.exe",
        "services.exe",
        "svchost.exe",
        "dwm.exe",
        "taskmgr.exe",
        "cmd.exe",
        "powershell.exe",
        "pwsh.exe",
        "conhost.exe",
        "consent.exe",
        "mmc.exe",
        "regedit.exe",
        "Kasmilos.Core.exe",
        "Kasmilos.Guard.exe",
        "Kasmilos.UiAgent.exe",
        "KasmilosSetup.exe",
        "KasmilosUninstaller.exe"
    };

    /// <summary>
    /// Enables or removes IFEO hooks for the given executables.
    /// </summary>
    public void SyncBlockedExecutables(IEnumerable<string> exePaths, string uiAgentPath, bool blockActive)
    {
        if (!blockActive)
        {
            RemoveAllHooks();
            return;
        }

        if (string.IsNullOrWhiteSpace(uiAgentPath))
        {
            logger.LogWarning("IFEO blocking skipped: UiAgent path is unknown");
            return;
        }

        var normalized = NormalizePaths(exePaths);
        var paths = new List<string>(normalized.Count);
        foreach (var path in normalized)
        {
            if (IsForbiddenExecutable(path))
            {
                logger.LogWarning("IFEO blocking refused for protected executable {Path}", path);
                continue;
            }

            paths.Add(path);
        }

        if (paths.Count == 0)
        {
            return;
        }

        var debuggerCommand = $"\"{uiAgentPath}\" {BlockedArgument}";
        var blocked = 0;

        foreach (var view in RegistryViews)
        {
            try
            {
                using var ifeo = OpenIfeoRoot(view, create: true);
                if (ifeo is null)
                {
                    continue;
                }

                foreach (var path in paths)
                {
                    if (BlockExecutable(ifeo, path, debuggerCommand))
                    {
                        blocked++;
                    }
                }
            }
            catch (Exception ex) when (IsRegistryError(ex))
            {
                logger.LogWarning(ex, "IFEO sync failed for registry view {View}", view);
            }
        }

        logger.LogInformation(
            "IFEO hooks active for {Count} known game executable(s), {Blocked} key(s) written in both registry views",
            paths.Count, blocked);
    }

    /// <summary>Removes all Kasmilos_ subkeys and deletes emptied exe keys.</summary>
    public int RemoveAllHooks()
    {
        var removed = ClearAll(message => logger.LogInformation("{Message}", message));
        if (removed > 0)
        {
            logger.LogInformation("IFEO hooks removed: {Count}", removed);
        }

        return removed;
    }

    /// <summary>
    /// Removes all Kasmilos_ subkeys, including from <c>--clear-ifeo</c>.
    /// Returns the number of removed subkeys.
    /// </summary>
    public static int ClearAll(Action<string>? log = null)
    {
        var removed = 0;

        foreach (var view in RegistryViews)
        {
            try
            {
                using var ifeo = OpenIfeoRoot(view, create: false);
                if (ifeo is null)
                {
                    continue;
                }

                foreach (var exeName in ifeo.GetSubKeyNames())
                {
                    bool removeExeKey;

                    using (var exeKey = ifeo.OpenSubKey(exeName, writable: true))
                    {
                        if (exeKey is null)
                        {
                            continue;
                        }

                        foreach (var hookName in exeKey.GetSubKeyNames())
                        {
                            if (!hookName.StartsWith(HookPrefix, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }

                            exeKey.DeleteSubKeyTree(hookName, throwOnMissingSubKey: false);
                            removed++;
                        }

                        removeExeKey = exeKey.GetSubKeyNames().Length == 0 && HasOnlyOwnValues(exeKey);
                    }

                    if (!removeExeKey)
                    {
                        continue;
                    }

                    ifeo.DeleteSubKeyTree(exeName, throwOnMissingSubKey: false);
                    log?.Invoke($"Removed empty IFEO key '{exeName}' ({view})");
                }
            }
            catch (Exception ex) when (IsRegistryError(ex))
            {
                log?.Invoke($"IFEO cleanup failed for registry view {view}: {ex.Message}");
            }
        }

        return removed;
    }

    private static bool BlockExecutable(RegistryKey ifeo, string fullPath, string debuggerCommand)
    {
        if (IsForbiddenExecutable(fullPath))
        {
            return false;
        }

        var exeName = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(exeName))
        {
            return false;
        }

        using var exeKey = ifeo.CreateSubKey(exeName, writable: true);
        if (exeKey is null)
        {
            return false;
        }

        exeKey.SetValue(UseFilterValueName, 1, RegistryValueKind.DWord);

        using var hookKey = exeKey.CreateSubKey(HookPrefix + ComputeHookSuffix(fullPath), writable: true);
        if (hookKey is null)
        {
            return false;
        }

        // Exact unquoted path: the filter uses it to skip same-named .exe files in other folders.
        hookKey.SetValue(FilterFullPathValueName, fullPath, RegistryValueKind.String);
        hookKey.SetValue(DebuggerValueName, debuggerCommand, RegistryValueKind.String);

        return true;
    }

    private static RegistryKey? OpenIfeoRoot(RegistryView view, bool create)
    {
        using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
        return create
            ? baseKey.CreateSubKey(IfeoRootPath, writable: true)
            : baseKey.OpenSubKey(IfeoRootPath, writable: true);
    }

    private static bool HasOnlyOwnValues(RegistryKey key) =>
        key.GetValueNames().All(name => string.Equals(name, UseFilterValueName, StringComparison.OrdinalIgnoreCase));

    private static bool IsRegistryError(Exception ex) =>
        ex is UnauthorizedAccessException or System.Security.SecurityException
            or IOException or ObjectDisposedException or PlatformNotSupportedException;

    private static List<string> NormalizePaths(IEnumerable<string> exePaths)
    {
        var result = new List<string>();

        foreach (var exePath in exePaths)
        {
            if (string.IsNullOrWhiteSpace(exePath))
            {
                continue;
            }

            try
            {
                var full = Path.GetFullPath(exePath);
                if (result.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                result.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                // Path is unusable for IFEO; skip it.
            }
        }

        return result;
    }

    private static bool IsForbiddenExecutable(string fullPath)
    {
        var exeName = Path.GetFileName(fullPath);
        if (!string.IsNullOrEmpty(exeName) && ForbiddenExecutableNames.Contains(exeName))
        {
            return true;
        }

        var windowsDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        return IsUnderDirectory(fullPath, windowsDir)
            || IsUnderDirectory(fullPath, LimiterConstants.InstallDirectory)
            || IsUnderDirectory(fullPath, LimiterConstants.DataDirectory);
    }

    private static bool IsUnderDirectory(string fullPath, string directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return false;
        }

        try
        {
            var normalizedDir = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var normalizedPath = Path.GetFullPath(fullPath);

            return normalizedPath.StartsWith(normalizedDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    normalizedPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    normalizedDir,
                    StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private static string ComputeHookSuffix(string fullPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
