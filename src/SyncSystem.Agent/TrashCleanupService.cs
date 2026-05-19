using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SyncSystem.Cache;

namespace SyncSystem.Agent;

/// <summary>
/// Background service that periodically:
/// 1. Evicts LRU cache entries when the cache exceeds the configured watermark (if GcEnabled).
/// 2. Cleans up entries in the _trash directory that are older than TrashRetentionHours.
/// </summary>
public sealed class TrashCleanupService : BackgroundService
{
    private readonly ICacheCoordinator          _coordinator;
    private readonly CacheOptions               _opts;
    private readonly ILogger<TrashCleanupService> _log;

    public TrashCleanupService(
        ICacheCoordinator           coordinator,
        CacheOptions                opts,
        ILogger<TrashCleanupService> log)
    {
        _coordinator = coordinator;
        _opts        = opts;
        _log         = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var sweepInterval = TimeSpan.FromSeconds(Math.Max(30, _opts.TrashSweepIntervalSeconds));

        _log.LogInformation(
            "TrashCleanupService starting (GcEnabled={Gc}, Interval={Sec}s, MaxGB={MaxGB})",
            _opts.GcEnabled, sweepInterval.TotalSeconds, _opts.MaxCacheGB);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_opts.GcEnabled)
                    await _coordinator.EvictIfOversizedAsync(stoppingToken);

                SweepTrash();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Error during trash cleanup sweep");
            }

            try { await Task.Delay(sweepInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void SweepTrash()
    {
        var trashDir = Path.Combine(_opts.Root, "_trash");
        if (!Directory.Exists(trashDir)) return;

        var cutoff = DateTimeOffset.UtcNow.AddHours(-_opts.TrashRetentionHours);

        foreach (var dir in Directory.GetDirectories(trashDir))
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if (info.CreationTimeUtc < cutoff.UtcDateTime)
                {
                    Directory.Delete(dir, recursive: true);
                    _log.LogDebug("Swept trash directory {Dir}", dir);
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to sweep trash directory {Dir}", dir);
            }
        }
    }
}
