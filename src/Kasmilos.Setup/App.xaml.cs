using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using Kasmilos.Setup.Localization;
using Kasmilos.Shared;

namespace Kasmilos.Setup;

public partial class App : Application
{
    private const string DevArgument = "--dev";
    private const string StateArgument = "--state=";
    private const string LanguageArgument = "--lang=";
    private const string LegacyPreviewArgument = "--preview";
    private const string LegacyPreviewFinishArgument = "--preview-finish";
    private const string UninstallArgument = "--uninstall";
    private const string SelfDeleteArgument = "--self-delete";
    private const string SilentUpdateArgument = "--silent-update";
    private const int MoveFileDelayUntilReboot = 0x00000004;
    private const string TempUninstallerPrefix = "KasmilosUninstaller_";
    private const int TempUninstallerGuidHexLength = 32;

    private static readonly char[] ShellMetacharacters = ['&', '|', '>', '<', '^', '%', '"', '\r', '\n'];

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileEx(string lpExistingFileName, string? lpNewFileName, int dwFlags);

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // Тихий headless-режим для Core (Session 0 / LocalSystem): без WPF-окна и без
        // перезапуска из %TEMP% — установщик уже лежит в защищённом DataDirectory\Updates.
        if (e.Args.Contains(SilentUpdateArgument, StringComparer.OrdinalIgnoreCase))
        {
            RunSilentUpdate();
            return;
        }

        ShutdownMode = ShutdownMode.OnMainWindowClose;

        // Запущены из папки установки: перезапускаемся из %TEMP%, чтобы удаление могло
        // удалить собственный exe (Windows блокирует удаление запущенного файла).
        if (TryRestartFromTempIfNeeded(e.Args))
        {
            return;
        }

        // Временная копия помечает себя --self-delete и тихо чистит себя при выходе.
        if (e.Args.Contains(SelfDeleteArgument, StringComparer.OrdinalIgnoreCase))
        {
            Exit += (_, _) => ScheduleSelfDelete();
        }

#if DEBUG
        var legacyFinish = e.Args.Contains(LegacyPreviewFinishArgument, StringComparer.OrdinalIgnoreCase);
        var dev = legacyFinish
                  || e.Args.Contains(DevArgument, StringComparer.OrdinalIgnoreCase)
                  || e.Args.Contains(LegacyPreviewArgument, StringComparer.OrdinalIgnoreCase);
#else
        var legacyFinish = false;
        var dev = false;
#endif

        // --lang работает только рядом с --dev: реальная установка берет язык по локали ОС.
        var forcedLanguage = dev ? ParseLanguage(e.Args) : null;
        LocalizationManager.Current.Initialize(forcedLanguage);

        // Debug-сборка использует asInvoker, поэтому без --dev запускать реальные операции нельзя.
        if (!dev && !IsRunningAsAdministrator())
        {
            MessageBox.Show(
                LocalizationManager.Current.GetText("AppAdminRequiredMessage"),
                "Kasmilos Setup",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            Shutdown(1);
            return;
        }

        var devState = dev ? CreateDevState(e.Args, legacyFinish) : null;
        var uninstallRequested = e.Args.Contains(UninstallArgument, StringComparer.OrdinalIgnoreCase);
        var window = new MainWindow(devState, legacyFinish, uninstallRequested);
        MainWindow = window;
        window.Show();
    }

    /// <summary>
    /// Если процесс запущен из каталога установки, копирует его в %TEMP%\KasmilosUninstaller_&lt;guid&gt;.exe,
    /// запускает копию с теми же аргументами (+ --self-delete) и завершает текущий процесс.
    /// Процесс уже повышен (requireAdministrator), поэтому дочерняя копия не запросит UAC повторно.
    /// </summary>
    private bool TryRestartFromTempIfNeeded(string[] args)
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            return false;
        }

        var current = Path.GetFullPath(processPath);
        var installRoot = Path.GetFullPath(LimiterConstants.InstallDirectory)
                          + Path.DirectorySeparatorChar;
        if (!current.StartsWith(installRoot, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            var tempExe = Path.Combine(
                Path.GetTempPath(),
                $"KasmilosUninstaller_{Guid.NewGuid():N}.exe");
            File.Copy(current, tempExe, overwrite: true);

            var commandLine = string.Join(
                " ",
                args.Select(QuoteArgument).Append(SelfDeleteArgument));
            Process.Start(new ProcessStartInfo(tempExe, commandLine)
            {
                UseShellExecute = true,
                WorkingDirectory = Path.GetTempPath()
            });

            Shutdown(0);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                       or System.ComponentModel.Win32Exception)
        {
            // Не удалось перезапуститься из %TEMP% — продолжаем из текущего пути.
            return false;
        }
    }

    private static string QuoteArgument(string argument)
    {
        if (argument.Length > 0 && !argument.Any(char.IsWhiteSpace) && !argument.Contains('"'))
        {
            return argument;
        }

        return "\"" + argument.Replace("\"", "\\\"") + "\"";
    }

    private void RunSilentUpdate()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        if (!IsRunningAsLocalSystem() && !IsRunningAsAdministrator())
        {
            Shutdown(1);
            return;
        }

        var exitCode = 1;
        try
        {
            var engine = new SetupEngine();
            exitCode = engine.SilentUpdateAsync().GetAwaiter().GetResult();
        }
        catch (Exception)
        {
            exitCode = 1;
        }

        Shutdown(exitCode);
    }

    /// <summary>Тихая фоновая очистка временной копии: даёт процессу завершиться и удаляет exe.</summary>
    internal static void ScheduleSelfDelete()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            return;
        }

        if (!IsSafeSelfDeletePath(processPath, out var fullPath))
        {
            ScheduleDeleteOnReboot(processPath);
            return;
        }

        try
        {
            var cmdExe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
            var command = $"/c timeout /t 2 /nobreak >nul & del /f /q \"{fullPath}\"";
            var process = Process.Start(new ProcessStartInfo(cmdExe, command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });

            if (process is null)
            {
                ScheduleDeleteOnReboot(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception
                                       or InvalidOperationException)
        {
            // Очистка временной копии — best effort; безопасно откладываем удаление до перезагрузки.
            ScheduleDeleteOnReboot(fullPath);
        }
    }

    private static bool IsSafeSelfDeletePath(string processPath, out string fullPath)
    {
        fullPath = string.Empty;

        if (processPath.IndexOfAny(ShellMetacharacters) >= 0)
        {
            return false;
        }

        try
        {
            fullPath = Path.GetFullPath(processPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        if (fullPath.IndexOfAny(ShellMetacharacters) >= 0)
        {
            return false;
        }

        var fileName = Path.GetFileName(fullPath);
        if (IsTempUninstallerFileName(fileName))
        {
            var tempRoot = EnsureTrailingSeparator(Path.GetFullPath(Path.GetTempPath()));
            if (fullPath.StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var updatesRoot = EnsureTrailingSeparator(
            Path.GetFullPath(Path.Combine(LimiterConstants.DataDirectory, "Updates")));
        return fullPath.StartsWith(updatesRoot, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsTempUninstallerFileName(string fileName)
    {
        if (!fileName.StartsWith(TempUninstallerPrefix, StringComparison.OrdinalIgnoreCase)
            || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var hexLength = fileName.Length - TempUninstallerPrefix.Length - ".exe".Length;
        if (hexLength != TempUninstallerGuidHexLength)
        {
            return false;
        }

        var hex = fileName.AsSpan(TempUninstallerPrefix.Length, hexLength);
        foreach (var ch in hex)
        {
            if (!Uri.IsHexDigit(ch))
            {
                return false;
            }
        }

        return true;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static void ScheduleDeleteOnReboot(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                MoveFileEx(path, null, MoveFileDelayUntilReboot);
            }
        }
        catch (Exception)
        {
            // Best effort.
        }
    }

    private static DevSetupState CreateDevState(string[] args, bool legacyFinish)
    {
        var scenario = args
            .FirstOrDefault(a => a.StartsWith(StateArgument, StringComparison.OrdinalIgnoreCase))?
            [StateArgument.Length..];

        var state = new DevSetupState();
        state.ApplyScenario(string.IsNullOrWhiteSpace(scenario) ? (legacyFinish ? "installed" : "fresh") : scenario);
        return state;
    }

    /// <summary>Читает --lang=&lt;ru|en|zh&gt; без учета регистра; неизвестный код дает автовыбор по ОС.</summary>
    private static string? ParseLanguage(string[] args) =>
        args.FirstOrDefault(a => a.StartsWith(LanguageArgument, StringComparison.OrdinalIgnoreCase))?
            [LanguageArgument.Length..];

    private static bool IsRunningAsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static bool IsRunningAsLocalSystem()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User?.IsWellKnown(WellKnownSidType.LocalSystemSid) == true;
    }
}