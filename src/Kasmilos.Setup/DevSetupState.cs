using Kasmilos.Setup.Localization;
using Kasmilos.Shared;

namespace Kasmilos.Setup;

/// <summary>
/// Виртуальная модель установщика для --dev: состояние живет только в памяти,
/// ни один метод здесь не обращается к файлам, ярлыкам, реестру или службам.
/// </summary>
internal sealed class DevSetupState
{
    private const string PackageVersion = "0.9.1";

    private const int StepDelayMs = 210;

    /// <summary>Тексты шагов совпадают с реальными сообщениями SetupEngine.</summary>
    private static (double Percent, string Message, bool Log)[] BuildInstallSteps() =>
    [
        (3, T("ProgressInstallDirectory", LimiterConstants.InstallDirectory), true),
        (6, T("ProgressCreatingDirectory"), true),
        (10, T("ProgressExtracting"), true),
        (30, T("ProgressExtractingStep", 1, 3), false),
        (50, T("ProgressExtractingStep", 2, 3), false),
        (70, T("ProgressExtractingStep", 3, 3), false),
        (72, T("ProgressCopyUninstaller"), true),
        (74, T("ProgressRegisterUninstaller"), true),
        (76, T("ProgressDataPermissions", LimiterConstants.DataDirectory), true),
        (82, T("ProgressRegisterCore"), true),
        (92, T("ProgressRegisterGuard"), true),
        (100, T("ProgressInstallDone"), true)
    ];

    private static (double Percent, string Message, bool Log)[] BuildUninstallSteps(bool purgeData)
    {
        var steps = new List<(double, string, bool)>
        {
            (5, T("ProgressUnharden"), true),
            (22, T("ProgressStoppingServices"), true),
            (40, T("ProgressStoppingUiAgent"), true),
            (52, T("ProgressDeletingServices"), true),
            (62, T("ProgressDeletingTask"), true),
            (70, T("ProgressDeletingShortcuts"), true),
            (80, T("ProgressDeletingDirectory", LimiterConstants.InstallDirectory), true),
            (86, T("ProgressRemovingRegistry"), true)
        };

        if (purgeData)
        {
            steps.Add((90, T("ProgressDeletingDirectory", LimiterConstants.DataDirectory), true));
        }

        steps.Add((96, T("ProgressClearingLanguage"), true));
        steps.Add((100, T("ProgressUninstallDone"), true));
        return [.. steps];
    }

    private static string T(string key, params object?[] args) =>
        LocalizationManager.Current.GetText(key, args);

    public string Scenario { get; private set; } = "fresh";

    public bool IsInstalled { get; private set; }

    public string InstalledVersion { get; private set; } = string.Empty;

    public bool ServicesRunning { get; private set; }

    public bool MaintenanceUnlocked { get; private set; } = true;

    public bool SimulateError { get; private set; }

    /// <summary>Сбрасывает виртуальную модель в выбранный сценарий.</summary>
    public void ApplyScenario(string scenario)
    {
        Scenario = scenario.ToLowerInvariant() switch
        {
            "installed" => "installed",
            "locked" => "locked",
            "error" => "error",
            _ => "fresh"
        };

        SimulateError = false;
        ServicesRunning = false;
        MaintenanceUnlocked = true;

        switch (Scenario)
        {
            case "installed":
            case "locked":
                IsInstalled = true;
                InstalledVersion = PackageVersion;
                break;

            case "error":
                IsInstalled = false;
                InstalledVersion = string.Empty;
                SimulateError = true;
                break;

            default:
                IsInstalled = false;
                InstalledVersion = string.Empty;
                break;
        }

        if (Scenario == "locked")
        {
            ServicesRunning = true;
            MaintenanceUnlocked = false;
        }
    }

    /// <summary>Короткий статус для нижней dev-панели.</summary>
    public string Describe()
    {
        if (SimulateError)
        {
            return T("DevStateError");
        }

        if (!IsInstalled)
        {
            return T("DevStateFresh");
        }

        return ServicesRunning
            ? T("DevStateProtected", InstalledVersion)
            : T("DevStateInstalled", InstalledVersion);
    }

    /// <summary>Тексты полностью совпадают с реальным SetupEngine.Detect.</summary>
    public SetupStatus Detect()
    {
        if (!IsInstalled)
        {
            return new SetupStatus(
                Installed: false,
                ServicesRunning: false,
                Blocked: false,
                StateText: T("StateNotInstalled"),
                BlockedReason: string.Empty,
                CanUninstall: false);
        }

        if (ServicesRunning)
        {
            return new SetupStatus(
                Installed: true,
                ServicesRunning: true,
                Blocked: true,
                StateText: T("StateBlockedServices"),
                BlockedReason: T("BlockedReasonText"),
                CanUninstall: false);
        }

        return new SetupStatus(
            Installed: true,
            ServicesRunning: false,
            Blocked: false,
            StateText: T("StateInstalledStopped"),
            BlockedReason: string.Empty,
            CanUninstall: MaintenanceUnlocked);
    }

    public async Task InstallAsync(IProgress<SetupProgress> progress, CancellationToken cancellationToken)
    {
        await RunStepsAsync(BuildInstallSteps(), progress, cancellationToken);

        IsInstalled = true;
        InstalledVersion = PackageVersion;
        ServicesRunning = false;
        MaintenanceUnlocked = true;
        Scenario = "installed";
    }

    public async Task UninstallAsync(
        bool purgeData,
        IProgress<SetupProgress> progress,
        CancellationToken cancellationToken)
    {
        await RunStepsAsync(BuildUninstallSteps(purgeData), progress, cancellationToken);

        IsInstalled = false;
        InstalledVersion = string.Empty;
        ServicesRunning = false;
        MaintenanceUnlocked = true;
        Scenario = "fresh";
    }

    private async Task RunStepsAsync(
        IReadOnlyList<(double Percent, string Message, bool Log)> steps,
        IProgress<SetupProgress> progress,
        CancellationToken cancellationToken)
    {
        foreach (var step in steps)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (SimulateError && step.Percent >= 40)
            {
                throw new InvalidOperationException(T("ErrorPayloadCorrupted"));
            }

            progress.Report(new SetupProgress(step.Percent, step.Message, step.Log));
            await Task.Delay(StepDelayMs, cancellationToken);
        }
    }
}