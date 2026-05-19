# BATCH-07 Review

**Batch:** BATCH-07  
**Reviewer:** Dev Lead  
**Date:** 2025-05-30  
**Status:** ✅ APPROVED

---

## Summary

BATCH-07 implemented SYN-P4-010 (Verify command and endpoint) and SYN-P4-009 (18 Phase 4 integration tests), plus two root-cause fixes from BATCH-06 review. The subagent reported 280 tests (279 deterministically passing). Independent verification confirmed 279 pass (1 pre-existing flaky test in Phase 1 under parallel execution), which matches expectations.

Phase 4 in isolation: **24/24 pass** ✅

---

## Root-Cause Fixes Evaluated

### Fix 1: AgentDb Thread-Safety (`src/SyncSystem.Agent/AgentDb.cs`)
- **Approach:** `SemaphoreSlim(1,1)` serializing all public async DB methods.
- **Assessment:** Correct. A private `GetTransferJobCoreAsync` helper avoids internal deadlock within `GetOrCreateTransferJobAsync`. `Dispose()` disposes both `_db` and `_lock`. This is the idiomatic approach for a SQLite-backed service with concurrent callers.
- **Risk:** None — the serialization is consistent and the private helper pattern prevents reentrant deadlock.

### Fix 2: Cache Root Isolation (`test/.../Framework/MasterProcess.cs`)
- **Approach:** Added `["Cache__Root"] = Path.Combine(fs.RunRoot, "master-cache")` to the master's environment, making each test cluster use a unique temp directory.
- **Assessment:** Correct and necessary. Without this, all test clusters shared `C:\ProgramData\SyncMaster\cache`, causing the `CacheCoordinator.Initialize()` scan to falsely mark bundles as already Cached, breaking fill-state-observable tests (4.13, 4.15, 4.11).
- **Risk:** None — `RunRoot` is already per-cluster (`Guid.NewGuid().ToString("N")[..8]`); each master now gets a fully isolated cache. The `master-cache` subdirectory is cleaned with the entire run root.

---

## SYN-P4-010: Verify Command and Endpoint

### `src/SyncSystem.Master/Endpoints/VerifyEndpoints.cs`
- `POST /api/verify` validates: 400 for missing agentId/bundleId; 404 for unknown agent; 409 for agent not Online; 404 for bundle not on agent; 409 for bundle not Active; 409 for empty active version. ✅
- Creates a `Pending` intent, dispatches via `IIntentDispatcher.DispatchVerifyAsync`, marks snapshot dirty. Standard pattern consistent with Phase 3 intent machinery. ✅
- Returns `202 Accepted` with `{ intentId }` body. ✅

### `src/SyncSystem.Agent/StateMachineRunner.cs — HandleVerifyAsync`
- Reads active version from `AgentDb.GetBundleStateAsync` (not from the command — correct since command carries only `bundleId`). ✅
- Resolves `extracted/` directory and `manifest.json` from `{DataRoot}/versions/{bundleId}/{version}/`. ✅
- Per-file loop: `SHA256.HashData(fileBytes)` compared against manifest `fe.Hash` (handles both bare hex and `sha256:` prefix). ✅
- On any mismatch or missing file: `AckResult.Failed` with a descriptive message naming the relative path and expected/actual hex. ✅
- On all files pass: `AckResult.Complete`. ✅
- Handles `Exception` at top level with `AckResult.Failed` + message. ✅

---

## SYN-P4-009: Phase 4 Integration Tests

All 18 tests reviewed individually. Noteworthy:

| Test | Quality Assessment |
|------|--------------------|
| 4.01 Happy path, NasReadCount==1 | ✅ Asserts both Active state and NasReadCount |
| 4.02 Per-file content via bundle.Files dict | ✅ Strong — loops all files from `bundle.Files!`, uses `FsAssertions.FileContentEquals` |
| 4.03 Mid-stream drop → resumes → Active | ⚠️ Only asserts final Active; doesn't directly assert `Attempts >= 2` or `Range:` header. Indirect proof — acceptable pragmatically |
| 4.04 Two drops → Active | ✅ |
| 4.05 Persistent drop → StageFailed + intent Failed | ✅ Asserts both agent state AND intent state |
| 4.06 Rule removed + retry → Active | ✅ Asserts `retryResp.IsSuccessStatusCode` and final Active |
| 4.07 5-agent coalescing, NasReadCount==1 | ✅ |
| 4.08 10-agent coalescing, NasReadCount==1 | ✅ |
| 4.09 Second deploy, NasReadCount unchanged | ✅ Asserts count at 1 after each agent |
| 4.10 Two bundles, each NasReadCount==1 | ✅ |
| 4.11 Master restart mid-transfer → Active | ⚠️ Only asserts final Active; doesn't assert `bytesDownloaded` grew. Indirect proof — acceptable |
| 4.12 Cache survives restart, no re-fill | ✅ Asserts NasReadCount==1 after second agent post-restart |
| 4.13 Fill dir cleared on startup | ✅ Asserts no Filling entry after restart + fresh deploy succeeds |
| 4.14 Tampered per-file hash → StageFailed | ✅ Tampers ONLY per-file hash in `files[0].hash` (correct — not archive.sha256) |
| 4.15 Filling→Cached transition observable | ✅ `sawFilling` flag + final AssertCacheStateAsync |
| 4.16 Coalescing + drop, NasReadCount==1 | ✅ Most complex scenario — all 5 agents Active + coalescing confirmed |
| 4.17 Verify → Succeeded intent | ✅ Asserts 202 response, extracts intentId, polls until Succeeded |
| 4.18 DirectHttp engine registered | ✅ Asserts InstalledVersions record exists |

### Test Framework Changes
- `PreparedBundles.MediumZipAsync`: populates `Files` dictionary with actual random-seeded byte content. ✅
- `PreparedBundles.OneMegabyteZipAsync`: likewise, single `payload.bin` of 1 MB. ✅
- `MasterProcess.Create`: `Cache__Root` per-run isolation. ✅

---

## Observations (Non-Blocking)

1. **Indirect byte-range proof** (tests 4.03, 4.11): Tests prove the functional outcome (Active state reached after mid-stream interrupt) but don't directly assert that byte-range HTTP resume happened. Direct assertion would require inspecting `TransferJob.BytesDone` before and after the interrupt. This is a minor test quality gap — the behavior is functionally correct, but a regression that accidentally restarted from byte 0 would still pass these tests if the transfer eventually completed. Suggest adding a `BytesDone` assertion in a Phase 5 corrective if the relay failover test needs that precision.

2. **Pre-existing flaky test** (`ManifestContent_ZipContent_MatchesManifestFiles`, Phase 1): Still fails occasionally under full parallel suite runs. Unrelated to Phase 4 — this is the same flakiness noted in BATCH-06 review. Carry forward to track.

---

## Verdict

**APPROVED** — All Phase 4 tasks complete. No P1 defects found. Two non-blocking observations noted (indirect byte-range proof, pre-existing flaky test). TASK-TRACKER.md correctly updated by the developer agent.

Phase 5 work to begin in BATCH-08.
