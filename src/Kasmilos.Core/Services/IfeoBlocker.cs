using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace Kasmilos.Core.Services;

/// <summary>
/// Точечная блокировка запуска через Image File Execution Options.
/// Трогаем только заранее известные .exe игр и только собственные подключи <c>Kasmilos_*</c>,
/// причем в обеих ветках реестра: 32-битный Steam читает WOW64-представление.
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

    /// <summary>
    /// Включает или снимает IFEO-перехват для указанных исполняемых файлов.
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

        var paths = NormalizePaths(exePaths);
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

    /// <summary>Снимает все подключи Kasmilos_ и удаляет опустевшие ключи exe-файлов.</summary>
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
    /// Удаляет все подключи Kasmilos_ (используется в том числе из <c>--clear-ifeo</c>).
    /// Возвращает число удаленных подключей.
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

        // Точный путь без кавычек: по нему фильтром отсекаются одноименные .exe из других папок.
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
                // путь непригоден для IFEO — пропускаем
            }
        }

        return result;
    }

    private static string ComputeHookSuffix(string fullPath)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(fullPath.ToUpperInvariant()));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }
}
