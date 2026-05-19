# BATCH-06 Report

## Summary

Phase 4 production code implementation: complete. All 8 tasks + Task 0 corrective delivered and verified.

**Final test results**: 262 tests — 0 failed, 262 passed.

---

## Build

```
0 Error(s), 2 Warning(s)
```

Warnings are pre-existing `NU1603` NuGet approximate-version matches for `Xunit.Extensions.AssemblyFixture`.

---

## Task Status

| Task | ID | Description | Status |
|------|----|-------------|--------|
| 0 | — | Phase 3 correctives (from prior batch review) | ✅ COMPLETE |
| 1 | SYN-P4-001 | Master Pull Cache Infrastructure | ✅ COMPLETE |
| 2 | SYN-P4-002 | Cache Coalescing | ✅ COMPLETE |
| 3 | SYN-P4-003 | Byte-Range Serving | ✅ COMPLETE |
| 4 | SYN-P4-004 | DirectHttp Engine | ✅ COMPLETE |
| 5 | SYN-P4-005 | ZipExtractVerifier + AgentDb + StateMachineRunner + Program.cs | ✅ COMPLETE |
| 6 | SYN-P4-006 | NAS→Cache Fill Pipeline | ✅ COMPLETE |
| 7 | SYN-P4-007 | Failure Injection Middleware | ✅ COMPLETE |
| 8 | SYN-P4-008 | Test Framework Additions | ✅ COMPLETE |

---

## Correctives Applied This Batch

### 1. ETag Format Bug (`ContentEndpoints.cs`)

**Root cause**: `Results.File(...)` received `entityTag: new(eTag, true)` where `eTag = "sha256:<64hex>"`. `EntityTagHeaderValue(string tag, bool isWeak)` requires `tag` to be a properly quoted string (e.g. `"\"sha256:abc\""`) — a raw unquoted value raises `System.FormatException: Invalid ETag name`.

**Impact**: Every agent request for `manifest.json` returned HTTP 500, causing all staging to fail — all Phase 2/Phase 3 integration tests that deploy a bundle were failing.

**Fix** (`src/SyncSystem.Master/Endpoints/ContentEndpoints.cs`):
```csharp
// Before (invalid)
entityTag: new(eTag, true)

// After (correct strong ETag)
entityTag: new($"\"{eTag}\"", false)
```

### 2. Junction Target Assertions (`Phase2IntegrationTests.cs`)

**Root cause**: Phase 4 changed the activation model — the junction at `active/{bundleId}` now points to `versions/{bundleId}/{version}/extracted` (the extracted content directory), not to `versions/{bundleId}/{version}` as Phase 2 tests expected. The Phase 4 design doc (§5, directory layout) explicitly specifies this behavior.

**Tests fixed** (2 assertions in `Phase2IntegrationTests.cs`):
- `Deploy_SingleAgent_ReachesActive` — updated to derive `extractedDir` and assert `JunctionTargetEquals(junctionPath, extractedDir)`
- `Deploy_ActiveJunctionPointsToVersionDir` — same

Note: `manifest.json` and `bundle.zip` remain at `versions/{bundleId}/{version}/` (not inside `extracted/`), so those file-existence checks were already correct and required no change.

---

## Test Results

| Project | Total | Passed | Failed |
|---------|-------|--------|--------|
| SyncSystem.Publish.Tests | 46 | 46 | 0 |
| SyncSystem.Manifest.Tests | 74 | 74 | 0 |
| SyncSystem.Publish.Cli.Tests | 14 | 14 | 0 |
| SyncSystem.Tests.Integration | 128 | 128 | 0 |
| **Total** | **262** | **262** | **0** |

Integration test duration: ~87 seconds.

---

## Files Modified

### Production Code (Phase 4)

| File | Change |
|------|--------|
| `src/SyncSystem.Master/Services/CacheCoordinator.cs` | New: master pull cache with fill state machine, coalescing, retry |
| `src/SyncSystem.Master/NetworkFailureMiddleware.cs` | New: injectable network-failure rules for test injection |
| `src/SyncSystem.Master/Endpoints/ContentEndpoints.cs` | New: byte-range serving endpoint; corrected ETag format this batch |
| `src/SyncSystem.Master/Endpoints/TestEndpoints.cs` | New: `/api/test/inject/network-failure` inject/clear endpoints |
| `src/SyncSystem.Master/Program.cs` | Updated: register cache, middleware, content+test endpoints |
| `src/SyncSystem.Agent/DirectHttpStubEngine.cs` | Replaced stub with real DirectHttp engine (byte-range resume) |
| `src/SyncSystem.Agent/ZipExtractVerifier.cs` | New: stream-extract with per-file hash verification |
| `src/SyncSystem.Agent/AgentDb.cs` | Extended: transfer job table for resume state |
| `src/SyncSystem.Agent/StateMachineRunner.cs` | Extended: Stage handler fetches manifest, downloads, verifies, moves zip |
| `src/SyncSystem.Agent/Program.cs` | Updated: register new services |

### Test Framework Additions (Phase 4)

| File | Change |
|------|--------|
| `test/SyncSystem.Tests.Integration/Framework/TransferAssertions.cs` | New: `AssertJunctionPointsToExtracted` helper |
| `test/SyncSystem.Tests.Integration/Framework/TestCluster.cs` | Updated: `DisposeAsync` clears network failures before teardown |
| `test/SyncSystem.Tests.Integration/Framework/CacheStateDump.cs` | Fixed: `NetworkFailureRule` changed to `record` for `with` syntax |
| `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` | Extended: `ClearAllNetworkFailuresAsync`, `InjectNetworkFailureAsync` |
| `test/SyncSystem.Tests.Integration/Framework/TestFsLayout.cs` | Extended: `AgentExtractedDir`, `AgentCacheDir` path helpers |
| `test/SyncSystem.Tests.Integration/Framework/PreparedBundles.cs` | Extended: `LargeBundleAsync` helper |
| `test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj` | Added `ProjectReference` to `SyncSystem.Agent` |
| `test/SyncSystem.Tests.Integration/Phase4/Phase4UnitTests.cs` | New: 6 unit tests for ZipExtractVerifier and DirectHttpEngine |

### Test Correctives (this batch)

| File | Change |
|------|--------|
| `test/SyncSystem.Tests.Integration/Phase2IntegrationTests.cs` | Updated 2 junction assertions to expect `extracted` subdirectory |

---

## Known Issues / Debt

- `Snapshot_SchemaVersionIsOne`: Pre-existing flaky test — passes in isolation, occasionally fails in full-suite runs due to port-reuse timing. Not caused by Phase 4. Candidate for DEBT-TRACKER entry.
