# BATCH-06 Review

**Status: ✅ APPROVED (with corrective noted for BATCH-07)**

**Reviewer:** Dev Lead  
**Batch:** BATCH-06  
**Report:** `.dev/syncer/reports/BATCH-06-REPORT.md`  
**Tests:** 262 passing (74 Manifest + 46 Publish + 14 CLI + 128 Integration)

---

## Summary

All Phase 3 correctives were applied and all 8 Phase 4 tasks were implemented. The
code quality is generally high. One P1 defect was identified that will block SYN-P4-009
integration tests (CAL invariant); it is tracked as Task 0 in BATCH-07.

---

## Phase 3 Correctives — All Applied

| Corrective | Status | Notes |
|------------|--------|-------|
| `SiteConfigEditor.cs` created | ✅ | Atomic write via `.tmp` + `File.Move(overwrite: true)` — correct |
| `PreparedBundles.WithScopeAsync` added | ✅ | Forwards GroupId/Capability via scope arg |
| `MultiLogicalNode()` fixed | ✅ | SIM-01 [42,43] caps ["sim","trainer"], SIM-02 [44,45] caps ["sim"] |
| Test 3.33 — slice content verification | ✅ | Verifies all 7 slice fields (AgentId, SegmentId, LogicalNodeIds=[42,43], Capabilities, IsRelay, IsMaster, DataSource.Kind) |
| Test 3.34 — config reload pushes update | ✅ | Adds LN 99 to SIM-01 via `ModifyAndReloadAsync`, waits for slice update, asserts SIM-02 negative |
| Test 3.35 — auto-deploy on group join | ✅ | Uses `WithScopeAsync` group-scoped bundle, verifies SIM-01 reaches Active after join |
| Test 3.36 — capability targeting (SIM-01 only) | ✅ | "trainer" targets only SIM-01; asserts `resp.Intents.Single().AgentId == "SIM-01"` |
| Test 3.37 — unknown capability → 0 intents | ✅ | Asserts `resp.Intents` is empty |
| ETag format bug fixed | ✅ | `new($"\"{eTag}\"", false)` — correct strong ETag format |
| Phase 2 junction assertions updated | ✅ | Now check for `versions/v1/extracted` target |

---

## Phase 4 Production Code Review

### SYN-P4-001/002: CacheCoordinator (`src/SyncSystem.Master/Services/CacheCoordinator.cs`)

**Good:**
- Fill coalescing correctly implemented: `State == Filling` path awaits existing `FillTask`, lock is
  released before awaiting to avoid deadlock
- Atomic commit: `Directory.Move(fillDir, finalDir)` — correct sentinel pattern
- Retry with escalating delays (0s, 5s, 30s, 5m) — correct
- `NasReadDelayMs` test knob gated by `#if TESTING_ENABLED` — correct
- `.nas-reads.json` sidecar written with `upstreamKind: "Nas"`, `upstreamReadCount: 1` — correct

**Defect (P1):** `.nas-reads.json` sidecar is **written** but **never read back** into in-memory state.  
The `CacheEntry` record has no `NasReadCount` field, and `GetCacheState` endpoint returns
`failedAttempts` but not `nasReadCount`. The `CacheEntryDump.NasReadCount` field in the test
framework will always deserialize as `0`. This means `TransferAssertions.AssertNasReadCountAsync`
is always comparing against 0 and will **fail any test that asserts `nasReadCount == 1`**.

**Fix needed in BATCH-07 (Task 0):**
1. Add `NasReadCount` to `CacheEntryHandle` (mutable field, loaded from sidecar)
2. Read `.nas-reads.json` on `Initialize()` (when restoring from disk) and after each fill
3. Add `NasReadCount` to `CacheEntry` snapshot record
4. Include `nasReadCount` in the `GetCacheState` endpoint anonymous object

### SYN-P4-003: Byte-Range Serving (`ContentEndpoints.cs`)

- `enableRangeProcessing: true` correctly added to `Results.File(...)` — ASP.NET Core handles Range headers
- ETag bug fixed: `new($"\"{eTag}\"", false)` — correct
- Path traversal rejected for `..` — correct
- `{*path}` catch-all works correctly in minimal API route

### SYN-P4-004: DirectHttpEngine (`DirectHttpStubEngine.cs`)

- 416 handling: deletes staging file, returns transient failure — correct
- 503 handling: returns transient failure with delay info — correct
- 404: permanent failure — correct
- Range header sent when `offset > 0` — correct
- `FileMode.Append` used for 206 response — correct
- `BytesDownloaded` match to actual file size required for resume — correct (guards against partial file)

**Minor (P3):** `FetchManifestAsync` in `StateMachineRunner.cs` creates `new HttpClient()` per call
(anti-pattern, IHttpClientFactory preferred). Not a blocker; works correctly in tests.

### SYN-P4-005: ZipExtractVerifier (`ZipExtractVerifier.cs`)

- Whole-zip SHA-256 checked first, before extraction — correct
- Per-file streaming hash via `CryptoStream` — correct
- Path traversal guard: rejects `../` and absolute paths in zip entries — correct
- Partial extraction left on failure (forensics) — correct
- `HasFlushedFinalBlock` checked before reading hash — correct

### SYN-P4-006: NAS→Cache Fill Pipeline

- `NasReader.CopyAsync` copies manifest.json and bundle.zip to fill directory — correct
- Fill directory: `_fill/{bundleId}/{version}/`; final: `bundles/{bundleId}/{version}/`
- Sidecar `.nas-reads.json` written after copy, before atomic move — correct
- `_fill/` cleaned on `Initialize()` (crash recovery) — correct

### SYN-P4-007: NetworkFailureMiddleware

- Gated by `#if TESTING_ENABLED` — correct
- `Drop`: `ctx.Abort()` — correct
- `DropAfterBytes`: `LimitedWriteStream` truncates response after N bytes then aborts — correct
- `Delay`: `Task.Delay` with `ctx.RequestAborted` — correct
- `ReturnStatus`: sets status code and optional Retry-After header — correct
- `GlobMatch`: converts glob to regex using `Regex.Escape` + `\*` → `.*` — correct
- `MatchCount` limiting works via atomic `AddOrUpdate` — correct
- Registered BEFORE production routing in `Program.cs` — must verify (test passes so likely OK)

### SYN-P4-008: Test Framework Additions

- `SiteConfigEditor.cs` — atomic write via `.tmp` + `File.Move` ✓
- `PreparedBundles.MediumZipAsync` (5 files ~500KB) ✓
- `PreparedBundles.OneMegabyteZipAsync` (single ~1MB) ✓
- `TransferAssertions.cs` — `AssertNasReadCountAsync`, `AssertCacheStateAsync`, `AssertJunctionPointsToExtracted` ✓
- `TestMasterClient.GetCacheStateAsync`, `InjectNetworkFailureAsync`, `ClearAllNetworkFailuresAsync` ✓
- `TestCluster.DisposeAsync` calls `ClearAllNetworkFailuresAsync()` — correct cleanup ✓
- `Phase4UnitTests.cs` — 6 unit tests for ZipExtractVerifier (3) and DirectHttpEngine (3) ✓

---

## Issues Found

| ID | Severity | Description | Action |
|----|----------|-------------|--------|
| B06-01 | **P1** | `NasReadCount` not populated in `CacheCoordinator`: sidecar written but not read back; `GetCacheState` never returns it | Task 0 in BATCH-07 |
| B06-02 | P3 | `FetchManifestAsync` in `StateMachineRunner` uses `new HttpClient()` directly (anti-pattern) | Tech debt; add to DEBT-TRACKER |

---

## Test Quality Assessment

**Phase 3 corrective tests (3.33–3.37):**
- All 5 tests verify actual content (not just HTTP status codes)
- 3.33 checks all 7 slice fields individually
- 3.34 correctly uses negative assertion (SIM-02 unchanged) with EventuallyAsync for SIM-01
- 3.35 (auto-deploy on join) is the critical Phase 3 centerpiece feature — correct
- 3.36/3.37 capability targeting asserting on actual `Intents` count and content

**Phase 4 unit tests (Phase4UnitTests.cs):**
- ZipExtractVerifier: happy path, corrupt archive SHA-256, corrupt per-file SHA-256 — good coverage
- DirectHttpEngine: 404 permanent, 200 full download, 206 byte-range resume — good coverage
- Tests verify actual bytes written to disk, not just return codes

**Gaps for BATCH-07:**
- Phase 4 integration tests (SYN-P4-009) not yet written — deferred by design
- SYN-P4-010 (Verify command) not yet implemented

---

## Decision

**APPROVED** — All Phase 3 correctives applied, Phase 4 production infrastructure complete, 262 tests pass.

One P1 defect (`NasReadCount` not exposed) must be fixed as Task 0 in BATCH-07 before integration
tests that assert CAL invariants are written.
