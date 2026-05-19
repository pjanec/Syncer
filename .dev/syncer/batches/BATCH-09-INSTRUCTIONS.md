# BATCH-09 Developer Instructions

**Batch:** BATCH-09  
**Phases:** 5 (corrective fixes for BATCH-08 + remaining Phase 5 tasks SYN-P5-005 to SYN-P5-010)  
**Base:** BATCH-08 complete  
**Solution Root:** `d:\Work\Syncer\`  
**Report Target:** `d:\Work\Syncer\.dev\syncer\reports\BATCH-09-REPORT.md`  

---

## Critical: Corrective Actions First

Before implementing any new tasks, apply the two BATCH-08 defect fixes. Run the integration tests after each fix to confirm the 5 Phase 5 tests now pass.

### Fix C1 (P1) — Relay Agent Startup Crash

**File:** `test/SyncSystem.Tests.Integration/Framework/AgentProcess.cs`  
**Method:** `CreateRelay()`  

**Root Cause:** `agent.json` has `"Paths": { "DataRoot": "" }` (empty string). `AgentDb` constructor calls `Directory.CreateDirectory(dataRoot)` where `dataRoot` is resolved via `config["Paths:DataRoot"] ?? AppContext.BaseDirectory`. The `??` operator does not handle empty strings, so `dataRoot` remains `""`, causing `ArgumentException`.

`AgentProcess.Create()` (for work agents) already sets `Paths__DataRoot`. The relay's `CreateRelay()` does not.

**Change:** Add `["Paths__DataRoot"] = relayCacheRoot` to the relay's env var dictionary alongside `Paths__RelayCacheRoot`.

```csharp
var env = new Dictionary<string, string>
{
    ["AgentId"]                    = agentId,
    ["MasterUrl"]                  = masterUrl,
    ["IsRelay"]                    = "true",
    ["DataPlaneUrl"]               = $"http://127.0.0.1:{dataPlanePort}",
    ["Paths__DataRoot"]            = relayCacheRoot,   // ← ADD THIS
    ["Paths__RelayCacheRoot"]      = relayCacheRoot,
    // ... rest unchanged
};
```

### Fix C2 (P2) — Test Cluster Does Not Wait for Relay Online

**File:** `test/SyncSystem.Tests.Integration/Framework/TestCluster.cs`  
**Method:** `StartAsync()`  

**Root Cause:** The startup sequence starts relays, then agents, then only waits for work agents to be `Online` in master status. If the relay's `SyncAgentWorker` hasn't registered with master yet when master pushes the initial slice to work agents, work agents receive `DataSource.Kind = "Master"` instead of `"Relay"`. This is a race condition that causes intermittent failures, especially in `Slice_AgentInNonMasterSegment_InitialSliceHasRelayKind`.

**Change:** After starting all relay processes and BEFORE starting any work agents, insert a wait loop that polls `GET /api/status` until all relays listed in `topo.RelayDefs` appear as `Presence == "Online"`. Mirror the existing work-agent wait loop pattern exactly.

```csharp
// Start relays before work-agents so relay cache is primed
foreach (var relay in relays)
    await relay.StartAsync(ct);

// Phase 5+: wait for relay agents to be Online in master BEFORE starting work agents
// This ensures work agents receive DataSource.Kind="Relay" on their initial slice push
foreach (var rd in topo.RelayDefs)
{
    var deadline = DateTime.UtcNow + topo.StartupTimeout;
    bool relayOnline = false;
    while (DateTime.UtcNow < deadline)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var r = await http.GetAsync($"{master.BaseUrl}/api/status", ct);
            if (r.IsSuccessStatusCode)
            {
                var snap = await r.Content.ReadFromJsonAsync<SyncSystem.Contracts.FleetSnapshot>(ct);
                var found = snap?.Agents.FirstOrDefault(a => a.AgentId == rd.AgentId);
                if (found?.Presence == "Online") { relayOnline = true; break; }
            }
        }
        catch { /* not ready */ }
        await Task.Delay(200, ct);
    }
    if (!relayOnline)
        throw new InvalidOperationException($"Relay {rd.AgentId} did not appear Online within timeout");
}

// Now start work agents (relay is known-Online so initial slice push will use relay URL)
foreach (var agent in agents)
    await agent.StartAsync(ct);
```

### Verify Baseline After Corrective Fixes

Run: `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=5" --no-build`  
Expected: **5/5 Pass** (all Phase 5 tests pass before proceeding to new tasks).

---

## New Tasks

### SYN-P5-010: Relay Status Aggregator

Implement before SYN-P5-005 since the test framework needs `GetRelaysStatusAsync()` and SYN-P5-009 tests reference it.

**Task Detail Reference:** [TASK-DETAIL.md#syn-p5-010](TASK-DETAIL.md#syn-p5-010-relay-status-aggregator)  
**Design Reference:** phase5_design.md §10.1–§10.2

**Key deliverables:**
- `IRelayStatusRegistry` + `RelayStatusRegistry` (singleton, `ConcurrentDictionary<string, RelayStatusSnapshot>`) in `SyncSystem.Master/Services/`
- `RelayStatusPoller : BackgroundService` — polls each relay's `GET /api/cache/status` every `Relay:StatusPollIntervalSeconds` seconds (default 30, test override to 1); stores snapshots in registry; gracefully handles unreachable relays (stores `lastError`, does not throw)
- `GET /api/relays/status` endpoint in `SyncSystem.Master/Endpoints/` — reads registry, returns `{ "relays": [...] }` with per-relay `agentId`, `segmentId`, `presenceState`, `dataPlaneUrl`, `cacheEntries[]`, `totalSizeBytes`, `lastPolledAt`, `lastError?`
- `appsettings.json`: add `"Relay": { "StatusPollIntervalSeconds": 30 }`
- `RelayStatusPoller` only polls relays that are `Online` in `IFleetState` (skip unreachable relays to avoid log noise)
- Register services in `Program.cs` (master): `IRelayStatusRegistry`, `RelayStatusPoller` as `BackgroundService`
- `TestMasterClient.GetRelaysStatusAsync(ct)` — calls `GET /api/relays/status`; returns `RelayStatusDump`
- `RelayStatusDump` DTO in test framework: `Relays[]` array; per relay: `AgentId`, `SegmentId`, `PresenceState`, `DataPlaneUrl`, `CacheEntries[]`, `TotalSizeBytes`, `LastPolledAt`, `LastError?`

Test knob: topology builder extension `WithRelayStatusPollInterval(int seconds)` that sets `Relay.StatusPollIntervalSeconds` in master config overrides (test topologies use `1` for fast convergence).

---

### SYN-P5-005: Proactive Relay Cache Warming

**Task Detail Reference:** [TASK-DETAIL.md#syn-p5-005](TASK-DETAIL.md#syn-p5-005-proactive-relay-cache-warming)  
**Design Reference:** phase5_design.md §5.1–§5.4, §9.2–§9.4

**Key deliverables:**
- `Contracts.cs`: add `"CacheWarm"` as a valid `Command.Action` value (no enum needed — action is a string in the contract)
- Master `IntentKind.CacheWarm` and `CacheWarm` intent record: fields `BundleId`, `Version`, `AgentId` (relay); state machine `Queued → Dispatched → Complete | Failed | Cancelled`; persisted in master JSON snapshot alongside `Deploy` intents; schema version bumped 2→3 (silent migration: version-2 snapshots load without error, no CacheWarm intents appear from old state)
- Master deploy-intent resolution: when resolving a `Stage` dispatch for agents in non-master segments, for each distinct relay implied by the resolved agent set, create exactly one `CacheWarm` intent and dispatch it in parallel with Stage dispatches; skip relays in the master's own segment (master-segment agents pull from master directly)
- `GET /api/intents` includes `CacheWarm` intents in the response (existing endpoint must be updated to include all intent kinds)
- `DELETE /api/intents/{id}` can cancel a `CacheWarm` intent (already-complete → no-op 200)
- Relay-side `StateMachineRunner.HandleCacheWarmAsync`: receives `CacheWarm` command; calls `_relayCache.EnsureCachedAsync(bundleId, version, ct)` (via the registered `ICacheCoordinator`); acks `Complete` on success; acks `Failed` with message on exception; does NOT interact with `BundleState` table; does NOT require `Paths:DataRoot` beyond what already exists
- `HubProxy.cs` / `SyncAgentWorker.cs`: relay receives `CacheWarm` command via `OnCommand` handler → routes to `StateMachineRunner`; relay's `StateMachineRunner` already handles unknown actions with a log warning — upgrade the `CacheWarm` case to call `HandleCacheWarmAsync`
- `TestMasterClient.GetCacheWarmIntentsAsync(string? agentId, ct)` — filters `GET /api/intents` by `kind == "CacheWarm"` (and optionally by `agentId`)

Note: The relay needs the `ICacheCoordinator` injected into `StateMachineRunner`. Since `StateMachineRunner` currently doesn't have it, inject it optionally: `ICacheCoordinator? relayCache = null` in the constructor (DI provides it for relay agents via the `if (isRelay)` registration block in `Program.cs`; non-relay agents get null). Call `HandleCacheWarmAsync` only when `_relayCache is not null`.

---

### SYN-P5-006: Relay Cache Disk-Watermark LRU GC

**Task Detail Reference:** [TASK-DETAIL.md#syn-p5-006](TASK-DETAIL.md#syn-p5-006-relay-cache-disk-watermark-lru-gc)  
**Design Reference:** phase5_design.md §7.1–§7.6

**Key deliverables:**
- `CacheEntryHandle` additions: `int ActiveReads` (Interlocked increment/decrement), `DateTimeOffset LastAccessedAt`
- `CountingFileResult : IResult` in `SyncSystem.Cache/` — wraps `Results.File(fullPath, mimeType, enableRangeProcessing: true)`; increments `handle.ActiveReads` before serving; decrements and updates `LastAccessedAt` in finally; use in `RelayEndpoints.ServeRelayContent` instead of direct `Results.File`
- `CacheCoordinator.EvictIfOversizedAsync()`: called after each successful fill; selects `Cached` entries with `ActiveReads == 0` and `age >= MinCacheAge` (configurable), sorted by `LastAccessedAt` ascending; evicts until `totalBytes <= MaxCacheBytes * WatermarkPercent / 100`; moves each via `Directory.Move` to `_trash/{ticks}-{bundleId}-{version}/`; removes from in-memory map; logs evictions; enqueues `OperatorMessage.Warning` if still over target after exhausting all candidates
- `CacheCoordinator.EvictIfOversizedAsync()` returns immediately when `Cache.GcEnabled == false`
- `TrashCleanupService : BackgroundService` in `SyncSystem.Cache/` (or in agent): sweeps `_trash/` every `Cache.TrashSweepIntervalSeconds` seconds (default `3600`; tests set to `5`); deletes directories older than `TrashRetentionHours`
- `CacheOptions` additions: `double MaxCacheGB` (default `10.0`), `double WatermarkPercent` (default `80.0`), `int MinCacheAgeMinutes` (default `5`), `int TrashSweepIntervalSeconds` (default `3600`), `bool GcEnabled` (default `false` — must be explicitly enabled on relays)
- `agent.json` and relay env-var setup in `Program.cs`: set `GcEnabled: true` for relay `CacheOptions`
- `CacheEntry` snapshot updated: add `ActiveReads` and `LastAccessedAt` fields to `CacheEntry` record and to the `/api/cache/status` endpoint response
- `TrashCleanupService` registered in agent `Program.cs` (relay path only, since GC is disabled on master); also register it in master `Program.cs` guarded by `Cache.GcEnabled` for future flexibility

Test topology extension: `WithRelayConfig("REL-A", c => { c.Cache.MaxCacheGB = 0.005; c.Cache.MinCacheAgeMinutes = 0; c.Cache.WatermarkPercent = 80; c.Cache.TrashSweepIntervalSeconds = 5; })` — wires these into the relay's generated `agent.json` via `RelayConfigOverrides` in `TestClusterTopology`.

---

### SYN-P5-007: CAL Validation

**Task Detail Reference:** [TASK-DETAIL.md#syn-p5-007](TASK-DETAIL.md#syn-p5-007-cal-validation)  
**Design Reference:** phase5_design.md §8.1–§8.4

**Key deliverables:**
- `CalValidation` static class in `test/SyncSystem.Tests.Integration/Framework/`:
  - `AssertNasSeenOnce(CacheStateDump masterCache, string bundleId, string version)`
  - `AssertRelaySeenMasterOnce(CacheStateDump relayCache, string bundleId, string version)`
  - `AssertNoNasRootOnRelay(TestCluster cluster)` — reads relay process env vars (or generated agent.json) to confirm no `Paths:NasRoot`
  - `AssertCacheWarmIntentsComplete(IReadOnlyList<IntentSummary> warmIntents, int expectedCount)`
  - `ValidateCalInvariant(TestCluster cluster, ITestOutputHelper output, string bundleId, string version, string[] relayIds)`
- Operational runbook: `doc/cal-validation-runbook.md` per design §8.2–§8.4

---

### SYN-P5-008 (Remaining): Test Framework Phase 5 Additions

The partial SYN-P5-008 work from BATCH-08 (topology builders, `AgentProcess` relay fields, `TestCluster` relay support, `SiteConfigBuilder` relay config, `TestAgentClient.GetCacheStateAsync()`, `CacheStateDump`, `Phase5CollectionDef`, and 5 basic Phase 5 tests) is already in place.

Complete the remaining items. **Task Detail Reference:** [TASK-DETAIL.md#syn-p5-008](TASK-DETAIL.md#syn-p5-008-test-framework-phase-5-additions)

Items to add:
1. **`FullCascade(int segmentCount, int agentsPerSegment)` topology builder** in `TestClusterTopologyBuilder.cs` — creates `segmentCount` segments each with 1 relay and `agentsPerSegment` work agents; relay IDs are `REL-A`, `REL-B`, ..., `REL-Z` (up to 26); agent IDs are `SIM-A1..n`, `SIM-B1..n`, etc.

2. **`WithRelayConfig(string relayAgentId, Action<RelayTestConfig> configure)` extension** in `TestClusterTopologyBuilder.cs`:
   - `RelayTestConfig` value object: `Cache.MaxCacheGB`, `Cache.WatermarkPercent`, `Cache.MinCacheAgeMinutes`, `Cache.TrashRetentionHours`, `Cache.TrashSweepIntervalSeconds`, `Cache.UpstreamReadDelayMs`, `Cache.GcEnabled`
   - These values flow into `RelayConfigOverrides` dictionary, picked up by `SiteConfigBuilder` when generating relay `agent.json` env vars
   - Note: `WithRelayUpstreamDelayMs` already exists in BATCH-08 code; unify or extend it to use `WithRelayConfig`

3. **`CacheEntry` DTO additions** in `CacheStateDump.cs`: add `ActiveReads: int`, `LastAccessedAt: DateTimeOffset?`, `FilledAt: DateTimeOffset?` (alias for `CompletedAt`); `CacheStateDump.TotalSizeBytes: long` (sum of all file sizes in cache entries)

4. **`RelayCacheFixtures.FillRelayCacheToCapacityAsync(TestCluster cluster, string relayAgentId, int bundleCount)`** — publishes `bundleCount` small bundles (using `PreparedBundles` helpers), deploys each to one work agent in the relay's segment, waits for each to be `Cached` on the relay; returns when all are cached

5. **Relay failure injection support**: `TestAgentClient(relayId).InjectNetworkFailureAsync(rule)` — calls the relay's `/api/test/failure/inject` endpoint (same failure injection middleware already used for Phase 4 tests); since relay has `Testing:Enabled`, the failure injection middleware is already registered; no new server-side code needed — just add the client method

6. **`WithRelayStatusPollInterval(int seconds)` topology extension** — sets `Relay.StatusPollIntervalSeconds` in master config overrides

7. **Diagnostic bundle additions** — on test failure capture, include relay cache state in `_artifacts/`; `TestCluster.DisposeAsync` or the failure hook should save each relay's `relay-cache/bundles/` and `agent.db` to `_artifacts/`

---

### SYN-P5-009: Full Phase 5 Integration Test Suite

**Task Detail Reference:** [TASK-DETAIL.md#syn-p5-009](TASK-DETAIL.md#syn-p5-009-phase-5-integration-tests)  
**Test Design Reference:** phase5_test_design.md §6–§7

The 5 basic Phase 5 tests from BATCH-08 remain in `Phase5IntegrationTests.cs`. Add all remaining tests to the same file (or split into a `Phase5IntegrationTests.Cascade.cs`, `Phase5IntegrationTests.Failover.cs`, etc. for readability — developer's choice).

**Tests to add** (tests from BATCH-08 are already present and should now pass after C1+C2):

**Cascade + CAL tests:**
- `Cascade_ThreeSegments_FullCascadeCAL` — `FullCascade(3, 3)`; all 9 agents `Active`; each of 3 relays `UpstreamReadCount == 1`; master `UpstreamReadCount == 1`; `ValidateCalInvariant` passes
- `Cascade_MasterSegmentAgent_PullsDirectlyFromMaster` — topology with 1 master-segment agent + 1 non-master segment with 2 agents; master-segment agent `DataSource.Kind == "Master"`; non-master agents `DataSource.Kind == "Relay"`; master `UpstreamReadCount == 1`

**CacheWarm tests (require SYN-P5-005):**
- `CacheWarm_TwoSegmentDeploy_TwoIntentsCreatedAndComplete` — `TwoSegmentsWithRelays(1,1)`; exactly 2 `CacheWarm` intents; both target correct relay; both reach `Complete`
- `CacheWarm_MasterSegmentOnly_ZeroWarmIntents` — agents only in master-segment; `GetCacheWarmIntentsAsync()` returns empty list
- `CacheWarm_RelayKilledBeforeWarmCompletes_AgentsFallBackToMaster` — relay killed mid-fill for CacheWarm (use `UpstreamReadDelayMs=2000` to delay fill, then kill relay); slice flips to master; all agents reach `Active` via master; `master.UpstreamReadCount == 1`

**Slice / presence tests (require SYN-P5-003 coalescing):**
- `Slice_RelayKilled_SliceFlipsToMaster` — kill relay process; wait up to 45 s; agent `DataSource.Kind == "Master"`
- `Slice_RelayRestarted_SliceFlipsBackToRelay` — relay killed → slice to master → relay restarted → slice back to relay (verify via `GetSliceAsync` polling)
- `Slice_RelayPresenceChange_PushedWithThrottling` — see phase5_test_design.md §7.3; kill and restart relay within 1 s (2 presence events); verify agent receives ≤ 2 `ConfigUpdate` messages (check `sliceManager.UpdatesReceived` via state dump); the 2-second coalescing in `ConfigPushService` ensures this

**Relay failover mid-transfer tests:**
- `RelayFailover_MidTransfer_AgentResumesAgainstMaster` — per phase5_test_design.md §7.2; inject `UpstreamReadDelayMs=3000` on relay; start deploy; once work agent is `Transferring`, kill relay; slice flips to master; agent resumes and reaches `Active`; `master.UpstreamReadCount == 1`
- `RelayFailover_ByteRangePreserved_NoFullRedownload` — verify `bytesPulled` at kill time > 0; after recovery `bytesPulled == bundleSize`
- `RelayFailover_RelayReturns_NextDeployUsesRelay` — after failover-completed deploy, restart relay; new deploy to same agent: slice flips back to relay; relay serves new bundle; `REL-A.UpstreamReadCount == 1`

**LRU GC tests (require SYN-P5-006):**
- `RelayCache_OverWatermark_LRUEviction` — per phase5_test_design.md §7.4; relay config `MaxCacheGB=0.005`, `MinCacheAgeMinutes=0`; fill 10 × ~600 KB bundles sequentially; verify `rs.TotalSizeBytes < 5_000_000 * 0.9`; oldest bundle absent; most recent bundle `Cached`
- `RelayCache_ActiveReadsProtected_InFlightEntryNotEvicted` — inject response delay; trigger eviction; in-flight entry not evicted; another LRU candidate evicted instead
- `RelayCache_TrashClearedAfterRetention` — `TrashRetentionHours` very small (e.g., `0.0001`), `TrashSweepIntervalSeconds=5`; wait 10 s after eviction; `_trash/` is empty
- `RelayCache_RestartWithWarmCache_NoUpstreamRefill` — fill relay cache; restart relay process; new agent joins; relay serves from warm cache; `UpstreamReadCount` unchanged after restart

**Failure injection isolation test:**
- `RelayFailureInjection_TargetedRelay_OtherSegmentUnaffected` — `TwoSegmentsWithRelays(2,2)`; inject Drop on `REL-A`; seg-A agents fail; seg-B agents reach `Active` normally

**CAL helper test:**
- `CalNoNasRoot_AllRelays_ValidatedByHelper` — `AssertNoNasRootOnRelay(cluster)` passes on `TwoSegmentsWithRelays` topology

**Note on RelayStatusAggregator tests**: Add basic coverage within existing tests:
- After cascade: assert `GetRelaysStatusAsync()` returns relay entry with `PresenceState == "Online"` and at least one cache entry
- After relay kill: assert within 3 s that entry transitions to `Unreachable`
These can be inline assertions in `Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment` and `Slice_RelayKilled_SliceFlipsToMaster`.

---

## TASK-TRACKER Updates

After all tests pass (`dotnet test --filter "Phase=5"` exits 0), update `doc/TASK-TRACKER.md`:
- Mark SYN-P5-001 through SYN-P5-010 as `[x]`

---

## Build and Test Requirements

1. `dotnet build SyncSystem.sln -c Debug` → 0 errors
2. `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=5"` → all new Phase 5 tests pass
3. `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4"` → 24/24 pass (no regression)
4. Full suite regression: `dotnet test SyncSystem.sln -c Debug` → Manifest + Publish + CLI unit tests still pass; Phases 1-4 integration tests pass

## Report Format

Write `d:\Work\Syncer\.dev\syncer\reports\BATCH-09-REPORT.md` covering:
- Summary of changes (files created/modified per task)
- Build result
- Test results: Phase 5 count and pass rate; Phase 4 regression check
- Any design decisions made during implementation
- Known limitations or deferred items

---

## Key Files for Context

**Existing Phase 5 code (BATCH-08):**
- `src/SyncSystem.Cache/CacheCoordinator.cs` — `IBundleSource`, `CacheCoordinator`, `CacheOptions`
- `src/SyncSystem.Agent/RelayDataPlaneHost.cs` — relay lifecycle service (initializes cache, subscribes to slice changes)
- `src/SyncSystem.Agent/RelayEndpoints.cs` — `GET /content/bundles/{id}/{v}/{*path}`, `GET /api/cache/status`
- `src/SyncSystem.Agent/MasterBundleSource.cs` — HTTP bundle source for relay
- `src/SyncSystem.Agent/AgentSliceManager.cs` — `SliceChanged` event
- `src/SyncSystem.Agent/StateMachineRunner.cs` — where `HandleCacheWarmAsync` must be added
- `src/SyncSystem.Master/Services/SiteConfigStore.cs` — `ComputeDataSource` 5-case logic
- `src/SyncSystem.Master/Services/FleetState.cs` — `PresenceChanged` event, `GetPresence()`
- `src/SyncSystem.Master/Services/ConfigPushService.cs` — 2-second coalesced re-push on presence change
- `test/.../Framework/AgentProcess.cs` — `CreateRelay()` (needs C1 fix)
- `test/.../Framework/TestCluster.cs` — startup sequence (needs C2 fix)
- `test/.../Framework/SiteConfigBuilder.cs` — relay site-config generation
- `test/.../Framework/TestClusterTopologyBuilder.cs` — `OneSegmentWithRelay(n)`, `TwoSegmentsWithRelays(a,b)`, `WithRelayUpstreamDelayMs()`
- `test/.../Phase5/Phase5IntegrationTests.cs` — 5 existing Phase 5 tests (must pass after C1+C2)
- `test/.../Phase5CollectionDef.cs` — `[Collection("Phase5")]` definition

**Design and task reference:**
- `doc/phase5_design.md` — full architecture
- `doc/phase5_test_design.md` — full test specification with code examples
- `doc/TASK-DETAIL.md` — per-task success conditions
- `d:\Work\Syncer\.dev\syncer\reviews\BATCH-08-REVIEW.md` — BATCH-08 defect analysis
