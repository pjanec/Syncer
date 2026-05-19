using System.Collections.Concurrent;

namespace SyncSystem.Master.Services;

// ── Snapshots ─────────────────────────────────────────────────────────────────────────────────

public sealed record RelayCacheEntrySnapshot(
    string BundleId,
    string Version,
    string State,
    long?  BytesTotal,
    long   BytesPulled,
    int    UpstreamReadCount,
    string UpstreamKind);

public sealed record RelayStatusSnapshot(
    string AgentId,
    string SegmentId,
    string PresenceState,
    string DataPlaneUrl,
    IReadOnlyList<RelayCacheEntrySnapshot> CacheEntries,
    long            TotalSizeBytes,
    DateTimeOffset? LastPolledAt,
    string?         LastError = null);

// ── Interface ─────────────────────────────────────────────────────────────────────────────────

public interface IRelayStatusRegistry
{
    void Store(RelayStatusSnapshot snapshot);
    IReadOnlyList<RelayStatusSnapshot> GetAll();
    RelayStatusSnapshot? Get(string agentId);
}

// ── Implementation ────────────────────────────────────────────────────────────────────────────

public sealed class RelayStatusRegistry : IRelayStatusRegistry
{
    private readonly ConcurrentDictionary<string, RelayStatusSnapshot> _snapshots =
        new(StringComparer.OrdinalIgnoreCase);

    public void Store(RelayStatusSnapshot snapshot) =>
        _snapshots[snapshot.AgentId] = snapshot;

    public IReadOnlyList<RelayStatusSnapshot> GetAll() =>
        _snapshots.Values.ToList();

    public RelayStatusSnapshot? Get(string agentId) =>
        _snapshots.TryGetValue(agentId, out var s) ? s : null;
}
