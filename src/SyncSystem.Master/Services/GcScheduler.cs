using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

/// <summary>
/// Background service that fires scheduled GC runs based on SiteConfig.Operational.Gc.Schedule.
/// </summary>
public sealed class GcScheduler : BackgroundService
{
    private readonly ISiteConfigStore _siteConfig;
    private readonly IGcRunner _runner;
    private readonly IIntentRepository _intents;
    private readonly IFleetSyncModeService _fleetSync;
    private readonly TimeProvider _time;
    private readonly ILogger<GcScheduler> _log;

    // Track the last date a scheduled GC run was fired (UTC date)
    private DateOnly? _lastFiredDate;

    public GcScheduler(
        ISiteConfigStore siteConfig,
        IGcRunner runner,
        IIntentRepository intents,
        IFleetSyncModeService fleetSync,
        TimeProvider time,
        ILogger<GcScheduler> log)
    {
        _siteConfig = siteConfig;
        _runner = runner;
        _intents = intents;
        _fleetSync = fleetSync;
        _time = time;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var gcCfg = _siteConfig.Current.Operational.Gc;
        var pollSeconds = gcCfg.PollIntervalSeconds > 0 ? gcCfg.PollIntervalSeconds : 60;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(pollSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await CheckAndRunAsync(stoppingToken);
        }
    }

    private async Task CheckAndRunAsync(CancellationToken ct)
    {
        try
        {
            var gcCfg = _siteConfig.Current.Operational.Gc;
            if (!gcCfg.Enabled) return;

            var scheduledTime = gcCfg.Schedule.ScheduledTime;
            if (string.IsNullOrWhiteSpace(scheduledTime)) return;

            // Parse "HH:mm"
            if (!TimeSpan.TryParseExact(scheduledTime, "hh\\:mm", null, out var scheduledTod))
            {
                _log.LogWarning("GcScheduler: invalid ScheduledTime format '{ScheduledTime}'. Use HH:mm.", scheduledTime);
                return;
            }

            var now = _time.GetUtcNow();
            var todayUtc = DateOnly.FromDateTime(now.UtcDateTime);
            var todTod = now.TimeOfDay;

            // Only fire if we haven't fired today AND it's at or after the scheduled time
            if (_lastFiredDate == todayUtc) return;
            if (todTod < scheduledTod) return;

            // Deferral checks
            if (_runner.IsRunning)
            {
                _log.LogDebug("GcScheduler: GC already running, deferring scheduled run");
                return;
            }

            if (gcCfg.DeferOnFleetSync)
            {
                var fleetSyncState = _fleetSync.Current;
                if (fleetSyncState.Enabled)
                {
                    _log.LogDebug("GcScheduler: fleet sync is active, deferring scheduled GC");
                    return;
                }
            }

            if (gcCfg.DeferOnActiveTransaction)
            {
                var inFlightGc = await _intents.GetInFlightGcAsync(ct);
                if (inFlightGc.Count > 0)
                {
                    _log.LogDebug("GcScheduler: active GC transactions found, deferring");
                    return;
                }
            }

            // Determine scope
            var scope = ParseScope(gcCfg.Schedule.Scope);

            _log.LogInformation("GcScheduler: firing scheduled GC run at {Now}, scope={Scope}", now, scope);
            _lastFiredDate = todayUtc;

            var run = await _runner.StartRunAsync(planId: null, scope: scope, isScheduled: true, ct: ct);
            if (run is null)
            {
                _log.LogWarning("GcScheduler: StartRunAsync returned null (concurrent run), skipping");
                _lastFiredDate = null; // allow retry
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "GcScheduler: error during scheduled check");
        }
    }

    private static GcScope ParseScope(string? scope) => scope?.ToUpperInvariant() switch
    {
        "NAS" or "NASONLY" => GcScope.NasOnly,
        "MASTERCACHE" or "MASTERCACHEONLY" => GcScope.MasterCacheOnly,
        "NODELOCAL" or "NODELOCALONLY" => GcScope.NodeLocalOnly,
        _ => GcScope.All,
    };
}
