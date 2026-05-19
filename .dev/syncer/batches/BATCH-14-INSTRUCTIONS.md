# BATCH-14: Fleet Sync Window Scheduler

**Batch Number:** BATCH-14  
**Tasks:** SYN-P10-001 through SYN-P10-011  
**Phase:** Phase 10 — Fleet Sync Window Scheduler  
**Priority:** HIGH  
**Dependencies:** BATCH-13 (Phase 9, committed at `00ab1f2`)

---

## 📋 Onboarding & Workflow

### Developer Instructions
Implement Phase 10: the Fleet Sync Window Scheduler. This adds time-driven mass synchronisation — an overnight bulk-distribution of fleet-scoped bundles to all agents with per-segment throttling. Tests rely heavily on `TimeProvider` injection for deterministic time control.

### Required Reading (IN ORDER)
1. **Task Definitions:** `d:\Work\Syncer\doc\TASK-DETAIL.md` — tasks SYN-P10-001 through SYN-P10-011
2. **Design Document:** `d:\Work\Syncer\doc\phase10_design.md` — full production design
3. **Test Design:** `d:\Work\Syncer\doc\phase10_test_design.md` — test infrastructure and test cases
4. **Previous Review:** `d:\Work\Syncer\.dev\syncer\reviews\BATCH-13-REVIEW.md` (if exists)
5. **Contracts:** `src\SyncSystem.Contracts\Contracts.cs` — existing types (`SiteConfigOperational`, `AgentSlice`, `IntentSummary`, etc.)
6. **Master Program:** `src\SyncSystem.Master\Program.cs` — DI registration pattern
7. **Master Models:** `src\SyncSystem.Master\Services\SnapshotWriter.cs` — snapshot at schema v4
8. **MembershipService:** `src\SyncSystem.Master\Services\MembershipService.cs` — needs fleet-sync guard
9. **TestCluster framework:** `test\SyncSystem.Tests.Integration\Framework\TestCluster.cs`
10. **TestMasterClient:** `test\SyncSystem.Tests.Integration\Framework\TestMasterClient.cs`
11. **TestClusterTopology:** `test\SyncSystem.Tests.Integration\Framework\TestClusterTopology.cs`

### Source Code Location
- **Master production:** `src\SyncSystem.Master\`
- **Agent production:** `src\SyncSystem.Agent\`
- **FakeApp production:** `src\SyncSystem.FakeApp\`
- **Contracts:** `src\SyncSystem.Contracts\Contracts.cs`
- **Test framework:** `test\SyncSystem.Tests.Integration\Framework\`
- **Test project:** `test\SyncSystem.Tests.Integration\Phase10\` (create new directory)

### Build Commands
```powershell
# Build all
dotnet build SyncSystem.sln -c Debug

# Run Phase 10 tests only
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=10" --no-build

# Regression (Phase 1-9)
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4|Phase=5|Phase=6|Phase=7|Phase=8|Phase=9" --no-build
```

### Report Submission
Write report to: `d:\Work\Syncer\.dev\syncer\reports\BATCH-14-REPORT.md`

---

## Context

Phase 10 adds the Fleet Sync Window — a time-driven scheduled feature that automatically deploys latest fleet-scoped bundle versions to all agents during a configured overnight window. This is the first phase that uses `TimeProvider` injection for test-time control.

**What exists already:**
- `SiteConfigOperational.FleetSyncWindow` property (`""` by default) — already in `Contracts.cs`
- `TimeProvider.System` registered in DI on both master and agent
- `IFleetState.GetAgentsWithGroup()` presumably exists (or similar method to get agents with group memberships)
- `AgentSlice` record in contracts (needs two new fields)
- `MembershipService` (needs guard)

**What needs to be built (everything new):**
- `FleetSyncModeState` + `IFleetSyncModeService` + `FleetSyncModeService`
- `FleetSyncScheduler` (BackgroundService)
- `FleetSyncDispatcher`
- `SegmentDispatchQueue`
- Fleet-sync REST endpoints
- Snapshot schema v5 migration
- `TestTimeProvider` + time control endpoints (master + agent + fake-app)
- Test framework: `TestCluster` time methods, `TestMasterClient` fleet-sync extensions
- Phase 10 test suite

---

## 🎯 Batch Objectives

Deliver a fully working Fleet Sync Window with:
1. Gate enable/disable with group-membership mutual exclusion
2. Scheduled window trigger using `TimeProvider` (1s poll in tests, 60s in production)
3. Auto-deploy scan on gate enable
4. Per-segment throttled dispatch (`SegmentDispatchQueue`)
5. Window-end behaviour (`stopAtWindowEnd` flag)
6. Operator UI fleet-sync panel
7. Full test infrastructure for time-based tests
8. 30+ integration tests covering all scenarios

---

## ✅ Tasks

### Task 1: FleetSyncMode Gate State & Service (SYN-P10-001)

**Design Reference:** `phase10_design.md` §2, §2.1–§2.5, §11.2; `phase10_test_design.md` §2.5, §4.3  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-001`

**Files to create/modify:**
- `src\SyncSystem.Master\Services\FleetSyncModeService.cs` (NEW)
- `src\SyncSystem.Contracts\Contracts.cs` — add `FleetSyncMode` + `FleetSyncOffAt` to `AgentSlice`; add `SiteConfigFleetSync` record; extend `SiteConfigOperational`
- `src\SyncSystem.Master\Services\SnapshotWriter.cs` — schema v5, `fleetSyncMode` field, migration
- `src\SyncSystem.Master\Endpoints\FleetSyncEndpoints.cs` (NEW) — `GET /api/fleet-sync-mode`, `GET /api/fleet-sync-mode/preview`
- `src\SyncSystem.Master\Program.cs` — register `IFleetSyncModeService`

**Key types to implement:**
```csharp
public enum FleetSyncEnableSource { None, Scheduled, Operator }

public sealed class FleetSyncModeState
{
    public bool Enabled { get; private set; }
    public DateTimeOffset? EnabledAt { get; private set; }
    public DateTimeOffset? ScheduledOffAt { get; private set; }
    public FleetSyncEnableSource Source { get; private set; }
    public void SetEnabled(bool enabled, DateTimeOffset? scheduledOff, FleetSyncEnableSource source);
}

public interface IFleetSyncModeService
{
    FleetSyncModeState Current { get; }
    event EventHandler? Changed;
    Task<TryEnableResult> TryEnableAsync(DateTimeOffset? scheduledOffAt, FleetSyncEnableSource source, CancellationToken ct);
    Task DisableAsync(CancellationToken ct);
}

public enum TryEnableResult { Enabled, AlreadyEnabled, Blocked }
```

**`SiteConfigOperational` extension** (add to existing record in Contracts.cs):
```csharp
public SiteConfigFleetSync FleetSync { get; init; } = new();
```

**New `SiteConfigFleetSync` record:**
```csharp
public sealed record SiteConfigFleetSync
{
    public int MaxConcurrentPerSegment { get; init; } = 5;
    public bool WarmRelaysBeforeDispatch { get; init; } = true;
    public bool StopAtWindowEnd { get; init; } = false;
    public int PollIntervalSeconds { get; init; } = 60;  // 1 in tests
}
```

**`AgentSlice` additions:**
```csharp
public bool FleetSyncMode { get; init; } = false;
public DateTimeOffset? FleetSyncOffAt { get; init; }
```

**Snapshot schema v5:** Add `fleetSyncMode` object to `MasterSnapshot`; migration: missing field → `{ enabled: false, source: "None" }`. See `phase10_design.md` §2.5 for JSON layout.

**`GET /api/fleet-sync-mode`** returns: `enabled`, `enabledAt`, `scheduledOffAt`, `source`, `configuredWindow`, `agentsWithGroup`, `pendingFleetIntents`, `executingFleetIntents`, `completedFleetIntents`.

**`GET /api/fleet-sync-mode/preview`** dry-run: same scan logic as dispatcher but no intent creation. Returns `wouldEnable`, `blockingGroups`, `wouldDispatchIntents`, `perSegment[]`.

**`AgentSlice.FleetSyncMode`** is set by `ISiteConfigStore.ComputeSlice` using current `IFleetSyncModeService.Current.Enabled`.

**SignalR:** Register `SetFleetSyncMode` handler on agent (informational log). `IFleetSyncModeService.Changed` triggers `Clients.All.SendAsync("SetFleetSyncMode", ...)` from `SyncHub` or a separate broadcaster.

**Agent Program.cs:** Register `SetFleetSyncMode` handler in `HubProxy` or `SyncAgentWorker`.

---

### Task 2: POST /api/fleet-sync-mode Toggle Endpoint (SYN-P10-002)

**Design Reference:** `phase10_design.md` §4, §7.1, §7.3; `phase10_test_design.md` §4.3, §6.5  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-002`

**File:** `src\SyncSystem.Master\Endpoints\FleetSyncEndpoints.cs` (extend Task 1 file)

**`POST /api/fleet-sync-mode`**:
- Body: `{ "enabled": true/false }`
- `enabled: true` → calls `TryEnableAsync`; on `Blocked` → 409 with `{ error: "...", activeGroups: [...], agents: [...] }`; on `Enabled`/`AlreadyEnabled` → 200 with state
- `enabled: false` → calls `DisableAsync`; always 200
- Idempotent: no extra side effects if already in desired state

**409 body shape** (Direction 1 — enable refused):
```json
{ "error": "ActiveGroupsPresent", "activeGroups": ["session-A"], "agents": ["SIM-01"] }
```
(Test asserts on `activeGroups` and `agents` presence, NOT on the literal `error` string value — per test design §2.3 note.)

---

### Task 3: Scheduled Window Trigger (SYN-P10-003)

**Design Reference:** `phase10_design.md` §3, §12.1; `phase10_test_design.md` §2.1, §3.1, §3.3  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-003`

**File:** `src\SyncSystem.Master\Services\FleetSyncScheduler.cs` (NEW)

**Key logic:**
- `BackgroundService` using `PeriodicTimer`
- Interval from `SiteConfigOperational.FleetSync.PollIntervalSeconds` (default 60, set to 1 in test topologies)
- `ReconcileOnceAsync()` called at startup (catch-up) then on every tick
- Uses `_time.GetUtcNow()` for all current-time queries — no `DateTimeOffset.UtcNow` calls
- `IsWithinWindow(DateTimeOffset now, TimeOnly start, TimeOnly end)` per `phase10_design.md` §3.4
- Auto-disable only when `state.Source == FleetSyncEnableSource.Scheduled`
- On `TryEnable` blocked → log `OperatorMessage.Warning`; no retry within same tick
- Hot-reload: reads from `ISiteConfigStore.Current.Operational.FleetSyncWindow` on each tick

**Topology builder extensions** (add to `TestClusterTopology.cs` and `TestClusterTopologyBuilder.cs`):
- `TestClusterTopology`: add `FleetSyncWindow`, `MaxConcurrentPerSegment`, `WarmRelaysBeforeDispatch`, `StopAtWindowEnd` fields
- Builder extension methods: `.WithFleetSyncWindow(string)`, `.WithMaxConcurrentPerSegment(int)`, `.WithWarmRelaysBeforeDispatch(bool)`, `.WithStopAtWindowEnd(bool)`
- These must feed into the generated site-config JSON (via `TestCluster.StartAsync` where master env vars / site config is written)
- `FleetSyncConfigurations` static class in framework (see §5.3 of test design):
  ```csharp
  public static class FleetSyncConfigurations
  {
      public static TestClusterTopology WithStandardTestWindow(this TestClusterTopology b) =>
          b.WithFleetSyncWindow("02:00-06:00").WithMaxConcurrentPerSegment(2);
      public static TestClusterTopology WithOperatorOnlyFleetSync(this TestClusterTopology b) =>
          b.WithFleetSyncWindow("");
  }
  ```
- Test topology must also set `PollIntervalSeconds = 1` when a window is configured

**Register** `FleetSyncScheduler` as `AddHostedService` in `Program.cs`.

---

### Task 4: TimeProvider Injection + TestTimeProvider (SYN-P10-004)

**Design Reference:** `phase10_design.md` §12.1; `phase10_test_design.md` §2.4, §4.1, §4.2  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-004`

**`TestTimeProvider`** (used by master AND agent in tests):
```csharp
public sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _baseTime = DateTimeOffset.UtcNow;
    private DateTimeOffset _baseSetAt = DateTimeOffset.UtcNow;
    private TimeDriftMode _drift = TimeDriftMode.Advancing;

    public override DateTimeOffset GetUtcNow() => _drift switch
    {
        TimeDriftMode.Frozen    => _baseTime,
        TimeDriftMode.Advancing => _baseTime + (DateTimeOffset.UtcNow - _baseSetAt),
        _ => DateTimeOffset.UtcNow
    };

    public void Set(DateTimeOffset time, TimeDriftMode drift)
    {
        _baseTime = time; _baseSetAt = DateTimeOffset.UtcNow; _drift = drift;
    }
    
    public TimeDriftMode Drift => _drift;
    public DateTimeOffset SetAt => _baseSetAt;
}

public enum TimeDriftMode { Frozen, Advancing }
```

**Register in DI** (both master and agent `Program.cs`):
```csharp
#if TESTING_ENABLED
if (testingEnabled)
    builder.Services.AddSingleton<TestTimeProvider>();
    builder.Services.AddSingleton<TimeProvider>(sp => sp.GetRequiredService<TestTimeProvider>());
else
#endif
    builder.Services.AddSingleton(TimeProvider.System);
```

**Time control endpoints** (both master and agent `TestEndpoints.cs`, compile-gated):
```
POST /api/test/time/set   → body: { "time": "2026-12-25T02:00:00Z", "drift": "Frozen"|"Advancing" }
                           → 200: { "appliedAt": "...", "drift": "..." }
GET  /api/test/time        → 200: { "currentTime": "...", "drift": "...", "setAt": "...", "realElapsedSinceSet": 10.1 }
```

**FakeApp** also needs `TestTimeProvider` and the same endpoints (the framework calls `SetTimeAsync` on all processes).

**`TestCluster` extensions** (add to `TestCluster.cs`):
```csharp
public async Task SetTimeAsync(DateTimeOffset time, TimeDriftMode drift = TimeDriftMode.Advancing, CancellationToken ct = default);
public async Task<DateTimeOffset> GetTimeAsync(CancellationToken ct = default);
public async Task AdvanceTimeAsync(TimeSpan delta, CancellationToken ct = default);
```

`SetTimeAsync` calls `POST /api/test/time/set` on master first, then each agent, then each fake-app.

**Master `RestartAsync` hook**: after process restart, the last-set time is re-applied with `Advancing` drift (accounting for real elapsed during restart). Store the last-set time and drift in the `MasterProcess` or `TestCluster` object. After `RestartAsync` succeeds, call `SetTimeAsync(lastTime + realElapsedDuringRestart, Advancing)`.

**`GetTestStateAsync` update**: The existing `GET /api/test/state/master` response (or a new field on `MasterStateDump`) should include `CurrentTime: DateTimeOffset`. Already uses `TimeProvider` — just include `now` in the dump if not already.

---

### Task 5: Auto-Deploy on Gate Enable (SYN-P10-005)

**Design Reference:** `phase10_design.md` §5.1–§5.4, §12.2–§12.3  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-005`

**File:** `src\SyncSystem.Master\Services\FleetSyncDispatcher.cs` (NEW)

**Interface:**
```csharp
public interface IFleetSyncDispatcher
{
    Task DispatchAsync(CancellationToken ct);
    FleetSyncSummary GetSummary();
}
```

**Algorithm** (see `phase10_design.md` §5.1 pseudocode):
1. Enumerate all bundles from `IBundleRegistry`
2. Filter by `DefaultScope.Type in ("Fleet", "Capability")`
3. For each bundle: get `LatestPublishedVersion` from `IPublishedVersionStore`
4. Resolve target agents via `IIdentityResolver`
5. For each (bundle, agent): skip if already Active at latest version
6. Skip if existing `Pending` or `Executing` intent for same (bundle, version, agent)
7. Create intent with `IntentPriority.Background`
8. Pass to `SegmentDispatchQueue.EnqueueAsync`

**Fleet scope resolution** — agents where `isMaster == false` and `isRelay == false`.  
**Capability scope resolution** — agents whose `capabilities[]` contains the scope filter string.

**Fire dispatcher** on `TryEnableAsync` success: `_ = Task.Run(() => _dispatcher.DispatchAsync(ct))`.

**Preview** (GET /api/fleet-sync-mode/preview): same logic but no `CreateAsync` calls — count only.

**`FleetSyncSummary`** record: `int Pending`, `int Executing`, `int Complete`, `int Failed`, tracks intents created in current window (tagged by EnabledAt or a window token).

---

### Task 6: Throttled Cross-Segment Dispatch (SYN-P10-006)

**Design Reference:** `phase10_design.md` §6.1–§6.4  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-006`

**File:** `src\SyncSystem.Master\Services\SegmentDispatchQueue.cs` (NEW)

**Key design** (see `phase10_design.md` §6.1 code sketch):
- `Dictionary<string, SemaphoreSlim> _perSegment` keyed by segment ID
- `Channel<IntentRequest> _channel` — unbounded
- `RunAsync(CancellationToken ct)` consumer: reads intents, acquires per-segment semaphore, calls `_intentDispatcher.DispatchAsync`, awaits intent completion, releases semaphore in `finally`
- Check `IFleetSyncModeService.Current.Enabled` before acquiring semaphore — stop dequeuing when disabled (in-flight held until completion)
- `WaitForIntentCompletionAsync`: subscribe to `IIntentRepository` events or poll until terminal state (`Complete`, `Failed`, `Cancelled`)

**Relay pre-warming** (when `warmRelaysBeforeDispatch: true`):
- Before enqueuing per-agent Stage intents, group by `(bundleId, version, segmentId)`
- For non-master segments with online relay: dispatch `CacheWarm` intent first
- See `phase10_design.md` §6.2

---

### Task 7: Mutual Exclusion With Sessions (SYN-P10-007)

**Design Reference:** `phase10_design.md` §7.1–§7.4; `phase10_test_design.md` §2.3, §6.5, §7.4  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-007`

**File:** `src\SyncSystem.Master\Services\MembershipService.cs` (MODIFY)

Add guard at top of `SetMembershipAsync`:
```csharp
if (request.GroupId is not null && _fleetSyncMode.Current.Enabled)
{
    // 409 with scheduledOffAt
    throw new ConflictException("FleetSyncMode is active; group memberships disabled",
        new { scheduledOffAt = _fleetSyncMode.Current.ScheduledOffAt });
}
```

**409 body for Direction 2** (membership refused while mode on):
```json
{ "error": "FleetSyncModeActive", "scheduledOffAt": "2026-12-25T05:00:00Z" }
```

**`IFleetSyncModeService.TryEnableAsync`** already checks `GetAgentsWithGroup()` — wire this in `FleetSyncModeService`.

Also check how `SetMembershipAsync(string agentId, string? groupId)` overload needs to be added to `TestMasterClient` (currently the overload requires non-null groupId).

**`TestMasterClient.SetMembershipAsync(string agentId, string? groupId)`** — add null-safe overload (groupId: null = clear membership; 200 always):
```csharp
public Task<HttpResponseMessage> SetMembershipAsync(string agentId, string? groupId, CancellationToken ct = default)
    => SetMembershipAsync(new SetMembershipRequest(agentId, null, groupId), ct);
```
(Replace existing overload that required non-null, or make the parameter nullable.)

---

### Task 8: Window-End Behaviour (SYN-P10-008)

**Design Reference:** `phase10_design.md` §7.4–§8; `phase10_test_design.md` §6.4, §7.6  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-008`

**`FleetSyncModeService.DisableAsync`** sequence:
1. Set `Enabled = false, Source = None`
2. Mark snapshot dirty
3. Broadcast `SetFleetSyncMode(false)` SignalR to all agents
4. Fire `Changed` event
5. Enqueue `OperatorMessage.Info` with counts (completed/in-flight/Pending)
6. If `SiteConfigOperational.FleetSync.StopAtWindowEnd == true`: cancel all Pending fleet-sync intents from current window

**`SegmentDispatchQueue.RunAsync`**: check mode before acquiring semaphore; stop dequeuing when disabled.

**`stopAtWindowEnd` cancel logic**: query `IIntentRepository` for fleet-sync intents with `State == "Pending"` created after `EnabledAt`; call `CancelAsync` on each.

---

### Task 9: Operator UI Fleet Sync Panel (SYN-P10-009)

**Design Reference:** `phase10_design.md` §15  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-009`

**File:** `src\SyncSystem.Master\wwwroot\index.html` (or equivalent UI file)

**UI additions** (minimal — no automated integration tests for UI, just ensure no JS errors):
- "Fleet Sync Active" banner at top of fleet page when `enabled: true`; shows source and `scheduledOffAt`
- "Fleet Sync Progress" pane with per-segment `Pending/Executing/Complete/Failed` columns
- Window schedule display: configured window string + countdown when active
- 5-second polling (same as existing fleet table)
- Banner absent when `enabled: false`

---

### Task 10: Test Framework Phase 10 Additions (SYN-P10-010)

**Design Reference:** `phase10_test_design.md` §4.1–§4.6, §5.3  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-010`

**Files to create/modify:**

**`test\SyncSystem.Tests.Integration\Framework\FleetSyncDtos.cs`** (NEW):
```csharp
public sealed record FleetSyncState(
    string Mode, string Source, CurrentWindow? CurrentWindow, string? ConfiguredWindow,
    int AgentsWithGroup, FleetSyncIntentCounts IntentCounts,
    IReadOnlyDictionary<string, int> InFlightBySegment, DateTimeOffset? LastTickAt);

public sealed record CurrentWindow(DateTimeOffset StartedAt, DateTimeOffset EndsAt, double SecondsRemaining);

public sealed record FleetSyncIntentCounts(int Pending, int Executing, int Complete, int Failed);

public sealed record SetFleetSyncModeResult(
    int StatusCode, string? ErrorCode,
    IReadOnlyList<string>? ActiveGroups, IReadOnlyList<string>? Agents);

public sealed record FleetSyncPreview(
    bool WouldEnable, IReadOnlyList<string> BlockingGroups,
    int WouldDispatchIntents, IReadOnlyList<FleetSyncPreviewSegment> PerSegment);

public sealed record FleetSyncPreviewSegment(string SegmentId, int IntentCount, int BundleCount);
```

**`test\SyncSystem.Tests.Integration\Framework\TimeDriftMode.cs`** (NEW):
```csharp
public enum TimeDriftMode { Frozen, Advancing }
```

**`test\SyncSystem.Tests.Integration\Framework\FleetSyncConfigurations.cs`** (NEW):
```csharp
public static class FleetSyncConfigurations
{
    public static TestClusterTopology WithStandardTestWindow(this TestClusterTopology b) =>
        b.WithFleetSyncWindow("02:00-06:00").WithMaxConcurrentPerSegment(2);
    public static TestClusterTopology WithWindow(this TestClusterTopology b, string window, int maxConcurrentPerSegment = 2) =>
        b.WithFleetSyncWindow(window).WithMaxConcurrentPerSegment(maxConcurrentPerSegment);
    public static TestClusterTopology WithOperatorOnlyFleetSync(this TestClusterTopology b) =>
        b.WithFleetSyncWindow("");
}
```

**`TestMasterClient.cs` additions:**
```csharp
public Task<FleetSyncState> GetFleetSyncStateAsync(CancellationToken ct = default);
// SetFleetSyncModeAsync does NOT throw on 409; returns structured result
public Task<SetFleetSyncModeResult> SetFleetSyncModeAsync(bool enabled, CancellationToken ct = default);
public Task<FleetSyncPreview> GetFleetSyncPreviewAsync(CancellationToken ct = default);
public Task SetTestKnobAsync(string key, string value, CancellationToken ct = default);  // for Cache.NasReadDelayMs etc.
```

**`TestCluster.cs` additions:**
```csharp
public async Task SetTimeAsync(DateTimeOffset time, TimeDriftMode drift = TimeDriftMode.Advancing, CancellationToken ct = default);
public async Task<DateTimeOffset> GetTimeAsync(CancellationToken ct = default);
public async Task AdvanceTimeAsync(TimeSpan delta, CancellationToken ct = default);
```

**`TestClusterTopology.cs` additions:**
```csharp
public string FleetSyncWindow { get; init; } = "";
public int MaxConcurrentPerSegment { get; init; } = 5;
public bool WarmRelaysBeforeDispatch { get; init; } = true;
public bool StopAtWindowEnd { get; init; } = false;
```

**Builder extensions** (add to `TestClusterTopologyBuilder.cs` or a new file):
```csharp
public static TestClusterTopology WithFleetSyncWindow(this TestClusterTopology t, string w) =>
    t with { FleetSyncWindow = w };
public static TestClusterTopology WithMaxConcurrentPerSegment(this TestClusterTopology t, int n) =>
    t with { MaxConcurrentPerSegment = n };
public static TestClusterTopology WithWarmRelaysBeforeDispatch(this TestClusterTopology t, bool v) =>
    t with { WarmRelaysBeforeDispatch = v };
public static TestClusterTopology WithStopAtWindowEnd(this TestClusterTopology t, bool v) =>
    t with { StopAtWindowEnd = v };
public static TestClusterTopology WithInitialGroupMembership(this TestClusterTopology t, string agentId, string groupId) =>
    t with { InitialGroupMemberships = new Dictionary<string, string>(t.InitialGroupMemberships) { [agentId] = groupId } };
```

**`TestCluster.StartAsync` / site-config generation**: When `FleetSyncWindow` is non-empty on topology, write `fleetSyncWindow` and `fleetSync` config section to the master's site-config JSON. Also set `PollIntervalSeconds = 1` when a window is configured.

**`GET /api/test/state/fleet-sync` endpoint** on master (compile-gated):
Returns `FleetSyncState` JSON exactly matching `phase10_test_design.md` §2.5.

**`SetTestKnobAsync`**: posts to `/api/test/knob` with key/value. Wire a compile-gated knob endpoint on master that can set `Cache.NasReadDelayMs` (used in throttling tests). Alternatively, this can be wired as master config override.

**Failure capture**: On test failure while fleet sync is enabled, save `fleet-sync-state.json` to `{TestRoot}/_artifacts/{testName}-{ts}/`. Hook into `TestCluster.DisposeAsync`.

**Diagnostic bundle update**: Add `fleetSync` section to the existing diagnostic bundle endpoint per `phase10_test_design.md` §4.4.

**`TwoSegments(int n1, int n2)` builder** — the test design references `TwoSegments(2, 2)` with integer params. Add overload if not present:
```csharp
public static TestClusterTopology TwoSegments(int n1, int n2) =>
    TwoSegmentsWithRelays(n1, n2);  // delegate to existing
```

**`WorkAgents` property** — already exists on `TestCluster`; confirm it excludes relays.

---

### Task 11: Phase 10 Integration Tests (SYN-P10-011)

**Design Reference:** `phase10_test_design.md` §6–§7; `phase10_design.md` §13  
**Task Definition:** `TASK-DETAIL.md#SYN-P10-011`

**Files to create:**
- `test\SyncSystem.Tests.Integration\Phase10\Phase10CollectionDef.cs` (NEW)
- `test\SyncSystem.Tests.Integration\Phase10\Phase10IntegrationTests.cs` (NEW)

**Collection definition:**
```csharp
[CollectionDefinition("Phase10")]
public sealed class Phase10CollectionDef : ICollectionFixture<Phase10Startup> { }

public sealed class Phase10Startup : IDisposable
{
    public Phase10Startup() { StrayProcessKiller.KillAllDotnet(); TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24)); }
    public void Dispose() { }
}
```

Every test:
- `[Collection("Phase10")]`, `[Trait("Phase", "10")]`, creates own `TestCluster`, disposes in `IAsyncDisposable`
- Uses `await using var cluster = await TestCluster.StartAsync(topo, _output)`

**Required test methods** (see `TASK-DETAIL.md#SYN-P10-011` for the complete list; all ~30 listed there):

Time control smoke (§6.1, §7.1):
- `TimeControl_SetAdvancing_AllProcessesAgree`
- `TimeControl_SetFrozen_TimeDoesNotAdvance`
- `TimeControl_AdvanceTime_AllProcessesAdvance`

Window entry auto-deploy (§6.2, §7.2):
- `FleetSync_WindowEntry_AutoDeploysFleetBundles`
- `FleetSync_WindowEntry_MultipleFleetBundles`
- `FleetSync_WindowEntry_BundleAlreadyActive_NoNewIntent`
- `FleetSync_WindowEntry_NewerVersionPublished_IntentTargetsV2`

Per-segment concurrency throttling (§6.3, §7.3):
- `FleetSync_MaxConcurrentPerSegment_LimitsParallelDispatch`
- `FleetSync_PerSegment_Independence`
- `FleetSync_SerialDispatch_MaxConcurrent1`

Mutual exclusion — strict gate (§6.5, §7.4):
- `FleetSync_EnableRefused_WhenAgentsHaveGroupMembership`
- `FleetSync_MembershipRefused_WhileModeActive`
- `FleetSync_ScheduledEnableBlocked_WhenGroupsActive`
- `FleetSync_DisableAlwaysSucceeds_InFlightContinue`

Window expiry (§6.4, §7.6):
- `FleetSync_WindowExpires_PendingIntentsRemain_NoNewDispatches`
- `FleetSync_StopAtWindowEnd_CancelsPendingAtClose`
- `FleetSync_InFlightIntents_ContinueAfterWindowClose`

Master restart (§6.6, §7.5):
- `FleetSync_MasterRestartInWindow_SchedulerResumes`
- `FleetSync_MasterRestartOutsideWindow_NoFalseDispatches`
- `FleetSync_MasterRestartAtWindowBoundary`

Operator toggle / edge cases (§6.7):
- `FleetSync_OperatorToggle_EnablesOutsideWindow`
- `FleetSync_OperatorEnabledMode_PersistsAcrossScheduledWindowEnd`
- `FleetSync_CrossMidnightWindow`
- `FleetSync_NoWindowConfigured_OperatorOnly_Works`
- `FleetSync_StartupCatchUp_EnablesIfInsideWindow`
- `FleetSync_StartupCatchUp_DisablesIfOutsideWindow`
- `FleetSync_SiteConfigReload_NewWindowHonoured`
- `FleetSync_RelayPreWarm_CacheWarmIntentsCreated`

Fleet sync preview (§6.8, §7.7):
- `FleetSyncPreview_ReturnsPlannedWorkWithoutMutatingState`
- `FleetSyncPreview_WithBlockingGroups_ReportsBlockingAndStillShowsCounts`
- `FleetSync_IdempotentDispatch_NoDuplicateIntents`
- `FleetSync_CapabilityScoped_OnlyMatchingAgentsTargeted`

**Assertion patterns** from `phase10_test_design.md §7` contain exact code samples — use them directly. For window expiry / concurrency tests, inject `Cache.NasReadDelayMs` via `SetTestKnobAsync("Cache.NasReadDelayMs", "500")` (or master config override if knob endpoint not implemented, use `WithMasterConfig(d => d["Cache__NasReadDelayMs"] = "500")`).

**Timeout guidance:**
- Time control smoke tests: 30 s
- Window entry / deploy tests: 60 s  
- Concurrency tests: 120 s
- Master restart tests: 60 s
- Window expiry tests: 60 s

---

## 🧪 Testing Requirements

- All `[Fact]` methods carry `[Trait("Phase", "10")]`
- `dotnet test --filter "Phase=10"` selects only Phase 10 tests
- Phase 1–9 regression must remain green
- Phase 10 minimum: 30+ test methods
- Each test creates and disposes its own `TestCluster`
- Do NOT use `[CollectionFixture]` with a shared cluster — time manipulation requires isolation

---

## ⚠️ Important Implementation Notes

1. **TimeProvider is already registered** as `TimeProvider.System` in both master and agent. Change to conditional registration:
   ```csharp
   // Master Program.cs — REPLACE existing line:
   builder.Services.AddSingleton(TimeProvider.System);
   // WITH:
   #if TESTING_ENABLED
   if (testingEnabled)
   {
       var testTime = new TestTimeProvider();
       builder.Services.AddSingleton(testTime);
       builder.Services.AddSingleton<TimeProvider>(testTime);
   }
   else
   #endif
       builder.Services.AddSingleton(TimeProvider.System);
   ```

2. **`FleetSyncScheduler` uses TimeProvider** — calls `_time.GetLocalNow()` (or `GetUtcNow()`) for window boundary checks. Do NOT call `DateTimeOffset.UtcNow` directly in scheduler.

3. **`SiteConfigOperational.FleetSyncWindow`** already exists (`""` by default). Add `SiteConfigFleetSync FleetSync { get; init; } = new();` to extend it.

4. **Snapshot migration**: `SnapshotWriter.SchemaVersion` is currently `4`. Bump to `5`. Add `FleetSyncModeSnapshot` POCO; on reading schema < 5, default to disabled.

5. **`IFleetState.GetAgentsWithGroup()`**: Check if this method exists on `IFleetState`. If it doesn't, look for an equivalent (e.g., `GetFleetSnapshot()` then filter). Implement if missing.

6. **Test topology site-config generation**: Look at how `TestCluster.StartAsync` generates the site-config.json for the master (likely in `TestCluster.cs` or `MasterProcess.cs`). Add the `fleetSyncWindow` and `fleetSync` section when `topology.FleetSyncWindow` is non-empty.

7. **`WithInitialGroupMembership`** topology builder method — check if it exists in `TestClusterTopologyBuilder.cs`. If not, add it.

8. **`Cache.NasReadDelayMs` knob**: For concurrency throttling tests, we need to slow down cache fills. Easiest approach: add a compile-gated master knob endpoint `POST /api/test/knob` with body `{key, value}` that sets an in-memory delay value; `ICacheCoordinator` or `NasBundleSource` reads it. Alternatively, set via `WithMasterConfig` topology override.

9. **Worker agents vs relays in `WorkAgents`**: The test design references `cluster.WorkAgents` — verify this property excludes relay agents and returns only standard work agents.

10. **`GetSegmentForAgent` helper** used in §7.3 test: add as a local test helper that looks up the agent's segment from the topology.

---

## 📊 Report Requirements

Write `d:\Work\Syncer\.dev\syncer\reports\BATCH-14-REPORT.md` with:

1. **Test Results**: `dotnet test --filter "Phase=10"` output (total tests, pass/fail)
2. **Regression**: `dotnet test --filter "Phase=4|Phase=5|Phase=6|Phase=7|Phase=8|Phase=9"` output
3. **Architecture Decisions**: Any deviations from design doc, with rationale
4. **Known Issues**: Any P2/P3 deferred items
5. **Files Changed**: List of all new/modified files
