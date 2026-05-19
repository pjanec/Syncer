using SyncSystem.Contracts;
using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

// ── Interface ──────────────────────────────────────────────────────────────────────────────────

public interface IFleetSyncDispatcher
{
    /// <summary>Scans bundles with Fleet/Capability scope and dispatches deploy intents for agents that need updating.</summary>
    Task DispatchAsync(CancellationToken ct);

    /// <summary>Returns a preview of what DispatchAsync would create, without actually creating intents.</summary>
    Task<IReadOnlyList<FleetSyncPreviewItem>> PreviewAsync(CancellationToken ct);
}

public sealed record FleetSyncPreviewItem(string AgentId, string BundleId, string LatestVersion, string CurrentVersion);

// ── Implementation ─────────────────────────────────────────────────────────────────────────────

public sealed class FleetSyncDispatcher : IFleetSyncDispatcher
{
    private readonly IFleetSyncModeService _fleetSync;
    private readonly IFleetState _fleet;
    private readonly IBundleRegistry _bundleRegistry;
    private readonly IPublishedVersionStore _versionStore;
    private readonly IIntentRepository _intentRepo;
    private readonly ISiteConfigStore _configStore;
    private readonly SegmentDispatchQueue _queue;
    private readonly TimeProvider _time;
    private readonly ILogger<FleetSyncDispatcher> _log;

    public FleetSyncDispatcher(
        IFleetSyncModeService fleetSync,
        IFleetState fleet,
        IBundleRegistry bundleRegistry,
        IPublishedVersionStore versionStore,
        IIntentRepository intentRepo,
        ISiteConfigStore configStore,
        SegmentDispatchQueue queue,
        TimeProvider time,
        ILogger<FleetSyncDispatcher> log)
    {
        _fleetSync = fleetSync;
        _fleet = fleet;
        _bundleRegistry = bundleRegistry;
        _versionStore = versionStore;
        _intentRepo = intentRepo;
        _configStore = configStore;
        _queue = queue;
        _time = time;
        _log = log;

        // Subscribe to fleet sync mode changes — triggers dispatch when enabled
        _fleetSync.Changed += OnFleetSyncChanged;
    }

    private void OnFleetSyncChanged(object? sender, EventArgs e)
    {
        if (_fleetSync.Current.Enabled)
        {
            _ = Task.Run(() => DispatchAsync(CancellationToken.None));
        }
    }

    public async Task DispatchAsync(CancellationToken ct)
    {
        if (!_fleetSync.Current.Enabled) return;

        var items = await ComputeNeededDeploymentsAsync(ct);
        foreach (var (agentId, bundleId, latestVersion) in items)
        {
            var intentId = $"fsm-{agentId}-{bundleId}-{_time.GetUtcNow().ToUnixTimeMilliseconds()}";
            var intent = new Intent
            {
                IntentId = intentId,
                AgentId = agentId,
                BundleId = bundleId,
                Version = latestVersion,
                State = "Pending",
                CreatedAt = _time.GetUtcNow(),
                UpdatedAt = _time.GetUtcNow(),
                Kind = "Deploy",
                TargetType = "Fleet",
            };
            try
            {
                await _intentRepo.CreateAsync(intent, ct);
                _log.LogInformation("FleetSyncDispatcher: queued intent {IntentId} for agent {AgentId} bundle {BundleId} v{Version}",
                    intentId, agentId, bundleId, latestVersion);
                var segment = _fleet.GetSegment(agentId, _configStore) ?? "default";
                await _queue.EnqueueAsync(intent, segment, ct);
            }
            catch (ConflictException)
            {
                // Intent already exists (idempotent)
            }
        }
    }

    public async Task<IReadOnlyList<FleetSyncPreviewItem>> PreviewAsync(CancellationToken ct)
    {
        var items = await ComputeNeededDeploymentsAsync(ct);
        var result = new List<FleetSyncPreviewItem>();
        foreach (var (agentId, bundleId, latestVersion) in items)
        {
            var current = _fleet.GetActiveVersion(agentId, bundleId) ?? "(none)";
            result.Add(new FleetSyncPreviewItem(agentId, bundleId, latestVersion, current));
        }
        return result;
    }

    // ── Helpers ────────────────────────────────────────────────────────────────────────────────

    private async Task<IReadOnlyList<(string AgentId, string BundleId, string Version)>> ComputeNeededDeploymentsAsync(CancellationToken ct)
    {
        var bundles = _bundleRegistry.ListAll();
        var result = new List<(string, string, string)>();

        foreach (var bundle in bundles)
        {
            if (bundle.ScopeSpec is null) continue;
            if (!IsFleetScopeType(bundle.ScopeSpec.Type)) continue;

            var versions = await _versionStore.GetVersionsAsync(bundle.BundleId, ct);
            if (versions.Count == 0) continue;
            var latest = versions.OrderByDescending(v => v.PublishedAt).First();

            var targetAgents = _fleet.ResolveScope(bundle.ScopeSpec, _configStore);
            foreach (var agentId in targetAgents)
            {
                var current = _fleet.GetActiveVersion(agentId, bundle.BundleId);
                if (current == latest.Version) continue;

                // Check there's no pending/executing intent for this agent+bundle
                var pending = await _intentRepo.ListAsync(agentId: agentId, bundleId: bundle.BundleId, ct: ct);
                var hasPending = pending.Any(i => i.State is "Pending" or "Executing" or "Staging" or "StagedOnAgent" or "Activating");
                if (hasPending) continue;

                result.Add((agentId, bundle.BundleId, latest.Version));
            }
        }
        return result;
    }

    private static bool IsFleetScopeType(string? type) =>
        type?.ToLowerInvariant() is "fleet" or "capability";
}
