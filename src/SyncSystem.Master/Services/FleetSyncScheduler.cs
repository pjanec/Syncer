namespace SyncSystem.Master.Services;

/// <summary>
/// Background service that polls periodically and enables/disables fleet sync mode
/// based on the configured time window in SiteConfig.Operational.FleetSync.
/// </summary>
public sealed class FleetSyncScheduler : BackgroundService
{
    private readonly ISiteConfigStore _config;
    private readonly IFleetSyncModeService _fleetSync;
    private readonly TimeProvider _time;
    private readonly ILogger<FleetSyncScheduler> _log;
    // Phase 11: defer fleet sync when GC is running
    private IGcRunner? _gcRunner;

    public FleetSyncScheduler(
        ISiteConfigStore config,
        IFleetSyncModeService fleetSync,
        TimeProvider time,
        ILogger<FleetSyncScheduler> log,
        IGcRunner? gcRunner = null)
    {
        _config = config;
        _fleetSync = fleetSync;
        _time = time;
        _log = log;
        _gcRunner = gcRunner;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initial reconcile at startup
        await ReconcileOnceAsync(stoppingToken);

        var pollSeconds = _config.Current.Operational.FleetSync?.PollIntervalSeconds ?? 60;
        if (pollSeconds <= 0) pollSeconds = 60;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(pollSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await ReconcileOnceAsync(stoppingToken);
        }
    }

    private async Task ReconcileOnceAsync(CancellationToken ct)
    {
        try
        {
            var cfg = _config.Current.Operational.FleetSync;
            if (cfg is null) return; // No fleet sync config — scheduler disabled

            // Phase 11: defer fleet sync if GC is running
            if (_gcRunner?.IsRunning == true)
            {
                _log.LogDebug("FleetSyncScheduler: GC run in progress, deferring fleet sync reconcile");
                return;
            }

            // Reload poll interval in case config changed
            var pollSeconds = cfg.PollIntervalSeconds > 0 ? cfg.PollIntervalSeconds : 60;

            var window = cfg.Window;
            if (string.IsNullOrWhiteSpace(window))
                return; // Scheduler disabled when no window is configured

            var now = _time.GetUtcNow().ToLocalTime();
            var inWindow = IsInsideWindow(window, now);
            var state = _fleetSync.Current;

            if (inWindow && !state.Enabled)
            {
                var offAt = ComputeWindowEnd(window, now);
                _log.LogInformation("FleetSyncScheduler: entering window {Window}; enabling fleet sync (offAt={OffAt})", window, offAt);
                var result = await _fleetSync.TryEnableAsync(window, offAt, SyncSystem.Contracts.FleetSyncEnableSource.Scheduled, ct);
                if (result.Status == TryEnableStatus.Blocked)
                {
                    _log.LogWarning("FleetSyncScheduler: enable blocked by agents with group memberships: {Agents}",
                        string.Join(", ", result.BlockedByAgents ?? Array.Empty<string>()));
                }
            }
            else if (!inWindow && state.Enabled && state.Source == SyncSystem.Contracts.FleetSyncEnableSource.Scheduled)
            {
                _log.LogInformation("FleetSyncScheduler: outside window {Window}; disabling fleet sync", window);
                await _fleetSync.DisableAsync(stopAtWindowEnd: false, ct);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "FleetSyncScheduler: error during reconcile");
        }
    }

    // ── Window helpers ─────────────────────────────────────────────────────────────────────────

    /// <summary>Parses "HH:MM-HH:MM" window and checks if the given time is inside.</summary>
    internal static bool IsInsideWindow(string window, DateTimeOffset localNow)
    {
        if (!TryParseWindow(window, out var start, out var end)) return false;

        var tod = localNow.TimeOfDay;
        if (start <= end)
            return tod >= start && tod < end;
        // Cross-midnight: e.g. "22:00-06:00"
        return tod >= start || tod < end;
    }

    internal static DateTimeOffset? ComputeWindowEnd(string window, DateTimeOffset localNow)
    {
        if (!TryParseWindow(window, out var start, out var end)) return null;

        var today = localNow.Date;
        var endTime = today + end;
        // Cross-midnight check
        if (start > end && localNow.TimeOfDay >= start)
            endTime = endTime.AddDays(1);

        return new DateTimeOffset(endTime, localNow.Offset);
    }

    private static bool TryParseWindow(string window, out TimeSpan start, out TimeSpan end)
    {
        start = default;
        end = default;
        if (string.IsNullOrWhiteSpace(window)) return false;
        var parts = window.Split('-');
        if (parts.Length != 2) return false;
        return TimeSpan.TryParseExact(parts[0].Trim(), "hh\\:mm", null, out start)
            && TimeSpan.TryParseExact(parts[1].Trim(), "hh\\:mm", null, out end);
    }
}
