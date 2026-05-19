using Xunit;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>Common assertions for Phase 4 transfer and cache invariants.</summary>
public static class TransferAssertions
{
    /// <summary>
    /// Asserts that the master cache entry for <paramref name="bundleId"/>/<paramref name="version"/>
    /// has exactly <paramref name="expected"/> NAS reads recorded.
    /// </summary>
    public static async Task AssertNasReadCountAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        int expected,
        CancellationToken ct = default)
    {
        var dump  = await cluster.MasterClient.GetCacheStateAsync(ct);
        var entry = dump?.Entries.FirstOrDefault(
            e => e.BundleId == bundleId && e.Version == version);

        Assert.True(entry is not null,
            $"No cache entry found for {bundleId}/{version}. " +
            $"Cache dump: {System.Text.Json.JsonSerializer.Serialize(dump)}");

        Assert.Equal(expected, entry!.UpstreamReadCount);
    }

    /// <summary>
    /// Asserts that the master cache entry for <paramref name="bundleId"/>/<paramref name="version"/>
    /// is in the expected state ("Cached", "Filling", "Failed", etc.).
    /// </summary>
    public static async Task AssertCacheStateAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        string expectedState,
        CancellationToken ct = default)
    {
        var dump  = await cluster.MasterClient.GetCacheStateAsync(ct);
        var entry = dump?.Entries.FirstOrDefault(
            e => e.BundleId == bundleId && e.Version == version);

        Assert.True(entry is not null,
            $"No cache entry found for {bundleId}/{version}. " +
            $"Cache dump: {System.Text.Json.JsonSerializer.Serialize(dump)}");

        Assert.Equal(expectedState, entry!.State);
    }

    /// <summary>
    /// Asserts that the active junction for <paramref name="bundleId"/> on
    /// <paramref name="agentId"/> exists and points to the extracted directory.
    /// </summary>
    public static void AssertJunctionPointsToExtracted(
        TestCluster cluster,
        string agentId,
        string bundleId,
        string version)
    {
        var junction     = cluster.Fs.AgentActiveJunction(agentId, bundleId);
        var extractedDir = cluster.Fs.AgentExtractedDir(agentId, bundleId, version);

        FsAssertions.JunctionTargetEquals(junction, extractedDir);
    }
}
