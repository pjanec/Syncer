# Batch 14 Report — Phase 10 Integration Tests

**Status:** COMPLETE  
**Phase 10 tests:** 32 / 32 passed  
**Regression (Phase 1–9):** 246 / 246 passed  

---

## Summary of Changes

Eight root causes were identified and fixed to make all 32 Phase 10 integration tests pass. One pre-existing Phase 2 test failure (stale schema-version assertion) was also corrected as part of regression maintenance.

---

## Root Causes & Fixes

### Fix A — JSON key mismatch in `SetFleetSyncModeAsync`

**File:** `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs`  
**Problem:** The helper sent `{ "enable": true }` but the master endpoint expects `{ "enabled": true }`. All mode-enable calls silently succeeded with HTTP 200 but had no effect, so fleet sync was never actually enabled.  
**Fix:** Renamed the JSON property from `enable` to `enabled`.

```csharp
var body = enable
    ? (object)new { enabled = true, window }
    : new { enabled = false };
```

---

### Fix B — `SegmentDispatchQueue.RunAsync` never started

**File:** `src/SyncSystem.Master/Services/SegmentDispatchQueue.cs`  
**Problem:** `SegmentDispatchQueue` has a `RunAsync` pump that dequeues dispatch intents. No `BackgroundService` was registered to start it, so the queue filled up but nothing was ever processed.  
**Fix:** Added `SegmentDispatchQueueRunner : BackgroundService` at the bottom of the file and registered it via `AddHostedService<SegmentDispatchQueueRunner>()` in `Program.cs`.

```csharp
public sealed class SegmentDispatchQueueRunner : BackgroundService
{
    private readonly SegmentDispatchQueue _queue;
    public SegmentDispatchQueueRunner(SegmentDispatchQueue queue) => _queue = queue;
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await _queue.RunAsync(stoppingToken); }
        catch (OperationCanceledException) { }
    }
}
```

---

### Fix C — Default topology window `"00:00-23:59"` caused auto-enable

**Files:** `test/SyncSystem.Tests.Integration/Phase10/Phase10IntegrationTests.cs`  
**Problem:** `ThreeAgentFleetTopo`, `TwoSegmentFleetTopo`, and the P10T026 custom topology all used `FleetSyncWindow = "00:00-23:59"`. When the window is non-empty, `FleetSyncScheduler.ReconcileOnceAsync` auto-enables fleet sync at startup before any bundles are registered. When the test then calls `SetFleetSyncModeAsync(enable: true)`, it returns `AlreadyEnabled`; no `Changed` event fires; `FleetSyncDispatcher.DispatchAsync` is never invoked with real bundles; agents never reach Active; tests time out.  
**Fix:** Changed all dispatch-testing topologies to use `FleetSyncWindow = ""` (scheduler-managed window disabled).

---

### Fix D — `RunAsync` exited permanently on fleet-sync-inactive check

**File:** `src/SyncSystem.Master/Services/SegmentDispatchQueue.cs`  
**Problem:** Inside the dequeue loop, when fleet sync was not active the code executed `return`, terminating `RunAsync` entirely. After fleet sync was later enabled, the queue was dead.  
**Fix:** Changed `return` to `continue` so the loop continues polling.

---

### Fix E — `FleetSyncScheduler` NPE on null `FleetSync` config

**File:** `src/SyncSystem.Master/Services/FleetSyncScheduler.cs`  
**Problem:** When topology has `FleetSyncWindow = ""`, `SiteConfigBuilder` emits `"fleetSync": null` in the JSON. System.Text.Json deserialises this as a `null` C# reference. `FleetSyncScheduler.ExecuteAsync` then crashed with `NullReferenceException` on `FleetSync.PollIntervalSeconds`. Because .NET 8's default is `BackgroundServiceExceptionBehavior.StopHost`, an unhandled exception in `ExecuteAsync` stops the entire master host, bringing down the test cluster.  
**Fix:**
- Added early return in `ReconcileOnceAsync`: `if (cfg is null) return;`
- Used null-safe read in `ExecuteAsync`: `FleetSync?.PollIntervalSeconds ?? 60`

---

### Fix F — `FleetSyncDispatcher` lazy singleton never instantiated

**File:** `src/SyncSystem.Master/Program.cs`  
**Problem:** `IFleetSyncDispatcher` is registered as a singleton. Its constructor subscribes to the `Changed` event on `IFleetSyncModeService`. However, DI singletons are only created on first resolution. Nothing in the startup path resolved `IFleetSyncDispatcher`, so the event subscription was never registered. Fleet sync mode changes fired the `Changed` event but nobody was listening.  
**Fix:** Added eager resolution in `Program.cs` immediately after `SetFleetSyncModeService` is called:

```csharp
app.Services.GetRequiredService<IFleetSyncDispatcher>();
```

---

### Fix G — P10T012 topology used `FleetSyncBasic()` with default non-empty window

**File:** `test/SyncSystem.Tests.Integration/Phase10/Phase10IntegrationTests.cs`  
**Problem:** P10T012 called `TestClusterTopologyBuilder.FleetSyncBasic()` without arguments. The default parameter is `window = "00:00-23:59"`, triggering the same auto-enable problem as Fix C.  
**Fix:** Changed the call to `TestClusterTopologyBuilder.FleetSyncBasic("")` to disable window-based scheduling.

---

### Fix H — `SegmentDispatchQueue.Configure()` never called

**File:** `src/SyncSystem.Master/Program.cs`  
**Problem:** `MaxConcurrentPerSegment` is defined in the site config and controls the concurrency of per-segment dispatch semaphores. `SegmentDispatchQueue.Configure()` must be called to apply this setting. The call was absent; the queue always used its internal default of `_maxConcurrent = 5`.  
**Fix:** Added after site config is loaded and validated:

```csharp
var fleetSyncCfg = siteConfigStore.Current.Operational.FleetSync;
if (fleetSyncCfg is not null && fleetSyncCfg.MaxConcurrentPerSegment > 0)
    app.Services.GetRequiredService<SegmentDispatchQueue>().Configure(fleetSyncCfg.MaxConcurrentPerSegment);
```

---

### Fix I — Phase 2 stale schema-version assertion (regression maintenance)

**File:** `test/SyncSystem.Tests.Integration/Phase2IntegrationTests.cs`  
**Problem:** `Snapshot_SchemaVersionIsOne` asserted `Assert.Equal(2, schema)`. The snapshot schema version has been incremented across multiple phases (Phase 10 set it to 5 to persist `FleetSyncMode`). The assertion had been stale since Phase 3 first bumped the version above 2; it was not caught in previous regression runs because those runs scoped to Phases 4–9 only.  
**Fix:** Updated assertion to `Assert.Equal(5, schema)` to match the current schema version.

---

## Files Changed

| File | Change |
|------|--------|
| `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` | `enable` → `enabled` JSON property (Fix A) |
| `src/SyncSystem.Master/Services/SegmentDispatchQueue.cs` | Added `SegmentDispatchQueueRunner`; `return` → `continue` in loop (Fixes B, D) |
| `src/SyncSystem.Master/Program.cs` | Register `SegmentDispatchQueueRunner`; eager resolve `IFleetSyncDispatcher`; call `Configure()` on queue (Fixes B, F, H) |
| `test/SyncSystem.Tests.Integration/Phase10/Phase10IntegrationTests.cs` | `ThreeAgentFleetTopo`, `TwoSegmentFleetTopo`, P10T026, P10T012 window → `""` (Fixes C, G) |
| `src/SyncSystem.Master/Services/FleetSyncScheduler.cs` | Null-safe `FleetSync` access (Fix E) |
| `test/SyncSystem.Tests.Integration/Phase2IntegrationTests.cs` | Schema version assertion `2` → `5` (Fix I) |

---

## Test Results

### Phase 10

```
Passed!  - Failed: 0, Passed: 32, Skipped: 0, Total: 32, Duration: 2 m 7 s
```

All 32 `[Trait("Phase", "10")]` tests pass.

### Phase 1–9 Regression

```
Passed!  - Failed: 0, Passed: 246, Skipped: 0, Total: 246, Duration: 12 m 41 s
```

No regressions. The one failure observed in the first regression run (`Snapshot_SchemaVersionIsOne`) was a pre-existing stale assertion corrected under Fix I.
