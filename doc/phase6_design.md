# Phase 6 Detailed Design
## Cooperative Safe-Window Activation

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–5 Designs*
*Targets `Phase 6` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 6 Adds On Top of Phase 5

Phase 5 finished the data-plane cascade: bundles transfer reliably from NAS through master through relays to agents, regardless of how big the fleet is. Phase 6 introduces *when* the activation actually happens — under app control, with the master arbitrating across multiple logical nodes that share an agent.

Deliverables:

1. **`POST /api/safe-window` endpoint** — the consuming app declares whether a given `logicalNodeId` is currently using a given bundle.
2. **AND-fan-in semantics on the master** — when N logical nodes share one agent, the agent's swap is gated on *all* of them reporting safe.
3. **`SignalSafeWindow` SignalR push (master → agent)** — fires the moment the AND becomes true while the agent is in `AwaitingSafeWindow` for that bundle.
4. **`AwaitingSafeWindow` agent state** — a real state in the per-bundle state machine, entered when the activation mode is `cooperative-hot-swap`.
5. **`GET /api/safe-window/pending`** — lets the app discover which bundles on a given logical node are currently waiting on a safe-window signal.
6. **Operator UI panel** showing per-(logicalNode, bundle) window flags and AND-eligibility per agent.

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Chunked huge-file transfer with parallel chunks | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit, coordinated activation across many agents | Phase 9 |
| Fleet sync window scheduler | Phase 10 |
| Garbage collection beyond Phase 5 relay-cache GC | Phase 11 |

Phase 6 does **not** introduce coordinated multi-agent activation (that's Phase 9). The activation gate here is *per agent* (with multiple logical nodes), not *across* agents.

### 1.3 Definition of Done

After Phase 6 an operator can:

- Publish a bundle with `activation.mode: "cooperative-hot-swap"` and deploy it to agents
- See affected agents reach `AwaitingSafeWindow` rather than activating immediately
- Have the app post `windowOpen: true` for each logical node and watch the master fire `SignalSafeWindow` to the agent at the exact moment the AND becomes true
- Observe that an agent with two logical nodes (42, 43) won't swap until *both* report safe
- See the operator UI list the pending safe-window intents and identify which logical nodes are still holding back the AND
- Have an in-flight `AwaitingSafeWindow` intent survive both master and agent restarts

---

## 2. Cooperative Hot-Swap Flow

The full sequence for a bundle declared with `activation.mode: "cooperative-hot-swap"`:

```
                                                       ┌────────────────────────────────────────┐
                                                       │  preconditions                         │
                                                       │  • bundle X v43 published              │
                                                       │  • agent SIM-03 hosts logical nodes 42,43│
                                                       │  • manifest.activation.mode = coop      │
                                                       └────────────────────────────────────────┘

  Operator                Master                                Agent SIM-03                App (LN 42)    App (LN 43)
     │                       │                                       │                          │              │
     │ POST /api/deploy      │                                       │                          │              │
     │──────────────────────>│                                       │                          │              │
     │                       │ create Deploy intent                  │                          │              │
     │                       │ ReceiveCommand(Stage, X, v43) ───────>│                          │              │
     │                       │                                       │ Queued → Transferring →  │              │
     │                       │                                       │   Transferred → Verifying│              │
     │                       │                                       │   → Staged → ReadyToActivate            │
     │                       │ ReceiveCommand(Activate, X, v43) ────>│                          │              │
     │                       │                                       │ inspect manifest.mode    │              │
     │                       │                                       │   → cooperative-hot-swap │              │
     │                       │                                       │ ReadyToActivate →        │              │
     │                       │                                       │   AwaitingSafeWindow     │              │
     │                       │<── ReportStatus(X, AwaitingSafeWindow)│                          │              │
     │                       │ update master state                   │                          │              │
     │                       │   _awaiting[(SIM-03, X)] = true       │                          │              │
     │                       │ AND check                             │                          │              │
     │                       │   flags(42,X) = false (unreported)    │                          │              │
     │                       │   flags(43,X) = false (unreported)    │                          │              │
     │                       │   → AND = false; no signal sent yet   │                          │              │
     │                       │                                       │                          │              │
     │                       │                                       │ (app discovers pending via polling)     │
     │                       │                                       │                          │ GET /api/safe-window/pending?logicalNodeId=42
     │                       │<──────────────────────────────────────────────────────────────── │              │
     │                       │ response: pending = [{X, v43}]        │                          │              │
     │                       │                                       │                          │              │
     │                       │                                       │ (app finishes using X on LN 42)         │
     │                       │                                       │                          │              │
     │                       │ POST /api/safe-window                                            │              │
     │                       │   { LN: 42, bundle: X, windowOpen: true }                        │              │
     │                       │<───────────────────────────────────────────────────────────────  │              │
     │                       │ flags(42,X) = true                    │                          │              │
     │                       │ AND check: flags(43,X) still false    │                          │              │
     │                       │   → AND = false; respond with reason  │                          │              │
     │                       │ response: agentSwapEligible=false, reason="LN 43 has windowOpen=false"
     │                       │ ──────────────────────────────────────────────────────────────── │              │
     │                       │                                                                                 │
     │                       │ POST /api/safe-window                                                           │
     │                       │   { LN: 43, bundle: X, windowOpen: true }                                       │
     │                       │<──────────────────────────────────────────────────────────────────────────────  │
     │                       │ flags(43,X) = true                    │                                         │
     │                       │ AND check: both true → AND = true     │                                         │
     │                       │ SignalSafeWindow(X, true) ───────────>│                                         │
     │                       │ response: agentSwapEligible=true      │                                         │
     │                       │ ──────────────────────────────────────────────────────────────────────────────> │
     │                       │                                       │ AwaitingSafeWindow →     │              │
     │                       │                                       │   Activating             │              │
     │                       │                                       │ atomic junction repoint  │              │
     │                       │                                       │ Activating → Active      │              │
     │                       │<── ReportStatus(X, Active, v43)       │                          │              │
     │                       │ _awaiting[(SIM-03, X)] = false        │                          │              │
     │                       │ AckCommand(Activate, Complete)        │                          │              │
     │                       │ intent → Complete                     │                          │              │
     │                       │                                       │                          │              │
     │                       │ (next time apps want to swap a new version, they re-signal)      │              │
```

Key invariants in this flow:

- The `SignalSafeWindow` from master to agent is sent **at most once per activation**, the moment the AND becomes true.
- The agent only acts on `SignalSafeWindow(true)`. A subsequent `SignalSafeWindow(false)` after activation has begun is ignored — atomic swap is fast (junction repoint, milliseconds), and races between signal-true and agent action are accepted.
- After activation completes, the per-(logicalNode, bundle) window flags are **not reset**. The flags represent the app's *current* usage view, not a per-activation token.

---

## 3. Safe-Window Model

### 3.1 Level-Triggered State

The safe-window flag for `(logicalNodeId, bundleId)` is a level-triggered boolean reflecting the app's current view: "logical node N is **not** currently using bundle B, so a swap is safe right now."

- `true` ≈ safe to swap
- `false` ≈ in use, do not swap
- *(unreported)* ≈ treated as `false` for AND purposes

The app's job is to keep this flag accurate. The pattern is the same as a watchdog: the app continuously asserts its state. Master acts on the AND whenever conditions warrant.

App responsibilities (out-of-scope for the sync system, but worth noting):

| App event | Signal to send |
|---|---|
| App starts up | `windowOpen: true` for all bundles it isn't currently using |
| App begins using bundle B on LN N | `windowOpen: false` for `(N, B)` |
| App finishes using bundle B on LN N (between scenarios, end of session, idle) | `windowOpen: true` for `(N, B)` |
| Periodic heartbeat (optional but recommended) | re-signal current state for all `(N, B)` pairs |

The heartbeat matters for master restarts: master holds the flag map in memory only (see §3.3). After a master restart, the app's next heartbeat restores the map.

### 3.2 Identity Resolution Reminder

Per Phase 3, the app speaks `logicalNodeId`. Master resolves to `agentId` via the site-config mapping (`topology.agents[].logicalNodeIds`). All AND-checks run over the set of logical nodes mapped to a given agent.

If a `logicalNodeId` posts a safe-window flag but isn't in site config (no resolution), the master returns 404. The flag is not recorded.

### 3.3 Master State: Ephemeral

Master maintains two in-memory tables:

```csharp
// (logicalNodeId, bundleId) → bool
ConcurrentDictionary<(int, string), bool> _windowFlags;

// (agentId, bundleId) → bool: is the agent in AwaitingSafeWindow for this bundle?
ConcurrentDictionary<(string, string), bool> _agentAwaiting;
```

Neither is persisted in the master snapshot. Rationale:

- `_windowFlags` reflects the app's *current* view. After master restart, master cannot know what the app currently thinks — the app must re-assert. Persisting stale flags could mistakenly green-light a swap when the app's actual state has changed.
- `_agentAwaiting` is rebuilt from agent state reports on reconnect. Each agent reports its current per-bundle state including `AwaitingSafeWindow`; master populates the table.

The persisted `Intent` (which carries the `AwaitingSafeWindow` activation request) survives restart in the snapshot, so the operator-visible "what's pending" view doesn't lose its records. The ephemeral tables are just the runtime accelerators on top.

### 3.4 Activation Modes Recap

From the manifest's `activation.mode`:

| Mode | Used by | Safe-window? |
|---|---|---|
| `atomic-directory-swap` | RuntimeAsset, Config, Dataset bundles where app tolerates abrupt swap | No |
| `in-place` | ChunkedHugeFile bundles where overwrite is OK | No |
| `cooperative-hot-swap` | RuntimeAsset bundles where app needs an idle window | **Yes** |

Phase 6 makes `cooperative-hot-swap` real. The other two activation modes behave identically to Phase 4.

---

## 4. Master-Side Coordination

### 4.1 SafeWindowCoordinator

The new component on the master:

```csharp
public interface ISafeWindowCoordinator
{
    Task<SafeWindowResult> SetWindowAsync(int logicalNodeId, string bundleId, bool open, CancellationToken ct);
    Task NotifyAwaitingAsync(string agentId, string bundleId, CancellationToken ct);
    Task NotifyNotAwaitingAsync(string agentId, string bundleId, CancellationToken ct);
    SafeWindowSnapshot GetSnapshot();
}

public sealed record SafeWindowResult(
    string AgentId,
    bool AgentSwapEligible,
    string? AgentSwapEligibleReason,
    bool SignalSent);

public sealed record SafeWindowSnapshot(
    IReadOnlyDictionary<(int, string), bool> WindowFlags,
    IReadOnlyDictionary<(string, string), bool> AgentAwaiting);
```

### 4.2 Implementation

```csharp
public sealed class SafeWindowCoordinator : ISafeWindowCoordinator
{
    private readonly IIdentityResolver _identity;
    private readonly IHubContext<SyncHub> _hub;
    private readonly IFleetState _fleet;
    private readonly ConcurrentDictionary<(int, string), bool> _windowFlags = new();
    private readonly ConcurrentDictionary<(string, string), bool> _agentAwaiting = new();
    private readonly ILogger<SafeWindowCoordinator> _log;

    public async Task<SafeWindowResult> SetWindowAsync(int logicalNodeId, string bundleId, bool open, CancellationToken ct)
    {
        var agentId = _identity.ResolveAgentId(logicalNodeId)
            ?? throw new NotFoundException($"Unknown logicalNodeId {logicalNodeId}");

        _windowFlags[(logicalNodeId, bundleId)] = open;

        var (allOpen, blockingNodes) = ComputeAnd(agentId, bundleId);
        var signalSent = false;

        if (_agentAwaiting.GetValueOrDefault((agentId, bundleId), false) && allOpen)
        {
            await SendSignalAsync(agentId, bundleId, windowOpen: true, ct);
            signalSent = true;
            _log.LogInformation("SignalSafeWindow sent: {AgentId}/{BundleId}", agentId, bundleId);
        }

        var reason = allOpen ? null
            : $"Blocked by logicalNodes [{string.Join(',', blockingNodes)}] (windowOpen=false or unreported)";

        return new SafeWindowResult(agentId, allOpen, reason, signalSent);
    }

    public async Task NotifyAwaitingAsync(string agentId, string bundleId, CancellationToken ct)
    {
        _agentAwaiting[(agentId, bundleId)] = true;

        var (allOpen, _) = ComputeAnd(agentId, bundleId);
        if (allOpen)
        {
            await SendSignalAsync(agentId, bundleId, windowOpen: true, ct);
            _log.LogInformation("SignalSafeWindow sent on Awaiting: {AgentId}/{BundleId}", agentId, bundleId);
        }
    }

    public Task NotifyNotAwaitingAsync(string agentId, string bundleId, CancellationToken ct)
    {
        _agentAwaiting[(agentId, bundleId)] = false;
        return Task.CompletedTask;
    }

    private (bool AllOpen, List<int> Blocking) ComputeAnd(string agentId, string bundleId)
    {
        var logicalNodes = _identity.GetLogicalNodes(agentId);
        var blocking = new List<int>();

        foreach (var ln in logicalNodes)
        {
            if (!_windowFlags.GetValueOrDefault((ln, bundleId), false))
                blocking.Add(ln);
        }
        return (blocking.Count == 0, blocking);
    }

    private async Task SendSignalAsync(string agentId, string bundleId, bool windowOpen, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(agentId);
        if (connId is null) return;            // agent offline; signal will be re-evaluated on Register

        var msg = new SignalSafeWindowMessage(bundleId, windowOpen);
        await _hub.Clients.Client(connId).SendAsync("SignalSafeWindow", msg, ct);
    }

    public SafeWindowSnapshot GetSnapshot() =>
        new(new ReadOnlyDictionary<(int, string), bool>(_windowFlags.ToDictionary(kv => kv.Key, kv => kv.Value)),
            new ReadOnlyDictionary<(string, string), bool>(_agentAwaiting.ToDictionary(kv => kv.Key, kv => kv.Value)));
}
```

### 4.3 Wiring Points

`SafeWindowCoordinator` is called from:

- **`POST /api/safe-window` endpoint** — calls `SetWindowAsync` on every request.
- **`SyncHub.ReportStatus`** — when the agent reports `BundleState.AwaitingSafeWindow`, calls `NotifyAwaitingAsync`. When the agent reports any other state, calls `NotifyNotAwaitingAsync`.
- **`SyncHub.OnConnectedAsync` (Register)** — after Register, the master iterates over the agent's `currentVersions[]` and calls Notify based on per-bundle state.

This last point matters for master restarts: the master rebuilds `_agentAwaiting` from agent state reports.

### 4.4 What Happens On Master Restart

```
Master restarts.
  _windowFlags = empty
  _agentAwaiting = empty
  Intents persist via snapshot (including any Activate intents in Executing state with
  agent state AwaitingSafeWindow).

Agents reconnect, call Register:
  Agent SIM-03's Register payload includes (X, AwaitingSafeWindow, v43).
  Master calls SafeWindowCoordinator.NotifyAwaitingAsync(SIM-03, X).
  _agentAwaiting now has (SIM-03, X) = true.
  ComputeAnd returns false because _windowFlags is empty.
  No signal sent yet.

App heartbeats:
  POST /api/safe-window for each (logicalNode, bundle) it's currently safe on.
  _windowFlags repopulates.
  When AND becomes true for any (agentId, bundleId) where _agentAwaiting is true,
  the signal fires.
```

The continuity hinges on the app's heartbeat. If the app *only* signals on state changes (edge-triggered), an app that has already signaled `true` before the master restart will leave the master in a state where the agent waits indefinitely. Hence the recommendation in §3.1: **periodic heartbeats are recommended**, not just edge-triggered signals.

---

## 5. AND Semantics — Edge Cases

### 5.1 Agent With No Logical Nodes

Some agents (master, relays) have empty `logicalNodeIds`. They never receive cooperative-hot-swap bundles in normal operation (the master and relay agents don't run the consuming app workload).

If for some reason an agent with zero logical nodes does receive a cooperative-hot-swap bundle, the AND over an empty set is *vacuously true*. The master sends `SignalSafeWindow(true)` immediately on `NotifyAwaitingAsync`. This is intentional: no logical nodes can object, so no gating is needed.

### 5.2 Single Logical Node

The common case. AND over `{42}` is just `_windowFlags[(42, X)]`. No surprise.

### 5.3 Multiple Logical Nodes — All Report

Agent has `[42, 43, 44]`. Each app process posts independently. Master collects three flags. AND fires only when all three are `true`.

### 5.4 Multiple Logical Nodes — One Never Reports

If logical node 44 never sends a `POST /api/safe-window`, the AND stays `false` forever. The intent ages, eventually crosses `staleAfter`, and an operator warning is written to the message queue.

The operator may:
- Investigate why LN 44's app isn't signaling (it might be down, in a long-running scenario, etc.)
- Cancel the activation intent (`DELETE /api/intents/{id}`) — agent moves back to `ReadyToActivate` for the next Activate command
- Adjust the deployment (e.g. remove LN 44 from the agent's logical nodes if it shouldn't have been there)

There is no auto-cancellation. The architecture's principle (no hard deadlines) holds.

### 5.5 Concurrent Safe-Window POSTs

Two apps post simultaneously for the same agent's logical nodes. The `ConcurrentDictionary` updates are atomic; AND is recomputed under each request. If both flags flip to `true` very close in time, both compute AND as `true`, both attempt to send the signal. The agent is idempotent — receiving two `SignalSafeWindow(true)` for the same bundle is a no-op on the second.

A more subtle race: between the first AND-true computation and the signal dispatch, the SignalR hub queues the message. If a second request arrives during this window and also fires, two messages reach the agent. The agent's state machine ignores the second (it has already started activating). No harm.

### 5.6 Bundle Has No Open Intent

If the app posts `{ LN: 42, bundle: X, windowOpen: true }` but no Activate intent for bundle X exists on any agent, the flag is recorded but no signal fires. Future activation will benefit from the pre-set flag. Idempotent.

### 5.7 What If Window Flips False After Signal Sent But Before Activation Completes?

App says `(42, X, true)`. Master sends signal. Agent starts activating. App now says `(42, X, false)`.

Master receives the new flag. Recomputes AND (now false). But `_agentAwaiting[(SIM-03, X)]` was already cleared (agent moved past `AwaitingSafeWindow`).

Master action: nothing. The signal was already sent and consumed. Activation is in flight and completes. After activation, the agent reports `Active`, and `_agentAwaiting[(SIM-03, X)] = false` is reaffirmed.

The race is accepted. The activation is atomic (junction repoint = milliseconds); the app's window between "I'm idle" and "I'm not idle" is much longer in practice, and the swap completes within the idle period.

### 5.8 Mode Mismatch

Two scenarios:

1. **Bundle declared `cooperative-hot-swap` but the app never signals.** The intent waits indefinitely (modulo staleness warning). This is the normal operating condition for a bundle that wasn't intended for this mode but got published with it accidentally. Operator cancels the intent.

2. **Bundle declared `atomic-directory-swap` but app *does* signal.** The signal is recorded in `_windowFlags`. It has no effect because the agent's activation path skips `AwaitingSafeWindow` for non-cooperative modes. The flag persists harmlessly.

---

## 6. Agent State Machine Updates

### 6.1 New State: `AwaitingSafeWindow`

The Phase 4 state machine's `Activating` step now branches by mode:

```
         ┌────────────────┐
         │ReadyToActivate │
         └────────┬───────┘
                  │ ReceiveCommand(Activate, X, v43)
                  │ inspect manifest.activation.mode
                  ▼
            ┌─────────┐
            │  mode?  │
            └────┬────┘
   cooperative-hot-swap │  atomic-directory-swap / in-place
                  ▼               ▼
   ┌──────────────────────┐  ┌──────────┐
   │  AwaitingSafeWindow  │  │Activating│
   └──────┬───────────────┘  └────┬─────┘
          │                       │
          │ SignalSafeWindow(true)│
          ▼                       ▼
       ┌──────────┐            ┌──────┐
       │Activating│ ─────────> │Active│
       └──────────┘            └──────┘
```

### 6.2 New Transition Triggers

| From | To | Trigger |
|---|---|---|
| `ReadyToActivate` | `AwaitingSafeWindow` | `ReceiveCommand(Activate)` + manifest mode == `cooperative-hot-swap` |
| `AwaitingSafeWindow` | `Activating` | `SignalSafeWindow(bundleId, windowOpen=true)` received |
| `AwaitingSafeWindow` | `ReadyToActivate` | `ReceiveCommand(Cancel)` for the current Activate intent (operator-initiated) |
| `AwaitingSafeWindow` | unchanged | `SignalSafeWindow(bundleId, windowOpen=false)` received (no-op, log only) |

### 6.3 Agent-Side Code Changes

`StateMachineRunner` gains:

```csharp
private async Task HandleActivateAsync(Command cmd, CancellationToken ct)
{
    var state = await _db.GetBundleStateAsync(cmd.BundleId!, ct);
    if (state.State != BundleState.ReadyToActivate)
    {
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed,
            $"Cannot activate from state {state.State}"));
        return;
    }

    var manifest = await ReadManifestAsync(cmd, ct);

    if (manifest.Activation.Mode == ActivationMode.CooperativeHotSwap)
    {
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.AwaitingSafeWindow, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.AwaitingSafeWindow, cmd.Version);
        // Don't Ack yet. The intent stays Executing; we Ack when we actually activate.
        // Record the pending command so we can resume on a signal.
        await _db.RecordPendingActivateAsync(cmd.CommandId, cmd.BundleId!, cmd.Version!, ct);
        return;
    }

    // Phase 4 non-cooperative path
    await PerformActivationAsync(cmd, ct);
}

public async Task SignalSafeWindowAsync(string bundleId, bool windowOpen, CancellationToken ct)
{
    if (!windowOpen) return;  // we only act on true

    var pending = await _db.GetPendingActivateAsync(bundleId, ct);
    if (pending is null) return;  // not awaiting

    var cmd = pending.Command;
    await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Activating, cmd.Version, ct);
    await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Activating, cmd.Version);

    await PerformActivationAsync(cmd, ct);
}

private async Task PerformActivationAsync(Command cmd, CancellationToken ct)
{
    var result = await _activator.ActivateAsync(cmd.BundleId!, cmd.Version!, ct);

    if (result.Success)
    {
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Active, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Active, cmd.Version);
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
    }
    else
    {
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.ActivationFailed, cmd.Version, ct);
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, result.ErrorDetail));
    }
    await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
}
```

### 6.4 New SQLite Table

```sql
CREATE TABLE PendingActivate (
    BundleId   TEXT PRIMARY KEY,
    Version    TEXT NOT NULL,
    CommandId  TEXT NOT NULL,
    EnteredAt  TEXT NOT NULL
);
```

One row per bundle currently in `AwaitingSafeWindow`. Cleared when the agent transitions out (to `Activating` on signal, or to `ReadyToActivate` on cancel).

### 6.5 Agent Restart Behaviour

```
Agent restarts.
  Load agent.db.
  BundleState shows X = AwaitingSafeWindow.
  PendingActivate has row (X, v43, commandId-X).

Agent connects, calls Register:
  currentVersions[] includes (X, AwaitingSafeWindow, v43).
  Master receives Register; Notify SafeWindowCoordinator that SIM-03 is awaiting X.
  SafeWindowCoordinator re-evaluates AND, sends signal if appropriate.

If AND was already true and master had previously sent signal:
  The previous signal was lost (agent had crashed mid-signal).
  Re-evaluation triggers a new send.
  Agent receives, transitions to Activating, activates, reports Active.

If AND is false:
  Agent waits as before. App must continue signaling.
```

The agent's `SignalSafeWindow` handler is idempotent: receiving the signal when not in `AwaitingSafeWindow` is a no-op.

---

## 7. SignalR Hub Additions

### 7.1 New Method: `SignalSafeWindow` (Master → Agent)

```csharp
public sealed record SignalSafeWindowMessage(
    string BundleId,
    bool WindowOpen);
```

Agent registers handler:

```csharp
_conn.On<SignalSafeWindowMessage>("SignalSafeWindow", async msg =>
{
    await _runner.SignalSafeWindowAsync(msg.BundleId, msg.WindowOpen, CancellationToken.None);
});
```

Master sends via `IHubContext<SyncHub>.Clients.Client(connId).SendAsync("SignalSafeWindow", msg)`.

### 7.2 Updated `ReportStatus` Wiring

When `ReportStatus` arrives on the hub:

```csharp
public async Task ReportStatus(StatusReport report)
{
    var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
    if (agentId is null) return;

    _fleet.UpdateBundleStatus(agentId, report);

    // Phase 6 addition: hook into safe-window coordinator
    if (report.State == BundleState.AwaitingSafeWindow)
        await _safeWindow.NotifyAwaitingAsync(agentId, report.BundleId, Context.ConnectionAborted);
    else
        await _safeWindow.NotifyNotAwaitingAsync(agentId, report.BundleId, Context.ConnectionAborted);
}
```

### 7.3 Updated `Register` Handler

After Register processes replayed commands, it also primes the safe-window coordinator:

```csharp
public async Task<RegisterResponse> Register(RegisterRequest req)
{
    // ... Phase 5 register logic ...

    foreach (var iv in req.CurrentVersions)
    {
        if (iv.State == BundleState.AwaitingSafeWindow)
            await _safeWindow.NotifyAwaitingAsync(req.AgentId, iv.BundleId, Context.ConnectionAborted);
    }

    // ... return slice and replayed commands ...
}
```

---

## 8. REST Endpoints

### 8.1 `POST /api/safe-window`

Per the API spec §9.1. Phase 6 implements it.

Request:
```json
{
  "logicalNodeId": 42,
  "bundleId":      "TerrainTextures",
  "windowOpen":    true
}
```

Response (`200 OK`):
```json
{
  "logicalNodeId":            42,
  "bundleId":                 "TerrainTextures",
  "windowOpen":               true,
  "agentId":                  "SIM-03",
  "agentSwapEligible":        false,
  "agentSwapEligibleReason":  "Blocked by logicalNodes [43] (windowOpen=false or unreported)",
  "signalSent":               false
}
```

`signalSent` is a new field, useful for debugging. `true` indicates the master fired `SignalSafeWindow` in response to this call (vs. just recording state).

Errors:
- `404` — unknown `logicalNodeId`
- `400` — malformed body

### 8.2 `GET /api/safe-window/pending`

New endpoint for the app to discover pending bundle activations on its logical nodes.

Query parameters:
- `logicalNodeId` (required) — int

Response (`200 OK`):
```json
{
  "logicalNodeId":  42,
  "agentId":        "SIM-03",
  "pending": [
    {
      "bundleId":          "TerrainTextures",
      "version":           "v43",
      "manifestActivationMode": "cooperative-hot-swap",
      "enteredAwaitingAt": "2026-05-17T10:00:00Z",
      "stalenessSeconds":  234,
      "currentWindowFlags": {
        "42": true,
        "43": false
      },
      "agentSwapEligible": false
    }
  ]
}
```

`currentWindowFlags` shows all logical nodes mapped to this agent and their reported flags for this bundle. Lets the app see whether it's the one blocking the swap.

Errors:
- `404` — unknown `logicalNodeId`

### 8.3 `GET /api/safe-window/status`

New endpoint, primarily for the operator UI. Returns the full master-side coordinator state:

Response:
```json
{
  "asOf":  "2026-05-17T10:05:00Z",
  "agents": [
    {
      "agentId":        "SIM-03",
      "logicalNodeIds": [42, 43],
      "awaiting": [
        {
          "bundleId":          "TerrainTextures",
          "version":           "v43",
          "windowFlags":       { "42": true, "43": false },
          "agentSwapEligible": false,
          "enteredAwaitingAt": "2026-05-17T10:00:00Z"
        }
      ]
    }
  ]
}
```

Operator-facing; not designed for app polling. The per-(logicalNode) pending endpoint is the app's interface.

---

## 9. Operator UI Updates

The Phase 5 UI gains a "Safe-Window Activity" panel listing every (agent, bundle) currently in `AwaitingSafeWindow`:

```
Safe-Window Activity                                          [Updated 10:05:12]

Agent      Bundle             Version    Entered    Stale   Blocking LN
SIM-03     TerrainTextures    v43        10:00:00   5 min    43 (windowOpen=false)
SIM-07     AITables           v18        09:55:00  10 min    81, 82 (unreported)
```

"Stale" turns red after the bundle's `staleAfter` threshold. Operator can click an entry to see all logical-node flags.

The panel is fed by `GET /api/safe-window/status` polled at the same 5s interval as the rest of the UI.

---

## 10. Acceptance Tests

### 10.1 Single-Logical-Node Cases

| Test | Pass condition |
|---|---|
| Agent has 1 logical node; app posts windowOpen=true after AwaitingSafeWindow | SignalSafeWindow fires immediately; agent activates |
| App posts windowOpen=true *before* Activate command issued | Flag recorded; no signal fires; when Activate later arrives, agent goes from ReadyToActivate to Activating directly via the AwaitingSafeWindow → signal path |
| App posts windowOpen=false then true | Only true triggers signal |
| App posts windowOpen=true twice | Idempotent; signal fires once (per AwaitingSafeWindow entry) |
| App posts for unknown logicalNodeId | 404 |
| App posts for unknown bundleId (not registered) | 200 with flag recorded; no harm |
| Cooperative bundle deploys; app never signals | Intent stays in AwaitingSafeWindow; staleness warning appears after configured threshold |

### 10.2 Multi-Logical-Node AND Cases

| Test | Pass condition |
|---|---|
| Agent has 2 logical nodes; one app posts true | response.agentSwapEligible=false; reason names the other LN; no signal fires |
| Both apps post true (close in time) | One signal fires after both flags set |
| Both apps post true; intent reaches AwaitingSafeWindow last | Signal fires on Register/NotifyAwaiting (master sees flags ready) |
| One app posts true, second posts false, third resumes true | Signal fires only after final flag flip |
| Three logical nodes; only two of three apps report | Intent stays in AwaitingSafeWindow |
| Agent with 0 logical nodes receives cooperative bundle | AND vacuously true; signal fires immediately |

### 10.3 State Machine

| Test | Pass condition |
|---|---|
| atomic-directory-swap bundle on cooperative-capable agent | Activates immediately; AwaitingSafeWindow never entered |
| in-place bundle on cooperative-capable agent | Activates immediately |
| Cancel intent while in AwaitingSafeWindow | Agent returns to ReadyToActivate; intent marked Cancelled |
| Two cooperative bundles pending on same agent | Each gates independently on its own bundle's flags |

### 10.4 Restart Cases

| Test | Pass condition |
|---|---|
| Agent restart while in AwaitingSafeWindow | After restart, Register reports state; master re-evaluates AND; if true, signal fires |
| Master restart while agent in AwaitingSafeWindow | After master restart and agent reconnect, master needs app to re-signal (heartbeat); AND eventually resolves |
| Master restart with app heartbeating | App's heartbeat after restart restores _windowFlags; signal fires when AND becomes true |
| Signal lost (race: master sent, agent crashed before applying) | After agent restart, NotifyAwaiting fires again on Register, signal re-sent, activation proceeds |

### 10.5 Endpoints

| Test | Pass condition |
|---|---|
| GET /api/safe-window/pending for LN with no pending | Empty pending array, 200 |
| GET /api/safe-window/pending for LN with one pending | Returns the pending entry with current flags |
| GET /api/safe-window/status full snapshot | Shows all agents in AwaitingSafeWindow |
| POST /api/safe-window stress: 100 concurrent flag flips | All requests succeed; no lost updates; final state consistent |

### 10.6 Stale Intent Behaviour

| Test | Pass condition |
|---|---|
| Intent in AwaitingSafeWindow for longer than staleAfter | Warning written to operator message queue; intent not cancelled |
| Operator dismisses warning, intent still pending | Warning does not re-emit unless something material changes |

---

## 11. Implementation Sequence

1. **`SafeWindowCoordinator` core** — in-memory flag and awaiting maps, AND computation, snapshot accessor. Unit tests for each method.
2. **`ISafeWindowCoordinator` DI wiring**; singleton on the master.
3. **`POST /api/safe-window` endpoint** wired to coordinator. HTTP-level tests.
4. **`GET /api/safe-window/pending` endpoint** — query existing intents joined with coordinator state.
5. **`GET /api/safe-window/status` endpoint** for operator UI.
6. **`SignalSafeWindowMessage` DTO** and SignalR send path on master. Test by mocking hub.
7. **Hub `Register` handler primes coordinator** from agent's reported state. Test with simulated agents.
8. **Hub `ReportStatus` handler updates coordinator** on AwaitingSafeWindow / non-AwaitingSafeWindow transitions.
9. **Agent: `PendingActivate` SQLite table** with DAL.
10. **Agent: `StateMachineRunner` cooperative-hot-swap branch** in HandleActivate. Tests for the three activation modes.
11. **Agent: `SignalSafeWindowAsync` handler** in runner; idempotent on no-pending-activate. Tests.
12. **Agent: SignalR client `On<SignalSafeWindowMessage>` registration**. End-to-end test against master.
13. **End-to-end single-logical-node cooperative deploy**. Acceptance test §10.1.
14. **Two-logical-node cases** (acceptance §10.2).
15. **Master and agent restart resilience tests** (§10.4).
16. **Operator UI panel** for Safe-Window Activity, polling `/api/safe-window/status`.
17. **Stale intent warning generation** — periodic task on master checks each AwaitingSafeWindow intent against its category's `staleAfter`; emits warning once per crossing.

After step 17, Phase 6 is complete. Phase 7 (chunked huge-file transfer) is independent and can start in parallel.

---

## 12. Open Questions for Implementation

A few small decisions:

- **`_windowFlags` persistence**: I chose ephemeral (cleared on master restart, re-populated by app heartbeats). Tell me if you'd prefer persisting in the snapshot so a master restart doesn't require app re-signaling. The trade-off is staleness risk vs. app burden. My default is ephemeral.

- **Periodic app heartbeats — what's the expected cadence?** Phase 6 doesn't specify this on the app side; it's the app's policy. For documentation, a reasonable default is "re-signal every 30 seconds for any flag currently `true`". Tell me if you'd want the master to write a recommendation into the operator runbook or even validate cadence (e.g. warn if a flag hasn't been refreshed in 5 minutes).

- **`SignalSafeWindow(false)` from master**: I've defined the master as never sending `false` — once `true` is sent, it's committed. The agent ignores any `false` it does receive. If you'd want `false` signals to be meaningful (e.g. for race-defended cancel paths), the agent's state machine would need to be able to transition back from `AwaitingSafeWindow` on signal. My default is one-way `true`; cancel uses the existing `Cancel` command path.

- **`agentSwapEligible` response field name**: the API spec already specified it. Phase 6 implements as documented. Tell me if you'd prefer a less verbose name (`canSwap`?). My default is keep what's in the spec.

- **Empty-logical-nodes vacuous AND**: I made the AND vacuously true for agents with no logical nodes. Alternative: refuse to deploy cooperative-hot-swap bundles to such agents. My default is "vacuous true" — robust to misconfiguration.

- **What happens when an intent is cancelled while AwaitingSafeWindow**: agent transitions to `ReadyToActivate`. Master coordinator clears `_agentAwaiting[(agentId, bundleId)]`. Future Activate commands for this bundle start fresh. Confirm this is the expected behaviour.

These are minor; flag preferences and the build can proceed.
