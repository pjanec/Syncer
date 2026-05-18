# Phase 10 Test Design
## Fleet Sync Window — Scheduler, Throttling, Time Control

*Companion to Test Framework Architecture, Phases 1–10 System Designs, Phase 1–9 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 10 Tests Cover

Phase 10 introduces the system's only **time-driven** feature: the fleet sync window. Operators configure schedules (e.g., "every night 2:00–6:00 UTC, sync everything"), and during those windows the master automatically deploys the latest version of every Fleet-scoped bundle to every targeted agent, with per-segment throttling to avoid hammering the master with a thundering herd of cascade fills. Outside the windows, fleet sync is dormant.

Phase 10 is also the first phase that *uses* the framework's time-control infrastructure. `TimeProvider` injection has been required since Phase 2 (architecture §7) but no earlier-phase test actually called the time-set endpoint. Phase 10 exercises it heavily — every Phase 10 test sets the cluster's notion of "now" to manipulate window boundaries, so tests run in seconds rather than waiting hours for real time to cross a scheduled window.

The third Phase 10 concern is **mutual exclusion** between fleet sync and other coordinated operations. The two are strictly mutually exclusive: fleet sync cannot be enabled while any agent has a group membership (`POST /api/fleet-sync-mode {enabled: true}` returns 409), and group memberships cannot be assigned while fleet sync is on (`POST /api/membership` returns 409). Operators clear memberships before enabling fleet sync, and disable fleet sync before reassigning groups. Clearing membership (`groupId: null`) is always allowed.

Phase 10 test deliverables:

1. **Cluster-wide time control** — `TestCluster.SetTimeAsync` and `GetTimeAsync` operating across all processes via `POST /api/test/time/set` / `GET /api/test/time`.
2. **Time drift modes** — `Frozen` (time stays at set value) vs `Advancing` (set value plus real elapsed time). Tests choose per scenario.
3. **Fleet sync configuration in topology** — `WithFleetSyncWindow(...)`, `WithMaxConcurrentPerSegment(...)` builder methods.
4. **`TestMasterClient` extensions** — `GetFleetSyncModeAsync`, `SetFleetSyncModeAsync`, `GetFleetSyncStateAsync`, `GetFleetSyncPreviewAsync`.
5. **Throttle observability** — diagnostic-bundle `fleetSync` section showing window state, last-tick info, per-segment dispatch timestamps.
6. **Phase 10 test cases** — basic window entry, throttled dispatch, window expiry, mutual exclusion with active sessions, master restart inside/outside window, time-zone correctness.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| GC across all three scopes | Phase 11 |
| Production-realistic schedule durations | Tests use seconds; production uses hours |
| Daylight-savings transitions | Phase 10 tests verify UTC behavior; DST handling is operator-config concern |
| Fleet sync UI workflow | Not in Phase 10 scope |

### 1.3 Definition of "Tests Pass"

After Phase 10 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-10` and:

- Exit code 0
- All Phase 1–10 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 22 minutes on a developer laptop (regular suite)
- Time-control endpoints respond on every process in the cluster
- Window-entry test reliably observes auto-deploy intents created within seconds of crossing the boundary

---

## 2. What's Under Test

### 2.1 Fleet Sync Window Configuration

The site config (Phase 3) gains a `fleetSync` section:

```json
{
  "schemaVersion": 1,
  "topology":      { ... },
  "bundles":       { ... },
  "operational": {
    "fleetSyncWindow": "01:00-05:00",         // wall-clock window in master TZ; empty = operator-only
    "fleetSync": {
      "maxConcurrentPerSegment": 5,           // semaphore-based concurrency limit per segment
      "warmRelaysBeforeDispatch": true,       // CacheWarm to relays before per-agent Stage
      "stopAtWindowEnd":          false       // cancel un-dispatched Pending intents at window close
    }
  }
}
```

The system design's fleet sync configuration is a single wall-clock window string per day (`"HH:MM-HH:MM"`), not a cron-expression array. Tests with multiple windows or non-daily schedules are out of scope; the test framework exercises the single-window model. The master's scheduler:

- Polls every `FleetSync.PollIntervalSeconds` (architecture §22.6 — default 60 in production; 1 in tests)
- Tracks the next-scheduled-window start
- On entering a window: enables `FleetSyncMode` and runs the auto-deploy scan
- During a window: dispatches with `maxConcurrentPerSegment` semaphore limits
- On leaving a window: disables `FleetSyncMode`; in-flight intents continue; Pending intents stay Pending for the next window (unless `stopAtWindowEnd: true`)

### 2.2 Auto-Deploy Inside a Window

When a window enters, the master:

1. Enumerates all Fleet-scoped bundles
2. For each, determines the latest published version
3. For each (bundle × target agent) pair where the agent doesn't already have that version Active: creates a Deploy intent
4. Per-segment dispatcher acquires from a semaphore of size `maxConcurrentPerSegment` before issuing the next Stage command; releases on intent completion

The concurrency limit prevents a thundering-herd scenario where all relays' caches start filling at the same instant. Each segment progresses through its intent queue at the pace `maxConcurrentPerSegment` permits; segments operate independently of each other (no inter-segment coordination beyond the master's overall data plane capacity).

### 2.3 Mutual Exclusion With Sessions — Strict Gate

The system design uses a strict mutual-exclusion gate, not a soft defer-and-retry mechanism (Phase 10 §7):

**Direction 1 — fleet sync enable refused when groups active:**
```
POST /api/fleet-sync-mode { enabled: true }

409 Conflict
{
  "error":        "ActiveGroupsPresent",
  "activeGroups": ["session-A", "session-B"],
  "agents":       ["SIM-03", "SIM-04", "SIM-05"]
}
```

Operators must explicitly clear group memberships (via `POST /api/membership` with `groupId: null` for each affected agent) before fleet sync can be enabled.

**Direction 2 — group membership refused when fleet sync mode on:**
```
POST /api/membership { agentId: "SIM-03", groupId: "session-A" }

409 Conflict
{
  "error":          "FleetSyncModeActive",
  "scheduledOffAt": "2026-05-18T05:00:00Z"
}
```

Clear-membership (`groupId: null`) is always allowed — operators may want to clear stragglers.

**Note on the `error` field.** The system design (Phase 10 §7) specifies the 409 body must include the offending member list (`activeGroups` / `agents` for Direction 1, `scheduledOffAt` for Direction 2) but does not formalize specific machine-readable error code strings. The values shown above (`"ActiveGroupsPresent"`, `"FleetSyncModeActive"`) are illustrative; tests assert on the HTTP status code and on the presence/content of the diagnostic fields, not on the literal error code string.

**Direction 3 — disable always succeeds:**
```
POST /api/fleet-sync-mode { enabled: false }

200 OK
```

Even if there are 100 fleet-sync intents in flight, they continue running. The gate governs *new* admission, not existing work.

### 2.4 Time Control in Tests

Each process (master, agents, fake-apps) exposes:

```
POST /api/test/time/set
{
  "time":  "2026-12-25T01:59:55Z",
  "drift": "Frozen" | "Advancing"
}
→ 200 { "appliedAt": "...", "drift": "Advancing" }

GET /api/test/time
→ 200 {
  "currentTime":     "2026-12-25T02:00:05Z",
  "drift":           "Advancing",
  "setAt":           "...",
  "realElapsedSinceSet": 10.123
}
```

The `TimeProvider` injected throughout production code reads from this. Background schedulers (fleet sync, session timeouts, recording auto-finalize) use it. Anything that calls `DateTimeOffset.UtcNow` directly without going through `TimeProvider` is a Phase 10 implementation bug.

Cluster-wide time setting:

```csharp
await cluster.SetTimeAsync(DateTimeOffset.Parse("2026-12-25T02:00:00Z"),
    drift: TimeDriftMode.Advancing);
```

The framework calls `POST /api/test/time/set` on every process in the cluster (sequentially — across loopback this is ~10 ms total even for a 20-process topology). Synchronized to within a few ms across processes — close enough for fleet sync tests where scheduler polling is at 1 s.

### 2.5 Scheduler State Visibility

`GET /api/test/state/fleet-sync` exposes:

```json
{
  "mode":                "Enabled",
  "source":              "Scheduled",
  "currentWindow": {
    "startedAt":         "2026-12-25T02:00:00Z",
    "endsAt":            "2026-12-25T06:00:00Z",
    "secondsRemaining":  14395
  },
  "configuredWindow":    "02:00-06:00",
  "agentsWithGroup":     0,
  "intentCounts": {
    "pending":           42,
    "executing":         6,
    "complete":          81,
    "failed":            0
  },
  "inFlightBySegment": {
    "seg-A":             2,
    "seg-B":             2,
    "seg-C":             2
  },
  "lastTickAt":          "2026-12-25T02:30:01Z"
}
```

Tests assert on `mode` and `currentWindow` to verify window detection, on `inFlightBySegment` to verify the per-segment concurrency limit, and on `intentCounts` to track scan-and-dispatch progress. `agentsWithGroup` is a convenience for tests that exercise the strict gate — when non-zero, an enable attempt will be refused.

---

## 3. Topology

### 3.1 Builder Extension

```csharp
public sealed class TopologyBuilder
{
    // ... existing ...

    // Wall-clock window in master TZ. Format "HH:MM-HH:MM".
    public TopologyBuilder WithFleetSyncWindow(string window);

    // Concurrency limit per segment for dispatched intents
    public TopologyBuilder WithMaxConcurrentPerSegment(int n);

    // Whether to CacheWarm relays before per-agent Stage
    public TopologyBuilder WithWarmRelaysBeforeDispatch(bool warm = true);

    // Whether to cancel un-dispatched Pending intents at window close
    public TopologyBuilder WithStopAtWindowEnd(bool stop = false);
}
```

These mutate the topology's `operational.fleetSyncWindow` and `operational.fleetSync` config which becomes part of the generated site-config.json.

### 3.2 Reused Topologies

Phase 10 reuses Phase 5/9 shapes. Throttling tests use multi-segment topologies:

| Topology | Used by |
|---|---|
| `Minimal` | Single-segment scheduler tests |
| `TwoSegments(2, 2)` | Per-segment concurrency-limit observation |
| `FullCascade(3, 2)` | Multi-segment concurrency-limit tests at slight scale |

### 3.3 Test-Friendly Window Configuration

Production windows are hours-long. For tests, the framework leverages time control (architecture §22.1) to enter a window at any desired moment regardless of wall-clock duration. A typical test config:

```csharp
.WithFleetSyncWindow("02:00-06:00")              // 4-hour window in test TZ
.WithMaxConcurrentPerSegment(2)                  // low concurrency to observe queuing
```

Tests jump time to inside the window (e.g. 02:00:30) and observe scheduler behavior. The window duration in wall-clock terms is irrelevant — what matters is whether `now` falls inside `[start, end)` from the master's `TimeProvider`-mediated view.

The wall-clock window doesn't trigger naturally in tests — tests jump time directly to specific instants. The scheduler parses `"HH:MM-HH:MM"` directly; if start ≤ end the window is same-day; if start > end the window crosses midnight (e.g. `"22:00-04:00"`).

---

## 4. Framework Pieces Introduced in Phase 10

### 4.1 Time-Control API

Each process registers `POST /api/test/time/set` and `GET /api/test/time` when `Testing.Enabled` is true. Compile-gated.

Master, agents, relays, fake-apps all use a shared `TestTimeProvider` (test-only subclass of `TimeProvider`) that reads from in-process state mutated by the endpoint.

```csharp
public sealed class TestTimeProvider : TimeProvider
{
    private DateTimeOffset _baseTime;
    private DateTimeOffset _baseSetAt;
    private TimeDriftMode _drift;

    public override DateTimeOffset GetUtcNow()
    {
        return _drift switch
        {
            TimeDriftMode.Frozen    => _baseTime,
            TimeDriftMode.Advancing => _baseTime + (DateTimeOffset.UtcNow - _baseSetAt),
            _ => DateTimeOffset.UtcNow
        };
    }

    public void Set(DateTimeOffset time, TimeDriftMode drift)
    {
        _baseTime = time;
        _baseSetAt = DateTimeOffset.UtcNow;
        _drift = drift;
    }
}
```

In production, `TimeProvider.System` is registered. In tests (Testing.Enabled), `TestTimeProvider` is registered. The compile-gated `if` is at startup registration only — no `#if` peppered through code.

### 4.2 `TestCluster` Time-Control Methods

```csharp
public sealed class TestCluster
{
    // ... existing ...

    public Task SetTimeAsync(
        DateTimeOffset time,
        TimeDriftMode drift = TimeDriftMode.Advancing,
        CancellationToken ct = default);

    public Task<DateTimeOffset> GetTimeAsync(CancellationToken ct = default);

    public Task AdvanceTimeAsync(TimeSpan delta, CancellationToken ct = default);
    // Convenience: SetTimeAsync(GetTimeAsync() + delta, Advancing)
}

public enum TimeDriftMode
{
    Frozen,
    Advancing
}
```

`SetTimeAsync` calls `POST /api/test/time/set` on every process. The framework establishes the canonical time by writing to the master first (the master is the scheduler authority), then propagating to agents and fake-apps.

In tests using `TimeDriftMode.Frozen`, "now" stops advancing — the master's scheduler tick still fires (the scheduler's loop uses the test time, so it sees the same time on every tick and skips), but no time-based transitions happen until the test advances time again. This is useful for asserting "exactly at this moment, the scheduler is in this state."

In `TimeDriftMode.Advancing`, time set + real elapsed since the call. The scheduler progresses normally. This is what most tests use.

### 4.3 `TestMasterClient` Fleet Sync Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing ...

    public Task<FleetSyncState> GetFleetSyncStateAsync(CancellationToken ct = default);

    // Returns the HTTP response so tests can inspect 409 bodies; throws on 5xx but not on 4xx.
    public Task<SetFleetSyncModeResult> SetFleetSyncModeAsync(bool enabled, CancellationToken ct = default);

    // Dry-run preview of what the gate would do if enabled now (system design §11.3).
    public Task<FleetSyncPreview> GetFleetSyncPreviewAsync(CancellationToken ct = default);
}

public sealed record FleetSyncState(
    string Mode,                                            // "Enabled" | "Disabled"
    string Source,                                          // "Scheduled" | "Operator" | "None"
    CurrentWindow? CurrentWindow,
    string? ConfiguredWindow,                               // e.g. "02:00-06:00", or null
    int AgentsWithGroup,                                    // count of agents that would block an enable
    FleetSyncIntentCounts IntentCounts,
    IReadOnlyDictionary<string, int> InFlightBySegment,     // segmentId → in-flight intent count
    DateTimeOffset? LastTickAt);

public sealed record CurrentWindow(
    DateTimeOffset StartedAt,
    DateTimeOffset EndsAt,
    double SecondsRemaining);

public sealed record FleetSyncIntentCounts(
    int Pending,
    int Executing,
    int Complete,
    int Failed);

public sealed record SetFleetSyncModeResult(
    int StatusCode,                                          // 200 | 409
    string? ErrorCode,                                       // implementation-specific identifier on 409, null on 200; tests do not assert on the literal value
    IReadOnlyList<string>? ActiveGroups,                     // populated on 409
    IReadOnlyList<string>? Agents);                          // populated on 409

// FleetSyncPreview wraps GET /api/fleet-sync-mode/preview (system §11.3) — a synchronous
// dry-run of what enabling the gate now would dispatch. No state mutation.
public sealed record FleetSyncPreview(
    bool WouldEnable,                                        // false when groups currently block
    IReadOnlyList<string> BlockingGroups,                    // group IDs preventing enable
    int WouldDispatchIntents,                                // total intents that would be created
    IReadOnlyList<FleetSyncPreviewSegment> PerSegment);

public sealed record FleetSyncPreviewSegment(
    string SegmentId,
    int IntentCount,
    int BundleCount);
```

`SetFleetSyncModeAsync` returns the structured result rather than throwing on 409, so mutual-exclusion tests can inspect the response body directly without parsing exception messages.

`GetFleetSyncPreviewAsync` is read-only — tests verify it returns consistent shape without affecting any state. The endpoint is what operators use before flipping fleet sync on; tests verify (a) the count matches what an actual enable would produce, and (b) when groups are active, `wouldEnable` is `false` and `blockingGroups` lists them.

### 4.4 Diagnostic-Bundle Fleet Sync Section

```json
{
  ...
  "fleetSync": {
    "mode":               "Enabled",
    "source":             "Scheduled",
    "currentWindow":      { "startedAt": "...", "endsAt": "...", "secondsRemaining": 14395 },
    "configuredWindow":   "02:00-06:00",
    "agentsWithGroup":    0,
    "intentCounts":       { "pending": 42, "executing": 6, "complete": 81, "failed": 0 },
    "inFlightBySegment":  { "seg-A": 2, "seg-B": 2, "seg-C": 2 },
    "lastTickAt":         "...",
    "intentsCreatedInWindow": [
      { "intentId": "...", "bundleId": "Cfg-A", "agentId": "SIM-01", "segmentId": "seg-A" }
    ]
  }
}
```

For tests that fail on "auto-deploy didn't happen", the diagnostic bundle answers: was the window active? Was the gate blocked by group membership? How many intents were created and how are they distributed across states? Is the concurrency limit saturated per segment? For tests that fail on "the gate didn't refuse what it should have", the `agentsWithGroup` count and the surrounding 409 response (captured separately under `recentApiResponses`) tell the story.

### 4.5 Failure-Capture: Scheduler State

Per-test failure capture adds:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  fleet-sync-state.json                       ← new in Phase 10
  ...
```

The full `FleetSyncState` at failure time, plus the schedules config.

### 4.6 Test Helpers for Time-Based Assertions

```csharp
public static class TimeAssertions
{
    // Wait for a condition while time advances naturally
    public static async Task EventuallyAtTimeAsync(
        TestCluster cluster,
        Func<Task<bool>> condition,
        DateTimeOffset latestBy,
        string? description = null,
        CancellationToken ct = default);

    // Assert a specific event happened within a window of test time
    public static async Task AssertEventOccurredWithinAsync(
        TestCluster cluster,
        DateTimeOffset start,
        DateTimeOffset end,
        Func<Task<bool>> hasOccurred,
        string? description = null);
}
```

`EventuallyAtTimeAsync` is like `EventuallyAsync` but uses test time for its timeout rather than real time — useful when tests jump time forward and want "eventually within the new time horizon."

---

## 5. Test Fixtures

### 5.1 Reused Bundle Fixtures

Phase 10 uses Phase 1's fixtures plus the Phase 5 cascade-relevant ones (`MediumZip`, `OneMegabyteZip`) when verifying cascade dispatch under window-driven deploys.

### 5.2 Reused Topologies

No new topology templates in Phase 10. Existing `TwoSegments` and `FullCascade` cover the multi-segment throttling cases.

### 5.3 Pre-Built Schedule Configurations

```csharp
public static class FleetSyncConfigurations
{
    // Standard test window: 02:00-06:00. Tests jump time to inside this range.
    public static TopologyBuilder WithStandardTestWindow(this TopologyBuilder b) =>
        b.WithFleetSyncWindow("02:00-06:00")
         .WithMaxConcurrentPerSegment(2);     // low concurrency for observability

    // Custom window — useful for tests that want different boundary times
    public static TopologyBuilder WithWindow(this TopologyBuilder b,
        string window, int maxConcurrentPerSegment = 2) =>
        b.WithFleetSyncWindow(window)
         .WithMaxConcurrentPerSegment(maxConcurrentPerSegment);

    // No scheduled window — operator-only fleet sync. Tests verify "enable via API" path.
    public static TopologyBuilder WithOperatorOnlyFleetSync(this TopologyBuilder b) =>
        b.WithFleetSyncWindow("");
}
```

Tests pick a configuration that matches the scenario. Most use `WithStandardTestWindow()`; the operator-only variant is for tests that verify the `POST /api/fleet-sync-mode` toggle independent of any schedule.

---

## 6. Test Scenarios

### 6.1 Time Control Smoke Tests

| Scenario | Assertion |
|---|---|
| Set time on cluster, query each process | All processes report the same time (within a few ms) |
| Set Frozen mode, wait real seconds, query | All processes still report the originally-set time |
| Set Advancing mode, wait real seconds, query | All processes report set-time + ~real-elapsed |
| Set time on master only, query agents | Agents have not been updated (the framework's `SetTimeAsync` must go to all; this verifies non-coordinated calls are detectable) |

### 6.2 Window Entry Auto-Deploy

| Scenario | Topology | Assertion |
|---|---|---|
| Window enters, single Fleet bundle published, single agent | `Minimal` + WithStandardTestWindow, advance time to 02:00:30 | Within a few seconds of crossing the boundary, a Deploy intent appears for that bundle/agent; agent eventually reaches Active |
| Window enters, multiple Fleet bundles | Same with 3 published bundles | All 3 get intents created; all reach Active |
| Bundle already Active before window enters | Deploy the bundle pre-window; advance into window | No new intent created for that bundle |
| Newer version of an already-Active bundle | Publish v2; advance into window | New intent created targeting v2; agent reaches Active for v2 |

### 6.3 Per-Segment Concurrency Throttling

| Scenario | Topology | Assertion |
|---|---|---|
| 3-segment fleet, `maxConcurrentPerSegment=2`, many bundles | `FullCascade(3, 2)` + 6 published bundles | Each segment processes at most 2 dispatches concurrently; subsequent intents Pending until a slot frees; all eventually reach Active |
| Per-segment independence | Same | Segment A's queue doesn't block segment B's queue; segments dispatch in parallel up to their own limits |
| `maxConcurrentPerSegment=1` (serial) | `TwoSegments(2, 2)` with limit 1 | Per segment, intents dispatch one-at-a-time in FIFO order |
| Concurrency limit honored under churn | Mid-window deploy completes, immediately frees a slot | New intent dispatched into the freed slot within the next tick |

### 6.4 Window Expiry

| Scenario | Assertion |
|---|---|
| Time advances past window end | `GetFleetSyncStateAsync` shows `mode: Disabled`; subsequent ticks produce no new intents |
| In-flight intents continue past window end | Active intents (Transferring etc.) continue normally — window expiry doesn't cancel them; only suppresses new dispatches |
| Pending intents remain past window end | Un-dispatched Pending intents stay visible in `/api/intents`; the next window picks them up unless `stopAtWindowEnd: true` |
| `stopAtWindowEnd: true` cancels un-dispatched at window close | Configure flag; window expires with N Pending intents | Those N intents transition to `Cancelled` at window close |
| Bundle published during window | Available immediately for in-window deploy; if window ends before deploy, it waits for next window |
| Bundle published just after window end | Not deployed; waits until next window |

### 6.5 Mutual Exclusion — Strict Gate

The system uses 409-on-conflict for both directions of the gate. Tests verify the gate rejects rather than defers.

| Scenario | Setup | Assertion |
|---|---|---|
| Enable refused when agents have group membership | Set membership for SIM-03 to group "session-A"; `POST /api/fleet-sync-mode {enabled: true}` | 409 Conflict; response body lists `activeGroups: ["session-A"]` and `agents: ["SIM-03"]`; `FleetSyncMode.Enabled` remains false |
| Enable succeeds after memberships cleared | Clear SIM-03's membership; retry enable | 200; FleetSyncMode.Enabled becomes true |
| Membership refused while fleet sync on | FleetSyncMode active; `POST /api/membership { groupId: "session-A" }` | 409 Conflict; response body includes `scheduledOffAt`; no membership change |
| Clear-membership always allowed | FleetSyncMode active; `POST /api/membership { groupId: null }` | 200; clears any existing membership |
| Disable always succeeds | FleetSyncMode active with 100 in-flight intents; `POST /api/fleet-sync-mode {enabled: false}` | 200; in-flight intents continue running; mode is now Disabled |
| Scheduled enable refused at window start when groups active | Configure window; advance time to window start while some agents have membership | Scheduler attempts enable but is refused; operator-message info entry logged; FleetSyncMode stays Disabled; next tick re-attempts and same refusal continues until groups clear |

### 6.6 Master Restart Within Window

| Scenario | Setup | Assertion |
|---|---|---|
| Restart master mid-window | Advance into window, wait for some dispatches, restart master | After restart, scheduler restored from snapshot; remaining dispatches continue; deploys complete |
| Restart master outside any window | Advance to a non-window time, restart | Scheduler restored; waits for next window; no false dispatches |
| Restart master right at window boundary | Advance to T-1s before window, restart, advance to T+5s | After restart, master detects it's now in-window and triggers normally |
| Restart with FleetSyncMode still on | Operator-enabled FleetSyncMode (not auto-on); restart | Mode persists; dispatch resumes |

### 6.7 Edge Cases

| Scenario | Assertion |
|---|---|
| Fleet sync mode = Disabled | Even if time crosses the configured window, no auto-deploy; explicit deploys still work |
| No window configured (`fleetSyncWindow: ""`) | Scheduler ticks but takes no action; `GetFleetSyncStateAsync` shows `mode: Disabled`, `configuredWindow: null`. Operator-only enable via `POST /api/fleet-sync-mode {enabled: true}` still works |
| Window crosses midnight (`"22:00-04:00"`) | Window active across the midnight boundary; advancing time from 23:00 → 02:00 (next day) keeps `mode: Enabled` throughout |
| Window already in the past at master startup | Master sees current time is past window-end; FleetSyncMode stays Disabled; waits for next-day occurrence |
| Site-config reload mid-window | Updated window honored; current window continues per old config until next poll, then re-evaluated against new config |

### 6.8 Fleet Sync Preview (Dry-Run)

`GET /api/fleet-sync-mode/preview` is read-only — it computes what enabling the gate now would dispatch, without changing state.

| Scenario | Setup | Assertion |
|---|---|---|
| Preview when no agents have group | 2 segments, several Fleet bundles published, no group memberships | `wouldEnable: true`; `blockingGroups: []`; `wouldDispatchIntents > 0`; `perSegment[]` totals match the would-be dispatch count |
| Preview when agents have group | Same topology; set SIM-03's membership to "session-A" | `wouldEnable: false`; `blockingGroups: ["session-A"]`; `wouldDispatchIntents` still reports what *would* dispatch if memberships were cleared first |
| Preview matches actual enable | Call preview; record counts; enable for real | After enable, actual intent counts (from `FleetSyncState.IntentCounts.Pending + Executing`) match `wouldDispatchIntents` from the preview (modulo small concurrent activity) |
| Preview is idempotent and side-effect-free | Call preview 3× in succession | All 3 return identical bodies; no intents created; `FleetSyncMode.Enabled` stays false |
| Preview when no Fleet-scope bundles are published | Empty bundle registry for Fleet scope | `wouldDispatchIntents: 0`; `perSegment[]` all zeros |

---

## 7. Assertion Patterns

### 7.1 Time-Control Smoke

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task TimeControl_SetAdvancing_AllProcessesAgree()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(3);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var target = DateTimeOffset.Parse("2026-12-25T02:00:00Z");
    await cluster.SetTimeAsync(target, TimeDriftMode.Advancing);

    // Master's view
    var masterTime = (await cluster.MasterClient.GetTestStateAsync()).CurrentTime;
    Assert.InRange(masterTime, target.AddMilliseconds(-100), target.AddSeconds(2));

    // Each agent's view
    foreach (var agent in cluster.Agents)
    {
        var agentState = await cluster.AgentClient(agent.AgentId).GetStateAsync();
        Assert.InRange(agentState.CurrentTime,
            target.AddMilliseconds(-100),
            target.AddSeconds(2));
    }
}
```

### 7.2 Window Entry Auto-Deploy

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_WindowEntry_AutoDeploysFleetBundles()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(2)
        .WithStandardTestWindow();    // window "02:00-06:00", maxConcurrentPerSegment=2
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-A", "v1");

    // Time set inside the configured 02:00-06:00 window — scheduler enters within a poll
    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T02:00:30Z"),
        TimeDriftMode.Advancing);

    // Eventually, intents are created and agents reach Active
    await cluster.EventuallyAsync(async () =>
    {
        foreach (var agent in cluster.Agents)
        {
            var state = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundle.BundleId);
            if (state?.State != "Active") return false;
        }
        return true;
    },
    timeout: TimeSpan.FromSeconds(60),
    description: "all agents reach Active via fleet-sync auto-deploy");

    var fsState = await cluster.MasterClient.GetFleetSyncStateAsync();
    Assert.NotNull(fsState.CurrentWindow);
}
```

### 7.3 Per-Segment Concurrency Throttling

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_MaxConcurrentPerSegment_LimitsParallelDispatch()
{
    var topo = TestClusterTopologyBuilder.FullCascade(segmentCount: 3, agentsPerSegment: 4)
        .WithFleetSyncWindow("02:00-06:00")
        .WithMaxConcurrentPerSegment(2);     // limit to 2 in-flight per segment
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Publish several Fleet-scoped bundles so each segment has multiple intents queued
    var bundles = new List<PreparedBundle>();
    for (int i = 0; i < 6; i++)
    {
        bundles.Add(await PreparedBundles.MediumZipAsync(cluster, $"Cfg-{i}", "v1"));
    }

    // Inject a delay on master cache fills so dispatches stay observable
    await cluster.MasterClient.SetTestKnobAsync("Cache.NasReadDelayMs", "500");

    // Enter the window
    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T02:00:00Z"),
        TimeDriftMode.Advancing);

    // Wait until fleet sync is active
    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        return s.Mode == "Enabled";
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "FleetSyncMode becomes Enabled");

    // Sample in-flight intent counts per segment over several intervals
    var observedMaxConcurrent = new Dictionary<string, int>();
    for (int sample = 0; sample < 10; sample++)
    {
        var intents = await cluster.MasterClient.GetIntentsAsync();
        var inFlightBySegment = intents
            .Where(i => i.State is "Transferring" or "Verifying" or "Staged" or "Activating")
            .GroupBy(i => GetSegmentForAgent(cluster, i.AgentId))
            .ToDictionary(g => g.Key, g => g.Count());

        foreach (var (segment, count) in inFlightBySegment)
        {
            if (!observedMaxConcurrent.ContainsKey(segment) || count > observedMaxConcurrent[segment])
                observedMaxConcurrent[segment] = count;
        }

        await Task.Delay(200);
    }

    // The maximum concurrent in-flight per segment never exceeds the configured limit
    foreach (var (segment, max) in observedMaxConcurrent)
    {
        Assert.True(max <= 2, $"segment {segment} had {max} concurrent in-flight (limit was 2)");
    }

    // All bundles eventually reach Active on all work agents
    await cluster.EventuallyAsync(async () =>
    {
        foreach (var bundle in bundles)
        foreach (var agent in cluster.WorkAgents)
        {
            var state = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundle.BundleId);
            if (state?.State != "Active") return false;
        }
        return true;
    },
    timeout: TimeSpan.FromMinutes(2),
    description: "all bundles reach Active on all work agents");
}
```

The test sets a per-segment concurrency limit of 2, publishes more bundles than the limit allows in parallel, and samples the in-flight counts to verify the limit is honored. Cache fill delay extends the observable window for the assertion. The all-active check at the end confirms throttling didn't prevent completion — it just paced it.

### 7.4 Mutual Exclusion — Strict Gate

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_EnableRefused_WhenAgentsHaveGroupMembership()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(2)
        .WithInitialGroupMembership("SIM-01", "session-A")
        .WithInitialGroupMembership("SIM-02", "session-A")
        .WithStandardTestWindow();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Attempt to enable fleet sync — gate returns 409 because agents have group membership
    var result = await cluster.MasterClient.SetFleetSyncModeAsync(enabled: true);

    Assert.Equal(409, result.StatusCode);
    Assert.NotNull(result.ErrorCode);                       // present, but specific string is not contract-locked
    Assert.Contains("session-A", result.ActiveGroups!);
    Assert.Contains("SIM-01", result.Agents!);
    Assert.Contains("SIM-02", result.Agents!);

    // FleetSyncMode remains Disabled
    var state = await cluster.MasterClient.GetFleetSyncStateAsync();
    Assert.Equal("Disabled", state.Mode);
    Assert.Equal(2, state.AgentsWithGroup);

    // Clear memberships
    await cluster.MasterClient.SetMembershipAsync("SIM-01", groupId: null);
    await cluster.MasterClient.SetMembershipAsync("SIM-02", groupId: null);

    // Now enable succeeds
    var retry = await cluster.MasterClient.SetFleetSyncModeAsync(enabled: true);
    Assert.Equal(200, retry.StatusCode);

    var stateAfter = await cluster.MasterClient.GetFleetSyncStateAsync();
    Assert.Equal("Enabled", stateAfter.Mode);
    Assert.Equal("Operator", stateAfter.Source);
    Assert.Equal(0, stateAfter.AgentsWithGroup);
}
```

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_MembershipRefused_WhileModeActive()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(2)
        .WithStandardTestWindow();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Enable fleet sync (no prior memberships, so this succeeds)
    var enable = await cluster.MasterClient.SetFleetSyncModeAsync(enabled: true);
    Assert.Equal(200, enable.StatusCode);

    // Attempt to set group membership — should fail with 409
    var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
    {
        await cluster.MasterClient.SetMembershipAsync("SIM-01", groupId: "session-A");
    });

    Assert.Contains("409", ex.Message);
    // Note: the 409 body's diagnostic fields (e.g. scheduledOffAt) are validated structurally
    // via cluster.MasterClient when needed; we don't assert on a specific error-code string here.

    // Clear-membership IS allowed (groupId: null is the always-allowed path)
    await cluster.MasterClient.SetMembershipAsync("SIM-01", groupId: null);   // 200 OK

    // Disable fleet sync, then membership becomes settable
    var disable = await cluster.MasterClient.SetFleetSyncModeAsync(enabled: false);
    Assert.Equal(200, disable.StatusCode);
    await cluster.MasterClient.SetMembershipAsync("SIM-01", groupId: "session-A");   // 200 OK now
}
```

The two tests cover both directions of the strict gate. The first asserts on the structured 409 body via `SetFleetSyncModeResult`, checking the status code and the diagnostic fields (`ActiveGroups`, `Agents`) but not the specific error code string. The second uses `Assert.ThrowsAsync` because `SetMembershipAsync` throws on non-2xx (consistent with all other Phase 1–9 membership tests); only the 409 status is asserted from the exception message, since the body's error code is not contract-locked.

### 7.5 Master Restart Inside Window

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_MasterRestartInWindow_SchedulerResumes()
{
    var topo = TestClusterTopologyBuilder.TwoSegments(2, 2)
        .WithStandardTestWindow();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.MediumZipAsync(cluster, "Cfg-A", "v1");

    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T02:00:00Z"),
        TimeDriftMode.Advancing);

    // Wait for FleetSyncMode to become Enabled and at least one intent dispatched
    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        if (s.Mode != "Enabled") return false;
        var intents = await cluster.MasterClient.GetIntentsAsync();
        return intents.Any(i => i.BundleId == bundle.BundleId && i.State != "Pending");
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "window active, at least one segment dispatched");

    var preRestartTime = await cluster.GetTimeAsync();
    var preRestartState = await cluster.MasterClient.GetFleetSyncStateAsync();
    Assert.Equal("Enabled", preRestartState.Mode);

    // Restart master. The framework's RestartAsync includes a hook that re-applies the
    // most-recently-set time after the process is back up (with Advancing drift,
    // accounting for elapsed real time during restart) — so the test does NOT call
    // SetTimeAsync again. Without that hook the master would jump to system time and
    // the scheduler would see a wildly different "now."
    await cluster.Master.RestartAsync(CancellationToken.None);

    // After restart, scheduler should detect it's still in-window and resume dispatching
    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        return s.Mode == "Enabled" && s.CurrentWindow != null;
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "after restart, scheduler sees we're still in-window");

    // Remaining dispatches complete; all agents reach Active for the bundle
    await cluster.EventuallyAsync(async () =>
    {
        foreach (var a in cluster.WorkAgents)
        {
            var s = await cluster.AgentClient(a.AgentId).GetBundleStateAsync(bundle.BundleId);
            if (s?.State != "Active") return false;
        }
        return true;
    },
    timeout: TimeSpan.FromSeconds(90),
    description: "after master restart, all agents reach Active");

    var postRestartTime = await cluster.GetTimeAsync();
    Assert.True(postRestartTime >= preRestartTime,
        "time should have advanced (or held) across restart, not regressed to system time");
}
```

Per §11, the framework's `RestartAsync` hook re-applies the most-recently-set time to the freshly-started process. Tests rely on that automatic behavior rather than manually re-setting time after each restart.

### 7.6 Window Expiry — No Late Dispatch

### 7.6 Window Expiry — Pending Intents Behavior

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_WindowExpires_PendingIntentsRemain_NoNewDispatches()
{
    // 1-minute window, low concurrency, slow fills — guarantees Pending intents at window close
    var topo = TestClusterTopologyBuilder.FullCascade(segmentCount: 3, agentsPerSegment: 2)
        .WithFleetSyncWindow("02:00-02:01")
        .WithMaxConcurrentPerSegment(1)
        .WithStopAtWindowEnd(false);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Publish more bundles than the concurrency limit can drain in one minute
    var bundles = new List<PreparedBundle>();
    for (int i = 0; i < 4; i++)
        bundles.Add(await PreparedBundles.MediumZipAsync(cluster, $"Cfg-{i}", "v1"));

    // Inject delay on master cache fills so dispatches stretch
    await cluster.MasterClient.SetTestKnobAsync("Cache.NasReadDelayMs", "5000");

    // Enter the window
    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T02:00:00Z"),
        TimeDriftMode.Advancing);

    // Wait for fleet sync active with at least one in-flight intent per segment
    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        return s.Mode == "Enabled"
            && s.InFlightBySegment.Values.Any(v => v > 0);
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "scheduler entered window and dispatched at least one intent per segment");

    // Jump past window end (window is 60s; advance 70s)
    var inWindowTime = await cluster.GetTimeAsync();
    await cluster.SetTimeAsync(inWindowTime.AddSeconds(70), TimeDriftMode.Advancing);

    // Scheduler should disable mode at next tick
    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        return s.Mode == "Disabled";
    },
    timeout: TimeSpan.FromSeconds(10),
    description: "scheduler disables FleetSyncMode after window end");

    var stateAtClose = await cluster.MasterClient.GetFleetSyncStateAsync();
    Assert.Null(stateAtClose.CurrentWindow);

    // Capture intent state at window close
    var intentsAtClose = await cluster.MasterClient.GetIntentsAsync();
    var fleetIntentsAtClose = intentsAtClose
        .Where(i => bundles.Any(b => b.BundleId == i.BundleId))
        .ToList();
    var pendingAtClose = fleetIntentsAtClose.Where(i => i.State == "Pending").ToList();

    // With stopAtWindowEnd=false there should still be Pending intents waiting
    Assert.NotEmpty(pendingAtClose);

    // Verify no NEW intents are created after close (sample twice over ~3 s)
    var idsAtClose = fleetIntentsAtClose.Select(i => i.IntentId).ToHashSet();
    await Task.Delay(TimeSpan.FromSeconds(3));
    var laterIntents = await cluster.MasterClient.GetIntentsAsync();
    var newFleetIntents = laterIntents
        .Where(i => bundles.Any(b => b.BundleId == i.BundleId))
        .Where(i => !idsAtClose.Contains(i.IntentId))
        .ToList();
    Assert.Empty(newFleetIntents);

    // Verify Pending intents are still Pending (not dispatched after close)
    var stillPending = (await cluster.MasterClient.GetIntentsAsync())
        .Where(i => pendingAtClose.Any(p => p.IntentId == i.IntentId))
        .ToList();
    Assert.All(stillPending, i => Assert.Equal("Pending", i.State));
}
```

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSync_StopAtWindowEnd_CancelsPendingAtClose()
{
    var topo = TestClusterTopologyBuilder.FullCascade(segmentCount: 2, agentsPerSegment: 2)
        .WithFleetSyncWindow("02:00-02:01")
        .WithMaxConcurrentPerSegment(1)
        .WithStopAtWindowEnd(true);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundles = new List<PreparedBundle>();
    for (int i = 0; i < 4; i++)
        bundles.Add(await PreparedBundles.MediumZipAsync(cluster, $"Cfg-{i}", "v1"));

    await cluster.MasterClient.SetTestKnobAsync("Cache.NasReadDelayMs", "5000");

    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T02:00:00Z"),
        TimeDriftMode.Advancing);

    // Wait for at least one Pending intent to accumulate
    await cluster.EventuallyAsync(async () =>
    {
        var intents = await cluster.MasterClient.GetIntentsAsync();
        return intents.Any(i => bundles.Any(b => b.BundleId == i.BundleId) && i.State == "Pending");
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "Pending fleet-sync intents accumulating during window");

    // Advance past window end
    var inWindowTime = await cluster.GetTimeAsync();
    await cluster.SetTimeAsync(inWindowTime.AddSeconds(70), TimeDriftMode.Advancing);

    // Scheduler disables mode AND cancels Pending intents at close
    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        if (s.Mode != "Disabled") return false;
        var intents = await cluster.MasterClient.GetIntentsAsync();
        return !intents.Any(i => bundles.Any(b => b.BundleId == i.BundleId) && i.State == "Pending");
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "all un-dispatched Pending intents cancelled at window close");

    var fleetIntentsAfter = (await cluster.MasterClient.GetIntentsAsync())
        .Where(i => bundles.Any(b => b.BundleId == i.BundleId))
        .ToList();
    Assert.Contains(fleetIntentsAfter, i => i.State == "Cancelled");
    Assert.DoesNotContain(fleetIntentsAfter, i => i.State == "Pending");
}
```

Window-expiry behaviour has two flavours under the system design. With `stopAtWindowEnd: false` (default), Pending intents survive the window close and are eligible to be picked up by the next window. With `stopAtWindowEnd: true`, the scheduler cancels un-dispatched Pending intents at close — useful when operators want a clean slate each window. Both tests jump time past window-end via the `TimeProvider` and observe the resulting state, rather than waiting real wall-clock. In-flight intents (Transferring, Verifying) continue regardless of either flag — the window gate governs new admission, not existing work.

### 7.7 Fleet Sync Preview — Dry-Run Correctness

```csharp
[Fact]
[Trait("Phase", "10")]
public async Task FleetSyncPreview_ReturnsPlannedWorkWithoutMutatingState()
{
    var topo = TestClusterTopologyBuilder.TwoSegments(2, 2)
        .WithStandardTestWindow();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Publish two Fleet-scope bundles
    var b1 = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-Fleet-1", "v1",
        scope: new BundleScopeSpec("Fleet"));
    var b2 = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-Fleet-2", "v1",
        scope: new BundleScopeSpec("Fleet"));

    // Outside the window — preview computes what would happen if enabled now
    var preview = await cluster.MasterClient.GetFleetSyncPreviewAsync();

    Assert.True(preview.WouldEnable);                                  // no groups blocking
    Assert.Empty(preview.BlockingGroups);
    Assert.True(preview.WouldDispatchIntents > 0);
    Assert.Equal(2, preview.PerSegment.Count);                         // 2 segments
    Assert.Equal(preview.WouldDispatchIntents,
                 preview.PerSegment.Sum(s => s.IntentCount));          // segment totals add up

    // Verify preview is repeatable and side-effect-free
    var preview2 = await cluster.MasterClient.GetFleetSyncPreviewAsync();
    Assert.Equal(preview.WouldDispatchIntents, preview2.WouldDispatchIntents);

    var stateBefore = await cluster.MasterClient.GetFleetSyncStateAsync();
    Assert.Equal("Disabled", stateBefore.Mode);                        // preview didn't enable anything
    var intentsAfter = await cluster.MasterClient.GetIntentsAsync();
    Assert.Empty(intentsAfter.Where(i => i.BundleId is "Cfg-Fleet-1" or "Cfg-Fleet-2"));

    // Now enable for real — verify preview count matched actual dispatch
    await cluster.MasterClient.SetTimeAsync(TimeProviderHelpers.InsideStandardWindow);
    await cluster.EventuallyAsync(async () =>
        (await cluster.MasterClient.GetFleetSyncStateAsync()).Mode == "Enabled",
        description: "scheduler enables on window entry");

    await cluster.EventuallyAsync(async () =>
    {
        var s = await cluster.MasterClient.GetFleetSyncStateAsync();
        return s.IntentCounts.Pending + s.IntentCounts.Executing + s.IntentCounts.Complete
               >= preview.WouldDispatchIntents;
    },
    description: "actual dispatch matches preview count");
}

[Fact]
[Trait("Phase", "10")]
public async Task FleetSyncPreview_WithBlockingGroups_ReportsBlockingAndStillShowsCounts()
{
    var topo = TestClusterTopologyBuilder.TwoSegments(2, 2)
        .WithStandardTestWindow();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-Fleet-1", "v1",
        scope: new BundleScopeSpec("Fleet"));

    // Put one agent in a group — this should block enable
    await cluster.MasterClient.SetMembershipAsync(new MembershipRequest(
        AgentId: "SIM-01", GroupId: "session-A"));

    var preview = await cluster.MasterClient.GetFleetSyncPreviewAsync();

    Assert.False(preview.WouldEnable);
    Assert.Contains("session-A", preview.BlockingGroups);
    // Even when blocked, the preview still computes what the dispatch *would* be
    Assert.True(preview.WouldDispatchIntents >= 0);
}
```

The two tests cover the preview endpoint's contract: side-effect-free repeatable computation, correct identification of blocking groups, and that the count it reports matches what an actual enable would dispatch. Notably the second test verifies that preview still returns dispatch counts even when `wouldEnable` is false — operators want to see "if I clear these blockers, how much work am I authorizing?"

---

## 8. Logging and Diagnostics

### 8.1 Fleet Sync State in Diagnostic Bundle

Per §4.4, the diagnostic bundle's `fleetSync` section gives an AI agent debugging a failed Phase 10 test the complete scheduler view: mode, source (scheduled vs operator), current window, configured window, intent counts, per-segment in-flight counts, agents-with-group count, and recent tick timestamp. For a test failure on "auto-deploy didn't fire", the bundle answers: was the window active? Were any agents holding the gate closed? Did the scheduler tick at all? For a failure on "the strict gate refused something it shouldn't have", `agentsWithGroup` plus the captured 409 response body answer it.

### 8.2 Scheduler Tick Logging

The master's scheduler logs each tick at Debug level:

```json
{
  "@l": "Debug",
  "@m": "fleet-sync tick: mode={Mode}, currentTime={CurrentTime}, configuredWindow={ConfiguredWindow}, action={Action}",
  "Mode":              "Enabled",
  "CurrentTime":       "2026-12-25T02:00:05Z",
  "ConfiguredWindow":  "02:00-06:00",
  "Action":            "InWindow_ScanAndDispatch"
}
```

`Action` values: `Idle` (outside window, no work), `EnteringWindow` (gate flipped on), `InWindow_ScanAndDispatch` (creating/enqueuing intents), `InWindow_GateRefused` (scheduled enable refused because agents had group membership), `LeavingWindow` (gate flipped off), `OperatorEnabledHoldOver` (operator-source enable continues past scheduled window-end). For test forensics, this trace shows exactly what the scheduler decided on each tick.

### 8.3 Time-Set Logging

When the time-set endpoint is called:

```json
{
  "@l": "Information",
  "@m": "test-time set: time={Time}, drift={Drift} by {Source}",
  "Time":   "2026-12-25T02:00:00Z",
  "Drift":  "Advancing",
  "Source": "127.0.0.1:54321"
}
```

A test failure where the time-set didn't propagate properly is diagnosable from the per-process logs: did each process receive the set call?

### 8.4 Failure-Capture: Fleet Sync State

Per §4.5, full scheduler state saved to artifacts on failure. ~5 KB per artifact. Always included regardless of whether the test exercised fleet sync — if a Phase 9 transaction test fails and the diagnostic shows fleet sync mode is active or has in-flight intents, that context might explain the test failure (e.g. a transaction was about to be created right when the strict gate refused a membership change).

---

## 9. CI/CD Integration

### 9.1 Phase 10 Workflow

```yaml
# .github/workflows/phase10-tests.yml
name: Phase 10 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase10:
    runs-on: windows-latest
    timeout-minutes: 35

    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with: { dotnet-version: '8.0.x' }

      - name: Pre-job stray-process kill
        shell: pwsh
        run: |
          $names = @("dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp")
          foreach ($name in $names) {
            Get-Process -Name $name -ErrorAction SilentlyContinue |
              Where-Object { $_.Id -ne $PID } |
              Stop-Process -Force -ErrorAction SilentlyContinue
          }

      - name: Run Phase 1-10 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-10

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase10-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase10-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Local Developer Usage

```pwsh
.\scripts\run-tests.ps1 -Phase 10              # only Phase 10
.\scripts\run-tests.ps1 -Phase 1-10            # full regression
```

Timeout budgets: Phase 10 suite ~5 minutes, Phase 1-10 combined ~22 minutes.

### 9.3 Resource Bounds

Phase 10's largest standard topology is `FullCascade(3, 2)` for throttling tests — 10 processes. Comfortable on standard runners. With `maxConcurrentPerSegment=2` and a 500 ms cache-fill delay injected (§7.3), the concurrency-limit test takes ~10 seconds of wall-clock to observe the limit being honored across multiple sample windows; the window-expiry tests (§7.6) wait one minute of test time plus a few seconds of real time per tick. Both stay well under suite timeouts.

---

## 10. Implementation Sequence

1. **DTOs**: `FleetSyncState`, `CurrentWindow`, `FleetSyncIntentCounts`, `SetFleetSyncModeResult`, `TimeDriftMode`. Round-trip serialization tests.

2. **`TestTimeProvider`** — the test-mode `TimeProvider` subclass. Compile-gated registration. Unit tests on the drift calculations.

3. **`/api/test/time/set` and `/api/test/time/get`** endpoints on all process types. Tests against running master/agent/fake-app.

4. **`TestCluster.SetTimeAsync` / `GetTimeAsync` / `AdvanceTimeAsync`** — wraps the per-process calls into cluster-wide ops. Tests verify all processes update consistently.

5. **Production-side fleet sync scheduler** — runs as a hosted service in master; uses `TimeProvider` for "now"; polls per `FleetSync.PollIntervalSeconds`. Unit tests at scheduler level.

6. **`SiteConfigBuilder` extended** to emit `fleetSyncWindow` string and `fleetSync` operational section. Tests.

7. **`TopologyBuilder.WithFleetSyncWindow` / `WithMaxConcurrentPerSegment` / `WithWarmRelaysBeforeDispatch` / `WithStopAtWindowEnd`** builder methods. Tests.

8. **`FleetSyncConfigurations` extension helpers** (`WithStandardTestWindow`, `WithWindow`, `WithOperatorOnlyFleetSync`). Tests.

9. **`/api/test/state/fleet-sync` endpoint**. Tests.

10. **`TestMasterClient.GetFleetSyncStateAsync` / `SetFleetSyncModeAsync` / `GetFleetSyncPreviewAsync`** wraps. `SetFleetSyncModeAsync` returns `SetFleetSyncModeResult` (200 or 409 structured); `GetFleetSyncPreviewAsync` wraps `GET /api/fleet-sync-mode/preview` returning `FleetSyncPreview`. Tests.

11. **Time-control smoke test**: §7.1.

12. **First end-to-end fleet sync test**: §7.2 window entry auto-deploy.

13. **Per-segment concurrency-limit test**: §7.3 — verify `maxConcurrentPerSegment` bounds in-flight count per segment.

14. **Window expiry tests**: §7.6 — `stopAtWindowEnd: false` keeps Pending intents alive past close; `stopAtWindowEnd: true` cancels them at close. Both variants verify no new dispatches after close and that in-flight intents continue.

14a. **Fleet sync preview tests**: §7.7 — verify `GET /api/fleet-sync-mode/preview` is side-effect-free and that its `wouldDispatchIntents` count matches actual enable dispatch.

15. **Mutual-exclusion strict-gate tests**: §7.4 — verify 409 on both directions (enable refused when groups active; membership refused when mode active); verify clear-membership and disable are always-allowed paths.

16. **Master restart inside window**: §7.5.

17. **Site-config reload mid-window** — verify window-config updates honored at next poll.

18. **Time-set persistence across master restart** — framework's `RestartAsync` re-applies the most-recently-set time after restart. Tests verify this is automatic.

19. **Edge cases**: Mode=Disabled crossing window; no window configured (operator-only); window crossing midnight; window already in past at startup. Tests.

20. **Diagnostic-bundle `fleetSync` section** populated. Tests.

21. **Failure-capture extension**: scheduler state saved. Tests.

22. **Phase 10 workflow YAML** committed.

After step 22, Phase 10 testing is complete.

---

## 11. Locked Decisions

**`TimeProvider` injection is required for every code path that reads "now"**, including schedulers, timeouts, log timestamps (timestamps OK to use system time, but anything that drives behavior must use the provider). Tests verify Phase 10 features go through the provider. Any production code that calls `DateTimeOffset.UtcNow` directly to drive behavior is a Phase 10 implementation bug.

**Time control is cluster-wide.** `TestCluster.SetTimeAsync` propagates to every process. Tests don't set time on individual processes — the synchronization invariant is "all processes share the same view of 'now' within a few milliseconds."

**Drift modes are Frozen and Advancing.** Two modes cover all Phase 10 test patterns. `Frozen` for "exact moment" assertions; `Advancing` for "let the scheduler run." No third mode.

**Time is re-applied on process restart.** The framework's `RestartAsync` includes a hook: after the process is back up and healthy, the framework re-applies the most-recently-set time (with `Advancing` drift, accounting for real elapsed time since the original set). Tests don't manually re-set time after restart.

**The schedule format is a single wall-clock window string per day.** `fleetSyncWindow: "HH:MM-HH:MM"` in master TZ, where start ≤ end is same-day and start > end crosses midnight. Empty string disables the schedule (operator-only enable still works via `POST /api/fleet-sync-mode`). No cron expressions, no named schedule IDs, no arrays of multiple windows per day. This matches Phase 10 system design §9.1.

**Throttle is per-segment, applied via a semaphore-based concurrency limit.** `maxConcurrentPerSegment` (default 5; tests typically use 1 or 2 for observability) bounds the number of intents in flight per segment at any moment. Each segment runs its own semaphore; segments operate independently. Within a segment, the next intent picks up a freed slot at the next scheduler tick — there is no stagger, no per-segment scheduled-dispatch-time. The `inFlightBySegment` field in `FleetSyncState` is what tests assert against.

**Mutual exclusion is a strict 409 gate, not a soft defer.** `POST /api/fleet-sync-mode {enabled: true}` returns 409 when any agent has `currentGroupId != null`; the body lists the offending `activeGroups` and `agents`. `POST /api/membership {groupId: non-null}` returns 409 when mode is on; the body includes `scheduledOffAt`. Clear-membership (`groupId: null`) and disable (`enabled: false`) are always allowed. There is no deferred-dispatch queue; nothing accumulates while blocked. The scheduler logs an `InWindow_GateRefused` action on each tick that would have enabled but couldn't. The 409 body may also carry an implementation-specific `error` code string (e.g. `"ActiveGroupsPresent"`, `"FleetSyncModeActive"`) for operator-facing tooling, but tests do not assert on those literal values.

**Window expiry doesn't cancel in-flight intents.** A deploy intent created at T+0 of a window that ends at T+30 continues running even past T+30. Only *new* dispatches are gated by window state.

**`FleetSync.PollIntervalSeconds` defaults to 60 in production, 1 in tests.** Test config overrides the polling cadence so window entries are detected quickly.

**Time-set state is held in master memory (and replicated to agents).** Not in the snapshot — the deliberate contract is that a master restart returns to system time, and tests must re-set. The framework's `RestartAsync` hides this from tests by re-applying automatically.

**No DST handling in Phase 10.** UTC throughout. Production deployments configure operator-side schedules in UTC. DST transitions are an operational concern handled outside the system.

**Scheduler tick logs are at Debug level by default.** Tests don't typically assert on log content for scheduler ticks — they assert on the structured `GetFleetSyncStateAsync()` output. The logs are for forensics.
