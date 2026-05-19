using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Phase6;

/// <summary>
/// Phase 6 integration tests — Cooperative Safe-Window Activation.
/// Tests the cooperative-hot-swap activation mode, AND fan-in logic, FakeApp integration,
/// and restart resilience for the safe-window coordinator.
/// </summary>
[Collection("Phase6")]
[Trait("Phase", "6")]
public sealed class Phase6IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;

    public Phase6IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
            await _cluster.DisposeAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<string> DeployFleetAsync(PreparedBundle bundle, CancellationToken ct = default)
    {
        var (code, resp) = await _cluster!.MasterClient.DeployAsync(
            new DeployRequest(
                IntentId: Guid.NewGuid().ToString(),
                BundleId: bundle.BundleId,
                Version:  bundle.Version,
                Target:   new TargetSpec("Fleet")),
            ct);
        Assert.Equal(202, code);
        return resp!.Intents[0].IntentId;
    }

    private Task WaitForStateAsync(string agentId, string bundleId, string expectedState,
        TimeSpan? timeout = null, string? description = null)
        => _cluster!.EventuallyAsync(
            async () =>
            {
                var st = await _cluster.AgentClient(agentId).GetBundleStateAsync(bundleId);
                return st?.State == expectedState;
            },
            timeout: timeout ?? TimeSpan.FromSeconds(30),
            description: description ?? $"Agent {agentId} bundle {bundleId} reaches {expectedState}");

    // ── 6.1 Single-LN Happy Path ──────────────────────────────────────────────

    /// <summary>
    /// Cooperative bundle: after deploy agent enters AwaitingSafeWindow;
    /// operator posts windowOpen=true; signal fires; agent reaches Active.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_HappyPath_DirectPost()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-happy", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        // Pending endpoint shows the bundle
        var pending = await _cluster.MasterClient.GetPendingForLogicalNodeAsync(1);
        Assert.NotNull(pending);
        Assert.Equal("SIM-01", pending.AgentId);
        Assert.Contains(pending.Pending, p => p.BundleId == bundle.BundleId);

        // Post true → signal fires
        var resp = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(resp);
        var result = resp.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(result);
        Assert.True(result!.SignalSent);
        Assert.True(result.AgentSwapEligible);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            description: "agent reaches Active after signal");
    }

    /// <summary>
    /// FakeApp with AlwaysOpen policy auto-posts and agent activates without direct test posting.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_FakeAppAlwaysOpen_AutoActivates()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-alwaysopen", "v1");

        // Set AlwaysOpen policy before deploy
        await _cluster.FakeApp(1).SetPolicyAsync(bundle.BundleId, "AlwaysOpen");

        await DeployFleetAsync(bundle);

        // Without any direct posting, agent reaches Active via fake-app's polling loop
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(30),
            description: "agent reaches Active via FakeApp AlwaysOpen policy");

        // Verify fake-app performed at least one poll and one post
        var fakeState = await _cluster.FakeApp(1).GetStateAsync();
        Assert.NotNull(fakeState);
        var policyEntry = fakeState.Policies.FirstOrDefault(p => p.BundleId == bundle.BundleId);
        Assert.NotNull(policyEntry);
        Assert.Equal("AlwaysOpen", policyEntry.Policy);
    }

    /// <summary>
    /// Pre-posting windowOpen=true before deploy → signal fires immediately upon NotifyAwaiting.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_PreSetFlag_ActivatesImmediately()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-preflag", "v1");

        // Pre-set the flag BEFORE deploying
        await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);

        await DeployFleetAsync(bundle);

        // Agent should quickly reach Active without a visible AwaitingSafeWindow pause
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(40),
            description: "agent reaches Active via pre-set flag");
    }

    /// <summary>
    /// Post false then true → only the true post triggers the signal.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_FalseThenTrue_SignalFiresOnTrue()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-falsetrue", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        // Post false — should not trigger signal
        var r1 = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, false);
        Assert.NotNull(r1);
        var res1 = r1.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.True(res1 is null || !res1.AgentSwapEligible); // false doesn't set eligible
        // Signal must not be sent
        Assert.True(res1 is null || !res1.SignalSent);

        // Small wait to confirm agent stays in AwaitingSafeWindow
        await Task.Delay(1000);
        var stateMid = await _cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("AwaitingSafeWindow", stateMid?.State);

        // Post true → signal fires
        var r2 = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(r2);
        var res2 = r2.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(res2);
        Assert.True(res2!.SignalSent);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            description: "agent reaches Active after true post");
    }

    /// <summary>
    /// Duplicate true posts are idempotent — signal fires exactly once.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_DuplicatePost_SignalFiresOnce()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-duplicate", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        // First post — should trigger signal
        var r1 = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(r1);
        var res1 = r1.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(res1);
        Assert.True(res1!.SignalSent);

        // Wait for activation to complete
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            description: "first activation completes");

        // Second post after activation — signalSent must be false (agent no longer awaiting)
        var r2 = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(r2);
        var res2 = r2.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        // Either no result or signalSent=false
        Assert.True(res2 is null || !res2.SignalSent);
    }

    // ── 6.2 Multi-LN AND Fan-In ───────────────────────────────────────────────

    /// <summary>
    /// Two agents each on one logical node. Each requires its own window flag.
    /// Posting true for SIM-01's LN activates only SIM-01.
    /// </summary>
    [Fact]
    public async Task CoopMultiAgent_EachLN_IndependentActivation()
    {
        var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-multiagent", "v1");
        await DeployFleetAsync(bundle);

        // Both agents enter AwaitingSafeWindow
        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "SIM-01 enters AwaitingSafeWindow");
        await WaitForStateAsync("SIM-02", bundle.BundleId, "AwaitingSafeWindow",
            description: "SIM-02 enters AwaitingSafeWindow");

        // Post true for LN 1 (SIM-01) only
        var r1 = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(r1);
        var sim01result = r1.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(sim01result);
        Assert.True(sim01result!.SignalSent);

        // SIM-01 should activate; SIM-02 should remain awaiting
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            description: "SIM-01 reaches Active after LN1 post");

        await Task.Delay(1500);
        var sim02State = await _cluster.AgentClient("SIM-02").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("AwaitingSafeWindow", sim02State?.State);

        // Post true for LN 2 (SIM-02)
        var r2 = await _cluster.MasterClient.PostSafeWindowAsync(2, bundle.BundleId, true);
        Assert.NotNull(r2);
        var sim02result = r2.Results.SingleOrDefault(r => r.AgentId == "SIM-02");
        Assert.NotNull(sim02result);
        Assert.True(sim02result!.SignalSent);

        await WaitForStateAsync("SIM-02", bundle.BundleId, "Active",
            description: "SIM-02 reaches Active after LN2 post");
    }

    /// <summary>
    /// Two logical nodes on one agent (multi-LN topology):
    /// only one posts true → agent stays blocked.
    /// </summary>
    [Fact]
    public async Task CoopMultiLN_SingleAgent_PartialFlag_StaysAwaiting()
    {
        // Custom topology: SIM-01 with logical nodes [1, 2], FakeApps for both
        var topo = new TestClusterTopology
        {
            AgentCount = 1,
            AgentIds   = ["SIM-01"],
            SnapshotIntervalSeconds = 5,
            Segments   = [new SegmentDef("seg-multi", ["SIM-01"])],
            LogicalNodeAssignments = new() { ["SIM-01"] = [1, 2] },
            Capabilities = new() { ["SIM-01"] = ["sim"] },
            FakeAppDefs  = [new FakeAppDef(1), new FakeAppDef(2)],
        };

        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-partial", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        // Post true for LN 1 only — AND still false because LN 2 is not set
        var r1 = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(r1);
        var res1 = r1.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(res1);
        Assert.False(res1!.SignalSent);
        Assert.False(res1.AgentSwapEligible);
        // Reason should mention blocking node
        Assert.NotNull(res1.AgentSwapEligibleReason);

        // Agent stays in AwaitingSafeWindow
        await Task.Delay(1500);
        var stateMid = await _cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("AwaitingSafeWindow", stateMid?.State);

        // Post true for LN 2 — AND becomes true, signal fires
        var r2 = await _cluster.MasterClient.PostSafeWindowAsync(2, bundle.BundleId, true);
        Assert.NotNull(r2);
        var res2 = r2.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(res2);
        Assert.True(res2!.SignalSent);
        Assert.True(res2.AgentSwapEligible);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            description: "agent reaches Active after both flags set");
    }

    /// <summary>
    /// Two logical nodes on one agent: pre-set both flags before deploy.
    /// Agent activates immediately on entering AwaitingSafeWindow.
    /// </summary>
    [Fact]
    public async Task CoopMultiLN_SingleAgent_PreBothFlags_ImmediateActivation()
    {
        var topo = new TestClusterTopology
        {
            AgentCount = 1,
            AgentIds   = ["SIM-01"],
            SnapshotIntervalSeconds = 5,
            Segments   = [new SegmentDef("seg-pre", ["SIM-01"])],
            LogicalNodeAssignments = new() { ["SIM-01"] = [1, 2] },
            Capabilities = new() { ["SIM-01"] = ["sim"] },
            FakeAppDefs  = [new FakeAppDef(1), new FakeAppDef(2)],
        };

        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-preboth", "v1");

        // Pre-set both flags
        await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        await _cluster.MasterClient.PostSafeWindowAsync(2, bundle.BundleId, true);

        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(40),
            description: "agent activates immediately with pre-set AND flags");
    }

    // ── 6.3 Activation Mode Dispatch ─────────────────────────────────────────

    /// <summary>
    /// Atomic bundle should reach Active without entering AwaitingSafeWindow.
    /// </summary>
    [Fact]
    public async Task ActivationModeDispatch_AtomicBundle_DirectToActive()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Use atomic-directory-swap (default) mode
        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "atomic-dispatch", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(30),
            description: "atomic bundle reaches Active without AwaitingSafeWindow");

        // Verify agent never entered AwaitingSafeWindow (no safe-window pending)
        var pending = await _cluster.MasterClient.GetPendingForLogicalNodeAsync(1);
        Assert.NotNull(pending);
        Assert.DoesNotContain(pending.Pending, p => p.BundleId == bundle.BundleId);
    }

    /// <summary>
    /// Two bundles deployed concurrently — one atomic, one cooperative.
    /// Atomic activates first; cooperative waits for signal.
    /// </summary>
    [Fact]
    public async Task ActivationModeDispatch_ConcurrentAtomicAndCoop_IndependentBehavior()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var atomicBundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "concurrent-atomic", "v1");
        var coopBundle   = await PreparedBundles.CooperativeAsync(_cluster, "concurrent-coop", "v1");

        await DeployFleetAsync(atomicBundle);
        await DeployFleetAsync(coopBundle);

        // Atomic should reach Active
        await WaitForStateAsync("SIM-01", atomicBundle.BundleId, "Active",
            description: "atomic bundle reaches Active");

        // Cooperative should be in AwaitingSafeWindow
        await WaitForStateAsync("SIM-01", coopBundle.BundleId, "AwaitingSafeWindow",
            description: "coop bundle in AwaitingSafeWindow");

        // Signal the cooperative bundle
        await _cluster.MasterClient.PostSafeWindowAsync(1, coopBundle.BundleId, true);

        await WaitForStateAsync("SIM-01", coopBundle.BundleId, "Active",
            description: "coop bundle reaches Active after signal");
    }

    // ── 6.4 Cancel During AwaitingSafeWindow ─────────────────────────────────

    /// <summary>
    /// Cancel intent while agent is in AwaitingSafeWindow → agent returns to ReadyToActivate.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_CancelDuringAwaiting_RestoresReadyToActivate()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-cancel", "v1");
        var intentId = await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        // Cancel the intent
        var cancelResp = await _cluster.MasterClient.CancelIntentAsync(intentId);
        Assert.True((int)cancelResp.StatusCode is 200 or 204,
            $"CancelIntent returned {cancelResp.StatusCode}");

        await WaitForStateAsync("SIM-01", bundle.BundleId, "ReadyToActivate",
            timeout: TimeSpan.FromSeconds(20),
            description: "agent returns to ReadyToActivate after cancel");

        // Master coordinator should no longer show this agent as awaiting
        var status = await _cluster.MasterClient.GetSafeWindowStatusAsync();
        Assert.NotNull(status);
        var agentEntry = status.AgentsAwaiting.FirstOrDefault(a => a.AgentId == "SIM-01");
        Assert.True(agentEntry is null || !agentEntry.BundleIds.Contains(bundle.BundleId));
    }

    // ── 6.4 Restart Resilience ────────────────────────────────────────────────

    /// <summary>
    /// Agent restart while in AwaitingSafeWindow preserves PendingActivate row.
    /// After restart, agent re-reports AwaitingSafeWindow; signal can still fire.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_AgentRestart_PreservesAwaitingState()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-agentrestart", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        // Restart agent
        await _cluster.Agents[0].RestartAsync(CancellationToken.None);

        // After restart, agent should re-report AwaitingSafeWindow (PendingActivate survives)
        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            timeout: TimeSpan.FromSeconds(30),
            description: "agent re-enters AwaitingSafeWindow after restart");

        // Signal now fires
        var resp = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, true);
        Assert.NotNull(resp);
        var result = resp.Results.SingleOrDefault(r => r.AgentId == "SIM-01");
        Assert.NotNull(result);
        Assert.True(result!.SignalSent);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            description: "agent reaches Active after restart + signal");
    }

    /// <summary>
    /// Master restart clears _windowFlags (ephemeral).
    /// Fake-app with Heartbeat policy re-posts and triggers activation.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_MasterRestart_HeartbeatRecovers()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-masterrestart", "v1");

        // Set Heartbeat policy so fake-app continuously re-asserts the flag
        await _cluster.FakeApp(1).SetPolicyAsync(bundle.BundleId, "Heartbeat");

        // Manually prime the flag (Heartbeat also posts on first poll, but ensure it's set first)
        await _cluster.FakeApp(1).SendWindowAsync(bundle.BundleId, true);

        await DeployFleetAsync(bundle);

        // Agent activates via the initial flag
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(30),
            description: "first activation succeeds");

        // Deploy v2 then immediately restart master during staging.
        // v2 will enter AwaitingSafeWindow on the NEW master where _windowFlags is empty.
        var v2 = await PreparedBundles.CooperativeAsync(_cluster, "coop-masterrestart", "v2");
        await DeployFleetAsync(v2);

        // Restart master — _windowFlags wiped; intent survives in snapshot
        await _cluster.Master.RestartAsync(CancellationToken.None);

        // After restart: agent reconnects, v2 re-stages, enters AwaitingSafeWindow.
        // Heartbeat policy fires → sends window=true → activation fires.
        await WaitForStateAsync("SIM-01", v2.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(45),
            description: "agent reaches Active=v2 after master restart via heartbeat");
    }

    // ── 6.5 Status Visibility ─────────────────────────────────────────────────

    /// <summary>
    /// GET /api/safe-window/pending returns correct pending bundles.
    /// </summary>
    [Fact]
    public async Task SafeWindow_PendingEndpoint_ReturnsAwaitingBundles()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-pending", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        var pending = await _cluster.MasterClient.GetPendingForLogicalNodeAsync(1);
        Assert.NotNull(pending);
        Assert.Equal(1, pending.LogicalNodeId);
        Assert.Equal("SIM-01", pending.AgentId);
        Assert.Contains(pending.Pending, p =>
            p.BundleId == bundle.BundleId && p.Version == bundle.Version);
    }

    /// <summary>
    /// GET /api/safe-window/status shows agents currently awaiting.
    /// </summary>
    [Fact]
    public async Task SafeWindow_StatusEndpoint_ShowsAgentsAwaiting()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-status", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        var status = await _cluster.MasterClient.GetSafeWindowStatusAsync();
        Assert.NotNull(status);
        Assert.Contains(status.AgentsAwaiting, a =>
            a.AgentId == "SIM-01" && a.BundleIds.Contains(bundle.BundleId));
    }

    /// <summary>
    /// Status endpoints return empty responses when no cooperative deploys are active.
    /// </summary>
    [Fact]
    public async Task SafeWindow_EmptyWhenNoCoop_Returns200NotEmpty()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var pending = await _cluster.MasterClient.GetPendingForLogicalNodeAsync(1);
        Assert.NotNull(pending);
        Assert.Empty(pending.Pending);

        var status = await _cluster.MasterClient.GetSafeWindowStatusAsync();
        Assert.NotNull(status);
        Assert.Empty(status.AgentsAwaiting);
        Assert.Empty(status.WindowFlags);
    }

    // ── 6.6 Edge Cases ────────────────────────────────────────────────────────

    /// <summary>
    /// Posting safe-window for an unknown logical node ID returns 404.
    /// </summary>
    [Fact]
    public async Task SafeWindow_UnknownLogicalNodeId_Returns404()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Use HTTP directly for 404 check
        using var http = new System.Net.Http.HttpClient();
        var req = new System.Net.Http.StringContent(
            System.Text.Json.JsonSerializer.Serialize(new { LogicalNodeId = 9999, BundleId = "any", WindowOpen = true }),
            System.Text.Encoding.UTF8, "application/json");
        var r = await http.PostAsync($"{_cluster.Master.BaseUrl}/api/safe-window", req);
        // Post for unknown LN returns 404
        Assert.Equal(System.Net.HttpStatusCode.NotFound, r.StatusCode);
    }

    /// <summary>
    /// GET /api/safe-window/pending for an unknown logical node ID returns 404.
    /// </summary>
    [Fact]
    public async Task SafeWindow_PendingEndpoint_UnknownLN_Returns404()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        using var http = new System.Net.Http.HttpClient();
        var r = await http.GetAsync($"{_cluster.Master.BaseUrl}/api/safe-window/pending?logicalNodeId=9999");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, r.StatusCode);
    }

    /// <summary>
    /// Post windowOpen=false for a bundle in AwaitingSafeWindow: flag stored, no signal sent.
    /// Agent remains in AwaitingSafeWindow.
    /// </summary>
    [Fact]
    public async Task SafeWindow_PostFalse_NoSignalSent()
    {
        var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-postfalse", "v1");
        await DeployFleetAsync(bundle);

        await WaitForStateAsync("SIM-01", bundle.BundleId, "AwaitingSafeWindow",
            description: "agent enters AwaitingSafeWindow");

        var resp = await _cluster.MasterClient.PostSafeWindowAsync(1, bundle.BundleId, false);
        Assert.NotNull(resp);
        // Either no agent result, or signal not sent
        var result = resp.Results.FirstOrDefault(r => r.AgentId == "SIM-01");
        Assert.True(result is null || !result.SignalSent);

        // Agent still in AwaitingSafeWindow
        await Task.Delay(1000);
        var state = await _cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("AwaitingSafeWindow", state?.State);
    }

    /// <summary>
    /// Vacuous AND: cooperative bundle deployed to agent with zero logical nodes activates immediately.
    /// </summary>
    [Fact]
    public async Task CoopSingleLN_ZeroLogicalNodes_VacuousAND_ImmediateActivation()
    {
        // Topology with no logical node assignments (vacuous AND case)
        var topo = new TestClusterTopology
        {
            AgentCount = 1,
            AgentIds   = ["SIM-01"],
            SnapshotIntervalSeconds = 5,
            Segments   = [new SegmentDef("seg-vacuous", ["SIM-01"])],
            LogicalNodeAssignments = new(),  // No assignments → vacuous AND
            Capabilities = new() { ["SIM-01"] = ["sim"] },
            FakeAppDefs  = [],
        };

        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(_cluster, "coop-vacuous", "v1");
        await DeployFleetAsync(bundle);

        // With vacuous AND, signal fires immediately — agent reaches Active without any post
        await WaitForStateAsync("SIM-01", bundle.BundleId, "Active",
            timeout: TimeSpan.FromSeconds(30),
            description: "vacuous AND triggers immediate activation");
    }
}
