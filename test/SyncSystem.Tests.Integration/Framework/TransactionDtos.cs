namespace SyncSystem.Tests.Integration.Framework;

// ── Transaction DTOs matching TransactionEndpoints JSON output ──────────────────────────────────

public sealed record TransactionSummary(
    string TransactionId,
    string BundleId,
    string Version,
    string Scope,
    string State,
    string FailurePolicy,
    IReadOnlyList<string> RequiredAgents,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? CommittedAt,
    DateTimeOffset? CompletedAt
);

public sealed record TransactionDetail(
    string TransactionId,
    string BundleId,
    string Version,
    string Scope,
    string State,
    string FailurePolicy,
    IReadOnlyList<string> RequiredAgents,
    IReadOnlyDictionary<string, AgentTxStateDto> AgentStates,
    IReadOnlyList<string> SubIntentIds,
    IReadOnlyList<string> CommitIntentIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? CommittedAt,
    DateTimeOffset? CompletedAt
);

public sealed record AgentTxStateDto(
    string AgentId,
    string Stage,
    string? PreviousVersion,
    DateTimeOffset UpdatedAt,
    string? Error
);

public sealed record GroupReadinessResult(
    string GroupId,
    bool ReadyToStart,
    int MemberCount,
    int ReadyCount,
    IReadOnlyList<MissingBundleInfo> MissingBundles
);

public sealed record MissingBundleInfo(
    string BundleId,
    string RequiredVersion,
    string AgentId,
    string CurrentState
);
