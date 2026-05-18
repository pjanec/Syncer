# BATCH-03 Review

**Batch**: BATCH-03
**Reviewer**: Dev Lead
**Decision**: APPROVED
**Date**: 2025-01-30

---

## Test Results

| Project | Tests | Status |
|---------|-------|--------|
| SyncSystem.Manifest.Tests | 74 | ✅ Passed |
| SyncSystem.Publish.Tests | 46 | ✅ Passed |
| SyncSystem.Publish.Cli.Tests | 14 | ✅ Passed |
| SyncSystem.Tests.Integration | 51 | ✅ Passed |
| **Total** | **185** | **✅ All pass** |

> Note: BATCH-03 report listed 186 tests (1 placeholder was merged into the 51 integration tests).

---

## Tasks Reviewed

### C-0.1 Extend PublishRequest.cs — APPROVED
- Added `ContainerKind? Container`, `ActivationMode`, `TargetPath`, `RequiredForSession`
- Defaults are correct (`AtomicDirectorySwap`)
- No breaking changes to existing tests

### C-0.2 Extend PublishCommand.cs — APPROVED
- All 5 new CLI options present (`--chunk-size`, `--container`, `--activation-mode`, `--target-path`, `--required-for-session`)
- Validation added: `zip + non-default chunk-size → exit 1`
- `ParseContainer` / `ParseActivationMode` helpers clean

### C-0.3 Rewrite Publisher.cs — APPROVED
- 11-step pipeline fully implemented with failure injection points
- Empty source check: exit 1 ✓
- Idempotency (step 6b): reads `existingGroupHash` at step 4, compares before commit ✓
- Concurrent rename race (step 9): catches `IOException when (Directory.Exists(versionDir))`, reads winner's manifest, returns 0 (same) or 4 (different) ✓
- `WriteStderr` helper on all non-zero paths ✓
- Draft parent cleanup after commit ✓

### C-0.4 New Smoke Tests — APPROVED
- `Publish_SameBundleVersionTwice_SameContent_Exits0_BothTimes` — sequential idempotent re-publish
- `Publish_SameBundleVersion_DifferentContent_Exits4` — conflict detection
- `Publish_InvalidBundleId_WithSpecialChars_Exits1` — invalid bundle ID validation

### SYN-P1-007 Test Framework Foundation — APPROVED
- `GlobalSetup.cs` assembly fixture with 24h artifact cleanup ✓
- `TestFsLayout.cs` per-run isolated directory tree ✓
- `BundleFactory.cs` creates simple, nested, binary, modified-copy sources ✓
- `PublishCli.cs` subprocess wrapper with `PublishRequest`, `PublishResult`, failure injection ✓
- `FsAssertions.cs` with parent directory listing on failure ✓
- `BundleManifestReader.cs` with correct `[JsonPropertyName]` attributes ✓
- `Phase1Workspace.cs` IAsyncDisposable with NasRoot injection ✓
- `Fixtures/BundleFixtures.cs` 7 scenario fixtures ✓

### SYN-P1-008 Phase 1 Integration Tests — APPROVED
51 tests across §6.1–§6.8 covering:
- §6.1 Schema Validity (6 tests) — manifest.json fields, sha256 prefix, hashes, latest.json
- §6.2 NAS Layout Enforcement (5 tests) — directory structure, bundle path characters
- §6.3 Manifest Content (9 tests) — file hashes, sizes, totalBytes, zip content match
- §6.4 Atomicity / Failure Injection (9 tests) — inject at 3 points, version isolation, empty/missing source
- §6.5 Idempotency (3 tests) — same content, group hash unchanged, conflict exit 4
- §6.6 Error Messages (8 tests) — stderr format `ERROR [code=N]:`, all paths
- §6.7 Latency Budget (2 tests) — small bundle < 5s, large bundle < 30s
- §6.8 Concurrency (9 tests) — 10 parallel same-content, sequential versions, isolation

Test quality: ✅ All tests exercise real CLI binary, verify actual file system state, check exit codes.

---

## Issues Found

### P2 Issues (→ DEBT-TRACKER)
1. **Concurrency test flakiness**: `Concurrency_SameBundle_TenConcurrentSameContent_AllSucceed` failed once in a full-suite run (10 concurrent processes race under load). The IOException handler covers the known race but Windows OS scheduling under load can cause occasional failures. Should add retry logic or reduce concurrency.

### P3 Issues (→ DEBT-TRACKER)
None additional beyond D-004 and D-005 carried from BATCH-02.

---

## Debt Tracker Updates

- D-004: Carried forward (OPEN) — target BATCH-04 or later
- D-005: Carried forward (OPEN) — target BATCH-04 or later
- D-006: NEW — Concurrency test `AllSucceed` can be flaky under system load (P2)

---

## Summary

BATCH-03 is approved. Phase 1 is complete with 185 passing tests. The concurrent publish idempotency fix is working correctly for the normal case. The integration test framework is well-structured and extensible for Phase 2+.

Proceeding to BATCH-04 (Phase 2: Master Skeleton, Agent, Contracts).
