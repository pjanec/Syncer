using Microsoft.AspNetCore.SignalR;
using SyncSystem.Contracts;
using SyncSystem.Master.Hubs;

namespace SyncSystem.Master.Services;

// ── Result type ────────────────────────────────────────────────────────────────────────────────

public enum TryEnableStatus { Enabled, AlreadyEnabled, Blocked }

public sealed record TryEnableResult(
    TryEnableStatus Status,
    IReadOnlyList<string>? BlockedByAgents = null,
    IReadOnlyList<string>? BlockedByGroups = null);

// ── Interface ──────────────────────────────────────────────────────────────────────────────────

public interface IFleetSyncModeService
{
    /// <summary>Current fleet sync mode state (never null; defaults to Disabled).</summary>
    FleetSyncState Current { get; }
    event EventHandler? Changed;

    Task<TryEnableResult> TryEnableAsync(
        string? windowOverride,
        DateTimeOffset? scheduledOffAt,
        FleetSyncEnableSource source,
        CancellationToken ct);

    Task DisableAsync(bool stopAtWindowEnd, CancellationToken ct);

    /// <summary>Called by StartupRehydrationService to restore state from snapshot.</summary>
    void HydrateFromSnapshot(bool enabled, DateTimeOffset? enabledAt, DateTimeOffset? scheduledOffAt, FleetSyncEnableSource source);
}

// ── Implementation ─────────────────────────────────────────────────────────────────────────────

public sealed class FleetSyncModeService : IFleetSyncModeService
{
    private FleetSyncState _current = new(false, null, null, FleetSyncEnableSource.None);
    private readonly SemaphoreSlim _lock = new(1, 1);

    private readonly IFleetState _fleet;
    private readonly IHubContext<SyncHub> _hub;
    private readonly ISnapshotWriter _snapshot;
    private readonly TimeProvider _time;
    private readonly ILogger<FleetSyncModeService> _log;

    public event EventHandler? Changed;

    public FleetSyncState Current => Volatile.Read(ref _current);

    public FleetSyncModeService(
        IFleetState fleet,
        IHubContext<SyncHub> hub,
        ISnapshotWriter snapshot,
        TimeProvider time,
        ILogger<FleetSyncModeService> log)
    {
        _fleet = fleet;
        _hub = hub;
        _snapshot = snapshot;
        _time = time;
        _log = log;
    }

    public async Task<TryEnableResult> TryEnableAsync(
        string? windowOverride,
        DateTimeOffset? scheduledOffAt,
        FleetSyncEnableSource source,
        CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (_current.Enabled)
                return new TryEnableResult(TryEnableStatus.AlreadyEnabled);

            // Check for agents with active group memberships
            var agentsWithGroup = _fleet.GetAgentsWithGroup();
            if (agentsWithGroup.Count > 0)
            {
                var agents = agentsWithGroup.Select(x => x.AgentId).ToList();
                var groups = agentsWithGroup.Select(x => x.GroupId).Distinct().ToList();
                return new TryEnableResult(TryEnableStatus.Blocked, agents, groups);
            }

            var now = _time.GetUtcNow();
            _current = new FleetSyncState(true, now, scheduledOffAt, source);
            _snapshot.MarkDirty();
        }
        finally
        {
            _lock.Release();
        }

        // Broadcast to all agents (outside lock)
        var msg = new SetFleetSyncModeMessage(true, _current.ScheduledOffAt);
        try
        {
            await _hub.Clients.All.SendAsync("SetFleetSyncMode", msg, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to broadcast SetFleetSyncMode to agents");
        }

        // Fire Changed event — FleetSyncDispatcher subscribes to trigger dispatch
        Changed?.Invoke(this, EventArgs.Empty);

        _log.LogInformation("Fleet sync mode ENABLED (source={Source}, scheduledOffAt={OffAt})", _current.Source, _current.ScheduledOffAt);
        return new TryEnableResult(TryEnableStatus.Enabled);
    }

    public async Task DisableAsync(bool stopAtWindowEnd, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_current.Enabled)
                return;

            _current = new FleetSyncState(false, null, null, FleetSyncEnableSource.None);
            _snapshot.MarkDirty();
        }
        finally
        {
            _lock.Release();
        }

        // Broadcast disable to all agents
        var msg = new SetFleetSyncModeMessage(false, null);
        try
        {
            await _hub.Clients.All.SendAsync("SetFleetSyncMode", msg, ct);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to broadcast SetFleetSyncMode(disabled) to agents");
        }

        Changed?.Invoke(this, EventArgs.Empty);
        _log.LogInformation("Fleet sync mode DISABLED");
    }

    public void HydrateFromSnapshot(bool enabled, DateTimeOffset? enabledAt, DateTimeOffset? scheduledOffAt, FleetSyncEnableSource source)
    {
        _current = new FleetSyncState(enabled, enabledAt, scheduledOffAt, source);
    }
}

