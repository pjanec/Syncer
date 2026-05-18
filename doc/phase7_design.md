# Phase 7 Detailed Design
## Chunked Huge-File Transfer

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–6 Designs*
*Targets `Phase 7` from §21 of the architecture doc*
*C# / .NET 8 · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 7 Adds On Top of Phase 6

Phase 4 introduced the `DirectHttp` engine for zip-container bundles, and noted that ChunkedHugeFile bundles could *function* with the same engine (single GET, byte-range resume) but would be slow and fragile for 0.5 TB single files. Phase 7 replaces that with the proper `ChunkedHugeFile` engine: download by chunk boundaries, verify each chunk against the manifest's recorded SHA-256, resume from the last verified chunk.

Deliverables:

1. **`ChunkedHugeFileEngine`** on the agent — selects automatically when `manifest.container == "none"`, downloads chunks in parallel, verifies each on the fly.
2. **Chunk state in agent SQLite** — `ChunkState` table tracks which chunks are verified per `(bundleId, version)`; survives restart.
3. **Resume from last verified chunk** — interruption (network drop, agent crash, master crash) leaves the partial file plus verified-chunk records; the next attempt downloads only the missing chunks.
4. **Parallel chunk downloads** — configurable concurrency (default 4), bounded to avoid saturating a slow inter-segment link.
5. **Final Merkle-root check** — after all chunks verify, the agent computes the bundle's `groupHash` from chunk hashes and compares against the manifest; a final integrity gate before moving to `Staged`.

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Recordings | Phase 8 |
| Two-phase commit, coordinated activation | Phase 9 |
| Fleet sync window scheduler | Phase 10 |
| Garbage collection | Phase 11 |
| On-demand whole-file SHA-256 (Level 6 verification) | Operator tooling, not a phase deliverable |

Phase 7 does **not** change anything on the master or relay side. The master's pull cache fills a raw file from NAS as a single byte stream (Phase 4 behaviour) and serves byte-range requests from the cached file (Phase 4 behaviour). Per-chunk hashes are an agent-side construct entirely.

### 1.3 Definition of Done

After Phase 7 an operator can:

- Publish a 100 GB raw bundle (or larger — up to ~0.5 TB) and deploy to agents
- Watch each agent download chunks in parallel, with per-chunk progress visible
- Kill an agent's network in the middle of any chunk; verify the next attempt resumes from the last completed chunk (not the start)
- Kill the master mid-transfer; verify agents resume against the master after it comes back, with no chunk re-downloaded
- Corrupt a single byte in the master's cache after fill; verify that the affected chunk fails verification on the agent; agent retries (gets the same corrupted bytes); after retry limit, operator-message warning fires; operator purges the cache entry to force a fresh fill from NAS

---

## 2. Chunked Transfer Model

### 2.1 What the Manifest Says

Phase 1's raw-variant manifest already carries the chunk plan:

```json
{
  "bundleId":     "TerrainDatabase",
  "version":      "2026-05-17-001",
  "dataCategory": "ChunkedHugeFile",
  "container":    "none",
  "groupHash":    "sha256:e3d1...",        // Merkle root over chunk hashes
  "totalBytes":   549755813888,
  "fileCount":    1,
  "file": {
    "name": "dataset.zip",
    "size": 549755813888
  },
  "chunks": [
    { "index": 0,    "offset": 0,           "size": 67108864, "sha256": "sha256:1111..." },
    { "index": 1,    "offset": 67108864,    "size": 67108864, "sha256": "sha256:2222..." },
    /* ... 8191 entries total for a 0.5 TB file at 64 MB per chunk ... */
    { "index": 8191, "offset": 549688704512, "size": 67108864, "sha256": "sha256:zzzz..." }
  ],
  "activation": { "mode": "in-place", "targetPath": "Data/TerrainDatabase/dataset.zip" }
}
```

Properties guaranteed by the Phase 1 publish CLI and the manifest validator:

- Chunks are contiguous starting at offset 0
- Chunk indices are 0-based, sequential
- All chunks except possibly the last are equal-sized (the chunk size declared in the bundle definition)
- Sum of chunk sizes equals `file.size`

### 2.2 How the Agent Uses Chunks

The agent treats the chunk plan as its work list. For each chunk:

1. If `ChunkState` row exists with `Verified = 1` for `(bundleId, version, index)`, skip.
2. Otherwise:
   - HTTP GET with `Range: bytes={offset}-{offset+size-1}`
   - Stream bytes into the partial file at the correct offset
   - Compute SHA-256 of the stream
   - Compare against `manifest.chunks[i].sha256`
   - On match: write `ChunkState(... Verified=1)`, report progress
   - On mismatch: increment failure count, retry (up to a limit)

Multiple chunks proceed in parallel. Each runs in its own `Task`.

### 2.3 Why Per-Chunk Granularity

Resume from a per-byte offset (Phase 4's byte-range mechanism) works for zip-container bundles where validation happens after the whole file is in place. For a 0.5 TB raw file, post-hoc whole-file validation is impractical (it would take ~30 minutes of SHA-256 on commodity hardware) and offers no partial credit on failure.

Per-chunk granularity gives three properties no byte-only resume provides:

- **Partial credit**: 7,900 chunks already verified means you only redo the remaining 91
- **Bounded reprocessing on failure**: a single bad chunk doesn't poison the whole transfer
- **Streaming integrity**: corruption is detected within 64 MB of where it happened, not after 500 GB

---

## 3. Parallel Download

### 3.1 Concurrency Model

```
ChunkedHugeFileEngine.ExecuteAsync(...):
  1. Read manifest. Build work list = chunks where !Verified.
  2. Pre-allocate partial file at staging path with manifest.file.size.
     (NTFS: SetEndOfFile gives a sparse file; OS handles unwritten regions.)
  3. Open file with FileShare.ReadWrite (multiple writers).
  4. Drain the work list through a SemaphoreSlim of size MaxParallelChunks.
     For each chunk:
       a. Acquire semaphore slot.
       b. Spawn Task: DownloadAndVerifyChunkAsync(chunk).
  5. Wait for all tasks to complete or first failure to bubble.
  6. On all-chunks-verified: compute groupHash from manifest's chunk hashes
     (just concatenation + SHA-256, no file IO), compare to manifest.groupHash.
  7. Return TransferResult.
```

Each chunk task is self-contained:
- Opens the partial file with a per-task `FileStream` positioned at the chunk's offset
- Issues a `GET` with the chunk's `Range` header
- Streams bytes through both the file and a `SHA256` accumulator
- Closes the file stream
- On success, writes to `ChunkState`
- On failure, releases the semaphore and either retries or surfaces the error

### 3.2 Default Concurrency

| Network shape | Recommended `MaxParallelChunks` |
|---|---|
| Master segment, gigabit LAN | 2–4 (single connection nearly saturates) |
| Cross-segment, 100 Mbps | 2 (TCP fairness; multiple connections give modest improvement) |
| Cross-segment, slow / high-latency | 4–8 (helps fill the bandwidth-delay product) |

Default is 4 in `agent.json`. Operators tune per fleet.

### 3.3 Per-Connection Throttling

The agent's `HttpClient` is configured with `MaxConnectionsPerServer = MaxParallelChunks`. This prevents the agent from opening more TCP connections than chunks-in-flight allows.

If `dataSource.url` is the relay's URL and the relay has its own `MaxConcurrentReads` limit (Phase 5 didn't introduce one but could), the relay applies backpressure naturally via accepted connection limits. Phase 7 doesn't introduce a new limit.

### 3.4 File Handle Strategy

Two approaches considered:

**Approach A — one shared FileStream, locked writes:**
- Single FileStream opened, all chunk tasks share it
- Each task acquires a lock, seeks, writes, releases
- Drawback: serializes writes; loses parallelism benefit

**Approach B — per-task FileStream, multiple writers:**
- Each chunk task opens its own FileStream with `FileShare.ReadWrite`
- Each seeks to its chunk offset and writes
- OS handles concurrent writes at non-overlapping offsets
- This works on Windows for non-overlapping byte ranges

Phase 7 uses **Approach B**. Tested on NTFS in lab; behavior is correct for non-overlapping writes to a sparse file.

### 3.5 Pre-Allocation

```csharp
using var f = new FileStream(stagingPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
f.SetLength(manifest.File.Size);   // sparse on NTFS; physical blocks allocated on first write
```

`SetLength` is fast (metadata operation). NTFS allocates physical blocks only when each chunk is actually written. This avoids a noticeable startup pause for a fresh 0.5 TB file.

The pre-allocated file is the canonical partial. If the agent restarts, the file (with whatever chunks were written) is still there. The `ChunkState` table tells the agent which chunks survived.

---

## 4. Chunk Verification

### 4.1 Streaming Hash

While downloading a chunk:

```csharp
using var sha = SHA256.Create();
await using var src = await response.Content.ReadAsStreamAsync(ct);

// Open file at chunk offset
await using var dst = new FileStream(stagingPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
dst.Seek(chunk.Offset, SeekOrigin.Begin);

var buffer = new byte[1 << 20];
long bytesWritten = 0;
int read;
while ((read = await src.ReadAsync(buffer, ct)) > 0)
{
    if (bytesWritten + read > chunk.Size)
    {
        // Server returned more bytes than expected; treat as failure
        return ChunkResult.Failed("server returned excess bytes");
    }
    sha.TransformBlock(buffer, 0, read, null, 0);
    await dst.WriteAsync(buffer.AsMemory(0, read), ct);
    bytesWritten += read;
}
sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

if (bytesWritten != chunk.Size)
    return ChunkResult.Failed($"got {bytesWritten} bytes, expected {chunk.Size}");

var actual = HashFormat.Format(sha.Hash!);
if (actual != chunk.Sha256)
    return ChunkResult.Failed($"hash mismatch: got {actual}, expected {chunk.Sha256}");

return ChunkResult.Success;
```

No re-read pass. The hash is computed from the same buffer being written.

### 4.2 Chunk Retry Policy

| Attempt | Behavior |
|---|---|
| 1 | Initial download |
| 2 | After 5s delay |
| 3 | After 30s delay |
| 4+ | Stop. Mark transfer failed. Operator-message warning. |

Per-chunk failure count tracked in `ChunkState.FailureCount`. Resets to 0 when the chunk eventually verifies.

If three consecutive chunks fail (or any single chunk fails three times), the transfer aborts and reports `TransferFailed`. The state machine treats this normally (back to `Queued` for retry after backoff). On the next attempt, the verified-chunks list is preserved; only the failing chunks (with their failure counts retained) are re-attempted.

### 4.3 Final Merkle-Root Check

After all chunks report verified, the engine computes:

```csharp
private static string ComputeMerkleRoot(IReadOnlyList<ChunkEntry> chunks)
{
    using var sha = SHA256.Create();
    foreach (var c in chunks)
    {
        var bytes = HashFormat.HexToBytes(c.Sha256);   // 32 raw bytes
        sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
    }
    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
    return HashFormat.Format(sha.Hash!);
}
```

This is the same calculation the publish CLI did in Phase 1. The result must match `manifest.groupHash`.

A mismatch here, given all per-chunk hashes already matched, would imply manifest corruption. Treat as a hard failure and surface to operator.

### 4.4 What If a Chunk's Hash Persistently Fails

Most likely cause: corrupted bytes in the master's pull cache. The agent's retry loop will keep getting the same wrong bytes.

Recovery sequence:

1. Agent retries 3 times, fails each.
2. Engine reports `TransferFailed` with detail "chunk N persistently failed: expected X, got Y".
3. State machine moves to `TransferFailed`, after retry attempts moves to terminal Failed.
4. Operator-message warning written: "Persistent chunk failure on agent SIM-03 for bundle B v42 chunk 47. Consider purging master cache and retrying."
5. Operator runs `POST /api/cache/evict?bundleId=B&version=v42` (Phase 11 endpoint; in Phase 7 the operator manually deletes `cache/bundles/B/v42/` on the master).
6. Operator clicks Retry on the failed intent.
7. Agent re-issues GET; master's coordinator sees `NotCached`, re-fills from NAS, serves fresh bytes.
8. Agent's chunk verification succeeds this time.

The `Phase 7 — Open Questions` section asks whether to add a `POST /api/cache/evict` endpoint now (small, useful) or wait for Phase 11.

---

## 5. State Machine Updates

### 5.1 Where the Chunked Engine Fits

The Phase 4 state machine's `Transferring → Transferred → Verifying → Staged` chain is unchanged. The chunked engine's per-chunk verification happens *during* `Transferring`. By the time the engine returns success, all chunks are already verified.

The agent's runner does only a residual check in `Verifying` for raw bundles: the Merkle-root comparison (cheap, in-memory). It doesn't re-read the file.

### 5.2 Engine Selection

```csharp
private ITransferEngine SelectEngine(BundleManifest manifest)
{
    return manifest.Container switch
    {
        ContainerKind.Zip  => _directHttpEngine,
        ContainerKind.None => _chunkedHugeFileEngine,
        _                  => throw new NotSupportedException($"Unknown container: {manifest.Container}")
    };
}
```

Selection at the start of each `Stage` command. No other state machine code changes.

### 5.3 No New States

`Transferring`, `Transferred`, `Verifying`, `Staged` semantics are unchanged. Internally the chunked engine does more work, but the visible state vocabulary is identical to Phase 4.

The state machine's `ReportStatus(Transferring, progressPct)` carries chunk-aggregated progress: `progressPct = verifiedChunks * 100 / totalChunks`.

---

## 6. Local Storage and SQLite

### 6.1 New Table

```sql
CREATE TABLE ChunkState (
    BundleId       TEXT    NOT NULL,
    Version        TEXT    NOT NULL,
    ChunkIndex     INTEGER NOT NULL,
    Verified       INTEGER NOT NULL DEFAULT 0,    -- 0 or 1
    LastAttemptAt  TEXT,
    FailureCount   INTEGER NOT NULL DEFAULT 0,
    BytesAttempted INTEGER NOT NULL DEFAULT 0,    -- diagnostics; size successfully written before failure
    PRIMARY KEY (BundleId, Version, ChunkIndex)
);

CREATE INDEX IX_ChunkState_Bundle ON ChunkState(BundleId, Version);
```

The engine's first action on starting a transfer is a single SELECT to load all rows for `(bundleId, version)` into memory. With 8,000 chunks per bundle, the result set is ~600 KB and loads in milliseconds.

Updates happen as each chunk completes — single-row UPDATE/INSERT, no batching needed at this scale.

### 6.2 Local File Layout

```
{DataRoot}/
  staging/
    {bundleId}/
      {version}/
        {filename}            <-- pre-allocated, partial during transfer
  versions/
    {bundleId}/
      {version}/
        manifest.json
        {filename}            <-- moved from staging after Staged
```

For raw bundles, there is no `extracted/` directory (no extraction step).

After `Verifying → Staged`, the agent moves the file from staging to `versions/`:

```csharp
File.Move(
    Path.Combine(stagingDir, manifest.File!.Name),
    Path.Combine(versionDir, manifest.File!.Name));
```

`ChunkState` rows are kept for the version (useful for future verification and forensics; small footprint per row). Cleanup is part of Phase 11 GC.

### 6.3 Restart Recovery

On agent restart with a transfer in flight:

1. Open `agent.db`.
2. `BundleState` shows `(bundleId, Transferring, targetVersion)`.
3. The engine is invoked on the next Stage replay (`Register` → `ReplayedCommands`).
4. Engine loads `ChunkState` rows for this `(bundleId, version)`.
5. Engine builds work list = chunks where `Verified = 0` OR no row exists.
6. Engine resumes.

Worst-case lost progress on hard crash: any chunks in flight at crash time. With 64 MB chunks, that's bounded.

### 6.4 Master / Relay Side: No Change

The master and relay caches operate exactly as in Phases 4–5. They serve the raw file via byte-range; they don't know or care about chunk boundaries. The cache is filled once per `(bundleId, version)` and serves arbitrary `Range` headers from the cached file.

This is a critical separation. Per-chunk integrity is the agent's responsibility. The transport layer (master/relay HTTP) is content-agnostic.

---

## 7. Code Sketches

### 7.1 The Engine

```csharp
public sealed class ChunkedHugeFileEngine : ITransferEngine
{
    public string MethodId => "ChunkedHugeFile";

    private readonly HttpClient _http;
    private readonly IChunkStateRepository _chunkState;
    private readonly ChunkedHugeFileOptions _options;
    private readonly ILogger<ChunkedHugeFileEngine> _log;

    public async Task<TransferResult> ExecuteAsync(
        TransferJob job,
        BundleManifest manifest,
        IProgress<TransferProgress> progress,
        CancellationToken ct)
    {
        if (manifest.Container != ContainerKind.None || manifest.Chunks is null)
            return TransferResult.Failure("Engine requires raw container with chunks");

        var stagingPath = Path.Combine(job.StagingPath, manifest.File!.Name);
        Directory.CreateDirectory(Path.GetDirectoryName(stagingPath)!);

        // Pre-allocate
        using (var f = new FileStream(stagingPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite))
        {
            if (f.Length != manifest.File.Size)
                f.SetLength(manifest.File.Size);
        }

        // Load chunk state
        var verified = await _chunkState.GetVerifiedSetAsync(job.BundleId, job.Version, ct);
        var workList = manifest.Chunks!.Where(c => !verified.Contains(c.Index)).ToList();

        _log.LogInformation("Resuming chunked transfer: {Verified}/{Total} chunks already verified, downloading {Pending}",
            verified.Count, manifest.Chunks.Count, workList.Count);

        // Drain work list with bounded concurrency
        using var sem = new SemaphoreSlim(_options.MaxParallelChunks);
        var totalChunks = manifest.Chunks.Count;
        var completedChunks = verified.Count;

        var tasks = workList.Select(async chunk =>
        {
            await sem.WaitAsync(ct);
            try
            {
                var result = await DownloadAndVerifyChunkAsync(job, manifest, stagingPath, chunk, ct);
                if (!result.Success)
                    throw new ChunkFailedException(chunk.Index, result.ErrorDetail!);

                await _chunkState.MarkVerifiedAsync(job.BundleId, job.Version, chunk.Index, ct);

                var done = Interlocked.Increment(ref completedChunks);
                progress.Report(new TransferProgress(
                    bytesDownloaded: (long)done * (manifest.Chunks!.Count == 1 ? manifest.File.Size : manifest.Chunks![0].Size),
                    bytesTotal: manifest.File.Size,
                    percentComplete: 100 * done / totalChunks));
            }
            finally { sem.Release(); }
        }).ToList();

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (ChunkFailedException ex)
        {
            return TransferResult.Failure($"Chunk {ex.ChunkIndex} failed: {ex.Reason}");
        }

        // Final Merkle root check
        var computedRoot = ComputeMerkleRoot(manifest.Chunks);
        if (computedRoot != manifest.GroupHash)
            return TransferResult.Failure($"groupHash mismatch: computed {computedRoot}, expected {manifest.GroupHash}");

        return TransferResult.Success(manifest.File.Size);
    }

    private async Task<ChunkResult> DownloadAndVerifyChunkAsync(
        TransferJob job, BundleManifest manifest, string stagingPath, ChunkEntry chunk, CancellationToken ct)
    {
        var maxAttempts = _options.MaxChunkAttempts;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var result = await TryDownloadAndVerifyAsync(job, chunk, stagingPath, ct);
                if (result.Success) return result;

                _log.LogWarning("Chunk {Idx} attempt {Attempt}/{Max} failed: {Reason}",
                    chunk.Index, attempt, maxAttempts, result.ErrorDetail);

                await _chunkState.IncrementFailureAsync(job.BundleId, job.Version, chunk.Index, ct);
                if (attempt < maxAttempts) await Task.Delay(BackoffFor(attempt), ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "Chunk {Idx} attempt {Attempt} exception", chunk.Index, attempt);
                if (attempt < maxAttempts) await Task.Delay(BackoffFor(attempt), ct);
            }
        }
        return ChunkResult.Failed($"exhausted {maxAttempts} attempts");
    }

    private async Task<ChunkResult> TryDownloadAndVerifyAsync(
        TransferJob job, ChunkEntry chunk, string stagingPath, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{job.SourceBaseUrl}/content/bundles/{job.BundleId}/{job.Version}/{job.FileName}");
        request.Headers.Range = new RangeHeaderValue(chunk.Offset, chunk.Offset + chunk.Size - 1);

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.PartialContent)
            return ChunkResult.Failed($"expected 206, got {(int)response.StatusCode}");

        using var sha = SHA256.Create();
        await using var src = await response.Content.ReadAsStreamAsync(ct);
        await using var dst = new FileStream(stagingPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        dst.Seek(chunk.Offset, SeekOrigin.Begin);

        var buffer = new byte[_options.BufferSizeBytes];
        long bytesWritten = 0;
        int read;
        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            if (bytesWritten + read > chunk.Size)
                return ChunkResult.Failed("server returned excess bytes");
            sha.TransformBlock(buffer, 0, read, null, 0);
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            bytesWritten += read;
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

        if (bytesWritten != chunk.Size)
            return ChunkResult.Failed($"got {bytesWritten} bytes, expected {chunk.Size}");

        var actual = HashFormat.Format(sha.Hash!);
        if (actual != chunk.Sha256)
            return ChunkResult.Failed($"hash mismatch: got {actual}, expected {chunk.Sha256}");

        return ChunkResult.Success;
    }

    private static TimeSpan BackoffFor(int attempt) => attempt switch
    {
        1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromMinutes(2)
    };

    private static string ComputeMerkleRoot(IReadOnlyList<ChunkEntry> chunks)
    {
        using var sha = SHA256.Create();
        foreach (var c in chunks)
        {
            var raw = HashFormat.HexToBytes(c.Sha256);
            sha.TransformBlock(raw, 0, raw.Length, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return HashFormat.Format(sha.Hash!);
    }
}

public sealed record ChunkResult(bool Success, string? ErrorDetail)
{
    public static ChunkResult Success { get; } = new(true, null);
    public static ChunkResult Failed(string reason) => new(false, reason);
}

public sealed class ChunkFailedException : Exception
{
    public int ChunkIndex { get; }
    public string Reason { get; }
    public ChunkFailedException(int idx, string reason) : base($"Chunk {idx}: {reason}")
    {
        ChunkIndex = idx;
        Reason = reason;
    }
}
```

### 7.2 Chunk State Repository

```csharp
public interface IChunkStateRepository
{
    Task<HashSet<int>> GetVerifiedSetAsync(string bundleId, string version, CancellationToken ct);
    Task MarkVerifiedAsync(string bundleId, string version, int chunkIndex, CancellationToken ct);
    Task IncrementFailureAsync(string bundleId, string version, int chunkIndex, CancellationToken ct);
    Task ClearAsync(string bundleId, string version, CancellationToken ct);    // called when transfer completes
}

public sealed class ChunkStateRepository : IChunkStateRepository
{
    private readonly IDbConnectionFactory _factory;

    public async Task<HashSet<int>> GetVerifiedSetAsync(string bundleId, string version, CancellationToken ct)
    {
        using var conn = await _factory.OpenAsync(ct);
        var rows = await conn.QueryAsync<int>(@"
            SELECT ChunkIndex FROM ChunkState
            WHERE BundleId = @b AND Version = @v AND Verified = 1",
            new { b = bundleId, v = version });
        return rows.ToHashSet();
    }

    public async Task MarkVerifiedAsync(string bundleId, string version, int chunkIndex, CancellationToken ct)
    {
        using var conn = await _factory.OpenAsync(ct);
        await conn.ExecuteAsync(@"
            INSERT INTO ChunkState (BundleId, Version, ChunkIndex, Verified, LastAttemptAt, FailureCount)
            VALUES (@b, @v, @i, 1, @now, 0)
            ON CONFLICT(BundleId, Version, ChunkIndex)
              DO UPDATE SET Verified = 1, LastAttemptAt = @now",
            new { b = bundleId, v = version, i = chunkIndex, now = DateTimeOffset.UtcNow.ToString("O") });
    }

    // ... IncrementFailureAsync, ClearAsync similarly
}
```

### 7.3 State Machine Wiring

```csharp
private async Task HandleStageAsync(Command cmd, CancellationToken ct)
{
    // ... shared transitions through Queued ...

    var manifest = await ReadManifestAsync(cmd, ct);
    var engine = SelectEngine(manifest);

    await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Transferring, cmd.Version, ct);

    var progress = new Progress<TransferProgress>(p =>
        _ = _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Transferring, cmd.Version, p.PercentComplete));

    var stagingDir = _paths.StagingDir(cmd.BundleId!, cmd.Version!);
    var job = new TransferJob(
        JobId: Guid.NewGuid().ToString(),
        CommandId: cmd.CommandId,
        BundleId: cmd.BundleId!,
        Version: cmd.Version!,
        SourceBaseUrl: _slice.Current.DataSource.Url,
        FileName: manifest.Container == ContainerKind.Zip ? manifest.Archive!.Name : manifest.File!.Name,
        StagingPath: stagingDir);

    var result = await engine.ExecuteAsync(job, manifest, progress, ct);

    if (!result.Success)
    {
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.TransferFailed, cmd.Version, ct);
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, result.ErrorDetail));
        return;
    }

    // ... continue to Transferred / Verifying / Staged as before ...
}
```

`SelectEngine` returns the chunked engine for raw bundles, the DirectHttp engine for zip bundles. The state machine itself is engine-agnostic.

### 7.4 Verifying for Raw Bundles

For zip bundles, `Verifying` extracts and validates per-file hashes (Phase 4). For raw bundles, the work is much smaller — chunks are already verified during transfer. The runner does the final Merkle root check:

```csharp
private async Task HandleVerifyAsync(BundleManifest manifest, string stagingPath, CancellationToken ct)
{
    if (manifest.Container == ContainerKind.Zip)
        return await _extractVerifier.ExtractAndVerifyAsync(...);

    // Raw: chunks already verified; Merkle root checked inside engine.
    // Optionally: verify the manifest's chunks match the actual file size on disk.
    var info = new FileInfo(Path.Combine(stagingPath, manifest.File!.Name));
    if (info.Length != manifest.File.Size)
        return VerificationResult.Failed($"size mismatch: file {info.Length}, manifest {manifest.File.Size}");

    return VerificationResult.Success;
}
```

---

## 8. Configuration

### 8.1 Agent `agent.json`

```json
{
  "AgentId":    "SIM-03",
  "MasterUrl":  "http://master.local:8080",
  "DataRoot":   "C:/ProgramData/SyncAgent",
  "AppDataRoot": "C:/AppData",
  "Transfer": {
    "BufferSizeBytes":      1048576,
    "RequestTimeoutMinutes": 60,
    "MaxRetries":            3
  },
  "ChunkedHugeFile": {
    "MaxParallelChunks":    4,
    "MaxChunkAttempts":     3,
    "BufferSizeBytes":      1048576
  }
}
```

Defaults are sensible. `MaxParallelChunks: 4` matches `HttpClient.MaxConnectionsPerServer = 4` (Phase 4 config).

### 8.2 No New Master Configuration

The master's existing `Cache:` settings apply unchanged. Raw bundles flow through the cache exactly like zip bundles — the master never opens the file to inspect chunks.

---

## 9. Acceptance Tests

### 9.1 Happy Path

| Test | Pass condition |
|---|---|
| 1 GB raw bundle, single agent, master in same segment | All 16 chunks verified; file at versions/.../dataset.zip; state reaches Active |
| 100 GB raw bundle, 10 agents | All 10 reach Active; NAS sees 1 SMB read; relay sees 1 master pull (Phase 5 cascade still works) |
| 0.5 TB raw bundle, single agent | All ~8000 chunks verified over time; reaches Active |
| Smallest case: 1 chunk file (file smaller than chunk size) | Works; single Range request; verified |

### 9.2 Resume Cases

| Test | Pass condition |
|---|---|
| Kill agent network mid-transfer, restore after 30s | Resume from last verified chunk; no chunk re-downloaded; transfer completes |
| Hard-kill agent process at 50% complete | After restart, ChunkState shows ~50% verified; resume downloads only the rest |
| Master restart mid-transfer | Agent's GETs fail; engine retries; succeeds after master recovery; no chunk re-downloaded |
| Relay restart mid-transfer (Phase 5 failover) | Agent's slice flips to master; GETs to master succeed; resume continues |
| Agent restart mid-transfer with relay also offline | Both unavailable; transfer fails; agent waits; on relay recovery, slice flips back, resume continues |

### 9.3 Verification Cases

| Test | Pass condition |
|---|---|
| Corrupt single byte in master cache after fill, force agent re-download | Affected chunk fails; after 3 retries, transfer fails with operator warning |
| Operator deletes master cache entry; retries intent | Master refills from NAS; agent's retry succeeds |
| Manifest hash mismatch (publish CLI bug simulation) | Caught at Merkle-root check; transfer reports specific error |
| ChunkEntry size mismatch with server response | Chunk attempt reports excess/insufficient bytes; retries; fails after attempts |

### 9.4 Concurrency

| Test | Pass condition |
|---|---|
| MaxParallelChunks = 1 (sequential) | Works, slower; no race issues |
| MaxParallelChunks = 8 | Faster on slow links; no file corruption; all chunks at correct offsets |
| 10 agents in same segment each running parallel chunks | Relay handles aggregate connections; CPU and network use proportional |
| MaxParallelChunks = 32 (intentionally high) | Works; HttpClient connection pool caps somewhere; performance plateau |

### 9.5 Edge Cases

| Test | Pass condition |
|---|---|
| ChunkState rows pre-exist (e.g. from prior version) | Filtered correctly by (bundleId, version); no false skip |
| File size 0 (rejected at manifest validation in Phase 1) | Never reaches engine |
| Manifest chunks not contiguous (synthesized test) | Engine validates; refuses; reports error |
| File deleted from staging between agent restart and resume | Engine detects file missing; re-creates with SetLength; restarts download |

---

## 10. Implementation Sequence

1. **`IChunkStateRepository` + SQLite DAL.** Unit tests for CRUD.
2. **Migration: add `ChunkState` table** to existing agent.db. Tests verify migration on existing DB.
3. **`ChunkResult`, `ChunkFailedException`, helper records.**
4. **Per-chunk download function** (single `TryDownloadAndVerifyAsync`). Unit test with a stub HTTP server serving a known file.
5. **Sequential variant of engine** (`MaxParallelChunks = 1`) — confirms semantics. End-to-end test with a real 100 MB file.
6. **Parallel variant** with `SemaphoreSlim`. Tests for race-free writes at non-overlapping offsets.
7. **Merkle root verification** after all chunks. Unit test with intentionally bad manifest.
8. **Engine selection in state machine** based on `manifest.container`. Tests verify zip vs raw routing.
9. **Resume on agent restart.** Integration test: kill process mid-transfer, restart, observe resume from `ChunkState`.
10. **Resume across network failure.** Integration test using a proxy that severs the connection.
11. **Master/relay-agnostic transport.** Verify chunked engine works correctly whether `dataSource.url` is master or relay (Phase 5 cascade).
12. **Verification failures** — corrupt master cache; observe chunk failure / retry / terminal failure flow.
13. **Whole bundle lifecycle test** — publish 0.5 TB bundle, deploy, verify Active state, observe via operator UI.
14. **Cleanup** — Phase 11 will GC `ChunkState` rows; in Phase 7, rows persist indefinitely. Acceptable for now.

After step 13, Phase 7 is complete. Phase 8 (recordings) is the next thread and is independent of this engine.

---

## 11. Open Questions for Implementation

A few decisions:

- **`POST /api/cache/evict?bundleId=X&version=Y` endpoint**: needed for operator recovery when master cache is corrupted (§4.4). It's tiny — a handful of lines on the master. I'd suggest adding now even though it's nominally a Phase 11 concern. Confirm.

- **`ChunkState` retention**: rows persist indefinitely after transfer completes. With 8000 rows per 0.5 TB bundle and tens of bundles over months, the table can grow to a few MB. Manageable. Phase 11 GC can prune rows for evicted versions. Confirm OK.

- **`MaxParallelChunks` default of 4**: chosen for the typical case. Tell me if you'd prefer a different default — 2 for the conservative case, 8 for aggressive saturation of bandwidth-delay product.

- **Per-chunk hash on master cache fill**: I deliberately omitted this (§4.4 rationale). Master pulls raw file as-is from NAS, trusts NAS integrity, lets agent catch corruption per-chunk. Alternative would be to compute per-chunk hashes during master fill and refuse to cache a chunk that doesn't match. More work on master side; catches corruption earlier; deferred for now. Confirm preferred direction.

- **Concurrent chunk write strategy** (Approach B from §3.4): multiple FileStreams writing non-overlapping ranges to the same file. Works on NTFS. If you're targeting other filesystems (ReFS, network shares mounted at staging dir), this assumption may need revisiting. My default: NTFS local disk; document the constraint.

- **`maxChunkAttempts` of 3**: matches `DirectHttp` retries. Same trade-off (give up vs. keep trying). Set higher (5–10) for transient-failure-heavy environments. Confirm.

These are minor; flag preferences and the build can proceed.
