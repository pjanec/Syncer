# BATCH-11 Developer Instructions

**Batch:** BATCH-11  
**Phase:** 7 — Chunked Huge-File Transfer  
**Base:** BATCH-10 complete (all Phase 6 tasks done, 20/20 Phase 6 tests passing)  
**Solution Root:** `d:\Work\Syncer\`  
**Report Target:** `d:\Work\Syncer\.dev\syncer\reports\BATCH-11-REPORT.md`

---

## Phase Overview

Phase 7 adds `ChunkedHugeFileEngine` for raw bundles (`container: "none"`) — per-chunk byte-range GET, streaming SHA-256 verification, SQLite-durable chunk state (survives restart), parallel downloads, Merkle root check, and chunk retry policy. It also adds `SparseBundleFactory` (Windows sparse files for large-bundle testing at near-zero disk cost) and `POST /api/cache/evict` on the master.

See `doc/phase7_design.md` for the full design and `doc/phase7_test_design.md` for test specification.

---

## Task Order

Implement in this order to build up dependencies:

1. **SYN-P7-002** — `ChunkState` SQLite table (foundation)
2. **SYN-P7-007** — `SparseBundleFactory` test helper (needed to create test bundles)
3. **SYN-P7-010** — `POST /api/cache/evict` endpoint (small master change; needed by tests)
4. **SYN-P7-001** — `ChunkedHugeFileEngine` (core engine, no SQLite yet)
5. **SYN-P7-003** — Per-chunk download and SHA-256 verification (inner loop)
6. **SYN-P7-004** — Resume from last verified chunk (wire `ChunkState` into engine)
7. **SYN-P7-005** — Final Merkle-root check
8. **SYN-P7-006** — Chunk retry and corruption handling
9. **SYN-P7-008** — Test framework Phase 7 additions
10. **SYN-P7-009** — Phase 7 integration tests

---

## SYN-P7-002: ChunkState SQLite Table

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-002](TASK-DETAIL.md#syn-p7-002-chunkstate-sqlite-table)  
**Design Reference:** phase7_design.md §6.1, §6.3

Add to `AgentDb.cs`:

```sql
CREATE TABLE IF NOT EXISTS ChunkState (
    bundle_id    TEXT    NOT NULL,
    version      TEXT    NOT NULL,
    chunk_index  INTEGER NOT NULL,
    verified     INTEGER NOT NULL DEFAULT 0,
    failure_count INTEGER NOT NULL DEFAULT 0,
    bytes_attempted INTEGER NOT NULL DEFAULT 0,
    last_attempt_at TEXT,
    PRIMARY KEY (bundle_id, version, chunk_index)
);
CREATE INDEX IF NOT EXISTS IX_ChunkState_Bundle ON ChunkState(bundle_id, version);
```

Add `IChunkStateRepository` + `ChunkStateRepository` in `SyncSystem.Agent`:
- `GetVerifiedSetAsync(bundleId, version, ct)` → `HashSet<int>` of verified chunk indices
- `MarkVerifiedAsync(bundleId, version, chunkIndex, ct)` — UPSERT `Verified=1`
- `IncrementFailureAsync(bundleId, version, chunkIndex, bytesAttempted, ct)` — UPSERT increment `FailureCount`, update `LastAttemptAt`
- `ClearAsync(bundleId, version, ct)` — DELETE all rows for that (bundleId, version)
- `GetAllAsync(bundleId, version, ct)` → `IReadOnlyList<ChunkStateRow>` — used by test observability

Register `IChunkStateRepository` as scoped/singleton in `Program.cs`.

---

## SYN-P7-007: SparseBundleFactory Test Helper

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-007](TASK-DETAIL.md#syn-p7-007-sparsebundlefactory-test-helper)  
**Test Design Reference:** phase7_test_design.md §4.1, §5.3

All code goes in the test project `test/SyncSystem.Tests.Integration/Framework/`.

### `SparseFile.cs`
```csharp
public static class SparseFile
{
    // Win32 P/Invoke
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        SafeFileHandle hDevice, uint dwIoControlCode,
        IntPtr lpInBuffer, uint nInBufferSize,
        IntPtr lpOutBuffer, uint nOutBufferSize,
        out uint lpBytesReturned, IntPtr lpOverlapped);

    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    public static async Task CreateAsync(string path, long declaredSizeBytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write,
            FileShare.None, 4096, FileOptions.None);
        DeviceIoControl(fs.SafeFileHandle, FSCTL_SET_SPARSE, IntPtr.Zero, 0,
            IntPtr.Zero, 0, out _, IntPtr.Zero);
        fs.SetLength(declaredSizeBytes);
        await fs.FlushAsync();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(
        [MarshalAs(UnmanagedType.LPWStr)] string lpFileName, out uint lpFileSizeHigh);

    public static long GetSparseSize(string path)
    {
        var low = GetCompressedFileSizeW(path, out var high);
        return ((long)high << 32) | low;
    }
}
```

### `SparseBundleFactory.cs`
- `ZeroChunk64MBSha256` constant: `"sha256:" + Convert.ToHexString(SHA256.HashData(new byte[64*1024*1024])).ToLowerInvariant()`
  > **Pre-compute offline and hard-code** to avoid 64 MB allocation at import time. Compute it once: SHA-256 of 64×1024×1024 zero bytes.
- `CreateSparseRawAsync(TestCluster cluster, string bundleId, string version, long totalSizeBytes, long chunkSizeBytes = 64*1024*1024, BundleScopeSpec? scope = null, CancellationToken ct = default)`:
  1. Create sparse file at NAS publish-source path
  2. Build `chunks[]` array: each full chunk has `ZeroChunk64MBSha256`; tail chunk computes SHA-256 of the last `tailBytes` zero bytes
  3. Compute `groupHash` = `ComputeMerkleRoot(chunks)`
  4. Invoke `syncpub` (same pattern as `PreparedBundles`) with `--container none --chunk-size {chunkSizeBytes}`
  5. Return `PreparedBundle`

---

## SYN-P7-010: POST /api/cache/evict

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-010](TASK-DETAIL.md#syn-p7-010-basic-post-apicacheevict-endpoint)

On master `SyncSystem.Master`:
- `POST /api/cache/evict`: body `{ "bundleId": string, "version": string }`
- Add `EvictAsync(string bundleId, string version)` to `ICacheCoordinator` in `SyncSystem.Cache`
- Implementation: move version directory to `{CacheRoot}/_trash/{bundleId}/{version}/` via `Directory.Move`; update entry state to `NotCached`
- Return 204 on success, 409 if entry is `Filling`, 404 if not in coordinator
- Register endpoint in master `Program.cs`
- Add `TestMasterClient.EvictCacheAsync(string bundleId, string version, ct)` in test framework

---

## SYN-P7-001: ChunkedHugeFileEngine

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-001](TASK-DETAIL.md#syn-p7-001-chunkedhugefileengine-on-agent)  
**Design Reference:** phase7_design.md §3, §5.2, §7.1, §8.1

Create `ChunkedHugeFileEngine.cs` in `SyncSystem.Agent` implementing `ITransferEngine`:
- `ChunkedHugeFileOptions`: `MaxParallelChunks` (default 4), `MaxChunkAttempts` (default 3), `BufferSizeBytes` (default 1 MiB)
- Pre-allocation: `FileStream.SetLength(manifest.File.Size)` on first attempt (only if file doesn't already exist at correct length)
- Concurrency: `SemaphoreSlim(MaxParallelChunks)` draining the work list
- Per-task `FileStream(stagingPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite)` — seek to chunk offset before writing
- `MaxConnectionsPerServer` on `HttpClient` = `MaxParallelChunks`
- Progress: `percentComplete = 100 * completedChunks / totalChunks`
- Engine selection in `StateMachineRunner.SelectEngine`: `manifest.Container == ContainerKind.None && manifest.Chunks?.Count > 0` → `ChunkedHugeFileEngine`
- Wire `ChunkedHugeFileOptions` from `agent.json` `ChunkedHugeFile:` section

---

## SYN-P7-003: Per-Chunk Download and Verification

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-003](TASK-DETAIL.md#syn-p7-003-per-chunk-download-and-verification)  
**Design Reference:** phase7_design.md §4.1, §4.2, §7.1

`TryDownloadAndVerifyAsync(ChunkEntry chunk, string stagingPath, CancellationToken ct)`:
```csharp
var rangeHeader = new RangeHeaderValue(chunk.Offset, chunk.Offset + chunk.Size - 1);
// issue GET with Range header
// expect 206 — fail if not
// stream into FileStream at chunk.Offset via SHA256.TransformBlock (single pass, no re-read)
// final hash compare to chunk.Sha256
// excess-bytes guard: bytesWritten > chunk.Size → fail
// insufficient-bytes guard: bytesWritten < chunk.Size → fail
```

`ChunkResult` record: `bool Success`, `string? Error`  
`DownloadAndVerifyChunkAsync` retry wrapper with backoff: attempt 1 → 5s delay, attempt 2 → 30s, `MaxChunkAttempts` total; calls `IncrementFailureAsync` on each failure.

**Important SHA-256 streaming pattern:**
```csharp
using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
// while reading chunks:
sha.AppendData(buffer.AsSpan(0, bytesRead));
// after all bytes:
var hash = sha.GetCurrentHash();
```
Use `System.Security.Cryptography.IncrementalHash` for `TransformBlock`-equivalent streaming — it's the modern .NET 8 API. Compare `Convert.ToHexString(hash).ToLowerInvariant()` to the manifest's hex hash (strip `sha256:` prefix first).

---

## SYN-P7-004: Resume from Last Verified Chunk

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-004](TASK-DETAIL.md#syn-p7-004-resume-from-last-verified-chunk)  
**Design Reference:** phase7_design.md §2.2, §6.3, §7.1

In `ChunkedHugeFileEngine.ExecuteAsync`:
1. `var verified = await _chunkState.GetVerifiedSetAsync(bundleId, version, ct)`
2. `var workList = manifest.Chunks.Where(c => !verified.Contains(c.Index)).ToList()`
3. Log: `"Resuming chunked transfer: {Verified}/{Total} chunks already verified, downloading {Pending}"`
4. Pre-allocate file (skip if already correct length)
5. Drain work list via `SemaphoreSlim`
6. Call `MarkVerifiedAsync` on each successfully verified chunk

---

## SYN-P7-005: Final Merkle-Root Check

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-005](TASK-DETAIL.md#syn-p7-005-final-merkle-root-check)  
**Design Reference:** phase7_design.md §4.3, §7.1

After all chunks verify:
```csharp
private static string ComputeMerkleRoot(IReadOnlyList<ChunkEntry> chunks)
{
    using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    foreach (var chunk in chunks.OrderBy(c => c.Index))
    {
        var chunkHashHex = chunk.Sha256.StartsWith("sha256:") 
            ? chunk.Sha256[7..] : chunk.Sha256;
        sha.AppendData(Convert.FromHexString(chunkHashHex));
    }
    return "sha256:" + Convert.ToHexString(sha.GetCurrentHash()).ToLowerInvariant();
}
```

After all chunks done: compare `ComputeMerkleRoot(manifest.Chunks)` to `manifest.GroupHash`. Fail with `"groupHash mismatch"` detail if different.

`HandleVerifyAsync` for raw bundles (`container == "none"`): only checks `fileInfo.Length == manifest.File.Size` — no byte re-read (all verification was per-chunk).

---

## SYN-P7-006: Chunk Retry and Corruption Handling

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-006](TASK-DETAIL.md#syn-p7-006-chunk-retry-and-corruption-handling)  
**Design Reference:** phase7_design.md §4.2, §4.4

- `BackoffFor(int attempt)`: 1→5s, 2→30s, ≥3→2min
- Retry loop calls `IncrementFailureAsync` on each failure
- After `MaxChunkAttempts` exhausted: emit `IOperatorMessageService.WarnAsync(...)` with agent ID, bundle, version, chunk index
- Throw `ChunkFailedException` to propagate through `Task.WhenAll` → `TransferResult.Failure`
- State machine → `TransferFailed`; does NOT auto-evict cache

---

## SYN-P7-008: Test Framework Phase 7 Additions

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-008](TASK-DETAIL.md#syn-p7-008-test-framework-phase-7-additions)  
**Test Design Reference:** phase7_test_design.md §4

### New DTOs in `Framework/ChunkStateDtos.cs`
- `ChunkStateDump(string BundleId, string Version, int TotalChunks, int VerifiedCount, IReadOnlyList<ChunkStateEntry> Chunks)` with computed `AllVerified`, `FailedAttempts`
- `ChunkStateEntry(int Index, bool Verified, int FailureCount, long BytesAttempted, DateTimeOffset? LastAttemptAt)`

### `TestAgentClient.cs` additions
- `GetChunkStateAsync(string bundleId, string version, ct)` → `ChunkStateDump?` — calls `GET /api/test/state/agent`, extracts `chunkStates[]`

### `/api/test/state/agent` endpoint enrichment
- Add `chunkStates: []` to the agent test-state response, populated from `IChunkStateRepository.GetAllAsync()`

### `NetworkFailureRule` extension
- Add `string? RangeHeaderPattern = null` (optional; null = match any range, preserving all existing behavior)
- Middleware updated: when `RangeHeaderPattern != null`, also match against the `Range` header value via `Regex.IsMatch`
- Existing behavior unchanged: if `RangeHeaderPattern` is null, no Range header check performed

### PreparedBundles additions
- `PreparedBundles.SparseRaw1GBAsync(cluster, bundleId, version, scope?, ct?)` — 16 chunks × 64 MB via `SparseBundleFactory`
- `PreparedBundles.SparseRaw10GBAsync(...)` — 160 chunks × 64 MB
- `PreparedBundles.SparseRaw100GBAsync(...)` — 1600 chunks × 64 MB (`[Trait("Heavy","true")]` tests only)

### `ChunkAssertions.cs`
```csharp
public static class ChunkAssertions
{
    public static Task AssertAllVerifiedAsync(TestCluster cluster, string agentId, 
        string bundleId, string version, CancellationToken ct = default);
    public static Task AssertVerifiedCountAsync(TestCluster cluster, string agentId,
        string bundleId, string version, int expected, CancellationToken ct = default);
    public static Task AssertChunkAttemptsAsync(TestCluster cluster, string agentId,
        string bundleId, string version, int chunkIndex, int expectedFailureCount,
        CancellationToken ct = default);
}
```

### `agent.json` template extension
Add `"ChunkedHugeFile": { "MaxParallelChunks": 4, "MaxChunkAttempts": 3, "BufferSizeBytes": 1048576 }` to agent config.  
Test framework `AgentProcess.CreateAgent()` env vars allow per-test override.

---

## SYN-P7-009: Phase 7 Integration Tests

**Task Detail Reference:** [TASK-DETAIL.md#syn-p7-009](TASK-DETAIL.md#syn-p7-009-phase-7-integration-tests)  
**Test Design Reference:** phase7_test_design.md §6–§7

All tests in `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`  
All have `[Collection("Phase7")]` and `[Trait("Phase", "7")]`.

**Tests to implement:**

| Test | Topology | Bundle Size |
|------|----------|-------------|
| `ChunkedTransfer_OneGBSparse_AllChunksVerified` | `Minimal` | 1 GB |
| `ChunkedTransfer_ChunkFailure_OnlyThatChunkRetries` | `Minimal` | 1 GB |
| `ChunkedTransfer_MidChunkDrop_ChunkRetriesFromScratch` | `Minimal` | 1 GB |
| `ChunkedTransfer_MultipleChunkFailures_AllEventuallyVerified` | `Minimal` | 1 GB |
| `ChunkedTransfer_PersistentChunkFailure_ReachesVerificationFailed` | `Minimal` | 1 GB |
| `ChunkedTransfer_RecoveryAfterRuleRemoved` | `Minimal` | 1 GB |
| `ChunkedTransfer_MasterRestartMidTransfer` | `Minimal` | 10 GB |
| `ChunkedTransfer_AgentRestart_ResumesFromChunkState` | `Minimal` | 10 GB |
| `ChunkedTransfer_AgentRestartCycle_PreservesChunkState` | `Minimal` | 10 GB |
| `ChunkedTransfer_MaxParallelChunks_1_Sequential` | `Minimal` | 1 GB |
| `ChunkedTransfer_MaxParallelChunks_16_High` | `Minimal` | 1 GB |
| `ChunkedTransfer_NonOverlappingWrites_BytesAtCorrectOffset` | `Minimal` | 1 GB |
| `ChunkedTransfer_CacheCoalescing_5Agents_OneNasRead` | `MasterPlusAgents(5)` | 1 GB |
| `ChunkedTransfer_TwoSegments_OneNasReadOneMasterReadPerRelay` | `TwoSegments(2,2)` | 1 GB |
| `ChunkedTransfer_CacheCorruption_ChunkHashMismatch` | `Minimal+1` | 1 GB |
| `ChunkedTransfer_CacheCorruption_EvictAndRetrySucceeds` | `Minimal+1` | 1 GB |
| `ChunkedTransfer_MerkleRootMismatch_RejectsBundle` | `Minimal` | 1 GB |
| `SparseBundleFactory_FileIsActuallySparse` | none | 1 GB |
| `ZeroChunk64MBSha256_ConstantMatchesComputedValue` | none | — |
| `ChunkedTransfer_Heavy_100GBSparse_SingleAgent` `[Trait("Heavy","true")]` | `Minimal` | 100 GB |

**Notes on corruption test setup:**
`ChunkedTransfer_CacheCorruption_*` tests:
1. Deploy bundle to Agent-A (standard zip agent, forces NAS read into master cache)
2. Corrupt 1 byte in the cached file at a known offset within chunk 5's range
3. Deploy to Agent-B (chunked engine) → chunk 5 hash mismatch → `VerificationFailed`
4. For `EvictAndRetrySucceeds`: call `TestMasterClient.EvictCacheAsync(...)` → retry intent → success

**RangeHeaderPattern for chunk 5 targeting:**
Chunk 5 offset = `5 * 64 * 1024 * 1024 = 335544320`  
Pattern: `@"^bytes=335544320-"`

Create `Phase7CollectionDef.cs` in `test/.../Phase7/` (or in the Framework folder).

---

## TASK-TRACKER Updates

After all Phase 7 tests pass, mark `doc/TASK-TRACKER.md`:
- SYN-P7-001 through SYN-P7-010 → `[x]`

---

## Build and Test Requirements

```powershell
cd d:\Work\Syncer
dotnet build SyncSystem.sln -c Debug               # 0 errors
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=7"   # all pass
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=6"   # 20/20 no regression
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=5"   # 12/12 no regression
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4"   # 24/24 no regression
```

**Do NOT run Heavy tests** (100 GB) unless explicitly available. They require `[Trait("Heavy","true")]` filter. The standard Phase 7 filter skips them.

---

## Key Context Files

**Design docs:**
- `doc/phase7_design.md` — full Phase 7 architecture
- `doc/phase7_test_design.md` — test specification with code examples (§7.1–§7.4 has full assertion code)
- `doc/TASK-DETAIL.md` — per-task success conditions (SYN-P7-001 through SYN-P7-010)

**Existing codebase:**
- `src/SyncSystem.Agent/StateMachineRunner.cs` — `SelectEngine` method, `HandleStageAsync` where engine is called
- `src/SyncSystem.Agent/AgentDb.cs` — schema migrations (add `ChunkState` here)
- `src/SyncSystem.Agent/Program.cs` — DI registration (add `IChunkStateRepository`, `ChunkedHugeFileOptions`)
- `src/SyncSystem.Cache/CacheCoordinator.cs` — add `EvictAsync` to `ICacheCoordinator`
- `src/SyncSystem.Master/Endpoints/` — add `CacheEvictEndpoints.cs` or extend existing
- `test/.../Framework/TestAgentClient.cs` — add `GetChunkStateAsync`
- `test/.../Framework/TestClusterTopologyBuilder.cs` — `Minimal()`, `MasterPlusAgents(n)`, `TwoSegments(a,b)` topologies (check if they exist already; add if not)
- `test/.../Phase6/Phase6IntegrationTests.cs` — pattern reference for test structure

## Critical Technical Notes

1. **`IncrementalHash` not `SHA256.TransformBlock`**: Use `System.Security.Cryptography.IncrementalHash.CreateHash(HashAlgorithmName.SHA256)` for streaming hash. The `SHA256.TransformBlock` API is on `HashAlgorithm` which is not thread-safe; `IncrementalHash` is the modern API.

2. **`FileShare.ReadWrite`**: The staging file must be opened with `FileShare.ReadWrite` so multiple concurrent chunk tasks can write to different offsets simultaneously. Each task gets its own `FileStream` positioned at the chunk's offset.

3. **Sparse file `SetLength`**: `FileStream.SetLength` on a file in a NTFS sparse-file-aware path creates logical zeros without physical allocation. This is safe for the pre-allocation step.

4. **`ZeroChunk64MBSha256` constant**: Compute this value ONCE and hard-code it in `SparseBundleFactory.cs`. Do NOT compute it at class initialization — `new byte[64*1024*1024]` allocates 64 MB. Pre-compute offline and embed as a string literal.

5. **Chunk offset formula**: `chunk.Offset = chunk.Index * chunkSizeBytes`. The `ChunkEntry` in the manifest carries both `Offset` and `Size` fields — use them directly.

6. **Corpus tests use sparse files**: A "1 GB bundle" in tests is a sparse NTFS file — logical size = 1 GB, physical disk usage < 10 MB. All bytes read back as zeros. The `ZeroChunk64MBSha256` constant matches because all chunk bytes are zero.

7. **`Range` header**: Use `HttpRequestMessage` with a `RangeHeaderValue`. The server must support byte-range requests. The existing master cache endpoint already supports byte ranges via `Results.File` / `FileStreamResult`.

8. **Manifest `GroupHash` format**: `"sha256:<lowercase hex>"` — same as chunk hashes. Use `"sha256:" + Convert.ToHexString(bytes).ToLowerInvariant()`.
