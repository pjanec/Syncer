# Phase 4 Detailed Design
## DirectHttp Transfer, Master Pull Cache, Zip Extraction

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–3 Designs*
*Targets `Phase 4` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 4 Adds On Top of Phase 3

Phase 2's stub transfer (single HTTP GET, no resume) is replaced with the real `DirectHttp` engine. A pull cache appears on the master, mediating between the NAS and HTTP-serving downstream. Zip extraction and per-file verification move out of the activator into the staging pipeline, where they belong.

Deliverables:

1. **Master pull cache** — on-disk store of bundle bytes the master has fetched from NAS. Sits between NAS (SMB or local FS) and the data plane HTTP endpoint. Sentinel-based atomicity (no `bundles/{id}/{version}/` exists in cache unless complete).
2. **`DirectHttp` transfer engine on the agent** — proper HTTP semantics with byte-range resume, configurable timeouts, retry policy, and progress reporting.
3. **Stream-extract-verify pipeline** — agent extracts zip while computing per-file hashes, refusing the staged version on the first mismatch. Single pass over the bytes.
4. **Master data plane upgraded** — concurrent-request coalescing (multiple simultaneous requests for the same uncached version queue behind one fill); byte-range serving from cache.
5. **End-to-end on a single segment** — the master's segment, with no relay involvement. Agents in other segments may still connect and receive intents, but they pull from the master over whatever network path is available (no segment-relay optimisation yet).

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Per-segment relay agents serving downstream traffic | Phase 5 |
| Cooperative safe-window activation | Phase 6 |
| Chunked huge-file transfer with multi-chunk parallelism | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit and automated rollback | Phase 9 |
| Auto-deploy on publish, fleet sync window | Phase 10 |
| Garbage collection of cache, staging, installed versions | Phase 11 |

In Phase 4 the agent's slice (from Phase 3) declares `dataSource.type: "Master"` for every agent regardless of segment. Phase 5 introduces `"Relay"` for non-master-segment agents.

For huge ChunkedHugeFile bundles (single files up to ~0.5 TB) Phase 4 will *function* — the cache fills the file once, the agent downloads it once — but resume is per-byte-range only (no chunk-level parallelism or chunk-level retry granularity). Phase 7 brings the proper chunked engine.

### 1.3 Definition of Done

After Phase 4 an operator can:

- Publish a zipped bundle via the Phase 1 CLI, deploy it to 10 agents in the master segment, and watch all 10 transfer via real HTTP with progress visible in the operator UI
- Kill an agent's network mid-transfer, restore connectivity, and see the agent resume from where it left off (no full re-download)
- Kill the master mid-cache-fill, restart it, and see the next agent request trigger a fresh fill (no half-cached file served)
- Watch the master cache fill once and serve 10 concurrent agents from the cached bytes (NAS sees 1 SMB session, not 10)
- See per-file hash failures detected and reported clearly (corruption stops at the agent, never reaches `Active`)

---

## 2. Master Pull Cache

### 2.1 Purpose

The cache sits between the NAS (slow, SMB-limited) and the data-plane HTTP endpoint (fast, fan-out). It gives Phase 4 three properties:

1. **Single NAS read per bundle version**, regardless of how many agents request it.
2. **Atomicity**: agents never see a partial cache entry. Either the version is fully cached or it's not visible in the cache at all.
3. **Concurrent fan-out**: many simultaneous agents pull from the cached copy in parallel, served by Kestrel's static-file pipeline.

### 2.2 Directory Layout

```
{CacheRoot}/                                       configurable, default C:\ProgramData\SyncMaster\cache
  bundles/
    {bundleId}/
      {version}/                                   present only when fully cached
        manifest.json
        bundle.zip                                 (zip-container bundles)
        {filename}                                 (raw bundles, name from manifest.file.name)
        .nas-reads.json                            sidecar: { upstreamKind: "Nas", upstreamReadCount: N }
  _fill/
    {bundleId}/
      {version}/                                   in-progress fills (atomic-renamed on completion)
        ...
  _trash/
    {timestamp}-{bundleId}-{version}/              evicted entries kept briefly
```

The presence of `bundles/{bundleId}/{version}/` implies "fully cached and ready to serve." No sentinel file is needed inside the directory because the directory's *existence* is itself the sentinel — the atomic `Directory.Move` from `_fill/{...}/` to `bundles/{...}/` is the commit step.

The `.nas-reads.json` sidecar records how many times this cache entry has been filled from upstream. For Phase 4 with only the master cache, `upstreamKind` is always `"Nas"`. The counter is incremented atomically each time a successful fill completes. Persisted alongside the bundle content so the counter survives master restart. The sidecar exists for two reasons:

- **CAL invariant verification**: across the lifetime of a cache entry, `upstreamReadCount == 1` for almost all entries (cache fills once, then serves many downstream reads). A counter > 1 indicates an eviction-and-refill cycle or a Phase 5 cascade fan-in. The system's CAL property (master is the only SMB client) is verifiable by inspecting these counters.
- **Phase 5 generalization**: when relays appear in Phase 5, this sidecar becomes `.upstream-reads.json` and `upstreamKind` distinguishes `"Nas"` (master fills from NAS) from `"Master"` (relay fills from master). Same shape, generalized name.

### 2.3 Fill State Machine

```
NotCached  ── fill request ──>  Filling  ── success ──>  Cached
                                  │
                                  └─ failure ──>  NotCached  (with retry counter)
```

The cache coordinator holds the state for each `(bundleId, version)` pair in memory:

```csharp
public enum CacheFillState { NotCached, Filling, Cached, Failed }

public sealed record CacheEntry(
    string BundleId,
    string Version,
    CacheFillState State,
    long? BytesTotal,
    long BytesPulled,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    Task<CacheResult> FillTask,        // shared by all waiters during Filling
    int FailedAttempts);
```

On master startup:
- Scan `bundles/` directory — every `{bundleId}/{version}/` directory present is `Cached`
- Anything in `_fill/` is leftover from a crash — clean up on startup
- Anything in `_trash/` older than 24h is cleaned up on startup; younger entries left alone

### 2.4 Fill Operation

```
fill(bundleId, version):
  1. acquire entry lock for (bundleId, version)
  2. if state == Cached: release lock, return success
  3. if state == Filling: release lock, await existing FillTask
  4. set state = Filling, set FillTask = new TCS, release lock
  5. perform fill:
     a. mkdir _fill/{bundleId}/{version}/
     b. resolve NAS source path (uncPath or localPath)
     c. copy manifest.json from NAS to _fill/.../manifest.json
     d. read manifest, determine archive or raw file
     e. copy bundle.zip (or raw file) from NAS to _fill/.../
        - block copy with progress reporting
        - SMB connection reused if open; otherwise opened on demand
        - bytes pulled tracked for ReportStatus-equivalent metrics
     f. verify on-disk archive.sha256 matches manifest.archive.sha256
        (or for raw: skip whole-file hash; chunk-level verification is the agent's job)
     g. atomic rename _fill/{bundleId}/{version}/ → bundles/{bundleId}/{version}/
     h. set state = Cached, complete FillTask
  6. on any failure:
     - cleanup _fill/{bundleId}/{version}/
     - set state = Failed, increment FailedAttempts, FillTask faults
     - if FailedAttempts < MaxFillRetries: schedule retry
     - else: enqueue OperatorMessage and leave state = Failed
```

Step (e)'s block copy uses `FileStream` async APIs with a generous buffer (e.g. 4 MB). On Windows, when source and destination are on the same volume, `File.Copy` is fastest; for cross-volume / SMB paths, manual buffered stream copy is used.

### 2.5 Concurrent Fill Coordination

When the second agent requests an uncached version while a fill is in flight, the coordinator returns the same `FillTask`. Both await the same operation. When the task completes, both proceed to serve. No double-fill ever happens for a given `(bundleId, version)`.

A global semaphore limits parallel fills:

```csharp
private readonly SemaphoreSlim _fillSlots;   // capacity = config.Cache.MaxConcurrentFills, default 4
```

This caps NAS pressure during a burst of new-version requests. The semaphore is acquired before step (5) and released after step (5h) or on failure.

### 2.6 Failure Retry Policy

| Attempt | Delay before retry |
|---|---|
| 1 (initial) | — |
| 2 | 5 seconds |
| 3 | 30 seconds |
| 4+ | 5 minutes, then state stays `Failed` |

When state is `Failed`, agent requests for that version return HTTP 503 with `Retry-After: 300`. The agent's state machine treats this as `TransferFailed → Queued` with its own backoff.

On master restart, `FailedAttempts` resets to 0.

### 2.7 Atomicity Guarantees

- The cache's `bundles/{bundleId}/{version}/` directory either contains a complete, validated copy or doesn't exist at all.
- The atomic `Directory.Move` from `_fill/` to `bundles/` is the commit point. Before it, no observer treats the version as cached.
- If the master crashes during step (5a)–(5g), `_fill/` is left in an inconsistent state. Master startup cleans up `_fill/` entirely. Any fill that was in flight is forgotten; the next agent request restarts it.
- `_fill/` and `bundles/` must be on the same volume for the rename to be atomic. The cache root validates this at startup.

### 2.8 Cache Skip for Master-Co-Located NAS (Optional Optimization)

When the master is co-located with the NAS and `nasRoot` resolves to a local path, fill is just a local file copy — typically fast (single-digit GB/s). The cache is still useful because:

- It decouples the cache layout from the NAS layout (publish-gate semantics live on NAS; cache layout serves HTTP)
- It allows the master to serve files even if NAS becomes briefly unavailable
- Phase 5 relays will pull from the cache regardless

Phase 4 does **not** implement a "skip cache when local" optimisation. Every served file goes through the cache. Tell me if you'd want this skip behind a config flag.

---

## 3. Master Data Plane

### 3.1 Endpoint Behaviour

```
GET /content/bundles/{bundleId}/{version}/{*path}

Resolution steps:
  1. Look up CacheEntry for (bundleId, version).
     - State Cached:     proceed to step 2.
     - State Filling:    await FillTask completion; on success proceed to step 2; on failure return 503.
     - State NotCached:  trigger fill; await; on success proceed; on failure return 503.
     - State Failed:     return 503 with Retry-After.
  2. Resolve path within {CacheRoot}/bundles/{bundleId}/{version}/.
  3. If file not found, 404.
  4. Stream via Results.File(path, enableRangeProcessing: true).
```

A request for `/content/bundles/{bundleId}/{version}/manifest.json` triggers fill if needed — same coordinator handles it. The manifest is part of the cache entry; serving the manifest implies the cache entry exists.

### 3.2 Byte-Range Support

ASP.NET Core's `Results.File(path, contentType, enableRangeProcessing: true)` handles RFC 7233 byte-range requests natively:

```http
GET /content/bundles/TerrainTextures/v42/bundle.zip HTTP/1.1
Range: bytes=536870912-

HTTP/1.1 206 Partial Content
Content-Type: application/octet-stream
Content-Range: bytes 536870912-1073741823/1073741824
Content-Length: 536870912
ETag: "sha256-7a2f..."
Accept-Ranges: bytes
```

`ETag` is derived from the manifest's `archive.sha256` (or `file.sha256` for raw bundles); stable across master restarts because it's content-addressed.

### 3.3 Concurrent Request Fan-Out

Once a version is `Cached`, requests are independent: Kestrel's static-file pipeline streams the same file to N parallel clients. The OS file cache helps; for very hot files, kernel-level read-ahead handles concurrency efficiently.

Phase 4 imposes no per-version concurrency limit on serving. Phase 5 may revisit when relays appear.

### 3.4 Cache Status Endpoint (Operator Visibility)

```
GET /api/cache/status

Response (200):
{
  "cacheRoot":  "C:\\ProgramData\\SyncMaster\\cache",
  "diskFreeGB": 423,
  "diskTotalGB": 1024,
  "entries": [
    { "bundleId": "TerrainTextures", "version": "v42", "state": "Cached",
      "bytesTotal": 1073741824, "completedAt": "2026-05-17T10:00:00Z" },
    { "bundleId": "AITables",       "version": "v18", "state": "Filling",
      "bytesTotal": 524288, "bytesPulled": 262144, "startedAt": "2026-05-17T12:01:00Z" }
  ]
}
```

This is read-only and informational. Eviction control is a Phase 11 concern.

### 3.5 Operator-Triggered Cache Eviction

For Phase 4, **one** narrow eviction control exists for recovery scenarios — an operator endpoint that explicitly evicts a single `(bundleId, version)` from the master cache. This is not GC (Phase 11) but a forensic / recovery tool: if a cache entry is suspected corrupt, the operator evicts it; the next request refills from NAS.

```
POST /api/cache/evict
{
  "bundleId": "TerrainTextures",
  "version":  "v42"
}

200 OK
{ "evicted": true, "bytesReclaimed": 1073741824 }

404 if entry not present
409 if entry currently has active reads
```

The eviction is synchronous: the cache directory is moved to `_trash/{ts}-{bundleId}-{version}/` and removed from the cache coordinator's index before the response returns. Active reads (in-flight HTTP responses) block the eviction with 409 — operator retries after readers drain.

### 3.6 Operator-Triggered Verification

A second narrow operator endpoint allows re-verification of an Active bundle against its manifest without forcing a redeployment:

```
POST /api/verify
{
  "agentId":  "SIM-03",
  "bundleId": "TerrainTextures",
  "version":  "v42",
  "level":    3
}

202 Accepted
{ "intentId": "verify-..." }
```

This creates a `Verify` intent that the agent processes: it walks the currently-extracted version directory, recomputes per-file hashes, and reports `Success` or `Failed` with details. Used after suspected disk corruption or when investigating a deployment that "looks active but the app reports missing assets." The operator queries the resulting intent via standard `GET /api/intents/{id}`.

---

## 4. DirectHttp Transfer Engine

### 4.1 Interface (Unchanged from Phase 2)

The `ITransferEngine` interface is the same. The Phase 4 implementation replaces the Phase 2 stub:

```csharp
public sealed class DirectHttpEngine : ITransferEngine
{
    public string MethodId => "DirectHttp";

    private readonly HttpClient _http;
    private readonly DirectHttpOptions _options;
    private readonly ILogger<DirectHttpEngine> _log;

    public async Task<TransferResult> ExecuteAsync(
        TransferJob job,
        BundleManifest manifest,
        IProgress<TransferProgress> progress,
        CancellationToken ct) { /* §4.3 */ }
}

public sealed record DirectHttpOptions(
    int BufferSizeBytes = 1 << 20,      // 1 MB
    TimeSpan RequestTimeout = default,  // default 30 minutes (huge files)
    TimeSpan ReadTimeout = default,     // default 60 seconds
    int MaxConnectionsPerServer = 4);
```

The `HttpClient` is a singleton, configured via `IHttpClientFactory` with a Kestrel-friendly handler:

```csharp
services.AddHttpClient<DirectHttpEngine>(c =>
{
    c.Timeout = TimeSpan.FromMinutes(30);
})
.ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
{
    PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    MaxConnectionsPerServer = 4,
    EnableMultipleHttp2Connections = true,
    AutomaticDecompression = DecompressionMethods.None,   // bundles already compressed
});
```

### 4.2 Resume Semantics

The agent tracks bytes received in `TransferJob.BytesDownloaded` (already in the SQLite schema from Phase 2). On transfer start:

- If `BytesDownloaded > 0` and the file at `StagingPath` exists and has size matching `BytesDownloaded`, agent sends `Range: bytes={BytesDownloaded}-`
- Otherwise agent sends no Range header (full download from scratch)

On 200 response, agent overwrites the staging file from byte 0.
On 206 response, agent appends from current EOF.
On 416 response (range not satisfiable, usually because cache changed), agent deletes the staging file and restarts from scratch.

### 4.3 Transfer Implementation

```csharp
public async Task<TransferResult> ExecuteAsync(
    TransferJob job,
    BundleManifest manifest,
    IProgress<TransferProgress> progress,
    CancellationToken ct)
{
    var staging = new FileInfo(job.StagingPath);
    var existingSize = staging.Exists ? staging.Length : 0;
    var resume = existingSize > 0 && existingSize == job.BytesDownloaded;

    using var request = new HttpRequestMessage(HttpMethod.Get, job.SourceUrl);
    if (resume) request.Headers.Range = new RangeHeaderValue(existingSize, null);

    using var response = await _http.SendAsync(request,
        HttpCompletionOption.ResponseHeadersRead, ct);

    if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
    {
        staging.Delete();
        return new TransferResult(false, 0, "Range not satisfiable; staging cleared");
    }
    if (!response.IsSuccessStatusCode)
        return new TransferResult(false, 0, $"HTTP {(int)response.StatusCode}");

    var contentLength = response.Content.Headers.ContentLength;
    var total = resume ? existingSize + contentLength : contentLength;

    Directory.CreateDirectory(staging.DirectoryName!);
    var mode = resume ? FileMode.Append : FileMode.Create;
    await using var dst = new FileStream(staging.FullName, mode,
        FileAccess.Write, FileShare.None, _options.BufferSizeBytes, useAsync: true);
    await using var src = await response.Content.ReadAsStreamAsync(ct);

    var buffer = new byte[_options.BufferSizeBytes];
    long pulled = existingSize;
    int read;
    var lastReport = Stopwatch.StartNew();

    while ((read = await src.ReadAsync(buffer, ct)) > 0)
    {
        await dst.WriteAsync(buffer.AsMemory(0, read), ct);
        pulled += read;

        if (lastReport.Elapsed >= TimeSpan.FromMilliseconds(500))
        {
            progress.Report(new TransferProgress(pulled, total));
            lastReport.Restart();
        }
    }
    await dst.FlushAsync(ct);

    progress.Report(new TransferProgress(pulled, total));
    return new TransferResult(true, pulled - existingSize, null);
}
```

The progress callback is throttled to every 500 ms to avoid spamming SignalR. The state machine runner does its own 5%-or-2s throttle on top.

### 4.4 Error Categories

| HTTP / IO outcome | Treated as |
|---|---|
| 200 / 206 success | Success |
| 404 | Permanent fail; do not retry; record in operator queue |
| 503 with Retry-After | Transient; honour Retry-After; retry up to N times |
| 5xx other | Transient; retry with backoff |
| 416 Range Not Satisfiable | Stale local file; delete staging, restart |
| `IOException` mid-stream | Transient; retry |
| `TaskCanceledException` (timeout) | Transient; retry |
| `OperationCanceledException` (caller cancelled) | Abort; no retry |

Retries are managed by the state machine, not the engine. The engine reports `TransferResult(Success: false, ErrorDetail: ...)` and the runner decides whether to re-queue.

### 4.5 Manifest Fetch

The manifest is small (KB range). Fetched via a separate GET before the bundle.zip / raw-file fetch:

```csharp
private async Task<BundleManifest> FetchManifestAsync(string sourceBase, CancellationToken ct)
{
    var manifestUrl = $"{sourceBase}/manifest.json";
    using var response = await _http.GetAsync(manifestUrl, ct);
    response.EnsureSuccessStatusCode();
    var bytes = await response.Content.ReadAsByteArrayAsync(ct);
    return ManifestSerializer.Deserialize(bytes);
}
```

The agent compares the fetched manifest against any locally cached copy (under `agent/manifests/{bundleId}/{version}.json`) and caches it for restart resilience. If the agent restarts mid-transfer, the manifest is already on disk.

---

## 5. Zip Extraction with Per-File Verification

### 5.1 Stream-Extract-Verify

Phase 2 verified per-file hashes by re-reading every file after extraction. Phase 4 hashes each file's bytes as they are written during extraction — a single pass.

```csharp
public sealed class ZipExtractVerifier
{
    public async Task<VerificationResult> ExtractAndVerifyAsync(
        string zipPath,
        BundleManifest manifest,
        string targetDir,
        IProgress<ExtractionProgress> progress,
        CancellationToken ct)
    {
        // 1. Verify the zip's overall hash first (fail fast on transport corruption)
        var actualZipHash = await ComputeFileSha256Async(zipPath, ct);
        if (actualZipHash != manifest.Archive!.Sha256)
            return VerificationResult.Failed(
                $"Zip hash mismatch: expected {manifest.Archive.Sha256}, got {actualZipHash}");

        Directory.CreateDirectory(targetDir);

        // 2. Open the zip and extract each entry, hashing on the fly
        using var archive = ZipFile.OpenRead(zipPath);
        var manifestByPath = manifest.Files!.ToDictionary(f => f.RelativePath, StringComparer.Ordinal);

        if (archive.Entries.Count != manifest.Files.Count)
            return VerificationResult.Failed(
                $"Zip entry count {archive.Entries.Count} != manifest fileCount {manifest.Files.Count}");

        var extracted = 0;
        var totalBytes = manifest.Files.Sum(f => f.Size);
        long bytesWritten = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (!manifestByPath.TryGetValue(entry.FullName, out var fileEntry))
                return VerificationResult.Failed($"Entry {entry.FullName} not in manifest");

            var destPath = Path.Combine(targetDir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            // Stream-copy with hash accumulation
            using var sha = SHA256.Create();
            await using var srcStream = entry.Open();
            await using var dstStream = File.Create(destPath);

            var buffer = new byte[1 << 20];
            int read;
            while ((read = await srcStream.ReadAsync(buffer, ct)) > 0)
            {
                sha.TransformBlock(buffer, 0, read, null, 0);
                await dstStream.WriteAsync(buffer.AsMemory(0, read), ct);
                bytesWritten += read;
            }
            sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);

            var actualHash = HashFormat.Format(sha.Hash!);
            if (actualHash != fileEntry.Hash)
                return VerificationResult.Failed(
                    $"File {entry.FullName}: expected {fileEntry.Hash}, got {actualHash}");

            extracted++;
            if (extracted % 100 == 0 || extracted == archive.Entries.Count)
                progress.Report(new ExtractionProgress(extracted, archive.Entries.Count, bytesWritten, totalBytes));
        }

        return VerificationResult.Success;
    }
}
```

### 5.2 Failure Handling

On any per-file hash mismatch, extraction halts. The partially extracted `targetDir` is left intact for forensics but is not considered a valid staging — the state machine transitions to `VerificationFailed`. The runner moves staging to `_failed/` and clears it; on retry, the transfer starts fresh.

For raw (`ChunkedHugeFile`) bundles, no extraction is performed. The raw file is verified via the manifest's `chunks[].sha256` once Phase 7 is in. In Phase 4, raw bundle verification reads each chunk sequentially and compares against `chunks[].sha256` — slow but correct. This is a Phase-4-acceptable approach until Phase 7 introduces parallel chunked verification.

### 5.3 Updated Local Layout

```
{DataRoot}/
  staging/
    {bundleId}/
      {version}/
        bundle.zip              (or raw file)        downloaded but not yet verified
  versions/
    {bundleId}/
      {version}/
        manifest.json
        bundle.zip              (kept for re-extraction if needed)
        extracted/              extracted contents, verified
          ...
  active/
    {bundleId}/  →  versions/{bundleId}/{version}/extracted   (junction)
```

After extraction succeeds:
- staging/{bundleId}/{version}/bundle.zip → versions/{bundleId}/{version}/bundle.zip (move)
- versions/{bundleId}/{version}/extracted/  already populated by the extractor
- manifest.json copied alongside

Keeping `bundle.zip` after extraction is intentional: if the consumer somehow corrupts `extracted/`, the agent can re-extract from the local zip without re-downloading. Costs disk space; Phase 11 GC can remove zips for non-active versions.

For raw bundles, there is no extraction. The raw file lives at `versions/{bundleId}/{version}/{filename}`.

---

## 6. Agent State Machine Updates

### 6.1 Changes From Phase 2

Phase 2's pipeline:

```
Stage command:
  Queued → Transferring → Transferred → Verifying → Staged → ReadyToActivate
  (Verifying did per-file hash re-read)

Activate command:
  ReadyToActivate → Activating (extract zip + repoint junction) → Active
```

Phase 4's pipeline:

```
Stage command:
  Queued → Transferring → Transferred → Verifying → Staged → ReadyToActivate
  (Verifying does: zip hash check + stream-extract-verify)

Activate command:
  ReadyToActivate → Activating (just repoint junction, already extracted) → Active
```

The state names are unchanged. The work behind `Verifying` and `Activating` shifts.

### 6.2 Transition Triggers

| From | To | Trigger |
|---|---|---|
| `Unknown` / any | `Queued` | `ReceiveCommand(Stage)` for a version not currently Active |
| `Queued` | `Transferring` | Engine starts, opens HTTP request |
| `Transferring` | `Transferred` | Engine returns success |
| `Transferring` | `TransferFailed` | Engine returns failure |
| `Transferred` | `Verifying` | Automatic |
| `Verifying` | `Staged` | Zip hash matches + all per-file hashes match (or raw chunks match) |
| `Verifying` | `VerificationFailed` | Any mismatch |
| `Staged` | `ReadyToActivate` | Automatic |
| `ReadyToActivate` | `Activating` | `ReceiveCommand(Activate)` |
| `Activating` | `Active` | Junction repointed successfully |
| `Activating` | `ActivationFailed` | Junction operation failed |
| `TransferFailed` / `VerificationFailed` | `Queued` | Auto-retry with backoff (1s, 5s, 30s); after third, terminal |

### 6.3 Resume on Restart

Agent restart scenarios:

| Was in state | After restart |
|---|---|
| `Queued` | Re-issue transfer request |
| `Transferring` (partial file on disk) | Resume via Range header — see §4.2 |
| `Transferred` | Move forward to `Verifying` (zip is on disk, ready) |
| `Verifying` (partial extraction on disk) | Delete `versions/{bundleId}/{version}/extracted/` and re-extract from `staging/{...}/bundle.zip` |
| `Staged` / `ReadyToActivate` | Wait for Activate command |
| `Activating` | Re-attempt junction repoint (idempotent for already-pointed-correctly) |
| `Active` | Nothing to do |

The `TransferJob.BytesDownloaded` row in SQLite is updated every 500 ms during transfer. Worst-case loss on a hard crash is ~500 ms of progress.

---

## 7. Configuration Additions

### 7.1 Master `appsettings.json`

```json
{
  "Nas": {
    "UncPath":   "\\\\nas\\sync",
    "LocalPath": "D:/sync"
  },
  "Cache": {
    "Root":                    "C:/ProgramData/SyncMaster/cache",
    "MaxConcurrentFills":      4,
    "FillBufferSizeBytes":     4194304,
    "MaxFillRetries":          3,
    "TrashRetentionHours":     24
  },
  "Snapshot":  { ... },
  "SiteConfig": { ... }
}
```

`MaxConcurrentFills` caps how many parallel fills the master will run. Default 4. Tune per NAS bandwidth.

`MaxFillRetries` matches §2.6's schedule of 1+3 attempts.

### 7.2 Agent `agent.json`

No new fields strictly required — the slice from site config (Phase 3) carries `dataSource.url`. The agent's local config remains:

```json
{
  "AgentId":     "SIM-03",
  "MasterUrl":   "http://master.local:8080",
  "DataRoot":    "C:/ProgramData/SyncAgent",
  "AppDataRoot": "C:/AppData",
  "Transfer": {
    "BufferSizeBytes":      1048576,
    "RequestTimeoutMinutes": 30,
    "MaxRetries":            3
  }
}
```

`Transfer` block tunes the `DirectHttpEngine`. The defaults work; expose for advanced cases.

---

## 8. Code Sketches

### 8.1 Cache Coordinator

```csharp
public interface ICacheCoordinator
{
    Task<string> EnsureCachedAsync(string bundleId, string version, CancellationToken ct);
    CacheEntry? Get(string bundleId, string version);
    IReadOnlyList<CacheEntry> ListEntries();
}

public sealed class CacheCoordinator : ICacheCoordinator
{
    private readonly INasReader _nas;
    private readonly CacheOptions _opts;
    private readonly SemaphoreSlim _fillSlots;
    private readonly ConcurrentDictionary<(string, string), CacheEntryHandle> _entries = new();
    private readonly ILogger<CacheCoordinator> _log;

    public async Task<string> EnsureCachedAsync(string bundleId, string version, CancellationToken ct)
    {
        var key = (bundleId, version);
        var handle = _entries.GetOrAdd(key, _ => new CacheEntryHandle(bundleId, version));

        await using var _ = await handle.Lock.AcquireAsync(ct);

        if (handle.State == CacheFillState.Cached)
            return handle.CachedDirectory!;

        if (handle.State == CacheFillState.Filling)
        {
            // Another waiter is filling. Release the lock and await its task.
            var task = handle.FillTask!;
            return await task;          // throws if fill fails
        }

        // State is NotCached or Failed; start a new fill.
        handle.State = CacheFillState.Filling;
        var tcs = new TaskCompletionSource<string>();
        handle.FillTask = tcs.Task;

        _ = Task.Run(async () => await ExecuteFillAsync(handle, tcs, CancellationToken.None));

        return await tcs.Task;
    }

    private async Task ExecuteFillAsync(CacheEntryHandle handle, TaskCompletionSource<string> tcs, CancellationToken ct)
    {
        await _fillSlots.WaitAsync(ct);
        try
        {
            var fillDir = Path.Combine(_opts.Root, "_fill", handle.BundleId, handle.Version);
            var finalDir = Path.Combine(_opts.Root, "bundles", handle.BundleId, handle.Version);

            if (Directory.Exists(fillDir)) Directory.Delete(fillDir, true);
            Directory.CreateDirectory(fillDir);

            // Pull manifest
            await _nas.CopyAsync(
                _nas.ManifestPath(handle.BundleId, handle.Version),
                Path.Combine(fillDir, "manifest.json"), ct);

            var manifest = ManifestSerializer.Deserialize(
                File.ReadAllBytes(Path.Combine(fillDir, "manifest.json")));

            // Pull payload
            if (manifest.Container == ContainerKind.Zip)
            {
                await _nas.CopyAsync(
                    _nas.ArchivePath(handle.BundleId, handle.Version, manifest.Archive!.Name),
                    Path.Combine(fillDir, manifest.Archive.Name), ct);

                // Verify zip hash matches manifest
                var hash = await Sha256.ComputeFileAsync(Path.Combine(fillDir, manifest.Archive.Name), ct);
                if (hash != manifest.Archive.Sha256)
                    throw new InvalidDataException($"NAS zip hash mismatch: expected {manifest.Archive.Sha256}, got {hash}");
            }
            else
            {
                await _nas.CopyAsync(
                    _nas.RawFilePath(handle.BundleId, handle.Version, manifest.File!.Name),
                    Path.Combine(fillDir, manifest.File.Name), ct);
                // Whole-file hash for raw bundles is on-demand only; skip here.
            }

            // Atomic commit
            Directory.CreateDirectory(Path.GetDirectoryName(finalDir)!);
            Directory.Move(fillDir, finalDir);

            handle.State = CacheFillState.Cached;
            handle.CachedDirectory = finalDir;
            handle.CompletedAt = DateTimeOffset.UtcNow;
            tcs.SetResult(finalDir);
            _log.LogInformation("Cached {Bundle}/{Version}", handle.BundleId, handle.Version);
        }
        catch (Exception ex)
        {
            handle.State = CacheFillState.Failed;
            handle.FailedAttempts++;
            handle.FillTask = null;
            tcs.SetException(ex);
            _log.LogError(ex, "Cache fill failed for {Bundle}/{Version}", handle.BundleId, handle.Version);
        }
        finally
        {
            _fillSlots.Release();
        }
    }
}

internal sealed class CacheEntryHandle
{
    public AsyncLock Lock { get; } = new();
    public CacheFillState State { get; set; } = CacheFillState.NotCached;
    public Task<string>? FillTask { get; set; }
    public string? CachedDirectory { get; set; }
    public int FailedAttempts { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string BundleId { get; }
    public string Version  { get; }

    public CacheEntryHandle(string bundleId, string version) { BundleId = bundleId; Version = version; }
}
```

### 8.2 NAS Reader

```csharp
public interface INasReader
{
    string ManifestPath(string bundleId, string version);
    string ArchivePath(string bundleId, string version, string archiveName);
    string RawFilePath(string bundleId, string version, string fileName);
    Task CopyAsync(string srcPath, string dstPath, CancellationToken ct);
}

public sealed class NasReader : INasReader
{
    private readonly NasOptions _opts;
    public NasReader(IOptions<NasOptions> opts) => _opts = opts.Value;

    private string Root => !string.IsNullOrEmpty(_opts.LocalPath) && Directory.Exists(_opts.LocalPath)
        ? _opts.LocalPath : _opts.UncPath;

    public string ManifestPath(string bundleId, string version) =>
        Path.Combine(Root, "bundles", bundleId, "versions", version, "manifest.json");

    public string ArchivePath(string bundleId, string version, string archiveName) =>
        Path.Combine(Root, "bundles", bundleId, "versions", version, archiveName);

    public string RawFilePath(string bundleId, string version, string fileName) =>
        Path.Combine(Root, "bundles", bundleId, "versions", version, fileName);

    public async Task CopyAsync(string srcPath, string dstPath, CancellationToken ct)
    {
        const int BufferSize = 4 * 1024 * 1024;
        await using var src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, BufferSize, useAsync: true);
        await using var dst = new FileStream(dstPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, useAsync: true);
        await src.CopyToAsync(dst, BufferSize, ct);
    }
}
```

For SMB paths, the OS handles connection pooling. The same `FileStream` API works transparently. If the SMB session needs explicit creation (e.g. with credentials), use `NetUse.AddConnection(...)` at master startup. Phase 4 assumes already-authenticated SMB via the master service account.

### 8.3 Data Plane Endpoint

```csharp
app.MapGet("/content/bundles/{bundleId}/{version}/{**path}", async (
    string bundleId,
    string version,
    string path,
    ICacheCoordinator cache,
    HttpContext ctx) =>
{
    try
    {
        var cachedDir = await cache.EnsureCachedAsync(bundleId, version, ctx.RequestAborted);
        var fullPath = Path.Combine(cachedDir, path.Replace('/', Path.DirectorySeparatorChar));

        if (!File.Exists(fullPath))
            return Results.NotFound();

        var contentType = path.EndsWith(".json") ? "application/json" : "application/octet-stream";

        return Results.File(
            fullPath,
            contentType,
            enableRangeProcessing: true,
            entityTag: ComputeEtag(cachedDir, path));
    }
    catch (InvalidDataException ex)
    {
        // Hash mismatch during fill
        return Results.Problem(ex.Message, statusCode: 500);
    }
    catch (Exception)
    {
        return Results.StatusCode(503);   // Retry-After could be added
    }
});
```

### 8.4 Updated State Machine Verifier

```csharp
public sealed class StateMachineRunner
{
    // ... fields from Phase 2 ...
    private readonly IZipExtractVerifier _extractor;

    private async Task HandleStageAsync(Command cmd, CancellationToken ct)
    {
        // ... §11.3 of Phase 2 design through Transferring ...

        // After Transferred:
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Verifying, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Verifying, cmd.Version);

        var manifest = await ReadManifestAsync(cmd, ct);
        var stagingZip = _paths.StagingPath(cmd.BundleId!, cmd.Version!, manifest.Archive?.Name ?? manifest.File!.Name);
        var versionDir = _paths.VersionDir(cmd.BundleId!, cmd.Version!);

        if (manifest.Container == ContainerKind.Zip)
        {
            var extractedDir = Path.Combine(versionDir, "extracted");
            Directory.CreateDirectory(extractedDir);

            var verifyProgress = new Progress<ExtractionProgress>(p =>
                _ = _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Verifying, cmd.Version,
                    (int)(100 * p.BytesWritten / Math.Max(1, p.BytesTotal))));

            var result = await _extractor.ExtractAndVerifyAsync(
                stagingZip, manifest, extractedDir, verifyProgress, ct);

            if (!result.Success)
            {
                await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.VerificationFailed, cmd.Version, ct);
                await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, result.Detail));
                return;
            }
        }
        else
        {
            // Raw bundle: verify chunk hashes
            var result = await _chunkVerifier.VerifyAsync(stagingZip, manifest, ct);
            if (!result.Success)
            {
                await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.VerificationFailed, cmd.Version, ct);
                await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, result.Detail));
                return;
            }
        }

        // Move staging zip / raw into versions/
        File.Move(stagingZip, Path.Combine(versionDir, Path.GetFileName(stagingZip)));

        // Copy the manifest alongside
        await File.WriteAllBytesAsync(
            Path.Combine(versionDir, "manifest.json"),
            ManifestSerializer.Serialize(manifest), ct);

        await _db.RecordInstalledVersionAsync(cmd.BundleId!, cmd.Version!, manifest.GroupHash, ct);
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Staged, cmd.Version, ct);
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.ReadyToActivate, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.ReadyToActivate, cmd.Version);

        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
        await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
    }

    private async Task HandleActivateAsync(Command cmd, CancellationToken ct)
    {
        // Phase 4: just repoint the junction
        var manifest = await ReadManifestAsync(cmd, ct);
        var newTarget = manifest.Container == ContainerKind.Zip
            ? Path.Combine(_paths.VersionDir(cmd.BundleId!, cmd.Version!), "extracted")
            : Path.Combine(_paths.VersionDir(cmd.BundleId!, cmd.Version!), manifest.File!.Name);

        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Activating, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Activating, cmd.Version);

        try
        {
            await JunctionWriter.RepointAsync(_paths.ActiveJunction(cmd.BundleId!), newTarget);
            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Active, cmd.Version, ct);
            await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Active, cmd.Version);
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
        }
        catch (Exception ex)
        {
            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.ActivationFailed, cmd.Version, ct);
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, ex.Message));
        }
        await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
    }
}
```

---

## 9. Acceptance Tests

### 9.1 Master Cache

| Test | Pass condition |
|---|---|
| First GET for an uncached version | Triggers fill; agent receives full bytes after fill |
| Second GET for same version mid-fill | Both requests await the same FillTask; both receive bytes after one fill |
| Master restart with partial `_fill/` directory | Cleanup on startup; next GET triggers fresh fill |
| NAS file deleted before fill completes | Fill fails; entry marked Failed; subsequent GET returns 503 |
| 20 agents request same version concurrently | NAS sees one read; all agents served from cache |
| Cache fill of 1 GB bundle | Completes; `bundles/X/v1/` exists; `_fill/X/v1/` does not |
| GET with Range header on cached version | 206 response with correct Content-Range |
| GET with invalid Range | 416 |

### 9.2 DirectHttp Engine

| Test | Pass condition |
|---|---|
| Full download | Bytes received match manifest archive.size; hash matches archive.sha256 |
| Network kill mid-download | Agent records BytesDownloaded; on retry, Range header used; resume completes |
| Master restart mid-download | Agent's GET fails; retry succeeds after master recovery |
| Master 503 with Retry-After | Agent honours the delay before next attempt |
| Master 404 | Permanent failure; logged to operator queue; no infinite retry |
| Manifest hash mismatch in cache (corrupted NAS) | Fill fails; agent's GET returns 503; agent retries; persistent failure surfaces as TransferFailed |

### 9.3 Extract-Verify Pipeline

| Test | Pass condition |
|---|---|
| Healthy bundle | Extraction completes; per-file hashes all match; state reaches Staged |
| Corrupted zip (zip hash mismatch) | Fail at first hash check; state VerificationFailed; staging cleared on retry |
| Single file corrupted inside zip | Detect on that file; halt extraction; report which file mismatched |
| Zip has extra entry not in manifest | Fail with "entry X not in manifest" |
| Zip missing an entry from manifest | Fail with mismatch on entry count |
| Restart mid-extraction | On startup, `extracted/` deleted and re-extracted |

### 9.4 End-to-End

| Test | Pass condition |
|---|---|
| Single agent, 100 MB bundle | Reaches Active in < 30s on local network |
| 10 agents in master segment, single bundle | All reach Active; NAS sees one read; total time roughly equal to single-agent time + agent extraction time |
| 10 agents, one with intermittent network | The interrupted agent resumes via Range; reaches Active eventually |
| Agent restart during Transferring | After restart, transfer resumes from BytesDownloaded; reaches Active |
| Master restart during agent's Verifying | Agent's local state intact; on next Activate command, junction repoint succeeds |
| Bundle re-published as same version (idempotent) with same content | No fill churn; cache hit on next agent request |

---

## 10. Implementation Sequence

1. **`INasReader`** with local + UNC path resolution. Tests for both.
2. **Cache directory layout helpers** (`ICachePaths`). Tests for path resolution and atomicity preconditions.
3. **`CacheCoordinator` — single-threaded happy path**. Tests for fill, idempotency, error states.
4. **Concurrent fill coalescing**. Tests with 10 parallel requests for same key.
5. **Master startup cache cleanup** (purge `_fill/`, scan `bundles/`). Tests with leftover directories.
6. **Data plane endpoint** using cache coordinator. Tests including Range requests, 416, 404, 503.
7. **`/api/cache/status`** endpoint. Smoke test.
8. **`DirectHttpEngine` on agent — no resume yet**. Replace stub. End-to-end test of one bundle.
9. **Resume support**: agent records BytesDownloaded; engine sends Range header; tested by killing connection mid-transfer.
10. **`ZipExtractVerifier`**. Tests with intact, corrupted-zip, corrupted-file, missing-entry, extra-entry scenarios.
11. **Update state machine: `Verifying` now extracts + verifies**. Tests for state transitions.
12. **Update state machine: `Activating` now just repoints**. Tests for fast activation.
13. **Raw bundle chunk verification** (sequential, slow but correct). Tests with corrupted chunks.
14. **End-to-end Phase 4 acceptance tests** (§9.4).

After step 14, Phase 4 is complete. Phase 5 introduces relays serving downstream agents while keeping everything in Phase 4 working in the master's segment.

---

## 11. Open Questions for Implementation

A few minor decisions:

- **Cache skip for local-NAS master**: I left the cache mandatory even when NAS is on the same machine as the master. Tell me if you'd want a `Cache.SkipForLocalNas: true` flag — small implementation, lets master serve directly from NAS file paths when co-located. My default is keep-it-uniform.

- **`bundle.zip` retained in `versions/` after extraction**: agents keep the zip alongside `extracted/`. Lets the agent re-extract without re-downloading. Costs ~2× disk per version. Alternative: delete the zip after successful extraction. Confirm preference.

- **Raw bundle whole-file verification in Phase 4**: my plan is sequential chunk-by-chunk hash verification using the manifest's `chunks[]`. Phase 7 will parallelise. Tell me if Phase 4 should skip chunk verification entirely for raw bundles (and rely on Phase 7's proper verifier later), or do the sequential pass now. My default is do-it-correctly-now.

- **Master cache eviction in Phase 4**: GC is Phase 11. In the meantime, an operator can purge `cache/bundles/{id}/{version}/` by hand if needed. A manual `POST /api/cache/evict?bundleId=X&version=v42` endpoint would help. Add now or wait for Phase 11?

- **HTTP/2 vs HTTP/1.1 for data plane**: Kestrel supports both. HTTP/2 multiplexes nicely, HTTP/1.1 has wider tooling familiarity. I've configured the agent's `HttpClient` with `EnableMultipleHttp2Connections = true`; Kestrel defaults to negotiating. No explicit choice forced. Confirm OK.

These are minor; flag preferences and the build can proceed.
