using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Collections.Concurrent;

namespace SyncSystem.Master.Services;

public interface IFleetState
{
    void RegisterAgent(string agentId, string connectionId, IReadOnlyList<string> capabilities, IReadOnlyList<InstalledVersionInfo> currentVersions);
    string? GetAgentIdForConnection(string connectionId);
    string? GetConnectionId(string agentId);
    void MarkUnreachable(string agentId);
    void UpdateBundleStatus(string agentId, StatusReport report);
    void UpdateAppliedConfigVersion(string agentId, string? configVersion);
    FleetSnapshot GetFleetSnapshot();
    AgentSummary? GetAgent(string agentId);
    string GetPresence(string agentId);
    IReadOnlyList<ComponentHealth> GetComponentHealth(TimeProvider time);
    // Phase 3 membership
    void SetCurrentGroup(string agentId, string? groupId);
    string? GetCurrentGroup(string agentId);
    IReadOnlyList<string> GetAgentsInGroup(string groupId);
    IReadOnlyList<(string AgentId, string? GroupId)> GetAllMemberships();
    Task<IDisposable> LockAgentAsync(string agentId, CancellationToken ct);
    void HydrateGroup(string agentId, string? groupId);
    // Phase 5: presence events
    event EventHandler<PresenceChangedEventArgs>? PresenceChanged;
    // Phase 10: fleet sync helpers
    IReadOnlyList<(string AgentId, string GroupId)> GetAgentsWithGroup();
    string? GetActiveVersion(string agentId, string bundleId);
    string? GetSegment(string agentId, ISiteConfigStore configStore);
    IReadOnlyList<string> ResolveScope(BundleScopeSpec scope, ISiteConfigStore configStore);
}

public sealed class PresenceChangedEventArgs : EventArgs
{
    public string AgentId     { get; }
    public string NewPresence { get; }
    public PresenceChangedEventArgs(string agentId, string newPresence)
    {
        AgentId     = agentId;
        NewPresence = newPresence;
    }
}

public sealed class FleetState : IFleetState
{
    private readonly ConcurrentDictionary<string, AgentRecord> _agents = new(StringComparer.OrdinalIgnoreCase);
    private readonly TimeProvider _time;

    public event EventHandler<PresenceChangedEventArgs>? PresenceChanged;

    public FleetState(TimeProvider time) => _time = time;

    public void RegisterAgent(string agentId, string connectionId, IReadOnlyList<string> capabilities, IReadOnlyList<InstalledVersionInfo> currentVersions)
    {
        bool wasUnreachable = false;
        var record = _agents.AddOrUpdate(agentId,
            _ => new AgentRecord
            {
                AgentId = agentId,
                ConnectionId = connectionId,
                Presence = "Online",
                LastSeenAt = _time.GetUtcNow(),
                Capabilities = capabilities.ToList(),
            },
            (_, existing) =>
            {
                wasUnreachable = existing.Presence != "Online";
                existing.ConnectionId = connectionId;
                existing.Presence = "Online";
                existing.LastSeenAt = _time.GetUtcNow();
                existing.Capabilities = capabilities.ToList();
                return existing;
            });

        // Update bundle states from current versions
        foreach (var v in currentVersions)
        {
            record.BundleStates[v.BundleId] = new BundleStatusEntry
            {
                State = v.State,
                Version = v.Version,
            };
        }

        if (wasUnreachable)
            PresenceChanged?.Invoke(this, new PresenceChangedEventArgs(agentId, "Online"));
    }

    public string? GetAgentIdForConnection(string connectionId)
    {
        foreach (var kv in _agents)
            if (kv.Value.ConnectionId == connectionId)
                return kv.Key;
        return null;
    }

    public string? GetConnectionId(string agentId)
    {
        if (_agents.TryGetValue(agentId, out var record) && record.Presence == "Online")
            return record.ConnectionId;
        return null;
    }

    public void MarkUnreachable(string agentId)
    {
        if (_agents.TryGetValue(agentId, out var record))
        {
            record.Presence = "Unreachable";
            PresenceChanged?.Invoke(this, new PresenceChangedEventArgs(agentId, "Unreachable"));
        }
    }

    public void UpdateBundleStatus(string agentId, StatusReport report)
    {
        if (_agents.TryGetValue(agentId, out var record))
        {
            record.LastSeenAt = _time.GetUtcNow();
            record.BundleStates[report.BundleId] = new BundleStatusEntry
            {
                State = report.State,
                Version = report.Version,
                ProgressPct = report.ProgressPct,
            };
            if (report.AppliedConfigVersion is not null)
                record.AppliedConfigVersion = report.AppliedConfigVersion;
        }
    }

    public void UpdateAppliedConfigVersion(string agentId, string? configVersion)
    {
        if (_agents.TryGetValue(agentId, out var record))
            record.AppliedConfigVersion = configVersion;
    }

    public string GetPresence(string agentId)
    {
        if (_agents.TryGetValue(agentId, out var record))
            return record.Presence;
        return "Offline";
    }

    public FleetSnapshot GetFleetSnapshot()
    {
        var agents = _agents.Values.Select(r => new AgentSummary(
            r.AgentId,
            r.Presence,
            r.LastSeenAt,
            r.Capabilities,
            r.BundleStates.ToDictionary(
                kv => kv.Key,
                kv => new BundleStateSummary(kv.Value.State, kv.Value.Version, kv.Value.ProgressPct)),
            LogicalNodeIds: null,
            SegmentId: null,
            CurrentGroupId: r.CurrentGroupId,
            AppliedConfigVersion: r.AppliedConfigVersion
        )).ToList();
        return new FleetSnapshot(agents);
    }

    public AgentSummary? GetAgent(string agentId)
    {
        if (!_agents.TryGetValue(agentId, out var r)) return null;
        return new AgentSummary(
            r.AgentId,
            r.Presence,
            r.LastSeenAt,
            r.Capabilities,
            r.BundleStates.ToDictionary(
                kv => kv.Key,
                kv => new BundleStateSummary(kv.Value.State, kv.Value.Version, kv.Value.ProgressPct)),
            LogicalNodeIds: null,
            SegmentId: null,
            CurrentGroupId: r.CurrentGroupId,
            AppliedConfigVersion: r.AppliedConfigVersion);
    }

    public IReadOnlyList<ComponentHealth> GetComponentHealth(TimeProvider time)
    {
        var now = time.GetUtcNow();
        return _agents.Values.Select(r => new ComponentHealth(
            $"Agent:{r.AgentId}",
            (now - r.LastSeenAt).TotalSeconds,
            0)).ToList();
    }

    // ── Phase 3 membership ──────────────────────────────────────────────────────────────────────

    public void SetCurrentGroup(string agentId, string? groupId)
    {
        if (_agents.TryGetValue(agentId, out var record))
            record.CurrentGroupId = groupId;
    }

    public string? GetCurrentGroup(string agentId)
    {
        if (_agents.TryGetValue(agentId, out var record))
            return record.CurrentGroupId;
        return null;
    }

    public IReadOnlyList<string> GetAgentsInGroup(string groupId)
    {
        return _agents.Values
            .Where(r => r.CurrentGroupId?.Equals(groupId, StringComparison.OrdinalIgnoreCase) == true)
            .Select(r => r.AgentId)
            .ToList();
    }

    public IReadOnlyList<(string AgentId, string? GroupId)> GetAllMemberships()
    {
        return _agents.Values
            .Select(r => (r.AgentId, r.CurrentGroupId))
            .ToList();
    }

    public async Task<IDisposable> LockAgentAsync(string agentId, CancellationToken ct)
    {
        // Ensure a record exists (agents may not be online when membership is set from config)
        var record = _agents.GetOrAdd(agentId, id => new AgentRecord { AgentId = id, Presence = "Offline", LastSeenAt = DateTimeOffset.UtcNow });
        await record.GroupLock.WaitAsync(ct);
        return new ReleaseSemaphore(record.GroupLock);
    }

    public void HydrateGroup(string agentId, string? groupId)
    {
        var record = _agents.GetOrAdd(agentId, id => new AgentRecord { AgentId = id, Presence = "Offline", LastSeenAt = DateTimeOffset.UtcNow });
        record.CurrentGroupId = groupId;
    }

    // ── Phase 10: Fleet sync helpers ─────────────────────────────────────────────────────────────

    public IReadOnlyList<(string AgentId, string GroupId)> GetAgentsWithGroup()
        => _agents.Values
            .Where(r => !string.IsNullOrWhiteSpace(r.CurrentGroupId))
            .Select(r => (r.AgentId, r.CurrentGroupId!))
            .ToList();

    public string? GetActiveVersion(string agentId, string bundleId)
    {
        if (!_agents.TryGetValue(agentId, out var record)) return null;
        if (record.BundleStates.TryGetValue(bundleId, out var entry) && entry.State == "Active")
            return entry.Version;
        return null;
    }

    public string? GetSegment(string agentId, ISiteConfigStore configStore)
    {
        var agent = configStore.Current.Topology.Agents
            .FirstOrDefault(a => a.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase));
        return agent?.SegmentId;
    }

    public IReadOnlyList<string> ResolveScope(BundleScopeSpec scope, ISiteConfigStore configStore)
    {
        var cfg = configStore.Current;
        var allWork = cfg.Topology.Agents
            .Where(a => !a.IsMaster && !a.IsRelay)
            .ToList();

        return scope.Type?.ToLowerInvariant() switch
        {
            "fleet" => allWork.Select(a => a.AgentId).ToList(),
            "capability" when !string.IsNullOrWhiteSpace(scope.Capability) =>
                allWork.Where(a => a.Capabilities.Contains(scope.Capability, StringComparer.OrdinalIgnoreCase))
                       .Select(a => a.AgentId).ToList(),
            _ => allWork.Select(a => a.AgentId).ToList(),
        };
    }

    private sealed class ReleaseSemaphore : IDisposable
    {
        private readonly SemaphoreSlim _sem;
        public ReleaseSemaphore(SemaphoreSlim sem) => _sem = sem;
        public void Dispose() => _sem.Release();
    }
}
