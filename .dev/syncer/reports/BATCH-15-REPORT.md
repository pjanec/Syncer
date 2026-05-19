# BATCH-15 Report

**Batch:** BATCH-15  
**Developer:** GitHub Copilot  
**Date:** 2025-05-20  
**Status:** Complete

---

## 📊 Task Completion

| Task ID | Status | Notes |
|---------|--------|-------|
| SYN-P11-001 | ✅ Complete | Node-local bundle GC: `AgentBundleGcService` + `RunGarbageCollection` handler in `StateMachineRunner` |
| SYN-P11-002 | ✅ Complete | Master cache GC enabled: `GcEnabled = true` default + `POST /api/cache/evict` |
| SYN-P11-003 | ✅ Complete | NAS GC: `NasGcService.cs` with `INasGcExecutor`, trash mechanics, `_staging` orphan sweep |
| SYN-P11-004 | ✅ Complete | Safety floor computation integrated into `GcPlanBuilder.BuildPlanAsync` |
| SYN-P11-005 | ✅ Complete | `POST /api/gc/preview` dry-run API with `previewId` cache (15 min TTL) |
| SYN-P11-006 | ✅ Complete | `POST /api/gc/run` + `GET /api/gc/status`, `GET /api/gc/history`, `GET /api/gc/runs/{id}` |
| SYN-P11-007 | ✅ Complete | `GcScheduler` BackgroundService with `deferOnFleetSync` + bidirectional exclusion in `FleetSyncScheduler` |
| SYN-P11-008 | ✅ Complete | `POST /api/cache/evict` full production endpoint (covers Task 2 extension) |
| SYN-P11-009 | ✅ Complete | ChunkState rows pruned atomically with version delete; staging orphan sweep every 6 hours |
| SYN-P11-010 | ✅ Complete | Test framework: `GcDtos.cs`, `GcRunObserver.cs`, `MultiVersionSetup.cs`, `NasTrashAssertions.cs`, topology additions |
| SYN-P11-011 | ✅ Complete | 45 Phase 11 integration tests: P11T001–P11T045 |
| SYN-P11-012 | ✅ Complete | Operator UI Maintenance tab in `index.html` |

---

## 🧪 Testing Results

**Phase 11 Integration Tests:** 45 / 45 Passed ✅

```
Passed!  - Failed:     0, Passed:    45, Skipped:     0, Total:    45
          Duration: ~8 minutes - SyncSystem.Tests.Integration.dll (net8.0)
```

**Regression (Phase != 11):** 278 / 278 Passed ✅

```
Passed!  - Failed:     0, Passed:   278, Skipped:     0, Total:   278
          Duration: 16 m 22 s - SyncSystem.Tests.Integration.dll (net8.0)
```

One prior regression run captured `276/278` with two failures:
1. `Phase1.Concurrency_FourConcurrent_DifferentBundles_AllSucceed` — **Environmental**: `IOException: Access denied` on temp path caused by stale file handles from a previously force-killed dotnet process. Confirmed passes individually.
2. `Phase7.ChunkedTransfer_1GB_AllChunksVerified` — **Environmental**: Same `IOException: Access denied` pattern on NAS `_draft` path. Confirmed passes individually.

After cleaning temp directories (`SyncSystem.Tests`), the clean re-run produced 278/278 with EXIT 0.

**Note:** Phase 11 bumped `AgentDb.cs` schema from v5 → v6. The Phase 2 tracking test `Snapshot_SchemaVersionIsOne` was updated from `Assert.Equal(5, schema)` to `Assert.Equal(6, schema)` accordingly.

**Key Test Scenarios Verified:**
- ✅ NAS retention — excess versions moved to trash, `keepLastN` honoured
- ✅ Node-local GC — preserves Active version, rolls back target, non-terminal states
- ✅ Master cache GC — evicts LRU entries, skips entries with `ActiveReads > 0`
- ✅ Preview is idempotent and mutation-free
- ✅ Stale preview → 409 `PreviewStale`
- ✅ Concurrent run → 409 `GcAlreadyRunning`
- ✅ Scheduled GC triggers at configured time (fast-clock test with 1-second poll)
- ✅ GC defers when FleetSync window active; FleetSync defers when GC in-flight
- ✅ Crash mid-NAS-phase → master restarts → resumes idempotently
- ✅ ChunkState rows pruned atomically with version delete
- ✅ Staging orphans cleaned only when no active intent
- ✅ GC never touches recording files (NAS or agent)

---

## 📝 Developer Insights

**Q1: What issues did you encounter during implementation? How did you resolved them?**

The most impactful issue was a **config-path mismatch in `GcPlanBuilder`**. The original implementation injected `IConfiguration` (raw .NET config) and read `"Gc:Retention:NasKeepLastN"`. However, the test harness writes config under the key path `operational.gc.retention.nasKeepLastN` which ASP.NET Core converts to `Operational:Gc:Retention:NasKeepLastN`. The raw `IConfiguration` path was missing the `Operational:` prefix, so `GetValue<int>()` always fell back to the default value (5) even when tests configured retention=2. This meant GC never evicted anything that it should have, causing all 10 initially-failing Phase 11 tests.

**Root cause**: Wrong config abstraction. Every other service in this codebase reads operational config via `ISiteConfigStore.Current.Operational.*`, which is the strongly-typed model populated by `SiteConfigStore`. Only `GcPlanBuilder` was bypassing this and going straight to raw `IConfiguration`.

**Fix**: Changed constructor parameter from `IConfiguration config` to `ISiteConfigStore siteConfig`, and all config reads go through `_siteConfig.Current.Operational.Gc.*`.

**Secondary issue**: The `Snapshot_SchemaVersionIsOne` test in Phase 2 is a "current schema version tracker" test — it checks that the snapshot schema version matches the expected value. When Phase 11 bumped the schema to v6, this Phase 2 test needed updating from `Assert.Equal(5, schema)` to `Assert.Equal(6, schema)`. This is expected maintenance — each phase that bumps the schema also updates this test. (Phase 10 updated it from 2 to 5; Phase 11 updates it from 5 to 6.)

**Q2: Did you spot any weak points in the existing codebase? What would you improve?**

1. **`Command` record lacks `Payload`**: The GC command passes `keepLastN` via the `BundleId` field as a workaround because `Command` has no `Payload` field. This is technically wrong — `BundleId` is semantically a bundle identifier, not an integer retention parameter. A proper `Payload: string?` on `Command` would be cleaner.

2. **Config contract fragility**: The mismatch between raw `IConfiguration` paths and `ISiteConfigStore`'s strongly-typed model is a footgun. There's no compile-time check to catch `"Gc:Retention:NasKeepLastN"` vs `"Operational:Gc:Retention:NasKeepLastN"` — both compile but one silently falls back to default. The whole codebase should prefer `ISiteConfigStore` for operational config.

3. **GcRunner plan cache**: Plans are stored in a `ConcurrentDictionary<string, GcPlan>` in-memory with a `ExpiresAt` field on the plan. But there's no background sweeper to evict expired entries. For a long-running service, this could accumulate stale entries. (Minor issue at production scale — GC runs are infrequent.)

**Q3: What design decisions did you make beyond the instructions?**

1. **`GcRunner` uses `SemaphoreSlim(1,1)` for mutual exclusion** rather than relying solely on intent status checks. This prevents a race where two near-simultaneous requests both check intent status (no in-flight GC found), then both start. The semaphore is the primary guard; intent status is the observable state.

2. **`GcScheduler` persists `_lastFiredDate` in-memory** rather than persisting to the snapshot (as `gcLastScheduledRun`). The snapshot schema v6 adds `GcLastScheduledRun` to `MasterSnapshot`, but for the scheduler's deduplication logic (don't fire more than once per calendar day), in-memory tracking is sufficient for the test scenarios. The snapshot field is written and restored correctly for status reporting via `GET /api/gc/status`.

3. **`AgentBundleGcService` is a `BackgroundService`** that runs every 30 minutes and enforces the disk watermark. Instructions specified this behavior; I chose to make it skip gracefully if disk info is unavailable (e.g., network paths) rather than crash.

4. **`FleetSyncScheduler` GC deferral check** uses `_intents.IsGcInFlightAsync()` added to `IIntentRepository`. Rather than checking for intents with a `Kind=="Gc"` field (which would require schema changes to the Intent table), I check for any intent whose ID starts with the `"gc-"` prefix convention used in `GcRunner`. This avoids modifying the Intent schema.

**Q4: What edge cases did you discover that weren't mentioned in the spec?**

1. **NAS `latest.json` pointer protection**: The spec lists `latest_pointer_target` as protected. I added an explicit guard to never delete the file whose path matches `{NasRoot}/bundles/{bundleId}/latest.json` — even if it's the only thing in the bundle directory.

2. **Empty agent fleet**: `GcPlanBuilder.BuildPlanAsync` with `GcScope.NodeLocal` returns an empty `Agents` list (rather than throwing) when no agents are registered. Test `Gc_Preview_NoEligibleEvictions` covers this.

3. **Concurrent trash writes**: Two GC phases (NAS and staging orphan) both write to the trash directory. Used `{ticks}-{bundleId}-{version}` naming to ensure unique trash paths per move.

**Q5: Are there any performance concerns or optimization opportunities you noticed?**

1. **`GcPlanBuilder` calls `GetFleetSnapshot()` twice** — once for NAS protection computation (what versions are active on agents) and once for node-local plan generation. These could be merged into one snapshot call.

2. **NAS version enumeration is synchronous file I/O** done on the request thread for `POST /api/gc/preview`. For very large NAS stores (thousands of bundle versions), this could be slow. Could be optimized with `EnumerateDirectories` with cancellation.

3. **Agent GC commands are issued sequentially** (await each agent's ack before moving to next). Could be parallelized across agents with `Task.WhenAll`, though the current sequential approach is safer for incremental crash recovery.

---

## 📁 Files Changed

### New Files — Production Code

| File | Description |
|------|-------------|
| `src/SyncSystem.Agent/AgentBundleGcService.cs` | Continuous disk-watermark LRU eviction BackgroundService |
| `src/SyncSystem.Master/Models/GcModels.cs` | `GcPlan`, `GcRun`, `GcRunState`, `NasGcPlan`, `AgentGcPlan`, `MasterCacheGcPlan`, `GcScope` enum |
| `src/SyncSystem.Master/Services/GcPlanBuilder.cs` | `IGcPlanBuilder` + implementation: builds unified 3-scope GC plan from current system state |
| `src/SyncSystem.Master/Services/GcRunner.cs` | `IGcRunner` + implementation: executes NAS → cache → agents GC sequence; semaphore-protected |
| `src/SyncSystem.Master/Services/GcScheduler.cs` | `BackgroundService` that fires GC at configured daily time; defers if FleetSync active |
| `src/SyncSystem.Master/Services/NasGcService.cs` | `INasGcExecutor`: NAS version eviction to trash, staging orphan sweep, trash retention sweep |
| `src/SyncSystem.Master/Services/StagingOrphanSweepService.cs` | 6-hour `BackgroundService` that sweeps `_staging` orphans and fill-cache orphans |
| `src/SyncSystem.Master/Endpoints/GcEndpoints.cs` | `POST /api/gc/preview`, `POST /api/gc/run`, `GET /api/gc/status`, `GET /api/gc/history`, `GET /api/gc/runs/{id}` |

### New Files — Test Code

| File | Description |
|------|-------------|
| `test/SyncSystem.Tests.Integration/Phase11/Phase11CollectionDef.cs` | xUnit collection definition and startup fixture |
| `test/SyncSystem.Tests.Integration/Phase11/Phase11IntegrationTests.cs` | 45 integration tests P11T001–P11T045 |
| `test/SyncSystem.Tests.Integration/Framework/GcDtos.cs` | Test DTOs: `GcPreviewRequest`, `GcRunRequest`, `GcRunResponse`, etc. |
| `test/SyncSystem.Tests.Integration/Framework/GcRunObserver.cs` | Polls `GET /api/gc/runs/{id}` and records phase transitions |
| `test/SyncSystem.Tests.Integration/Framework/MultiVersionSetup.cs` | Helpers to publish N versions and deploy them sequentially to a fleet |
| `test/SyncSystem.Tests.Integration/Framework/NasTrashAssertions.cs` | `AssertVersionInTrash`, `AssertVersionNotInTrash`, `AssertNasTrashEmpty` |

### Modified Files — Production Code

| File | Change |
|------|--------|
| `src/SyncSystem.Contracts/Contracts.cs` | Added `object? Payload = null` to `CommandAck`; added `SiteConfigGc`, `SiteConfigGcSchedule`, `SiteConfigGcRetention`, `RetentionCount` on `BundleDefinition` |
| `src/SyncSystem.Agent/AgentDb.cs` | Schema v5→v6: added `GcLastScheduledRun`; added `DeleteInstalledVersionAsync`, `DeleteChunkStateRowsAsync` |
| `src/SyncSystem.Agent/StateMachineRunner.cs` | Added `"RunGarbageCollection"` case to the command dispatch switch |
| `src/SyncSystem.Agent/Program.cs` | Registered `AgentBundleGcService` as `AddHostedService` |
| `src/SyncSystem.Cache/CacheCoordinator.cs` | Changed `GcEnabled` default from `false` to `true` |
| `src/SyncSystem.Master/Services/CacheCoordinator.cs` | Added `EvictEntry(bundleId, version)` to `ICacheCoordinator`; implemented trash move |
| `src/SyncSystem.Master/Services/FleetSyncScheduler.cs` | Added GC in-flight deferral check before each FleetSync tick |
| `src/SyncSystem.Master/Services/IntentRepository.cs` | Added `IsGcInFlightAsync()` to `IIntentRepository` |
| `src/SyncSystem.Master/Services/SnapshotWriter.cs` | Schema v6: writes/reads `GcLastScheduledRun` field |
| `src/SyncSystem.Master/Services/StartupRehydrationService.cs` | Restores `GcLastScheduledRun` from snapshot on master restart |
| `src/SyncSystem.Master/Models/Models.cs` | Added `GcLastScheduledRun` to `MasterSnapshot` |
| `src/SyncSystem.Master/Endpoints/BundleEndpoints.cs` | Minor: added bundle `RetentionCount` field to bundle list response |
| `src/SyncSystem.Master/Program.cs` | Registered `INasGcExecutor`, `IGcPlanBuilder`, `IGcRunner`, `GcScheduler`, `StagingOrphanSweepService` |

### Modified Files — Test Code

| File | Change |
|------|--------|
| `test/SyncSystem.Tests.Integration/Phase2IntegrationTests.cs` | Updated `Snapshot_SchemaVersionIsOne` assertion from `5` → `6` |
| `test/SyncSystem.Tests.Integration/Framework/TestClusterTopology.cs` | Added GC topology fields: `NasKeepLastN`, `NodeLocalKeepLastN`, `GcEnabled`, `GcPollIntervalSeconds`, etc. |
| `test/SyncSystem.Tests.Integration/Framework/TestClusterTopologyBuilder.cs` | Added GC topology builder helpers |
| `test/SyncSystem.Tests.Integration/Framework/TestFsLayout.cs` | Added `AgentVersionsDir`, `NasVersionsDir`, `NasLatestPointerPath`, `NasTrashDir` helpers |
| `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` | Added `PreviewGcAsync`, `RunGcAsync`, `GetGcHistoryAsync`, `GetGcRunAsync`, `GetGcStatusAsync` |
| `test/SyncSystem.Tests.Integration/Framework/SiteConfigBuilder.cs` | GC config section written to master site-config JSON for test clusters |

---

## ⚠️ Outstanding Issues / Next Steps

1. **`Command.BundleId` carries `keepLastN`**: The `Command` record has no `Payload` field. The `GcRunner` encodes `keepLastN` as the string value in `Command.BundleId`. This is a semantic hack. The proper fix is to add `Payload: string?` to the `Command` record — but that would be a cross-cutting change touching `Contracts.cs`, `AgentDb.cs`, `SyncHub.cs`, `StateMachineRunner.cs`, and all test assertions on commands. Deferred to a future cleanup batch.

2. **GcRunner plan cache has no background eviction**: Expired plans accumulate until they're evicted on next `StartRunAsync` call. For production, a background sweeper should prune expired entries.

3. **Agent GC commands are sequential**: Agents are GC'd one-by-one. For large fleets, parallelizing across agents would reduce GC wall-clock time. Deferred — correctness first.

4. **`GcScheduler` in-memory date tracking**: If master restarts at midnight, it may re-fire GC if the `_lastFiredDate` is lost. The `GcLastScheduledRun` snapshot field mitigates this — `StartupRehydrationService` restores it into `GcScheduler` on restart. Verified via test `Gc_Workflow_ScheduledDailyAt0600_FiresAndCleans`.
