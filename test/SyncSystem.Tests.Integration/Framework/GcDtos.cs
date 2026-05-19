namespace SyncSystem.Tests.Integration.Framework;

// ── GC API response DTOs (deserialized from anonymous shapes in GcEndpoints) ─────────────────

public sealed record GcStatusDto(
    bool IsRunning,
    string? CurrentRunId);

public sealed record GcRunDto(
    string RunId,
    string? PlanId,
    string Scope,
    string State,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string? Error,
    bool IsScheduled,
    int NasVersionsEvicted,
    int MasterCacheEntriesEvicted,
    int AgentCommandsIssued,
    int StagingOrphansRemoved,
    long TotalBytesReclaimed);

public sealed record GcHistoryDto(IReadOnlyList<GcRunDto> Items);

public sealed record GcPlanDto(
    string PlanId,
    string Scope,
    DateTimeOffset CreatedAt,
    GcNasPlanDto Nas,
    GcMasterCachePlanDto MasterCache,
    IReadOnlyList<GcAgentPlanDto> Agents,
    int TotalEvictions,
    long TotalBytesReclaimed);

public sealed record GcNasPlanDto(
    IReadOnlyList<GcNasVersionEvictDto> Evictions,
    IReadOnlyList<GcNasOrphanEvictDto> OrphanEvictions,
    long TotalBytesReclaimed);

public sealed record GcNasVersionEvictDto(
    string BundleId,
    string Version,
    long SizeBytes,
    string Reason);

public sealed record GcNasOrphanEvictDto(
    string Path,
    long SizeBytes,
    string Reason);

public sealed record GcMasterCachePlanDto(
    IReadOnlyList<GcMasterCacheEvictDto> Evictions,
    IReadOnlyList<GcMasterCacheEvictDto> Skipped,
    long TotalBytesReclaimed);

public sealed record GcMasterCacheEvictDto(
    string BundleId,
    string Version,
    long SizeBytes,
    string Reason,
    bool HasActiveReads);

public sealed record GcAgentPlanDto(
    string AgentId,
    IReadOnlyList<GcAgentVersionEvictDto> VersionEvictions);

public sealed record GcAgentVersionEvictDto(
    string BundleId,
    string Version,
    string Reason);
