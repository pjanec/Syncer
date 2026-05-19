namespace SyncSystem.Master.Models;

public sealed class Intent
{
    public string IntentId { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string State { get; set; } = "Pending";
    public string? StageCommandId { get; set; }
    public string? ActivateCommandId { get; set; }
    public string? VerifyCommandId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<HistoryEntry> History { get; set; } = new();
    // Phase 3 traceability
    public string? TargetType { get; set; }
    public string? SourceGroupId { get; set; }
    public string? SourceCapability { get; set; }
    // Phase 5
    public string Kind { get; set; } = "Deploy";
    // Phase 8: recording intents
    public string? SessionId { get; set; }
    public int? LogicalNodeId { get; set; }
    public IReadOnlyList<SyncSystem.Contracts.DeclaredFileMeta>? DeclaredFiles { get; set; }
    public int? TotalChunks { get; set; }
    // Phase 9: coordinated deployment
    public string? TransactionId { get; set; }
}

public sealed class HistoryEntry
{
    public DateTimeOffset At { get; set; }
    public string State { get; set; } = "";
    public string? Detail { get; set; }
}

public sealed class BundleDefinition
{
    public string BundleId { get; set; } = "";
    public string DataCategory { get; set; } = "";
    public string DefaultScope { get; set; } = "";
    public string ActivationMode { get; set; } = "atomic-directory-swap";
    public int RetentionCount { get; set; } = 3;
    public string StaleAfter { get; set; } = "24:00:00";
    public int ChunkSizeBytes { get; set; } = 67108864;
    // Phase 3 scope spec (set when auto-registered from ensured list)
    public SyncSystem.Contracts.BundleScopeSpec? ScopeSpec { get; set; }
    // Phase 11: GC retention hint
    public bool RequiredForSession { get; set; } = false;
}

public sealed class PublishedVersion
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset PublishedAt { get; set; }
    public string GroupHash { get; set; } = "";
    public string ManifestPath { get; set; } = "";
}

public sealed class AgentRecord
{
    public string AgentId { get; set; } = "";
    public string ConnectionId { get; set; } = "";
    public string Presence { get; set; } = "Online";
    public DateTimeOffset LastSeenAt { get; set; }
    public List<string> Capabilities { get; set; } = new();
    public Dictionary<string, BundleStatusEntry> BundleStates { get; set; } = new();
    // Phase 3
    public string? CurrentGroupId { get; set; }
    public string? AppliedConfigVersion { get; set; }
    public SemaphoreSlim GroupLock { get; } = new(1, 1);
}

public sealed class BundleStatusEntry
{
    public string State { get; set; } = "";
    public string? Version { get; set; }
    public int? ProgressPct { get; set; }
}

public sealed class OperatorMessage
{
    public string MessageId { get; set; } = "";
    public string Severity { get; set; } = "info";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool Dismissed { get; set; }

    public static OperatorMessage Info(string title, string detail) =>
        new() { MessageId = Guid.NewGuid().ToString(), Severity = "info", Title = title, Detail = detail, CreatedAt = DateTimeOffset.UtcNow };

    public static OperatorMessage Warning(string title, string detail) =>
        new() { MessageId = Guid.NewGuid().ToString(), Severity = "warning", Title = title, Detail = detail, CreatedAt = DateTimeOffset.UtcNow };
}

// ── Phase 8: Recording session models ──────────────────────────────────────────────────────────

public enum SessionStatus { Pending, Complete, Partial, Deleted }

public sealed class UploadIntentRecord
{
    public int LogicalNodeId { get; set; }
    public string IntentId { get; set; } = "";
    public string State { get; set; } = "Pending"; // Pending | Complete | Failed
}

public sealed class RecordingSession
{
    public string SessionId { get; set; } = "";
    public SessionStatus Status { get; set; } = SessionStatus.Pending;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? FinalizedAt { get; set; }
    public List<UploadIntentRecord> UploadIntents { get; set; } = new();
    public List<int>? ExpectedNodes { get; set; }
    public List<int>? ParticipatingNodes { get; set; }
    public List<int>? MissingNodes { get; set; }
}
