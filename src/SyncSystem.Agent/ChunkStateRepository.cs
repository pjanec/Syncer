using Microsoft.Data.Sqlite;

namespace SyncSystem.Agent;

// ─── Model ────────────────────────────────────────────────────────────────────

public sealed record ChunkStateRow(
    string         BundleId,
    string         Version,
    int            ChunkIndex,
    bool           Verified,
    int            FailureCount,
    long           BytesAttempted,
    DateTimeOffset? LastAttemptAt);

// ─── Interface ────────────────────────────────────────────────────────────────

public interface IChunkStateRepository
{
    /// <summary>Returns the set of chunk indices that are already verified for this bundle/version.</summary>
    Task<HashSet<int>> GetVerifiedSetAsync(string bundleId, string version, CancellationToken ct = default);

    /// <summary>Marks a chunk as verified (idempotent).</summary>
    Task MarkVerifiedAsync(string bundleId, string version, int chunkIndex, CancellationToken ct = default);

    /// <summary>Increments the failure counter and updates bytes_attempted for the given chunk.</summary>
    Task IncrementFailureAsync(string bundleId, string version, int chunkIndex, long bytesAttempted, CancellationToken ct = default);

    /// <summary>Removes all ChunkState rows for a bundle/version (used on fresh start or after eviction).</summary>
    Task ClearAsync(string bundleId, string version, CancellationToken ct = default);

    /// <summary>Returns all ChunkState rows (for test diagnostics).</summary>
    Task<IReadOnlyList<ChunkStateRow>> GetAllAsync(CancellationToken ct = default);
}

// ─── Implementation ───────────────────────────────────────────────────────────

public sealed class ChunkStateRepository : IChunkStateRepository
{
    private readonly AgentDb _db;

    public ChunkStateRepository(AgentDb db) => _db = db;

    public async Task<HashSet<int>> GetVerifiedSetAsync(string bundleId, string version, CancellationToken ct = default)
    {
        await _db.Lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = "SELECT chunk_index FROM ChunkState WHERE bundle_id=@bid AND version=@ver AND verified=1";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var set = new HashSet<int>();
            while (await reader.ReadAsync(ct))
                set.Add(reader.GetInt32(0));
            return set;
        }
        finally { _db.Lock.Release(); }
    }

    public async Task MarkVerifiedAsync(string bundleId, string version, int chunkIndex, CancellationToken ct = default)
    {
        await _db.Lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ChunkState (bundle_id, version, chunk_index, verified, failure_count, bytes_attempted, last_attempt_at)
                VALUES (@bid, @ver, @idx, 1, 0, 0, @at)
                ON CONFLICT(bundle_id, version, chunk_index) DO UPDATE SET
                    verified        = 1,
                    last_attempt_at = excluded.last_attempt_at;
                """;
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            cmd.Parameters.AddWithValue("@idx", chunkIndex);
            cmd.Parameters.AddWithValue("@at",  DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _db.Lock.Release(); }
    }

    public async Task IncrementFailureAsync(string bundleId, string version, int chunkIndex, long bytesAttempted, CancellationToken ct = default)
    {
        await _db.Lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ChunkState (bundle_id, version, chunk_index, verified, failure_count, bytes_attempted, last_attempt_at)
                VALUES (@bid, @ver, @idx, 0, 1, @bytes, @at)
                ON CONFLICT(bundle_id, version, chunk_index) DO UPDATE SET
                    failure_count    = failure_count + 1,
                    bytes_attempted  = bytes_attempted + @bytes,
                    last_attempt_at  = excluded.last_attempt_at;
                """;
            cmd.Parameters.AddWithValue("@bid",   bundleId);
            cmd.Parameters.AddWithValue("@ver",   version);
            cmd.Parameters.AddWithValue("@idx",   chunkIndex);
            cmd.Parameters.AddWithValue("@bytes", bytesAttempted);
            cmd.Parameters.AddWithValue("@at",    DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _db.Lock.Release(); }
    }

    public async Task ClearAsync(string bundleId, string version, CancellationToken ct = default)
    {
        await _db.Lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = "DELETE FROM ChunkState WHERE bundle_id=@bid AND version=@ver";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _db.Lock.Release(); }
    }

    public async Task<IReadOnlyList<ChunkStateRow>> GetAllAsync(CancellationToken ct = default)
    {
        await _db.Lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.Connection.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, version, chunk_index, verified, failure_count, bytes_attempted, last_attempt_at FROM ChunkState ORDER BY bundle_id, version, chunk_index";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<ChunkStateRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new ChunkStateRow(
                    BundleId:       reader.GetString(0),
                    Version:        reader.GetString(1),
                    ChunkIndex:     reader.GetInt32(2),
                    Verified:       reader.GetInt32(3) != 0,
                    FailureCount:   reader.GetInt32(4),
                    BytesAttempted: reader.GetInt64(5),
                    LastAttemptAt:  reader.IsDBNull(6) ? null : DateTimeOffset.Parse(reader.GetString(6))));
            }
            return rows;
        }
        finally { _db.Lock.Release(); }
    }
}
