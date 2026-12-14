namespace Kasmilos.Shared;

public static class LimiterConstants
{
    public const int ResetHourLocal = 7;
    public const int MinDailyLimitMinutes = 60;
    public const int MaxDailyLimitMinutes = 180;
    public const int DefaultDailyLimitMinutes = 120;

    public const int IncreaseDelayHours = 48;
    public const int MaintenanceDelayHours = 48;

    // Отмена блокировок: «на завтра» — не позднее чем за 6 часов, «на дату» — не позднее чем за 24 часа.
    public const int TomorrowCancelCutoffHours = 6;
    public const int CustomDateCancelCutoffHours = 24;

    // Кастомные игровые папки снимаются через 24 часа после запроса.
    public const int FolderRemovalDelayHours = 24;

    // Ослабление регулярного правила расписания применяется через 24 часа.
    public const int RecurringWeakeningDelayHours = 24;

    // Сразу после создания правило можно править/удалять без задержки (если оно ещё не срабатывало).
    public const int RecurringGracePeriodMinutes = 3;

    // Шаг времени начала/конца регулярного правила.
    public const int RecurringStepMinutes = 30;

    public const int GracePeriodSeconds = 60;
    public const int AfkThresholdSeconds = 180;

    public static readonly string[] DefaultGameRoots =
    [
        @"C:\Games",
        @"C:\GOG Games",
        @"C:\Program Files (x86)\Steam\steamapps\common"
    ];

    // Служебные процессы внутри игровых папок, которые не считаются игрой
    public static readonly string[] IgnoredProcessNames =
    [
        "unitycrashhandler64", "unitycrashhandler32",
        "crashreportclient", "ue4prereqsetup_x64", "ueprereqsetup_x64",
        "vc_redist.x64", "vc_redist.x86", "dxsetup",
        "unins000", "uninstall", "setup", "updater", "launcher_updater",
        "redist", "dotnetfx", "easyanticheat_eos_setup", "beservice"
    ];

    // Префиксы имен служебных процессов (креш-хендлеры, редисты, пререквизиты),
    // которые тоже не считаются игрой
    public static readonly string[] IgnoredProcessPrefixes =
    [
        "crashsender", "crashhandler", "crashreport", "bugsplat",
        "ue4prereq", "ueprereq", "vc_redist"
    ];

    // Клиент считается активным, только если heartbeat моложе этого окна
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
}