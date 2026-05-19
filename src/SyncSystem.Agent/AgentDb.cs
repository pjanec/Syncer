using Microsoft.Data.Sqlite;

namespace SyncSystem.Agent;

public sealed class AgentDb : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly ILogger<AgentDb> _log;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AgentDb(IConfiguration config, ILogger<AgentDb> log)
    {
        _log = log;
        var dataRoot = config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        Directory.CreateDirectory(dataRoot);
        var dbPath = Path.Combine(dataRoot, "agent.db");
        _db = new SqliteConnection($"Data Source={dbPath}");
    }

    public async Task InitializeAsync(CancellationToken ct)
    {
        await _db.OpenAsync(ct);

        // Enable WAL mode for better concurrent performance
        using var wal = _db.CreateCommand();
        wal.CommandText = "PRAGMA journal_mode=WAL;";
        await wal.ExecuteNonQueryAsync(ct);

        await CreateTablesAsync(ct);
        _log.LogInformation("Agent DB initialized");
    }

    public SqliteConnection Connection => _db;
    public SemaphoreSlim Lock => _lock;

    private async Task CreateTablesAsync(CancellationToken ct)
    {
        var schema = """
            CREATE TABLE IF NOT EXISTS BundleState (
                bundle_id TEXT NOT NULL PRIMARY KEY,
                state TEXT NOT NULL,
                active_version TEXT,
                staged_version TEXT,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS InstalledVersion (
                bundle_id TEXT NOT NULL,
                version TEXT NOT NULL,
                group_hash TEXT NOT NULL,
                local_path TEXT NOT NULL,
                installed_at TEXT NOT NULL,
                PRIMARY KEY (bundle_id, version)
            );

            CREATE TABLE IF NOT EXISTS PendingIntent (
                command_id TEXT NOT NULL PRIMARY KEY,
                kind TEXT NOT NULL,
                bundle_id TEXT NOT NULL,
                version TEXT NOT NULL,
                source_url TEXT NOT NULL,
                state TEXT NOT NULL,
                received_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS TransferJob (
                command_id TEXT NOT NULL PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                version TEXT NOT NULL,
                source_url TEXT NOT NULL,
                dest_path TEXT NOT NULL,
                state TEXT NOT NULL,
                bytes_total INTEGER,
                bytes_done INTEGER,
                started_at TEXT NOT NULL,
                updated_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS VerificationResult (
                command_id TEXT NOT NULL PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                version TEXT NOT NULL,
                passed INTEGER NOT NULL,
                failed_count INTEGER NOT NULL,
                verified_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS FailedFile (
                command_id TEXT NOT NULL,
                relative_path TEXT NOT NULL,
                expected_hash TEXT NOT NULL,
                actual_hash TEXT,
                PRIMARY KEY (command_id, relative_path)
            );

            CREATE TABLE IF NOT EXISTS ActivationHistory (
                bundle_id TEXT NOT NULL,
                version TEXT NOT NULL,
                activated_at TEXT NOT NULL,
                junction_path TEXT NOT NULL,
                PRIMARY KEY (bundle_id, version)
            );

            CREATE TABLE IF NOT EXISTS PendingActivate (
                bundle_id  TEXT PRIMARY KEY,
                version    TEXT NOT NULL,
                command_id TEXT NOT NULL,
                entered_at TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS ChunkState (
                bundle_id        TEXT    NOT NULL,
                version          TEXT    NOT NULL,
                chunk_index      INTEGER NOT NULL,
                verified         INTEGER NOT NULL DEFAULT 0,
                failure_count    INTEGER NOT NULL DEFAULT 0,
                bytes_attempted  INTEGER NOT NULL DEFAULT 0,
                last_attempt_at  TEXT,
                PRIMARY KEY (bundle_id, version, chunk_index)
            );
            CREATE INDEX IF NOT EXISTS IX_ChunkState_Bundle
                ON ChunkState(bundle_id, version);

            CREATE TABLE IF NOT EXISTS RecordingUploadJob (
                SessionId TEXT NOT NULL,
                LogicalNodeId INTEGER NOT NULL,
                IntentId TEXT NOT NULL,
                State TEXT NOT NULL,
                TempZipPath TEXT,
                SourceFilesJson TEXT NOT NULL DEFAULT '[]',
                TotalChunks INTEGER,
                TotalBytes INTEGER,
                NextChunkIndex INTEGER NOT NULL DEFAULT 0,
                FailureCount INTEGER NOT NULL DEFAULT 0,
                StartedAt TEXT,
                UpdatedAt TEXT NOT NULL,
                PRIMARY KEY (SessionId, LogicalNodeId)
            );
            CREATE INDEX IF NOT EXISTS IX_RecordingUploadJob_State ON RecordingUploadJob(State);

            CREATE TABLE IF NOT EXISTS ExtractedRecording (
                SessionId TEXT NOT NULL,
                LogicalNodeId INTEGER NOT NULL,
                LocalPath TEXT NOT NULL,
                ExtractedAt TEXT NOT NULL,
                LastAccessedAt TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                ActiveReads INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (SessionId, LogicalNodeId)
            );
            CREATE INDEX IF NOT EXISTS IX_ExtractedRecording_LastAccessed ON ExtractedRecording(LastAccessedAt);
            """;

        using var cmd = _db.CreateCommand();
        cmd.CommandText = schema;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ── BundleState ─────────────────────────────────────────────────────────────────────────────

    public async Task<BundleStateRow?> GetBundleStateAsync(string bundleId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, state, active_version, staged_version, updated_at FROM BundleState WHERE bundle_id = @id";
            cmd.Parameters.AddWithValue("@id", bundleId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new BundleStateRow
            {
                BundleId = reader.GetString(0),
                State = reader.GetString(1),
                ActiveVersion = reader.IsDBNull(2) ? null : reader.GetString(2),
                StagedVersion = reader.IsDBNull(3) ? null : reader.GetString(3),
                UpdatedAt = DateTimeOffset.Parse(reader.GetString(4)),
            };
        }
        finally { _lock.Release(); }
    }

    public async Task UpsertBundleStateAsync(BundleStateRow row, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO BundleState (bundle_id, state, active_version, staged_version, updated_at)
                VALUES (@id, @state, @active, @staged, @updated)
                ON CONFLICT(bundle_id) DO UPDATE SET
                    state = excluded.state,
                    active_version = excluded.active_version,
                    staged_version = excluded.staged_version,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("@id", row.BundleId);
            cmd.Parameters.AddWithValue("@state", row.State);
            cmd.Parameters.AddWithValue("@active", (object?)row.ActiveVersion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@staged", (object?)row.StagedVersion ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@updated", row.UpdatedAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<BundleStateRow>> GetAllBundleStatesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, state, active_version, staged_version, updated_at FROM BundleState";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<BundleStateRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new BundleStateRow
                {
                    BundleId = reader.GetString(0),
                    State = reader.GetString(1),
                    ActiveVersion = reader.IsDBNull(2) ? null : reader.GetString(2),
                    StagedVersion = reader.IsDBNull(3) ? null : reader.GetString(3),
                    UpdatedAt = DateTimeOffset.Parse(reader.GetString(4)),
                });
            }
            return rows;
        }
        finally { _lock.Release(); }
    }

    // ── InstalledVersion ────────────────────────────────────────────────────────────────────────

    public async Task UpsertInstalledVersionAsync(InstalledVersionRow row, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO InstalledVersion (bundle_id, version, group_hash, local_path, installed_at)
                VALUES (@bid, @ver, @hash, @path, @at)
                ON CONFLICT(bundle_id, version) DO UPDATE SET
                    group_hash = excluded.group_hash,
                    local_path = excluded.local_path,
                    installed_at = excluded.installed_at;
                """;
            cmd.Parameters.AddWithValue("@bid", row.BundleId);
            cmd.Parameters.AddWithValue("@ver", row.Version);
            cmd.Parameters.AddWithValue("@hash", row.GroupHash);
            cmd.Parameters.AddWithValue("@path", row.LocalPath);
            cmd.Parameters.AddWithValue("@at", row.InstalledAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<InstalledVersionRow>> GetInstalledVersionsAsync(string bundleId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, version, group_hash, local_path, installed_at FROM InstalledVersion WHERE bundle_id = @id";
            cmd.Parameters.AddWithValue("@id", bundleId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<InstalledVersionRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new InstalledVersionRow
                {
                    BundleId = reader.GetString(0),
                    Version = reader.GetString(1),
                    GroupHash = reader.GetString(2),
                    LocalPath = reader.GetString(3),
                    InstalledAt = DateTimeOffset.Parse(reader.GetString(4)),
                });
            }
            return rows;
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<InstalledVersionRow>> GetAllInstalledVersionsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, version, group_hash, local_path, installed_at FROM InstalledVersion";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<InstalledVersionRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new InstalledVersionRow
                {
                    BundleId = reader.GetString(0),
                    Version = reader.GetString(1),
                    GroupHash = reader.GetString(2),
                    LocalPath = reader.GetString(3),
                    InstalledAt = DateTimeOffset.Parse(reader.GetString(4)),
                });
            }
            return rows;
        }
        finally { _lock.Release(); }
    }

    // ── PendingIntent ───────────────────────────────────────────────────────────────────────────

    public async Task UpsertPendingIntentAsync(PendingIntentRow row, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PendingIntent (command_id, kind, bundle_id, version, source_url, state, received_at, updated_at)
                VALUES (@cid, @kind, @bid, @ver, @url, @state, @recv, @upd)
                ON CONFLICT(command_id) DO UPDATE SET
                    state = excluded.state,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("@cid", row.CommandId);
            cmd.Parameters.AddWithValue("@kind", row.Kind);
            cmd.Parameters.AddWithValue("@bid", row.BundleId);
            cmd.Parameters.AddWithValue("@ver", row.Version);
            cmd.Parameters.AddWithValue("@url", row.SourceUrl);
            cmd.Parameters.AddWithValue("@state", row.State);
            cmd.Parameters.AddWithValue("@recv", row.ReceivedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@upd", row.UpdatedAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<PendingIntentRow>> GetPendingIntentsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT command_id, kind, bundle_id, version, source_url, state, received_at, updated_at FROM PendingIntent WHERE state NOT IN ('Complete', 'Failed', 'Cancelled')";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<PendingIntentRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new PendingIntentRow
                {
                    CommandId = reader.GetString(0),
                    Kind = reader.GetString(1),
                    BundleId = reader.GetString(2),
                    Version = reader.GetString(3),
                    SourceUrl = reader.GetString(4),
                    State = reader.GetString(5),
                    ReceivedAt = DateTimeOffset.Parse(reader.GetString(6)),
                    UpdatedAt = DateTimeOffset.Parse(reader.GetString(7)),
                });
            }
            return rows;
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<PendingIntentRow>> GetAllPendingIntentsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT command_id, kind, bundle_id, version, source_url, state, received_at, updated_at FROM PendingIntent";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<PendingIntentRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new PendingIntentRow
                {
                    CommandId = reader.GetString(0),
                    Kind = reader.GetString(1),
                    BundleId = reader.GetString(2),
                    Version = reader.GetString(3),
                    SourceUrl = reader.GetString(4),
                    State = reader.GetString(5),
                    ReceivedAt = DateTimeOffset.Parse(reader.GetString(6)),
                    UpdatedAt = DateTimeOffset.Parse(reader.GetString(7)),
                });
            }
            return rows;
        }
        finally { _lock.Release(); }
    }

    public async Task UpdatePendingIntentStateAsync(string commandId, string state, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "UPDATE PendingIntent SET state = @state, updated_at = @upd WHERE command_id = @cid";
            cmd.Parameters.AddWithValue("@state", state);
            cmd.Parameters.AddWithValue("@upd", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@cid", commandId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    // ── PendingActivate ─────────────────────────────────────────────────────────────────────────

    public async Task RecordPendingActivateAsync(string bundleId, string version, string commandId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO PendingActivate (bundle_id, version, command_id, entered_at)
                VALUES (@bid, @ver, @cid, @at)
                ON CONFLICT(bundle_id) DO UPDATE SET
                    version    = excluded.version,
                    command_id = excluded.command_id,
                    entered_at = excluded.entered_at;
                """;
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            cmd.Parameters.AddWithValue("@cid", commandId);
            cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<PendingActivateRow?> GetPendingActivateAsync(string bundleId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, version, command_id, entered_at FROM PendingActivate WHERE bundle_id = @bid";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return new PendingActivateRow
            {
                BundleId  = reader.GetString(0),
                Version   = reader.GetString(1),
                CommandId = reader.GetString(2),
                EnteredAt = DateTimeOffset.Parse(reader.GetString(3)),
            };
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<PendingActivateRow>> GetAllPendingActivatesAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT bundle_id, version, command_id, entered_at FROM PendingActivate";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<PendingActivateRow>();
            while (await reader.ReadAsync(ct))
            {
                rows.Add(new PendingActivateRow
                {
                    BundleId  = reader.GetString(0),
                    Version   = reader.GetString(1),
                    CommandId = reader.GetString(2),
                    EnteredAt = DateTimeOffset.Parse(reader.GetString(3)),
                });
            }
            return rows;
        }
        finally { _lock.Release(); }
    }

    public async Task DeletePendingActivateAsync(string bundleId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM PendingActivate WHERE bundle_id = @bid";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    // ── ActivationHistory ───────────────────────────────────────────────────────────────────────

    public async Task UpsertActivationHistoryAsync(string bundleId, string version, string junctionPath, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ActivationHistory (bundle_id, version, activated_at, junction_path)
                VALUES (@bid, @ver, @at, @jp)
                ON CONFLICT(bundle_id, version) DO UPDATE SET
                    activated_at = excluded.activated_at,
                    junction_path = excluded.junction_path;
                """;
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            cmd.Parameters.AddWithValue("@at", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@jp", junctionPath);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    // ── Phase 11: GC deletion methods ──────────────────────────────────────────────────────────

    /// <summary>Retrieves activation history for a bundle ordered by activated_at descending.</summary>
    public async Task<IReadOnlyList<(string Version, DateTimeOffset ActivatedAt)>> GetActivationHistoryAsync(
        string bundleId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT version, activated_at FROM ActivationHistory WHERE bundle_id = @bid ORDER BY activated_at DESC";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<(string, DateTimeOffset)>();
            while (await reader.ReadAsync(ct))
                rows.Add((reader.GetString(0), DateTimeOffset.Parse(reader.GetString(1))));
            return rows;
        }
        finally { _lock.Release(); }
    }

    /// <summary>Deletes the InstalledVersion row for (bundleId, version). Must be called under external lock or as part of a transaction.</summary>
    public async Task DeleteInstalledVersionAsync(string bundleId, string version, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM InstalledVersion WHERE bundle_id = @bid AND version = @ver";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    /// <summary>Deletes ChunkState rows for (bundleId, version). Returns number of rows deleted.</summary>
    public async Task<int> DeleteChunkStateRowsAsync(string bundleId, string version, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM ChunkState WHERE bundle_id = @bid AND version = @ver";
            cmd.Parameters.AddWithValue("@bid", bundleId);
            cmd.Parameters.AddWithValue("@ver", version);
            return await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    // ── TransferJob ─────────────────────────────────────────────────────────────────────────────

    public async Task<TransferJobRow?> GetTransferJobAsync(string commandId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try { return await GetTransferJobCoreAsync(commandId, ct); }
        finally { _lock.Release(); }
    }

    private async Task<TransferJobRow?> GetTransferJobCoreAsync(string commandId, CancellationToken ct)
    {
        using var cmd = _db.CreateCommand();
        cmd.CommandText = "SELECT command_id, bundle_id, version, source_url, dest_path, state, bytes_total, bytes_done, started_at, updated_at FROM TransferJob WHERE command_id = @cid";
        cmd.Parameters.AddWithValue("@cid", commandId);
        using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return ReadTransferJobRow(reader);
    }

    public async Task<TransferJobRow> GetOrCreateTransferJobAsync(
        string commandId, string bundleId, string version, string sourceUrl, string destPath,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var existing = await GetTransferJobCoreAsync(commandId, ct);
            if (existing is not null) return existing;

            var row = new TransferJobRow
            {
                CommandId = commandId,
                BundleId  = bundleId,
                Version   = version,
                SourceUrl = sourceUrl,
                DestPath  = destPath,
                State     = "Pending",
                BytesDone = 0,
                StartedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT OR IGNORE INTO TransferJob
                    (command_id, bundle_id, version, source_url, dest_path, state, bytes_total, bytes_done, started_at, updated_at)
                VALUES (@cid, @bid, @ver, @url, @dest, @state, NULL, 0, @started, @updated);
                """;
            cmd.Parameters.AddWithValue("@cid",     row.CommandId);
            cmd.Parameters.AddWithValue("@bid",     row.BundleId);
            cmd.Parameters.AddWithValue("@ver",     row.Version);
            cmd.Parameters.AddWithValue("@url",     row.SourceUrl);
            cmd.Parameters.AddWithValue("@dest",    row.DestPath);
            cmd.Parameters.AddWithValue("@state",   row.State);
            cmd.Parameters.AddWithValue("@started", row.StartedAt.ToString("O"));
            cmd.Parameters.AddWithValue("@updated", row.UpdatedAt.ToString("O"));
            await cmd.ExecuteNonQueryAsync(ct);

            return (await GetTransferJobCoreAsync(commandId, ct))!;
        }
        finally { _lock.Release(); }
    }

    public async Task UpdateTransferJobProgressAsync(
        string commandId, long bytesDone, long? bytesTotal, string state, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE TransferJob
                SET bytes_done = @done, bytes_total = @total, state = @state, updated_at = @upd
                WHERE command_id = @cid;
                """;
            cmd.Parameters.AddWithValue("@done",  bytesDone);
            cmd.Parameters.AddWithValue("@total", (object?)bytesTotal ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@state", state);
            cmd.Parameters.AddWithValue("@upd",   DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@cid",   commandId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    private static TransferJobRow ReadTransferJobRow(System.Data.Common.DbDataReader r) =>
        new()
        {
            CommandId  = r.GetString(0),
            BundleId   = r.GetString(1),
            Version    = r.GetString(2),
            SourceUrl  = r.GetString(3),
            DestPath   = r.GetString(4),
            State      = r.GetString(5),
            BytesTotal = r.IsDBNull(6) ? null : r.GetInt64(6),
            BytesDone  = r.IsDBNull(7) ? 0L   : r.GetInt64(7),
            StartedAt  = DateTimeOffset.Parse(r.GetString(8)),
            UpdatedAt  = DateTimeOffset.Parse(r.GetString(9)),
        };

    public async Task<IReadOnlyList<TransferJobRow>> ListTransferJobsAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT command_id, bundle_id, version, source_url, dest_path, state, bytes_total, bytes_done, started_at, updated_at FROM TransferJob ORDER BY started_at DESC";
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<TransferJobRow>();
            while (await reader.ReadAsync(ct))
                rows.Add(ReadTransferJobRow(reader));
            return rows;
        }
        finally { _lock.Release(); }
    }

    public void Dispose()
    {
        _db.Dispose();
        _lock.Dispose();
    }

    // ── RecordingUploadJob ──────────────────────────────────────────────────────────────────────

    public async Task<RecordingUploadJobRow> GetOrCreateRecordingJobAsync(
        string sessionId, int logicalNodeId, string intentId,
        string sourceFilesJson, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO RecordingUploadJob
                  (SessionId, LogicalNodeId, IntentId, State, SourceFilesJson, NextChunkIndex, FailureCount, UpdatedAt)
                VALUES (@sid, @ln, @iid, 'Pending', @files, 0, 0, @now)
                ON CONFLICT(SessionId, LogicalNodeId) DO NOTHING;
                SELECT SessionId, LogicalNodeId, IntentId, State, TempZipPath, SourceFilesJson,
                       TotalChunks, TotalBytes, NextChunkIndex, FailureCount, StartedAt, UpdatedAt
                FROM RecordingUploadJob WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            cmd.Parameters.AddWithValue("@iid", intentId);
            cmd.Parameters.AddWithValue("@files", sourceFilesJson);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("RecordingUploadJob not found after upsert");
            return ReadUploadJobRow(reader);
        }
        finally { _lock.Release(); }
    }

    public async Task<RecordingUploadJobRow?> GetRecordingJobAsync(
        string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT SessionId, LogicalNodeId, IntentId, State, TempZipPath, SourceFilesJson,
                       TotalChunks, TotalBytes, NextChunkIndex, FailureCount, StartedAt, UpdatedAt
                FROM RecordingUploadJob WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return ReadUploadJobRow(reader);
        }
        finally { _lock.Release(); }
    }

    public async Task UpdateRecordingJobStateAsync(
        string sessionId, int logicalNodeId, string state, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE RecordingUploadJob SET State = @state, UpdatedAt = @now
                WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@state", state);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task SetRecordingJobTempZipAsync(
        string sessionId, int logicalNodeId, string tempZipPath, int totalChunks, long totalBytes,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE RecordingUploadJob
                SET TempZipPath = @path, TotalChunks = @chunks, TotalBytes = @bytes,
                    State = 'Uploading', StartedAt = @now, UpdatedAt = @now
                WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@path", tempZipPath);
            cmd.Parameters.AddWithValue("@chunks", totalChunks);
            cmd.Parameters.AddWithValue("@bytes", totalBytes);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task SetNextChunkIndexAsync(
        string sessionId, int logicalNodeId, int nextIndex, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE RecordingUploadJob SET NextChunkIndex = @idx, UpdatedAt = @now
                WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@idx", nextIndex);
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task IncrementJobFailureAsync(
        string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE RecordingUploadJob SET FailureCount = FailureCount + 1, UpdatedAt = @now
                WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<RecordingUploadJobRow>> GetAllRecordingJobsInStateAsync(
        string state, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT SessionId, LogicalNodeId, IntentId, State, TempZipPath, SourceFilesJson,
                       TotalChunks, TotalBytes, NextChunkIndex, FailureCount, StartedAt, UpdatedAt
                FROM RecordingUploadJob WHERE State = @state;
                """;
            cmd.Parameters.AddWithValue("@state", state);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<RecordingUploadJobRow>();
            while (await reader.ReadAsync(ct))
                rows.Add(ReadUploadJobRow(reader));
            return rows;
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<SyncSystem.Contracts.RecordingProgress>> GetActiveRecordingProgressAsync(
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT SessionId, LogicalNodeId, NextChunkIndex, COALESCE(TotalBytes, 0)
                FROM RecordingUploadJob WHERE State IN ('Pending', 'Uploading');
                """;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var result = new List<SyncSystem.Contracts.RecordingProgress>();
            while (await reader.ReadAsync(ct))
            {
                result.Add(new SyncSystem.Contracts.RecordingProgress(
                    Guid.Parse(reader.GetString(0)),
                    reader.GetInt32(1),
                    reader.GetInt32(2),
                    reader.GetInt64(3)));
            }
            return result;
        }
        finally { _lock.Release(); }
    }

    private static RecordingUploadJobRow ReadUploadJobRow(System.Data.Common.DbDataReader reader)
        => new RecordingUploadJobRow
        {
            SessionId      = reader.GetString(0),
            LogicalNodeId  = reader.GetInt32(1),
            IntentId       = reader.GetString(2),
            State          = reader.GetString(3),
            TempZipPath    = reader.IsDBNull(4) ? null : reader.GetString(4),
            SourceFilesJson = reader.GetString(5),
            TotalChunks    = reader.IsDBNull(6) ? null : (int?)reader.GetInt32(6),
            TotalBytes     = reader.IsDBNull(7) ? null : (long?)reader.GetInt64(7),
            NextChunkIndex = reader.GetInt32(8),
            FailureCount   = reader.GetInt32(9),
            StartedAt      = reader.IsDBNull(10) ? null : (DateTimeOffset?)DateTimeOffset.Parse(reader.GetString(10)),
            UpdatedAt      = DateTimeOffset.Parse(reader.GetString(11)),
        };

    // ── ExtractedRecording ──────────────────────────────────────────────────────────────────────

    public async Task<ExtractedRecordingRow> GetOrCreateExtractedRecordingAsync(
        string sessionId, int logicalNodeId, string localPath, long sizeBytes,
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var now = DateTimeOffset.UtcNow.ToString("O");
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ExtractedRecording
                  (SessionId, LogicalNodeId, LocalPath, ExtractedAt, LastAccessedAt, SizeBytes, ActiveReads)
                VALUES (@sid, @ln, @path, @now, @now, @size, 0)
                ON CONFLICT(SessionId, LogicalNodeId) DO UPDATE SET
                  LastAccessedAt = @now;
                SELECT SessionId, LogicalNodeId, LocalPath, ExtractedAt, LastAccessedAt, SizeBytes, ActiveReads
                FROM ExtractedRecording WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            cmd.Parameters.AddWithValue("@path", localPath);
            cmd.Parameters.AddWithValue("@now", now);
            cmd.Parameters.AddWithValue("@size", sizeBytes);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new InvalidOperationException("ExtractedRecording not found");
            return ReadExtractedRecordingRow(reader);
        }
        finally { _lock.Release(); }
    }

    public async Task<ExtractedRecordingRow?> GetExtractedRecordingAsync(
        string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT SessionId, LogicalNodeId, LocalPath, ExtractedAt, LastAccessedAt, SizeBytes, ActiveReads
                FROM ExtractedRecording WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            using var reader = await cmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) return null;
            return ReadExtractedRecordingRow(reader);
        }
        finally { _lock.Release(); }
    }

    public async Task<IReadOnlyList<ExtractedRecordingRow>> GetAllExtractedRecordingsAsync(
        CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                SELECT SessionId, LogicalNodeId, LocalPath, ExtractedAt, LastAccessedAt, SizeBytes, ActiveReads
                FROM ExtractedRecording ORDER BY LastAccessedAt ASC;
                """;
            using var reader = await cmd.ExecuteReaderAsync(ct);
            var rows = new List<ExtractedRecordingRow>();
            while (await reader.ReadAsync(ct))
                rows.Add(ReadExtractedRecordingRow(reader));
            return rows;
        }
        finally { _lock.Release(); }
    }

    public async Task DeleteExtractedRecordingAsync(
        string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "DELETE FROM ExtractedRecording WHERE SessionId = @sid AND LogicalNodeId = @ln;";
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task ModifyActiveReadsAsync(
        string sessionId, int logicalNodeId, int delta, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE ExtractedRecording SET ActiveReads = MAX(0, ActiveReads + @delta)
                WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@delta", delta);
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    public async Task TouchExtractedRecordingAsync(
        string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = """
                UPDATE ExtractedRecording SET LastAccessedAt = @now
                WHERE SessionId = @sid AND LogicalNodeId = @ln;
                """;
            cmd.Parameters.AddWithValue("@now", DateTimeOffset.UtcNow.ToString("O"));
            cmd.Parameters.AddWithValue("@sid", sessionId);
            cmd.Parameters.AddWithValue("@ln", logicalNodeId);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        finally { _lock.Release(); }
    }

    private static ExtractedRecordingRow ReadExtractedRecordingRow(System.Data.Common.DbDataReader reader)
        => new ExtractedRecordingRow
        {
            SessionId     = reader.GetString(0),
            LogicalNodeId = reader.GetInt32(1),
            LocalPath     = reader.GetString(2),
            ExtractedAt   = DateTimeOffset.Parse(reader.GetString(3)),
            LastAccessedAt = DateTimeOffset.Parse(reader.GetString(4)),
            SizeBytes     = reader.GetInt64(5),
            ActiveReads   = reader.GetInt32(6),
        };
}

// ── Row models ─────────────────────────────────────────────────────────────────────────────────

public sealed class BundleStateRow
{
    public string BundleId { get; set; } = "";
    public string State { get; set; } = "Idle";
    public string? ActiveVersion { get; set; }
    public string? StagedVersion { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class InstalledVersionRow
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string GroupHash { get; set; } = "";
    public string LocalPath { get; set; } = "";
    public DateTimeOffset InstalledAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PendingIntentRow
{
    public string CommandId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string SourceUrl { get; set; } = "";
    public string State { get; set; } = "Received";
    public DateTimeOffset ReceivedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class TransferJobRow
{
    public string CommandId  { get; set; } = "";
    public string BundleId   { get; set; } = "";
    public string Version    { get; set; } = "";
    public string SourceUrl  { get; set; } = "";
    public string DestPath   { get; set; } = "";
    public string State      { get; set; } = "Pending";
    public long?  BytesTotal { get; set; }
    public long   BytesDone  { get; set; }
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class PendingActivateRow
{
    public string BundleId  { get; set; } = "";
    public string Version   { get; set; } = "";
    public string CommandId { get; set; } = "";
    public DateTimeOffset EnteredAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class RecordingUploadJobRow
{
    public string SessionId      { get; set; } = "";
    public int LogicalNodeId     { get; set; }
    public string IntentId       { get; set; } = "";
    public string State          { get; set; } = "Pending";
    public string? TempZipPath   { get; set; }
    public string SourceFilesJson { get; set; } = "[]";
    public int? TotalChunks      { get; set; }
    public long? TotalBytes      { get; set; }
    public int NextChunkIndex    { get; set; }
    public int FailureCount      { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset UpdatedAt  { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class ExtractedRecordingRow
{
    public string SessionId      { get; set; } = "";
    public int LogicalNodeId     { get; set; }
    public string LocalPath      { get; set; } = "";
    public DateTimeOffset ExtractedAt    { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset LastAccessedAt { get; set; } = DateTimeOffset.UtcNow;
    public long SizeBytes        { get; set; }
    public int ActiveReads       { get; set; }
}
