# BATCH-02 Review

**Batch:** BATCH-02  
**Reviewer:** Development Lead  
**Date:** 2026-05-18  
**Status:** ⚠️ NEEDS FIXES

---

## Summary

132 tests passing. CLI is functional. However, a critical idempotency behavior is missing from the publisher, and the corresponding tests are absent. Corrective task required before BATCH-03 new work.

---

## Issues Found

### Issue 1: Idempotency not implemented — always returns exit 4 [P1]

**File:** `src/SyncSystem.Publish/Publisher.cs` (step 4, line ~91)  
**Problem:** The publisher returns exit 4 whenever `published.json` exists, regardless of whether content is identical.  
**Design requirement** (`doc/TASK-DETAIL.md §SYN-P1-005`, `doc/phase1_design.md §4.4`):
> "Running `syncpub publish` twice with the same (bundleId, version, source-dir) and unchanged source files → exit 0 (idempotent). If the source files have changed → exit 4."

**Fix:**
```csharp
// When published.json exists, read existing manifest.json, compute new groupHash, compare:
var existingManifest = BundleManifestReader.Read(existingManifestPath);
var newGroupHash = ComputeNewGroupHash(req); // compute without writing anything
if (existingManifest.GroupHash == newGroupHash)
{
    Log(log, "INFO ", "version.idempotent");
    return 0;
}
Log(log, "WARN ", "version.conflict");
return 4;
```

The new groupHash must be computed from the source files (hash the source zip or chunk hashes in memory) WITHOUT writing to the draft directory.

### Issue 2: Missing smoke tests for idempotency and conflict [P1]

**File:** `test/SyncSystem.Publish.Cli.Tests/CliSmokeTests.cs`  
**Missing:**
- Test: same bundleId/version published twice with same source content → exit 0
- Test: same bundleId/version published twice with different source content → exit 4

Both are required by `doc/TASK-DETAIL.md §SYN-P1-005` success conditions.

### Issue 3: `DraftPublishedWritten` injection fires at wrong position [P2]

**File:** `src/SyncSystem.Publish/Publisher.cs`  
**Problem:** `FailureInjection.ThrowIfRequested(DraftPublishedWritten, ...)` fires BEFORE `GateWriter.WriteAsync`, but the spec says it should fire after `published.json.tmp` is written but before the rename. As-is, the injection skips gate writing entirely, making the behavior identical to `DraftManifestWritten` (version dir present, no gate).  
**Fix:** Move `DraftPublishedWritten` inside `GateWriter.WriteAsync` after the `.tmp` write.

### Issue 4: Missing stderr error format tests [P2]

**File:** `test/SyncSystem.Publish.Cli.Tests/CliSmokeTests.cs`  
**Missing:** Tests that verify `stderr` contains `ERROR [code=N]:` per `doc/phase1_test_design.md §6.8` and `doc/phase1_design.md §5.7`.

---

## Test Quality Assessment

- Validator tests (35) cover every distinct rule — good coverage.
- CLI smoke tests verify NAS filesystem state for failure injection — correct pattern.
- However: smoke test for invalid bundleId (exit 1) is missing. Batch instructions required it.

---

## Verdict

**Status:** NEEDS FIXES — Issue 1 and Issue 2 are P1 and must be fixed before BATCH-03 new work.

**Required Actions:**
1. Implement idempotency check in `Publisher.cs` (read existing groupHash, compare to new)
2. Add smoke test for idempotent re-publish (same content → exit 0)
3. Add smoke test for conflicting re-publish (different content → exit 4)
4. Add smoke test for invalid bundleId character (exit 1) with stderr `ERROR [code=1]:` check

Issues 3 and 4 are P2/P3 and go to DEBT-TRACKER.

---

## 📝 Commit Message

```
feat(phase1): syncpub CLI, manifest validator tests, corrective fixes (BATCH-02)

Completes SYN-P1-005 (partial — idempotency fix needed), SYN-P1-006
Fixes D-001, D-002, D-003

SYN-P1-005: Full syncpub CLI (7 commands), Publisher pipeline, failure injection,
            deterministic zip, structured LOG_FILE= logging
SYN-P1-006: 35 ManifestValidator tests covering all validation rules
D-001/D-002/D-003: UNC path test, BundleFileInfo.cs deleted, DraftStager volume guard

Tests: 132 passing (74 manifest, 46 publish, 11 CLI, 1 integration)
NOTE: Idempotency behavior incomplete — see BATCH-03 corrective task
```

**Next Batch:** BATCH-03 (corrective items first, then Phase 1 integration tests)
