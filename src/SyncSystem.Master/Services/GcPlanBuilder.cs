using SyncSystem.Cache;
using SyncSystem.Master.Models;
using SyncSystem.Contracts;

namespace SyncSystem.Master.Services;

/// <summary>
/// Composes NAS, master-cache, and per-agent GC plans into a unified GcPlan.
/// </summary>
public interface IGcPlanBuilder
{
    Task<GcPlan> BuildPlanAsync(GcScope scope, CancellationToken ct);
}

public sealed class GcPlanBuilder : IGcPlanBuilder
{
    private readonly INasGcExecutor _nasGc;
    private readonly ICacheCoordinator _cache;
    private readonly IFleetState _fleet;
    private readonly IBundleRegistry _bundles;
    private readonly IPublishedVersionStore _versions;
    private readonly IIntentRepository _intents;
    private readonly ISiteConfigStore _siteConfig;
    private readonly TimeProvider _time;

    public GcPlanBuilder(
        INasGcExecutor nasGc,
        ICacheCoordinator cache,
        IFleetState fleet,
        IBundleRegistry bundles,
        IPublishedVersionStore versions,
        IIntentRepository intents,
        ISiteConfigStore siteConfig,
        TimeProvider time)
    {
        _nasGc = nasGc;
        _cache = cache;
        _fleet = fleet;
        _bundles = bundles;
        _versions = versions;
        _intents = intents;
        _siteConfig = siteConfig;
        _time = time;
    }

    public async Task<GcPlan> BuildPlanAsync(GcScope scope, CancellationToken ct)
    {
        var plan = new GcPlan
        {
            Scope = scope,
            CreatedAt = _time.GetUtcNow(),
            ExpiresAt = _time.GetUtcNow().AddMinutes(30),
        };

        // Read retention config from site config
        var gcCfg = _siteConfig.Current.Operational.Gc;
        var keepLastN = gcCfg.Retention.NasKeepLastN;
        var extraForSession = gcCfg.Retention.NasExtraForRequiredForSession;
        var nodeLocalKeepLastN = gcCfg.Retention.NodeLocalKeepLastN;
        var trashRetentionHours = gcCfg.TrashRetentionHours;

        // NAS plan
        if (scope == GcScope.All || scope == GcScope.NasOnly)
        {
            plan.Nas = await _nasGc.BuildPlanAsync(keepLastN, extraForSession, ct);
            plan.TotalBytesReclaimed += plan.Nas.TotalBytesReclaimed;
        }

        // Master cache plan
        if (scope == GcScope.All || scope == GcScope.MasterCacheOnly)
        {
            plan.MasterCache = BuildMasterCachePlan();
            plan.TotalBytesReclaimed += plan.MasterCache.TotalBytesReclaimed;
        }

        // Agent (NodeLocal) plan
        if (scope == GcScope.All || scope == GcScope.NodeLocalOnly)
        {
            await BuildAgentPlansAsync(plan, nodeLocalKeepLastN, ct);
        }

        return plan;
    }

    private MasterCacheGcPlan BuildMasterCachePlan()
    {
        var plan = new MasterCacheGcPlan();
        var entries = _cache.ListEntries()
            .Where(e => e.State == CacheFillState.Cached)
            .OrderBy(e => e.LastAccessedAt ?? DateTimeOffset.MinValue)
            .ToList();

        foreach (var entry in entries)
        {
            var item = new MasterCacheEvict
            {
                BundleId = entry.BundleId,
                Version = entry.Version,
                SizeBytes = 0, // actual size computed during execution
                HasActiveReads = entry.ActiveReads > 0,
                Reason = "lru",
            };

            if (entry.ActiveReads > 0)
                plan.Skipped.Add(item);
            else
                plan.Evictions.Add(item);
        }

        return plan;
    }

    private async Task BuildAgentPlansAsync(GcPlan plan, int keepLastN, CancellationToken ct)
    {
        var snapshot = _fleet.GetFleetSnapshot();
        var terminalStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Complete", "Failed", "Cancelled", "Rollback" };
        var activeIntents = _intents.GetAll()
            .Where(i => !terminalStates.Contains(i.State))
            .ToList();

        // Active version per bundle/agent to always protect
        var activeVersions = new Dictionary<(string AgentId, string BundleId), string>(/* capacity */ 16);
        foreach (var intent in activeIntents)
        {
            if (!string.IsNullOrEmpty(intent.Version))
                activeVersions[(intent.AgentId, intent.BundleId)] = intent.Version;
        }

        foreach (var agent in snapshot.Agents)
        {
            var agentPlan = new AgentGcPlan { AgentId = agent.AgentId };

            foreach (var (bundleId, bundleState) in agent.Bundles)
            {
                // Only consider bundles that have an active version
                if (bundleState.Version is null) continue;

                // Add an eviction entry to signal the agent to clean up
                agentPlan.VersionEvictions.Add(new AgentVersionEvict
                {
                    BundleId = bundleId,
                    Version = "*", // signal: "clean versions exceeding keepLastN"
                    Reason = $"keepLastN={keepLastN}",
                });
            }

            if (agentPlan.VersionEvictions.Count > 0)
                plan.Agents.Add(agentPlan);
        }

        await Task.CompletedTask;
    }
}
