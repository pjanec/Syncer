namespace SyncSystem.Master.Models;

// ── Enums ────────────────────────────────────────────────────────────────────

public enum GcScope
{
    All,
    NasOnly,
    MasterCacheOnly,
    NodeLocalOnly,
}

// ── GC Plan ──────────────────────────────────────────────────────────────────

/// <summary>A dry-run GC plan. Used for preview and to anchor a subsequent run.</summary>
public sealed class GcPlan
{
    public string PlanId { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset CreatedAt { get; set; }
    public GcScope Scope { get; set; } = GcScope.All;

    // Sub-plans per tier
    public NasGcPlan Nas { get; set; } = new();
    public MasterCacheGcPlan MasterCache { get; set; } = new();
    public List<AgentGcPlan> Agents { get; set; } = new();

    // Summary
    public int TotalEvictions => Nas.Evictions.Count + MasterCache.Evictions.Count
                                 + Agents.Sum(a => a.VersionEvictions.Count);
    public long TotalBytesReclaimed { get; set; }

    // Staleness guard (plans expire after this)
    public DateTimeOffset ExpiresAt { get; set; }
}

// ── NAS sub-plan ─────────────────────────────────────────────────────────────

public sealed class NasGcPlan
{
    public List<NasVersionEvict> Evictions { get; set; } = new();
    public List<NasOrphanEvict> OrphanEvictions { get; set; } = new();
    public long TotalBytesReclaimed { get; set; }
}

public sealed class NasVersionEvict
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Reason { get; set; } = "";  // "excess_versions" | "stale" | "orphan"
}

public sealed class NasOrphanEvict
{
    public string Path { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Reason { get; set; } = "";
}

// ── Master cache sub-plan ────────────────────────────────────────────────────

public sealed class MasterCacheGcPlan
{
    public List<MasterCacheEvict> Evictions { get; set; } = new();
    public List<MasterCacheEvict> Skipped { get; set; } = new();   // protected by ActiveReads
    public long TotalBytesReclaimed { get; set; }
}

public sealed class MasterCacheEvict
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public long SizeBytes { get; set; }
    public string Reason { get; set; } = "";  // "lru" | "oversized"
    public bool HasActiveReads { get; set; }
}

// ── Agent sub-plan ───────────────────────────────────────────────────────────

public sealed class AgentGcPlan
{
    public string AgentId { get; set; } = "";
    public List<AgentVersionEvict> VersionEvictions { get; set; } = new();
}

public sealed class AgentVersionEvict
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Reason { get; set; } = "";  // "excess_versions" | "stale"
}

// ── GC Run / Result ──────────────────────────────────────────────────────────

/// <summary>A running or completed GC execution.</summary>
public sealed class GcRun
{
    public string RunId { get; set; } = Guid.NewGuid().ToString("N");
    public string? PlanId { get; set; }
    public GcScope Scope { get; set; } = GcScope.All;
    public GcRunState State { get; set; } = GcRunState.Running;
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Error { get; set; }
    public bool IsScheduled { get; set; }

    // Counters
    public int NasVersionsEvicted { get; set; }
    public int MasterCacheEntriesEvicted { get; set; }
    public int AgentCommandsIssued { get; set; }
    public int StagingOrphansRemoved { get; set; }
    public long TotalBytesReclaimed { get; set; }
}

public enum GcRunState
{
    Running,
    Complete,
    Failed,
    ConflictDeferred,
}
