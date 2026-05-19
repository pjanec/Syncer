using System.Net;
using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Phase9;

[Collection("Phase9")]
[Trait("Phase", "9")]
public sealed class Phase9IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;
    private TestMasterClient Master => _cluster!.MasterClient;

    public Phase9IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
            await _cluster.DisposeAsync();
    }

    // ── Topology helpers ──────────────────────────────────────────────────────────────────────

    private static TestClusterTopology ThreeAgentGroupTopo(string groupId = "session-A") => new()
    {
        AgentIds = ["SIM-01", "SIM-02", "SIM-03"],
        LogicalNodeAssignments = new() { ["SIM-01"] = [42], ["SIM-02"] = [43], ["SIM-03"] = [44] },
        InitialGroupMemberships = new() { ["SIM-01"] = groupId, ["SIM-02"] = groupId, ["SIM-03"] = groupId },
        SnapshotIntervalSeconds = 3,
        StartupTimeout = TimeSpan.FromSeconds(60),
    };

    private static TestClusterTopology SingleAgentGroupTopo(string groupId = "session-A") => new()
    {
        AgentIds = ["SIM-01"],
        LogicalNodeAssignments = new() { ["SIM-01"] = [42] },
        InitialGroupMemberships = new() { ["SIM-01"] = groupId },
        SnapshotIntervalSeconds = 3,
        StartupTimeout = TimeSpan.FromSeconds(60),
    };

    private async Task WaitAllActiveAsync(string[] agentIds, string bundleId,
        TimeSpan timeout, CancellationToken ct = default)
    {
        await _cluster!.EventuallyAsync(async () =>
        {
            foreach (var agentId in agentIds)
            {
                var s = await _cluster.AgentClient(agentId).GetBundleStateAsync(bundleId, ct);
                if (s?.State != "Active") return false;
            }
            return true;
        }, timeout: timeout, description: $"all agents Active for {bundleId}");
    }

    // ── Happy-path two-phase commit tests ─────────────────────────────────────────────────────

    /// <summary>P9T001: 3-agent coordinated deploy; all agents reach Active; transaction Complete.</summary>
    [Fact]
    public async Task P9T001_Transaction_RollbackAll_AllAgentsReachActive()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-A", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (status, deploy) = await Master.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Group", GroupId: "session-A"),
            Priority: "Normal",
            RequireCoordination: true,
            FailurePolicy: "RollbackAll"));

        Assert.Equal(202, status);
        Assert.NotNull(deploy?.TransactionId);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete",
            TimeSpan.FromSeconds(90), Master);

        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], bundle.BundleId, TimeSpan.FromSeconds(30));
    }

    /// <summary>P9T002: Single-agent coordinated deploy uses state machine and reaches Complete.</summary>
    [Fact]
    public async Task P9T002_Transaction_SingleAgent_UsesStateMachineReachesComplete()
    {
        _cluster = await TestCluster.StartAsync(SingleAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-B", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (status, deploy) = await Master.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId,
            Version:  bundle.Version,
            Target:   new TargetSpec("Group", GroupId: "session-A"),
            Priority: "Normal",
            RequireCoordination: true,
            FailurePolicy: "RollbackAll"));

        Assert.Equal(202, status);
        Assert.NotNull(deploy?.TransactionId);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete",
            TimeSpan.FromSeconds(60), Master);

        await _cluster.EventuallyAsync(async () =>
        {
            var s = await _cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
            return s?.State == "Active";
        }, timeout: TimeSpan.FromSeconds(30), description: "SIM-01 Active");
    }

    /// <summary>P9T003: Two consecutive transactions complete without interference.</summary>
    [Fact]
    public async Task P9T003_Transaction_TwoConsecutive_BothComplete()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var b1 = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-C1", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var b2 = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-C2", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, d1) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), b1.BundleId, b1.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            d1!.TransactionId!, "Complete", TimeSpan.FromSeconds(90), Master);

        var (_, d2) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), b2.BundleId, b2.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            d2!.TransactionId!, "Complete", TimeSpan.FromSeconds(90), Master);
    }

    // ── RollbackAll failure tests ─────────────────────────────────────────────────────────────

    /// <summary>P9T004: Persistent network failure + RollbackAll → transaction RolledBack, 0 agents Active.</summary>
    [Fact]
    public async Task P9T004_Transaction_RollbackAll_AllAgentsFail_NoneActivated()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-D", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        await Master.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action      = NetworkFailureAction.Drop,
            MatchCount  = null,
        });

        var (status, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        Assert.Equal(202, status);
        Assert.NotNull(deploy?.TransactionId);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "RolledBack",
            TimeSpan.FromSeconds(120), Master);

        var txn = await Master.GetTransactionAsync(deploy.TransactionId!);
        Assert.NotNull(txn);
        Assert.Equal("RolledBack", txn!.State);
        Assert.Equal(0, txn.AgentStates.Values.Count(s => s.Stage == "Active"));
    }

    /// <summary>P9T005: RollbackAll — no agent has the new version Active after rollback.</summary>
    [Fact]
    public async Task P9T005_Transaction_RollbackAll_NoAgentHasNewVersionActive()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-E", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        await Master.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action      = NetworkFailureAction.Drop,
            MatchCount  = null,
        });

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "RolledBack",
            TimeSpan.FromSeconds(120), Master);

        foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
        {
            var state = await _cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId);
            Assert.True(state is null || state.State != "Active",
                $"{agentId} unexpectedly shows bundle as Active after rollback");
        }
    }

    // ── Conflict detection ─────────────────────────────────────────────────────────────────────

    /// <summary>P9T006: Cooperative bundle + RollbackAll → 400 Bad Request.</summary>
    [Fact]
    public async Task P9T006_Deploy_CooperativeBundle_RollbackAll_Returns400()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.CooperativeAsync(
            _cluster, "Coop-F", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (status, _) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        Assert.Equal(400, status);
    }

    /// <summary>P9T007: Cooperative + OperatorIntervention is accepted (202), transaction created.</summary>
    [Fact]
    public async Task P9T007_Deploy_CooperativeBundle_OperatorIntervention_Accepted()
    {
        _cluster = await TestCluster.StartAsync(SingleAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.CooperativeAsync(
            _cluster, "Coop-G", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (status, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "OperatorIntervention"));

        Assert.Equal(202, status);
        Assert.NotNull(deploy?.TransactionId);

        // Cancel so it doesn't block dispose
        await Master.CancelTransactionAsync(deploy!.TransactionId!);
    }

    /// <summary>P9T008: RequireCoordination:false → no transaction created, 202 returned.</summary>
    [Fact]
    public async Task P9T008_Deploy_RequireCoordinationFalse_NoTransactionCreated()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-H", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (status, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: false));

        Assert.Equal(202, status);
        Assert.Null(deploy?.TransactionId);
    }

    // ── Transaction list/detail endpoints ─────────────────────────────────────────────────────

    /// <summary>P9T009: GET /api/transactions returns list containing the transaction.</summary>
    [Fact]
    public async Task P9T009_GetTransactions_ReturnsListContainingActiveTransaction()
    {
        _cluster = await TestCluster.StartAsync(SingleAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-I", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete", TimeSpan.FromSeconds(60), Master);

        var transactions = await Master.GetTransactionsAsync();
        Assert.Contains(transactions, t => t.TransactionId == deploy.TransactionId);
    }

    /// <summary>P9T010: GET /api/transactions/{id} for unknown id → returns null (404).</summary>
    [Fact]
    public async Task P9T010_GetTransaction_UnknownId_ReturnsNull()
    {
        _cluster = await TestCluster.StartAsync(new TestClusterTopology(), _output);

        var result = await Master.GetTransactionAsync("txn-does-not-exist");
        Assert.Null(result);
    }

    /// <summary>P9T011: GET /api/transactions?state=Complete filters correctly.</summary>
    [Fact]
    public async Task P9T011_GetTransactions_FilterByState_Works()
    {
        _cluster = await TestCluster.StartAsync(SingleAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-J", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete", TimeSpan.FromSeconds(60), Master);

        var completed = await Master.GetTransactionsAsync(state: "Complete");
        Assert.Contains(completed, t => t.TransactionId == deploy.TransactionId);

        var preparing = await Master.GetTransactionsAsync(state: "Preparing");
        Assert.DoesNotContain(preparing, t => t.TransactionId == deploy.TransactionId);
    }

    // ── Group readiness gate ──────────────────────────────────────────────────────────────────

    /// <summary>P9T012: All required bundles Active → readyToStart true.</summary>
    [Fact]
    public async Task P9T012_GroupReadiness_AllRequiredBundlesActive_ReadyToStartTrue()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.RequiredForSessionAsync(
            _cluster, "Req-K", "v1", "session-A");

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete", TimeSpan.FromSeconds(90), Master);

        var readiness = await Master.GetGroupReadinessAsync("session-A");
        Assert.NotNull(readiness);
        Assert.True(readiness!.ReadyToStart);
        Assert.Empty(readiness.MissingBundles);
    }

    /// <summary>P9T013: Poll readiness until ready after deploy completes.</summary>
    [Fact]
    public async Task P9T013_GroupReadiness_PolledUntilReady_EventuallyReady()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.RequiredForSessionAsync(
            _cluster, "Req-L", "v1", "session-A");

        _ = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await Master.WaitForGroupReadyAsync("session-A", TimeSpan.FromSeconds(90));
    }

    /// <summary>P9T014: Bundle registration + active failure injection → readyToStart false, MissingBundles non-empty.</summary>
    [Fact]
    public async Task P9T014_GroupReadiness_BundleNotActive_ReportsAsMissing()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.RequiredForSessionAsync(
            _cluster, "Req-M", "v1", "session-A");

        await Master.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action      = NetworkFailureAction.Drop,
            MatchCount  = null,
        });

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        // Immediately query readiness — bundle is not Active yet
        var readiness = await Master.GetGroupReadinessAsync("session-A");
        Assert.NotNull(readiness);
        Assert.False(readiness!.ReadyToStart);
        Assert.NotEmpty(readiness.MissingBundles);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "RolledBack",
            TimeSpan.FromSeconds(120), Master);
    }

    /// <summary>P9T015: Nonexistent group → readyToStart true, memberCount 0.</summary>
    [Fact]
    public async Task P9T015_GroupReadiness_EmptyGroup_ReadyToStartTrue()
    {
        _cluster = await TestCluster.StartAsync(new TestClusterTopology(), _output);

        var readiness = await Master.GetGroupReadinessAsync("nonexistent-group");
        Assert.NotNull(readiness);
        Assert.True(readiness!.ReadyToStart);
        Assert.Equal(0, readiness.MemberCount);
    }

    /// <summary>P9T016: Non-required bundle not Active does not block readiness.</summary>
    [Fact]
    public async Task P9T016_GroupReadiness_NonRequiredBundle_DoesNotBlockReadiness()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Optional-N", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        await Master.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action      = NetworkFailureAction.Drop,
            MatchCount  = null,
        });

        _ = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal"));

        // No required bundles in group → still ready
        var readiness = await Master.GetGroupReadinessAsync("session-A");
        Assert.NotNull(readiness);
        Assert.True(readiness!.ReadyToStart);
    }

    // ── Master restart ────────────────────────────────────────────────────────────────────────

    /// <summary>P9T017: Restart master mid-Preparing; transaction resumes and completes.</summary>
    [Fact]
    public async Task P9T017_Transaction_MasterRestart_DuringPreparing_ResumesToComplete()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P17", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await _cluster.EventuallyAsync(async () =>
        {
            var txn = await Master.GetTransactionAsync(deploy!.TransactionId!);
            if (txn is null) return false;
            return txn.AgentStates.Values.Any(s =>
                s.Stage is "Staging" or "Ready" or "ReadyToActivate");
        }, timeout: TimeSpan.FromSeconds(60), description: "at least one agent preparing");

        await Master.ForceSnapshotAsync();
        await _cluster.Master.RestartAsync(CancellationToken.None);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete",
            TimeSpan.FromSeconds(120), Master);

        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], bundle.BundleId, TimeSpan.FromSeconds(30));
    }

    /// <summary>P9T018: Restart master mid-Committing; transaction resumes and completes.</summary>
    [Fact]
    public async Task P9T018_Transaction_MasterRestart_DuringCommitting_ResumesToComplete()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P18", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await _cluster.EventuallyAsync(async () =>
        {
            var txn = await Master.GetTransactionAsync(deploy!.TransactionId!);
            return txn?.State == "Committing";
        }, timeout: TimeSpan.FromSeconds(90), description: "transaction in Committing state");

        await Master.ForceSnapshotAsync();
        await _cluster.Master.RestartAsync(CancellationToken.None);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete",
            TimeSpan.FromSeconds(120), Master);
    }

    // ── Operator resolution endpoints ─────────────────────────────────────────────────────────

    /// <summary>P9T019: Cancel during Preparing → transaction Cancelled, no agents activated.</summary>
    [Fact]
    public async Task P9T019_Cancel_DuringPreparing_TransitionsToCancelled()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P19", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        await Master.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action      = NetworkFailureAction.Drop,
            MatchCount  = null,
        });

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await _cluster.EventuallyAsync(async () =>
        {
            var txn = await Master.GetTransactionAsync(deploy!.TransactionId!);
            return txn?.State == "Preparing";
        }, timeout: TimeSpan.FromSeconds(30), description: "transaction in Preparing");

        await Master.CancelTransactionAsync(deploy!.TransactionId!);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy.TransactionId!, "Cancelled",
            TimeSpan.FromSeconds(30), Master);

        foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
        {
            var state = await _cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId);
            Assert.True(state is null || state.State != "Active",
                $"{agentId} unexpectedly Active after cancel");
        }
    }

    /// <summary>P9T020: Cancel unknown transaction id → 404.</summary>
    [Fact]
    public async Task P9T020_Cancel_UnknownTransactionId_Returns404()
    {
        _cluster = await TestCluster.StartAsync(new TestClusterTopology(), _output);

        var r = await Master.CancelTransactionRawAsync("txn-does-not-exist-000");
        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
    }

    /// <summary>P9T021: Cancel already-complete transaction → 409 Conflict.</summary>
    [Fact]
    public async Task P9T021_Cancel_AlreadyComplete_Returns409()
    {
        _cluster = await TestCluster.StartAsync(SingleAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P21", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete",
            TimeSpan.FromSeconds(60), Master);

        var r = await Master.CancelTransactionRawAsync(deploy.TransactionId!);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);
    }

    /// <summary>P9T022: ForceCommit while transaction is in Preparing (not AwaitingOperator) → 409.</summary>
    [Fact]
    public async Task P9T022_ForceCommit_DuringPreparing_Returns409()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P22", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        await Master.InjectNetworkFailureAsync(new NetworkFailureRule
        {
            PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
            Action      = NetworkFailureAction.Drop,
            MatchCount  = null,
        });

        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await _cluster.EventuallyAsync(async () =>
        {
            var txn = await Master.GetTransactionAsync(deploy!.TransactionId!);
            return txn?.State == "Preparing";
        }, timeout: TimeSpan.FromSeconds(30), description: "transaction in Preparing");

        var r = await Master.ForceCommitTransactionRawAsync(deploy!.TransactionId!);
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode);

        await Master.CancelTransactionAsync(deploy.TransactionId!);
    }

    /// <summary>P9T023: Rollback after Complete transaction reverts agents to previous version.</summary>
    [Fact]
    public async Task P9T023_Rollback_AfterComplete_RevertsAgentsToPreviousVersion()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentGroupTopo(), _output);

        var b1 = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P23", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, d1) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), b1.BundleId, b1.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            d1!.TransactionId!, "Complete", TimeSpan.FromSeconds(90), Master);

        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], "Cfg-P23", TimeSpan.FromSeconds(30));

        var b2 = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "Cfg-P23", "v2",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (_, d2) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), b2.BundleId, b2.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "RollbackAll"));

        await TransactionAssertions.WaitForTransactionStateAsync(
            d2!.TransactionId!, "Complete", TimeSpan.FromSeconds(90), Master);

        await _cluster.EventuallyAsync(async () =>
        {
            foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
            {
                var s = await _cluster.AgentClient(agentId).GetBundleStateAsync("Cfg-P23");
                if (s?.State != "Active" || s.Version != "v2") return false;
            }
            return true;
        }, timeout: TimeSpan.FromSeconds(30), description: "all agents on v2");

        // Operator rollback of the v2 transaction
        await Master.RollbackTransactionAsync(d2.TransactionId!);

        await _cluster.EventuallyAsync(async () =>
        {
            foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
            {
                var s = await _cluster.AgentClient(agentId).GetBundleStateAsync("Cfg-P23");
                if (s?.State != "Active" || s.Version != "v1") return false;
            }
            return true;
        }, timeout: TimeSpan.FromSeconds(60), description: "all agents reverted to v1");
    }

    /// <summary>P9T024: Cooperative + OperatorIntervention — safe windows open → transaction completes.</summary>
    [Fact]
    public async Task P9T024_Transaction_Cooperative_SafeWindowsOpen_TransactionCompletes()
    {
        var topo = new TestClusterTopology
        {
            AgentIds = ["SIM-01", "SIM-02", "SIM-03"],
            LogicalNodeAssignments = new() { ["SIM-01"] = [42], ["SIM-02"] = [43], ["SIM-03"] = [44] },
            InitialGroupMemberships = new() { ["SIM-01"] = "session-A", ["SIM-02"] = "session-A", ["SIM-03"] = "session-A" },
            FakeAppDefs = [new FakeAppDef(42), new FakeAppDef(43), new FakeAppDef(44)],
            SnapshotIntervalSeconds = 3,
            StartupTimeout = TimeSpan.FromSeconds(60),
        };

        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.CooperativeAsync(
            _cluster, "Coop-P24", "v1",
            scope: new BundleScopeSpec("Group", "session-A", null, false));

        var (status, deploy) = await Master.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Group", GroupId: "session-A"), "Normal",
            RequireCoordination: true, FailurePolicy: "OperatorIntervention"));

        Assert.Equal(202, status);
        Assert.NotNull(deploy?.TransactionId);

        // Wait for all agents to be ready to activate
        await _cluster.EventuallyAsync(async () =>
        {
            var txn = await Master.GetTransactionAsync(deploy!.TransactionId!);
            if (txn is null || txn.RequiredAgents.Count == 0) return false;
            return txn.AgentStates.Values.All(s => s.Stage is "Ready" or "ReadyToActivate");
        }, timeout: TimeSpan.FromSeconds(60), description: "all agents ReadyToActivate");

        // Open safe windows for all fake apps
        await _cluster.FakeApp(42).SendWindowAsync(bundle.BundleId, true);
        await _cluster.FakeApp(43).SendWindowAsync(bundle.BundleId, true);
        await _cluster.FakeApp(44).SendWindowAsync(bundle.BundleId, true);

        await TransactionAssertions.WaitForTransactionStateAsync(
            deploy!.TransactionId!, "Complete",
            TimeSpan.FromSeconds(90), Master);
    }
}
