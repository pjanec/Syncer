using SyncSystem.Contracts;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// CAL (Cache Amplification Limit) validation helpers.
/// Enforces the invariant that each layer in the cascade reads exactly once from its upstream.
/// </summary>
public static class CalValidation
{
    /// <summary>
    /// Asserts that the master cache entry for <paramref name="bundleId"/>/<paramref name="version"/>
    /// has exactly 1 upstream (NAS) read.
    /// </summary>
    public static void AssertNasSeenOnce(CacheStateDump masterCache, string bundleId, string version)
    {
        var entry = masterCache.Entries.FirstOrDefault(
            e => e.BundleId == bundleId && e.Version == version);
        Assert.NotNull(entry);
        Assert.Equal(1, entry!.UpstreamReadCount);
    }

    /// <summary>
    /// Asserts that the relay cache entry for <paramref name="bundleId"/>/<paramref name="version"/>
    /// has exactly 1 upstream (Master) read.
    /// </summary>
    public static void AssertRelaySeenMasterOnce(CacheStateDump relayCache, string bundleId, string version)
    {
        var entry = relayCache.Entries.FirstOrDefault(
            e => e.BundleId == bundleId && e.Version == version);
        Assert.NotNull(entry);
        Assert.Equal(1, entry!.UpstreamReadCount);
    }

    /// <summary>
    /// Asserts that no relay agent has <c>Paths:NasRoot</c> configured.
    /// Reads relay env vars from the cluster's relay process definitions.
    /// </summary>
    public static void AssertNoNasRootOnRelay(TestCluster cluster)
    {
        foreach (var relay in cluster.Relays)
        {
            // RelayDef env should not have NasRoot set
            var nasRoot = relay.GetEnvVar("Paths__NasRoot");
            Assert.True(
                string.IsNullOrWhiteSpace(nasRoot),
                $"Relay {relay.AgentId} should not have Paths:NasRoot configured (got '{nasRoot}')");
        }
    }

    /// <summary>
    /// Asserts that all CacheWarm intents have reached state <c>Complete</c>
    /// and that the count matches <paramref name="expectedCount"/>.
    /// </summary>
    public static void AssertCacheWarmIntentsComplete(
        IReadOnlyList<IntentSummary> warmIntents, int expectedCount)
    {
        Assert.Equal(expectedCount, warmIntents.Count);
        foreach (var intent in warmIntents)
        {
            Assert.Equal("CacheWarm", intent.Kind);
            Assert.Equal("Complete", intent.State);
        }
    }

    /// <summary>
    /// Full CAL invariant check across master + all specified relays.
    /// </summary>
    public static async Task ValidateCalInvariantAsync(
        TestCluster               cluster,
        ITestOutputHelper         output,
        string                    bundleId,
        string                    version,
        string[]                  relayIds,
        CancellationToken         ct = default)
    {
        output.WriteLine($"[CAL] Validating CAL invariant for {bundleId}@{version} across {relayIds.Length} relay(s)");

        // Master: NAS read == 1
        var masterCache = await cluster.MasterClient.GetCacheStateAsync(ct);
        Assert.NotNull(masterCache);
        AssertNasSeenOnce(masterCache!, bundleId, version);
        output.WriteLine($"[CAL] Master: UpstreamReadCount == 1 ✓");

        // Each relay: upstream read from master == 1
        foreach (var relayId in relayIds)
        {
            var relayCache = await cluster.AgentClient(relayId).GetCacheStateAsync(ct);
            Assert.NotNull(relayCache);
            AssertRelaySeenMasterOnce(relayCache!, bundleId, version);
            output.WriteLine($"[CAL] Relay {relayId}: UpstreamReadCount == 1 ✓");
        }

        // No relay should have NAS access
        AssertNoNasRootOnRelay(cluster);
        output.WriteLine($"[CAL] No relay has NasRoot configured ✓");

        output.WriteLine($"[CAL] CAL invariant validated successfully");
    }
}
