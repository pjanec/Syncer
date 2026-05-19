namespace SyncSystem.Master.Services;

/// <summary>
/// Background service that sweeps NAS staging and fill directories for orphaned entries
/// (not referenced by any active intent) older than the configured retention window.
/// Runs every 6 hours.
/// </summary>
public sealed class StagingOrphanSweepService : BackgroundService
{
    private readonly ISiteConfigStore _siteConfig;
    private readonly INasGcExecutor _nasGc;
    private readonly ILogger<StagingOrphanSweepService> _log;

    private static readonly TimeSpan SweepInterval = TimeSpan.FromHours(6);

    public StagingOrphanSweepService(
        ISiteConfigStore siteConfig,
        INasGcExecutor nasGc,
        ILogger<StagingOrphanSweepService> log)
    {
        _siteConfig = siteConfig;
        _nasGc = nasGc;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial sweep after startup
        await SweepAsync(stoppingToken);

        using var timer = new PeriodicTimer(SweepInterval);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await SweepAsync(stoppingToken);
        }
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            var gcCfg = _siteConfig.Current.Operational.Gc;
            if (!gcCfg.Enabled) return;

            var orphanHours = gcCfg.StagingOrphanHours > 0 ? gcCfg.StagingOrphanHours : 48;
            _log.LogDebug("StagingOrphanSweep: sweeping entries older than {Hours}h", orphanHours);

            var removed = await _nasGc.SweepStagingOrphansAsync(orphanHours, ct);
            if (removed > 0)
                _log.LogInformation("StagingOrphanSweep: removed {Count} orphaned staging entries", removed);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "StagingOrphanSweep: error during sweep");
        }
    }
}
