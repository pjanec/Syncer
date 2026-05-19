namespace SyncSystem.Tests.Integration.Framework;

/// <summary>Snapshot of chunk-transfer state for a single bundle/version on an agent.</summary>
public sealed record ChunkStateDump(
    string                          BundleId,
    string                          Version,
    int                             TotalChunks,
    int                             VerifiedCount,
    IReadOnlyList<ChunkStateEntry>  Chunks)
{
    public bool AllVerified     => VerifiedCount == TotalChunks && TotalChunks > 0;
    public int  FailedAttempts  => Chunks.Sum(c => c.FailureCount);
}

/// <summary>State for a single chunk.</summary>
public sealed record ChunkStateEntry(
    int     Index,
    bool    Verified,
    int     FailureCount,
    long    BytesAttempted,
    string? LastAttemptAt);
