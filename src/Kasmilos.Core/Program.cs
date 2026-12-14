using System.Security.Principal;
using Kasmilos.Core;
using Kasmilos.Core.Services;
using Kasmilos.Shared;
using Microsoft.Extensions.Logging;

// Обслуживание/удаление: снять все IFEO-подключи, созданные Kasmilos.
if (args.Contains("--clear-ifeo", StringComparer.OrdinalIgnoreCase))
{
    var removedHooks = IfeoBlocker.ClearAll(Console.WriteLine);
    Console.WriteLine($"Kasmilos IFEO hooks removed: {removedHooks}");
    return 0;
}

// Развертывание: применить самозащиту (DACL, SCM recovery, NTFS ACL, задача-страховщик).
if (args.Contains("--harden", StringComparer.OrdinalIgnoreCase))
{
    return RunHarden();
}

// Удаление/обслуживание: снять задачу, DACL, SCM recovery, NTFS ACL и IFEO.
if (args.Contains("--unharden", StringComparer.OrdinalIgnoreCase))
{
    return RunUnharden();
}

// Запуск защиты по кнопке «Запустить» в Kasmilos (из UI через UAC):
// снять флаг разблокировки, перевести службы в автостарт, запустить их и включить самозащиту.
if (args.Contains("--start-protection", StringComparer.OrdinalIgnoreCase))
{
    return RunStartProtection();
}

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddWindowsService(options => options.ServiceName = LimiterConstants.CoreServiceName);

builder.Services.AddSingleton<TrustedClock>();
builder.Services.AddSingleton<StateStore>();
builder.Services.AddSingleton<GameDetector>();
builder.Services.AddSingleton<GameSessionTracker>();
builder.Services.AddSingleton<PolicyEngine>();
builder.Services.AddSingleton<PipeServer>();
builder.Services.AddSingleton<ProcessEnforcer>();
builder.Services.AddSingleton<IfeoBlocker>();
builder.Services.AddSingleton<SessionLauncher>();
builder.Services.AddSingleton<SecurityHardener>();
builder.Services.AddSingleton<EmergencyChallengeService>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
return 0;

static ILoggerFactory CreateCliLoggerFactory() =>
    LoggerFactory.Create(builder =>
    {
        builder.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
    });

static int RunHarden()
{
    using var loggerFactory = CreateCliLoggerFactory();
    var logger = loggerFactory.CreateLogger<SecurityHardener>();
    var hardener = new SecurityHardener(logger);

    try
    {
        if (!SecurityHardener.IsInstalledProductionPath())
        {
            logger.LogError(
                "--harden must run from {InstallDir} (current: {Base})",
                LimiterConstants.InstallDirectory,
                AppContext.BaseDirectory);
            return 2;
        }

        ApplySelfProtection(hardener);

        logger.LogInformation("--harden completed");
        return 0;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "--harden failed");
        return 1;
    }
}

/// <summary>
/// Полный цикл самозащиты: SCM recovery, NTFS ACL, задача-страховщик и DACL служб.
/// Общий код для <c>--harden</c> и <c>--start-protection</c>.
/// Порядок важен: заблокированный DACL службы запрещает администраторам менять ее конфигурацию,
/// поэтому recovery и ACL каталогов настраиваются до блокировки DACL.
/// </summary>
static void ApplySelfProtection(SecurityHardener hardener)
{
    hardener.ConfigureServiceRecovery(LimiterConstants.CoreServiceName, enableAutoRestart: true);
    hardener.ConfigureServiceRecovery(LimiterConstants.WatchdogServiceName, enableAutoRestart: true);

    var watchdogExePath = Path.Combine(LimiterConstants.InstallDirectory, "Kasmilos.Guard.exe");
    hardener.EnsureGuardianTask(watchdogExePath);

    hardener.SetDirectoryProtection(LimiterConstants.InstallDirectory, LimiterConstants.DataDirectory, locked: true);

    hardener.SetServiceProtection(LimiterConstants.CoreServiceName, locked: true);
    hardener.SetServiceProtection(LimiterConstants.WatchdogServiceName, locked: true);
}

static int RunUnharden()
{
    using var loggerFactory = CreateCliLoggerFactory();
    var logger = loggerFactory.CreateLogger<SecurityHardener>();
    var hardener = new SecurityHardener(logger);

    try
    {
        hardener.RemoveGuardianTask();

        hardener.SetServiceProtection(LimiterConstants.WatchdogServiceName, locked: false);
        hardener.SetServiceProtection(LimiterConstants.CoreServiceName, locked: false);
        hardener.ConfigureServiceRecovery(LimiterConstants.WatchdogServiceName, enableAutoRestart: false);
        hardener.ConfigureServiceRecovery(LimiterConstants.CoreServiceName, enableAutoRestart: false);
        hardener.SetDirectoryProtection(LimiterConstants.InstallDirectory, LimiterConstants.DataDirectory, locked: false);

        var removedHooks = IfeoBlocker.ClearAll(message => logger.LogInformation("{Message}", message));
        logger.LogInformation("IFEO hooks removed: {Count}", removedHooks);

        logger.LogInformation("--unharden completed");
        return 0;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "--unharden failed");
        return 1;
    }
}

static int RunStartProtection()
{
    if (!IsElevated())
    {
        Console.Error.WriteLine("Требуются права администратора: запустите --start-protection через UAC.");
        return 1;
    }

    using var loggerFactory = CreateCliLoggerFactory();
    var logger = loggerFactory.CreateLogger<SecurityHardener>();
    var hardener = new SecurityHardener(logger);

    try
    {
        // 1. Снимаем флаг разблокировки, если он остался после прошлой разблокировки.
        try
        {
            if (File.Exists(LimiterConstants.UnlockingFlagPath))
            {
                File.Delete(LimiterConstants.UnlockingFlagPath);
                logger.LogInformation("Removed unlocking flag {Path}", LimiterConstants.UnlockingFlagPath);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to remove unlocking flag {Path}", LimiterConstants.UnlockingFlagPath);
            Console.Error.WriteLine($"Не удалось удалить флаг разблокировки: {ex.Message}");
            return 1;
        }

        // 2. Переводим обе службы в автостарт и запускаем их.
        var coreRunning = hardener.TryEnsureServiceRunning(LimiterConstants.CoreServiceName);
        var watchdogRunning = hardener.TryEnsureServiceRunning(LimiterConstants.WatchdogServiceName);

        if (!coreRunning || !watchdogRunning)
        {
            Console.Error.WriteLine(
                "Не удалось запустить одну или обе службы Kasmilos. " +
                "Убедитесь, что службы установлены, и повторите попытку от имени администратора.");
            return 1;
        }

        // 3. Включаем самозащиту: установщик ее больше не применяет.
        // Worker делает то же самое при старте службы, здесь гарантируем цикл для кнопки «Запустить».
        if (SecurityHardener.IsInstalledProductionPath())
        {
            ApplySelfProtection(hardener);
            logger.LogInformation("Self-protection applied");
        }
        else
        {
            logger.LogWarning(
                "Self-protection skipped: not running from {InstallDir} (current: {Base})",
                LimiterConstants.InstallDirectory,
                AppContext.BaseDirectory);
        }

        logger.LogInformation("--start-protection completed");
        return 0;
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "--start-protection failed");
        Console.Error.WriteLine($"Ошибка запуска защиты: {ex.Message}");
        return 1;
    }
}

static bool IsElevated()
{
    try
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }
    catch (Exception)
    {
        return false;
    }
}
