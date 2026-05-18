# Phase 9 Detailed Design
## Coordinated Deployment (Two-Phase Commit) and Session-Ready Gating

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–8 Designs*
*Targets `Phase 9` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 9 Adds

Phases 2–8 deploy bundles to agents independently — each agent transfers, verifies, stages, and activates on its own schedule. Phase 9 introduces the master's ability to coordinate activation *across* multiple agents so that a group of agents either all reach `Active` on a new version or none do.

Deliverables:

1. **`DeploymentTransaction`** — a new master-side aggregate that groups related per-agent intents into a single coordinated unit, with explicit `Prepare → Commit → Complete` (or branching to `PrepareFailed`/`AwaitingOperator`/`CommitFailed` → `RolledBack` per failure policy) lifecycle.
2. **Prepare-then-commit dispatch** — when a transaction enters `Preparing`, sub-intents Stage in parallel. When all required agents reach `ReadyToActivate`, the transaction moves to `ReadyToCommit`. Master then dispatches `Activate` commands to all agents simultaneously.
3. **Configurable failure policy** — `RollbackAll` or `OperatorIntervention` per transaction. On commit failure, RollbackAll automatically reverts all agents that had activated; OperatorIntervention halts the transaction and waits for an explicit operator decision.
4. **Rollback mechanism** — new `Rollback` command action. Agent repoints `active/{bundleId}` from the new version to the immediately previous version (kept on disk per Phase 4 §6.1's retention rule).
5. **Session-ready gating** — `GET /api/groups/{groupId}/readiness` exposes whether all agents in a group have the latest version of every `requiredForSession` bundle currently Active. The external session manager polls this before starting a session.
6. **Transaction-aware operator surface** — list/inspect/cancel/force-commit endpoints under `/api/transactions`, plus operator UI panel.

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Fleet sync window scheduler | Phase 10 |
| Master pull-cache GC, NAS GC, dry-run API | Phase 11 |
| Cross-version dependency tracking ("v43 requires X.v18") | Not planned |
| Multi-bundle transactions (one transaction with multiple bundles) | Not planned in Phase 9; could be added later |

A Phase 9 transaction is **one bundle, one version, many agents**. If a session truly needs two bundles to be synchronized (rare in practice), the operator issues two separate deploys; the session-readiness gate (§7) ensures the session won't start until both arrive.

### 1.3 Definition of Done

After Phase 9 an operator can:

- Deploy a Group-scoped bundle to 20 agents in a group and watch all 20 reach `ReadyToActivate` before any of them activates
- See the master fire `Activate` commands to all 20 agents simultaneously when the prepare phase completes
- Have all 20 agents reach `Active` and the transaction marked `Complete`
- Force a single agent's activation to fail in test; verify that with `RollbackAll` policy the other 19 are automatically rolled back to the previous version
- Force a single agent's activation to fail with `OperatorIntervention`; verify the master halts the transaction and waits for operator action
- Call `GET /api/groups/{groupId}/readiness` and see `readyToStart: false` while a transaction is in flight; `true` once it completes
- Cancel a transaction in prepare phase; verify no agents activate, staged versions remain on disk
- Cancel a transaction mid-commit with `?rollback=true`; verify already-committed agents revert

---

## 2. The Two-Phase Model

### 2.1 Lifecycle States

```
                         ┌────────────┐
                         │  Pending   │  created, sub-intents not yet dispatched
                         └─────┬──────┘
                               │ dispatch Stage commands
                               ▼
                         ┌────────────┐
                         │ Preparing  │  some agents transferring/verifying/staging
                         └─────┬──────┘
                               │ all required agents reached ReadyToActivate
                               ▼
                         ┌───────────────┐
                         │ ReadyToCommit │  brief; master decides to commit
                         └─────┬─────────┘
                               │ dispatch Activate commands
                               ▼
                         ┌────────────┐
                         │ Committing │  Activate in flight to all agents
                         └─────┬──┬───┘
              all Active │      │ any ActivationFailed
                         │      │ (FailurePolicy decides branch)
                         ▼      │
              ┌────────────┐    ├──── RollbackAll ───────────┐
              │  Complete  │    │                            │
              └────────────┘    │ OperatorIntervention       │
                                ▼                            ▼
                       ┌──────────────────┐          ┌─────────────┐
                       │  CommitFailed    │          │ RollingBack │
                       │  (terminal until │          └─────┬───────┘
                       │   operator acts) │                │ all reverted
                       └──────────────────┘                ▼
                                                    ┌────────────┐
                                                    │ RolledBack │
                                                    └────────────┘

         Prepare-phase failures (any agent reports TransferFailed/VerificationFailed/
         ActivationFailed during Preparing) follow a parallel path, branching on
         FailurePolicy at the moment the failure is observed:

              Preparing ─┬─ RollbackAll          ─▶ PrepareFailed ─▶ RollingBack ─▶ RolledBack
                         └─ OperatorIntervention ─▶ AwaitingOperator
                                                    (operator commits force=true → Committing,
                                                     OR DELETE → Cancelled)

              ┌─────────────────────┐
              │      Cancelled      │  operator-initiated cancel; reachable from
              └─────────────────────┘  Pending, Preparing, ReadyToCommit, AwaitingOperator,
                                       PrepareFailed, CommitFailed
```

### 2.2 What's Coordinated, What's Not

| Activity | Coordinated by master? |
|---|---|
| Stage / transfer / verify | No — agents progress independently as fast as their network and storage allow |
| Reaching `ReadyToActivate` | Master *waits* until all required agents arrive |
| Sending `Activate` | Yes — all commands dispatched in parallel from a single point in time |
| Atomic junction repoint | No — happens locally on each agent, takes milliseconds |
| Reporting `Active` | Master collects acknowledgments |
| Rollback on failure | Yes — coordinated by the master |

The "two phases" are *prepare* (everybody stages) and *commit* (everybody activates). Both transitions are master-driven; the work in between is the agents' own.

### 2.3 What About Cooperative-Hot-Swap?

Cooperative-hot-swap (Phase 6) introduces `AwaitingSafeWindow`, which sits between `ReceiveCommand(Activate)` and the actual junction repoint. Two-phase commit and cooperative mode compose cleanly:

- During Prepare: all agents stage normally; reach `ReadyToActivate`.
- During Commit: master sends `Activate` to all. Each agent inspects the manifest and routes to `AwaitingSafeWindow` (cooperative) or `Activating` (atomic-directory-swap / in-place).
- Cooperative agents wait for app safe-window signals before actually swapping; non-cooperative agents swap immediately.
- The transaction's `Committing → Complete` boundary is reached when all agents report `Active`, regardless of which path they took.

A consequence: a cooperative-mode coordinated transaction can sit in `Committing` for a long time waiting for safe-window signals. This is by design — the transaction holds the coordinated activation invariant. Per-bundle staleness applies (operator-message warning after `staleAfter`).

**`RollbackAll` is incompatible with cooperative mode.** If some agents have already activated cooperatively (their apps are now actively using the new version) and one agent fails, rolling back the others while their apps are running is destructive. Phase 9 rule: **for cooperative-hot-swap bundles, the only legal failure policy is `OperatorIntervention`**. Validation enforces this when creating the transaction.

---

## 3. DeploymentTransaction

### 3.1 Aggregate Shape

```csharp
public sealed record DeploymentTransaction(
    string TransactionId,                        // UUID
    string BundleId,
    string Version,
    DeploymentScope Scope,
    FailurePolicy FailurePolicy,
    TransactionState State,
    IReadOnlySet<string> RequiredAgents,         // resolved at creation; fixed
    IReadOnlyDictionary<string, AgentTxState> AgentStates,
    IReadOnlyList<string> SubIntentIds,          // one Stage intent per agent
    IReadOnlyList<string> CommitIntentIds,       // one Activate intent per agent (created at commit)
    DateTimeOffset CreatedAt,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? CommittedAt,
    DateTimeOffset? CompletedAt);

public enum TransactionState
{
    Pending, Preparing, ReadyToCommit, Committing,
    Complete,
    PrepareFailed,                          // prepare phase failed, awaiting next-step decision
    AwaitingOperator,                       // OperatorIntervention policy + prepare failed; operator must act
    CommitFailed,                           // commit phase failed mid-flight (some agents activated, some didn't)
    RollingBack, RolledBack, Cancelled
}

public enum FailurePolicy { RollbackAll, OperatorIntervention }

public sealed record AgentTxState(
    string AgentId,
    AgentTxStage Stage,         // Pending, Preparing, Ready, Activating, Active, Failed, RolledBack
    string? PreviousVersion,     // captured at the moment Activate command is sent
    DateTimeOffset UpdatedAt,
    string? Error);

public enum AgentTxStage { Pending, Preparing, Ready, Activating, Active, Failed, RolledBack }
```

### 3.2 Relationship to Intents

A transaction owns sub-intents. Each sub-intent is a per-agent unit visible through the existing intent API:

- During `Preparing`: one `Deploy` (kind=Stage internally) intent per required agent. These dispatch Stage commands.
- During `Committing`: one `Activate` intent per required agent. These dispatch Activate commands.
- During `RollingBack`: one `Rollback` intent per agent that needs to revert.

The intents are first-class. Operators can see them in `GET /api/intents`. Cancelling an individual sub-intent affects only that agent and updates the transaction's `AgentStates` accordingly.

The transaction itself is *also* first-class — it's the aggregate that operators interact with when they think in terms of "the group deploy" rather than "20 separate things".

### 3.3 Resolution at Creation

When a deploy is created with `target.type == "Group"`:

```
1. Resolve agents = { agents whose currentGroupId == target.groupId }
2. If empty:
   - return 200 with transaction in state=Complete, no work done
3. Determine failure policy:
   - From request body if supplied
   - Otherwise from bundle's defaultScope.failurePolicy
   - Otherwise default: RollbackAll for non-cooperative, OperatorIntervention for cooperative
4. Validate: cooperative + RollbackAll → 400
5. Create transaction
6. Create one Stage sub-intent per agent
7. Persist snapshot
8. Dispatch all Stage commands in parallel via SignalR
9. Return 202 with transactionId
```

The required-agents set is **frozen at creation time**. If a node joins or leaves the group later, the transaction is unaffected. New joiners are handled by the normal membership-change flow (Phase 3 §4.3 auto-deploy).

This deliberately keeps a single transaction's success criterion deterministic. Volatility comes through new transactions, not by mutating existing ones.

---

## 4. Triggering Coordination

### 4.1 Deploy Request Extensions

`POST /api/deploy` body grows two optional fields:

```json
{
  "intentId":     "11111111-...",
  "bundleId":     "ScenarioA-Config",
  "version":      "v18",
  "target":       { "type": "Group", "groupId": "session-A" },
  "priority":     "Normal",
  "deadline":     null,
  "requireCoordination": true,
  "failurePolicy":      "RollbackAll"
}
```

`requireCoordination`:
- For `target.type == "Group"`: default `true`. Explicit `false` opts out (rare).
- For all other target types: default `false`. Explicit `true` opts in.

`failurePolicy`:
- Default per `requireCoordination` and activation mode (see §3.3 step 3).
- Ignored when `requireCoordination` resolves to `false`.

If `requireCoordination` resolves to `true`, the master creates a `DeploymentTransaction`. Otherwise, the master creates independent sub-intents per agent (Phase 2+ behaviour, no transaction wrapping).

### 4.2 When the Master Auto-Triggers Coordination

Phase 3 §4.3 specified that membership change creates intents for Group-scoped bundles missing on a newly-joined agent. Phase 9 adds: if the bundle's `defaultScope.type == "Group"`, those intents are wrapped in a transaction.

But: when a single node joins, the transaction has only that one agent. There's nothing to coordinate. The transaction acts as if `requireCoordination == false` — it's just a single-agent deploy. The transaction wrapping is harmless overhead.

In Phase 9 we keep this consistent: every Group-scoped deploy creates a transaction, even of size 1. The transaction's outcome is meaningful for the readiness API (§7) regardless of size.

---

## 5. Prepare Phase

### 5.1 State Updates

```
Transaction Preparing:
  for each agent in RequiredAgents:
    if agent reports Stage state progression (Queued → Transferring → ... → ReadyToActivate):
      update AgentStates[agentId].Stage accordingly
      if Stage == Ready (= reported BundleState.ReadyToActivate):
        increment "ready count"
    if all RequiredAgents have AgentStates.Stage == Ready:
      transaction.State = ReadyToCommit
```

Each agent's progress is tracked via the existing `ReportStatus` SignalR call (Phase 2). The master correlates agent status updates to the transaction by matching `bundleId + version + agentId`.

### 5.2 Agent Failures During Prepare

If an agent reports `TransferFailed`, `VerificationFailed`, or `ActivationFailed` during prepare:

- `AgentStates[agentId].Stage = Failed`
- `AgentStates[agentId].Error = <reason>`
- The transaction's state transitions based on `FailurePolicy`:
  - `OperatorIntervention` → `AwaitingOperator` (transaction halts, operator must act)
  - `RollbackAll` → `PrepareFailed` briefly, then the rollback coordinator transitions to `RollingBack` automatically (no staged versions need to be unwound since nothing committed yet — `RollingBack` for prepare-phase failures is a fast pass that just cancels remaining sub-intents and transitions to `RolledBack`)
- Operator-message warning emitted

Rationale for granular states: `PrepareFailed` vs `CommitFailed` vs `AwaitingOperator` are observably different situations with different operator remediations. `PrepareFailed` is transient (auto-resolves under `RollbackAll`); `AwaitingOperator` is the indefinite holding pattern; `CommitFailed` is the partially-committed mid-flight failure with the hardest recovery. Conflating all three under a generic `Failed` makes operator UI and tests less precise.

Operator options when in `AwaitingOperator` state:
- `POST /api/intents/{subIntentId}/retry` — retry the failed agent's Stage. If retry succeeds and all agents reach `ReadyToActivate`, transaction transitions back to `ReadyToCommit`.
- `DELETE /api/transactions/{txId}` — cancel the whole transaction; transitions to `Cancelled`.
- `POST /api/transactions/{txId}/commit?force=true` — commit despite missing agents (the failed agents stay at their old version; the rest commit). Transitions to `Committing`.

If `staleAfter` elapses with the transaction stuck in `AwaitingOperator`, a warning fires. Still no auto-cancel.

### 5.3 Cancellation During Prepare

`DELETE /api/transactions/{txId}` during `Preparing`:
- Cancel each sub-intent that's still active (sends `Cancel` command to agents)
- Agents in mid-transfer abort; staged version (if any) is left in `staging/` and GC'd by Phase 11
- Transaction transitions to `Cancelled`

Already-prepared agents (those at `ReadyToActivate`) keep their staged version on disk. The version is `ReadyToActivate` but no longer associated with an active transaction. A future Activate command would still find it ready.

---

## 6. Commit Phase

### 6.1 Triggering Commit

The master enters `Committing` automatically when `Preparing` becomes `ReadyToCommit`. There's no manual gate by default.

If the operator wants to inspect a `ReadyToCommit` transaction before committing, they can configure `commitDelay` (default 0, but settable per-transaction):

```json
"requireCoordination": true,
"failurePolicy":       "RollbackAll",
"commitDelay":         "5m"        // wait 5 minutes in ReadyToCommit before auto-committing
```

During the delay, the operator may inspect, cancel, or force-commit immediately. After the delay expires, the master auto-commits.

### 6.2 Commit Dispatch

```
Transaction enters Committing:
  for each agent in RequiredAgents that has Stage == Ready:
    capture AgentStates[agentId].PreviousVersion from current Active state
    create CommitIntent (Activate) sub-intent for this agent
    dispatch ReceiveCommand(Activate, bundleId, version) via SignalR
    set AgentStates[agentId].Stage = Activating
  transaction.CommittedAt = now
```

Master records the previous version *at the moment of commit dispatch*. This is the rollback target if the failure policy fires.

The SignalR sends happen in parallel using a `Task.WhenAll` over `Clients.Client(connId).SendAsync(...)`. They are unordered — agents receive their commands within a small spread of time, but not at literally the same instant. The "simultaneity" is approximate (sub-second for a normal-sized group), and it's sufficient: the swap itself is local and atomic on each agent.

### 6.3 Per-Agent Activation

On each agent:

1. Receive `Activate` command.
2. Inspect manifest activation mode:
   - `atomic-directory-swap` or `in-place`: proceed to `Activating` → atomic operation → `Active`.
   - `cooperative-hot-swap`: proceed to `AwaitingSafeWindow`, wait for `SignalSafeWindow(true)` (Phase 6), then `Activating` → `Active`.
3. Report `Active` (or `ActivationFailed`).

Master updates `AgentStates[agentId].Stage` accordingly.

### 6.4 Per-Agent Failure During Commit

When `AgentStates[agentId].Stage == Failed` during `Committing`:

- Master logs an operator-message: "agent X failed to activate Y v43: <reason>".
- Master evaluates the transaction's `FailurePolicy`.

**RollbackAll**:
```
1. Transaction.State = RollingBack
2. For each agent where AgentStates[agentId].Stage == Active:
   - Create Rollback sub-intent for this agent
   - Dispatch ReceiveCommand(Rollback, bundleId, version=AgentStates[agentId].PreviousVersion)
   - Set AgentStates[agentId].Stage = "RollingBack"
3. For each agent where AgentStates[agentId].Stage == Activating or AwaitingSafeWindow:
   - Send Cancel command (best-effort)
   - The agent's runner aborts the activate-in-progress and stays at ReadyToActivate
4. When all RollingBack agents report Active for previous version OR ack rollback:
   - Transaction.State = RolledBack
```

**OperatorIntervention**:
```
1. Transaction.State = CommitFailed
2. Operator-message escalation: "transaction X failed; operator action required"
3. Master takes no further automatic action
4. Already-committed agents stay at new version
5. Already-failed agents stay at their failed state (typically TransferFailed → re-stage on retry, or ActivationFailed → rollback or operator forces)
```

### 6.5 Commit Completion

```
Transaction in Committing:
  if all RequiredAgents have AgentStates[agentId].Stage == Active:
    transaction.State = Complete
    transaction.CompletedAt = now
    persist snapshot
    write operator-message: "transaction X committed successfully"
```

The transaction is now done. The associated sub-intents are also `Complete`. The bundle is `Active` on every required agent.

Subsequent rollback can still be initiated by the operator via `POST /api/transactions/{txId}/rollback`, even after `Complete` — useful for "we deployed but it broke the simulation; revert everyone".

---

## 7. Session-Ready Gating

### 7.1 The Concept

The session manager (an external system, not part of sync) wants to start a session for group `session-A`. It cannot start until every member agent has every `requiredForSession` bundle at the latest version.

Sync exposes this readiness as a query:

```
GET /api/groups/{groupId}/readiness

Response:
  {
    "groupId":       "session-A",
    "readyToStart":  false,
    "asOf":          "2026-05-17T12:00:00Z",
    "memberAgents":  ["SIM-03", "SIM-04"],
    "perAgent": [
      {
        "agentId":          "SIM-03",
        "ready":            true,
        "missing":          []
      },
      {
        "agentId":          "SIM-04",
        "ready":            false,
        "missing": [
          {
            "bundleId":          "ScenarioA-Config",
            "expectedVersion":   "v18",
            "currentVersion":    "v17",
            "status":            "Activating",
            "transactionId":     "..."
          }
        ]
      }
    ]
  }
```

### 7.2 The Readiness Computation

```
ready(group):
  members = agents with currentGroupId == group
  if members is empty: return true     // vacuous; or maybe false depending on use case
  
  requiredBundles = bundles where defaultScope.groupId == group AND defaultScope.requiredForSession == true
  
  for each agent in members:
    for each bundle in requiredBundles:
      latest = bundle.latestPublishedVersion
      if agent's Active version for bundle != latest:
        agent.missing.append({bundleId, expected: latest, current: agent's version, status: agent's per-bundle state})
    agent.ready = (agent.missing is empty)
  
  group.ready = all agents are ready
```

The `requiredForSession` flag was introduced in Phase 3 via `DeploymentScope.requiredForSession`. Phase 9 makes it active for the readiness gate.

Bundles where `requiredForSession == false` don't block session start, even if a deploy is in progress. Operators use this to distinguish "must have" (sim configs) from "nice to have" (telemetry settings, dashboards).

### 7.3 Vacuous Group

When a group has no members yet (e.g. session manager just created `session-A` but no nodes have joined), what does `readyToStart` return?

I default to **`true` with `memberAgents: []`**: an empty group is trivially ready (there's nothing to check). The session manager can then start the session and wait for agents to join.

Alternative: false ("nothing to start"). The session manager is the right place to interpret this — sync just reports facts.

### 7.4 Polling Pattern

The session manager polls `GET /api/groups/{groupId}/readiness` periodically (every few seconds) until `readyToStart: true`, then starts the session. There's no SignalR push for this — polling is simple, sufficient, and matches the architecture's "external system queries sync" model.

If readiness flaps (transaction starts, agents drop to non-ready, transaction completes, back to ready), the session manager sees the flip-flop. Implementation may add a "ready for at least N seconds" stabilisation if needed.

---

## 8. Rollback

### 8.1 The Rollback Command

New `CommandAction`:

```csharp
public enum CommandAction
{
    Stage, Activate, Cancel, Verify, CacheWarm,
    UploadRecording, DownloadRecording, EvictSession,
    Rollback                                            // new in Phase 9
}
```

Command payload:
```json
{
  "commandId":   "...",
  "action":      "Rollback",
  "bundleId":    "ScenarioA-Config",
  "version":     "v17"               // rollback target — the previous version
}
```

### 8.2 Agent Handles Rollback

```
agent receives Rollback(bundleId, targetVersion):
  1. Verify targetVersion exists in InstalledVersion table and on disk
     - If missing: ack Failed("rollback target v17 not on disk")
  2. Repoint active/{bundleId} junction to versions/{bundleId}/{targetVersion}/extracted
     (or the raw file path for in-place activation mode)
  3. Mark current Active version's row as RolledBack in InstalledVersion
  4. Update BundleState: Active version = targetVersion
  5. Report status
  6. Ack Complete
```

The "previous version" is on disk because Phase 4 §6.1's retention rule keeps it ("the Active version + the immediately previous version"). If for any reason the previous version is missing (corrupted disk, manual deletion), rollback fails and the operator must intervene.

### 8.3 Cooperative Rollback Is Restricted

As noted in §2.3: for cooperative-hot-swap bundles, the only legal failure policy is `OperatorIntervention`. Automatic rollback is not attempted because the app may be actively using the new version on already-committed agents.

If an operator wants to manually roll back a cooperative bundle, they can issue `POST /api/transactions/{txId}/rollback` which (a) creates Rollback intents for each agent currently at the new version, (b) those agents transition to a "cooperative rollback" state — same gating as cooperative activation: wait for `SignalSafeWindow(true)` from the app before reverting. This makes the rollback as safe as the original activation was, at the cost of taking similarly long.

---

## 9. Concurrency

### 9.1 One Active Transaction Per (BundleId, Group)

At most one active (non-terminal) transaction per `(bundleId, groupId)` pair. A second deploy targeting the same bundle on the same group while a transaction is in flight: **409 Conflict** with the existing `transactionId`. The caller must cancel or wait.

Rationale: two simultaneous transactions for the same bundle/group would race on the same set of agents and produce undefined outcomes.

A second deploy for a *different* bundle on the same group is fine — the readiness gate handles "is everything ready" by accumulating across bundles.

### 9.2 Single-Agent Transaction Membership

An agent participates in at most one *active* transaction per bundle. (Two transactions on different bundles are fine.) If the same agent is targeted by two simultaneous transactions for the same bundle, the first wins; the second is refused with 409.

### 9.3 Membership Churn During Transaction

If an agent leaves the group while a transaction is in `Preparing` or later:

- The agent is still in `RequiredAgents` (frozen at creation).
- If the agent is still online and reachable, it continues to participate. Master doesn't care about current group membership for transaction purposes.
- If the agent goes offline, the transaction stalls per §5.2 (no auto-fail; operator decides).

If an agent joins the group while a transaction is `Preparing` or later:

- The new agent is *not* added to the transaction. It's not in `RequiredAgents`.
- The new agent gets its own auto-deploy intent (Phase 3 §4.3) for the bundle, dispatched as a *non-transactional* deploy. The new agent reaches `Active` independently.
- The readiness gate (§7) checks per-agent state and naturally accounts for the new agent.

This keeps Phase 9 transactions simple. Dynamic membership doesn't break the all-or-nothing semantic; it just means the transaction's semantics apply to *the agents that were in the group when the deploy was issued*.

---

## 10. State Machine Updates

### 10.1 No New Agent-Side States

The agent's existing state vocabulary is sufficient:
- `Stage` command → `Queued → Transferring → ... → ReadyToActivate` (unchanged)
- `Activate` command → `ReadyToActivate → Activating → Active` (or via `AwaitingSafeWindow` for cooperative; unchanged)
- `Rollback` command → handled by agent; transitions the bundle's Active version pointer

The agent doesn't know about transactions. It just executes commands and reports state. The transaction is a master-side construct on top of the existing per-agent flow.

### 10.2 Agent Bundle State Transitions Added

```
Active (v43) → Activating → Active (v17, rolled back from v43)
```

Triggered by `Rollback(v17)` command. The agent's `BundleState.CurrentVersion` flips from `v43` back to `v17`. An entry is added to `ActivationHistory` with `Result: RolledBack`.

### 10.3 Master Tracks Per-Agent Stage Inside Transaction

The `AgentTxState.Stage` enum (§3.1) is a master-side view of the agent's progress through the transaction:

```
AgentTxStage.Pending     — Stage command not yet dispatched
AgentTxStage.Preparing   — Stage command dispatched, agent transferring/verifying
AgentTxStage.Ready       — Agent reported BundleState.ReadyToActivate
AgentTxStage.Activating  — Activate command dispatched, agent activating
AgentTxStage.Active      — Agent reported BundleState.Active for the target version
AgentTxStage.Failed      — Agent reported a failure state
AgentTxStage.RolledBack  — Agent acked Rollback command
```

The mapping from `BundleState` to `AgentTxStage` is:

| BundleState (per agent, per bundle) | AgentTxStage |
|---|---|
| `Queued, Transferring, Transferred, Verifying, Staged` | `Preparing` |
| `ReadyToActivate` | `Ready` |
| `Activating, AwaitingSafeWindow` | `Activating` |
| `Active` (with target version) | `Active` |
| `TransferFailed, VerificationFailed, ActivationFailed` | `Failed` |

---

## 11. SignalR and Persistence

### 11.1 New SignalR Activity

Only one new outbound message type from master to agent: the `Rollback` command (via existing `ReceiveCommand` with new `CommandAction.Rollback`). No new agent-to-master messages — the existing `ReportStatus` and `AckCommand` carry rollback progress.

For the parallel dispatch of `Activate` to N agents during commit: master uses `Task.WhenAll` over per-agent `Clients.Client(connId).SendAsync(...)` calls. Phase 9 does **not** use SignalR groups for this — the master needs to know which specific commands went to which agents (each command has a different `commandId`), so it sends individually. SignalR's group broadcast (`Clients.Group(groupId).SendAsync(...)`) doesn't fit.

### 11.2 Snapshot Additions

`master-state.json` gains:

```json
{
  "schemaVersion": 4,                          // bumped from Phase 5's 3
  ...
  "transactions": [
    {
      "transactionId":  "...",
      "bundleId":       "ScenarioA-Config",
      "version":        "v18",
      "scope":          {...},
      "failurePolicy":  "RollbackAll",
      "state":          "Committing",
      "requiredAgents": ["SIM-03", "SIM-04"],
      "agentStates": {
        "SIM-03": { "stage": "Active",  "previousVersion": "v17", "updatedAt": "..." },
        "SIM-04": { "stage": "Activating", "previousVersion": "v17", "updatedAt": "..." }
      },
      "subIntentIds":    ["...", "..."],
      "commitIntentIds": ["...", "..."],
      "createdAt":       "...",
      "preparedAt":      "...",
      "committedAt":     "...",
      "completedAt":     null
    }
  ]
}
```

Schema migration from Phase 8's 4 (oh — Phase 8 didn't bump; Phase 5 bumped to 3, so we go 3 → 4 here). Master detects, hydrates missing `transactions[]` as empty on first load.

### 11.3 Master Restart Recovery

```
master starts
  load snapshot → transactions[] hydrated, intents[] hydrated
  
  for each transaction in non-terminal state (Preparing, ReadyToCommit, Committing, RollingBack):
    re-evaluate AgentStates against the current FleetState reports as agents reconnect:
      for each agent in RequiredAgents:
        match against BundleState as agents Register
        update AgentStates[agentId].Stage accordingly
    if transaction.State == Preparing and all agents now Ready:
      transition to ReadyToCommit (will auto-commit when delay elapses)
    if transaction.State == Committing and all agents now Active:
      transition to Complete
  
  agent reconnect replays pending sub-intents via existing Register mechanism
  rollback intents in-flight before crash are also replayed
```

The transaction's state is reconstructible from snapshot + agent reports. No data is lost.

---

## 12. REST Endpoints

### 12.1 New Endpoints

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/transactions` | List transactions (filterable by state, bundle, group) |
| GET | `/api/transactions/{transactionId}` | Detail |
| DELETE | `/api/transactions/{transactionId}?rollback=true` | Cancel; with `?rollback=true`, also revert any committed agents |
| POST | `/api/transactions/{transactionId}/commit?force=true` | Force commit in `Preparing` state, leaving any non-Ready agents behind |
| POST | `/api/transactions/{transactionId}/rollback` | Operator-initiated rollback (works even from `Complete` state) |
| GET | `/api/groups/{groupId}/readiness` | Session-ready status |

### 12.2 `POST /api/deploy` Extended Response

Response now includes `transactionId` (or null if no coordination):

```json
{
  "intentId":       "11111111-...",
  "transactionId":  "tx-...",         // null if requireCoordination resolved to false
  "state":          "Pending",
  "resolvedAgents": ["SIM-03", "SIM-04"],
  "createdAt":      "..."
}
```

For non-coordinated deploys, `transactionId: null`. Caller can use `intentId` for status as before.

### 12.3 `GET /api/transactions/{id}` Detail

```json
{
  "transactionId":  "...",
  "bundleId":       "ScenarioA-Config",
  "version":        "v18",
  "scope":          { "type": "Group", "groupId": "session-A" },
  "failurePolicy":  "RollbackAll",
  "state":          "Committing",
  "requiredAgents": ["SIM-03", "SIM-04"],
  "agentStates": [
    { "agentId": "SIM-03", "stage": "Active",     "previousVersion": "v17", "error": null, "updatedAt": "..." },
    { "agentId": "SIM-04", "stage": "Activating", "previousVersion": "v17", "error": null, "updatedAt": "..." }
  ],
  "subIntents": [
    { "intentId": "...", "kind": "Deploy",   "agentId": "SIM-03", "state": "Complete" },
    { "intentId": "...", "kind": "Deploy",   "agentId": "SIM-04", "state": "Complete" },
    { "intentId": "...", "kind": "Activate", "agentId": "SIM-03", "state": "Complete" },
    { "intentId": "...", "kind": "Activate", "agentId": "SIM-04", "state": "Executing" }
  ],
  "createdAt":   "...",
  "preparedAt":  "...",
  "committedAt": "...",
  "completedAt": null
}
```

---

## 13. Code Sketches

### 13.1 Transaction Service

```csharp
public interface IDeploymentTransactionService
{
    Task<DeploymentTransaction> CreateAsync(DeployRequest req, IReadOnlyList<string> agents, CancellationToken ct);
    Task ObserveAgentStateAsync(string agentId, string bundleId, BundleState state, string? version, CancellationToken ct);
    Task<DeploymentTransaction?> GetAsync(string transactionId, CancellationToken ct);
    Task<IReadOnlyList<DeploymentTransaction>> ListAsync(TransactionFilter filter, CancellationToken ct);
    Task CancelAsync(string transactionId, bool rollback, CancellationToken ct);
    Task ForceCommitAsync(string transactionId, CancellationToken ct);
    Task RollbackAsync(string transactionId, CancellationToken ct);
}

public sealed class DeploymentTransactionService : IDeploymentTransactionService
{
    private readonly IIntentRepository _intents;
    private readonly IIntentDispatcher _dispatcher;
    private readonly IFleetState _fleet;
    private readonly IBundleRegistry _bundles;
    private readonly ISnapshotWriter _snapshot;
    private readonly IOperatorMessageQueue _messages;
    private readonly ConcurrentDictionary<string, DeploymentTransaction> _transactions = new();

    public async Task<DeploymentTransaction> CreateAsync(DeployRequest req, IReadOnlyList<string> agents, CancellationToken ct)
    {
        var bundle = await _bundles.GetAsync(req.BundleId, ct) ?? throw new NotFoundException();

        // Validate: cooperative + RollbackAll
        if (bundle.ActivationMode == ActivationMode.CooperativeHotSwap &&
            req.FailurePolicy == FailurePolicy.RollbackAll)
            throw new ValidationException("RollbackAll is incompatible with cooperative-hot-swap mode");

        // Validate: no overlapping active transaction for this bundle/group
        if (_transactions.Values.Any(t =>
            t.BundleId == req.BundleId &&
            t.Scope.GroupId == req.Target.GroupId &&
            !IsTerminal(t.State)))
        {
            throw new ConflictException($"Active transaction exists for {req.BundleId} on group {req.Target.GroupId}");
        }

        var txId = "tx-" + Guid.NewGuid();
        var tx = new DeploymentTransaction(
            TransactionId: txId,
            BundleId: req.BundleId,
            Version: req.Version,
            Scope: req.Target,
            FailurePolicy: req.FailurePolicy,
            State: TransactionState.Pending,
            RequiredAgents: agents.ToHashSet(),
            AgentStates: agents.ToDictionary(a => a, a => new AgentTxState(a, AgentTxStage.Pending, null, DateTimeOffset.UtcNow, null)),
            SubIntentIds: new List<string>(),
            CommitIntentIds: new List<string>(),
            CreatedAt: DateTimeOffset.UtcNow,
            PreparedAt: null, CommittedAt: null, CompletedAt: null);

        _transactions[txId] = tx;

        // Create one Stage sub-intent per agent
        foreach (var agentId in agents)
        {
            var subIntent = await _intents.CreateAsync(IntentRequest.Stage(agentId, req.BundleId, req.Version, txId), ct);
            tx = tx with { SubIntentIds = tx.SubIntentIds.Append(subIntent.IntentId).ToList() };
            await _dispatcher.DispatchAsync(subIntent, ct);
        }

        _transactions[txId] = tx with { State = TransactionState.Preparing };
        _snapshot.MarkDirty();

        return _transactions[txId];
    }

    public async Task ObserveAgentStateAsync(string agentId, string bundleId, BundleState state, string? version, CancellationToken ct)
    {
        // Find transaction(s) involving this (agent, bundle)
        foreach (var tx in _transactions.Values.Where(t =>
            t.BundleId == bundleId && t.RequiredAgents.Contains(agentId) && !IsTerminal(t.State)))
        {
            var newStage = MapBundleStateToTxStage(state, version, tx.Version);
            var prevStage = tx.AgentStates[agentId].Stage;
            if (newStage == prevStage) continue;

            // Update agent state
            var agentStates = new Dictionary<string, AgentTxState>(tx.AgentStates);
            agentStates[agentId] = tx.AgentStates[agentId] with { Stage = newStage, UpdatedAt = DateTimeOffset.UtcNow };
            var newTx = tx with { AgentStates = agentStates };

            // Possibly transition transaction state
            newTx = await EvaluateTransitionAsync(newTx, ct);

            _transactions[tx.TransactionId] = newTx;
            _snapshot.MarkDirty();
        }
    }

    private async Task<DeploymentTransaction> EvaluateTransitionAsync(DeploymentTransaction tx, CancellationToken ct)
    {
        switch (tx.State)
        {
            case TransactionState.Preparing:
                if (tx.AgentStates.Values.All(s => s.Stage == AgentTxStage.Ready))
                {
                    tx = tx with { State = TransactionState.ReadyToCommit, PreparedAt = DateTimeOffset.UtcNow };
                    // Auto-commit immediately (commitDelay support omitted for brevity)
                    tx = await BeginCommitAsync(tx, ct);
                }
                break;

            case TransactionState.Committing:
                if (tx.AgentStates.Values.All(s => s.Stage == AgentTxStage.Active))
                {
                    tx = tx with { State = TransactionState.Complete, CompletedAt = DateTimeOffset.UtcNow };
                    _messages.Enqueue(OperatorMessage.Info("Transaction complete",
                        $"Transaction {tx.TransactionId} ({tx.BundleId} {tx.Version}) committed on {tx.RequiredAgents.Count} agents."));
                }
                else if (tx.AgentStates.Values.Any(s => s.Stage == AgentTxStage.Failed))
                {
                    tx = await HandleCommitFailureAsync(tx, ct);
                }
                break;

            case TransactionState.RollingBack:
                if (tx.AgentStates.Values.All(s => s.Stage is AgentTxStage.RolledBack or AgentTxStage.Failed))
                {
                    tx = tx with { State = TransactionState.RolledBack, CompletedAt = DateTimeOffset.UtcNow };
                    _messages.Enqueue(OperatorMessage.Warning("Transaction rolled back",
                        $"Transaction {tx.TransactionId} fully rolled back."));
                }
                break;
        }
        return tx;
    }

    private async Task<DeploymentTransaction> HandleCommitFailureAsync(DeploymentTransaction tx, CancellationToken ct)
    {
        if (tx.FailurePolicy == FailurePolicy.OperatorIntervention)
        {
            _messages.Enqueue(OperatorMessage.Error("Transaction failed",
                $"Transaction {tx.TransactionId} failed; operator action required."));
            // CommitFailed is the explicit state for "commit phase failed mid-flight";
            // AwaitingOperator is used by HandlePrepareFailureAsync for prepare-phase failures
            // under OperatorIntervention policy.
            return tx with { State = TransactionState.CommitFailed };
        }

        // RollbackAll
        var rollbackIntents = new List<string>();
        var updatedAgentStates = new Dictionary<string, AgentTxState>(tx.AgentStates);
        foreach (var (agentId, state) in tx.AgentStates)
        {
            if (state.Stage == AgentTxStage.Active && state.PreviousVersion is not null)
            {
                var intent = await _intents.CreateAsync(
                    IntentRequest.Rollback(agentId, tx.BundleId, state.PreviousVersion, tx.TransactionId), ct);
                await _dispatcher.DispatchAsync(intent, ct);
                rollbackIntents.Add(intent.IntentId);
            }
            else if (state.Stage is AgentTxStage.Activating)
            {
                // Best-effort cancel (Activate may already have arrived; agent will ignore Cancel if already Active)
                await _dispatcher.DispatchCancelAsync(agentId, tx.BundleId, ct);
                updatedAgentStates[agentId] = state with { Stage = AgentTxStage.Failed };
            }
        }
        return tx with {
            State = TransactionState.RollingBack,
            CommitIntentIds = tx.CommitIntentIds.Concat(rollbackIntents).ToList(),
            AgentStates = updatedAgentStates
        };
    }

    // BeginCommitAsync, MapBundleStateToTxStage, IsTerminal omitted.
}
```

### 13.2 Readiness Service

```csharp
public interface ISessionReadinessService
{
    Task<ReadinessResult> ComputeAsync(string groupId, CancellationToken ct);
}

public sealed class SessionReadinessService : ISessionReadinessService
{
    private readonly IFleetState _fleet;
    private readonly IBundleRegistry _bundles;

    public async Task<ReadinessResult> ComputeAsync(string groupId, CancellationToken ct)
    {
        var members = _fleet.GetAgentsInGroup(groupId);
        var requiredBundles = (await _bundles.ListAsync(ct))
            .Where(b => b.DefaultScope.Type == DeploymentScopeType.Group
                     && b.DefaultScope.GroupId == groupId
                     && b.DefaultScope.RequiredForSession)
            .ToList();

        var perAgent = new List<AgentReadinessReport>();
        foreach (var agentId in members)
        {
            var agent = _fleet.GetAgent(agentId);
            var missing = new List<MissingBundle>();

            foreach (var bundle in requiredBundles)
            {
                var latest = await _bundles.GetLatestVersionAsync(bundle.BundleId, ct);
                if (latest is null) continue;          // no published version yet; can't check
                var active = agent.GetActiveVersion(bundle.BundleId);
                if (active != latest.Version)
                {
                    var current = agent.BundleStates.TryGetValue(bundle.BundleId, out var s) ? s.State : BundleState.Unknown;
                    missing.Add(new MissingBundle(bundle.BundleId, latest.Version, active, current));
                }
            }

            perAgent.Add(new AgentReadinessReport(agentId, missing.Count == 0, missing));
        }

        return new ReadinessResult(
            GroupId: groupId,
            ReadyToStart: perAgent.All(a => a.Ready),
            AsOf: DateTimeOffset.UtcNow,
            MemberAgents: members,
            PerAgent: perAgent);
    }
}
```

### 13.3 Agent Rollback Handler

```csharp
// In StateMachineRunner

private async Task HandleRollbackAsync(Command cmd, CancellationToken ct)
{
    var bundleId = cmd.BundleId!;
    var targetVersion = cmd.Version!;       // the previous-version to revert to

    // Verify target version exists locally
    var installedVersions = await _db.GetInstalledVersionsAsync(bundleId, ct);
    if (!installedVersions.Any(iv => iv.Version == targetVersion))
    {
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed,
            $"Rollback target {targetVersion} not on disk"));
        return;
    }

    // For cooperative bundles, must wait for safe-window (matches activation semantics)
    var manifest = await ReadManifestAsync(bundleId, targetVersion, ct);
    if (manifest.Activation.Mode == ActivationMode.CooperativeHotSwap)
    {
        await _db.SetBundleStateAsync(bundleId, BundleState.AwaitingSafeWindow, targetVersion, ct);
        await _hub.ReportStatusAsync(bundleId, BundleState.AwaitingSafeWindow, targetVersion);
        await _db.RecordPendingRollbackAsync(cmd.CommandId, bundleId, targetVersion, ct);
        return;
    }

    // Atomic rollback
    await PerformRollbackAsync(cmd, manifest, ct);
}

private async Task PerformRollbackAsync(Command cmd, BundleManifest manifest, CancellationToken ct)
{
    await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Activating, cmd.Version, ct);
    await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Activating, cmd.Version);

    var newTarget = manifest.Container == ContainerKind.Zip
        ? _paths.ExtractedPath(cmd.BundleId!, cmd.Version!)
        : _paths.RawFilePath(cmd.BundleId!, cmd.Version!, manifest.File!.Name);

    try
    {
        await JunctionWriter.RepointAsync(_paths.ActiveJunction(cmd.BundleId!), newTarget);
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Active, cmd.Version, ct);
        await _db.RecordActivationHistoryAsync(cmd.BundleId!, fromVersion: /* current version */, toVersion: cmd.Version!, result: "RolledBack", ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Active, cmd.Version);
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
    }
    catch (Exception ex)
    {
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, ex.Message));
    }
}
```

---

## 14. Acceptance Tests

### 14.1 Happy Path

| Test | Pass condition |
|---|---|
| Deploy bundle to Group of 2 agents | Transaction created; both stage; both reach Ready; both Activate simultaneously; transaction Complete |
| Deploy with `requireCoordination: false` to a Group | No transaction created; standard per-agent deploys |
| Group with 0 members | Transaction Complete immediately with empty agent set |
| Group with 20 members | All 20 reach Active within timing budget |

### 14.2 Prepare Phase

| Test | Pass condition |
|---|---|
| One agent's transfer fails | Transaction stays Preparing; operator-message warning; other agents wait at Ready |
| Operator retries failed agent | Agent retries; reaches Ready; transaction proceeds to ReadyToCommit |
| Operator cancels in Preparing | All sub-intents Cancelled; agents revert state machines; transaction Cancelled |
| Force-commit with `?force=true` while some agents are not Ready | Ready agents commit; non-Ready agents stay at current version; transaction Complete with note of partial coverage |

### 14.3 Commit Phase — Happy

| Test | Pass condition |
|---|---|
| All agents commit successfully | Transaction Complete; CompletedAt set; operator-message info |
| Commit with cooperative-hot-swap | Activate dispatched; agents enter AwaitingSafeWindow; safe-window arrives; Activate; Complete |
| Commit with cooperative + RollbackAll policy | Refused at create time (400) |

### 14.4 Commit Phase — Failure

| Test | Pass condition |
|---|---|
| RollbackAll: one agent ActivationFails | Other Active agents rolled back; transaction RolledBack; previous version Active everywhere |
| OperatorIntervention: one agent ActivationFails | Transaction `CommitFailed`; other agents stay at new version; operator-message error |
| Force RollbackAll with `POST /api/transactions/{id}/rollback` from Complete state | All agents rolled back to previous version |

### 14.5 Concurrency

| Test | Pass condition |
|---|---|
| Two simultaneous deploys for same bundle/group | Second returns 409 with existing transactionId |
| Deploy for different bundles on same group | Both transactions run independently |
| Agent leaves group mid-transaction | Transaction continues; agent stays in RequiredAgents |
| Agent joins group mid-transaction | New agent gets independent auto-deploy intent (not part of transaction) |

### 14.6 Session Readiness

| Test | Pass condition |
|---|---|
| Group with all required bundles Active at latest | `readyToStart: true` |
| Group with one bundle mid-transaction | `readyToStart: false`; agent.missing lists in-progress bundle |
| Group with no members | `readyToStart: true` with `memberAgents: []` |
| Group with no required bundles (only non-required ones) | `readyToStart: true` |
| Transaction completes during a poll | Next poll shows `readyToStart: true` |

### 14.7 Restart Resilience

| Test | Pass condition |
|---|---|
| Master restart in Preparing | After restart, transaction visible; agents reconnect; state reconstructed |
| Master restart in Committing | Activate intents replayed; agents resume; transaction completes |
| Master restart in RollingBack | Rollback intents replayed; agents revert; transaction reaches RolledBack |
| Agent restart in Activating | Agent comes back; Activate intent replayed; activates; reports Active |

---

## 15. Implementation Sequence

1. **DTOs**: `DeploymentTransaction`, `AgentTxState`, `TransactionState`, `FailurePolicy`. Round-trip serialization tests.
2. **`IDeploymentTransactionService`** in-memory store with `_transactions` ConcurrentDictionary. Tests for create, get, list.
3. **`IIntentRepository.CreateAsync`** extended to accept `transactionId` for sub-intents.
4. **Transaction creation in `POST /api/deploy`** when `target.type == "Group"` or `requireCoordination: true`. HTTP-level tests.
5. **Agent state observation**: hook `ReportStatus` and `AckCommand` to update `AgentStates`. Unit tests with simulated state reports.
6. **Prepare → ReadyToCommit transition** when all agents reach Ready. Unit tests.
7. **Commit dispatch** with parallel Activate sends. Test against multiple stub agents.
8. **Committing → Complete transition** when all reach Active.
9. **Failure detection in Committing** triggering policy evaluation.
10. **RollbackAll policy**: create Rollback intents; track RollingBack progression. Tests.
11. **OperatorIntervention policy**: stop and emit message. Tests.
12. **`Rollback` command on agent side** in `StateMachineRunner`. Tests with cooperative and non-cooperative modes.
13. **`POST /api/transactions/{id}/commit?force=true`** for partial commit. Tests.
14. **`POST /api/transactions/{id}/rollback`** for operator-initiated rollback from Complete. Tests.
15. **`DELETE /api/transactions/{id}?rollback=true`** for cancel with optional rollback.
16. **Concurrency guards**: refuse overlapping transactions for same bundle/group. Tests.
17. **Master snapshot**: persist `transactions[]`. Migration tests.
18. **Restart recovery**: reconstruct transaction state from snapshot + Register state. Integration tests.
19. **`SessionReadinessService`** and `GET /api/groups/{groupId}/readiness`. Tests.
20. **Operator UI panel** showing transactions with their state, per-agent stage, and links to sub-intents.
21. **End-to-end acceptance tests** (§14).

After step 21, Phase 9 is complete.

---

## 16. Open Questions for Implementation

A few decisions:

- **`commitDelay` default**: I noted this in §6.1 with default 0 (immediate auto-commit after Prepare). Some operators might want a brief delay to inspect before commit. Reasonable default? 0 keeps the happy path fast; 30s gives a small inspection window. My default: 0.

- **Cancellation semantics during Committing**: `DELETE /api/transactions/{id}?rollback=true` while in Committing currently treats it as a normal failure and triggers the RollbackAll path. `?rollback=false` halts the transaction in `CommitFailed` state. Tell me if this should differ.

- **Force-commit from Preparing**: I've included `POST /api/transactions/{id}/commit?force=true` to commit despite some agents not being Ready. The non-Ready agents are essentially "dropped" — their Stage intents are left to complete (or fail) independently. Is this the right semantic, or should non-Ready agents be cancelled at force-commit time?

- **`failurePolicy` defaults**: I default RollbackAll for non-cooperative Group deploys, OperatorIntervention for cooperative. Tell me if you'd prefer OperatorIntervention as the safer universal default — explicit RollbackAll would then be opt-in.

- **Required-agents frozen at creation**: a transaction's `RequiredAgents` set doesn't change if membership shifts. Alternative would be to track group membership dynamically and grow/shrink the set. The frozen model is simpler and more predictable. Confirm.

- **Vacuous group readiness**: I return `readyToStart: true` for an empty group. Alternative is `false` ("nothing to start"). The session manager interprets; sync reports facts. Confirm choice.

- **Operator UI for transactions**: a new panel listing transactions and their per-agent breakdown. Read-only in Phase 9; control actions (cancel, force-commit, rollback) deferred to a Phase 11 operator-tool project. Confirm scope.

These are minor; flag preferences and the build can proceed.
