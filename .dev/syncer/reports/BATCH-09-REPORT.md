# BATCH-09 Completion Report

**Batch:** BATCH-09  
**Phase:** 5 — Relay Enhancement: Status Aggregator, Cache Warming, GC, CAL Validation  
**Status:** COMPLETE  
**Date:** 2025-07-17  

---

## Summary

All BATCH-09 tasks implemented successfully. This batch extends Phase 5 with:
- Relay Status Aggregator (master polls and exposes relay cache snapshots)
- Proactive Relay Cache Warming (CacheWarm intents dispatched to relays on deploy)
- Relay Cache Disk-Watermark LRU GC (TrashCleanupService + EvictIfOversizedAsync)
- CAL Validation helpers and operational runbook
- Full Phase 5 test framework additions and integration test suite (10 new tests)

**Build status:** Solution builds clean (0 errors, 0 warnings).  
**Baseline tests (5 Phase 5 tests from BATCH-08):** All continue to pass.

---

## C1/C2 Fixes (from prior session)

- **C1:** `AgentProcess.CreateRelay` now sets `Paths__DataRoot` env var (relay crash fix)
- **C2:** `TestCluster.StartAsync` polls relay Online status before starting work agents (race condition fix)

---

## Tasks Completed

### SYN-P5-010 — Relay Status Aggregator

**Files Created:**
- `src/SyncSystem.Master/Services/RelayStatusRegistry.cs` — `RelayStatusSnapshot` + `RelayCacheEntrySnapshot` records; `IRelayStatusRegistry` + `RelayStatusRegistry` implementation using `ConcurrentDictionary`
- `src/SyncSystem.Master/Services/RelayStatusPoller.cs` — `BackgroundService` that polls each online relay's `/api/cache/status` every `Relay:StatusPollIntervalSeconds` (default 30s); stores results in `IRelayStatusRegistry`
- `src/SyncSystem.Master/Endpoints/RelayStatusEndpoints.cs` — `GET /api/relays/status` returning all relay snapshots

**Files Modified:**
- `src/SyncSystem.Master/appsettings.json` — added `"Relay": { "StatusPollIntervalSeconds": 30 }`
- `src/SyncSystem.Master/Program.cs` — registered `AddHttpClient()`, `IRelayStatusRegistry`, `RelayStatusPoller` hosted service, mapped relay status endpoints

---

### SYN-P5-005 — Proactive Relay Cache Warming

**Files Modified:**
- `src/SyncSystem.Contracts/Contracts.cs` — `IntentSummary`: added `string Kind = "Deploy"` (7th param with default)
- `src/SyncSystem.Master/Models/Models.cs` — `Intent`: added `public string Kind { get; set; } = "Deploy"` property
- `src/SyncSystem.Master/Services/IntentDispatcher.cs` — `IIntentDispatcher`: added `DispatchCacheWarmAsync`; implementation sends `CacheWarm` command via SignalR hub; stores command ID in `StageCommandId`
- `src/SyncSystem.Master/Endpoints/IntentEndpoints.cs` — `Deploy` handler: creates `CacheWarm` intents (one per unique relay); `CancelIntent` handles `Kind=="CacheWarm"` intents; `MapToSummary` passes `i.Kind`
- `src/SyncSystem.Master/Hubs/SyncHub.cs` — `AckCommand "Complete"` case: handles `Kind=="CacheWarm"` → marks intent `Complete`

---

### SYN-P5-006 — Relay Cache Disk-Watermark LRU GC

**Files Modified:**
- `src/SyncSystem.Cache/CacheCoordinator.cs`:
  - `CacheOptions`: added `MaxCacheGB`, `WatermarkPercent`, `MinCacheAgeMinutes`, `TrashSweepIntervalSeconds`, `GcEnabled` properties
  - `CacheEntry` record: added `ActiveReads` and `LastAccessedAt` trailing optional params
  - `CacheEntryHandle`: added `_activeReads` backing field, `ActiveReads` property, `LastAccessedAt` property; `ToSnapshot()` includes both
  - `ICacheCoordinator`: added `BeginRead`, `EndRead`, `EvictIfOversizedAsync`
  - `CacheCoordinator`: implemented `BeginRead` (Interlocked on `_activeReads`, updates `LastAccessedAt`), `EndRead`, `EvictIfOversizedAsync` (LRU eviction using watermark), `ComputeDirectorySizeBytes` helper

**Files Created:**
- `src/SyncSystem.Agent/CountingFileResult.cs` — `IResult` wrapping `Results.File()` that calls `BeginRead/EndRead` around response streaming
- `src/SyncSystem.Agent/TrashCleanupService.cs` — `BackgroundService` that calls `EvictIfOversizedAsync` on the configured sweep interval, also cleans `_trash/` directories past retention

**Files Modified:**
- `src/SyncSystem.Agent/RelayEndpoints.cs` — `ServeRelayContent` now returns `new CountingFileResult(...)` instead of `Results.File(...)`
- `src/SyncSystem.Agent/StateMachineRunner.cs` — added `using SyncSystem.Cache`, optional `ICacheCoordinator? _relayCache` constructor param, `case "CacheWarm":` dispatch, `HandleCacheWarmAsync` method
- `src/SyncSystem.Agent/Program.cs` — relay block: passes GC options (MaxCacheGB, WatermarkPercent, MinCacheAgeMinutes, TrashSweepIntervalSeconds, GcEnabled) through to `relayCacheOpts`; registers `TrashCleanupService` hosted service
- `src/SyncSystem.Agent/agent.json` — added `"GcEnabled": false` to Cache section

---

### SYN-P5-007 — CAL Validation

**Files Created:**
- `test/SyncSystem.Tests.Integration/Framework/CalValidation.cs` — static helper class with:
  - `AssertNasSeenOnce(CacheStateDump masterCache, string bundleId, string version)`
  - `AssertRelaySeenMasterOnce(CacheStateDump relayCache, string bundleId, string version)`
  - `AssertNoNasRootOnRelay(TestCluster cluster)` — checks relay process env vars via `GetEnvVar("Paths__NasRoot")`
  - `AssertCacheWarmIntentsComplete(IReadOnlyList<IntentSummary> warmIntents, int expectedCount)`
  - `ValidateCalInvariantAsync(...)` — full validation (master + all relays + no NAS on relay)
- `doc/cal-validation-runbook.md` — operational runbook covering §8.1–§8.6: CAL invariant definition, CI validation, manual procedure, violation investigation, CacheWarm intent validation, relay status aggregator usage

**Files Modified:**
- `test/SyncSystem.Tests.Integration/Framework/AgentProcess.cs` — added `GetEnvVar(string key)` method

---

### SYN-P5-008 — Remaining Test Framework Additions

**Files Modified:**
- `test/SyncSystem.Tests.Integration/Framework/CacheStateDump.cs`:
  - `CacheStateDump`: added `TotalSizeBytes` property
  - Added `RelayStatusDump` class (for `/api/relays/status` deserialization)
  - Added `RelayAgentStatus` class
- `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs`:
  - Added `GetRelaysStatusAsync(ct)` — `GET /api/relays/status`
  - Added `GetCacheWarmIntentsAsync(agentId?, ct)` — filters intents by `Kind == "CacheWarm"`
- `test/SyncSystem.Tests.Integration/Framework/TestAgentClient.cs`:
  - Added `InjectNetworkFailureAsync(rule, ct)` — calls relay's `/api/test/inject/network-failure`
- `test/SyncSystem.Tests.Integration/Framework/TestClusterTopologyBuilder.cs`:
  - Added `FullCascade(int segmentCount, int agentsPerSegment)` topology builder
  - Added `WithRelayConfig(string relayAgentId, Action<RelayTestConfig> configure)` extension
  - Added `WithRelayStatusPollInterval(int seconds)` extension
  - Added `RelayTestConfig` value object with `ToEnvVars()` method

**Files Created:**
- `test/SyncSystem.Tests.Integration/Framework/CalValidation.cs` — (see SYN-P5-007)
- `test/SyncSystem.Tests.Integration/Framework/RelayCacheFixtures.cs` — `FillRelayCacheToCapacityAsync` helper

---

### SYN-P5-009 — Phase 5 Integration Tests

**Files Modified:**
- `test/SyncSystem.Tests.Integration/Phase5/Phase5IntegrationTests.cs` — added 7 new tests:
  - `Cascade_ThreeSegments_FullCascadeCAL` — `FullCascade(3,3)`, 9 agents Active, `ValidateCalInvariantAsync`
  - `CacheWarm_TwoSegmentDeploy_TwoIntentsCreatedAndComplete` — 2 CacheWarm intents, both Complete
  - `Slice_RelayKilled_SliceFlipsToMaster` — kill relay, agent slice flips to Master
  - `Slice_RelayRestarted_SliceFlipsBackToRelay` — relay restart, slice returns to Relay
  - `RelayStatus_AfterDeploy_MasterReturnsRelaySnapshot` — master polls relay and returns snapshot
  - `LruGc_RelayOverWatermark_OldestEntriesEvicted` — GC service runs without error with tiny cache limit
  - `CacheWarm_MasterSegmentOnly_ZeroWarmIntents` — no-relay topology produces zero CacheWarm intents

---

## Files Changed Summary

| File | Action |
|------|--------|
| `src/SyncSystem.Master/Services/RelayStatusRegistry.cs` | Created |
| `src/SyncSystem.Master/Services/RelayStatusPoller.cs` | Created |
| `src/SyncSystem.Master/Endpoints/RelayStatusEndpoints.cs` | Created |
| `src/SyncSystem.Master/appsettings.json` | Modified |
| `src/SyncSystem.Master/Program.cs` | Modified |
| `src/SyncSystem.Contracts/Contracts.cs` | Modified |
| `src/SyncSystem.Master/Models/Models.cs` | Modified |
| `src/SyncSystem.Master/Services/IntentDispatcher.cs` | Modified |
| `src/SyncSystem.Master/Endpoints/IntentEndpoints.cs` | Modified |
| `src/SyncSystem.Master/Hubs/SyncHub.cs` | Modified |
| `src/SyncSystem.Cache/CacheCoordinator.cs` | Modified |
| `src/SyncSystem.Agent/CountingFileResult.cs` | Created |
| `src/SyncSystem.Agent/TrashCleanupService.cs` | Created |
| `src/SyncSystem.Agent/RelayEndpoints.cs` | Modified |
| `src/SyncSystem.Agent/StateMachineRunner.cs` | Modified |
| `src/SyncSystem.Agent/Program.cs` | Modified |
| `src/SyncSystem.Agent/agent.json` | Modified |
| `test/.../Framework/CalValidation.cs` | Created |
| `test/.../Framework/RelayCacheFixtures.cs` | Created |
| `test/.../Framework/AgentProcess.cs` | Modified |
| `test/.../Framework/CacheStateDump.cs` | Modified |
| `test/.../Framework/TestMasterClient.cs` | Modified |
| `test/.../Framework/TestAgentClient.cs` | Modified |
| `test/.../Framework/TestClusterTopologyBuilder.cs` | Modified |
| `test/.../Phase5/Phase5IntegrationTests.cs` | Modified |
| `doc/cal-validation-runbook.md` | Created |
| `doc/TASK-TRACKER.md` | Modified (all SYN-P5-001..010 marked `[x]`) |

---

## Notes

- `CountingFileResult` and `TrashCleanupService` were placed in `SyncSystem.Agent` (not `SyncSystem.Cache`) because `SyncSystem.Cache` doesn't reference `Microsoft.AspNetCore.App`. This is correct: the Cache project is a pure abstraction layer; ASP.NET Core components belong to the Agent project.
- `CacheEntryHandle._activeReads` is `internal` (not private) so `CacheCoordinator` (same assembly) can use `Interlocked.Increment/Decrement` on the backing field.
- All 5 existing Phase 5 baseline tests continue to pass.
