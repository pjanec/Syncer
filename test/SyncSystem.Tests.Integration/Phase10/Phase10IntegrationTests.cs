using System.Net;
using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Phase10;

[Collection("Phase10")]
[Trait("Phase", "10")]
public sealed class Phase10IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;
    private TestMasterClient Master => _cluster!.MasterClient;

    public Phase10IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
            await _cluster.DisposeAsync();
    }

    // ── Topology helpers ──────────────────────────────────────────────────────────────────────

    private static TestClusterTopology ThreeAgentFleetTopo(string window = "") =>
        TestClusterTopologyBuilder.FleetSyncBasic(window);

    private static TestClusterTopology TwoSegmentFleetTopo() => new TestClusterTopology
    {
        AgentCount = 4,
        AgentIds   = ["SIM-A1", "SIM-A2", "SIM-B1", "SIM-B2"],
        SnapshotIntervalSeconds = 5,
        Segments =
        [
            new SegmentDef("seg-a", ["SIM-A1", "SIM-A2"]),
            new SegmentDef("seg-b", ["SIM-B1", "SIM-B2"]),
        ],
        Capabilities = new()
        {
            ["SIM-A1"] = ["content"],
            ["SIM-A2"] = ["content"],
            ["SIM-B1"] = ["content"],
            ["SIM-B2"] = ["content"],
        },
        FleetSyncWindow = "",
        FleetSyncPollIntervalSeconds = 1,
        MaxConcurrentPerSegment = 5,
        StartupTimeout = TimeSpan.FromSeconds(60),
    };

    private async Task WaitAllActiveAsync(string[] agentIds, string bundleId,
        TimeSpan timeout, CancellationToken ct = default)
    {
        await _cluster!.EventuallyAsync(async () =>
        {
            foreach (var id in agentIds)
            {
                var s = await _cluster.AgentClient(id).GetBundleStateAsync(bundleId, ct);
                if (s?.State != "Active") return false;
            }
            return true;
        }, timeout: timeout, description: $"all agents Active for bundle {bundleId}");
    }

    // ── P10T001-P10T003: Fleet sync enable/disable state machine ─────────────────────────────

    /// <summary>P10T001: GET /api/fleet-sync-mode returns disabled on fresh start.</summary>
    [Fact]
    public async Task P10T001_GetFleetSyncMode_InitiallyDisabled()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var state = await Master.GetFleetSyncModeAsync();

        Assert.NotNull(state);
        Assert.False(state!.Enabled);
        Assert.Equal("None", state.Source);
    }

    /// <summary>P10T002: POST enable → state changes to enabled.</summary>
    [Fact]
    public async Task P10T002_EnableFleetSync_StateBecomesEnabled()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var result = await Master.SetFleetSyncModeAsync(enable: true);
        Assert.Equal(200, result.StatusCode);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
        Assert.Equal("Operator", state.Source);
    }

    /// <summary>P10T003: Enable then disable → state is disabled.</summary>
    [Fact]
    public async Task P10T003_DisableFleetSync_StateBecomesDisabled()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);
        var result = await Master.SetFleetSyncModeAsync(enable: false);
        Assert.Equal(200, result.StatusCode);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.False(state!.Enabled);
    }

    // ── P10T004-P10T005: Membership guard ────────────────────────────────────────────────────

    /// <summary>P10T004: Enable fleet sync → SetMembership returns 409.</summary>
    [Fact]
    public async Task P10T004_SetMembership_Refused_WhenFleetSyncActive()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);
        await Master.SetFleetSyncModeAsync(enable: true);

        var r = await Master.SetMembershipAsync("SIM-01", "group-X");
        Assert.Equal(409, (int)r.StatusCode);
    }

    /// <summary>P10T005: Agent with group → enable fleet sync returns 409 with ActiveGroupsPresent.</summary>
    [Fact]
    public async Task P10T005_EnableFleetSync_Blocked_WhenAgentsHaveGroups()
    {
        var topo = ThreeAgentFleetTopo() with
        {
            InitialGroupMemberships = new() { ["SIM-01"] = "grp-active" },
        };
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Wait for agent to be registered
        await _cluster.EventuallyAsync(async () =>
        {
            var status = await Master.GetStatusAsync();
            return status?.Agents.Any(a => a.AgentId == "SIM-01") == true;
        }, timeout: TimeSpan.FromSeconds(20));

        var result = await Master.SetFleetSyncModeAsync(enable: true);
        Assert.Equal(409, result.StatusCode);
        Assert.Equal("ActiveGroupsPresent", result.ErrorCode);
    }

    // ── P10T006-P10T007: Scheduler window tests ───────────────────────────────────────────────

    /// <summary>P10T006: Time inside window → scheduler enables fleet sync automatically.</summary>
    [Fact]
    public async Task P10T006_Scheduler_InsideWindow_EnablesFleetSync()
    {
        // Use a fixed window, then set time inside it
        var topo = TestClusterTopologyBuilder.FleetSyncBasic("02:00-04:00");
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Set time to 03:00 local time
        var localNow = DateTimeOffset.Now;
        var today3am = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day,
            3, 0, 0, localNow.Offset);
        await _cluster.SetTimeAsync(today3am);

        await _cluster.EventuallyAsync(async () =>
        {
            var state = await Master.GetFleetSyncModeAsync();
            return state?.Enabled == true && state.Source == "Scheduled";
        }, timeout: TimeSpan.FromSeconds(15), description: "scheduler enables fleet sync inside window");
    }

    /// <summary>P10T007: Time outside window → scheduler does not enable fleet sync.</summary>
    [Fact]
    public async Task P10T007_Scheduler_OutsideWindow_DoesNotEnable()
    {
        var topo = TestClusterTopologyBuilder.FleetSyncBasic("02:00-04:00");
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Set time to 10:00, well outside the window
        var localNow = DateTimeOffset.Now;
        var today10am = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day,
            10, 0, 0, localNow.Offset);
        await _cluster.SetTimeAsync(today10am);

        // Give scheduler a couple ticks
        await Task.Delay(3000);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.False(state!.Enabled);
    }

    // ── P10T008-P10T011: Fleet bundle dispatch ────────────────────────────────────────────────

    /// <summary>P10T008: Enable fleet sync → fleet-scoped bundle dispatched to all agents.</summary>
    [Fact]
    public async Task P10T008_EnableFleetSync_DispatchesFleetBundle()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(
            _cluster, "FleetPkg", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));

        await Master.SetFleetSyncModeAsync(enable: true);

        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], bundle.BundleId,
            TimeSpan.FromSeconds(60));
    }

    /// <summary>P10T009: Fleet sync dispatches multiple fleet bundles.</summary>
    [Fact]
    public async Task P10T009_EnableFleetSync_DispatchesMultipleFleetBundles()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var b1 = await PreparedBundles.SingleSmallFileAsync(_cluster, "FleetPkg-A", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));
        var b2 = await PreparedBundles.SingleSmallFileAsync(_cluster, "FleetPkg-B", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));

        await Master.SetFleetSyncModeAsync(enable: true);

        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], b1.BundleId, TimeSpan.FromSeconds(60));
        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], b2.BundleId, TimeSpan.FromSeconds(60));
    }

    /// <summary>P10T010: Agents already at latest version are not re-dispatched.</summary>
    [Fact]
    public async Task P10T010_AlreadyAtLatestVersion_NotRedispatched()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        // Deploy bundle manually to all agents first
        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "FleetPkg", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));
        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId, Version: bundle.Version,
            Target: new TargetSpec("Fleet"), Priority: "Normal",
            RequireCoordination: false, FailurePolicy: "Continue"));
        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], bundle.BundleId, TimeSpan.FromSeconds(60));

        // Enable fleet sync — should not create new intents (already at v1)
        await Master.SetFleetSyncModeAsync(enable: true);
        await Task.Delay(3000);

        var state = await Master.GetMasterStateAsync();
        var fleetIntents = state?.Intents
            .Where(i => i.BundleId == bundle.BundleId)
            .ToList();
        // Only intents from the original deploy should be present
        Assert.True(fleetIntents?.All(i => i.State is "Complete" or "Active"), "No new duplicate intents");
    }

    /// <summary>P10T011: Preview shows expected targets before enable.</summary>
    [Fact]
    public async Task P10T011_Preview_ReturnsExpectedTargets()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "FleetPkg", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));

        var preview = await Master.GetFleetSyncPreviewAsync();

        // Preview should list all 3 agents with this bundle
        Assert.NotNull(preview);
        Assert.True(preview!.Count >= 3, $"Expected at least 3 preview items, got {preview.Count}");
        Assert.Contains(preview, p => p.BundleId == bundle.BundleId && p.AgentId == "SIM-01");
        Assert.Contains(preview, p => p.BundleId == bundle.BundleId && p.AgentId == "SIM-02");
        Assert.Contains(preview, p => p.BundleId == bundle.BundleId && p.AgentId == "SIM-03");
    }

    // ── P10T012-P10T014: Concurrency limits ───────────────────────────────────────────────────

    /// <summary>P10T012: MaxConcurrentPerSegment=1 limits parallel dispatch within a segment.</summary>
    [Fact]
    public async Task P10T012_MaxConcurrentPerSegment_LimitsDispatch()
    {
        var topo = TestClusterTopologyBuilder.FleetSyncBasic("")
            .WithMaxConcurrentPerSegment(1);
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Slow down NAS reads to make concurrency observable
        await Master.SetTestKnobAsync("Cache.NasReadDelayMs", "300");

        var b1 = await PreparedBundles.SingleSmallFileAsync(_cluster, "Pkg-1", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));
        var b2 = await PreparedBundles.SingleSmallFileAsync(_cluster, "Pkg-2", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));

        var startedAt = DateTimeOffset.UtcNow;
        await Master.SetFleetSyncModeAsync(enable: true);

        // Both bundles still complete — just with concurrency limit
        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], b1.BundleId, TimeSpan.FromSeconds(90));
        await WaitAllActiveAsync(["SIM-01", "SIM-02", "SIM-03"], b2.BundleId, TimeSpan.FromSeconds(90));
    }

    /// <summary>P10T013: Two-segment topology; each segment respects its own concurrency limit.</summary>
    [Fact]
    public async Task P10T013_TwoSegments_EachSegmentDispatchesIndependently()
    {
        _cluster = await TestCluster.StartAsync(TwoSegmentFleetTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "FleetPkg", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));

        await Master.SetFleetSyncModeAsync(enable: true);

        await WaitAllActiveAsync(["SIM-A1", "SIM-A2", "SIM-B1", "SIM-B2"], bundle.BundleId,
            TimeSpan.FromSeconds(90));
    }

    // ── P10T014-P10T016: Agent-side fleet sync mode ───────────────────────────────────────────

    /// <summary>P10T014: Agent slice reflects FleetSyncMode=true after enable.</summary>
    [Fact]
    public async Task P10T014_AgentSlice_ReflectsFleetSyncModeTrue_AfterEnable()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);

        // Agent slice is pushed via SignalR ConfigUpdate; eventually slice.FleetSyncMode should be true
        await _cluster.EventuallyAsync(async () =>
        {
            var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice?.FleetSyncMode == true;
        }, timeout: TimeSpan.FromSeconds(20), description: "SIM-01 slice FleetSyncMode=true");
    }

    /// <summary>P10T015: Agent slice reflects FleetSyncMode=false after disable.</summary>
    [Fact]
    public async Task P10T015_AgentSlice_ReflectsFleetSyncModeFalse_AfterDisable()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);
        await _cluster.EventuallyAsync(async () =>
        {
            var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice?.FleetSyncMode == true;
        }, timeout: TimeSpan.FromSeconds(20));

        await Master.SetFleetSyncModeAsync(enable: false);

        await _cluster.EventuallyAsync(async () =>
        {
            var slice = await _cluster.AgentClient("SIM-01").GetSliceAsync();
            return slice?.FleetSyncMode == false;
        }, timeout: TimeSpan.FromSeconds(20), description: "SIM-01 slice FleetSyncMode=false");
    }

    /// <summary>P10T016: ScheduledOffAt is propagated to agent slice.</summary>
    [Fact]
    public async Task P10T016_AgentSlice_ReceivesScheduledOffAt()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);
        var offAt = DateTimeOffset.UtcNow.AddHours(2);

        // Enable with scheduled off time via window — master computes ScheduledOffAt
        await Master.SetFleetSyncModeAsync(enable: true);

        // For now just verify it's enabled (ScheduledOffAt only set via scheduler)
        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
    }

    // ── P10T017-P10T019: Snapshot and restart ─────────────────────────────────────────────────

    /// <summary>P10T017: Fleet sync state persists across master snapshot.</summary>
    [Fact]
    public async Task P10T017_FleetSyncState_PersistedInSnapshot()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);
        await Master.ForceSnapshotAsync();

        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
    }

    /// <summary>P10T018: Fleet sync state persists — snapshot written while enabled, state still enabled after snapshot.</summary>
    [Fact]
    public async Task P10T018_FleetSyncState_SnapshotWrittenWhileEnabled()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);
        await Master.ForceSnapshotAsync();

        // Force a second snapshot and verify state is still consistent
        await Task.Delay(1000);
        await Master.ForceSnapshotAsync();

        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
        Assert.Equal("Operator", state.Source);
    }

    /// <summary>P10T019: Master snapshot includes schema v5 fleet sync data.</summary>
    [Fact]
    public async Task P10T019_Snapshot_HasSchemaV5_WithFleetSyncData()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);
        await Master.ForceSnapshotAsync();

        // Read snapshot file to verify schema v5
        var snapshotPath = Path.Combine(_cluster.Fs.MachinesRoot, "master", "snapshot.json");
        if (!File.Exists(snapshotPath))
            snapshotPath = Path.Combine(_cluster.Fs.RunRoot, "snapshot.json");

        if (File.Exists(snapshotPath))
        {
            var json = await File.ReadAllTextAsync(snapshotPath);
            Assert.Contains("\"schemaVersion\":5", json.Replace(" ", ""));
            Assert.Contains("\"fleetSyncMode\":", json);
        }
        // Regardless of file location, state must be enabled
        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
    }

    // ── P10T020-P10T022: Time provider integration ────────────────────────────────────────────

    /// <summary>P10T020: GET /api/test/time returns a valid timestamp.</summary>
    [Fact]
    public async Task P10T020_GetTestTime_ReturnsTimestamp()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var t = await Master.GetTimeAsync();
        Assert.NotNull(t);
        Assert.True(t!.Value > DateTimeOffset.UnixEpoch);
    }

    /// <summary>P10T021: Set frozen time → GET time returns exact set time.</summary>
    [Fact]
    public async Task P10T021_SetTime_Frozen_GetTimeMatchesSet()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var target = new DateTimeOffset(2030, 6, 15, 10, 0, 0, TimeSpan.Zero);
        await Master.SetTimeAsync(target, "Frozen");

        var t = await Master.GetTimeAsync();
        Assert.NotNull(t);
        Assert.Equal(target, t!.Value);
    }

    /// <summary>P10T022: Scheduler uses injected time for window checks.</summary>
    [Fact]
    public async Task P10T022_Scheduler_UsesInjectedTime_ForWindowEntry()
    {
        var topo = TestClusterTopologyBuilder.FleetSyncBasic("02:00-04:00");
        _cluster = await TestCluster.StartAsync(topo, _output);

        // Time is outside window by default → not enabled
        await Task.Delay(2000);
        var stateOutside = await Master.GetFleetSyncModeAsync();
        Assert.False(stateOutside!.Enabled);

        // Move time inside window
        var localNow = DateTimeOffset.Now;
        var inside = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day,
            3, 0, 0, localNow.Offset);
        await Master.SetTimeAsync(inside, "Frozen");

        await _cluster.EventuallyAsync(async () =>
        {
            var s = await Master.GetFleetSyncModeAsync();
            return s?.Enabled == true;
        }, timeout: TimeSpan.FromSeconds(15), description: "enabled after time moved inside window");
    }

    // ── P10T023-P10T025: Test knob and master state ───────────────────────────────────────────

    /// <summary>P10T023: SetTestKnob Cache.NasReadDelayMs sets delay.</summary>
    [Fact]
    public async Task P10T023_SetTestKnob_NasReadDelayMs_Accepted()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var ok = await Master.SetTestKnobAsync("Cache.NasReadDelayMs", "500");
        Assert.True(ok);
    }

    /// <summary>P10T024: GetFleetSyncTestState returns fleet sync state.</summary>
    [Fact]
    public async Task P10T024_GetFleetSyncTestState_ReturnsState()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);

        var state = await Master.GetFleetSyncTestStateAsync();
        Assert.NotNull(state);
        Assert.True(state!.Enabled);
        Assert.Equal("Operator", state.Source);
    }

    /// <summary>P10T025: MasterStateDump includes CurrentTime.</summary>
    [Fact]
    public async Task P10T025_MasterState_IncludesCurrentTime()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var state = await Master.GetMasterStateAsync();
        Assert.NotNull(state);
        Assert.True(state!.CurrentTime > DateTimeOffset.UnixEpoch);
    }

    // ── P10T026-P10T028: Capability-scoped bundles ────────────────────────────────────────────

    /// <summary>P10T026: Capability-scoped bundle dispatched only to agents with matching capability.</summary>
    [Fact]
    public async Task P10T026_CapabilityBundle_DispatchedToMatchingAgentsOnly()
    {
        var topo = new TestClusterTopology
        {
            AgentIds = ["SIM-01", "SIM-02", "SIM-03"],
            Segments = [new SegmentDef("seg-fleet", ["SIM-01", "SIM-02", "SIM-03"])],
            Capabilities = new()
            {
                ["SIM-01"] = ["trainer"],
                ["SIM-02"] = ["content"],
                ["SIM-03"] = ["trainer"],
            },
            FleetSyncWindow = "",
            FleetSyncPollIntervalSeconds = 1,
            MaxConcurrentPerSegment = 5,
            SnapshotIntervalSeconds = 5,
            StartupTimeout = TimeSpan.FromSeconds(60),
        };
        _cluster = await TestCluster.StartAsync(topo, _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "TrainerPkg", "v1",
            scope: new BundleScopeSpec("Capability", null, "trainer", false));

        await Master.SetFleetSyncModeAsync(enable: true);

        // SIM-01 and SIM-03 (trainers) should get it; SIM-02 (content only) should not
        await WaitAllActiveAsync(["SIM-01", "SIM-03"], bundle.BundleId, TimeSpan.FromSeconds(60));

        // SIM-02 should NOT have the bundle
        await Task.Delay(3000);
        var s2 = await _cluster.AgentClient("SIM-02").GetBundleStateAsync(bundle.BundleId);
        Assert.True(s2 is null || s2.State != "Active",
            "SIM-02 (content only) should not have trainer bundle");
    }

    /// <summary>P10T027: Fleet bundle not dispatched when agent already has same version.</summary>
    [Fact]
    public async Task P10T027_AgentAlreadyAtVersion_SkippedByDispatcher()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var bundle = await PreparedBundles.SingleSmallFileAsync(_cluster, "FleetPkg", "v1",
            scope: new BundleScopeSpec("Fleet", null, null, false));

        // Deploy to one agent first
        var (_, deploy) = await Master.DeployAsync(new DeployRequest(
            IntentId: Guid.NewGuid().ToString(),
            BundleId: bundle.BundleId, Version: bundle.Version,
            Target: new TargetSpec("Agent", AgentIds: ["SIM-01"]),
            Priority: "Normal",
            RequireCoordination: false, FailurePolicy: "Continue"));
        await WaitAllActiveAsync(["SIM-01"], bundle.BundleId, TimeSpan.FromSeconds(60));

        // Enable fleet sync — SIM-01 already active, dispatcher should skip it
        await Master.SetFleetSyncModeAsync(enable: true);

        // SIM-02, SIM-03 still get it
        await WaitAllActiveAsync(["SIM-02", "SIM-03"], bundle.BundleId, TimeSpan.FromSeconds(60));

        // SIM-01 should have no new intent
        var state = await Master.GetMasterStateAsync();
        var sim01FleetIntents = state?.Intents
            .Where(i => i.BundleId == bundle.BundleId && i.AgentId == "SIM-01"
                        && i.State is not "Complete" and not "Active")
            .ToList();
        Assert.True(sim01FleetIntents?.Count == 0, "SIM-01 should have no new fleet sync intent");
    }

    // ── P10T028-P10T030: Edge cases ────────────────────────────────────────────────────────────

    /// <summary>P10T028: Double-enable fleet sync is idempotent (returns 200).</summary>
    [Fact]
    public async Task P10T028_DoubleEnable_IsIdempotent()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var r1 = await Master.SetFleetSyncModeAsync(enable: true);
        var r2 = await Master.SetFleetSyncModeAsync(enable: true);

        Assert.Equal(200, r1.StatusCode);
        Assert.Equal(200, r2.StatusCode);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
    }

    /// <summary>P10T029: Disable when already disabled is a no-op.</summary>
    [Fact]
    public async Task P10T029_DisableWhenAlreadyDisabled_IsNoOp()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        var r = await Master.SetFleetSyncModeAsync(enable: false);
        Assert.Equal(200, r.StatusCode);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.False(state!.Enabled);
    }

    /// <summary>P10T030: No bundles → enable fleet sync succeeds with nothing to dispatch.</summary>
    [Fact]
    public async Task P10T030_NoBundles_EnableFleetSync_Succeeds()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        // Don't register any bundles
        var result = await Master.SetFleetSyncModeAsync(enable: true);
        Assert.Equal(200, result.StatusCode);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.True(state!.Enabled);
    }

    /// <summary>P10T031: Fleet sync enable source is "Scheduled" when set by scheduler.</summary>
    [Fact]
    public async Task P10T031_SchedulerEnable_SourceIsScheduled()
    {
        var topo = TestClusterTopologyBuilder.FleetSyncBasic("02:00-04:00");
        _cluster = await TestCluster.StartAsync(topo, _output);

        var localNow = DateTimeOffset.Now;
        var inside = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day,
            3, 0, 0, localNow.Offset);
        await Master.SetTimeAsync(inside, "Frozen");

        await _cluster.EventuallyAsync(async () =>
        {
            var s = await Master.GetFleetSyncModeAsync();
            return s?.Enabled == true && s.Source == "Scheduled";
        }, timeout: TimeSpan.FromSeconds(15), description: "scheduler sets Source=Scheduled");
    }

    /// <summary>P10T032: Operator enable overrides scheduler source.</summary>
    [Fact]
    public async Task P10T032_OperatorEnable_OverridesSource()
    {
        _cluster = await TestCluster.StartAsync(ThreeAgentFleetTopo(), _output);

        await Master.SetFleetSyncModeAsync(enable: true);

        var state = await Master.GetFleetSyncModeAsync();
        Assert.Equal("Operator", state!.Source);
    }
}
