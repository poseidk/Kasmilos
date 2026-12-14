using Kasmilos.Shared;
using Kasmilos.Guard;

// CLI-режим задачи-страховщика: если идёт разблокировка — мгновенно отступаем,
// иначе поднимаем обе службы и выходим.
if (args.Contains("--ensure-services", StringComparer.OrdinalIgnoreCase))
{
    return RunEnsureServices();
}

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddWindowsService(options => options.ServiceName = LimiterConstants.WatchdogServiceName);
builder.Services.AddSingleton<SecurityHardener>();
builder.Services.AddHostedService<Worker>();

var host = builder.Build();
host.Run();
return 0;

static int RunEnsureServices()
{
    using var loggerFactory = LoggerFactory.Create(builder =>
    {
        builder.AddSimpleConsole(options =>
        {
            options.SingleLine = true;
            options.TimestampFormat = "HH:mm:ss ";
        });
    });

    var logger = loggerFactory.CreateLogger<SecurityHardener>();
    var hardener = new SecurityHardener(logger);

    if (File.Exists(LimiterConstants.UnlockingFlagPath))
    {
        logger.LogInformation("Unlocking flag present; guardian backs off");
        return 0;
    }

    hardener.EnsureServiceRunning(LimiterConstants.CoreServiceName);
    hardener.EnsureServiceRunning(LimiterConstants.WatchdogServiceName);
    logger.LogInformation("--ensure-services completed");
    return 0;
}
