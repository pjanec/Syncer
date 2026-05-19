using System.Text.Json.Serialization;

namespace SyncSystem.Contracts;

// ── Fleet / Status ─────────────────────────────────────────────────────────────────────────────

public sealed record AgentSummary(
    string AgentId,
    string Presence,
    DateTimeOffset LastSeenAt,
    IReadOnlyList<string> Capabilities,
    IReadOnlyDictionary<string, BundleStateSummary> Bundles,
    IReadOnlyList<int>? LogicalNodeIds = null,
    string? SegmentId = null,
    string? CurrentGroupId = null,
    string? AppliedConfigVersion = null);

public sealed record BundleStateSummary(
    string State,
    string? Version,
    int? ProgressPct);

public sealed record FleetSnapshot(IReadOnlyList<AgentSummary> Agents);

// ── Intents ────────────────────────────────────────────────────────────────────────────────────

public sealed record DeployRequest(
    string IntentId,
    string BundleId,
    string Version,
    TargetSpec Target,
    string Priority = "Normal",
    bool? RequireCoordination = null,        // null = server default (false). Phase 9 tests pass true.
    string? FailurePolicy = null);           // null = "RollbackAll". Valid: "RollbackAll", "OperatorIntervention".

public sealed record TargetSpec(
    string Type,
    string[]? AgentIds = null,
    int[]? LogicalNodeIds = null,
    string? GroupId = null,
    string? CapabilityFilter = null);

public sealed record DeployResponse(
    IReadOnlyList<IntentSummary> Intents,
    string? TransactionId = null,
    string? State = null,
    IReadOnlyList<string>? ResolvedAgents = null,
    DateTimeOffset? CreatedAt = null);

public sealed record IntentSummary(
    string IntentId,
    string AgentId,
    string BundleId,
    string Version,
    string State,
    DateTimeOffset CreatedAt,
    string Kind = "Deploy",
    string? TransactionId = null);           // Phase 9: non-null when part of a transaction

public sealed record IntentDetail(
    string IntentId,
    string AgentId,
    string BundleId,
    string Version,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    IReadOnlyList<HistoryEntry> History);

public sealed record HistoryEntry(DateTimeOffset At, string State, string? Detail = null);

// ── Bundles ────────────────────────────────────────────────────────────────────────────────────

public sealed record BundleSummary(
    string BundleId,
    string DataCategory,
    string ActivationMode,
    int RetentionCount);

public sealed record BundleDefinitionRequest(
    string BundleId,
    string DataCategory,
    string DefaultScope,
    string ActivationMode = "atomic-directory-swap",
    int RetentionCount = 3,
    string StaleAfter = "24:00:00",
    int ChunkSizeBytes = 67108864,
    BundleScopeSpec? ScopeSpec = null,
    bool RequiredForSession = false);

public sealed record PublishedVersionRequest(
    string Version,
    string ManifestPath,
    DateTimeOffset? PublishedAt = null);

public sealed record PublishedVersionSummary(
    string BundleId,
    string Version,
    DateTimeOffset PublishedAt,
    string GroupHash,
    string ManifestPath);

// ── Test-only DTOs ─────────────────────────────────────────────────────────────────────────────

public sealed record MasterStateDump(
    FleetSnapshot Fleet,
    IReadOnlyList<IntentDetail> Intents,
    IReadOnlyList<BundleSummary> Bundles,
    IReadOnlyList<OperatorMessageSummary> Messages,
    DateTimeOffset CurrentTime = default);

public sealed record AgentStateDump(
    string AgentId,
    IReadOnlyList<BundleStateSummary> BundleStates,
    IReadOnlyList<InstalledVersionSummary> InstalledVersions,
    IReadOnlyList<PendingCommandSummary> PendingCommands,
    IReadOnlyList<TransferDetail>? Transfers = null);

public sealed record TransferDetail(
    string  BundleId,
    string  Version,
    string  StagingPath,
    long?   TotalBytes,
    long    BytesDownloaded,
    int     Attempts,
    string? LastError,
    DateTimeOffset? LastErrorAt);

public sealed record InstalledVersionSummary(
    string BundleId,
    string Version,
    DateTimeOffset InstalledAt,
    string GroupHash,
    string LocalPath);

public sealed record PendingCommandSummary(
    string CommandId,
    string Kind,
    string? BundleId,
    string? Version,
    string State,
    DateTimeOffset ReceivedAt);

public sealed record OperatorMessageSummary(
    string MessageId,
    string Severity,
    string Title,
    string Detail,
    DateTimeOffset CreatedAt);

public sealed record DiagnosticBundle(
    [property: System.Text.Json.Serialization.JsonPropertyName("capturedAt")] DateTimeOffset CapturedAt,
    MasterStateDump MasterState,
    IReadOnlyList<AgentStateDump> AgentStates,
    IReadOnlyList<IntentWithTrace> Intents,
    IReadOnlyList<object> Caches,
    object? FleetSyncMode,
    IReadOnlyList<OperatorMessageSummary> RecentWarnings,
    IReadOnlyList<ComponentHealth> ComponentHealth);

public sealed record IntentWithTrace(
    string IntentId,
    string Kind,
    string State,
    double AgeSeconds,
    IReadOnlyList<TraceEntry> Trace);

public sealed record TraceEntry(
    DateTimeOffset At,
    string Kind,
    string? FromState,
    string? ToState,
    string? AgentId,
    string? Detail);

public sealed record ComponentHealth(
    string Component,
    double LastEventAgoSeconds,
    int ErrorCount);

// ── SignalR hub DTOs ───────────────────────────────────────────────────────────────────────────

public sealed record RegisterRequest(
    string AgentId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<InstalledVersionInfo> CurrentVersions,
    IReadOnlyList<RecordingProgress>? ActiveRecordingUploads = null);

// ── Phase 8: Recordings ────────────────────────────────────────────────────────────────────────

public sealed record DeclaredFileMeta(string RelativePath, long Size);

public sealed record RecordingProgress(
    Guid SessionId,
    int LogicalNodeId,
    int NextChunkIndex,
    long TotalBytesSoFar);

public sealed record InstalledVersionInfo(
    string BundleId,
    string Version,
    string GroupHash,
    DateTimeOffset InstalledAt,
    string State);

public sealed record RegisterResponse(
    string AssignedAgentId,
    DateTimeOffset ServerTime,
    IReadOnlyList<Command> ReplayedCommands,
    AgentSlice? Slice = null);

public sealed record Command(
    string CommandId,
    string Action,
    string? BundleId,
    string? Version,
    string? SessionId = null,
    int? LogicalNodeId = null,
    IReadOnlyList<DeclaredFileMeta>? Files = null);

public sealed record SignalSafeWindowMessage(
    string BundleId,
    bool WindowOpen);

public sealed record StatusReport(
    string BundleId,
    string State,
    string? Version,
    int? ProgressPct,
    string? ErrorDetail,
    string? AppliedConfigVersion = null);

public sealed record CommandAck(
    string CommandId,
    string Result,
    string? ErrorDetail,
    object? Payload = null);

// ── Phase 3: Site Config Schema ────────────────────────────────────────────────────────────────

public sealed record SiteConfig
{
    public int SchemaVersion { get; init; } = 1;
    public SiteConfigTopology Topology { get; init; } = new();
    public SiteConfigBundles Bundles { get; init; } = new();
    public Dictionary<string, CategoryDefault> CategoryDefaults { get; init; } = new();
    public SiteConfigOperational Operational { get; init; } = new();
    public Dictionary<string, string> AppSettings { get; init; } = new();
    public DateTimeOffset ConfigVersion { get; init; }
    public string LoadedFrom { get; init; } = "";

    public static SiteConfig Empty { get; } = new();
}

public sealed record SiteConfigTopology
{
    public SiteConfigMaster Master { get; init; } = new();
    public SiteConfigNas Nas { get; init; } = new();
    public List<SiteConfigSegment> Segments { get; init; } = new();
    public List<SiteConfigAgent> Agents { get; init; } = new();
}

public sealed record SiteConfigMaster
{
    public string AgentId { get; init; } = "";
    public string DataPlaneUrl { get; init; } = "";
}

public sealed record SiteConfigNas
{
    public string UncPath { get; init; } = "";
    public string LocalPath { get; init; } = "";
}

public sealed record SiteConfigSegment
{
    public string SegmentId { get; init; } = "";
    public string? RelayAgentId { get; init; }
    public string Description { get; init; } = "";
}

public sealed record SiteConfigAgent
{
    public string AgentId { get; init; } = "";
    public string Hostname { get; init; } = "";
    public string SegmentId { get; init; } = "";
    public List<string> Capabilities { get; init; } = new();
    public bool IsRelay { get; init; }
    public bool IsMaster { get; init; }
    public string? DataPlaneUrl { get; init; }
    public List<int> LogicalNodeIds { get; init; } = new();
}

public sealed record SiteConfigBundles
{
    public List<BundleEnsuredEntry> Ensured { get; init; } = new();
}

public sealed record BundleEnsuredEntry
{
    public string BundleId { get; init; } = "";
    public string DataCategory { get; init; } = "";
    public BundleScopeSpec DefaultScope { get; init; } = new("Fleet", null, null, false);
    public string ActivationMode { get; init; } = "atomic-directory-swap";
    public int RetentionCount { get; init; } = 3;
    public string StaleAfter { get; init; } = "24h";
    public string ChunkSize { get; init; } = "64MB";
}

public sealed record CategoryDefault
{
    public string? ChunkSize { get; init; }
    public string? VerifyMode { get; init; }
    public string? StaleAfter { get; init; }
    public string? CompressionLevel { get; init; }
}

public sealed record SiteConfigOperational
{
    public string FleetSyncWindow { get; init; } = "";
    public int DiskWatermarkPercent { get; init; } = 10;
    public int SessionQueueDepth { get; init; } = 5;
    public AgentRetentionConfig AgentRetention { get; init; } = new();
    // Phase 10: fleet sync scheduler config
    public SiteConfigFleetSync FleetSync { get; init; } = new();
    // Phase 11: GC config
    public SiteConfigGc Gc { get; init; } = new();
}

// Phase 11: GC configuration
public sealed record SiteConfigGc
{
    public bool Enabled { get; init; } = true;
    public SiteConfigGcSchedule Schedule { get; init; } = new();
    public SiteConfigGcRetention Retention { get; init; } = new();
    public int TrashRetentionHours { get; init; } = 168;
    public int StagingOrphanHours { get; init; } = 48;
    public bool DeferOnFleetSync { get; init; } = true;
    public bool DeferOnActiveTransaction { get; init; } = false;
    public int PollIntervalSeconds { get; init; } = 60;
}

public sealed record SiteConfigGcSchedule
{
    public string ScheduledTime { get; init; } = "";
    public string Scope { get; init; } = "All";
}

public sealed record SiteConfigGcRetention
{
    public int NasKeepLastN { get; init; } = 5;
    public int NasExtraForRequiredForSession { get; init; } = 1;
    public int NodeLocalKeepLastN { get; init; } = 2;
    public double MasterCacheMaxGB { get; init; } = 200;
    public int MasterCacheWatermarkPercent { get; init; } = 90;
    public int MasterCacheMinAgeMinutes { get; init; } = 5;
}

// Phase 10: fleet sync scheduler configuration
public sealed record SiteConfigFleetSync
{
    public string Window { get; init; } = "";
    public int PollIntervalSeconds { get; init; } = 60;
    public int MaxConcurrentPerSegment { get; init; } = 5;
    public bool WarmRelaysBeforeDispatch { get; init; } = true;
    public bool StopAtWindowEnd { get; init; } = false;
}

public sealed record AgentRetentionConfig
{
    public BundleRetentionConfig Bundles { get; init; } = new();
    public RecordingRetentionConfig Recordings { get; init; } = new();
}

public sealed record BundleRetentionConfig
{
    public bool KeepActiveAndPrevious { get; init; } = true;
    public int KeepLastN { get; init; } = 2;
}

public sealed record RecordingRetentionConfig
{
    public int KeepLastNSessions { get; init; } = 5;
}

// ── Phase 3: Agent Slice ───────────────────────────────────────────────────────────────────────

public sealed record AgentSlice
{
    public string AgentId { get; init; } = "";
    public string? SegmentId { get; init; }
    public bool IsRelay { get; init; }
    public bool IsMaster { get; init; }
    public List<string> Capabilities { get; init; } = new();
    public List<int> LogicalNodeIds { get; init; } = new();
    public DataSource DataSource { get; init; } = new("Master", "");
    public string? DataPlaneUrl { get; init; }
    public Dictionary<string, CategoryDefault> CategoryDefaults { get; init; } = new();
    public List<EnsuredBundleHint> EnsuredBundles { get; init; } = new();
    public Dictionary<string, string> AppSettings { get; init; } = new();
    public string ConfigVersion { get; init; } = "";
    // Phase 10: fleet sync mode broadcast from master
    public bool FleetSyncMode { get; init; } = false;
    public DateTimeOffset? FleetSyncOffAt { get; init; }

    public static AgentSlice Empty(string agentId = "", string configVersion = "") =>
        new() { AgentId = agentId, ConfigVersion = configVersion };
}

public sealed record DataSource(string Kind, string Url, string? RelayAgentId = null);
public sealed record EnsuredBundleHint(string BundleId, string DataCategory);
public sealed record ConfigUpdateMessage(AgentSlice Slice, string ConfigVersion);
public sealed record BundleScopeSpec(string Type, string? GroupId, string? Capability, bool RequiredForSession);

// ── Phase 3: Membership ────────────────────────────────────────────────────────────────────────

public sealed record SetMembershipRequest(string? AgentId, int? LogicalNodeId, string? GroupId);

public sealed record SetMembershipResponse(
    string AgentId,
    string? PreviousGroupId,
    string? CurrentGroupId,
    IReadOnlyList<string> TriggeredIntents);

public sealed record MembershipQueryResponse(string GroupId, IReadOnlyList<string> Agents);

public sealed record RescanResponse(
    DateTimeOffset RescannedAt,
    int BundlesScanned,
    int VersionsAdded,
    IReadOnlyList<NewVersionInfo> NewVersions);

public sealed record NewVersionInfo(string BundleId, string Version, DateTimeOffset PublishedAt);

public sealed record GroupsResponse(IReadOnlyList<GroupEntry> Groups);

public sealed record GroupEntry(string GroupId, IReadOnlyList<GroupMemberEntry> MemberAgents);

public sealed record GroupMemberEntry(string AgentId, IReadOnlyList<int> LogicalNodeIds);

// ── Phase 10: Fleet Sync Mode ──────────────────────────────────────────────────────────────────

/// <summary>SignalR message broadcast to all agents when fleet sync mode changes.</summary>
public sealed record SetFleetSyncModeMessage(
    bool Enabled,
    DateTimeOffset? ScheduledOffAt);

/// <summary>Source of a fleet sync enable event.</summary>
public enum FleetSyncEnableSource { None, Scheduled, Operator }

/// <summary>Current fleet sync mode state (returned by IFleetSyncModeService and endpoints).</summary>
public sealed record FleetSyncState(
    bool Enabled,
    DateTimeOffset? EnabledAt,
    DateTimeOffset? ScheduledOffAt,
    FleetSyncEnableSource Source);

