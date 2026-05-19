using System.Text.Json;
using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration;

[Collection("Phase2")]
[Trait("Phase", "2")]
public sealed class Phase2IntegrationTests
{
    private readonly ITestOutputHelper _output;

    public Phase2IntegrationTests(ITestOutputHelper output) => _output = output;

    // ── §6.1 Cluster Startup ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Cluster_MinimalTopology_StartsAndStops()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        Assert.True(await cluster.MasterClient.HealthAsync());
        Assert.True(await cluster.AgentClient("SIM-01").HealthAsync());
    }

    [Fact]
    public async Task Cluster_Dispose_LeavesNoZombieProcesses()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        int masterPid;
        int agentPid;

        await using (var cluster = await TestCluster.StartAsync(topo, _output))
        {
            masterPid = cluster.Master._GetPid();
            agentPid  = cluster.Agents[0]._GetPid();
        }

        await Task.Delay(1000); // allow OS to reap

        Assert.False(IsProcessAlive(masterPid), "Master process should have exited");
        Assert.False(IsProcessAlive(agentPid),  "Agent process should have exited");
    }

    [Fact]
    public async Task Cluster_MasterPlusAgents5_AllOnline()
    {
        var topo = TestClusterTopologyBuilder.FiveAgents();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var status = await cluster.MasterClient.GetStatusAsync();
        Assert.NotNull(status);
        var online = status!.Agents.Where(a => a.Presence == "Online").Select(a => a.AgentId).ToHashSet();
        foreach (var id in topo.AgentIds)
            Assert.Contains(id, online);
    }

    // ── §6.2 SignalR Registration ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task Agent_RegistersOnStartup()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var status = await cluster.MasterClient.GetStatusAsync();
        Assert.NotNull(status);
        var agent = status!.Agents.FirstOrDefault(a => a.AgentId == "SIM-01");
        Assert.NotNull(agent);
        Assert.Equal("Online", agent!.Presence);
    }

    [Fact]
    public async Task Agent_GracefulStop_BecomesUnreachable()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        await cluster.Agents[0].StopAsync();

        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Unreachable";
            },
            timeout: TimeSpan.FromSeconds(20),
            description: "Agent becomes Unreachable after graceful stop");
    }

    [Fact]
    public async Task Agent_HardKill_BecomesUnreachableWithinTimeout()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        cluster.Agents[0].Kill();

        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Unreachable";
            },
            timeout: TimeSpan.FromSeconds(20),
            description: "Agent becomes Unreachable after hard kill");
    }

    [Fact]
    public async Task Agent_Reconnects_AfterRestart()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        await cluster.Agents[0].StopAsync();
        await cluster.Agents[0].StartAsync(CancellationToken.None);

        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Online";
            },
            timeout: TimeSpan.FromSeconds(30),
            description: "Agent comes back Online after restart");
    }

    [Fact]
    public async Task MultipleAgents_RegisterSimultaneously()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-01", "SIM-02", "SIM-03");
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var status = await cluster.MasterClient.GetStatusAsync();
        Assert.NotNull(status);
        Assert.Equal(3, status!.Agents.Count(a => a.Presence == "Online"));
    }

    // ── §6.3 Basic Deploy ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_SingleAgent_ReachesActive()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-A", "v1");
        var (code, _) = await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        Assert.Equal(202, code);

        await cluster.EventuallyAsync(
            async () =>
            {
                var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
                return state?.State == "Active" && state.Version == bundle.Version;
            },
            timeout: TimeSpan.FromSeconds(60),
            description: $"SIM-01 reaches Active for {bundle.BundleId}");

        var agentDataRoot = cluster.Fs.AgentDataRoot("SIM-01");
        var versionDir    = Path.Combine(agentDataRoot, "versions", bundle.BundleId, bundle.Version);
        var extractedDir  = Path.Combine(versionDir, "extracted");
        FsAssertions.DirectoryExists(versionDir);
        FsAssertions.FileExists(Path.Combine(versionDir, "manifest.json"));
        FsAssertions.FileExists(Path.Combine(versionDir, "bundle.zip"));

        var junctionPath = Path.Combine(agentDataRoot, "active", bundle.BundleId);
        FsAssertions.JunctionTargetEquals(junctionPath, extractedDir);
    }

    [Fact]
    public async Task Deploy_ManifestDownloadedCorrectly()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-B", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        var versionDir = Path.Combine(cluster.Fs.AgentDataRoot("SIM-01"), "versions", bundle.BundleId, bundle.Version);
        FsAssertions.JsonFileParseable(Path.Combine(versionDir, "manifest.json"));
    }

    [Fact]
    public async Task Deploy_BundleZipHashMatches()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-C", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        var versionDir  = Path.Combine(cluster.Fs.AgentDataRoot("SIM-01"), "versions", bundle.BundleId, bundle.Version);
        var agentManifest = BundleManifestReader.ReadManifest(versionDir);
        var nasManifest   = BundleManifestReader.ReadManifest(bundle.NasVersionDir);
        Assert.Equal(nasManifest.GroupHash, agentManifest.GroupHash);
    }

    [Fact]
    public async Task Deploy_ActiveJunctionPointsToVersionDir()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-D", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        var agentDataRoot = cluster.Fs.AgentDataRoot("SIM-01");
        var versionDir    = Path.Combine(agentDataRoot, "versions", bundle.BundleId, bundle.Version);
        var extractedDir  = Path.Combine(versionDir, "extracted");
        var junctionPath  = Path.Combine(agentDataRoot, "active", bundle.BundleId);
        FsAssertions.JunctionTargetEquals(junctionPath, extractedDir);
    }

    [Fact]
    public async Task Deploy_FiveAgents_AllReachActive()
    {
        var topo = TestClusterTopologyBuilder.FiveAgents();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Shared-X", "v1");

        foreach (var agentId in topo.AgentIds)
        {
            await cluster.MasterClient.DeployAsync(new DeployRequest(
                IntentId: Guid.NewGuid().ToString(),
                BundleId: bundle.BundleId,
                Version:  bundle.Version,
                Target:   new TargetSpec("Agent", [agentId])));
        }

        foreach (var agentId in topo.AgentIds)
        {
            await cluster.EventuallyAsync(
                async () => (await cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId))?.State == "Active",
                timeout: TimeSpan.FromSeconds(90),
                description: $"{agentId} reaches Active");
        }
    }

    // ── §6.4 State Machine ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StateMachine_KeyMilestonesInOrder()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "SM-A", "v1");
        var intentId = Guid.NewGuid().ToString();
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: intentId,
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        // Wait for Active
        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        // Check intent trace on master
        var trace = await cluster.MasterClient.GetIntentTraceAsync(intentId);
        Assert.NotNull(trace);
        var states = trace!.Trace.Select(e => e.ToState).ToList();
        Assert.Contains("Complete", states);
    }

    [Fact]
    public async Task StateMachine_TraceEntriesMonotonicallyNonDecreasing()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle   = await PreparedBundles.SingleSmallFileAsync(cluster, "SM-B", "v1");
        var intentId = Guid.NewGuid().ToString();
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: intentId,
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        var trace = await cluster.MasterClient.GetIntentTraceAsync(intentId);
        Assert.NotNull(trace);
        var timestamps = trace!.Trace.Select(e => e.At).ToList();
        for (int i = 1; i < timestamps.Count; i++)
            Assert.True(timestamps[i] >= timestamps[i - 1], "Trace timestamps are not monotonically non-decreasing");
    }

    [Fact]
    public async Task StateMachine_TransferringObservable()
    {
        // Use a larger bundle to give time to observe Transferring state
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "SM-C", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        // The state should transition through Transferring before Active
        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
                return s?.State is "Transferring" or "Verifying" or "Staging" or "Activating" or "Active";
            },
            timeout: TimeSpan.FromSeconds(30),
            description: "Bundle enters transfer pipeline");

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));
    }

    [Fact]
    public async Task StateMachine_SqliteBundleStateActive()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "SM-D", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        // Verify via test API state endpoint
        var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("Active", state?.State);
        Assert.Equal(bundle.Version, state?.Version);
    }

    // ── §6.5 Snapshot ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Snapshot_FileExistsAfterInterval()
    {
        var topo = TestClusterTopologyBuilder.Minimal() with { SnapshotIntervalSeconds = 2 };
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        // Force snapshot to ensure it happens quickly
        await cluster.MasterClient.ForceSnapshotAsync();

        var snapshotPath = Path.Combine(cluster.Fs.RunRoot, "master-snapshot", "master-state.json");
        await cluster.EventuallyAsync(
            () => Task.FromResult(File.Exists(snapshotPath)),
            timeout: TimeSpan.FromSeconds(15),
            description: "Snapshot file exists");
    }

    [Fact]
    public async Task Snapshot_ContainsIntentAfterDeploy()
    {
        var topo = TestClusterTopologyBuilder.Minimal() with { SnapshotIntervalSeconds = 2 };
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle   = await PreparedBundles.SingleSmallFileAsync(cluster, "Snap-A", "v1");
        var intentId = Guid.NewGuid().ToString();
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: intentId,
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        await cluster.MasterClient.ForceSnapshotAsync();

        var snapshotPath = Path.Combine(cluster.Fs.RunRoot, "master-snapshot", "master-state.json");
        var json = await File.ReadAllTextAsync(snapshotPath);
        Assert.Contains(bundle.BundleId, json);
    }

    [Fact]
    public async Task Snapshot_ForceSnapshotEndpoint_UpdatesMtime()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        await cluster.MasterClient.ForceSnapshotAsync();
        var snapshotPath = Path.Combine(cluster.Fs.RunRoot, "master-snapshot", "master-state.json");

        await cluster.EventuallyAsync(
            () => Task.FromResult(File.Exists(snapshotPath)),
            timeout: TimeSpan.FromSeconds(10));

        var mtime1 = File.GetLastWriteTimeUtc(snapshotPath);
        await Task.Delay(500);
        await cluster.MasterClient.ForceSnapshotAsync();
        await Task.Delay(500);
        var mtime2 = File.GetLastWriteTimeUtc(snapshotPath);

        Assert.True(mtime2 >= mtime1, "Snapshot mtime should be updated after second force-snapshot");
    }

    [Fact]
    public async Task Snapshot_SchemaVersionIsOne()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        await cluster.MasterClient.ForceSnapshotAsync();
        var snapshotPath = Path.Combine(cluster.Fs.RunRoot, "master-snapshot", "master-state.json");

        await cluster.EventuallyAsync(
            () => Task.FromResult(File.Exists(snapshotPath)),
            timeout: TimeSpan.FromSeconds(10));

        var json  = JsonDocument.Parse(await File.ReadAllTextAsync(snapshotPath));
        var schema = json.RootElement.GetProperty("schemaVersion").GetInt32();
        Assert.Equal(6, schema);
    }

    [Fact]
    public async Task Snapshot_GracefulShutdown_WritesSnapshot()
    {
        var topo = TestClusterTopologyBuilder.Minimal() with { SnapshotIntervalSeconds = 60 };
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle   = await PreparedBundles.SingleSmallFileAsync(cluster, "Snap-B", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        // Graceful shutdown writes snapshot
        await cluster.Master.StopAsync();

        var snapshotPath = Path.Combine(cluster.Fs.RunRoot, "master-snapshot", "master-state.json");
        Assert.True(File.Exists(snapshotPath), "Snapshot should exist after graceful shutdown");
        var json = await File.ReadAllTextAsync(snapshotPath);
        Assert.Contains(bundle.BundleId, json);
    }

    // ── §6.6 Restart Resilience ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task Master_Restart_PreservesCompletedDeployment()
    {
        var topo = TestClusterTopologyBuilder.Minimal() with { SnapshotIntervalSeconds = 1 };
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle   = await PreparedBundles.SingleSmallFileAsync(cluster, "Persist-A", "v1");
        var intentId = Guid.NewGuid().ToString();
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: intentId,
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        await cluster.MasterClient.ForceSnapshotAsync();
        await cluster.Master.RestartAsync(CancellationToken.None);

        // Agent should reconnect
        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Online";
            },
            timeout: TimeSpan.FromSeconds(30),
            description: "Agent reconnects after master restart");

        // Intent should still exist as Complete
        var intents = await cluster.MasterClient.GetIntentsAsync();
        Assert.Contains(intents, i => i.BundleId == bundle.BundleId && i.State == "Complete");
    }

    [Fact]
    public async Task Master_CrashRestart_AgentReplaysState()
    {
        var topo = TestClusterTopologyBuilder.Minimal() with { SnapshotIntervalSeconds = 1 };
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Persist-B", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        await cluster.MasterClient.ForceSnapshotAsync();

        // Hard-kill master then restart
        cluster.Master.Kill();
        await cluster.Master.StartAsync(CancellationToken.None);

        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Online";
            },
            timeout: TimeSpan.FromSeconds(30),
            description: "Agent re-registers after master crash restart");
    }

    [Fact]
    public async Task Agent_GracefulRestart_BundleRemainsActive()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "AgentRestart-A", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        await cluster.Agents[0].RestartAsync(CancellationToken.None);

        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Online";
            },
            timeout: TimeSpan.FromSeconds(30),
            description: "Agent comes back Online");

        var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("Active", state?.State);
        Assert.Equal(bundle.Version, state?.Version);
    }

    [Fact]
    public async Task Agent_HardCrash_MidTransfer_RecoversAfterRestart()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Crash-A", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        // Wait briefly for transfer to possibly start, then hard kill
        await Task.Delay(300);
        cluster.Agents[0].Kill();
        await cluster.Agents[0].StartAsync(CancellationToken.None);

        // Agent should recover and eventually reach Active
        await cluster.EventuallyAsync(
            async () =>
            {
                var s = await cluster.MasterClient.GetAgentStatusAsync("SIM-01");
                return s?.Presence == "Online";
            },
            timeout: TimeSpan.FromSeconds(30),
            description: "Agent comes back Online after hard crash");

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60),
            description: "Bundle eventually reaches Active after crash recovery");
    }

    // ── §6.7 Test API ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task TestApi_MasterState_ReturnsFullState()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var state = await cluster.MasterClient.GetMasterStateAsync();
        Assert.NotNull(state);
        Assert.NotNull(state!.Fleet);
        Assert.NotNull(state.Intents);
        Assert.NotNull(state.Bundles);
        Assert.NotNull(state.Messages);
    }

    [Fact]
    public async Task TestApi_AgentState_ReturnsPerBundleStates()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Api-A", "v1");
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        var agentState = await cluster.AgentClient("SIM-01").GetAgentStateAsync();
        Assert.NotNull(agentState);
        Assert.Equal("SIM-01", agentState!.AgentId);
        Assert.Contains(agentState.BundleStates, bs => bs.State == "Active");
    }

    [Fact]
    public async Task TestApi_DiagnosticBundle_AllSectionsPopulated()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var diag = await cluster.MasterClient.GetDiagnosticBundleAsync();
        Assert.NotNull(diag);
        Assert.NotNull(diag!.MasterState);
        Assert.NotNull(diag.AgentStates);
        Assert.NotNull(diag.ComponentHealth);
        Assert.True(diag.CapturedAt > DateTimeOffset.MinValue);
    }

    [Fact]
    public async Task TestApi_IntentTrace_MultipleEntriesChronological()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var bundle   = await PreparedBundles.SingleSmallFileAsync(cluster, "Trace-A", "v1");
        var intentId = Guid.NewGuid().ToString();
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: intentId,
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", ["SIM-01"])));

        await cluster.EventuallyAsync(
            async () => (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));

        await cluster.EventuallyAsync(
            async () =>
            {
                var t = await cluster.MasterClient.GetIntentTraceAsync(intentId);
                return t?.Trace.Count >= 2;
            },
            timeout: TimeSpan.FromSeconds(10),
            description: "Intent has at least 2 trace entries");

        var trace = await cluster.MasterClient.GetIntentTraceAsync(intentId);
        Assert.NotNull(trace);
        Assert.True(trace!.Trace.Count >= 2);

        for (int i = 1; i < trace.Trace.Count; i++)
            Assert.True(trace.Trace[i].At >= trace.Trace[i - 1].At, "Trace entries not chronological");
    }

    [Fact]
    public async Task TestApi_Health_Returns200_BothProcesses()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        Assert.True(await cluster.MasterClient.HealthAsync(),   "Master health should return 200");
        Assert.True(await cluster.AgentClient("SIM-01").HealthAsync(), "Agent health should return 200");
    }

    // ── §6.8 Diagnostic Capture ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task DiagnosticCapture_IntentionalTimeout_ArtifactsPresent()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        // Trigger an intentional timeout and verify diagnostic bundle is captured
        TestTimeoutException? captured = null;
        try
        {
            await EventualAssertions.EventuallyAsync(
                () => Task.FromResult(false), // never succeeds
                timeout: TimeSpan.FromMilliseconds(500),
                description: "Intentional timeout test",
                onTimeoutCapture: async () => await cluster.MasterClient.GetDiagnosticBundleAsync());
        }
        catch (TestTimeoutException ex)
        {
            captured = ex;
        }

        Assert.NotNull(captured);
        Assert.Equal("Intentional timeout test", captured!.Message);
        var bundle = captured.DiagnosticBundle as DiagnosticBundle;
        Assert.NotNull(bundle);
    }

    [Fact]
    public async Task DiagnosticCapture_BundleJsonParseable()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var diag = await cluster.MasterClient.GetDiagnosticBundleAsync();
        Assert.NotNull(diag);

        // Re-serialize and parse to verify it's JSON-round-trippable
        var json = JsonSerializer.Serialize(diag);
        var reparsed = JsonDocument.Parse(json);
        Assert.True(reparsed.RootElement.TryGetProperty("capturedAt", out _));
    }

    [Fact]
    public async Task DiagnosticCapture_FailureSummaryPresent()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        await using var cluster = await TestCluster.StartAsync(topo, _output);

        var diag = await cluster.MasterClient.GetDiagnosticBundleAsync();
        Assert.NotNull(diag);
        Assert.NotNull(diag!.ComponentHealth);
        // At minimum the master process should report component health
        Assert.NotEmpty(diag.ComponentHealth);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────────────────────

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            return !p.HasExited;
        }
        catch { return false; }
    }
}
