namespace SyncSystem.Tests.Integration.Framework;

// ── Cache state types returned by GET /api/test/state/cache ──────────────────

public sealed class CacheStateDump
{
    public string           CacheRoot      { get; init; } = "";
    public long             DiskFreeGb     { get; init; }
    public long             DiskTotalGb    { get; init; }
    public long             TotalSizeBytes { get; init; }
    public List<CacheEntryDump> Entries    { get; init; } = [];
}

// ── Relay status dump (returned by GET /api/relays/status) ───────────────────

public sealed class RelayStatusDump
{
    public List<RelayAgentStatus> Relays { get; init; } = [];
}

public sealed class RelayAgentStatus
{
    public string              AgentId        { get; init; } = "";
    public string              SegmentId      { get; init; } = "";
    public string              PresenceState  { get; init; } = "";
    public string              DataPlaneUrl   { get; init; } = "";
    public List<CacheEntryDump> CacheEntries  { get; init; } = [];
    public long                TotalSizeBytes { get; init; }
    public DateTimeOffset?     LastPolledAt   { get; init; }
    public string?             LastError      { get; init; }
}

public sealed class CacheEntryDump
{
    public string          BundleId          { get; init; } = "";
    public string          Version           { get; init; } = "";
    public string          State             { get; init; } = "";
    public long            SizeBytes         { get; init; }
    /// <summary>Phase 5+: number of upstream (NAS or relay) reads.</summary>
    public int             UpstreamReadCount { get; init; }
    /// <summary>Phase 5+: "Nas", "Master", etc.</summary>
    public string          UpstreamKind      { get; init; } = "";
    /// <summary>Legacy alias kept for Phase 4 backward compat.</summary>
    public int             NasReadCount  => UpstreamReadCount;
    public int             ActiveReads   { get; init; }
    public DateTimeOffset? FilledFromNas { get; init; }
    public DateTimeOffset? LastAccessed  { get; init; }
}

// ── Network failure injection types (test-framework side) ─────────────────────

public enum NetworkFailureAction
{
    Drop,
    DropAfterBytes,
    Delay,
    ReturnStatus,
}

public sealed record NetworkFailureRule
{
    public Guid                  RuleId              { get; init; } = Guid.NewGuid();
    public string                PathPattern         { get; init; } = "";
    public NetworkFailureAction  Action              { get; init; }
    public long?                 AfterBytes          { get; init; }
    public int?                  DelayMs             { get; init; }
    public int?                  Status              { get; init; }
    public int?                  MatchCount          { get; init; }
    public string?               RangeHeaderPattern  { get; init; }
}
