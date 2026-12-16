using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Kasmilos.Setup.Localization;
using Kasmilos.Shared;
using Microsoft.Win32;

namespace Kasmilos.Setup;

/// <summary>Состояние хоста: установлено ли, запущены ли службы и заблокирована ли установка.</summary>
internal sealed record SetupStatus(
    bool Installed,
    bool ServicesRunning,
    bool Blocked,
    string StateText,
    string BlockedReason,
    bool CanUninstall = true);

internal sealed record SetupProgress(double Percent, string Message, bool AppendToLog = true);

internal sealed record OperationResult(bool Success, string Message)
{
    public static OperationResult Ok(string message) => new(true, message);

    public static OperationResult Failed(string message) => new(false, message);
}

/// <summary>
/// Логика установщика: проверка состояния, распаковка встроенного payload, регистрация служб,
/// ярлыки и запуск UI. Ничего не делает без явного вызова из UI.
/// Установщик не запускает службы и защиту: это делает только кнопка «Запустить» в Kasmilos.
/// </summary>
internal sealed class SetupEngine
{
    private const string UiAgentExecutableName = "Kasmilos.UiAgent.exe";
    private const string CoreExecutableName = "Kasmilos.Core.exe";
    private const string WatchdogExecutableName = "Kasmilos.Guard.exe";
    private const string UiAgentProcessName = "Kasmilos.UiAgent";
    private const string ShortcutFileName = "Kasmilos.lnk";
    private const string UninstallerExecutableName = "KasmilosUninstaller.exe";
    private const string UninstallRegistryKeyPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Kasmilos";
    private const string PublisherName = "poseidk";

    private static readonly string InstallDirectory = LimiterConstants.InstallDirectory;
    private static readonly string DataDirectory = LimiterConstants.DataDirectory;
    private static readonly string ScExecutablePath = Path.Combine(Environment.SystemDirectory, "sc.exe");
    private static readonly string SchTasksExecutablePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "schtasks.exe");
    private static readonly string ExplorerExecutablePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    private static readonly SecurityIdentifier LocalSystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdministratorsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);
    private static readonly SecurityIdentifier UsersSid = new(WellKnownSidType.BuiltinUsersSid, null);

    private readonly DevSetupState? _dev;

    /// <param name="devState">
    /// Виртуальная модель для --dev. Когда она передана, движок не трогает файлы, ярлыки,
    /// реестр и службы: все операции идут только по состоянию в памяти.
    /// </param>
    public SetupEngine(DevSetupState? devState = null) => _dev = devState;

    public bool IsDevMode => _dev is not null;

    public string InstallPath => InstallDirectory;

    private static string T(string key, params object?[] args) =>
        LocalizationManager.Current.GetText(key, args);

    // ---- Состояние хоста ----

    public SetupStatus Detect(bool checkWriteAccess = true)
    {
        if (_dev is { } dev)
        {
            return dev.Detect();
        }

        var installed = IsInstalled();
        var running = IsServiceRunning(LimiterConstants.CoreServiceName)
                      || IsServiceRunning(LimiterConstants.WatchdogServiceName);
        var writable = !checkWriteAccess
                       || !Directory.Exists(InstallDirectory)
                       || IsDirectoryWritable(InstallDirectory);

        var blocked = installed && (running || !writable);

        string state;
        string reason;
        if (!installed)
        {
            state = T("StateNotInstalled");
            reason = string.Empty;
        }
        else if (blocked)
        {
            state = running
                ? T("StateBlockedServices")
                : T("StateBlockedReadOnly");
            reason = T("BlockedReasonText");
        }
        else
        {
            state = T("StateInstalledStopped");
            reason = string.Empty;
        }

        return new SetupStatus(installed, running, blocked, state, reason, CanUninstall: !blocked);
    }

    public static bool IsInstalled() =>
        File.Exists(Path.Combine(InstallDirectory, UiAgentExecutableName))
        || ServiceExists(LimiterConstants.CoreServiceName)
        || ServiceExists(LimiterConstants.WatchdogServiceName);

    // ---- Установка ----

    public async Task InstallAsync(IProgress<SetupProgress> progress, CancellationToken cancellationToken = default)
    {
        if (_dev is { } dev)
        {
            await dev.InstallAsync(progress, cancellationToken);
            return;
        }

        var status = Detect();
        if (status.Blocked)
        {
            throw new InvalidOperationException(status.BlockedReason);
        }

        await Task.Run(
            () =>
            {
                progress.Report(new SetupProgress(3, T("ProgressInstallDirectory", InstallDirectory)));

                StopUiAgent();
                progress.Report(new SetupProgress(6, T("ProgressCreatingDirectory")));
                Directory.CreateDirectory(InstallDirectory);
                cancellationToken.ThrowIfCancellationRequested();

                progress.Report(new SetupProgress(10, T("ProgressExtracting")));
                ExtractPayload(progress, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                progress.Report(new SetupProgress(72, T("ProgressCopyUninstaller")));
                CopyUninstaller();

                progress.Report(new SetupProgress(74, T("ProgressRegisterUninstaller")));
                RegisterUninstaller();

                progress.Report(new SetupProgress(76, T("ProgressDataPermissions", DataDirectory)));
                EnsureDataDirectory();

                progress.Report(new SetupProgress(82, T("ProgressRegisterCore")));
                RegisterService(
                    LimiterConstants.CoreServiceName,
                    "Kasmilos Core",
                    "Kasmilos core: NTP clock, game watching, limit enforcement, IFEO blocking and self-protection.",
                    Path.Combine(InstallDirectory, CoreExecutableName));
                EnsureCoreParametersKey();

                progress.Report(new SetupProgress(92, T("ProgressRegisterGuard")));
                RegisterService(
                    LimiterConstants.WatchdogServiceName,
                    "Kasmilos Guard",
                    "Kasmilos guard: keeps the Core service running and reinstates self-protection.",
                    Path.Combine(InstallDirectory, WatchdogExecutableName));

                progress.Report(new SetupProgress(96, T("ProgressSavingLanguage")));
                SaveLanguageRegistry();

                progress.Report(new SetupProgress(100, T("ProgressInstallDone")));
            },
            cancellationToken);
    }

    private static void ExtractPayload(IProgress<SetupProgress> progress, CancellationToken cancellationToken)
    {
        using var payload = OpenPayloadStream()
                            ?? throw new InvalidOperationException(T("ErrorPayloadMissing"));
        using var archive = new ZipArchive(payload, ZipArchiveMode.Read);

        var root = Path.GetFullPath(InstallDirectory) + Path.DirectorySeparatorChar;
        var entries = archive.Entries;
        for (var index = 0; index < entries.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var entry = entries[index];

            if (string.IsNullOrEmpty(entry.Name))
            {
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(InstallDirectory, entry.FullName));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);

            var percent = 10 + 60d * (index + 1) / entries.Count;
            progress.Report(new SetupProgress(
                percent,
                T("ProgressExtractingStep", index + 1, entries.Count),
                AppendToLog: false));
        }
    }

    private static Stream? OpenPayloadStream()
    {
        var assembly = typeof(SetupEngine).Assembly;
        var resourceName = Array.Find(
            assembly.GetManifestResourceNames(),
            name => name.EndsWith("payload.zip", StringComparison.OrdinalIgnoreCase));

        return resourceName is null ? null : assembly.GetManifestResourceStream(resourceName);
    }

    private static void EnsureDataDirectory()
    {
        var directory = new DirectoryInfo(Directory.CreateDirectory(DataDirectory).FullName);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(
            LocalSystemSid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            AdministratorsSid, FileSystemRights.FullControl,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        security.AddAccessRule(new FileSystemAccessRule(
            UsersSid, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
            PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    /// <summary>
    /// Копирует текущий исполняемый файл установщика в KasmilosUninstaller.exe внутри каталога
    /// установки. Windows не даёт удалять запущенный exe, поэтому удаление запускает копию из %TEMP%.
    /// </summary>
    private static void CopyUninstaller()
    {
        var source = Environment.ProcessPath;
        if (string.IsNullOrEmpty(source))
        {
            throw new InvalidOperationException(T("ErrorUninstallerCopy", UninstallerExecutableName, "process path is unavailable"));
        }

        var destination = Path.Combine(InstallDirectory, UninstallerExecutableName);
        try
        {
            File.Copy(source, destination, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(T("ErrorUninstallerCopy", destination, ex.Message), ex);
        }
    }

    /// <summary>
    /// Регистрирует приложение в «Приложениях и возможностях». Как и язык интерфейса,
    /// запись в HKLM делается best-effort: установка не должна падать из-за реестра.
    /// </summary>
    private static void RegisterUninstaller()
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(UninstallRegistryKeyPath, writable: true);
            if (key is null)
            {
                return;
            }

            var uninstaller = Path.Combine(InstallDirectory, UninstallerExecutableName);
            key.SetValue("DisplayName", "Kasmilos", RegistryValueKind.String);
            key.SetValue("DisplayVersion", CurrentVersion(), RegistryValueKind.String);
            key.SetValue("Publisher", PublisherName, RegistryValueKind.String);
            key.SetValue("InstallLocation", InstallDirectory, RegistryValueKind.String);
            key.SetValue("DisplayIcon", Path.Combine(InstallDirectory, UiAgentExecutableName) + ",0", RegistryValueKind.String);
            key.SetValue("UninstallString", $"\"{uninstaller}\" --uninstall", RegistryValueKind.String);
            key.SetValue("NoModify", 1, RegistryValueKind.DWord);
            key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            key.SetValue("EstimatedSize", ComputeDirectorySizeKb(InstallDirectory), RegistryValueKind.DWord);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Без доступа к HKLM установка продолжается: запись появится при повторной установке.
        }
    }

    /// <summary>Удаляет ветку реестра «Приложений и возможностей». Best-effort, как и язык.</summary>
    private static void DeleteUninstallRegistryEntry()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKey(UninstallRegistryKeyPath, throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Удаление программы не должно зависеть от доступа к HKLM.
        }
    }

    private static string CurrentVersion()
    {
        var informational = typeof(SetupEngine).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            return informational;
        }

        return typeof(SetupEngine).Assembly.GetName().Version?.ToString(3) ?? "0.9.1";
    }

    private static int ComputeDirectorySizeKb(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                return 0;
            }

            long total = 0;
            foreach (var file in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
            {
                try
                {
                    total += new FileInfo(file).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Отдельный файл мог исчезнуть или быть занят — пропускаем.
                }
            }

            return (int)Math.Max(0L, total / 1024L);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }
    }

    /// <summary>Регистрирует службу в режиме ручного запуска: установщик службы не запускает.</summary>
    private static void RegisterService(string name, string displayName, string description, string executablePath)
    {
        if (!File.Exists(executablePath))
        {
            throw new FileNotFoundException(
                T("ErrorFileNotFound", Path.GetFileName(executablePath)),
                executablePath);
        }

        var quotedBinPath = $"\"{executablePath}\"";
        var create = ServiceExists(name)
            ? RunTool(ScExecutablePath, "config", name, "binPath=", quotedBinPath, "start=", "demand")
            : RunTool(ScExecutablePath, "create", name, "binPath=", quotedBinPath, "start=", "demand", "DisplayName=", displayName);

        if (create.ExitCode != 0)
        {
            throw new InvalidOperationException(T("ErrorServiceRegister", name, create.Output));
        }

        RunTool(ScExecutablePath, "description", name, description);
    }

    /// <summary>
    /// Создаёт защищённую ветку Parameters службы для теневого якоря состояния.
    /// Полный DACL применяется при включении самозащиты; на этапе установки
    /// достаточно гарантировать существование подключа.
    /// </summary>
    private static void EnsureCoreParametersKey()
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(
                LimiterConstants.CoreServiceParametersRegistryPath, writable: true);
            if (key is not null)
            {
                key.Flush();
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Установка продолжается: якорь будет создан службой при первом сохранении.
        }
    }

    private static void DeleteCoreParametersKey()
    {
        try
        {
            Registry.LocalMachine.DeleteSubKeyTree(
                LimiterConstants.CoreServiceParametersRegistryPath, throwOnMissingSubKey: false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Удаление службы через sc.exe зачистит ветку, если прав недостаточно.
        }
    }

    // ---- Удаление ----

    public async Task UninstallAsync(bool purgeData, IProgress<SetupProgress> progress, CancellationToken cancellationToken = default)
    {
        if (_dev is { } dev)
        {
            await dev.UninstallAsync(purgeData, progress, cancellationToken);
            return;
        }

        var status = Detect();
        if (status.Blocked)
        {
            throw new InvalidOperationException(status.BlockedReason);
        }

        await Task.Run(
            () =>
            {
                var coreExecutable = Path.Combine(InstallDirectory, CoreExecutableName);
                if (File.Exists(coreExecutable))
                {
                    progress.Report(new SetupProgress(5, T("ProgressUnharden")));
                    RunTool(coreExecutable, "--unharden");
                    RunTool(coreExecutable, "--clear-ifeo");
                }

                progress.Report(new SetupProgress(22, T("ProgressStoppingServices")));
                foreach (var name in new[] { LimiterConstants.CoreServiceName, LimiterConstants.WatchdogServiceName })
                {
                    if (ServiceExists(name))
                    {
                        RunTool(ScExecutablePath, "stop", name);
                    }
                }

                WaitForServicesStopped(cancellationToken);

                progress.Report(new SetupProgress(40, T("ProgressStoppingUiAgent")));
                StopUiAgent();

                progress.Report(new SetupProgress(52, T("ProgressDeletingServices")));
                DeleteCoreParametersKey();
                foreach (var name in new[] { LimiterConstants.CoreServiceName, LimiterConstants.WatchdogServiceName })
                {
                    if (ServiceExists(name))
                    {
                        RunTool(ScExecutablePath, "delete", name);
                    }
                }

                progress.Report(new SetupProgress(62, T("ProgressDeletingTask")));
                RunTool(SchTasksExecutablePath, "/Delete", "/TN", LimiterConstants.GuardianTaskName, "/F");

                progress.Report(new SetupProgress(70, T("ProgressDeletingShortcuts")));
                DeleteShortcuts();

                progress.Report(new SetupProgress(80, T("ProgressDeletingDirectory", InstallDirectory)));
                DeleteDirectoryWithRetry(InstallDirectory);

                progress.Report(new SetupProgress(86, T("ProgressRemovingRegistry")));
                DeleteUninstallRegistryEntry();

                if (purgeData)
                {
                    progress.Report(new SetupProgress(90, T("ProgressDeletingDirectory", DataDirectory)));
                    DeleteDirectoryWithRetry(DataDirectory);
                }

                progress.Report(new SetupProgress(96, T("ProgressClearingLanguage")));
                DeleteLanguageRegistry();

                progress.Report(new SetupProgress(100, T("ProgressUninstallDone")));
            },
            cancellationToken);
    }

    // ---- Тихие обновления ----

    /// <summary>
    /// Headless-обновление из Kasmilos.Core (LocalSystem/Session 0): останавливает службы,
    /// подменяет бинарники из встроенного payload и возвращает службы в рабочее состояние.
    /// state.bin в DataDirectory не затрагивается.
    /// </summary>
    public Task<int> SilentUpdateAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => RunSilentUpdate(cancellationToken), cancellationToken);

    private int RunSilentUpdate(CancellationToken cancellationToken)
    {
        if (_dev is not null)
        {
            return 1;
        }

        var coreWasRunning = IsServiceRunning(LimiterConstants.CoreServiceName);
        var guardWasRunning = IsServiceRunning(LimiterConstants.WatchdogServiceName);
        var exitCode = 0;

        try
        {
            // Короткоживущий (2-4 секунды) флаг: Guard и задача-страховщик не передёргивают Core,
            // пока файлы заменяются. NTFS ACL и Service DACL не ослабляются: LocalSystem и так имеет FullControl.
            WriteUnlockingFlag();
            StopServiceAndWait(LimiterConstants.WatchdogServiceName, cancellationToken);
            StopServiceAndWait(LimiterConstants.CoreServiceName, cancellationToken);
            StopUiAgent();

            var progress = new Progress<SetupProgress>(_ => { });
            ExtractPayload(progress, cancellationToken);
            CopyUninstaller();
            RegisterUninstaller();
        }
        catch (Exception)
        {
            exitCode = 1;
        }
        finally
        {
            TryDeleteUnlockingFlag();
            if (coreWasRunning || guardWasRunning)
            {
                RestoreServicesAfterUpdate();
            }
        }

        App.ScheduleSelfDelete();
        return exitCode;
    }

    private static void WriteUnlockingFlag()
    {
        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(LimiterConstants.UnlockingFlagPath, DateTimeOffset.UtcNow.ToString("O"));
    }

    private static void TryDeleteUnlockingFlag()
    {
        try
        {
            if (File.Exists(LimiterConstants.UnlockingFlagPath))
            {
                File.Delete(LimiterConstants.UnlockingFlagPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Устаревший флаг удалит Core при следующем старте.
        }
    }

    private static void StopServiceAndWait(string serviceName, CancellationToken cancellationToken)
    {
        if (!ServiceExists(serviceName))
        {
            return;
        }

        using var controller = new ServiceController(serviceName);
        controller.Refresh();
        if (controller.Status is not (ServiceControllerStatus.Stopped or ServiceControllerStatus.StopPending))
        {
            controller.Stop();
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(20);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            controller.Refresh();
            if (controller.Status == ServiceControllerStatus.Stopped)
            {
                return;
            }

            Thread.Sleep(250);
        }

        throw new InvalidOperationException($"{serviceName} did not stop in time.");
    }

    private static void RestoreServicesAfterUpdate()
    {
        foreach (var name in new[] { LimiterConstants.CoreServiceName, LimiterConstants.WatchdogServiceName })
        {
            if (ServiceExists(name))
            {
                RunTool(ScExecutablePath, "config", name, "start=", "auto");
            }
        }

        if (ServiceExists(LimiterConstants.CoreServiceName))
        {
            RunTool(ScExecutablePath, "start", LimiterConstants.CoreServiceName);
        }

        if (ServiceExists(LimiterConstants.WatchdogServiceName))
        {
            RunTool(ScExecutablePath, "start", LimiterConstants.WatchdogServiceName);
        }
    }

    private void WaitForServicesStopped(CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsServiceRunning(LimiterConstants.CoreServiceName)
                && !IsServiceRunning(LimiterConstants.WatchdogServiceName))
            {
                return;
            }

            Thread.Sleep(400);
        }
    }

    private static void DeleteDirectoryWithRetry(string path)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (!Directory.Exists(path))
            {
                return;
            }

            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(400);
                if (attempt == 4)
                {
                    throw new IOException(T("ErrorDeleteDirectory", path, ex.Message), ex);
                }
            }
        }
    }

    // ---- Ярлыки и запуск UI ----

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutFileName);

    public static string StartMenuShortcutPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs", ShortcutFileName);

    public OperationResult CreateShortcut(string shortcutPath)
    {
        if (_dev is not null)
        {
            return OperationResult.Ok(T("ResultShortcutSkipped"));
        }

        try
        {
            var target = Path.Combine(InstallDirectory, UiAgentExecutableName);
            if (!File.Exists(target))
            {
                return OperationResult.Failed(T("ErrorFileNotFound", target));
            }

            Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
            CreateShellShortcut(shortcutPath, target, InstallDirectory);
            return OperationResult.Ok(T("ResultShortcutCreated", shortcutPath));
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or IOException
                                       or UnauthorizedAccessException or InvalidOperationException)
        {
            return OperationResult.Failed(T("ErrorShortcutCreate", shortcutPath, ex.Message));
        }
    }

    private static void CreateShellShortcut(string shortcutPath, string targetPath, string workingDirectory)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell")
                        ?? throw new InvalidOperationException(T("ErrorShellUnavailable"));
        var shell = Activator.CreateInstance(shellType)
                    ?? throw new InvalidOperationException(T("ErrorShellNotCreated"));

        object? shortcut = null;
        try
        {
            shortcut = shellType.InvokeMember(
                "CreateShortcut",
                System.Reflection.BindingFlags.InvokeMethod,
                null,
                shell,
                [shortcutPath]);

            var shortcutType = shortcut!.GetType();
            void Set(string property, string value) => shortcutType.InvokeMember(
                property,
                System.Reflection.BindingFlags.SetProperty,
                null,
                shortcut,
                [value]);

            Set("TargetPath", targetPath);
            Set("WorkingDirectory", workingDirectory);
            Set("IconLocation", targetPath + ",0");
            Set("Description", "Kasmilos");

            shortcutType.InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);
        }
        finally
        {
            ReleaseComObject(shortcut);
            ReleaseComObject(shell);
        }
    }

    private static void ReleaseComObject(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            Marshal.FinalReleaseComObject(value);
        }
    }

    private static void DeleteShortcuts()
    {
        foreach (var shortcutPath in new[] { DesktopShortcutPath, StartMenuShortcutPath })
        {
            try
            {
                if (File.Exists(shortcutPath))
                {
                    File.Delete(shortcutPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Ярлык мог быть занят проводником - не мешаем удалению программы.
            }
        }
    }

    /// <summary>Запускает обычный UI без повышения прав: через explorer.exe, чтобы не тянуть UAC.</summary>
    public OperationResult LaunchApplication()
    {
        if (_dev is not null)
        {
            return OperationResult.Ok(T("ResultAppNotLaunched"));
        }

        try
        {
            var executable = Path.Combine(InstallDirectory, UiAgentExecutableName);
            if (!File.Exists(executable))
            {
                return OperationResult.Failed(T("ErrorFileNotFound", executable));
            }

            if (Process.GetProcessesByName(UiAgentProcessName).Length > 0)
            {
                return OperationResult.Ok(T("ResultAppAlreadyRunning"));
            }

            Process.Start(new ProcessStartInfo(ExplorerExecutablePath, $"\"{executable}\"") { UseShellExecute = true });
            return OperationResult.Ok(T("ResultAppLaunched"));
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return OperationResult.Failed(T("ErrorAppLaunch", ex.Message));
        }
    }

    // ---- Язык установки ----

    /// <summary>Пишет выбранный язык в HKLM\SOFTWARE\Kasmilos. В --dev реестр не трогается.</summary>
    private void SaveLanguageRegistry()
    {
        if (_dev is not null)
        {
            return;
        }

        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(LanguageConstants.RegistryKeyPath, writable: true);
            key?.SetValue(
                LanguageConstants.RegistryValueName,
                LocalizationManager.Current.PersistedLanguage,
                RegistryValueKind.String);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Без доступа к HKLM установка продолжается: UiAgent выберет язык по локали ОС.
        }
    }

    /// <summary>Удаляет параметр Language и пустую ветку Kasmilos. В --dev реестр не трогается.</summary>
    private void DeleteLanguageRegistry()
    {
        if (_dev is not null)
        {
            return;
        }

        try
        {
            bool isEmpty;
            using (var key = Registry.LocalMachine.OpenSubKey(LanguageConstants.RegistryKeyPath, writable: true))
            {
                if (key is null)
                {
                    return;
                }

                key.DeleteValue(LanguageConstants.RegistryValueName, throwOnMissingValue: false);
                isEmpty = key.SubKeyCount == 0 && key.ValueCount == 0;
            }

            if (isEmpty)
            {
                Registry.LocalMachine.DeleteSubKey(LanguageConstants.RegistryKeyPath, throwOnMissingSubKey: false);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or SecurityException)
        {
            // Удаление программы не должно зависеть от доступа к HKLM.
        }
    }

    // ---- Системные помощники ----

    private static void StopUiAgent()
    {
        foreach (var process in Process.GetProcessesByName(UiAgentProcessName))
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(3000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                           or NotSupportedException)
            {
                // Процесс уже завершился.
            }
            finally
            {
                process.Dispose();
            }
        }
    }

    private static bool ServiceExists(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            _ = controller.Status;
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                       or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsServiceRunning(string serviceName)
    {
        try
        {
            using var controller = new ServiceController(serviceName);
            return controller.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                       or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static bool IsDirectoryWritable(string directory)
    {
        try
        {
            var probe = Path.Combine(directory, $".gl-probe-{Guid.NewGuid():N}");
            using (new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
            }

            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static (int ExitCode, string Output) RunTool(string fileName, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
                            ?? throw new InvalidOperationException(T("ErrorToolStart", fileName));

        var outputTask = process.StandardOutput.ReadToEndAsync();
        var errorTask = process.StandardError.ReadToEndAsync();

        if (!process.WaitForExit(30000))
        {
            try
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch (Exception ex) when (ex is InvalidOperationException
                                           or System.ComponentModel.Win32Exception
                                           or NotSupportedException)
            {
                // Процесс уже завершился.
            }
        }

        var output = outputTask.GetAwaiter().GetResult();
        var error = errorTask.GetAwaiter().GetResult();

        var text = string.Join(" ", new[] { output.Trim(), error.Trim() }.Where(part => part.Length > 0));
        return (process.HasExited ? process.ExitCode : -1, text);
    }
}
