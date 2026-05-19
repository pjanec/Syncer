namespace SyncSystem.Tests.Integration.Framework;

/// <summary>Defines the topology for an integration test cluster.</summary>
public sealed record TestClusterTopology
{
    public int AgentCount { get; init; } = 1;
    public string[] AgentIds { get; init; } = ["SIM-01"];
    public int SnapshotIntervalSeconds { get; init; } = 5;
    public TimeSpan StartupTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public bool PreserveArtifacts { get; init; } = false;

    // Phase 3 topology metadata (optional — if set, a site-config.json is generated)
    public SegmentDef[] Segments { get; init; } = [];
    public Dictionary<string, int[]> LogicalNodeAssignments { get; init; } = new();
    public Dictionary<string, string[]> Capabilities { get; init; } = new();
    public Dictionary<string, string> InitialGroupMemberships { get; init; } = new();

    // Phase 4: master config overrides applied as env vars during test startup
    public Dictionary<string, string>? MasterConfigOverrides { get; init; }

    // Phase 8: per-agent config overrides applied as env vars during test startup
    public Dictionary<string, string>? AgentConfigOverrides { get; init; }

    public TestClusterTopology WithMasterConfig(Action<Dictionary<string, string>> configure)
    {
        var overrides = MasterConfigOverrides is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(MasterConfigOverrides, StringComparer.OrdinalIgnoreCase);
        configure(overrides);
        return this with { MasterConfigOverrides = overrides };
    }
    // Phase 5: relay definitions and relay config overrides
    public RelayDef[] RelayDefs { get; init; } = [];
    /// <summary>Per-relay config overrides keyed by AgentId. Used to set UpstreamReadDelayMs etc.</summary>
    public Dictionary<string, Dictionary<string, string>> RelayConfigOverrides { get; init; } = new();

    // Phase 6: FakeApp definitions (cooperative safe-window apps)
    public FakeAppDef[] FakeAppDefs { get; init; } = [];

    // Phase 10: fleet sync config
    public string FleetSyncWindow { get; init; } = "";
    public int FleetSyncPollIntervalSeconds { get; init; } = 1;
    public int MaxConcurrentPerSegment { get; init; } = 5;
    public bool WarmRelaysBeforeDispatch { get; init; } = true;

    // Phase 11: GC config
    public bool GcEnabled { get; init; } = false;
    public int GcPollIntervalSeconds { get; init; } = 1;
    public string GcScheduledTime { get; init; } = "";
    public string GcScheduleScope { get; init; } = "All";
    public int NasKeepLastN { get; init; } = 5;
    public int NasExtraForRequiredForSession { get; init; } = 1;
    public int NodeLocalKeepLastN { get; init; } = 2;
    public double MasterCacheMaxGB { get; init; } = 200;
    public int MasterCacheWatermarkPercent { get; init; } = 90;
    public int MasterCacheMinAgeMinutes { get; init; } = 5;
    public int TrashRetentionHours { get; init; } = 168;
    public int StagingOrphanHours { get; init; } = 48;
    public bool GcDeferOnFleetSync { get; init; } = true;
}

public sealed record SegmentDef(string SegmentId, string[] AgentIds, string? RelayAgentId = null);

/// <summary>Describes a relay agent that serves a specific segment.</summary>
public sealed record RelayDef(string AgentId, string SegmentId);

/// <summary>Describes a FakeApp process for cooperative safe-window integration tests.</summary>
public sealed record FakeAppDef(int LogicalNodeId);
