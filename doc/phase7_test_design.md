# Phase 7 Test Design
## Chunked Huge-File Transfer

*Companion to Test Framework Architecture, Phases 1–7 System Designs, Phase 1–6 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 7 Tests Cover

Phase 7 introduces the production system's most stress-prone code path: transferring a single ~0.5 TB file across the cascade with per-chunk verification, parallel downloads, and resume from the last verified chunk on any failure. The state machine and visible API are unchanged from Phase 4 — what changes is the *engine* the agent selects when the manifest's `container == "none"`.

Phase 7 is also where the test framework's most important optimization lights up: **sparse files**. A bundle declared as 100 GB on disk takes ~256 KB of actual NTFS allocation. Combined with pre-computed SHA-256 hashes of zero blocks (a constant per chunk size), the framework can publish hash-conformant 100 GB bundles in milliseconds and watch the agent transfer them in seconds — long enough to inject mid-transfer failures and observe per-chunk resume, short enough to run in CI.

Phase 7 test deliverables:

1. **`SparseBundleFactory`** — produces sparse raw bundles with deterministic manifests built from constant zero-block hashes. Supports declared sizes from MB to 100 GB.
2. **Per-chunk failure injection** — `NetworkFailureRule.RangeHeaderPattern` matches specific chunk requests. Tests target chunk N specifically, verify only that chunk's retry happens.
3. **`ChunkState` observability** — agent's `/api/test/state/agent` exposes the `ChunkState` SQLite table contents: per-chunk verified/failed state, attempt counts.
4. **`SparseRaw_*` bundle fixtures** — 1 GB / 10 GB / 100 GB sizes (the last Heavy-tagged).
5. **Phase 7 test cases** — chunked transfer happy path, per-chunk resume across network failure, master restart mid-chunked transfer, agent restart mid-chunked transfer, parallel chunk concurrency, chunk hash mismatch / cache corruption, cascade CAL invariants under chunked transfer.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Recordings | Phase 8 |
| Two-phase commit | Phase 9 |
| Fleet sync mode | Phase 10 |
| `ChunkState` row cleanup after eviction | Phase 11 GC |
| Tail-chunk-size variability beyond multiples-of-64MB | Phase 7 supports it via computed-once hashes but tests use multiples-of-chunk-size sizes for simplicity |

### 1.3 Definition of "Tests Pass"

After Phase 7 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-7` and:

- Exit code 0
- All Phase 1–7 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 15 minutes on a developer laptop (regular suite, excluding Heavy)
- The 1 GB sparse transfer test completes in under 30 s of wall-clock
- Per-chunk resume after network failure works reliably — assertions on `ChunkState.VerifiedCount` are exact

---

## 2. What's Under Test

### 2.1 The `ChunkedHugeFileEngine` (Agent-Side)

Selected by the agent's runner when the bundle's manifest has `container == "none"` and `chunks[]` is present. Replaces the Phase 4 `DirectHttpEngine` for raw bundles. The state-machine vocabulary doesn't change — the agent still transits `Transferring → Transferred → Verifying → Staged` — but the inside-`Transferring` mechanics are:

1. Pre-allocate the target file as sparse (NTFS `FSCTL_SET_SPARSE` + `SetLength`)
2. Load `ChunkState` rows for `(bundleId, version)`; build work list of `Verified=0` chunks
3. Drain work list through `SemaphoreSlim(MaxParallelChunks)` (default 4)
4. For each chunk: open per-task `FileStream` with `FileShare.ReadWrite`, seek to chunk offset, issue `GET` with `Range: bytes={offset}-{offset+size-1}`, stream into file, compute SHA-256 during stream, compare to manifest hash, write `ChunkState` row on success
5. After all chunks verified: compute Merkle root from manifest's chunk hashes, compare to `groupHash`
6. Transit to `Transferred`

### 2.2 Resume Semantics

Lost progress on agent crash or network failure is bounded by chunks-in-flight. With default `MaxParallelChunks=4` and 64 MB chunks, the worst case is 4 chunks (256 MB) of re-download. All previously-verified chunks (rows with `Verified=1` in `ChunkState`) are skipped on retry.

Resume across master restart: agent's HTTP requests fail; agent retries with backoff; once master is back, requests succeed; transfer continues from `ChunkState`-skip-set.

Resume across agent restart: agent process restarts; loads `ChunkState` from `agent.db`; pre-allocated file still on disk; resumes from the chunk after the last verified one.

### 2.3 Master Is Chunk-Unaware

The master's `/content/bundles/{id}/{v}/{filename}` endpoint serves byte-range responses from the cached file using Phase 4's mechanism. The master doesn't know or care about chunk boundaries. Each chunk request looks to the master like a normal `Range` request.

This means:

- Master cache for chunked bundles is identical to Phase 4 — one entry per (bundleId, version), with `upstreamReadCount` tracking NAS reads
- The whole-file fill happens once; subsequent agent chunk requests are served via byte-range
- Relay cascade (Phase 5) works identically: relay caches the whole file via one HTTP-from-master read, serves byte-range chunks to agents in its segment

The CAL invariants from Phases 4–5 carry through:

- 10 agents pulling a chunked bundle from one relay: master `nasReadCount=1`, relay `upstreamReadCount=1`, agent-side chunk requests counted but not constrained
- The number of HTTP requests scales linearly with `chunks × agents`; the number of NAS / master-upstream reads stays at 1

### 2.4 `ChunkState` SQLite Table

New in Phase 7. Schema:

```sql
CREATE TABLE ChunkState (
    BundleId       TEXT    NOT NULL,
    Version        TEXT    NOT NULL,
    ChunkIndex     INTEGER NOT NULL,
    Verified       INTEGER NOT NULL DEFAULT 0,
    LastAttemptAt  TEXT,
    FailureCount   INTEGER NOT NULL DEFAULT 0,
    BytesAttempted INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (BundleId, Version, ChunkIndex)
);
```

Tests query this via the test API to assert:
- Number of verified chunks during/after transfer
- Failure counts per chunk after injected failures
- Total attempts across the transfer

### 2.5 Final Merkle-Root Check

After all chunks verify individually, the agent computes `groupHash` = SHA-256 of concatenated chunk-hash bytes (in chunk-index order). Compared to `manifest.groupHash`. Mismatch → `VerificationFailed`.

In practice, if all per-chunk hashes matched the manifest's per-chunk hashes, the Merkle root computed from those hashes is the same as the manifest's `groupHash` (which the publish CLI computed the same way). The Merkle check is a defense-in-depth against manifest tampering between publish-time and transfer-time.

---

## 3. Topology

### 3.1 Reused Topologies

Phase 7 reuses Phase 5's topology shapes:

| Topology | Used by |
|---|---|
| `Minimal` | Single-agent chunked-transfer happy path |
| `MasterPlusAgents(N)` | Cache fill coalescing with chunked bundles |
| `OneSegmentWithRelay(N)` | Cascade cache CAL with chunked bundles |
| `TwoSegments(N, M)` | Multi-segment cascade with chunked bundles |

No new topologies introduced. Phase 7's interesting axis is *bundle* not *topology*.

### 3.2 Config Tweaks for Chunked Engine

Agent `agent.json` gains a `ChunkedHugeFile` section in Phase 7:

```json
{
  ...
  "ChunkedHugeFile": {
    "MaxParallelChunks":   4,        // default; tests sometimes set to 1, 8, or 16
    "MaxChunkAttempts":    3,
    "BufferSizeBytes":     1048576
  }
}
```

Defaults match production. Tests override per-test when needed (e.g., parallelism stress tests).

---

## 4. Framework Pieces Introduced in Phase 7

### 4.1 `SparseBundleFactory`

The most consequential Phase 7 framework addition. Produces sparse raw bundles with deterministic, pre-computed manifests.

```csharp
public static class SparseBundleFactory
{
    // Pre-computed constants
    public const long DefaultChunkSize = 64 * 1024 * 1024;   // 64 MB

    public static readonly string ZeroChunk64MBSha256 =
        "sha256:fa01ff8f...."   // SHA-256 of 64 MB of 0x00, computed once and pinned

    public static async Task<PreparedBundle> CreateSparseRawAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        long totalSizeBytes,
        long chunkSizeBytes = DefaultChunkSize,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default);
}
```

Mechanism:

1. Creates a sparse file in the publish-source directory of declared size
2. Computes per-chunk hashes:
   - Full-size chunks (most cases): use `ZeroChunk64MBSha256` constant
   - Final tail chunk (if total isn't a multiple of chunk size): SHA-256 computed once (one-off, fast)
3. Computes Merkle root by hashing the concatenation of chunk-hash bytes
4. Invokes `syncpub` with `--container=none --chunk-size={chunkSizeBytes}` and pre-built manifest data

The result is a raw bundle that:
- Takes ~256 KB on disk regardless of declared size
- Has a valid manifest with correct per-chunk SHA-256s
- Reads back as all-zeros when the agent downloads it
- Verifies cleanly against the manifest

The constant `ZeroChunk64MBSha256` is computed once during framework development by running `SHA256.HashData(new byte[64*1024*1024])` and pinning the result. A unit test in the framework's own test suite recomputes it on startup and verifies it matches — guards against any future change to .NET's SHA-256 implementation (a non-issue but cheap insurance).

### 4.2 `ChunkState` Observability

Agent's `/api/test/state/agent` gains:

```json
{
  ...
  "chunkStates": [
    {
      "bundleId":       "TerrainDB",
      "version":        "v1",
      "totalChunks":    16,
      "verifiedCount":  16,
      "chunks": [
        { "index": 0,  "verified": true,  "failureCount": 0, "bytesAttempted": 67108864 },
        { "index": 1,  "verified": true,  "failureCount": 0 },
        /* ... */
      ]
    }
  ]
}
```

Wrapped in `TestAgentClient`:

```csharp
public sealed class TestAgentClient
{
    // ... existing methods ...

    // Phase 7 addition
    public Task<ChunkStateDump> GetChunkStateAsync(
        string bundleId, string version, CancellationToken ct = default);
}

public sealed record ChunkStateDump(
    string BundleId,
    string Version,
    int TotalChunks,
    int VerifiedCount,
    IReadOnlyList<ChunkStateEntry> Chunks)
{
    public bool AllVerified => VerifiedCount == TotalChunks;
    public int FailedAttempts => Chunks.Sum(c => c.FailureCount);
}

public sealed record ChunkStateEntry(
    int Index,
    bool Verified,
    int FailureCount,
    long BytesAttempted,
    DateTimeOffset? LastAttemptAt);
```

This is the canonical assertion target for Phase 7 — tests assert on `ChunkStateDump.AllVerified`, `VerifiedCount`, and per-chunk state after deliberate interruptions.

### 4.3 Range-Specific Failure Injection

`NetworkFailureRule` gains an optional field for matching chunk-specific requests:

```csharp
public sealed class NetworkFailureRule
{
    // ... existing fields ...

    public string? RangeHeaderPattern { get; init; }
    // Regex matched against the request's "Range" header value, e.g.
    // "bytes=67108864-134217727" for chunk 1 of a 64MB-chunked bundle.
    // null = match any Range (or none).
}
```

When set, the middleware applies the rule's action only when:

- `PathPattern` matches the request URL (as before)
- AND `Range` header is present and matches `RangeHeaderPattern`

Tests target a specific chunk with:

```csharp
await cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
{
    PathPattern         = "/content/bundles/TerrainDB/v1/dataset.bin",
    RangeHeaderPattern  = @"bytes=335544320-",   // chunk 5 onward
    Action              = NetworkFailureAction.Drop,
    AfterBytes          = 30_000_000,             // drop mid-chunk
    MatchCount          = 1                       // only the first matching request
});
```

This lets tests inject a failure on a specific chunk's first attempt, observe the retry, and verify only that chunk's `ChunkState.FailureCount` incremented while others stay at 0.

### 4.4 `PreparedBundles.SparseRaw_*` Helpers

```csharp
public static class PreparedBundles
{
    // ... existing ...

    public static Task<PreparedBundle> SparseRaw1GBAsync(
        TestCluster cluster, string bundleId, string version,
        BundleScopeSpec? scope = null);
    // 16 chunks of 64 MB

    public static Task<PreparedBundle> SparseRaw10GBAsync(
        TestCluster cluster, string bundleId, string version,
        BundleScopeSpec? scope = null);
    // 160 chunks of 64 MB

    public static Task<PreparedBundle> SparseRaw100GBAsync(
        TestCluster cluster, string bundleId, string version,
        BundleScopeSpec? scope = null);
    // 1600 chunks of 64 MB — Heavy-tagged tests only
}
```

All sizes are multiples of the 64 MB default chunk size, so every chunk uses the `ZeroChunk64MBSha256` constant — no per-test hash computation.

### 4.5 Test-Helper Assertions

```csharp
public static class ChunkAssertions
{
    public static async Task AssertAllVerifiedAsync(
        TestCluster cluster, string agentId, string bundleId, string version);

    public static async Task AssertVerifiedCountAsync(
        TestCluster cluster, string agentId, string bundleId, string version, int expected);

    public static async Task AssertChunkAttemptsAsync(
        TestCluster cluster, string agentId, string bundleId, string version,
        int chunkIndex, int expectedFailureCount);
}
```

Failure messages include the relevant `ChunkStateDump` so the diagnostic-bundle is supplemented at the assertion level.

### 4.6 Diagnostic-Bundle Extension

Per-agent state in the diagnostic bundle (architecture §18.1) gains `chunkStates`:

```json
{
  ...
  "agentStates": [
    {
      "agentId": "SIM-01",
      "chunkStates": [
        { "bundleId": "TerrainDB", "version": "v1",
          "totalChunks": 16, "verifiedCount": 14,
          "chunks": [...] }
      ]
    }
  ]
}
```

A test failure during chunked transfer — say "agent reported VerificationFailed" — is diagnosable from the bundle alone: the chunkStates section shows exactly which chunks verified, which failed, and how many retries each took.

---

## 5. Test Fixtures

### 5.1 Sparse Bundle Sizes

Phase 7 introduces three canonical sparse bundle sizes:

| Fixture | Declared size | Chunks (64 MB) | Used by |
|---|---|---|---|
| `SparseRaw_1GB` | 1 GB | 16 | Default for most Phase 7 tests; happy path, single-failure resume, master-restart |
| `SparseRaw_10GB` | 10 GB | 160 | Parallelism timing tests; larger-scale resume |
| `SparseRaw_100GB` | 100 GB | 1600 | Heavy-tagged; cascade-CAL stress test |

Disk usage for each: ~256 KB (sparse). Test wall-clock for each (single agent, local FS):

- 1 GB: ~5 seconds for full transfer
- 10 GB: ~30 seconds
- 100 GB: ~5 minutes (Heavy)

### 5.2 Reused Bundle Fixtures

Phase 1–6 fixtures continue to apply for non-chunked Phase 7 tests (regression coverage), though most Phase 7 test bodies focus on chunked transfer.

### 5.3 Verification of Sparse-File Property

A small Phase 7 framework self-test verifies the sparse mechanism works as expected:

```csharp
[Fact]
[Trait("Phase", "7")]
public async Task SparseBundleFactory_FileIsActuallySparse()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SparseRaw1GBAsync(cluster, "SparseTest", "v1");

    // The published file on NAS should be sparse — declared 1 GB, actually using KB
    var nasFile = cluster.Fs.NasRawFilePath(bundle.BundleId, bundle.Version, "dataset.bin");
    var fileInfo = new FileInfo(nasFile);
    Assert.Equal(1024L * 1024 * 1024, fileInfo.Length);           // logical size = 1 GB
    Assert.True(GetSparseSize(nasFile) < 10 * 1024 * 1024,
        "expected actual disk usage to be << 10 MB for sparse 1 GB file");
}
```

`GetSparseSize` uses Windows' `GetCompressedFileSize` API (which returns the on-disk allocation for sparse files). This guards against future regressions where the sparse property might be accidentally lost — without it, every test would take seconds longer and storage would explode.

---

## 6. Test Scenarios

### 6.1 Chunked Transfer Happy Path

| Scenario | Topology | Assertion |
|---|---|---|
| Single agent, 1 GB sparse bundle | `Minimal` | Agent reaches Active; `ChunkStateDump.AllVerified == true`; `VerifiedCount == 16`; transferred file in `versions/...` is sparse (low actual size) |
| Bundle declared correctly | Same | `manifest.container == "none"`, `chunks.Length == 16` |
| Junction repoint to raw file | Same | `active/{bundleId}` points to `versions/{id}/{v}/extracted/...` for raw bundles — no extraction since there's no zip; the activation is in-place for raw category, pointing at the file itself |

For raw bundles with `activation.mode: "in-place"`, the activation target is the file itself, not an `extracted/` directory. The agent makes the active path point to the file via the same junction mechanism (or a hard link / copy depending on the in-place semantics). Phase 7 tests verify whatever the production code's in-place activation produces; the assertion is "the app reads the right bytes via the path it expects."

### 6.2 Per-Chunk Resume Across Network Failure

| Scenario | Setup | Assertion |
|---|---|---|
| Drop one chunk's first attempt | Inject `Drop` with `RangeHeaderPattern` for chunk 5; deploy 1 GB bundle | All 16 chunks eventually verified; chunk 5's `FailureCount >= 1`; other chunks' `FailureCount == 0` |
| Drop one chunk after partial bytes | Inject `Drop` with `AfterBytes: 30000000` for chunk 5 | Same — chunk 5 retries from scratch (chunked engine doesn't do byte-range within a chunk) |
| Drop chunks 5-7 individually | Three rules, each targeting a different chunk | All eventually verified; only chunks 5, 6, 7 show FailureCount >= 1 |
| Persistent failure on one chunk | `Drop` with `MatchCount: null` for chunk 5 | After max attempts (3 by default), `VerificationFailed`; `ChunkState` for chunk 5 shows FailureCount == 3; chunks 0-4 still Verified=true |
| Recovery after rule removed | Persistent rule, then remove and retry intent | Agent retries; chunk 5 succeeds; reaches Active |

### 6.3 Master Restart Mid-Chunked-Transfer

| Scenario | Setup | Assertion |
|---|---|---|
| Master restart at 50% verified | Use 10 GB bundle for longer transfer time; restart master mid-flow | After restart, agent's GETs fail temporarily then succeed; transfer resumes; only un-verified chunks fetched; master's `nasReadCount` stays at 1 (file already cached before restart) |
| Master cache cleared before restart | Manually `POST /api/cache/evict` then restart | Master refills from NAS once on next agent request; agent's verified chunks unaffected; transfer completes; master's `nasReadCount == 2` (1 before evict, 1 after — cumulative counter) |

### 6.4 Agent Restart Mid-Chunked-Transfer

| Scenario | Setup | Assertion |
|---|---|---|
| Hard-kill agent at ~30% verified | `OneMegabyteZip` not applicable here; use SparseRaw_10GB | Agent's `ChunkState` rows preserved on disk; after restart, agent loads them; resumes from chunk after last verified; reaches Active; total chunks ever attempted < 160 (no full re-download) |
| Agent restart cycle preserves `ChunkState` across multiple kills | Kill, restart, kill again, restart — observe `ChunkState` survives each cycle | Final `AllVerified == true`; total network fetches less than 2× the chunk count |

### 6.5 Parallel Chunk Concurrency

| Scenario | Setup | Assertion |
|---|---|---|
| `MaxParallelChunks=1` (sequential) | Configure agent | Transfer completes; takes longer wall-clock than parallel; no race issues |
| `MaxParallelChunks=4` (default) | Default | Transfer completes faster than sequential |
| `MaxParallelChunks=16` (high) | Configure agent | Transfer completes; no race issues; speed plateaus (HttpClient connection pool caps somewhere) |
| Non-overlapping writes to staging file | All scenarios | Each chunk's bytes end up at correct offset; final file content matches expected (all zeros for sparse) |

The "non-overlapping writes" assertion: after transfer completes, read the file via the byte ranges each chunk claims to occupy; verify they don't conflict. For sparse-zero bundles, the trivial assertion is "the file reads back as all zeros at all offsets" — which holds iff no chunk wrote outside its range (which would corrupt other chunks' regions).

### 6.6 Cache Coalescing Under Chunked Transfer

| Scenario | Topology | Assertion |
|---|---|---|
| 5 agents, 1 GB chunked bundle | `MasterPlusAgents(5)` with `Cache.NasReadDelayMs=500` | All 5 reach Active; master `nasReadCount == 1`; cache entry size matches bundle (1 GB declared, sparse on disk) |
| 3 agents in seg-A, 3 in seg-B, 1 GB chunked bundle | `TwoSegments(3, 3)` | All 6 reach Active; master `nasReadCount == 1`; each relay `upstreamReadCount == 1` |

The chunked-engine layer doesn't change the cache-coalescing properties. Phase 4's CAL invariants hold; Phase 5's cascade invariants hold; Phase 7's chunked transfer just generates more HTTP requests per agent without changing upstream-read counts.

### 6.7 Chunk Hash Mismatch (Cache Corruption)

| Scenario | Setup | Assertion |
|---|---|---|
| Corrupt one chunk's bytes in master cache | After cache fill, manually flip a byte at offset within chunk 5's range; deploy to a second agent | Second agent's chunk 5 fails hash check; retries (gets same corrupted bytes); after MaxChunkAttempts, `VerificationFailed`; `ChunkState[5].FailureCount == 3` |
| Operator evicts and re-deploys | `POST /api/cache/evict`; retry the intent | Master refills from NAS (fresh bytes); agent retries; chunk 5 succeeds; reaches Active |

This composes Phase 4's cache-eviction endpoint with Phase 7's chunk verification. The diagnostic-bundle's chunkStates section makes this debuggable: an AI agent sees `chunk 5 failureCount=3, others 0` and the recovery is "evict cache entry, retry intent."

### 6.8 Heavy: 100 GB Sparse Transfer

| Scenario | Setup | Assertion | Tag |
|---|---|---|---|
| 100 GB sparse transfer single agent | `Minimal`, `SparseRaw_100GB` | 1600 chunks all verified; agent reaches Active in ~5 minutes; no per-chunk failure | `[Trait("Heavy", "true")]` |
| 100 GB across 5-segment cascade | `FullCascade(5, 2)` (Heavy-tagged), `SparseRaw_100GB` | All 10 work-agents reach Active; master `nasReadCount=1`; each relay `upstreamReadCount=1` | Heavy |

Heavy-tagged tests run only on the nightly heavy CI job. The standard Phase 7 CI workflow filters them out.

---

## 7. Assertion Patterns

### 7.1 Happy-Path Chunked Transfer

```csharp
[Fact]
[Trait("Phase", "7")]
public async Task ChunkedTransfer_OneGBSparse_AllChunksVerified()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SparseRaw1GBAsync(cluster, "TerrainDB", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromMinutes(2),
        description: "agent reaches Active");

    var chunkState = await cluster.AgentClient("SIM-01").GetChunkStateAsync(bundle.BundleId, bundle.Version);
    Assert.True(chunkState.AllVerified, $"only {chunkState.VerifiedCount}/{chunkState.TotalChunks} verified");
    Assert.Equal(16, chunkState.VerifiedCount);
    Assert.Equal(0,  chunkState.FailedAttempts);
}
```

### 7.2 Per-Chunk Resume

```csharp
[Fact]
[Trait("Phase", "7")]
public async Task ChunkedTransfer_ChunkFailure_OnlyThatChunkRetries()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SparseRaw1GBAsync(cluster, "TerrainDB", "v1");

    // Inject: drop the FIRST request for chunk 5 (bytes 335544320-402653183)
    var chunkStart = 5L * 64 * 1024 * 1024;
    await cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
    {
        PathPattern         = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
        RangeHeaderPattern  = $@"bytes={chunkStart}-",
        Action              = NetworkFailureAction.Drop,
        MatchCount          = 1
    });

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromMinutes(2),
        description: "agent reaches Active despite chunk 5 first-attempt failure");

    var chunkState = await cluster.AgentClient("SIM-01").GetChunkStateAsync(bundle.BundleId, bundle.Version);
    Assert.True(chunkState.AllVerified);

    // Chunk 5 should show >=1 failure; other chunks should show 0
    var chunk5 = chunkState.Chunks.Single(c => c.Index == 5);
    Assert.True(chunk5.FailureCount >= 1, $"chunk 5 expected failures, saw {chunk5.FailureCount}");
    Assert.Equal(0, chunkState.Chunks.Where(c => c.Index != 5).Sum(c => c.FailureCount));
}
```

### 7.3 Agent Crash Recovery

```csharp
[Fact]
[Trait("Phase", "7")]
public async Task ChunkedTransfer_AgentRestart_ResumesFromChunkState()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SparseRaw10GBAsync(cluster, "TerrainDB", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Wait until ~30 chunks (out of 160) are verified
    await cluster.EventuallyAsync(async () =>
    {
        var cs = await cluster.AgentClient("SIM-01").GetChunkStateAsync(bundle.BundleId, bundle.Version);
        return cs.VerifiedCount >= 30;
    },
    timeout: TimeSpan.FromSeconds(60),
    description: "30+ chunks verified");

    var preKillState = await cluster.AgentClient("SIM-01").GetChunkStateAsync(bundle.BundleId, bundle.Version);
    var preKillVerified = preKillState.VerifiedCount;

    // Hard-kill the agent
    cluster.Agent("SIM-01").Kill();
    await cluster.Agent("SIM-01").StartAsync(CancellationToken.None);

    // After restart, agent should resume; eventually reach Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromMinutes(3),
        description: "agent reaches Active after restart");

    var finalState = await cluster.AgentClient("SIM-01").GetChunkStateAsync(bundle.BundleId, bundle.Version);
    Assert.True(finalState.AllVerified);

    // The total bytes attempted shouldn't be vastly more than 2× the bundle size
    // (i.e., agent didn't re-download everything from scratch)
    var totalAttempted = finalState.Chunks.Sum(c => c.BytesAttempted);
    Assert.True(totalAttempted < 12L * 1024 * 1024 * 1024,
        $"total bytes attempted ({totalAttempted}) suggests full re-download, not chunk-level resume");
}
```

The `BytesAttempted` per chunk records how many bytes the agent has *requested* over the chunk's lifetime — including failed attempts and retries. The aggregate assertion (< 12 GB for a 10 GB bundle) catches cases where the agent might be re-downloading already-verified chunks (would push the total to ~13 GB or higher).

### 7.4 Cascade CAL Invariant Under Chunked Transfer

```csharp
[Fact]
[Trait("Phase", "7")]
public async Task ChunkedTransfer_TwoSegments_OneNasReadOneMasterReadPerRelay()
{
    var topo = TestClusterTopologyBuilder.TwoSegments(agentsA: 2, agentsB: 2);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SparseRaw1GBAsync(cluster, "TerrainDB", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
    {
        foreach (var agent in cluster.WorkAgents)
        {
            var s = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundle.BundleId);
            if (s?.State != "Active") return false;
        }
        return true;
    },
    timeout: TimeSpan.FromMinutes(3),
    description: "all 4 work-agents reach Active");

    // Master: 1 NAS read
    var masterCache = await cluster.MasterClient.GetCacheStateAsync();
    Assert.Equal(1, masterCache.Entries.Single(e => e.BundleId == bundle.BundleId).UpstreamReadCount);

    // Each relay: 1 master read
    foreach (var relayId in new[] { "REL-A", "REL-B" })
    {
        var rs = await cluster.AgentClient(relayId).GetCacheStateAsync();
        var entry = rs.Entries.Single(e => e.BundleId == bundle.BundleId);
        Assert.Equal(1, entry.UpstreamReadCount);
    }

    // All agents fully verified
    foreach (var agent in cluster.WorkAgents)
    {
        var cs = await cluster.AgentClient(agent.AgentId).GetChunkStateAsync(bundle.BundleId, bundle.Version);
        Assert.True(cs.AllVerified, $"{agent.AgentId} chunks not all verified");
    }
}
```

This is the Phase 7 generalization of Phase 5's CAL invariant test — same shape, but with a 1 GB chunked bundle instead of a small zip. The number of HTTP byte-range requests increases (each agent makes 16 chunk requests), but the upstream-read counts stay at 1.

---

## 8. Logging and Diagnostics

### 8.1 ChunkState in Diagnostic Bundle

Per §4.6, agent state in the diagnostic bundle includes `chunkStates[]`. For an AI agent debugging a failed Phase 7 test, the picture is:

- Master cache state — was the file cached? `upstreamReadCount` what?
- Network failure rules active — was a deliberate failure injected and not cleaned up?
- Per-agent `chunkStates[]` — which chunks verified, which failed how many times, total bytes attempted

A test failure on "chunk 5 mismatch" is fully diagnosable: chunk 5's `FailureCount` shows the retry count, master cache content can be inspected for corruption, network rules show whether the failure was injected or real.

### 8.2 Per-Chunk Trace Logging

The agent's chunked engine logs:

- Each chunk request: chunk index, byte range, attempt number
- Each chunk completion: success/fail, hash computed vs expected
- Persistent failure: which chunk gave up, with last attempt's error

These are part of the agent's structured log (architecture §16). For test forensics, the per-agent log file in failure artifacts contains the per-chunk trace.

### 8.3 Sparse File Awareness in NAS Snapshot

Phase 1's failure-capture (§7) noted that NAS snapshots get copied to artifacts. For Phase 7, copying a 100 GB sparse file would be problematic — Windows' `Copy-Item` materializes the zero bytes, producing 100 GB of actual storage usage.

The framework's NAS-snapshot now uses a sparse-aware copy: detects sparse files via `GetCompressedFileSize`, and for any file where on-disk size << logical size, writes a metadata record (path, declared size, hash) instead of copying content. Tests inspecting NAS snapshots get the metadata but not the bytes — which is what they need for diagnosis.

---

## 9. CI/CD Integration

### 9.1 Phase 7 Workflow

```yaml
# .github/workflows/phase7-tests.yml
name: Phase 7 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase7:
    runs-on: windows-latest
    timeout-minutes: 30

    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with: { dotnet-version: '8.0.x' }

      - name: Pre-job stray-process kill
        shell: pwsh
        run: |
          $names = @("dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp")
          foreach ($name in $names) {
            Get-Process -Name $name -ErrorAction SilentlyContinue |
              Where-Object { $_.Id -ne $PID } |
              Stop-Process -Force -ErrorAction SilentlyContinue
          }

      - name: Run Phase 1-7 tests (excluding Heavy)
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-7

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase7-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase7-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Heavy Workflow Update

The nightly heavy workflow (introduced in Phase 5) now runs Phase 7's 100 GB tests too:

```yaml
# .github/workflows/heavy-nightly.yml
on:
  schedule: [{ cron: '0 3 * * *' }]

jobs:
  heavy-nightly:
    runs-on: windows-latest-large
    timeout-minutes: 60                # accommodate 100 GB tests (~5 min each)
    steps:
      - ...
      - name: Run Phase 1-7 incl. Heavy
        run: .\scripts\run-tests.ps1 -Phase 1-7 -IncludeHeavy
```

### 9.3 Resource Bounds

Phase 7 standard topologies use the same sizes as Phase 5. The sparse-file mechanism keeps disk usage minimal — even 100 GB bundles use ~256 KB. RAM usage during chunked transfer: per-chunk buffers (1 MB) × parallel chunks (default 4) × processes = a few MB extra over baseline. Well within standard CI runner limits.

Heavy tests (`SparseRaw_100GB`) take 5+ minutes wall-clock — long enough to bother running on every PR. Nightly only.

### 9.4 Local Developer Usage

```pwsh
.\scripts\run-tests.ps1 -Phase 7              # only Phase 7, exclude Heavy
.\scripts\run-tests.ps1 -Phase 7 -IncludeHeavy # include the 100 GB tests
.\scripts\run-tests.ps1 -Phase 1-7            # full regression
```

Timeout budgets: Phase 7 standard ~5 minutes, Phase 1-7 combined ~15 minutes.

---

## 10. Implementation Sequence

1. **`ZeroChunk64MBSha256` constant** — compute once during framework development, pin in source. Add a unit test that recomputes and verifies the constant.

2. **`SparseFile.CreateAsync`** Windows-only implementation per test framework architecture §8.2. Tests against a known size.

3. **`SparseBundleFactory.CreateSparseRawAsync`** — pre-allocates sparse file, builds manifest with constant chunk hashes, computes Merkle root, invokes `syncpub`. Tests verify resulting bundle is sparse on disk and has valid manifest.

4. **DTOs**: `ChunkStateDump`, `ChunkStateEntry`. Update `AgentStateDump` to include `chunkStates[]`. Round-trip serialization tests.

5. **`/api/test/state/agent` enriched** with `chunkStates[]` data from agent's SQLite. Tests.

6. **`TestAgentClient.GetChunkStateAsync`**. Tests.

7. **`NetworkFailureRule.RangeHeaderPattern`** — middleware applies it. Unit tests on rule matching with various Range headers.

8. **Agent-side `ChunkedHugeFileEngine`** — sequential variant first (`MaxParallelChunks: 1`). Unit tests at engine level with stub HTTP server.

9. **Per-chunk download + verify** logic. Tests with valid and tampered chunks.

10. **Parallel variant** with `SemaphoreSlim`. Tests for race-free writes at non-overlapping offsets.

11. **Final Merkle-root check** on all-chunks-verified. Tests with hand-constructed manifest where root mismatches.

12. **Engine selection in state machine** — `manifest.container == "none"` routes to chunked engine. Tests.

13. **`ChunkAssertions`** test helper. Tests.

14. **First end-to-end Phase 7 test**: §7.1 happy-path 1 GB.

15. **Per-chunk resume on network failure**: §7.2.

16. **Sparse-file property self-test**: §5.3.

17. **Agent crash recovery**: §7.3 (10 GB bundle).

18. **Master restart mid-chunked-transfer** test (§6.3).

19. **Cache coalescing under chunked transfer** (§6.6).

20. **Cascade CAL under chunked transfer** (§7.4 — `TwoSegments`).

21. **Chunk hash mismatch / cache corruption** (§6.7).

22. **Parallel chunk concurrency tests** (§6.5) — three variants of `MaxParallelChunks`.

23. **Heavy: 100 GB sparse transfer** (§6.8). Tagged for nightly job.

24. **NAS-snapshot extended** to handle sparse files (§8.3). Tests with deliberate test failure during chunked deploy.

25. **Phase 7 workflow YAML** committed (regular + heavy-nightly update).

After step 25, Phase 7 testing is complete.

---

## 11. Locked Decisions

**Sparse files are the canonical mechanism for testing large chunked bundles.** A 100 GB declared bundle takes ~256 KB on disk. The agent's chunked engine reads zeros, computes a deterministic hash matching the pre-computed manifest, verifies successfully. No production code change required to enable this — the framework's manifest construction does the work.

**Pre-computed zero-chunk hash is a constant.** `ZeroChunk64MBSha256` is pinned in the framework source. A unit test recomputes it on each framework run and asserts equality — defense against any future change to SHA-256 implementation (vanishingly unlikely, but cheap).

**Test sizes are multiples of the 64 MB chunk size**: 1 GB / 10 GB / 100 GB. All chunks are full-size; one constant suffices. Tests don't exercise tail-chunk-size variability; the framework code supports it (per §4.1) but no Phase 7 tests use it.

**100 GB tests are Heavy-tagged**, nightly only. The standard CI workflow uses 1 GB and 10 GB sizes.

**`RangeHeaderPattern` on `NetworkFailureRule` is the chunk-targeting mechanism.** Tests use it to drop specific chunks. The middleware extension is a few lines; the test API surface adds one optional field to an existing record.

**`BytesAttempted` aggregate is the canonical "did we re-download too much" assertion.** Per-chunk `BytesAttempted` accumulates across all attempts (success and failure). Summed across all chunks, it should equal roughly the bundle size on success (or slightly more if chunks retried). For agent-crash-recovery tests, the assertion is `totalAttempted < someThreshold` — catching any case where the resume mechanism broke and the agent re-downloaded already-verified chunks.

**The sparse-file property has a framework self-test** (§5.3) to guard against regressions. Without it, every Phase 7 test would silently start taking seconds longer and storage would explode.

**NAS-snapshot copy is sparse-aware.** For files where on-disk size << logical size, the snapshot writes a metadata record instead of copying bytes. Failure artifacts stay small even when the test deployed a 100 GB bundle.

**Master is chunk-unaware.** The master serves byte-range requests from its cache; doesn't know about chunk boundaries; Phase 4's mechanism handles everything. This is what makes Phase 7 a surgically-scoped change — everything stays inside the agent.

**Cascade CAL invariants hold for chunked transfer.** The number of HTTP requests scales with chunks × agents, but upstream-read counts (master from NAS, relay from master) remain at 1 per (bundle, version). Phase 7 §7.4 verifies this.

**Per-relay failure injection works for chunked transfers** — same Phase 4/5 middleware, same `RangeHeaderPattern` extension. Tests can inject specific chunk failures on a specific relay, leaving other relays and master unaffected.
