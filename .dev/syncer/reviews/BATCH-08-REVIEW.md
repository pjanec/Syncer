# BATCH-08 Review

**Batch:** BATCH-08  
**Phase:** 5 — Core Cascade Architecture  
**Reviewer:** Dev Lead  
**Date:** 2025-07-15  
**Decision:** ❌ CHANGES_REQUIRED  

---

## Summary

BATCH-08 delivered solid architecture work: `SyncSystem.Cache` shared library, `IBundleSource` abstraction, `MasterBundleSource`, relay cache coordinator, presence-aware `ComputeDataSource`, and the full Phase 5 test framework extension.  However, all 5 Phase 5 integration tests fail at runtime due to a single **critical relay startup bug**. Additionally, the test cluster startup sequence does not guarantee the relay is Online in master before work agents receive their initial slice.

**Full suite result:** Failed: 7 | Passed: 144 | Total: 151  
- 5 failures = all Phase 5 tests (relay crash prevents cluster startup)  
- 2 failures = pre-existing flaky tests (pass individually — not a regression)

---

## Critical Defect: P1 — Relay Agent Crashes at DI Startup

**Symptom:**
```
[REL-A] [FTL] Agent terminated unexpectedly
System.ArgumentException: The value cannot be an empty string. (Parameter 'path')
   at System.IO.Directory.CreateDirectory(String path)
   at SyncSystem.Agent.AgentDb..ctor(IConfiguration config, ...) in AgentDb.cs:line 15
```

**Root Cause:**  
`agent.json` has `"Paths": { "DataRoot": "" }` (empty string, not null).  
`AgentDb.ctor` uses `config["Paths:DataRoot"] ?? AppContext.BaseDirectory`, but `??` does not catch empty strings, so `dataRoot` remains `""`.  
`Directory.CreateDirectory("")` throws `ArgumentException`.

`AgentProcess.CreateRelay()` does NOT set `Paths__DataRoot` in the relay env vars.  
`AgentProcess.Create()` (work agent) DOES set `Paths__DataRoot`.

**Fix required in `AgentProcess.CreateRelay()`:**
```csharp
["Paths__DataRoot"] = relayCacheRoot,
```

**Impact:** All 5 Phase 5 tests timeout waiting for relay health check because the relay process exits immediately after the DI error. This is the sole cause of all Phase 5 test failures.

---

## Moderate Defect: P2 — Test Cluster Does Not Wait for Relay Online

**Symptom:**  
`TestCluster.StartAsync()` only polls master status for `topo.AgentIds` (work agents), not relay agents. Since relay registration happens asynchronously after health check passes, there is a race condition: work agents may receive an initial slice push from master (`DataSource.Kind = "Master"`) before the relay appears Online — causing `Slice_AgentInNonMasterSegment_InitialSliceHasRelayKind` and other cascade tests to see `DataSource.Kind = "Master"` instead of `"Relay"`.

**Fix required in `TestCluster.StartAsync()`:**  
After starting relays and before starting work agents, add a wait loop that polls master `/api/status` until all relay agents appear as `Presence == "Online"`. This mirrors the existing wait loop for work agents.

---

## Code Quality Assessment

### `SyncSystem.Cache/CacheCoordinator.cs`
✅ `EnsureCachedAsync` coalescing logic is correct: per-entry `SemaphoreSlim` + shared `FillTask` TaskCompletionSource pattern is sound.  
✅ Atomic move `_fill/{b}/{v}/ → bundles/{b}/{v}/` prevents partial-cache serving.  
✅ `.upstream-reads.json` sidecar with `.nas-reads.json` backward compat is correct.  
✅ `UpstreamReadCount = 1` (not incremented on re-use) — correct per spec.  
⚠️ Retry delay table has `TimeSpan.Zero` at index 0 which causes immediate re-attempt on first failure. This is fine for tests with fast responses but review for production.

### `src/SyncSystem.Agent/MasterBundleSource.cs`
✅ URL resolved per call from `_sliceManager.Current.DataSource.Url` — supports dynamic relay promotions.  
✅ Resume via `Range` header on `IOException` — correct implementation.  
✅ Fallback to `config["MasterUrl"]` when slice has no URL — defensive.

### `src/SyncSystem.Agent/RelayDataPlaneHost.cs`
✅ `_cache.Initialize()` on startup — correct.  
✅ Subscribes to `SliceChanged` for logging relay transitions.  
⚠️ The report's claim that this is "passive log-only" is misleading. The service correctly initializes the cache. However the Kestrel binding and endpoint registration happen at `Program.cs` startup time (on the same port as the test API), which is the correct design.

### `src/SyncSystem.Agent/RelayEndpoints.cs`
✅ `EnsureCachedAsync` called before serving — relay fills from master on first request.  
✅ 502 on fill failure, 404 on missing file — correct error codes.  
✅ Range processing enabled — supports resume.  

### `src/SyncSystem.Master/Services/SiteConfigStore.cs` — `ComputeDataSource`
✅ 5-case logic is correctly ordered (master → relay-itself → no-relay → relay-online → relay-offline).  
✅ Relay agents receive `DataSource("Master", masterDataPlaneUrl)` — correct.  
✅ Work agents in relay segment receive `DataSource("Relay", relayUrl, relayId)` when relay is Online.  
✅ Fallback to `DataSource("Master", ...)` when relay is offline — safe degradation.

### `src/SyncSystem.Master/Services/ConfigPushService.cs`
✅ 2-second coalescing on `PresenceChanged` — debounces rapid transitions.  
✅ Only pushes to agents in the affected segment — efficient.

### `src/SyncSystem.Contracts/Contracts.cs`
✅ `Command` record: `SourceUrl` removed (now resolved from slice per retry in `StateMachineRunner`).  
✅ `DataSource` record: `RelayAgentId` nullable — correct for non-relay data sources.  
✅ `AgentSlice.DataPlaneUrl` added for relay-aware registrations.

### Test Framework
✅ `TestClusterTopologyBuilder.OneSegmentWithRelay(n)` and `TwoSegmentsWithRelays(a,b)` correctly build relay topologies with named agents (`REL-A`, `REL-B`, `SIM-A1..n`).  
✅ `AgentProcess.CreateRelay()` correctly passes `IsRelay=true`, `DataPlaneUrl`, `Paths__RelayCacheRoot`, `Paths__LogsRoot`.  
❌ **Missing** `Paths__DataRoot` in relay env vars (see P1 defect above).  
✅ `SiteConfigBuilder` correctly emits relay agent entries with `isRelay: true` and segment `relayAgentId`.  
✅ `TestCluster` starts relays before work agents — good ordering intent.  
❌ **Missing** relay Online wait (see P2 defect above).

### Phase 5 Tests (5 tests)
✅ Test structure is clean: each test creates its cluster, deploys, waits active, then asserts cache state.  
✅ `Cascade_TenAgentsSameSegment_RelaySideCoalescing` correctly injects 500ms delay and asserts `UpstreamReadCount == 1`.  
✅ `Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment` correctly asserts both relays read master once and master reads NAS once.  
✅ `Slice_AgentInNonMasterSegment_InitialSliceHasRelayKind` correctly validates the relay data source kind and agent ID in slice.

---

## Non-Blocking Observations

1. **`AgentDb` empty-string handling**: `AgentDb.ctor` uses `?? AppContext.BaseDirectory` which doesn't guard against empty strings from config. Consider changing to `string.IsNullOrWhiteSpace(config["Paths:DataRoot"]) ? AppContext.BaseDirectory : config["Paths:DataRoot"]!`. This makes the code more robust, but the relay test fix via env var is sufficient for now.

2. **Relay registration in `SyncAgentWorker`**: The relay runs `SyncAgentWorker` and `StateMachineRunner` but never receives Stage/Activate/Cancel commands. This works correctly (empty channel, background service just waits). In Phase 6, a dedicated relay-mode worker may be cleaner, but it's unnecessary now.

---

## Required Actions for BATCH-09

### C1 (Critical) — Fix relay startup crash
**File:** `test/.../Framework/AgentProcess.cs` in `CreateRelay()`  
**Change:** Add `["Paths__DataRoot"] = relayCacheRoot` to relay env vars.

### C2 (Moderate) — Fix relay Online wait in test cluster startup
**File:** `test/.../Framework/TestCluster.cs` in `StartAsync()`  
**Change:** After `foreach (var relay in relays) await relay.StartAsync(ct)` and BEFORE starting work agents, add a wait loop that polls master `/api/status` until all relay agents in `topo.RelayDefs` appear as `Presence == "Online"`.

### Continue With
After C1 and C2 are applied and Phase 5 baseline tests pass, proceed with:
- SYN-P5-005: Proactive Relay Cache Warming
- SYN-P5-006: Relay Cache Disk-Watermark LRU GC
- SYN-P5-007: CAL Validation helper
- SYN-P5-008 (remainder): Full test framework + integration test suite
- SYN-P5-009: Full Phase 5 integration tests (~20 tests)
- SYN-P5-010: Relay Status Aggregator

---

## Task Tracker Update

BATCH-08 partially completed Phase 5 foundation work. The following tasks should be marked:
- SYN-P5-001 ✅ (RelayDataPlaneHost — correct, no bugs in the service itself)
- SYN-P5-002 ✅ (IBundleSource abstraction — correct)
- SYN-P5-003 ✅ (Presence-aware slice — correct)
- SYN-P5-004 ✅ (Cascade fill path — correct)
- SYN-P5-008 ⚠️ (Partial — test framework done, 5 tests done but failing due to C1/C2)

Tasks SYN-P5-005, SYN-P5-006, SYN-P5-007, SYN-P5-009, SYN-P5-010 remain unstarted.
