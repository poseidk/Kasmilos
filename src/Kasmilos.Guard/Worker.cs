using Kasmilos.Shared;
using Microsoft.Extensions.Hosting.WindowsServices;

namespace Kasmilos.Guard;

public class Worker(ILogger<Worker> logger, SecurityHardener securityHardener) : BackgroundService
{
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan GuardianCheckInterval = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Kasmilos Guard starting");

        var lastGuardianCheckAt = DateTimeOffset.UtcNow - GuardianCheckInterval;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TickInterval, stoppingToken);

                // Идёт разблокировка/удаление: не мешаем, тихо ждём штатной остановки.
                if (File.Exists(LimiterConstants.UnlockingFlagPath))
                {
                    continue;
                }

                // Самозащита и перезапуск имеют смысл только в боевом размещении.
                if (!WindowsServiceHelpers.IsWindowsService()
                    || !SecurityHardener.IsInstalledProductionPath())
                {
                    continue;
                }

                securityHardener.EnsureServiceRunning(LimiterConstants.CoreServiceName);

                if (DateTimeOffset.UtcNow - lastGuardianCheckAt >= GuardianCheckInterval)
                {
                    lastGuardianCheckAt = DateTimeOffset.UtcNow;
                    var watchdogExePath = Path.Combine(AppContext.BaseDirectory, "Kasmilos.Guard.exe");
                    securityHardener.EnsureGuardianTask(watchdogExePath);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Watchdog tick failed");
            }
        }

        logger.LogInformation("Kasmilos Guard stopping");
    }
}
