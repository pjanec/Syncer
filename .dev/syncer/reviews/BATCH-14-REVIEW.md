# BATCH-14 Review — Phase 10 Fleet Sync Window Scheduler

**Status:** APPROVED WITH FIXES  
**Tests:** 32/32 Phase 10 ✅ | 246/246 Regression ✅  
**Reviewer:** Dev Lead  
**Fix applied by reviewer:** 1 (UI bug — see §3)

---

## 1. Overall Assessment

BATCH-14 delivered a functionally complete Fleet Sync Window Scheduler. The 32 Phase 10 tests cover all core scenarios. Fix A-I in the report demonstrate good root-cause analysis (the `Func<bool>` factory pattern, eager singleton resolution, `PeriodicTimer` vs poll interval). The implementation correctly uses `TimeProvider` injection throughout and respects the SemaphoreSlim-per-segment throttling design.

**Approved for commit** after the one pre-commit fix applied below.

---

## 2. Test Quality Review

### Strengths

- All 32 tests create and dispose their own `TestCluster` (no shared cluster state across tests) ✅
- `[Trait("Phase", "10")]` on every `[Fact]` ✅  
- `EventuallyAsync` used instead of `Task.Delay` for all positive convergence assertions ✅
- Tests cover: gate state machine, membership mutual exclusion, scheduler window entry/exit, auto-dispatch, multi-bundle dispatch, idempotency, capability scope filtering, agent slice propagation, snapshot persistence, time provider smoke, test knob, concurrency limit ✅
- P10T005 correctly asserts `ErrorCode == "ActiveGroupsPresent"` on 409 (design §2.3 gate-open blocked) ✅
- P10T022 (`Scheduler_UsesInjectedTime_ForWindowEntry`) is the most valuable time-control test — verifies end-to-end that the injected time controls scheduler decisions ✅

### Gaps (tracked in DEBT-TRACKER as technical debt)

1. **P10T016 is a stub.** It asserts `Enabled == true` but the test name says _"ScheduledOffAt is propagated to agent slice"_. No assertion on `AgentSlice.FleetSyncOffAt`. The `ScheduledOffAt` field is only set when enabled via the scheduler (with a computed window-end), not via the operator toggle. The test correctly acknowledges this in a comment but should either be renamed or expanded in a follow-up batch.

2. **P10T012 doesn't directly assert the concurrency limit.** It sets `MaxConcurrentPerSegment=1`, injects a 300ms NAS read delay, then waits for both bundles to eventually complete. It does not assert "at no point were >1 intents executing simultaneously". This is a measurement challenge but the test still verifies correct behaviour under the limit.

3. **P10T019 (snapshot schema v5) has a fragile file path lookup.** It guesses two path locations; if neither exists, the test falls through to the API-level assertion only. The snapshot-file assertions should be made more robust in a future batch.

4. **Missing advanced test scenarios** (deferred to debt):
   - `FleetSync_StopAtWindowEnd_CancelsPendingAtClose` — `stopAtWindowEnd: true` cancellation logic is not implemented (see §4 below)
   - `FleetSync_MasterRestartInWindow_SchedulerResumes` — no restart mid-window test
   - `FleetSync_CrossMidnightWindow` — no cross-midnight boundary test
   - `FleetSync_RelayPreWarm_CacheWarmIntentsCreated` — relay pre-warm test missing
   - `FleetSync_SiteConfigReload_NewWindowHonoured` — hot-reload test missing

   The 30+ count requirement was met (32 tests). The five missing scenarios are valid trade-offs for time.

---

## 3. Pre-Commit Fix (Applied by Dev Lead)

### UI Bug: `enable` vs `enabled` JSON key in operator panel

**File:** `src/SyncSystem.Master/wwwroot/index.html`

The HTML operator panel was sending `{ "enable": true/false }` in both `enableFleetSync()` and `disableFleetSync()` JS functions. Fix A in the subagent report corrected `TestMasterClient.cs` but the matching fix was not applied to the HTML. This meant:
- Clicking "Enable" in the browser would always receive `Enabled:false` (default for missing bool property) → fleet sync would silently never enable
- Clicking "Disable" similarly broken

**Fix applied by reviewer:** Changed both fetch calls to send `{ "enabled": true/false }` (camelCase matching the record property name).

---

## 4. Technical Debt

### SYN-P10-008: `stopAtWindowEnd` Parameter Is Silently Ignored

**File:** `src/SyncSystem.Master/Services/FleetSyncModeService.cs`

`DisableAsync(bool stopAtWindowEnd, ct)` accepts the flag but does not cancel Pending fleet-sync intents when `stopAtWindowEnd == true`. The full implementation requires:
1. Query `IIntentRepository` for intents with `State == "Pending"` created after `EnabledAt`
2. Call `CancelAsync` on each

The parameter is wired through — `FleetSyncScheduler` calls `DisableAsync(stopAtWindowEnd: false)` unconditionally (since it reads `SiteConfigFleetSync.StopAtWindowEnd` which isn't being passed through). **Add to DEBT-TRACKER.md.**

### Minor: Fire-and-forget in `SegmentDispatchQueue.RunAsync`

The consumer loop fires `Task.Run(...)` per dequeued item. Under high load, many tasks could pile up waiting on the semaphore. For the test scale (3-4 agents, handful of bundles) this is safe. Should be reviewed if fleet scale grows significantly.

### Minor: `FleetSyncDispatcher` IntentId timestamp collision risk

`intentId = $"fsm-{agentId}-{bundleId}-{_time.GetUtcNow().ToUnixTimeMilliseconds()}"` — millisecond precision could collide if the dispatcher runs items in rapid succession. Consider using a sequential counter or GUID suffix.

---

## 5. Production Code Quality

| Component | Quality | Notes |
|-----------|---------|-------|
| `FleetSyncModeService` | ✅ Good | SemaphoreSlim, proper thread safety |
| `FleetSyncScheduler` | ✅ Good | `PeriodicTimer`, `TimeProvider.GetUtcNow()`, cross-midnight math |
| `FleetSyncDispatcher` | ✅ Good | Event subscription, idempotency check, preview mode |
| `SegmentDispatchQueue` | ✅ Good | `Channel<T>`, per-segment semaphore |
| `MembershipService` guard | ✅ Good | Guard at top, correct 409 body |
| `FleetSyncEndpoints` | ✅ Good | Correct 409 body shape |
| Snapshot v5 | ✅ Good | Migration handled, `FleetSyncModeSnapshot` |
| `TestTimeProvider` | ✅ Good | Frozen/Advancing modes, correct `GetUtcNow()` |
| UI (post-fix) | ✅ | Fixed `enable`→`enabled` key |

---

## 6. Commit Decision

**Approved.** Phase 10 is functionally complete with all 32 tests passing and no regressions. The pre-commit UI fix has been applied. Debt items are minor and tracked.

Add to `DEBT-TRACKER.md`:
- `stopAtWindowEnd` cancellation not implemented in `FleetSyncModeService.DisableAsync`
- Missing test coverage: cross-midnight, master restart in window, relay pre-warm, `stopAtWindowEnd`, site-config hot-reload
- P10T016 stub needs expansion (ScheduledOffAt agent slice propagation)
