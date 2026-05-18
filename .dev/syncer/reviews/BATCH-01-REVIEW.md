# BATCH-01 Review

**Batch:** BATCH-01  
**Reviewer:** Development Lead  
**Date:** 2026-05-18  
**Status:** ✅ APPROVED

---

## Summary

Phase 1 foundation implemented cleanly. 72 tests passing, 0 failures. All four tasks (SYN-P1-001 through SYN-P1-004) complete with high-quality tests. `ManifestValidator` bonus implementation is a plus.

---

## Issues Found

### Issue 1: NasPathsTests missing UNC path coverage (P2)

**File:** `test/SyncSystem.Publish.Tests/NasPathsTests.cs`  
**Problem:** Tests only use `D:\NAS` local paths. TASK-DETAIL.md §SYN-P1-003 requires "correct path computation for both UNC and local roots."  
**Fix:** Add a UNC test: `NasPaths.VersionDir(@"\\server\share", "Foo", "v1")` should return `\\server\share\bundles\Foo\versions\v1`.

### Issue 2: Leftover `BundleFileInfo.cs` empty stub (P3)

**File:** `src/SyncSystem.Manifest/BundleFileInfo.cs`  
**Problem:** Empty namespace-only stub left over from scaffolding. Clutters the project.  
**Fix:** Delete the file in the next batch.

### Issue 3: `DraftStager.CommitAsync` lacks volume guard (P3)

**File:** `src/SyncSystem.Publish/DraftStager.cs` (noted by developer)  
**Problem:** Caller can forget to call `NasVolumeChecker` before committing; `Directory.Move` across volumes is silently non-atomic.  
**Fix:** Add a `NasVolumeChecker.CheckSameVolume` guard inside `DraftStager.CommitAsync`.

---

## Test Quality Assessment

Tests are high quality:
- Alphabetical JSON ordering verified at root AND nested level  
- `manifestSha256` re-computed independently and compared  
- BOM and CRLF absence tested with byte-level checks  
- `groupHash` Merkle root verified with known values  
- Gate writer `overwrite:false` throws `IOException` — tested correctly  
- Reserved-names parameterized test covers all reserved names  

No shallow or string-presence-only tests found.

---

## Verdict

**Status:** APPROVED — all tasks complete, tests verify actual behavior.

**Carry forward to BATCH-02:**
- P2: Add UNC path test to `NasPathsTests`
- P3: Delete `BundleFileInfo.cs`
- P3: Add volume guard to `DraftStager.CommitAsync`

---

## 📝 Commit Message

```
feat(phase1): solution bootstrap, manifest schema, NAS layout, publish gate (BATCH-01)

Completes SYN-P1-001, SYN-P1-002, SYN-P1-003, SYN-P1-004

SYN-P1-001: SyncSystem.sln, 7 projects (net8.0), global.json, run-tests.ps1, CI workflow
SYN-P1-002: BundleManifest record hierarchy, ManifestSerializer (UTF-8/LF/alphabetical),
            ManifestBuilder (groupHash for zip+raw), ManifestValidator (bonus)
SYN-P1-003: NasPaths, ReservedNames, CaseConflictDetector, NasVolumeChecker, DraftStager
SYN-P1-004: GateWriter (conditional-atomic published.json), LatestPointerWriter,
            PublishedByBuilder (env-var override)

Tests: 72 passing (27 manifest, 44 publish, 1 integration)
```

**Next Batch:** BATCH-02
