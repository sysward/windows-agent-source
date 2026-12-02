using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SysWard;

/// <summary>
/// Background service that runs the SysWard agent on a periodic schedule.
/// </summary>
public class SysWardWorker : BackgroundService
{
    private readonly ILogger<SysWardWorker> _logger;
    private readonly Random _random = new();

    // 5 minute base interval
    private static readonly TimeSpan BaseInterval = TimeSpan.FromMinutes(5);

    // 30 second max random offset to prevent thundering herd
    private static readonly int MaxOffsetSeconds = 30;

    public SysWardWorker(ILogger<SysWardWorker> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SysWard service starting...");

        // Run immediately on startup
        await RunCheckInAsync(stoppingToken, periodic: false);

        while (!stoppingToken.IsCancellationRequested)
        {
            // Calculate next interval with random offset
            var offset = TimeSpan.FromSeconds(_random.Next(0, MaxOffsetSeconds));
            var nextInterval = BaseInterval + offset;

            _logger.LogDebug("Next check-in in {Interval} (base: {Base}, offset: {Offset}s)",
                nextInterval, BaseInterval, offset.TotalSeconds);

            try
            {
                await Task.Delay(nextInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                // Service is stopping
                break;
            }

            await RunCheckInAsync(stoppingToken, periodic: true);
        }

        _logger.LogInformation("SysWard service stopped.");
    }

    private async Task RunCheckInAsync(CancellationToken stoppingToken, bool periodic)
    {
        if (stoppingToken.IsCancellationRequested)
            return;

        _logger.LogInformation("Starting check-in cycle...");

        try
        {
            // Run the agent synchronously (the API calls are synchronous)
            await Task.Run(() => SysWard.Run(service: true, periodic: periodic), stoppingToken);
            _logger.LogInformation("Check-in cycle completed.");
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("Check-in cancelled due to service stop.");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during check-in cycle.");
        }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("SysWard Agent service is starting.");
        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("SysWard Agent service is stopping.");
        await base.StopAsync(cancellationToken);
    }
}
