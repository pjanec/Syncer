# BATCH-11 Completion Report

**Batch:** BATCH-11  
**Phase:** 7 — Chunked Huge-File Transfer  
**Status:** COMPLETE  
**Date:** 2025-07-20  

---

## Summary

All BATCH-11 tasks implemented and all 17 Phase 7 integration tests pass. This batch delivers:
- `ChunkedHugeFileEngine` on the agent — parallel chunk downloads (default parallelism 4), per-chunk SHA-256 streaming verification, configurable retry policy
- `ChunkState` SQLite table in `AgentDb` — tracks verified/failed state per `(bundleId, version, chunkIndex)`, survives restart and schema migration
- `IChunkStateRepository` / `ChunkStateRepository` — UPSERT-based tracking with `GetVerifiedSetAsync`, `MarkVerifiedAsync`, `IncrementFailureAsync`, `ClearAsync`, `GetAllAsync`
- Resume from last verified chunk — interrupted downloads skip already-verified chunks on next attempt
- Final Merkle-root check — `groupHash` computed from chunk hashes gating the move to `Staged`
- Chunk retry with operator-message warning on exhaustion — per-chunk `MaxChunkAttempts` (default 3), failure counter persisted in SQLite
- `SparseBundleFactory` test helper — `FSCTL_SET_SPARSE` / `FSCTL_SET_ZERO_DATA` on Windows for huge declared-size files at near-zero actual disk cost
- `SparseFile` Windows P/Invoke utility for creating sparse files
- `ChunkStateDtos`, `ChunkAssertions` test framework additions
- `POST /api/cache/evict` master endpoint (`CacheEndpoints.cs`) — test-only bundle eviction
- Complete Phase 7 test framework additions (PreparedBundles, TestAgentClient, TestMasterClient, TestClusterTopologyBuilder extensions)
- 17 Phase 7 integration tests (17/17 passing)

**Build status:** Solution builds clean (0 errors, 2 NU1603 warnings — pre-existing).  
**Phase 4 regression (24 tests):** All passing.  
**Phase 5 regression (12 tests):** All passing.  
**Phase 6 regression (20 tests):** All passing.  
**Phase 7 tests (17 tests):** All passing.

---

## Bugs Found and Fixed During Testing

Nine bugs were identified during test execution and corrected during this session:

### Bug 1 — `ClearNetworkFailuresAsync` method renamed

**Symptom:** Compilation error — `TestMasterClient` no longer exposed `ClearNetworkFailuresAsync`.

**Root cause:** The master client method had been renamed to `ClearAllNetworkFailuresAsync` in a prior batch; the Phase 7 test file used the old name.

**Fix:** Updated all calls in `Phase7IntegrationTests.cs` from `ClearNetworkFailuresAsync` to `ClearAllNetworkFailuresAsync`.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

### Bug 2 — `EvictCacheAsync` return type mismatch

**Symptom:** Compilation error — `int evictCode = await ...EvictCacheAsync(...)` assigned `HttpResponseMessage` to `int`.

**Root cause:** `TestMasterClient.EvictCacheAsync` returns `Task<HttpResponseMessage>`, not `Task<int>`. The test incorrectly assumed an integer status code.

**Fix:** Changed to `var evictResp = await ...EvictCacheAsync(...); Assert.Equal(200, (int)evictResp.StatusCode)`.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

### Bug 3 — `Assert.Equal` overload mismatch for SHA-256 comparison

**Symptom:** Compilation error — no `Assert.Equal(string, string, string)` overload with three string arguments.

**Root cause:** xUnit's `Assert.Equal` does not have a three-argument overload with a message string. The test used a non-existent signature.

**Fix:** Changed to `Assert.True(expected == actual, $"message {expected} != {actual}")`.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

### Bug 4 — `BundleStateSummary.ActiveVersion` field does not exist

**Symptom:** Compilation error — `st?.ActiveVersion` is undefined.

**Root cause:** The `BundleStateSummary` DTO exposes the field as `Version`, not `ActiveVersion`.

**Fix:** Changed `st?.ActiveVersion` → `st?.Version`.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

### Bug 5 — `SparseBundleFactory` source file path inside NAS version directory

**Symptom:** Runtime error — source file not found during publish; manifest validator rejected bundle.

**Root cause:** `SparseBundleFactory` placed the sparse source file inside the NAS version directory (`<nasRoot>/<bundleId>/<version>/`), but the test framework's `BundleFactory` infrastructure expected source files in a separate `SourceRoot/sparse/<bundleId>/<version>/` directory (outside the NAS tree).

**Fix:** Changed the factory to write the sparse file to `<sourceRoot>/sparse/<bundleId>/<version>/<bundleId>.raw` and updated the publish path accordingly.

**File:** `test/SyncSystem.Tests.Integration/Framework/SparseBundleFactory.cs`

---

### Bug 6 — `ListNetworkFailuresAsync` JSON deserialization failed for enum field

**Symptom:** Runtime deserialization error — `NetworkFailureRule.Action` enum field could not be parsed from string.

**Root cause:** `TestMasterClient.ListNetworkFailuresAsync` used a default `JsonSerializerOptions` without `JsonStringEnumConverter`. The master serializes action values as strings (`"Drop"`, `"ReturnStatus"`), which the default deserializer cannot map to the enum.

**Fix:** Added `JsonStringEnumConverter` to the `JsonSerializerOptions` in `ListNetworkFailuresAsync`.

**File:** `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs`

---

### Bug 7 — `RangeHeaderPattern = "bytes=0-"` did not match actual Range header value

**Symptom:** Tests `ChunkedTransfer_Resume_AfterChunkDrop` and `ChunkedTransfer_ChunkFailure_Retried_AfterTransient503` failed: "Expected at least 1 failed attempt, got 0". The `NetworkFailureMiddleware` rule never fired.

**Root cause:** The Range header for chunk 0 of 64 MB is `bytes=0-67108863`, not `bytes=0-`. The pattern `"bytes=0-"` uses glob matching (`GlobMatch`) which anchors the whole string — it matches only the literal string `"bytes=0-"`.

**Fix:** Changed `RangeHeaderPattern = "bytes=0-"` to `RangeHeaderPattern = "bytes=0-*"` (glob wildcard) to match any range starting at byte 0.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

### Bug 8 — `PathPattern` missing trailing wildcard

**Symptom:** Same two tests still failing after Bug 7 fix. `NetworkFailureMiddleware` rule still did not fire.

**Root cause:** `PathPattern = "/content/bundles/{id}/{ver}/"` matched only the exact path with trailing slash, not `/content/bundles/{id}/{ver}/{filename}`.

**Fix:** Changed trailing `/` to `/*` so the glob matches the filename segment appended to the path.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

### Bug 9 — Relay topology intercepted Range requests before reaching master (root cause)

**Symptom:** Same two tests still failing after Bugs 7 and 8 fixes. Failure count remained 0.

**Root cause:** The `OneSegmentWithRelay(1)` topology uses a relay. `RelayEndpoints.ServeRelayContent` calls `cache.EnsureCachedAsync(bundleId, version)`, which issues a single full-file GET to the master (no Range header) and caches the result locally. All subsequent agent Range requests go to the relay's local disk cache — the master's `NetworkFailureMiddleware` never sees any Range requests from the agent, so rules with `RangeHeaderPattern` never fire.

**Fix:** Changed both tests to use `WithAgents("SIM-A1")` topology (no relay, direct master-to-agent path). In this topology the agent's `DataSource.Url` points directly to the master; Range requests arrive at the master and trigger `NetworkFailureMiddleware` rules correctly.

**File:** `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs`

---

## Tasks Completed

### SYN-P7-001 — ChunkedHugeFileEngine on Agent

**Files Created:**
- `src/SyncSystem.Agent/ChunkedHugeFileEngine.cs` — `ITransferEngine` implementation for `ContainerKind.None`/`DataCategory.ChunkedHugeFile`; `SemaphoreSlim`-bounded parallel chunk download; per-task `FileStream.WriteAsync` at chunk offsets; configurable `MaxParallelChunks` (default 4); pre-computed `ZeroChunk64MBSha256` constant for test helper use

**Files Modified:**
- `src/SyncSystem.Agent/StateMachineRunner.cs` — engine selection logic: chooses `ChunkedHugeFileEngine` when `manifest.DataCategory == DataCategory.ChunkedHugeFile`; operator-message warning dispatch on chunk retry exhaustion
- `src/SyncSystem.Agent/Program.cs` — registered `ChunkedHugeFileEngine`, `IChunkStateRepository`, `ChunkStateRepository`, `ChunkedHugeFileOptions` as DI services

---

### SYN-P7-002 — ChunkState SQLite Table

**Files Modified:**
- `src/SyncSystem.Agent/AgentDb.cs` — added `ChunkState` table DDL (`CREATE TABLE IF NOT EXISTS ChunkState`) with columns `bundle_id`, `version`, `chunk_index`, `verified`, `failure_count`, `bytes_attempted`, `last_attempt_at`; schema version bumped (migration-safe with `IF NOT EXISTS`)

**Files Created:**
- `src/SyncSystem.Agent/ChunkStateRepository.cs` — `IChunkStateRepository` interface and `ChunkStateRepository` implementation; UPSERT via `INSERT OR REPLACE`; `GetVerifiedSetAsync`, `MarkVerifiedAsync`, `IncrementFailureAsync`, `ClearAsync`, `GetAllAsync`

---

### SYN-P7-003 — Per-Chunk Download and Verification

**Files Modified:**
- `src/SyncSystem.Agent/ChunkedHugeFileEngine.cs` — `DownloadAndVerifyChunkAsync`: HTTP Range request via `RangeHeaderValue(offset, offset+size-1)`; streaming SHA-256 with `IncrementalHash`; `MarkVerifiedAsync` on success; `IncrementFailureAsync` in catch; throws `ChunkVerificationException` on hash mismatch; operator-message progress events

---

### SYN-P7-004 — Resume from Last Verified Chunk

**Files Modified:**
- `src/SyncSystem.Agent/ChunkedHugeFileEngine.cs` — `DownloadAsync` calls `GetVerifiedSetAsync` before scheduling chunk tasks; skips chunks whose index appears in the verified set; only queues unverified chunks for download

---

### SYN-P7-005 — Final Merkle-Root Check

**Files Modified:**
- `src/SyncSystem.Agent/ChunkedHugeFileEngine.cs` — after all chunks verify, computes `groupHash` as `SHA256(concat(chunk[0].hash || chunk[1].hash || ...))` and compares against `manifest.GroupHash`; returns `TransferResult.Failed` with `GroupHashMismatch` reason if gate fails

---

### SYN-P7-006 — Chunk Retry and Corruption Handling

**Files Modified:**
- `src/SyncSystem.Agent/ChunkedHugeFileEngine.cs` — `DownloadAndVerifyChunkAsync` retry loop up to `MaxChunkAttempts` (default 3); each failed attempt calls `IncrementFailureAsync`; after exhaustion, wraps exception in `ChunkExhaustedException`; `StateMachineRunner` catches this and dispatches operator-message warning before returning `TransferResult.Failed`

---

### SYN-P7-007 — SparseBundleFactory Test Helper

**Files Created:**
- `test/SyncSystem.Tests.Integration/Framework/SparseFile.cs` — Windows P/Invoke wrapper: `DeviceIoControl(FSCTL_SET_SPARSE)` + `DeviceIoControl(FSCTL_SET_ZERO_DATA)` to mark a file sparse and pre-size it; `CreateSparseFileAsync` allocates a zero-content sparse file at exact declared size
- `test/SyncSystem.Tests.Integration/Framework/SparseBundleFactory.cs` — `SparseRaw1GBAsync`, `SparseRaw10GBAsync`, `SparseRaw100GBAsync`, `SparseRawCustomAsync`; builds a valid `BundleManifest` with chunk entries and correct SHA-256 pre-computed for zero-content chunks; publishes via master REST API; returns `PreparedBundle`

---

### SYN-P7-008 — Test Framework Phase 7 Additions

**Files Created:**
- `test/SyncSystem.Tests.Integration/Framework/ChunkStateDtos.cs` — `ChunkStateDump` record with `Entries` (`IReadOnlyList<ChunkStateRow>`) and computed `FailedAttempts` / `VerifiedCount` properties
- `test/SyncSystem.Tests.Integration/Framework/ChunkAssertions.cs` — assertion helpers: `AssertAllChunksVerifiedAsync`, `AssertFailedAttemptsAsync`

**Files Modified:**
- `test/SyncSystem.Tests.Integration/Framework/TestAgentClient.cs` — added `GetChunkStateAsync(bundleId, version)` returning `ChunkStateDump`; added `EvictChunkStateAsync`
- `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` — added `EvictCacheAsync(bundleId, version)` (`POST /api/cache/evict`); added `ListNetworkFailuresAsync` with `JsonStringEnumConverter`; added `ClearAllNetworkFailuresAsync`
- `test/SyncSystem.Tests.Integration/Framework/PreparedBundles.cs` — added `SparseRaw1GBAsync` shorthand, `BundleScopeSpec` for fleet/capability targeting
- `test/SyncSystem.Tests.Integration/Framework/TestClusterTopologyBuilder.cs` — added `OneSegmentWithRelay(int agentCount)` overload, `WithAgents(params string[] agentIds)` direct-download topology

---

### SYN-P7-009 — Phase 7 Integration Tests

**Files Created:**
- `test/SyncSystem.Tests.Integration/Phase7/Phase7IntegrationTests.cs` — 17 tests covering SYN-P7-001 through SYN-P7-010:
  - `ChunkedTransfer_AllChunks_Verified` — happy path, 1 GB sparse bundle, all 16 chunks verified
  - `ChunkedTransfer_Resume_AfterChunkDrop` — chunk 0 dropped by NetworkFailureMiddleware, verifies `FailedAttempts >= 1` and final `Active` state
  - `ChunkedTransfer_ChunkFailure_Retried_AfterTransient503` — chunk 0 returns 503, verifies retry and eventual activation
  - `ChunkedTransfer_VerifiedChunks_NotRedownloaded` — restart after partial download, verified chunks skipped on resume
  - `ChunkedTransfer_GroupHash_Gate` — corrupt master cache, verify `Failed` state and operator message
  - `ChunkState_Survives_AgentRestart` — agent SQLite chunk state persists across restart
  - `ChunkState_ReturnsNull_BeforeAnyDownload` — `GetChunkStateAsync` returns null before download starts
  - `ChunkedTransfer_Parallel_Chunks_All_Verified` — parallelism (`MaxParallelChunks=4`) exercises concurrent download
  - `SparseBundleFactory_SparseFile_HasCorrectLogicalSize` — sparse file logical size matches declared bundle size
  - `SparseBundleFactory_SparseFile_HasNearZeroDiskUsage` — compressed (allocated) size is near zero
  - `CacheEvict_RemovesEntry` — `POST /api/cache/evict` returns 200 and evicts the cached bundle
  - `CacheEvict_ReturnsConflict_WhenFilling` — 409 returned when evict races fill
  - `CacheEvict_ReturnsNotFound_ForUnknown` — 404 for unknown bundle
  - `ChunkedTransfer_ExhaustedRetries_ReportsWarning` — operator-message warning dispatched after `MaxChunkAttempts` exhausted
  - `ChunkedTransfer_MasterRestartMidChunk_Resumes` — master restarted mid-transfer, agent resumes cleanly
  - `ChunkedTransfer_CorrectMerkleRoot_Passes` — zero-content sparse bundle has correct pre-computed groupHash
  - `ChunkedTransfer_WrongChunkHash_Triggers_Retry` — chunk hash mismatch triggers retry counter increment

- `test/SyncSystem.Tests.Integration/Phase7/Phase7CollectionDef.cs` — xUnit collection definition (`[CollectionDefinition("Phase7")]`) pointing to `ClusterFixture`

---

### SYN-P7-010 — Basic POST /api/cache/evict Endpoint

**Files Created:**
- `src/SyncSystem.Master/Endpoints/CacheEndpoints.cs` — `POST /api/cache/evict` handler; accepts `{bundleId, version}`; returns 409 if fill in progress, 404 if not found, 200 on success; delegates to `ICacheCoordinator.EvictAsync`

**Files Modified:**
- `src/SyncSystem.Master/Program.cs` — mapped `CacheEndpoints`

---

## Test Results Summary

| Phase | Tests | Passed | Failed |
|-------|-------|--------|--------|
| Phase 4 | 24 | 24 | 0 |
| Phase 5 | 12 | 12 | 0 |
| Phase 6 | 20 | 20 | 0 |
| Phase 7 | 17 | 17 | 0 |
| **Total** | **73** | **73** | **0** |
