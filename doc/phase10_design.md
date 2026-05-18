# Phase 10 Detailed Design
## Fleet Sync Window Scheduler

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–9 Designs*
*Targets `Phase 10` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 10 Adds

Phases 2–9 handled deployments that are reactive: operator clicks `POST /api/deploy`, or an agent joins a group, or an app calls finalize. Phase 10 adds the **scheduled, mode-gated mass sync** — overnight bulk distribution of any bundle versions agents are missing, exclusive of any active session.

Deliverables:

1. **`FleetSyncMode` global gate** — boolean state on the master. When `true`, fleet-scoped and capability-scoped auto-deploys are eligible; group memberships are refused. When `false`, the system operates in normal session-window mode.
2. **Scheduled trigger** from site config — `operational.fleetSyncWindow` (e.g. `"01:00-05:00"`); a hosted service flips the gate on at window start and off at window end.
3. **Operator-triggered toggle** — `POST /api/fleet-sync-mode` to set the gate manually (the API endpoint already documented; Phase 10 wires the behaviour).
4. **Auto-deploy on enable** — when the gate flips to `true`, master scans every fleet/capability-scoped bundle, finds agents missing the latest published version, and creates Deploy intents.
5. **Throttled cross-segment dispatch** — intents fan out with per-segment concurrency limits; relay caches pre-warm before agents start transferring.
6. **Mutual exclusion with sessions** — gate enable refused when any agent has a `currentGroupId`; `POST /api/membership` returning 409 while gate is on.
7. **Window-end behaviour** — gate flips off; in-flight transfers complete; unstarted intents stay Pending until next window (no auto-cancel).

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Garbage collection at fleet-sync edges | Phase 11 |
| Multiple overlapping windows per day | Not planned |
| Per-bundle scheduling (different bundles in different windows) | Not planned |
| Day-of-week or calendar-aware scheduling | Not planned |

Phase 10 supports one daily window per master. Operators who need finer scheduling either run the operator-triggered toggle from external automation or accept the simple model.

### 1.3 Definition of Done

After Phase 10 an operator can:

- Configure `fleetSyncWindow: "01:00-05:00"` in site config; reload; observe the scheduler service pick it up
- At 01:00 wall clock, see `FleetSyncMode` flip on automatically (provided no groups are active)
- Watch the master enumerate fleet/capability-scoped bundles, find agents missing latest versions, create intents, pre-warm relay caches, and dispatch transfers across all segments with bounded concurrency
- Call `POST /api/membership` while the window is open and see 409 with detail "FleetSyncMode is active"
- At 05:00, see `FleetSyncMode` flip off; in-flight transfers complete naturally; remaining Pending intents stay Pending
- Call `POST /api/fleet-sync-mode {enabled: true}` outside the scheduled window (for ad-hoc maintenance); same behaviour
- Watch the operator UI show a "Fleet Sync Active" banner with progress across segments

---

## 2. The `FleetSyncMode` Gate

### 2.1 What the Gate Controls

A single boolean on the master:

```csharp
public sealed class FleetSyncModeState
{
    public bool Enabled { get; private set; }
    public DateTimeOffset? EnabledAt { get; private set; }
    public DateTimeOffset? ScheduledOffAt { get; private set; }    // for operator visibility
    public FleetSyncEnableSource Source { get; private set; }      // Scheduled, Operator, None

    public void SetEnabled(bool enabled, DateTimeOffset? scheduledOff, FleetSyncEnableSource source);
}

public enum FleetSyncEnableSource { None, Scheduled, Operator }
```

Persisted in master snapshot. Survives restart — if the gate was on at master crash time, it stays on after restart (the scheduler reconciles at window-end time).

### 2.2 Effects of `Enabled == true`

1. **`POST /api/membership`** with non-null `groupId` returns **409 Conflict** with detail `"FleetSyncMode is active; group memberships disabled"`.
2. **Fleet-scoped and capability-scoped auto-deploys are dispatched** (§5).
3. **Operator UI** shows a banner: "Fleet Sync Active until 05:00:00".
4. **`SetFleetSyncMode(true)` SignalR push** is sent to all connected agents (advisory; lets agents log the state, optionally reduce aggressive bandwidth limits if they had any).

### 2.3 Effects of `Enabled == false`

1. **Group memberships permitted** normally.
2. **No auto-deploy** from fleet/capability scope changes (operator can still issue manual `POST /api/deploy` regardless of mode).
3. **In-flight intents from a previous window continue** — they don't pause when the gate flips off.
4. **`SetFleetSyncMode(false)` SignalR push** sent.

### 2.4 Why the Gate Survives Restart

If master restarts mid-window, `Enabled = true` persists. On reboot:

- The scheduler hosted service starts.
- It checks "is current time within today's window AND `Enabled == true`?" — if so, nothing to do, stay on.
- If current time is past window end and `Enabled` is still on, scheduler flips it off (catch-up).
- If current time is within today's window but `Enabled` was off, scheduler enables it (catch-up).

This makes the master self-correcting after restart.

### 2.5 Persistent State

In `master-state.json`:

```json
{
  "schemaVersion": 5,
  ...
  "fleetSyncMode": {
    "enabled":         true,
    "enabledAt":       "2026-05-18T01:00:00Z",
    "scheduledOffAt":  "2026-05-18T05:00:00Z",
    "source":          "Scheduled"
  }
}
```

Schema bump from Phase 9's 4 to 5. Migration: missing field defaults to `{ enabled: false, source: None }`.

---

## 3. Scheduled Trigger

### 3.1 Window Format

`operational.fleetSyncWindow` is a string `"HH:MM-HH:MM"` in 24-hour wall-clock time. Examples:

- `"01:00-05:00"` — 4-hour overnight window
- `"23:00-05:00"` — 6-hour window crossing midnight
- `""` or absent — no scheduled window (operator-only)

Time zone: the **master's local time zone** (not UTC). This matches operator intuition ("fleet sync at 1 AM" means 1 AM where the master lives). The master's TZ is fixed at process start.

### 3.2 The Scheduler

A hosted service runs continuously on the master:

```
every 60 seconds:
  cfg = SiteConfig.Operational.FleetSyncWindow
  if cfg is empty: skip
  parse cfg → startTime, endTime (TimeOnly)
  now = master local time
  inWindow = isWithinWindow(now, startTime, endTime)        // handles cross-midnight

  if inWindow and not FleetSyncMode.Enabled:
    attemptEnable("Scheduled")
  elif not inWindow and FleetSyncMode.Enabled and FleetSyncMode.Source == Scheduled:
    disable()                          # auto-off only if scheduler enabled it
```

The 60-second polling cadence is good enough — operators don't notice 60 seconds either way for a multi-hour overnight job.

The scheduler **only auto-disables** if it was the one that enabled. Operator-enabled mode persists until the operator turns it off, even if the scheduled window ends. This prevents the scheduler from accidentally killing an operator-initiated ad-hoc fleet sync.

### 3.3 When Enable Fails Due to Active Groups

```
attemptEnable(source):
  activeGroups = fleet.GetAgentsWithGroup()
  if activeGroups is non-empty:
    enqueue OperatorMessage.Warning(
      "Fleet sync window blocked",
      $"Cannot enable FleetSyncMode at window start: {activeGroups.Count} agents still in groups.")
    return false
  setEnabled(true, scheduledOffAt: endOfWindow, source)
  return true
```

The scheduler does **not** retry on failure. If the window is blocked, an operator message is written, and the scheduler waits for the next window. (Operator may manually retry via the API once groups clear.)

### 3.4 Cross-Midnight Window

```csharp
bool IsWithinWindow(DateTimeOffset now, TimeOnly start, TimeOnly end)
{
    var nowTime = TimeOnly.FromDateTime(now.LocalDateTime);
    return start <= end
        ? nowTime >= start && nowTime < end                       // normal window: 01:00-05:00
        : nowTime >= start || nowTime < end;                      // cross-midnight: 23:00-05:00
}
```

A 6-hour window 23:00-05:00 yields:
- `inWindow` from 23:00 to midnight on day N
- `inWindow` from midnight to 05:00 on day N+1

The transition across midnight is seamless because the 60-second poll keeps detecting `inWindow == true` on both sides of midnight.

### 3.5 DST and Clock Changes

For DST "spring forward" — the 02:00 → 03:00 jump that happens in many zones — a window of `01:00-05:00` loses one hour (effectively 01:00-02:00 then 03:00-05:00). The 60-second polling handles this transparently: the scheduler just sees `inWindow == true` for a shorter duration. No special handling needed.

For DST "fall back" — 02:00 → 01:00 — the window is technically 5 hours. The gate just stays on for the extra hour. Fine.

For wall-clock changes (operator runs `w32tm` mid-window): same — scheduler adapts on next 60-second tick.

---

## 4. Operator-Triggered Toggle

`POST /api/fleet-sync-mode` per the API spec §6.2:

```json
Request: { "enabled": true }

Response (200):
{
  "enabled":              true,
  "enabledAt":            "2026-05-17T22:30:00Z",
  "scheduledOffAt":       null,
  "source":               "Operator",
  "pendingFleetIntents":  0
}
```

When `enabled: true`:
- Same activeGroups check as scheduler. If groups are active, 409 with member list.
- Source set to `Operator`.
- `scheduledOffAt` set to `null` — operator must turn off manually.

When `enabled: false`:
- Always succeeds. Source set to `None`.
- In-flight intents continue.

Setting `enabled` to its current value is a no-op (idempotent, returns 200).

### 4.1 Interaction Between Operator and Scheduler

Scenario: operator manually enables at 22:00 ("emergency patch tonight"). The configured window is 01:00-05:00.

```
22:00 — operator POST /api/fleet-sync-mode {enabled:true}
         → Source = Operator, no scheduledOffAt
01:00 — scheduler sees inWindow = true, mode already Enabled
         → no-op; Source stays Operator
05:00 — scheduler sees inWindow = false, but Source == Operator
         → does NOT disable; mode stays on
08:00 — operator manually POST {enabled:false}
         → mode disabled
```

The operator's choice overrides the scheduler in both directions: operator-enabled mode is sticky until operator turns it off.

If operator wants the scheduler to take over after a manual enable, they can set source via a `?makeScheduled=true` query param — Phase 10 doesn't include this; operators who want the behaviour can disable then let the scheduler enable on the next poll.

---

## 5. Auto-Deploy on Enable

### 5.1 What Triggers the Scan

The moment `FleetSyncMode` flips to `true` (whether scheduler or operator), the master invokes the `FleetSyncDispatcher` service:

```
FleetSyncDispatcher.DispatchAsync():
  for each bundle in bundleRegistry:
    if bundle.DefaultScope.Type not in (Fleet, Capability): continue
    latest = bundle.LatestPublishedVersion
    if latest is null: continue

    scopeAgents = resolveScope(bundle.DefaultScope)
    for each agent in scopeAgents:
      activeVersion = fleet.GetActiveVersion(agent.AgentId, bundle.BundleId)
      if activeVersion == latest.Version: continue
      if existingIntent(agent, bundle, latest) is Pending or Executing: continue

      intent = createDeployIntent(agent, bundle, latest, priority: Background)
      enqueueForDispatch(intent)

  dispatchQueueAsync()
```

The dispatcher runs once on each enable. It does **not** re-run if new versions get published mid-window — those are picked up at the next enable.

(If you'd want mid-window pickup, Phase 10 can add a periodic re-scan; default is one-shot.)

### 5.2 Scope Resolution

Reusing Phase 3's `IdentityResolver`:

- `Fleet` target: every agent in `topology.agents[]` excluding `isMaster == true` and `isRelay == true`.
- `Capability` target: every agent whose `capabilities[]` contains the filter string.

The exclusion of master and relay machines matches Phase 3 §8 — these aren't application-running agents.

### 5.3 Priority and Deadlines

Fleet-sync intents are dispatched with `priority: Background`. This is informational metadata on the intent — useful in operator UI filtering — but doesn't currently change agent behaviour (the agent's runner processes incoming commands FIFO regardless of priority).

If priority-aware execution becomes useful later, the agent's runner can promote the existing per-bundle work queue to a priority queue. Phase 10 doesn't require it.

No deadline is set on fleet-sync intents. If the window closes before the transfer completes, the intent continues; no rush.

### 5.4 Idempotency on Re-Enable

If the master is restarted mid-window and `FleetSyncMode` was Enabled (so the gate stays on after restart), the dispatcher must not duplicate intents.

The duplicate-check uses `existingIntent(agent, bundle, latest) is Pending or Executing`:

- A previous-window intent that's still Pending: not duplicated.
- A previous-window intent that's `Complete` for a now-outdated version: triggers a new intent for the new latest version.
- A previous-window intent that's `Failed`: the dispatcher does **not** auto-retry; the operator must `POST /api/intents/{id}/retry`.

The dispatcher is idempotent in the "don't make duplicates" sense, not the "auto-retry failures" sense.

---

## 6. Throttled Dispatch and Relay Pre-Warming

### 6.1 The Dispatch Queue

Once the dispatcher has created intents, it pushes them into a per-segment-bounded queue:

```csharp
public sealed class SegmentDispatchQueue
{
    private readonly Dictionary<string, SemaphoreSlim> _perSegment;        // segmentId → semaphore
    private readonly Channel<Intent> _channel;

    public SegmentDispatchQueue(int maxConcurrentPerSegment)
    {
        _maxConcurrentPerSegment = maxConcurrentPerSegment;
        _channel = Channel.CreateUnbounded<Intent>();
    }

    public ValueTask EnqueueAsync(Intent intent) => _channel.Writer.WriteAsync(intent);

    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var intent in _channel.Reader.ReadAllAsync(ct))
        {
            var segment = _fleet.GetSegment(intent.AgentId) ?? "master";
            var sem = _perSegment.GetOrAdd(segment, _ => new SemaphoreSlim(_maxConcurrentPerSegment));

            _ = Task.Run(async () =>
            {
                await sem.WaitAsync(ct);
                try
                {
                    await _dispatcher.DispatchAsync(intent, ct);
                    await WaitForIntentCompletionAsync(intent.IntentId, ct);
                }
                finally { sem.Release(); }
            }, ct);
        }
    }
}
```

`WaitForIntentCompletionAsync` polls or subscribes to the intent's terminal state. Once the agent reports `Active` or `Failed`, the semaphore is released, freeing a slot for the next intent in that segment.

Default `maxConcurrentPerSegment = 5`. Tunable via `operational.fleetSync.maxConcurrentPerSegment`.

### 6.2 Relay Pre-Warming

Phase 5 introduced `CacheWarm`. Phase 10 uses it heavily:

```
before enqueueing per-agent Stage intents for a (bundle, segment) pair:
  if segment is not master-segment AND relay is online AND relay does not already have version cached:
    create CacheWarm intent for the relay
    dispatch
```

The flow:

1. Dispatcher groups by `(bundleId, version, segmentId)`.
2. For each unique grouping where the segment is not the master's:
   - Send `CacheWarm` to the segment's relay (if online).
   - The CacheWarm runs in parallel with the per-agent Stage commands; the cache fills while agents start their transfers.
3. By the time an agent's `GET /content/...` arrives at the relay, the cache is warm (or filling, and the coordinator coalesces).

This is exactly the §5.3 behaviour from Phase 5, just at higher volume (potentially dozens of CacheWarm intents at window open).

### 6.3 Cross-Segment Parallelism

Each segment's queue runs independently with its own semaphore. 10 segments × 5 concurrent = up to 50 active transfers in parallel across the fleet.

The master is in the data path (per Phase 5's master-as-data-plane-gateway model), so master CPU/bandwidth needs to handle the aggregate. For 10 segments pulling at 100 Mbps each = 1 Gbps inbound to the master. The master's NIC and its NAS link need to handle this. In typical configurations (master co-located with NAS, 10 Gbps internal) it's fine.

If master saturation appears, lowering `maxConcurrentPerSegment` is the lever.

### 6.4 Intent Completion Reporting

The dispatcher tracks per-intent state via `IIntentRepository` events. When an intent reaches `Complete`, `Failed`, or `Cancelled`, the wrapping task in `SegmentDispatchQueue` completes and releases the semaphore.

For Phase 10, "completion" means the agent ack'd `Active` for the bundle version. Cooperative-hot-swap bundles do **not** appear in fleet-sync deploys (Group scope only) — fleet sync targets bundles in `Fleet` or `Capability` scope, which use `atomic-directory-swap` or `in-place`.

---

## 7. Mutual Exclusion With Sessions

### 7.1 Enable Refused When Groups Active

```
POST /api/fleet-sync-mode { enabled: true }
  if any agent has currentGroupId != null:
    return 409 { activeGroups: [...], agents: [...] }
  setEnabled(true, scheduledOffAt, source)
  return 200
```

### 7.2 Membership Refused When Mode Active

```
POST /api/membership { agentId/logicalNodeId, groupId: non-null }
  if FleetSyncMode.Enabled:
    return 409 { reason: "FleetSyncMode is active", scheduledOffAt: ... }
  ... existing logic
```

Clear-membership (groupId: null) is always allowed — operators may want to clear stragglers before enabling the window.

### 7.3 No Conflict During Disable

`POST /api/fleet-sync-mode { enabled: false }` always succeeds. Even if there are 100 fleet-sync intents in flight, they continue running. The gate only governs *new* admission, not existing work.

### 7.4 In-Flight Intents Across the Window Boundary

Scenario: window opens at 01:00. By 04:55, dispatcher has 1000 intents created, 50 in-flight, 600 already complete, 350 still Pending. Window closes at 05:00.

```
05:00 — FleetSyncMode.Enabled = false
         in-flight 50 intents: continue to completion
         Pending 350 intents: stay Pending
         no new intents created
06:30 — last in-flight intent completes
         (the 350 Pending intents are still there)
```

Next day 01:00 — window reopens. The dispatcher re-runs (§5.4 idempotency). The 350 still-Pending intents are not duplicated; they remain visible in the operator's intent list and get dispatched.

If any of them have an outdated target version (a new version was published in the meantime), they remain pointing at the old version. The dispatcher creates *additional* intents for the new version on those agents.

This is acceptable behaviour for fleet sync: outdated Pending intents will simply fail to do useful work (the agent is still at an older state); the operator can cancel them after the window if they want a clean intent list.

### 7.5 No Hard Cancel of Pending at Window End

I considered auto-cancelling Pending fleet-sync intents at window end. Decided against it because:

1. Some intents may have been *just* about to dispatch; the operator would lose work.
2. The next window picks them up; no real loss.
3. Auto-cancel is a destructive action; the architecture's principle is "no auto-cancel; operator decides" (§22 of architecture doc).

If `operational.fleetSync.stopAtWindowEnd: true` is set in site config, the dispatcher *does* cancel un-dispatched intents at window close. Default false. §16 lists this for confirmation.

---

## 8. Window Closure

At window close:

1. `FleetSyncMode.Enabled = false`, `Source = None`.
2. `SetFleetSyncMode(false)` SignalR push to all online agents.
3. `SegmentDispatchQueue` stops draining new intents from its channel (well, the channel keeps draining, but no new intents are pushed by the dispatcher).
4. The dispatcher's main scan task (if still running) sees mode=disabled and stops creating new intents.
5. In-flight semaphore slots stay held until their intents complete.
6. Operator-message info: `"Fleet sync window closed; X intents completed, Y intents in flight, Z Pending"`.

The semaphores live in memory. If master restarts, they reset to empty; queued tasks die. In-flight transfers on agents continue regardless (transfers are agent-driven once dispatched; master is just the data-plane source).

On restart with `FleetSyncMode.Enabled` still true (operator-initiated, didn't auto-off):

- Master rebuilds dispatcher queue from existing Pending intents
- Resumes throttled dispatch
- In-flight transfers continue naturally

---

## 9. Configuration

### 9.1 Site Config Additions

```json
"operational": {
  "fleetSyncWindow": "01:00-05:00",
  "fleetSync": {
    "maxConcurrentPerSegment": 5,
    "warmRelaysBeforeDispatch": true,
    "stopAtWindowEnd":          false
  }
}
```

| Field | Default | Notes |
|---|---|---|
| `fleetSyncWindow` | `""` (no schedule) | Wall-clock window in master TZ. Empty → operator-only. |
| `maxConcurrentPerSegment` | 5 | Number of concurrent transfers per segment during dispatch |
| `warmRelaysBeforeDispatch` | true | Send CacheWarm to relays before per-agent Stage commands |
| `stopAtWindowEnd` | false | Cancel un-dispatched Pending intents at window close |

The scheduler reads these from the canonical site config; values take effect on the next 60-second poll after `POST /api/config/reload`.

### 9.2 No New Agent-Side Configuration

Agents are passive recipients of the `SetFleetSyncMode` SignalR push. No new agent config.

---

## 10. SignalR Hub

### 10.1 `SetFleetSyncMode` (Master → Agent)

Per architecture doc §8.2. Phase 10 wires it.

```csharp
public sealed record SetFleetSyncModeMessage(
    bool Enabled,
    DateTimeOffset? ScheduledOffAt);

// Agent registers handler:
_conn.On<SetFleetSyncModeMessage>("SetFleetSyncMode", msg =>
{
    _agent.SetFleetSyncMode(msg.Enabled, msg.ScheduledOffAt);
    // For Phase 10, this is informational only — agents log the state change.
    // Future phases could use it (e.g. relax bandwidth limits during fleet sync).
});
```

The master broadcasts on every state change via `Clients.All`.

### 10.2 New Agents Connecting Mid-Window

When an agent connects during an active fleet-sync window, the `RegisterResponse` carries the current state. Per Phase 3, the `AgentSlice` already includes the master's view; we add the `fleetSyncMode` flag to it:

```csharp
public sealed record AgentSlice(
    ...,
    bool FleetSyncMode,            // new in Phase 10
    DateTimeOffset? FleetSyncOffAt);
```

The agent learns the mode at connect time without needing a separate `SetFleetSyncMode` send.

---

## 11. REST Endpoints

### 11.1 `POST /api/fleet-sync-mode`

Already documented in API spec §6.2. Phase 10 implements per §4.

### 11.2 `GET /api/fleet-sync-mode`

New endpoint, helpful for operator UI and external automation:

```
GET /api/fleet-sync-mode

Response (200):
{
  "enabled":             true,
  "enabledAt":           "2026-05-18T01:00:00Z",
  "scheduledOffAt":      "2026-05-18T05:00:00Z",
  "source":              "Scheduled",
  "configuredWindow":    "01:00-05:00",
  "agentsWithGroup":     0,
  "pendingFleetIntents": 350,
  "executingFleetIntents": 50,
  "completedFleetIntents": 600
}
```

The "fleet intents" counts are scoped to intents created during the current/most-recent fleet sync window. They reset when a new window opens.

### 11.3 `GET /api/fleet-sync-mode/preview`

Useful for the operator to see what *would* happen if the gate were enabled now:

```
GET /api/fleet-sync-mode/preview

Response (200):
{
  "wouldEnable":           true,
  "blockingGroups":        [],
  "wouldDispatchIntents":  423,
  "perSegment": [
    { "segmentId": "seg-A", "intentCount": 100, "bundleCount": 5 },
    { "segmentId": "seg-B", "intentCount": 80,  "bundleCount": 5 },
    ...
  ]
}
```

This is a dry-run of §5.1's logic. The operator sees the size of the planned work before committing.

---

## 12. Code Sketches

### 12.1 Scheduler

```csharp
public sealed class FleetSyncScheduler : BackgroundService
{
    private readonly ISiteConfigStore _config;
    private readonly IFleetSyncModeService _modeService;
    private readonly TimeProvider _time;
    private readonly ILogger<FleetSyncScheduler> _log;
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Catch-up on startup
        await ReconcileOnceAsync(stoppingToken);

        using var timer = new PeriodicTimer(Tick);
        while (await timer.WaitForNextTickAsync(stoppingToken))
            await ReconcileOnceAsync(stoppingToken);
    }

    private async Task ReconcileOnceAsync(CancellationToken ct)
    {
        var cfg = _config.Current.Operational?.FleetSyncWindow;
        if (string.IsNullOrEmpty(cfg)) return;

        if (!TryParseWindow(cfg, out var start, out var end))
        {
            _log.LogWarning("Invalid fleetSyncWindow format: {Window}", cfg);
            return;
        }

        var now = _time.GetLocalNow();
        var inWindow = IsWithinWindow(now, start, end);
        var state = _modeService.Current;

        if (inWindow && !state.Enabled)
        {
            var endTimestamp = ComputeNextEndInstant(now, end);
            await _modeService.TryEnableAsync(scheduledOffAt: endTimestamp, source: FleetSyncEnableSource.Scheduled, ct);
        }
        else if (!inWindow && state.Enabled && state.Source == FleetSyncEnableSource.Scheduled)
        {
            await _modeService.DisableAsync(ct);
        }
    }

    private static bool IsWithinWindow(DateTimeOffset now, TimeOnly start, TimeOnly end)
    {
        var t = TimeOnly.FromDateTime(now.LocalDateTime);
        return start <= end ? t >= start && t < end : t >= start || t < end;
    }

    private static DateTimeOffset ComputeNextEndInstant(DateTimeOffset now, TimeOnly end)
    {
        var nowTime = TimeOnly.FromDateTime(now.LocalDateTime);
        var date = now.LocalDateTime.Date;
        var endDate = end >= nowTime ? date : date.AddDays(1);
        return new DateTimeOffset(endDate + end.ToTimeSpan(), now.Offset);
    }

    // TryParseWindow omitted
}
```

### 12.2 Mode Service

```csharp
public interface IFleetSyncModeService
{
    FleetSyncModeState Current { get; }
    Task<TryEnableResult> TryEnableAsync(DateTimeOffset? scheduledOffAt, FleetSyncEnableSource source, CancellationToken ct);
    Task DisableAsync(CancellationToken ct);
    event EventHandler<FleetSyncModeChangedEventArgs>? Changed;
}

public sealed class FleetSyncModeService : IFleetSyncModeService
{
    private readonly IFleetState _fleet;
    private readonly IHubContext<SyncHub> _hub;
    private readonly ISnapshotWriter _snapshot;
    private readonly IFleetSyncDispatcher _dispatcher;
    private readonly IOperatorMessageQueue _messages;
    private readonly object _lock = new();

    public FleetSyncModeState Current { get; private set; } = new();

    public async Task<TryEnableResult> TryEnableAsync(DateTimeOffset? scheduledOffAt, FleetSyncEnableSource source, CancellationToken ct)
    {
        lock (_lock)
        {
            if (Current.Enabled) return TryEnableResult.AlreadyEnabled(Current);

            var blocking = _fleet.GetAgentsWithGroup().ToList();
            if (blocking.Count > 0)
            {
                _messages.Enqueue(OperatorMessage.Warning(
                    "Fleet sync window blocked",
                    $"Cannot enable FleetSyncMode: {blocking.Count} agents still in groups."));
                return TryEnableResult.Blocked(blocking);
            }

            Current = new FleetSyncModeState
            {
                Enabled = true,
                EnabledAt = DateTimeOffset.UtcNow,
                ScheduledOffAt = scheduledOffAt,
                Source = source
            };
        }

        _snapshot.MarkDirty();
        await _hub.Clients.All.SendAsync("SetFleetSyncMode",
            new SetFleetSyncModeMessage(true, scheduledOffAt), ct);
        Changed?.Invoke(this, new FleetSyncModeChangedEventArgs(Current));

        // Kick off the dispatcher
        _ = Task.Run(() => _dispatcher.DispatchAsync(ct));

        return TryEnableResult.Enabled(Current);
    }

    public async Task DisableAsync(CancellationToken ct)
    {
        lock (_lock)
        {
            if (!Current.Enabled) return;
            Current = new FleetSyncModeState { Enabled = false, Source = FleetSyncEnableSource.None };
        }

        _snapshot.MarkDirty();
        await _hub.Clients.All.SendAsync("SetFleetSyncMode",
            new SetFleetSyncModeMessage(false, null), ct);
        Changed?.Invoke(this, new FleetSyncModeChangedEventArgs(Current));

        _messages.Enqueue(OperatorMessage.Info(
            "Fleet sync window closed",
            $"Mode disabled. {_dispatcher.GetSummary()}"));
    }
}
```

### 12.3 Dispatcher

```csharp
public interface IFleetSyncDispatcher
{
    Task DispatchAsync(CancellationToken ct);
    FleetSyncSummary GetSummary();
}

public sealed class FleetSyncDispatcher : IFleetSyncDispatcher
{
    private readonly IBundleRegistry _bundles;
    private readonly IFleetState _fleet;
    private readonly IIntentRepository _intents;
    private readonly IIntentDispatcher _intentDispatcher;
    private readonly ISiteConfigStore _config;
    private readonly ILogger<FleetSyncDispatcher> _log;
    private readonly SegmentDispatchQueue _queue;

    public async Task DispatchAsync(CancellationToken ct)
    {
        var opts = _config.Current.Operational.FleetSync;
        _log.LogInformation("Fleet sync dispatch starting");

        // Phase 1: gather all (agent, bundle, version) tuples needing an intent
        var work = new List<DispatchUnit>();
        foreach (var bundle in await _bundles.ListAsync(ct))
        {
            if (bundle.DefaultScope.Type is not (DeploymentScopeType.Fleet or DeploymentScopeType.Capability))
                continue;
            var latest = await _bundles.GetLatestVersionAsync(bundle.BundleId, ct);
            if (latest is null) continue;

            var scopeAgents = _fleet.ResolveScope(bundle.DefaultScope);
            foreach (var agentId in scopeAgents)
            {
                var active = _fleet.GetActiveVersion(agentId, bundle.BundleId);
                if (active == latest.Version) continue;

                if (await _intents.HasPendingOrExecutingAsync(agentId, bundle.BundleId, latest.Version, ct))
                    continue;

                work.Add(new DispatchUnit(agentId, bundle.BundleId, latest.Version, _fleet.GetSegment(agentId)));
            }
        }

        _log.LogInformation("Fleet sync: {Count} intents to dispatch", work.Count);

        // Phase 2: pre-warm relays
        if (opts.WarmRelaysBeforeDispatch)
        {
            var warmKeys = work
                .Where(w => w.SegmentId is not null && _fleet.GetSegment(_config.Current.Topology.Master.AgentId) != w.SegmentId)
                .Select(w => (w.BundleId, w.Version, w.SegmentId!))
                .Distinct()
                .ToList();

            foreach (var (bid, ver, seg) in warmKeys)
            {
                var relayId = _config.Current.Topology.GetRelayForSegment(seg);
                if (relayId is null) continue;
                if (_fleet.GetPresence(relayId) != Presence.Online) continue;

                var warm = await _intents.CreateAsync(IntentRequest.CacheWarm(relayId, bid, ver), ct);
                await _intentDispatcher.DispatchAsync(warm, ct);
            }
        }

        // Phase 3: enqueue per-agent intents with throttling
        foreach (var unit in work)
        {
            var intent = await _intents.CreateAsync(
                IntentRequest.Deploy(unit.AgentId, unit.BundleId, unit.Version, IntentPriority.Background),
                ct);
            await _queue.EnqueueAsync(intent, ct);
        }

        await _queue.RunAsync(ct);
    }

    public FleetSyncSummary GetSummary()
    {
        // Aggregate intent stats for the current/most-recent window
        // (impl detail: query IIntentRepository with a time filter)
        return new FleetSyncSummary(/* ... */);
    }
}

public sealed record DispatchUnit(string AgentId, string BundleId, string Version, string? SegmentId);
```

### 12.4 Membership Guard

In `MembershipService.SetMembershipAsync` (Phase 3 §10.3), add a guard at the top:

```csharp
public async Task<MembershipResult> SetMembershipAsync(MembershipRequest req, CancellationToken ct)
{
    if (req.GroupId is not null && _fleetSyncMode.Current.Enabled)
    {
        throw new ConflictException("FleetSyncMode is active; group memberships disabled",
            new { scheduledOffAt = _fleetSyncMode.Current.ScheduledOffAt });
    }

    // ... existing logic
}
```

---

## 13. Acceptance Tests

### 13.1 Scheduler

| Test | Pass condition |
|---|---|
| Window `01:00-05:00`, master starts at 02:00 | Mode enables (catch-up) |
| Window `01:00-05:00`, current time 06:00 | Mode does not enable |
| Window crosses midnight (`23:00-05:00`), test at 00:30 | Mode enables/stays on |
| Window changes via config reload | Scheduler picks up new window on next tick |
| Empty window | Scheduler does nothing |

### 13.2 Mutual Exclusion

| Test | Pass condition |
|---|---|
| Enable while groups active | 409, list of blocking groups, mode stays off |
| Enable when no groups | 200, mode enables |
| POST /api/membership while mode enabled | 409 |
| POST /api/membership with groupId: null while enabled | Succeeds (clear allowed) |
| Disable while mode enabled | 200, mode disables |

### 13.3 Dispatcher

| Test | Pass condition |
|---|---|
| 1 fleet-scoped bundle, 10 agents missing | 10 intents created, dispatched within per-segment limits |
| Bundle already at latest on some agents | Those agents skipped; no duplicate intents |
| Pre-existing Pending intent for same (agent, bundle, version) | Not duplicated |
| Capability scope | Only agents with matching capability targeted |
| Bundle with no published version | Skipped silently |

### 13.4 Cascade Integration

| Test | Pass condition |
|---|---|
| 5 segments, fleet-scope bundle | 5 CacheWarm intents created (one per non-master segment); agents pull from warm relays |
| Relay offline | Relay's segment falls back to direct master pull (Phase 5 behaviour) |
| Master saturation under high concurrency | `maxConcurrentPerSegment` lowered; rest queue behind |

### 13.5 Window Close

| Test | Pass condition |
|---|---|
| Window closes mid-transfer | In-flight transfers complete; new Pending intents stay |
| `stopAtWindowEnd: true` | Un-dispatched Pending intents cancelled at close |
| Operator-enabled mode, scheduler tries to disable | Scheduler does not disable (source is Operator) |

### 13.6 Restart

| Test | Pass condition |
|---|---|
| Master restart mid-window | Mode persists; scheduler reconciles on startup |
| Master restart, window has just ended | Scheduler disables mode (catch-up) |
| Pending fleet-sync intents survive restart | They're in master snapshot; visible after restart |

---

## 14. Implementation Sequence

1. **`FleetSyncModeState` record** with persistence in master snapshot. Schema migration test.
2. **`IFleetSyncModeService`** core: lock-guarded state, enable/disable, blocking-groups check. Unit tests.
3. **`POST /api/fleet-sync-mode`** endpoint wired to service. HTTP tests.
4. **`GET /api/fleet-sync-mode`** endpoint with summary. Smoke test.
5. **Membership guard** in `MembershipService`. Test attempting membership during mode.
6. **`SetFleetSyncMode` SignalR push** on state change. Test that all agents receive it.
7. **AgentSlice carries `FleetSyncMode`** flag and `FleetSyncOffAt`. Agent caches it. Test the slice flow.
8. **`FleetSyncScheduler` hosted service** with 60s polling. Tests with mocked clock.
9. **Cross-midnight window handling**. Edge-case tests.
10. **`FleetSyncDispatcher`** scan logic (§5.1). Unit tests with mock bundle registry and fleet state.
11. **`SegmentDispatchQueue`** with per-segment semaphores. Integration tests with many concurrent intents.
12. **Relay pre-warming** via CacheWarm. Tests verify CacheWarm intents created for non-master segments.
13. **`GET /api/fleet-sync-mode/preview`** dry-run endpoint. Tests.
14. **Window-close behaviour**: in-flight continuation, optional `stopAtWindowEnd`. Tests.
15. **Restart reconciliation**: scheduler catch-up on startup. Integration test.
16. **Operator UI**: banner showing "Fleet Sync Active" with progress.
17. **End-to-end acceptance tests** (§13).

After step 17, Phase 10 is complete.

---

## 15. Operator UI

The Phase 5 UI gains a top banner when `FleetSyncMode.Enabled == true`:

```
┌─────────────────────────────────────────────────────────────────────────────┐
│ ⚙ FLEET SYNC ACTIVE — until 05:00:00  (Scheduled)                          │
│   Pending: 350    Executing: 50    Complete: 600    Failed: 2              │
└─────────────────────────────────────────────────────────────────────────────┘
```

The fleet table gets a column showing intent priority (`Background` shows muted, `Normal`/`High` show colored). A new pane "Fleet Sync Progress" lists per-segment dispatch state:

```
Segment    Pending  Executing  Complete  Failed
seg-A      40       5           50        0
seg-B      30       5           45        0
seg-C      80       5           55        2
master     0        0           0         0
```

Polled at the same 5s interval as the rest of the UI.

---

## 16. Open Questions for Implementation

A few decisions:

- **`maxConcurrentPerSegment` default of 5**: tuned for typical 100 Mbps inter-segment links. For 1 Gbps, raise to 10+. For 10 Mbps, lower to 2. My default: 5; tell me if you'd prefer different.

- **`stopAtWindowEnd` default of false**: I've kept Pending intents alive across windows so they get picked up next night. Some operators prefer a clean slate each night. Confirm.

- **One-shot scan per enable**: dispatcher scans bundles once when mode enables. If a new version is published mid-window, it's not picked up. Alternative: periodic re-scan every N minutes during a window. Implementation cost is small. My default: one-shot for simplicity. Confirm.

- **Auto-clearing group membership at window start**: the architecture refuses to enable if groups are active. An alternative is to auto-clear memberships (force-disconnect sessions) on enable. I've gone with refuse — operator must clear first. The current behaviour is safer (no surprise session termination). Confirm.

- **Operator-enabled mode persisting past window end**: if operator enables at 22:00 and scheduled window is 01:00-05:00, operator-enabled mode stays on past 05:00. Until operator manually turns it off. Confirm this is the right behaviour, vs. respecting the scheduled window boundary regardless of source.

- **`Background` priority effect**: in Phase 10 it's informational only (intent metadata). Tell me if you'd want runtime effect (e.g. agents process Background intents after Normal-priority intents on the same agent). Implementation requires agent's runner to use a priority queue.

- **DST handling**: I've described that the 60s polling adapts gracefully. If you have specific test cases for DST transitions (spring forward, fall back), include them in the test plan. Confirm OK.

These are minor; flag preferences and the build can proceed.
