namespace SyncSystem.Tests.Integration.Framework;

public static class TestClusterTopologyBuilder
{
    public static TestClusterTopology Minimal() => new()
    {
        AgentCount = 1,
        AgentIds   = ["SIM-01"],
        SnapshotIntervalSeconds = 5,
    };

    public static TestClusterTopology WithAgents(params string[] agentIds) => new()
    {
        AgentCount = agentIds.Length,
        AgentIds   = agentIds,
        SnapshotIntervalSeconds = 5,
    };

    public static TestClusterTopology FiveAgents() =>
        WithAgents("SIM-01", "SIM-02", "SIM-03", "SIM-04", "SIM-05");

    // Phase 3 builders

    /// <summary>Two agents in segment "master-segment": SIM-01[42,43] caps["sim","trainer"], SIM-02[44,45] caps["sim"].</summary>
    public static TestClusterTopology MultiLogicalNode() => new()
    {
        AgentCount = 2,
        AgentIds   = ["SIM-01", "SIM-02"],
        SnapshotIntervalSeconds = 5,
        Segments = [new SegmentDef("master-segment", ["SIM-01", "SIM-02"])],
        LogicalNodeAssignments = new() { ["SIM-01"] = [42, 43], ["SIM-02"] = [44, 45] },
        Capabilities = new() { ["SIM-01"] = ["sim", "trainer"], ["SIM-02"] = ["sim"] },
    };

    /// <summary>Two segments, two agents each.</summary>
    public static TestClusterTopology TwoSegments() => new()
    {
        AgentCount = 4,
        AgentIds   = ["SIM-01", "SIM-02", "SIM-03", "SIM-04"],
        SnapshotIntervalSeconds = 5,
        Segments =
        [
            new SegmentDef("seg-a", ["SIM-01", "SIM-02"]),
            new SegmentDef("seg-b", ["SIM-03", "SIM-04"]),
        ],
        LogicalNodeAssignments = new()
        {
            ["SIM-01"] = [1],
            ["SIM-02"] = [2],
            ["SIM-03"] = [3],
            ["SIM-04"] = [4],
        },
        Capabilities = new()
        {
            ["SIM-01"] = ["content"],
            ["SIM-02"] = ["content"],
            ["SIM-03"] = ["content"],
            ["SIM-04"] = ["content"],
        },
    };

    /// <summary>Empty topology (no segments or logical nodes defined).</summary>
    public static TestClusterTopology Empty() => new()
    {
        AgentCount = 0,
        AgentIds   = [],
        SnapshotIntervalSeconds = 5,
    };

    /// <summary>N agents with IDs SIM-01..SIM-{n:D2}.</summary>
    public static TestClusterTopology MasterPlusAgents(int n)
    {
        var ids = Enumerable.Range(1, n).Select(i => $"SIM-{i:D2}").ToArray();
        return WithAgents(ids);
    }

    // Phase 5 builders ────────────────────────────────────────────────────────

    /// <summary>
    /// 1 relay (REL-A) + <paramref name="agentCount"/> work-agents (SIM-A1..SIM-AN), all in seg-A.
    /// </summary>
    public static TestClusterTopology OneSegmentWithRelay(int agentCount)
    {
        var workIds = Enumerable.Range(1, agentCount).Select(i => $"SIM-A{i}").ToArray();
        var allIds  = workIds; // relay is managed separately by TestCluster
        return new TestClusterTopology
        {
            AgentCount = workIds.Length,
            AgentIds   = workIds,
            SnapshotIntervalSeconds = 5,
            Segments =
            [
                new SegmentDef("seg-A", workIds, RelayAgentId: "REL-A"),
            ],
            RelayDefs =
            [
                new RelayDef("REL-A", "seg-A"),
            ],
            Capabilities = workIds.ToDictionary(id => id, _ => new[] { "content" }),
        };
    }

    /// <summary>
    /// 2 segments: seg-A (REL-A + agentsA work-agents) and seg-B (REL-B + agentsB work-agents).
    /// </summary>
    public static TestClusterTopology TwoSegmentsWithRelays(int agentsA, int agentsB)
    {
        var idsA = Enumerable.Range(1, agentsA).Select(i => $"SIM-A{i}").ToArray();
        var idsB = Enumerable.Range(1, agentsB).Select(i => $"SIM-B{i}").ToArray();
        var allWork = idsA.Concat(idsB).ToArray();
        return new TestClusterTopology
        {
            AgentCount = allWork.Length,
            AgentIds   = allWork,
            SnapshotIntervalSeconds = 5,
            Segments =
            [
                new SegmentDef("seg-A", idsA, RelayAgentId: "REL-A"),
                new SegmentDef("seg-B", idsB, RelayAgentId: "REL-B"),
            ],
            RelayDefs =
            [
                new RelayDef("REL-A", "seg-A"),
                new RelayDef("REL-B", "seg-B"),
            ],
            Capabilities = allWork.ToDictionary(id => id, _ => new[] { "content" }),
        };
    }

    /// <summary>Set UpstreamReadDelayMs for a specific relay agent (to test coalescing).</summary>
    public static TestClusterTopology WithRelayUpstreamDelayMs(this TestClusterTopology topo,
                                                                string relayAgentId, int delayMs)
    {
        var overrides = new Dictionary<string, Dictionary<string, string>>(topo.RelayConfigOverrides);
        if (!overrides.TryGetValue(relayAgentId, out var relayOv))
        {
            relayOv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            overrides[relayAgentId] = relayOv;
        }
        relayOv["Cache__UpstreamReadDelayMs"] = delayMs.ToString();
        return topo with { RelayConfigOverrides = overrides };
    }

    /// <summary>
    /// Set arbitrary relay env-var overrides via a <see cref="RelayTestConfig"/> builder action.
    /// </summary>
    public static TestClusterTopology WithRelayConfig(this TestClusterTopology topo,
        string relayAgentId, Action<RelayTestConfig> configure)
    {
        var cfg = new RelayTestConfig();
        configure(cfg);
        var overrides = new Dictionary<string, Dictionary<string, string>>(topo.RelayConfigOverrides);
        if (!overrides.TryGetValue(relayAgentId, out var relayOv))
        {
            relayOv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            overrides[relayAgentId] = relayOv;
        }
        foreach (var kv in cfg.ToEnvVars())
            relayOv[kv.Key] = kv.Value;
        return topo with { RelayConfigOverrides = overrides };
    }

    /// <summary>Sets Relay:StatusPollIntervalSeconds in master config overrides.</summary>
    public static TestClusterTopology WithRelayStatusPollInterval(
        this TestClusterTopology topo, int seconds)
        => topo.WithMasterConfig(d => d["Relay__StatusPollIntervalSeconds"] = seconds.ToString());

    // Phase 6 builders ────────────────────────────────────────────────────────

    /// <summary>Adds a FakeApp for the given logical node ID.</summary>
    public static TestClusterTopology WithFakeApp(this TestClusterTopology topo, int logicalNodeId)
        => topo with { FakeAppDefs = [.. topo.FakeAppDefs, new FakeAppDef(logicalNodeId)] };

    /// <summary>
    /// Single agent (SIM-01) with one logical node (1), ready for cooperative safe-window tests.
    /// FakeApp for node 1 is included.
    /// </summary>
    public static TestClusterTopology CooperativeSingleLogicalNode() => new TestClusterTopology
    {
        AgentCount = 1,
        AgentIds   = ["SIM-01"],
        SnapshotIntervalSeconds = 5,
        Segments = [new SegmentDef("seg-coop", ["SIM-01"])],
        LogicalNodeAssignments = new() { ["SIM-01"] = [1] },
        Capabilities = new() { ["SIM-01"] = ["sim"] },
        FakeAppDefs = [new FakeAppDef(1)],
    };

    /// <summary>
    /// Two agents (SIM-01, SIM-02), each with one logical node (1 and 2 respectively),
    /// with FakeApps for both nodes.
    /// </summary>
    public static TestClusterTopology CooperativeMultiLogicalNode() => new TestClusterTopology
    {
        AgentCount = 2,
        AgentIds   = ["SIM-01", "SIM-02"],
        SnapshotIntervalSeconds = 5,
        Segments = [new SegmentDef("seg-coop", ["SIM-01", "SIM-02"])],
        LogicalNodeAssignments = new() { ["SIM-01"] = [1], ["SIM-02"] = [2] },
        Capabilities = new() { ["SIM-01"] = ["sim"], ["SIM-02"] = ["sim"] },
        FakeAppDefs = [new FakeAppDef(1), new FakeAppDef(2)],
    };

    /// <summary>
    /// N segments, each with one relay and M work agents.
    /// Relays: REL-A, REL-B, … Agents: SIM-A1..SIM-An, SIM-B1..SIM-Bn, …
    /// </summary>
    public static TestClusterTopology FullCascade(int segmentCount, int agentsPerSegment)
    {
        var segments = new List<SegmentDef>();
        var relays   = new List<RelayDef>();
        var allWork  = new List<string>();
        var caps     = new Dictionary<string, string[]>();

        for (var s = 0; s < segmentCount; s++)
        {
            var letter  = (char)('A' + s);
            var segId   = $"seg-{letter}";
            var relayId = $"REL-{letter}";
            var workIds = Enumerable.Range(1, agentsPerSegment)
                .Select(i => $"SIM-{letter}{i}")
                .ToArray();

            segments.Add(new SegmentDef(segId, workIds, RelayAgentId: relayId));
            relays.Add(new RelayDef(relayId, segId));
            allWork.AddRange(workIds);
            foreach (var id in workIds) caps[id] = ["content"];
        }

        return new TestClusterTopology
        {
            AgentCount = allWork.Count,
            AgentIds   = allWork.ToArray(),
            SnapshotIntervalSeconds = 5,
            Segments   = segments.ToArray(),
            RelayDefs  = relays.ToArray(),
            Capabilities = caps,
        };
    }

    // Phase 10 builders ───────────────────────────────────────────────────────

    /// <summary>Sets the fleet sync window (e.g. "02:00-03:00").</summary>
    public static TestClusterTopology WithFleetSyncWindow(this TestClusterTopology topo, string window)
        => topo with { FleetSyncWindow = window, FleetSyncPollIntervalSeconds = 1 };

    /// <summary>Sets the maximum concurrent dispatches per segment.</summary>
    public static TestClusterTopology WithMaxConcurrentPerSegment(this TestClusterTopology topo, int max)
        => topo with { MaxConcurrentPerSegment = max };

    /// <summary>Sets the fleet sync scheduler poll interval (seconds, default=1 in tests).</summary>
    public static TestClusterTopology WithFleetSyncPollInterval(this TestClusterTopology topo, int seconds)
        => topo with { FleetSyncPollIntervalSeconds = seconds };

    /// <summary>
    /// 3 agents in 1 segment, fleet bundle registered, fleet sync window configured.
    /// Ready for Phase 10 fleet sync integration tests.
    /// </summary>
    public static TestClusterTopology FleetSyncBasic(string window = "00:00-23:59") => new TestClusterTopology
    {
        AgentCount = 3,
        AgentIds   = ["SIM-01", "SIM-02", "SIM-03"],
        SnapshotIntervalSeconds = 5,
        Segments = [new SegmentDef("seg-fleet", ["SIM-01", "SIM-02", "SIM-03"])],
        Capabilities = new()
        {
            ["SIM-01"] = ["content"],
            ["SIM-02"] = ["content"],
            ["SIM-03"] = ["content"],
        },
        FleetSyncWindow = window,
        FleetSyncPollIntervalSeconds = 1,
        MaxConcurrentPerSegment = 5,
    };

    // Phase 11 builders ───────────────────────────────────────────────────────

    /// <summary>Enables GC with the given keep-last-N retention settings.</summary>
    public static TestClusterTopology WithGcEnabled(this TestClusterTopology topo,
        int nasKeepLastN = 3, int nodeLocalKeepLastN = 2, int trashRetentionHours = 0)
        => topo with
        {
            GcEnabled = true,
            NasKeepLastN = nasKeepLastN,
            NodeLocalKeepLastN = nodeLocalKeepLastN,
            TrashRetentionHours = trashRetentionHours > 0 ? trashRetentionHours : 168,
        };

    /// <summary>Configures a scheduled GC time (HH:mm format) for the given scope.</summary>
    public static TestClusterTopology WithGcSchedule(this TestClusterTopology topo,
        string scheduledTime, string scope = "All")
        => topo with { GcScheduledTime = scheduledTime, GcScheduleScope = scope, GcEnabled = true };

    /// <summary>
    /// Minimal single-agent topology with GC enabled for unit-style GC tests.
    /// keepLastN=2 so 3rd publish triggers eviction.
    /// </summary>
    public static TestClusterTopology GcBasic(int nasKeepLastN = 2) => new TestClusterTopology
    {
        AgentCount = 1,
        AgentIds   = ["SIM-01"],
        SnapshotIntervalSeconds = 5,
        Segments = [new SegmentDef("seg-gc", ["SIM-01"])],
        Capabilities = new() { ["SIM-01"] = ["content"] },
        GcEnabled = true,
        NasKeepLastN = nasKeepLastN,
        NodeLocalKeepLastN = 2,
        TrashRetentionHours = 168,
        GcPollIntervalSeconds = 1,
    };

    /// <summary>GC test topology with multiple agents.</summary>
    public static TestClusterTopology GcMultiAgent(int agentCount = 3, int nasKeepLastN = 2) =>
        new TestClusterTopology
        {
            AgentCount = agentCount,
            AgentIds   = Enumerable.Range(1, agentCount).Select(i => $"SIM-{i:D2}").ToArray(),
            SnapshotIntervalSeconds = 5,
            Segments = [new SegmentDef("seg-gc", Enumerable.Range(1, agentCount).Select(i => $"SIM-{i:D2}").ToArray())],
            Capabilities = Enumerable.Range(1, agentCount)
                .ToDictionary(i => $"SIM-{i:D2}", _ => new[] { "content" }),
            GcEnabled = true,
            NasKeepLastN = nasKeepLastN,
            NodeLocalKeepLastN = 2,
            TrashRetentionHours = 168,
            GcPollIntervalSeconds = 1,
        };
}

// ── Relay test config helper ─────────────────────────────────────────────────

/// <summary>Fluent config builder for relay-specific environment variable overrides.</summary>
public sealed class RelayTestConfig
{
    public double? MaxCacheGb          { get; set; }
    public int?    WatermarkPercent    { get; set; }
    public int?    MinCacheAgeMinutes  { get; set; }
    public bool?   GcEnabled           { get; set; }
    public int?    UpstreamReadDelayMs { get; set; }
    public int?    TrashSweepIntervalSeconds { get; set; }

    public IReadOnlyDictionary<string, string> ToEnvVars()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (MaxCacheGb.HasValue)         d["Cache__MaxCacheGB"]             = MaxCacheGb.Value.ToString("F6", System.Globalization.CultureInfo.InvariantCulture);
        if (WatermarkPercent.HasValue)   d["Cache__WatermarkPercent"]       = WatermarkPercent.Value.ToString();
        if (MinCacheAgeMinutes.HasValue) d["Cache__MinCacheAgeMinutes"]     = MinCacheAgeMinutes.Value.ToString();
        if (GcEnabled.HasValue)          d["Cache__GcEnabled"]              = GcEnabled.Value.ToString();
        if (UpstreamReadDelayMs.HasValue) d["Cache__UpstreamReadDelayMs"]   = UpstreamReadDelayMs.Value.ToString();
        if (TrashSweepIntervalSeconds.HasValue) d["Cache__TrashSweepIntervalSeconds"] = TrashSweepIntervalSeconds.Value.ToString();
        return d;
    }
}
