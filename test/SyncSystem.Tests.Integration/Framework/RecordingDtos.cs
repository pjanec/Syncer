namespace SyncSystem.Tests.Integration.Framework;

// ── DTOs returned by Master recording/session endpoints ────────────────────────────────────────

public sealed record DeclareRecordingResponse(string IntentId, string SessionId, int LogicalNodeId);

public sealed record FinalizeResult(
    string Status,
    DateTimeOffset? FinalizedAt,
    IReadOnlyList<int>? MissingNodes);

public sealed record FinalizeSessionRequest(IReadOnlyList<int>? ExpectedNodes = null);

public sealed record SessionsPageResponse(List<SessionDto> Items, string? NextCursor);

public sealed record SessionDto(
    string SessionId,
    string Status,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    List<UploadIntentDto> UploadIntents);

public sealed record UploadIntentDto(int LogicalNodeId, string IntentId, string State);

public sealed record ReplayResponse(string SessionId, List<DispatchedItem> Dispatched);

public sealed record DispatchedItem(string IntentId, int LogicalNodeId);

// ── DTOs returned by Agent test endpoints ──────────────────────────────────────────────────────

public sealed record RecordingJobDto(
    string SessionId,
    int LogicalNodeId,
    string State,
    string? TempZipPath,
    int NextChunkIndex,
    int FailureCount);

public sealed record ExtractedRecordingDto(
    string SessionId,
    int LogicalNodeId,
    string ExtractPath,
    int ActiveReads,
    DateTimeOffset LastAccessedAt);
