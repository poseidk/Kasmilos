using System.Diagnostics;
using System.IO;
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

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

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

#if DEBUG || DEV_KILLSWITCH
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

    /// <summary>Тихая фоновая очистка временной копии: даёт процессу завершиться и удаляет exe.</summary>
    private static void ScheduleSelfDelete()
    {
        var processPath = Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath))
        {
            return;
        }

        try
        {
            var command = $"/c timeout /t 2 /nobreak >nul & del /f /q \"{processPath}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", command)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            // Очистка временной копии — best effort.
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
}