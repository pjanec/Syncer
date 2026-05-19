using System.Text.Json;
using Xunit;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Helper for publishing multiple versions of a bundle to NAS and registering them with master,
/// intended for Phase 11 GC tests that need multiple versions on disk.
/// </summary>
public static class MultiVersionSetup
{
    /// <summary>
    /// Publishes and registers N versions of a bundle.
    /// Versions are named v1, v2, … vN (or the provided suffix pattern).
    /// Returns list of published versions in order (oldest first).
    /// </summary>
    public static async Task<IReadOnlyList<PreparedBundle>> PublishVersionsAsync(
        TestCluster cluster,
        string bundleId,
        int count,
        string versionPrefix = "v",
        CancellationToken ct = default)
    {
        var results = new List<PreparedBundle>(count);
        for (var i = 1; i <= count; i++)
        {
            var version = $"{versionPrefix}{i}";
            var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, bundleId, version);
            results.Add(bundle);
        }
        return results;
    }

    /// <summary>
    /// Publishes N versions, deploys the last one to all agents, and waits for Active state.
    /// Returns the list of all published versions.
    /// </summary>
    public static async Task<IReadOnlyList<PreparedBundle>> PublishAndDeployLatestAsync(
        TestCluster cluster,
        string bundleId,
        int count,
        string versionPrefix = "v",
        TimeSpan? deployTimeout = null,
        CancellationToken ct = default)
    {
        var versions = await PublishVersionsAsync(cluster, bundleId, count, versionPrefix, ct);
        var latestVersion = versions[^1].Version;

        // Deploy to all agents
        var req = new SyncSystem.Contracts.DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundleId,
            Version: latestVersion,
            Target: new SyncSystem.Contracts.TargetSpec("Fleet"));
        var (statusCode, _) = await cluster.MasterClient.DeployAsync(req, ct);
        Assert.True(statusCode is 200 or 202, $"Deploy returned {statusCode}");

        var timeout = deployTimeout ?? TimeSpan.FromSeconds(30);
        await cluster.EventuallyAsync(async () =>
        {
            foreach (var agent in cluster.Agents)
            {
                var s = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundleId, ct);
                if (s?.State != "Active") return false;
            }
            return true;
        }, timeout: timeout, description: $"all agents Active for bundle {bundleId}@{latestVersion}");

        return versions;
    }

    /// <summary>
    /// Returns the list of version directories that currently exist on NAS for a bundle.
    /// </summary>
    public static IReadOnlyList<string> GetNasVersionsOnDisk(TestCluster cluster, string bundleId)
    {
        var versionsDir = cluster.Fs.NasVersionsDir(bundleId);
        if (!Directory.Exists(versionsDir))
            return Array.Empty<string>();
        return Directory.GetDirectories(versionsDir)
            .Select(d => Path.GetFileName(d)!)
            .OrderBy(v => v)
            .ToList();
    }

    /// <summary>
    /// Returns number of entries currently in the NAS trash directory.
    /// </summary>
    public static int GetNasTrashCount(TestCluster cluster)
    {
        var trashDir = cluster.Fs.NasTrashDir();
        if (!Directory.Exists(trashDir)) return 0;
        return Directory.GetDirectories(trashDir).Length;
    }
}
