using SyncSystem.Contracts;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Phase 5 test fixtures for pre-filling relay caches.
/// </summary>
public static class RelayCacheFixtures
{
    /// <summary>
    /// Publishes <paramref name="bundleCount"/> small bundles, deploys each to one work agent
    /// in the relay's segment, and waits until each is in <c>Cached</c> state on the relay.
    /// Returns the list of prepared bundles.
    /// </summary>
    public static async Task<IReadOnlyList<PreparedBundle>> FillRelayCacheToCapacityAsync(
        TestCluster       cluster,
        string            relayAgentId,
        int               bundleCount,
        CancellationToken ct = default)
    {
        // Find one work agent in the relay's segment
        var workAgent = cluster.WorkAgents.FirstOrDefault(a =>
        {
            var client = cluster.AgentClient(a.AgentId);
            var slice  = client.GetSliceAsync(ct).GetAwaiter().GetResult();
            return slice?.DataSource.RelayAgentId == relayAgentId;
        }) ?? throw new InvalidOperationException(
            $"No work agent found in relay {relayAgentId}'s segment");

        var bundles = new List<PreparedBundle>();

        for (var i = 0; i < bundleCount; i++)
        {
            var bundleId = $"relay-fill-{relayAgentId.ToLowerInvariant()}-{i:D3}";
            var bundle = await PreparedBundles.SingleSmallFileAsync(
                cluster, bundleId, "v1.0");
            bundles.Add(bundle);

            // Deploy to the one work agent
            var (code, resp) = await cluster.MasterClient.DeployAsync(
                new DeployRequest(
                    IntentId: Guid.NewGuid().ToString(),
                    BundleId: bundle.BundleId,
                    Version:  bundle.Version,
                    Target:   new TargetSpec("Agent", AgentIds: [workAgent.AgentId])),
                ct);
            if (code != 202)
                throw new InvalidOperationException(
                    $"Deploy failed for {bundleId}: HTTP {code}");
        }

        // Wait for all bundles to be Cached on the relay
        var relayClient = cluster.AgentClient(relayAgentId);
        await cluster.EventuallyAsync(
            async () =>
            {
                var cacheState = await relayClient.GetCacheStateAsync(ct);
                if (cacheState is null) return false;
                foreach (var b in bundles)
                {
                    var entry = cacheState.Entries.FirstOrDefault(
                        e => e.BundleId == b.BundleId && e.Version == b.Version);
                    if (entry?.State != "Cached") return false;
                }
                return true;
            },
            timeout: TimeSpan.FromSeconds(120),
            description: $"All {bundleCount} bundles should be Cached on relay {relayAgentId}");

        return bundles;
    }
}
