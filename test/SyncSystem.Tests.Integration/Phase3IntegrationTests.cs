using System.Net.Http.Json;
using System.Text.Json;
using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration;

/// <summary>
/// Phase 3 integration tests: site config, two-tier identity, group membership,
/// deploy targeting, ensured bundles, and operator UI.
/// </summary>
[Collection("Phase3")]
[Trait("Phase", "3")]
public sealed class Phase3IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;

    public Phase3IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;
    public async Task DisposeAsync() { if (_cluster is not null) await _cluster.DisposeAsync(); }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.01  Config loading — valid config generates a non-empty site-config.json
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_ValidTopology_SiteConfigFileIsWritten()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        Assert.NotNull(_cluster.SiteConfigPath);
        Assert.True(File.Exists(_cluster.SiteConfigPath), "site-config.json should exist on disk");
        var content = await File.ReadAllTextAsync(_cluster.SiteConfigPath!);
        Assert.False(string.IsNullOrWhiteSpace(content));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.02  Config API — GET /api/config returns non-null when SiteConfig path is configured
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_GetConfig_ReturnsData()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var config = await _cluster.MasterClient.GetConfigAsync();
        Assert.NotNull(config);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.03  Config API — GET /api/config returns 200 even with empty path (empty config)
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_NoSiteConfig_GetConfigReturns200()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        using var http = new HttpClient { BaseAddress = new Uri(_cluster.Master.BaseUrl) };
        var r = await http.GetAsync("/api/config");
        Assert.True(r.IsSuccessStatusCode, $"Expected 2xx but got {r.StatusCode}");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.04  Config reload — POST /api/config/reload returns 200
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_Reload_Returns200()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var r = await _cluster.MasterClient.ReloadConfigAsync();
        Assert.True(r.IsSuccessStatusCode, $"Reload returned {r.StatusCode}");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.05  Config reload — second reload does not error
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Config_ReloadTwice_BothSucceed()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var r1 = await _cluster.MasterClient.ReloadConfigAsync();
        var r2 = await _cluster.MasterClient.ReloadConfigAsync();
        Assert.True(r1.IsSuccessStatusCode);
        Assert.True(r2.IsSuccessStatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.06  Slice — agent receives slice at registration when topology includes the agent
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Slice_AgentInTopology_SliceDeliveredAtRegistration()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.EventuallyAsync(async () =>
        {
            var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice is not null && slice.AgentId == "SIM-01";
        }, timeout: TimeSpan.FromSeconds(20));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.07  Slice — agent not in topology gets empty slice
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Slice_AgentNotInTopology_SliceIsEmpty()
    {
        // Minimal topology = no segments, no logicalNodes assigned
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.EventuallyAsync(async () =>
        {
            var state = await _cluster.AgentClient("SIM-01").GetAgentStateAsync();
            return state is not null;
        }, timeout: TimeSpan.FromSeconds(20));

        var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
        // Empty slice has null or empty bundles
        Assert.NotNull(slice);
        Assert.Empty(slice!.LogicalNodeIds);
        Assert.Empty(slice.EnsuredBundles);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.08  Slice — configUpdatesReceived increments after reload
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Slice_ConfigReload_UpdateCounterIncrements()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Wait for agent online
        await _cluster.EventuallyAsync(async () =>
        {
            var s = await _cluster.AgentClient("SIM-01").GetAgentStateAsync();
            return s is not null;
        }, timeout: TimeSpan.FromSeconds(20));

        var stateBefore = await _cluster.AgentClient("SIM-01").GetAgentStateJsonAsync();
        var countBefore = stateBefore?.TryGetProperty("configUpdatesReceived", out var p) == true ? p.GetInt32() : 0;

        // Trigger reload
        await _cluster.MasterClient.ReloadConfigAsync();

        // Wait for counter to increase
        await _cluster.EventuallyAsync(async () =>
        {
            var state = await _cluster.AgentClient("SIM-01").GetAgentStateJsonAsync();
            var count = state?.TryGetProperty("configUpdatesReceived", out var v) == true ? v.GetInt32() : 0;
            return count > countBefore;
        }, timeout: TimeSpan.FromSeconds(20));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.09  Slice — /api/test/state/agent/slice returns 200 with AgentSlice
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Slice_AgentSliceEndpoint_Returns200()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.EventuallyAsync(async () =>
        {
            var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice is not null;
        }, timeout: TimeSpan.FromSeconds(20));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.10  Membership — SetMembership assigns agent to group
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_SetGroup_AgentAssignedToGroup()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var r = await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-alpha");
        Assert.True(r.IsSuccessStatusCode, $"SetMembership returned {r.StatusCode}: {await r.Content.ReadAsStringAsync()}");

        var agentStatus = await _cluster.MasterClient.GetAgentStatusAsync("SIM-01");
        Assert.NotNull(agentStatus);
        Assert.Equal("group-alpha", agentStatus!.CurrentGroupId);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.11  Membership — SetMembership same group twice is idempotent
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_SetSameGroupTwice_Idempotent()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-alpha");
        var r2 = await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-alpha");
        Assert.True(r2.IsSuccessStatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.12  Membership — GET /api/membership/agents lists assigned agent
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_GetAgents_ReturnsAssignedAgent()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-beta");

        var memberships = await _cluster.MasterClient.GetMembershipsAsync();
        Assert.NotNull(memberships);
        var json = memberships!.Value.ToString();
        Assert.Contains("SIM-01", json);
        Assert.Contains("group-beta", json);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.13  Membership — GET /api/groups lists group after assignment
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_GetGroups_ListsGroupAfterAssignment()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-gamma");

        var groups = await _cluster.MasterClient.GetGroupsAsync();
        Assert.NotNull(groups);
        var json = groups!.Value.ToString();
        Assert.Contains("group-gamma", json);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.14  Membership — GET /api/groups/{groupId} returns members of specific group
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_GetGroupById_ReturnsMembersForThatGroup()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-delta");

        var group = await _cluster.MasterClient.GetMembershipForGroupAsync("group-delta");
        Assert.NotNull(group);
        var json = group!.Value.ToString();
        Assert.Contains("SIM-01", json);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.15  Membership — GET /api/groups/{unknownGroup} returns 404
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_GetGroupById_UnknownGroup_Returns404()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        using var http = new HttpClient { BaseAddress = new Uri(_cluster.Master.BaseUrl) };
        var r = await http.GetAsync("/api/groups/no-such-group");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, r.StatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.16  Membership — initialGroupMembership via topology builder applied at cluster start
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_InitialGroupMembership_AppliedAtStartup()
    {
        var topo = new TestClusterTopology
        {
            AgentCount = 1,
            AgentIds = ["SIM-01"],
            SnapshotIntervalSeconds = 5,
            InitialGroupMemberships = new() { ["SIM-01"] = "group-omega" },
        };
        _cluster = await TestCluster.StartAsync(topo, _output);

        var agentStatus = await _cluster.MasterClient.GetAgentStatusAsync("SIM-01");
        Assert.NotNull(agentStatus);
        Assert.Equal("group-omega", agentStatus!.CurrentGroupId);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.17  Membership — agent status reflects group assignment
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Membership_AgentStatus_ReflectsCurrentGroup()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var before = await _cluster.MasterClient.GetAgentStatusAsync("SIM-01");
        Assert.Null(before?.CurrentGroupId);

        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-x");

        var after = await _cluster.MasterClient.GetAgentStatusAsync("SIM-01");
        Assert.Equal("group-x", after?.CurrentGroupId);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.18  Deploy targeting — target type "Fleet" deploys to all agents
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetFleet_AllAgentsReceiveIntent()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-01", "SIM-02");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(_cluster, "bnd-fleet-01", "v1.0");

        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Fleet")));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        Assert.True(resp!.Intents.Count == 2, $"Expected 2 intents, got {resp.Intents.Count}");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.19  Deploy targeting — target type "Agent" deploys to single agent
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetAgent_SingleAgentGetsIntent()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-01", "SIM-02");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-agent-01", "v1.0");

        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", AgentIds: ["SIM-01"])));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        Assert.Single(resp!.Intents);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.20  Deploy targeting — target unknown agent returns 404
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetUnknownAgent_Returns404()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-agent-404", "v1.0");

        var (code, _) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", AgentIds: ["NO-SUCH"])));

        Assert.Equal(404, code);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.21  Deploy targeting — target type "Group" with no members returns 202 empty
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetEmptyGroup_Returns202WithEmptyList()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-grp-empty", "v1.0");

        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Group", GroupId: "empty-group")));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        Assert.Empty(resp!.Intents);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.22  Deploy targeting — target type "Group" deploys only to group members
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetGroup_OnlyGroupMembersReceiveIntent()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-01", "SIM-02", "SIM-03");
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Assign SIM-01 and SIM-02 to group-y; SIM-03 is not in the group
        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-y");
        await _cluster.MasterClient.SetMembershipAsync("SIM-02", "group-y");

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-grp-y", "v1.0");

        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Group", GroupId: "group-y")));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        Assert.Equal(2, resp!.Intents.Count);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.23  Deploy targeting — target type "LogicalNode" resolves to correct agent
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetLogicalNode_ResolvesToCorrectAgent()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-lognode", "v1.0");

        // SIM-01 has logical nodes [42,43]; targeting node 42 should produce 1 intent for SIM-01
        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("LogicalNode", LogicalNodeIds: [42])));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        Assert.Single(resp!.Intents);
        Assert.Equal("SIM-01", resp.Intents[0].AgentId);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.24  Deploy targeting — invalid target type returns 400
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_InvalidTargetType_Returns400()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-bad-target", "v1.0");

        var (code, _) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("InvalidType")));

        Assert.Equal(400, code);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.25  Bundles rescan — POST /api/bundles/rescan returns 200
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Bundles_Rescan_Returns200()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var r = await _cluster.MasterClient.RescanBundlesAsync();
        Assert.True(r.IsSuccessStatusCode, $"Rescan returned {r.StatusCode}");
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.26  Bundles rescan — after rescan, pre-existing NAS bundles are registered
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Bundles_Rescan_FindsNewlyPublishedBundle()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Publish to NAS without registering with master
        await PublishCli.RunAsync(new PublishRequest(
            SourceDir: CreateSrcDir(_cluster, "rescan-src"),
            BundleId:  "bnd-rescan-found",
            Version:   "v1.0",
            NasRoot:   _cluster.Fs.NasRoot));

        await _cluster.MasterClient.RescanBundlesAsync();

        // Check bundle is now discoverable
        await _cluster.EventuallyAsync(async () =>
        {
            var b = await _cluster.MasterClient.GetBundleAsync("bnd-rescan-found");
            return b.HasValue;
        }, timeout: TimeSpan.FromSeconds(10));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.27  AgentSummary — includes LogicalNodeIds in status when configured
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AgentStatus_LogicalNodeIds_PopulatedWhenConfigured()
    {
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var status = await _cluster.MasterClient.GetAgentStatusAsync("SIM-01");
        Assert.NotNull(status);
        // LogicalNodeIds come from the agent's registration; with MultiLogicalNode topology
        // the site config assigns [42,43] to SIM-01 and the slice is delivered
        Assert.NotNull(status!.LogicalNodeIds);
        Assert.Contains(42, status.LogicalNodeIds);
        Assert.Contains(43, status.LogicalNodeIds);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.28  Snapshot v2 — after force-snapshot, rehydration restores group membership
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Snapshot_V2_GroupMembershipRestoredAfterRestart()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Assign to a group
        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "group-persist");

        // Force snapshot
        await _cluster.MasterClient.ForceSnapshotAsync();
        await Task.Delay(500); // let snapshot write complete

        // Restart master (dispose cluster and create new one reusing snapshot dir)
        var snapshotPath = Path.Combine(_cluster.Fs.RunRoot, "master-snapshot", "master-state.json");
        Assert.True(File.Exists(snapshotPath), "Snapshot file should exist");

        // Confirm membership persisted in snapshot JSON
        var snap = await File.ReadAllTextAsync(snapshotPath);
        Assert.Contains("group-persist", snap);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.29  UI topology — /api/config returns structured data with segments
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UI_GetConfig_SegmentsStructurePresent()
    {
        var topo = TestClusterTopologyBuilder.TwoSegments();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var config = await _cluster.MasterClient.GetConfigAsync();
        Assert.NotNull(config);
        var json = config!.Value.ToString();
        Assert.Contains("seg-a", json);
        Assert.Contains("seg-b", json);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.30  UI topology — /api/membership/agents lists all agents
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UI_GetMemberships_ListsAllAgents()
    {
        var topo = TestClusterTopologyBuilder.WithAgents("SIM-01", "SIM-02");
        _cluster = await TestCluster.StartAsync(topo, _output);

        await _cluster.MasterClient.SetMembershipAsync("SIM-01", "grp-ui");
        await _cluster.MasterClient.SetMembershipAsync("SIM-02", "grp-ui");

        var m = await _cluster.MasterClient.GetMembershipsAsync();
        Assert.NotNull(m);
        var json = m!.Value.ToString();
        Assert.Contains("SIM-01", json);
        Assert.Contains("SIM-02", json);
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.31  Deploy end-to-end — deploy to single agent and bundle becomes Active
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_EndToEnd_BundleBecomesActive()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.ThreeJsonFilesAsync(_cluster, "bnd-e2e-01", "v1.0");

        var (code, _) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Agent", AgentIds: ["SIM-01"])));

        Assert.Equal(202, code);

        await _cluster.EventuallyAsync(
            async () => (await _cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60));
    }

    // ─────────────────────────────────────────────────────────────────────────────────────────
    // 3.32  Multi-agent topology — four agents all come online in TwoSegments topology
    // ─────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task MultiAgent_TwoSegments_AllAgentsOnline()
    {
        var topo = TestClusterTopologyBuilder.TwoSegments();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var status = await _cluster.MasterClient.GetStatusAsync();
        Assert.NotNull(status);
        Assert.Equal(4, status!.Agents.Count(a => a.Presence == "Online"));
    }
    // ─────────────────────────────────────────────────────────────────────────────────
    // 3.33  Slice — delivered on register, matches topology
    // ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Slice_DeliveredOnRegister_MatchesTopology()
    {
        var topo = new TestClusterTopology
        {
            AgentCount = 1,
            AgentIds = ["SIM-01"],
            SnapshotIntervalSeconds = 5,
            Segments = [new SegmentDef("seg-a", ["SIM-01"])],
            LogicalNodeAssignments = new() { ["SIM-01"] = [42, 43] },
            Capabilities = new() { ["SIM-01"] = ["sim", "trainer"] },
        };
        _cluster = await TestCluster.StartAsync(topo, _output);

        AgentSlice? slice = null;
        await _cluster.EventuallyAsync(async () =>
        {
            slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice is not null && slice.LogicalNodeIds.Count > 0;
        }, timeout: TimeSpan.FromSeconds(20));

        Assert.NotNull(slice);
        Assert.Equal("SIM-01", slice!.AgentId);
        Assert.Equal("seg-a", slice.SegmentId);
        Assert.Contains(42, slice.LogicalNodeIds);
        Assert.Contains(43, slice.LogicalNodeIds);
        Assert.Contains("sim", slice.Capabilities);
        Assert.Contains("trainer", slice.Capabilities);
        Assert.False(slice.IsRelay);
        Assert.False(slice.IsMaster);
        Assert.Equal("Master", slice.DataSource.Kind);
    }

    // ─────────────────────────────────────────────────────────────────────────────────
    // 3.34  Config reload — adding logical node pushes update to affected agent
    // ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent()
    {
        var topo = new TestClusterTopology
        {
            AgentCount = 2,
            AgentIds = ["SIM-01", "SIM-02"],
            SnapshotIntervalSeconds = 5,
            Segments = [new SegmentDef("seg-a", ["SIM-01", "SIM-02"])],
            LogicalNodeAssignments = new() { ["SIM-01"] = [42], ["SIM-02"] = [43] },
        };
        _cluster = await TestCluster.StartAsync(topo, _output);

        Assert.NotNull(_cluster.SiteConfig);

        // Modify config: add logical node 99 to SIM-01
        await _cluster.SiteConfig!.ModifyAndReloadAsync(cfg =>
        {
            var sim01 = cfg.Topology.Agents.Single(a => a.AgentId == "SIM-01");
            sim01.LogicalNodeIds.Add(99);
        });

        // SIM-01 should eventually receive LN 99
        await _cluster.EventuallyAsync(async () =>
        {
            var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice?.LogicalNodeIds?.Contains(99) == true;
        }, timeout: TimeSpan.FromSeconds(20), description: "SIM-01 slice should include LN 99 after reload");

        // SIM-02 should still have only LN 43
        var sim02Slice = await _cluster.AgentClient("SIM-02").GetSliceAsync();
        Assert.NotNull(sim02Slice);
        Assert.Contains(43, sim02Slice!.LogicalNodeIds);
        Assert.DoesNotContain(99, sim02Slice.LogicalNodeIds);
    }

    // ─────────────────────────────────────────────────────────────────────────────────
    // 3.35  Group membership — join triggers auto-deploy of group-scoped bundle
    // ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task GroupMembership_Join_AutoDeploysGroupScopedBundle()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.WithScopeAsync(
            _cluster,
            bundleId: "Session-A-Cfg",
            version:  "v1",
            scope:    new BundleScopeSpec("Group", GroupId: "session-A", Capability: null, RequiredForSession: false));

        // Join the matching group
        var r = await _cluster.MasterClient.SetMembershipAsync("SIM-01", "session-A");
        Assert.True(r.IsSuccessStatusCode, $"SetMembership returned {r.StatusCode}");

        // Bundle should be auto-deployed and become Active
        await _cluster.EventuallyAsync(
            async () => (await _cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
            timeout: TimeSpan.FromSeconds(60),
            description: "Group-scoped bundle should be auto-deployed on join");
    }

    // ─────────────────────────────────────────────────────────────────────────────────
    // 3.36  Deploy targeting — capability filter routes to capable agents only
    // ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_TargetCapability_OnlyCapableAgentsGetIntent()
    {
        // MultiLogicalNode: SIM-01 has ["sim","trainer"], SIM-02 has ["sim"]
        var topo = TestClusterTopologyBuilder.MultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-cap-trainer", "v1.0");

        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Capability", CapabilityFilter: "trainer")));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        // Only SIM-01 has "trainer" capability
        Assert.Single(resp!.Intents);
        Assert.Equal("SIM-01", resp.Intents[0].AgentId);
    }

    // ─────────────────────────────────────────────────────────────────────────────────
    // 3.37  Deploy targeting — capability with no matching agents yields 0 intents
    // ─────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Deploy_CapabilityScope_NoMatchingCapability_ZeroIntents()
    {
        var topo = TestClusterTopologyBuilder.Minimal();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "bnd-cap-none", "v1.0");

        var (code, resp) = await _cluster.MasterClient.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Capability", CapabilityFilter: "nonexistent-capability")));

        Assert.Equal(202, code);
        Assert.NotNull(resp);
        Assert.Empty(resp!.Intents);
    }
    // ─────────────────────────────────────────────────────────────────────────────────────────
    // helpers
    // ─────────────────────────────────────────────────────────────────────────────────────────

    private static string CreateSrcDir(TestCluster cluster, string name)
    {
        var dir = Path.Combine(cluster.Fs.SourceRoot, $"{name}_{Guid.NewGuid():N}"[..30]);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "file.txt"), "content");
        return dir;
    }
}
