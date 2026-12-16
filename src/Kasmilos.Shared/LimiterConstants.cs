namespace Kasmilos.Shared;

public static class LimiterConstants
{
    public const int ResetHourLocal = 7;
    public const int MinDailyLimitMinutes = 60;
    public const int MaxDailyLimitMinutes = 180;
    public const int DefaultDailyLimitMinutes = 120;

    public const int IncreaseDelayHours = 48;
    public const int MaintenanceDelayHours = 48;

    // Configurable friction timers.
    public const int MinFrictionHoursSoft = 0;
    public const int MinFrictionHoursHard = 6;
    public const int MaxFrictionHours = 48;
    public const int DefaultSoftUnlockDelayHours = 1;

    public const int MinResetHourLocal = 0;
    public const int MaxResetHourLocal = 23;

    // Block cancellation cutoffs: tomorrow blocks at 6 hours, custom-date blocks at 24 hours.
    public const int TomorrowCancelCutoffHours = 6;
    public const int CustomDateCancelCutoffHours = 24;

    // Custom game folders are removed 24 hours after the request.
    public const int FolderRemovalDelayHours = 24;

    // Weakening a recurring schedule rule takes effect after 24 hours.
    public const int RecurringWeakeningDelayHours = 24;

    // A freshly created rule that has not triggered yet can be edited or deleted without delay.
    public const int RecurringGracePeriodMinutes = 3;

    // Granularity of a recurring rule's start and end times.
    public const int RecurringStepMinutes = 30;

    public const int MinGracePeriodMinutes = 0;
    public const int MaxGracePeriodMinutes = 10;
    public const int DefaultGracePeriodMinutes = 1;
    public const int GracePeriodSeconds = DefaultGracePeriodMinutes * 60;
    public const int AfkThresholdSeconds = 180;

    // Grace period at block start for games already running; new launches are blocked immediately.
    public const int BlockGraceSeconds = 300;

    /// <summary>
    /// Grace period in seconds: configurable in Soft (0..10 minutes), always fixed
    /// at 1 minute in Hard.
    /// </summary>
    public static int GetGracePeriodSeconds(ProtectionMode mode, int gracePeriodMinutes) =>
        (mode == ProtectionMode.Soft
            ? Math.Clamp(gracePeriodMinutes, MinGracePeriodMinutes, MaxGracePeriodMinutes)
            : DefaultGracePeriodMinutes) * 60;

    public static readonly string[] DefaultGameRoots =
    [
        @"C:\Games",
        @"C:\GOG Games",
        @"C:\Program Files (x86)\Steam\steamapps\common"
    ];

    // Helper processes inside game folders and non-game apps that never count as a game.
    public static readonly string[] IgnoredProcessNames =
    [
        "unitycrashhandler64", "unitycrashhandler32",
        "crashreportclient", "ue4prereqsetup_x64", "ueprereqsetup_x64",
        "vc_redist.x64", "vc_redist.x86", "dxsetup",
        "unins000", "uninstall", "setup", "updater", "launcher_updater",
        "redist", "dotnetfx", "easyanticheat", "eac_launcher", "battleye", "vgc", "vgtray",
        "easyanticheat_eos_setup", "beservice",

        // Browsers
        "chrome", "msedge", "firefox", "opera", "brave", "vivaldi", "browser", "yandex",
        "waterfox", "librewolf", "tor",

        // Messengers and productivity apps
        "telegram", "discord", "slack", "teams", "ms-teams", "skype", "viber", "whatsapp",
        "signal", "code", "devenv", "rider64", "idea64", "obsidian", "notion", "spotify",

        // Peripherals, drivers, tray tools, and system shells
        "lghub", "lghub_agent", "lghub_updater", "lghub_system_tray",
        "nvcontainer", "nvidia share", "nvidia overlay", "nvdisplay.container",
        "radeonsoftware", "amdrsserv", "icue", "armourycrate", "synapse", "powertoys",
        "onedrive", "sharex", "windowsterminal", "wt", "powershell", "pwsh", "cmd",
        "conhost", "explorer", "taskmgr",

        // Launcher clients, not the games themselves
        "steam", "steamwebhelper", "steamservice", "epicgameslauncher", "epicwebhelper",
        "galaxyclient", "galaxyclientservice", "battle.net", "agent", "eadesktop",
        "eabackgroundservice", "upc", "ubisoftconnect", "riotclientservices", "riotclientux"
    ];

    // Helper process prefixes (crash handlers, redistributables, prerequisites)
    // that also never count as a game.
    public static readonly string[] IgnoredProcessPrefixes =
    [
        "crashsender", "crashhandler", "crashreport", "bugsplat",
        "ue4prereq", "ueprereq", "vc_redist",
        "easyanticheat", "eac_launcher", "battleye", "vgc", "vgtray",
        "lghub", "nvidia", "nvcontainer", "msedge", "chrome", "firefox",
        "powertoys", "steamwebhelper", "epicwebhelper", "riotclient"
    ];

    // Helper and updater process suffixes that never count as a game.
    public static readonly string[] IgnoredProcessSuffixes =
    [
        "_updater", "-updater", ".updater", "updater", "crashhandler", "crashreporter",
        "crashsender", "helper", "installer", "uninstaller", "setup"
    ];

    // Helper process substrings, matched case-insensitively against the file name
    // without extension: installers, redistributables, prerequisites.
    public static readonly string[] IgnoredProcessSubstrings =
    [
        "installer", "uninstaller", "vcredist", "prereq"
    ];

    // Anti-cheat loaders and services: never get an IFEO hook or forced termination.
    public static readonly string[] AntiCheatProcessPrefixes =
    [
        "easyanticheat", "eac_launcher", "battleye", "vgc", "vgtray",
        "beservice", "faceit", "sguard", "ace-", "mhyprot",
        "xigncode", "gameguard", "nprotect"
    ];

    /// <summary>
    /// True for anti-cheat loaders and services, including suffixed variants like _eos/_x64.
    /// Accepts a full path or a process name with or without extension.
    /// </summary>
    public static bool IsAntiCheatProcess(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName))
        {
            return false;
        }

        string name;
        try
        {
            name = Path.GetFileNameWithoutExtension(pathOrName);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            name = pathOrName;
        }

        if (string.IsNullOrEmpty(name))
        {
            name = pathOrName;
        }

        var lower = name.ToLowerInvariant();
        foreach (var prefix in AntiCheatProcessPrefixes)
        {
            if (lower.StartsWith(prefix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Game engine and SDK markers for generic detection outside the known roots.
    public static readonly string[] GameMarkerFiles =
    [
        "UnityPlayer.dll", "tier0.dll", "engine2.dll",
        "steam_api64.dll", "steam_api.dll", "EOSSDK-Win64-Shipping.dll",
        "Galaxy64.dll", "fmod.dll", "fmodstudio.dll", "bink2w64.dll"
    ];

    public static readonly string[] GameMarkerFilePatterns =
    [
        "*-Win64-Shipping.exe", "*.ucas"
    ];

    public static readonly string[] GameMarkerDirectoryPatterns =
    [
        "EasyAntiCheat", "BattlEye"
    ];

    // A client only counts as connected while its heartbeat is fresher than this.
    public const int HeartbeatFreshnessSeconds = 5;

    public const string PipeName = "Kasmilos_CorePipe_v1";
    public const float AlertVolumeLevel = 0.25f;
    public const int DefaultAlertVolumePercent = 25;

    public const string CoreServiceName = "KasmilosCore";
    public const string WatchdogServiceName = "KasmilosGuard";
    public const string GuardianTaskName = "KasmilosGuardEnsure";

    public const string InstallDirectory = @"C:\Program Files\Kasmilos";
    public const string DataDirectory = @"C:\ProgramData\Kasmilos";
    public const string UnlockingFlagPath = @"C:\ProgramData\Kasmilos\unlocking.flag";

    // Protected service registry branch used for the shadow state anchor.
    public const string CoreServiceRegistryPath =
        @"SYSTEM\CurrentControlSet\Services\" + CoreServiceName;
    public const string CoreServiceParametersRegistryPath =
        CoreServiceRegistryPath + @"\Parameters";
}