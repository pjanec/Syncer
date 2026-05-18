# Phase 9 Test Design
## Two-Phase Commit, Coordinated Activation, Session Readiness

*Companion to Test Framework Architecture, Phases 1–9 System Designs, Phase 1–8 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 9 Tests Cover

Phase 9 is the architecture's first encounter with **atomicity across multiple agents**. Every prior phase let intents succeed or fail independently — a Group-scoped deploy to 5 agents in Phase 3 was just 5 separate Stage commands, and if 4 succeeded and 1 failed, the 4 sat there Active while the 1 stayed broken. Phase 9 introduces transactions: a single coordinated intent across N agents, with a deterministic outcome of "either all N reach Active or none do." Failure policies decide what happens when prepare-phase agents disagree: `RollbackAll` cancels the staged-but-not-activated work; `OperatorIntervention` pauses for human decision.

Phase 9 is also where `requiredForSession` (Phase 3's flag, plumbed through but inert) finally does something. The endpoint `GET /api/groups/{groupId}/readiness` (system design Phase 9 §7) reports whether every required bundle is Active on every agent in the group. The external session manager polls this before starting a session; failing this readiness check exposes the list of what's still missing — operators (and tests) get a clear remediation path.

Phase 9 enforces one new compatibility constraint: a cooperative-hot-swap bundle (Phase 6) cannot be deployed with `RollbackAll` failure policy, because once the safe-window signal fires there's no atomic rollback — the junction has been repointed, the app is reading the new bytes. Phase 6 marked this as "deferred to Phase 9"; Phase 9's tests close the loop.

Phase 9 test deliverables:

1. **Transaction observability** — `/api/transactions`, `/api/transactions/{id}`. Per-transaction child-intent linking. Diagnostic-bundle `transactions` section.
2. **`TestMasterClient.GetTransactionAsync`, `GetTransactionsAsync`** — fetch coordinated-intent state.
3. **`DeployRequest.RequireCoordination` + `DeployRequest.FailurePolicy`** — added to the existing deploy request shape per system design §4.1. Phase 9 honors them; earlier phases ignored these fields (Fleet/Capability/Group deploys before Phase 9 implicitly had `requireCoordination: false`).
4. **Group-readiness polling API** — `TestMasterClient.GetGroupReadinessAsync`, returning readiness status and missing bundles. Tests poll this in a loop with a timeout to verify "the group becomes ready after deploys complete."
5. **Cooperative + RollbackAll validation** at deploy creation time. 400 with explicit reason; no intent or transaction created.
6. **Phase 9 test cases** — happy-path two-phase commit, single-failure rollback, operator-intervention pause-and-resolve, group-readiness gate, master restart mid-transaction, cooperative transactions with safe-window, validation of incompatibility.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Fleet sync mode and scheduled triggers | Phase 10 |
| GC across all three scopes (master cache, relay cache, agent recording cache) with dry-run | Phase 11 |
| Cross-transaction prioritization (transaction A and transaction B both running) | Phase 10 (where the fleet-sync scheduler arbitrates) |
| `OperatorIntervention` UI workflow | Not in Phase 9 scope — Phase 9 exposes the API; the UI is built atop |

### 1.3 Definition of "Tests Pass"

After Phase 9 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-9` and:

- Exit code 0
- All Phase 1–9 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 20 minutes on a developer laptop (regular suite)
- The RollbackAll test reliably observes prepare→rollback→clean-state sequence
- The cooperative+transaction test reliably observes both safe-window signals fire after the prepare phase

---

## 2. What's Under Test

### 2.1 Transaction Concept

A **transaction** is a master-side wrapper around N per-agent intents that need to succeed or fail together. Created when a deploy's target resolves to multiple agents (Fleet, Capability, Group with > 1 member) and the request specifies a coordinating failure policy.

Transaction states:

```
              ┌──────────┐
              │ Preparing│      master dispatched Stage to all targets
              └────┬─────┘
                   │
       ┌───────────┴──────────────┐
       ▼                          ▼
┌────────────────┐            ┌──────────────────┐
│  ReadyToCommit │            │  PrepareFailed   │
└─────┬──────────┘            └────────┬─────────┘
      │ all targets ReadyToActivate    │
      ▼                             ▼
┌────────────┐            ┌──────────────────┐
│ Committing │            │ AwaitingOperator │  (only when policy=OperatorIntervention)
└─────┬──────┘            └────────┬─────────┘
      │ all activates dispatched   │ operator chose Proceed or Cancel
      ▼                             ▼
┌────────────┐            ┌────────────────────────┐
│  Complete  │            │   RolledBack           │
└────────────┘            └────────────────────────┘
       (or)                       (or)
┌────────────────────┐
│  CommitFailed       │  some Activate failed mid-commit
└────────────────────┘
```

`RollbackAll` policy: `PrepareFailed → RolledBack` is automatic (master cancels all Staged intents).

`OperatorIntervention` policy: `PrepareFailed → AwaitingOperator`. Operator decides via one of three endpoints — `POST /api/transactions/{id}/commit?force=true` to continue to `Committing` with whichever agents successfully prepared, or `DELETE /api/transactions/{id}` to cancel and transition to `RolledBack`. (Post-`Complete` rollback uses `POST /api/transactions/{id}/rollback` as a separate operation; see §6.)

### 2.2 Per-Agent Intent Linking

Each transaction has child intents — one per target agent. Existing `IntentSummary` gains a `transactionId` field (null if the intent isn't part of a transaction).

```json
{
  "intentId":      "intent-...",
  "transactionId": "txn-...",
  "kind":          "Deploy",
  "agentId":       "SIM-01",
  "state":         "Staged"
}
```

`GET /api/intents` works as before — flat list. `GET /api/transactions/{id}` returns the coordinated view, including child intents.

### 2.3 Failure Policy on `DeployRequest`

```csharp
public sealed record DeployRequest(
    string IntentId,
    string BundleId,
    string Version,
    TargetSpec Target,
    string Priority,
    DateTimeOffset? Deadline,
    bool? RequireCoordination,                              // null → default per target type
    string? FailurePolicy);                                 // null → default per activation mode
```

The deploy request grew two optional fields in Phase 9 (system design §4.1): `requireCoordination` and `failurePolicy`.

`RequireCoordination` controls whether the deploy is wrapped in a `DeploymentTransaction`:

- `target.type == "Group"`: defaults to `true`. Explicit `false` opts out.
- All other target types: defaults to `false`. Explicit `true` opts in.

When `RequireCoordination` resolves to `false`, the master creates independent per-agent sub-intents (Phase 2+ behaviour, no transaction wrapping); `FailurePolicy` is ignored in that case. When it resolves to `true`, a transaction is created and `FailurePolicy` decides what happens when prepare-phase agents disagree.

`FailurePolicy` values (only meaningful when a transaction is created):

- `RollbackAll` — atomic. Either all agents reach Active or all are rolled back.
- `OperatorIntervention` — atomic with manual recovery on prepare-phase failure.

Tests that need the pre-Phase-9 "each agent independent" behaviour pass `RequireCoordination: false` (or omit it for non-Group targets); tests exercising the new two-phase commit paths pass `RequireCoordination: true` plus their chosen `FailurePolicy`.

When a deploy's target resolves to a single agent and `RequireCoordination` is `true`, a transaction is still created — same coordinator logic, just trivially atomic.

### 2.4 Cooperative + `RollbackAll` Rejection

`POST /api/deploy` validation runs at request time:

```
if request.requireCoordination == true AND request.failurePolicy == "RollbackAll":
    look up bundle.manifest.activation.mode
    if mode == "cooperative-hot-swap":
        return 400 "Cooperative-hot-swap activation is incompatible with RollbackAll: once the safe-window signal has fired, the activation cannot be atomically rolled back."
```

The reasoning is in the message — testable to ensure it's clear to operators. Tests verify the validation fires and no intent/transaction is created.

Compatible combinations:
- cooperative-hot-swap + `RequireCoordination: false` → no transaction; each agent's safe-window flow runs independently (Phase 6 behavior)
- cooperative-hot-swap + `RequireCoordination: true` + `OperatorIntervention` → transaction; prepare phase brings all agents to `ReadyToActivate`; commit phase dispatches Activate to all simultaneously; cooperative gating happens in parallel; once any agent's safe-window fires, that agent activates (no per-agent rollback even on OperatorIntervention)

The second combination needs care: during the cooperative commit phase, the master fires Activate commands to all agents, each agent enters `AwaitingSafeWindow`, apps post flags, signals fire. From the master's perspective the commit succeeded the moment Activate dispatched. Whether each agent actually reaches Active is then per-agent — but by that point the transaction is already `Complete`. Tests verify this is the chosen contract.

### 2.5 Group-Readiness Gate

The system's session-readiness mechanism is a polled query on a group, not a session-start command (the sync system itself has no notion of session lifecycle — it answers "is this group ready" and the external session manager decides what to do):

```
GET /api/groups/{groupId}/readiness

200 OK
{
  "groupId":       "session-A",
  "readyToStart":  true,
  "memberCount":   3,
  "readyCount":    3,
  "missingBundles": []
}

200 OK    (not ready, but request itself succeeds)
{
  "groupId":       "session-A",
  "readyToStart":  false,
  "memberCount":   3,
  "readyCount":    1,
  "missingBundles": [
    { "bundleId": "Cfg-A", "version": "v1", "agentId": "SIM-01", "currentState": "Transferring" },
    { "bundleId": "Cfg-B", "version": "v2", "agentId": "SIM-02", "currentState": "VerificationFailed" }
  ]
}
```

A bundle is considered "missing" if its `defaultScope.requiredForSession == true` and the latest published version isn't Active on every targeted agent in the group.

The endpoint returns 200 in both ready and not-ready cases — it's a *query*, not an action. The `readyToStart` boolean answers the question. Tests poll this in a loop with a bounded timeout, exactly as an external session manager would.

The system does not have a corresponding "end session" concept — group membership is managed via `POST /api/membership` (Phase 3); sessions are external to the sync system and end via operator action in the external session manager.

### 2.6 Master Restart Mid-Transaction

Transaction state is persisted in master's snapshot (Phase 2 snapshot mechanism). After master restart:

- Transactions in `Preparing` / `Committing` are restored
- Child intent states are re-read from the snapshot
- Master checks current agent state via reports during reconnect
- If all child intents already at `ReadyToActivate` and transaction was in `Preparing`: transition to `ReadyToCommit` then `Committing`
- If transaction was in `Committing` and all children Active: transition to `Complete`
- If some children failed: apply the failure policy

This is the same level-triggered pattern as Phase 6 — durable state on both master and agents, ephemeral coordination state recomputed from durable inputs on restart.

---

## 3. Topology

### 3.1 Reused Topologies

Phase 9 reuses earlier shapes:

| Topology | Used by |
|---|---|
| `MasterPlusAgents(N)` with initial group memberships | Standard two-phase commit tests across N targets |
| `CooperativeMultiLogicalNode` | Cooperative + transaction tests |
| `Minimal` | Single-target trivial-transaction edge case |

### 3.2 Initial Group Memberships in Topology

Phase 3's `WithInitialGroupMembership` becomes essential here — Phase 9 tests typically set up agents in a group before deploying Group-scoped bundles with `RollbackAll`:

```csharp
var topo = TestClusterTopologyBuilder.Empty()
    .WithMaster()
    .WithAgent("SIM-01", logicalNodes: new[] { 42 })
    .WithAgent("SIM-02", logicalNodes: new[] { 43 })
    .WithAgent("SIM-03", logicalNodes: new[] { 44 })
    .WithInitialGroupMembership("SIM-01", "session-A")
    .WithInitialGroupMembership("SIM-02", "session-A")
    .WithInitialGroupMembership("SIM-03", "session-A")
    .Build();
```

### 3.3 No Topology-Level Config for Phase 9

Phase 9 introduces no per-process config beyond what's already in place. Failure policies and transaction behavior are runtime requests, not configuration.

---

## 4. Framework Pieces Introduced in Phase 9

### 4.1 Transaction DTOs

```csharp
public sealed record TransactionSummary(
    string TransactionId,
    string BundleId,
    string Version,
    string FailurePolicy,
    string State,                       // Preparing | ReadyToCommit | Committing | Complete | RolledBack | AwaitingOperator | CommitFailed | PrepareFailed
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    int TargetCount,
    int PreparedCount,
    int ActivatedCount,
    int FailedCount);

public sealed record TransactionDetail(
    TransactionSummary Summary,
    IReadOnlyList<TransactionChildIntent> Children,
    IReadOnlyList<TransactionTraceEntry> Trace);

public sealed record TransactionChildIntent(
    string IntentId,
    string AgentId,
    string State,
    DateTimeOffset CreatedAt,
    string? LastError);

public sealed record TransactionTraceEntry(
    DateTimeOffset At,
    string Kind,                        // Created | Prepare | ReadyToCommit | Committed | Resolved | Failed | Rolled
    string? AgentId,
    string? Detail);
```

### 4.2 `TestMasterClient` Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing methods ...

    // Phase 9 additions
    public Task<IReadOnlyList<TransactionSummary>> GetTransactionsAsync(
        CancellationToken ct = default);

    public Task<TransactionDetail> GetTransactionAsync(
        string transactionId, CancellationToken ct = default);

    // Transaction operator resolution — system design uses three distinct endpoints
    // rather than a single resolve endpoint with a kind field
    public Task CancelTransactionAsync(
        string transactionId, CancellationToken ct = default);
    // → DELETE /api/transactions/{id}

    public Task ForceCommitTransactionAsync(
        string transactionId, CancellationToken ct = default);
    // → POST /api/transactions/{id}/commit?force=true
    // Commits despite missing/failed agents during prepare phase

    public Task RollbackTransactionAsync(
        string transactionId, CancellationToken ct = default);
    // → POST /api/transactions/{id}/rollback
    // Operator-initiated rollback, even after Complete

    // Group readiness — polled query, not session-start command
    public Task<GroupReadiness> GetGroupReadinessAsync(
        string groupId, CancellationToken ct = default);
    // → GET /api/groups/{groupId}/readiness

    // Helper: poll readiness until ready or timeout (common test pattern)
    public Task<GroupReadiness> WaitForGroupReadyAsync(
        string groupId, TimeSpan timeout, CancellationToken ct = default);
}

public sealed record GroupReadiness(
    string GroupId,
    bool ReadyToStart,
    int MemberCount,
    int ReadyCount,
    IReadOnlyList<MissingBundle> MissingBundles);

public sealed record MissingBundle(
    string BundleId,
    string Version,
    string AgentId,
    string CurrentState);
```

The `DeployRequest` record gains the optional `Deadline`, `RequireCoordination`, and `FailurePolicy` fields per system design §4.1:

```csharp
public sealed record DeployRequest(
    string IntentId,
    string BundleId,
    string Version,
    TargetSpec Target,
    string Priority,
    DateTimeOffset? Deadline,
    bool? RequireCoordination,                              // null → default per target type
    string? FailurePolicy);                                 // null → default per activation mode
```

Existing tests omit all three optional fields (or pass nulls); Phase 9 tests targeting Group scopes explicitly set `RequireCoordination: true` plus `FailurePolicy: "RollbackAll"` or `"OperatorIntervention"`. Tests that want the pre-Phase-9 independent behaviour for a Group deploy pass `RequireCoordination: false`.

The `DeployResponse` is extended to include `TransactionId` (null when no transaction was created), `State`, `ResolvedAgents`, and `CreatedAt`:

```csharp
public sealed record DeployResponse(
    string IntentId,
    string? TransactionId,                                  // null when RequireCoordination resolved to false
    string State,
    IReadOnlyList<string> ResolvedAgents,
    DateTimeOffset CreatedAt);
```

### 4.3 Diagnostic-Bundle Transactions Section

```json
{
  ...
  "transactions": [
    {
      "transactionId":  "txn-...",
      "bundleId":       "Cfg-A",
      "version":        "v1",
      "failurePolicy":  "RollbackAll",
      "state":          "Preparing",
      "targetCount":    3,
      "preparedCount":  2,
      "activatedCount": 0,
      "failedCount":    0,
      "children":       [ ... per-agent intent summaries ... ],
      "trace":          [ ... ]
    }
  ]
}
```

When a transaction test fails — say "transaction stuck in Preparing" — the diagnostic bundle shows the child-intent breakdown: which agent is which state, where the prepare phase is blocked.

### 4.4 Failure-Capture: Transaction State

Per-test failure capture adds:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  transactions/                          ← new in Phase 9
    {transactionId}-detail.json
  ...
```

Each active or recent transaction at failure time gets its full `TransactionDetail` JSON saved.

### 4.5 `PreparedBundles` Extensions for `requiredForSession`

```csharp
public static class PreparedBundles
{
    // ... existing ...

    // Phase 9: helper for required-for-session bundles
    public static Task<PreparedBundle> RequiredForSessionAsync(
        TestCluster cluster, string bundleId, string version,
        string groupId,
        IReadOnlyDictionary<string, byte[]>? files = null);
}
```

Publishes a Group-scoped bundle with `requiredForSession: true`. Common pattern in Phase 9's session-readiness tests.

### 4.6 Test Helpers for Transaction Lifecycles

```csharp
public static class TransactionAssertions
{
    public static async Task WaitForStateAsync(
        TestCluster cluster, string transactionId, string expectedState,
        TimeSpan? timeout = null);

    public static async Task<TransactionDetail> AssertReachedAsync(
        TestCluster cluster, string transactionId, string finalState);
}
```

Wraps the common eventually-assert pattern with transaction-specific failure messages that include the trace.

---

## 5. Test Fixtures

### 5.1 Reused Bundles

Phase 1's bundles continue to apply. Phase 9 tests mostly use small bundles:
- `SingleSmallFile` — fastest happy path
- `ThreeJsonFiles` — typical Config bundle

### 5.2 Cooperative Bundles

Phase 6's `PreparedBundles.CooperativeAsync` is reused for cooperative-transaction tests.

### 5.3 Network-Failure Patterns

Phase 4's `NetworkFailureRule` is the canonical way to make a single agent fail during prepare. Pattern: inject a persistent `Drop` rule against one specific path so one specific agent's transfer keeps failing while others succeed. After max retries, that agent's child intent reaches `TransferFailed`; the transaction sees one failure.

---

## 6. Test Scenarios

### 6.1 Happy-Path Two-Phase Commit

| Scenario | Topology | Assertion |
|---|---|---|
| 3-agent Group deploy with RollbackAll | `MasterPlusAgents(3)`, all in group "session-A" | Transaction transitions Preparing → Ready → Committing → Complete; all 3 child intents Active; bundle visible as Active on all 3 |
| Single-agent transaction | `Minimal`, agent in group "session-A" | Transaction with 1 child still goes through full state machine; reaches Complete |
| Two consecutive transactions | Deploy two different bundles back-to-back | Both transactions complete; no interference |

### 6.2 RollbackAll on Prepare Failure

| Scenario | Topology | Assertion |
|---|---|---|
| One agent fails during transfer | 3 agents; inject persistent network failure for one | Transaction transitions Preparing → PrepareFailed → RolledBack; failed agent's child intent ends in TransferFailed; other 2 children get Stage cancelled (state back to ReadyToActivate without activating, then cancelled to None) |
| Failed agent's bundle not visible as Active | Same | Bundle's `active/` junction not created; agent's BundleState doesn't show this version as current |
| Successful agents don't have the new version Active | Same | The 2 prepared-but-not-activated agents have the bundle present in `versions/{id}/{v}/` but their active junction still points at whatever was Active before (or doesn't exist if first deploy) |
| Transaction trace records all key transitions | Same | Trace shows: Created, Prepare started, child 1 ready, child 2 ready, child 3 failed, Rolled |

### 6.3 OperatorIntervention on Prepare Failure

| Scenario | Setup | Assertion |
|---|---|---|
| Operator proceeds with partial success | 3 agents; inject failure on one; transaction enters AwaitingOperator; operator resolves with "Proceed" | The 2 ready agents commit and reach Active; the failed agent stays failed; transaction completes Complete (not RolledBack); transaction's `activatedCount == 2`, `failedCount == 1` |
| Operator cancels | Same setup; operator resolves with "Cancel" | Transaction RolledBack; all 3 child intents end without activation |
| Resolve with unknown transactionId | | 404 |
| Resolve already-resolved transaction | Transaction Complete already; operator calls resolve | 409 conflict; no state change |

### 6.4 Cooperative + RollbackAll Rejection

| Scenario | Assertion |
|---|---|
| Publish cooperative bundle, deploy with RollbackAll | 400 from `POST /api/deploy`; response body explains "cooperative-hot-swap activation is incompatible with RollbackAll"; no intent created; no transaction created |
| Cooperative + OperatorIntervention accepted | 200; transaction created |
| Cooperative + RequireCoordination: false accepted | 200; per-agent intents created without transaction wrapper |

### 6.5 Cooperative + OperatorIntervention Transaction

| Scenario | Topology | Assertion |
|---|---|---|
| 3-agent cooperative transaction | `CooperativeMultiLogicalNode` extended (or custom 3-agent topology with fake-apps) | Transaction prepare phase: all agents reach ReadyToActivate; commit phase: Activate dispatched to all; each agent enters AwaitingSafeWindow; apps post flags; each agent activates independently; transaction reaches Complete when commit dispatched (not when all reach Active) |
| One agent's app never posts windowOpen | Same | Transaction Complete (master's commit succeeded); that agent stays in AwaitingSafeWindow indefinitely; operator can cancel the per-agent intent or wait |

### 6.6 Group-Readiness Gate

| Scenario | Setup | Assertion |
|---|---|---|
| All required bundles Active | Deploy `requiredForSession=true` bundle to group; wait Active; `GET /api/groups/session-A/readiness` | 200; readyToStart=true; missingBundles empty |
| One required bundle still Transferring | Query readiness before deploy completes | 200; readyToStart=false; missingBundles lists that bundle with currentState=Transferring |
| Required bundle TransferFailed | Inject persistent failure; query readiness | 200; readyToStart=false; missingBundles lists that bundle with currentState=TransferFailed |
| No required bundles at all | Group with no requiredForSession bundles in fleet | 200; readyToStart=true; missingBundles empty |
| Required bundle on offline agent | Agent disconnected; query readiness | 200; readyToStart=false; currentState reported as "Unreachable" or "Unknown" |
| Empty group | Query readiness for group with no members | 200; readyToStart=true (vacuous); memberCount=0 — system design Phase 9 §7.3 calls this out explicitly |
| Polled readiness becomes true after deploys | Issue deploys, then poll readiness in a loop | Eventually readyToStart=true within timeout; matches the external session manager's expected polling pattern |

### 6.7 Master Restart Mid-Transaction

| Scenario | Phase at restart | Assertion |
|---|---|---|
| Restart during Preparing | Wait until 1 of 3 agents at ReadyToActivate; restart | After restart, master rebuilds state; the 1 ready agent stays at ReadyToActivate; the 2 still-transferring agents continue; transaction reaches ReadyToCommit → Committing → Complete |
| Restart during Committing | Wait until master dispatches Activate to all; restart before all reach Active | After restart, transaction state was Committing; master polls; once all Active, transaction Complete |
| Restart at AwaitingOperator | OperatorIntervention transaction; force failure; restart | After restart, transaction still AwaitingOperator; operator can resolve as before |

### 6.8 Operator Resolution Endpoints

System design Phase 9 §12.1 provides three distinct endpoints for operator-driven transaction outcomes (rather than a single `resolve` endpoint with a kind field).

| Scenario | Endpoint | Assertion |
|---|---|---|
| Cancel during `Preparing` | `DELETE /api/transactions/{id}` | 200; transaction transitions to `RolledBack`; staged-but-not-activated work cancelled on agents |
| Cancel during `AwaitingOperator` (after prepare failure under OperatorIntervention policy) | `DELETE /api/transactions/{id}` | 200; transaction transitions to `RolledBack` |
| Force-commit during `AwaitingOperator` | `POST /api/transactions/{id}/commit?force=true` | 200; transaction transitions to `Committing` with successfully-prepared agents only; failed agents stay at their prior state |
| Rollback after `Complete` (operator-initiated post-commit rollback) | `POST /api/transactions/{id}/rollback` | 200; new rollback transaction created; agents revert to previous Active version |
| Cancel unknown transactionId | `DELETE /api/transactions/{id}` | 404 |
| Cancel already-resolved transaction | `DELETE` on `Complete` or `RolledBack` transaction | 409 with `terminalState` field |
| Force-commit during `Preparing` (not yet failed) | `POST /api/transactions/{id}/commit?force=true` | 409 — only valid from `AwaitingOperator` |

---

## 7. Assertion Patterns

### 7.1 Happy-Path Two-Phase Commit

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task Transaction_RollbackAllPolicy_AllAgentsReachActive()
{
    var topo = TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42 })
        .WithAgent("SIM-02", logicalNodes: new[] { 43 })
        .WithAgent("SIM-03", logicalNodes: new[] { 44 })
        .WithInitialGroupMembership("SIM-01", "session-A")
        .WithInitialGroupMembership("SIM-02", "session-A")
        .WithInitialGroupMembership("SIM-03", "session-A")
        .Build();

    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(
        cluster, "Cfg-A", "v1",
        scope: new BundleScopeSpec(Type: "Group", GroupId: "session-A"));

    var deploy = await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Group", GroupId: "session-A"),
        Priority: "Normal",
        Deadline: null,
        RequireCoordination: true,
        FailurePolicy: "RollbackAll"));

    Assert.NotNull(deploy.TransactionId);

    await TransactionAssertions.WaitForStateAsync(
        cluster, deploy.TransactionId!, "Complete",
        timeout: TimeSpan.FromSeconds(60));

    var txn = await cluster.MasterClient.GetTransactionAsync(deploy.TransactionId!);
    Assert.Equal(3, txn.Summary.ActivatedCount);
    Assert.Equal(0, txn.Summary.FailedCount);

    foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
    {
        var state = await cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("Active", state?.State);
    }
}
```

### 7.2 RollbackAll on Single Failure

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task Transaction_OneAgentFails_RollbackAllPreventsActivation()
{
    var topo = TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42 })
        .WithAgent("SIM-02", logicalNodes: new[] { 43 })
        .WithAgent("SIM-03", logicalNodes: new[] { 44 })
        .WithInitialGroupMembership("SIM-01", "session-A")
        .WithInitialGroupMembership("SIM-02", "session-A")
        .WithInitialGroupMembership("SIM-03", "session-A")
        .Build();

    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(
        cluster, "Cfg-A", "v1",
        scope: new BundleScopeSpec(Type: "Group", GroupId: "session-A"));

    // Inject persistent failure on transfer to SIM-02 only
    // (Range pattern is wildcard since this is a small bundle, single GET)
    await cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
    {
        PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
        Action      = NetworkFailureAction.Drop,
        MatchCount  = null  // persistent
    });

    // We need a way to target this only at SIM-02's requests. The simplest in Phase 9:
    // inject failure briefly so all 3 try but retry timing causes only SIM-02 to fail.
    // For deterministic tests, the framework's network failure middleware needs a per-agent
    // matching extension. (See §11 — locked decision on this.)

    // Alternative for now: inject failure that affects all, but verify ONE specific outcome
    // since RollbackAll → all rolled back is consistent regardless of who failed first.

    var deploy = await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Group", GroupId: "session-A"),
        "Normal", "RollbackAll"));

    await TransactionAssertions.WaitForStateAsync(
        cluster, deploy.TransactionId!, "RolledBack",
        timeout: TimeSpan.FromSeconds(90));

    var txn = await cluster.MasterClient.GetTransactionAsync(deploy.TransactionId!);
    Assert.Equal("RolledBack", txn.Summary.State);
    Assert.Equal(0,            txn.Summary.ActivatedCount);

    // None of the agents have this bundle Active
    foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
    {
        var state = await cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId);
        Assert.True(state is null || state.State != "Active",
            $"{agentId} unexpectedly Active for rolled-back bundle");
    }
}
```

The assertion shape is "no agent is Active for this bundle" — which is the contract of `RollbackAll` regardless of who specifically failed during prepare. Tests don't pin which agent fails; the failure injection acts broadly.

### 7.3 OperatorIntervention with Proceed Resolution

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task Transaction_OperatorIntervention_ProceedWithPartial()
{
    var topo = /* same as §7.2 */;
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(
        cluster, "Cfg-A", "v1",
        scope: new BundleScopeSpec(Type: "Group", GroupId: "session-A"));

    // Inject failure on transfers
    await cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
    {
        PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/*",
        Action      = NetworkFailureAction.Drop,
        MatchCount  = 1   // first request only — most agents will retry and succeed; one might persistently fail
    });

    var deploy = await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Group", GroupId: "session-A"),
        "Normal", "OperatorIntervention"));

    // Wait until the transaction enters AwaitingOperator (any non-progressing state is the cue)
    // For OperatorIntervention with MatchCount=1, retries will eventually succeed —
    // so this test specifically uses MatchCount=null on ONE agent to ensure intervention.
    // Phase 9 framework needs per-agent failure injection (see locked decisions).

    // After AwaitingOperator: operator force-commits with the prepared agents
    // (system design uses three distinct endpoints; here we want "proceed with what succeeded")
    await TransactionAssertions.WaitForStateAsync(
        cluster, deploy.TransactionId!, "AwaitingOperator",
        timeout: TimeSpan.FromSeconds(60));

    await cluster.MasterClient.ForceCommitTransactionAsync(deploy.TransactionId!);
    // → POST /api/transactions/{id}/commit?force=true

    await TransactionAssertions.WaitForStateAsync(
        cluster, deploy.TransactionId!, "Complete",
        timeout: TimeSpan.FromSeconds(60));

    var txn = await cluster.MasterClient.GetTransactionAsync(deploy.TransactionId!);
    Assert.True(txn.Summary.ActivatedCount >= 2);   // at least 2 of 3 succeeded
    Assert.True(txn.Summary.FailedCount >= 1);
}
```

### 7.4 Cooperative + RollbackAll Rejection

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task Deploy_CooperativeBundleWithRollbackAll_RejectedAtCreate()
{
    var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
    {
        await cluster.MasterClient.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
            new TargetSpec("Fleet"),
            "Normal", "RollbackAll"));
    });

    Assert.Contains("cooperative-hot-swap", ex.Message, StringComparison.OrdinalIgnoreCase);
    Assert.Contains("RollbackAll",          ex.Message);

    // Verify no transaction or intent was created
    var transactions = await cluster.MasterClient.GetTransactionsAsync();
    Assert.DoesNotContain(transactions, t => t.BundleId == bundle.BundleId);
    var intents = await cluster.MasterClient.GetIntentsAsync();
    Assert.DoesNotContain(intents, i => i.BundleId == bundle.BundleId);
}
```

`TestMasterClient`'s `DeployAsync` raises `HttpRequestException` (or a typed equivalent) on non-2xx responses; the framework's wrapper preserves the response body in the message so tests can assert on its content.

### 7.5 Session Readiness — Ready

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task GroupReadiness_AllRequiredBundlesActive_ReadyToStartTrue()
{
    var topo = /* 2 agents in group "session-A" */;
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var required = await PreparedBundles.RequiredForSessionAsync(
        cluster, "Cfg-Required", "v1", groupId: "session-A");

    // Deploy and wait for Active on all in group
    var deploy = await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), required.BundleId, required.Version,
        new TargetSpec("Group", GroupId: "session-A"),
        "Normal", "RollbackAll"));

    await TransactionAssertions.WaitForStateAsync(
        cluster, deploy.TransactionId!, "Complete");

    // Readiness query should report ready
    var readiness = await cluster.MasterClient.GetGroupReadinessAsync("session-A");

    Assert.True(readiness.ReadyToStart);
    Assert.Empty(readiness.MissingBundles);
    Assert.Equal(readiness.MemberCount, readiness.ReadyCount);
}
```

### 7.6 Group Readiness — Polling Pattern

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task GroupReadiness_PolledUntilReady_EventuallyReachesReady()
{
    var topo = /* 2 agents in group "session-A" */;
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var required = await PreparedBundles.RequiredForSessionAsync(
        cluster, "Cfg-Required", "v1", groupId: "session-A");

    // Issue deploy but don't wait
    _ = cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), required.BundleId, required.Version,
        new TargetSpec("Group", GroupId: "session-A"),
        "Normal", "RollbackAll"));

    // Initially not ready
    var initial = await cluster.MasterClient.GetGroupReadinessAsync("session-A");
    Assert.False(initial.ReadyToStart);
    Assert.NotEmpty(initial.MissingBundles);

    // Poll until ready (the external session manager's pattern)
    var ready = await cluster.MasterClient.WaitForGroupReadyAsync(
        "session-A", TimeSpan.FromSeconds(60));

    Assert.True(ready.ReadyToStart);
    Assert.Empty(ready.MissingBundles);
}
```

### 7.6b Group Readiness — Missing Bundles Detail

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task GroupReadiness_MissingRequiredBundle_ReportsCurrentState()
{
    var topo = /* 2 agents in group "session-A" */;
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var required = await PreparedBundles.RequiredForSessionAsync(
        cluster, "Cfg-Required", "v1", groupId: "session-A");

    // Inject persistent failure so transfer never completes
    await cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
    {
        PathPattern = "/content/bundles/Cfg-Required/v1/*",
        Action      = NetworkFailureAction.Drop,
        MatchCount  = null
    });

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), required.BundleId, required.Version,
        new TargetSpec("Group", GroupId: "session-A"),
        Priority: "Normal", Deadline: null,
        RequireCoordination: false, FailurePolicy: null));   // independent so it doesn't roll back; agents just keep failing

    // Wait until at least one agent shows the failure
    await cluster.EventuallyAsync(async () =>
    {
        var fleet = await cluster.MasterClient.GetFleetAsync();
        return fleet.Agents.Any(a => a.BundleStates.Any(b =>
            b.BundleId == required.BundleId && b.State is "TransferFailed" or "Transferring"));
    },
    description: "at least one agent shows transfer trouble");

    // Readiness query reports not-ready with details
    var readiness = await cluster.MasterClient.GetGroupReadinessAsync("session-A");

    Assert.False(readiness.ReadyToStart);
    Assert.NotEmpty(readiness.MissingBundles);
    Assert.All(readiness.MissingBundles, m => Assert.Equal(required.BundleId, m.BundleId));
}
```

### 7.7 Master Restart Mid-Transaction

```csharp
[Fact]
[Trait("Phase", "9")]
public async Task Transaction_MasterRestartDuringPreparing_ResumesToComplete()
{
    var topo = /* 3 agents in group "session-A" */;
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.MediumZipAsync(cluster, "Cfg-A", "v1",
        scope: new BundleScopeSpec(Type: "Group", GroupId: "session-A"));

    var deploy = await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Group", GroupId: "session-A"),
        "Normal", "RollbackAll"));

    // Wait until transaction is Preparing with at least 1 agent ready
    await cluster.EventuallyAsync(async () =>
    {
        var txn = await cluster.MasterClient.GetTransactionAsync(deploy.TransactionId!);
        return txn.Summary.State == "Preparing" && txn.Summary.PreparedCount >= 1;
    },
    description: "transaction in Preparing with partial progress");

    // Force snapshot, then restart master
    await cluster.MasterClient.ForceSnapshotAsync();
    await cluster.Master.RestartAsync(CancellationToken.None);

    // After restart, transaction should still exist and eventually complete
    await TransactionAssertions.WaitForStateAsync(
        cluster, deploy.TransactionId!, "Complete",
        timeout: TimeSpan.FromSeconds(120));

    // All 3 agents Active
    foreach (var agentId in new[] { "SIM-01", "SIM-02", "SIM-03" })
    {
        var state = await cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId);
        Assert.Equal("Active", state?.State);
    }
}
```

---

## 8. Logging and Diagnostics

### 8.1 Transaction Trace in Diagnostic Bundle

Per §4.3, the diagnostic bundle's `transactions[]` section gives an AI agent the complete coordinator-side view of every in-flight transaction at failure time. A test failure on "transaction stuck in Preparing" is diagnosable from the bundle: see which children are ready, which are still progressing, which trace entries appear.

### 8.2 Per-Transaction Trace

The transaction's `trace[]` field records each state transition with timestamp, kind, optional agent ID, and detail. Tests don't typically assert on individual trace entries (per Phase 2's locked decision — "key milestones, not every transition"), but the trace is invaluable for forensic inspection after a test fails.

### 8.3 Group-Readiness Query Results in Logs

`GET /api/groups/{groupId}/readiness` produces a structured log entry at Debug level for each query (Info level when the result transitions ready ↔ not-ready):

```json
{
  "@t": "...",
  "@l": "Information",
  "@m": "group-readiness changed: {GroupId} readyToStart={ReadyToStart} missing={MissingCount}",
  "GroupId":       "session-A",
  "ReadyToStart":  false,
  "MissingCount":  2,
  "Missing": [
    { "bundleId": "Cfg-Required", "agentId": "SIM-01", "currentState": "Transferring" }
  ]
}
```

For tests that fail on "the group should have become ready", the log shows what was actually missing and when the readiness state changed.

### 8.4 Failure-Capture: Transaction Detail

Per §4.4, each active or recent transaction's detail JSON is saved to artifacts. Tests inspecting "why didn't the rollback happen" can read the transaction detail file directly and trace the master's coordinator decisions.

---

## 9. CI/CD Integration

### 9.1 Phase 9 Workflow

```yaml
# .github/workflows/phase9-tests.yml
name: Phase 9 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase9:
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

      - name: Run Phase 1-9 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-9

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase9-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase9-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Local Developer Usage

```pwsh
.\scripts\run-tests.ps1 -Phase 9              # only Phase 9
.\scripts\run-tests.ps1 -Phase 1-9            # full regression
```

Timeout budgets: Phase 9 suite ~3 minutes, Phase 1-9 combined ~20 minutes.

### 9.3 Resource Bounds

Phase 9's largest topology is 4-agent (1 master + 3 agents, optionally with fake-apps for cooperative tests). No new Heavy-tagged tests in Phase 9.

---

## 10. Implementation Sequence

1. **DTOs**: `TransactionSummary`, `TransactionDetail`, `TransactionChildIntent`, `TransactionTraceEntry`, `GroupReadiness`, `MissingBundle`. Extend `DeployRequest` and `DeployResponse`. Round-trip serialization tests.

2. **Master-side Transaction coordinator** — state machine, child-intent tracking, snapshot persistence. Unit tests at coordinator level.

3. **`POST /api/deploy` validation** — reject cooperative + RollbackAll. Tests via direct HTTP.

4. **`GET /api/transactions`, `GET /api/transactions/{id}`** endpoints. Tests with synthetic transactions.

5. **Three operator-resolution endpoints**: `DELETE /api/transactions/{id}` (cancel), `POST /api/transactions/{id}/commit?force=true` (proceed despite failures), `POST /api/transactions/{id}/rollback` (post-commit rollback). Tests.

6. **`GET /api/groups/{groupId}/readiness`** + readiness computation logic. Tests with various missing-bundle scenarios.

7. **`TestMasterClient` extensions** wrapping the above (`CancelTransactionAsync`, `ForceCommitTransactionAsync`, `RollbackTransactionAsync`, `GetGroupReadinessAsync`, `WaitForGroupReadyAsync`). Tests.

8. **`TransactionAssertions` helpers**. Tests.

9. **First end-to-end Phase 9 test**: §7.1 happy-path two-phase commit with RollbackAll.

10. **RollbackAll on failure**: §7.2. Note that this requires per-agent failure injection to be deterministic; see §11.

11. **OperatorIntervention with ForceCommit and Cancel**: §7.3 plus the Cancel variant.

12. **Cooperative + RollbackAll rejection**: §7.4.

13. **Cooperative + OperatorIntervention transaction** end-to-end (§6.5): all agents reach AwaitingSafeWindow during commit, apps post, all activate.

14. **Group readiness — Ready** (§7.5), **Polling pattern** (§7.6), and **Missing bundle detail** (§7.6b) tests.

15. **Master restart mid-transaction** (§7.7) — three variants for Preparing, Committing, AwaitingOperator.

17. **Per-agent network failure injection extension** — the framework's `NetworkFailureRule` gets an optional `AgentIdFilter` field. The middleware identifies the calling agent from connection metadata (port-source mapping or explicit agent-id header) and applies the rule only to matching connections. Required for deterministic RollbackAll/OperatorIntervention tests.

18. **Diagnostic-bundle `transactions[]`** populated. Tests.

19. **Failure-capture extension**: per-transaction detail files. Tests with deliberate failure.

20. **Phase 9 workflow YAML** committed.

After step 20, Phase 9 testing is complete.

---

## 11. Locked Decisions

**`RequireCoordination` defaults per target type; `FailurePolicy` is only meaningful when coordination is required.** Per system design §4.1, `requireCoordination` defaults to `true` for `target.type == "Group"` and `false` otherwise. When it resolves to `false`, the master creates independent per-agent sub-intents (Phase 3 through Phase 8 behaviour) and `failurePolicy` is ignored. When it resolves to `true`, a `DeploymentTransaction` is created and `failurePolicy` decides what happens on prepare-phase disagreement (`RollbackAll` or `OperatorIntervention`). Phase 9 doesn't retroactively wrap earlier-phase tests in transactions — they continue to run with `requireCoordination: false` (the non-Group default) or by explicit override.

**Single-target transactions are still transactions.** A deploy with one target and `RollbackAll` creates a transaction with one child. The transaction reaches Complete normally; the single-failure case reaches RolledBack. Edge case explicitly supported, not special-cased.

**Cooperative + RollbackAll is rejected at deploy creation time.** Validated before any intent or transaction is created. The 400 response includes the specific reason string. Phase 6's deferred check now lives here, with the explicit test (§7.4) verifying the rejection.

**Cooperative + OperatorIntervention is permitted but with caveats.** The transaction reaches Complete when commit dispatches (master's perspective), not when all agents activate (per-agent cooperative gating runs afterward). Tests verify this contract — operators understand "Complete" means "command dispatched", not "all agents successfully Active."

**Transaction state is persisted in master snapshot.** Restart resumes from durable state; the coordinator re-evaluates failure policies based on current child-intent states (which are themselves durable per Phase 2's BundleState persistence on agents).

**Group-readiness check is a polled query.** `GET /api/groups/{groupId}/readiness` evaluates against master's current state — it's a fast read operation, not a long-running one. The endpoint returns 200 in both ready and not-ready cases; the `readyToStart` boolean answers the question. Tests and the external session manager poll this in a loop with a bounded timeout.

**Per-agent network failure injection** is added in Phase 9. `NetworkFailureRule.AgentIdFilter` (optional) restricts a rule's match to requests originating from a specific agent. The middleware identifies the source by reading a test-only HTTP header that agents include in their requests when `Testing.Enabled` is true. Production agents don't send this header; the field is irrelevant outside tests.

**Operator transaction resolution uses three distinct endpoints**, not a single resolve endpoint. `DELETE /api/transactions/{id}` cancels (during Preparing or AwaitingOperator); `POST /api/transactions/{id}/commit?force=true` proceeds with whichever agents successfully prepared; `POST /api/transactions/{id}/rollback` rolls back even after Complete. This matches the system design (Phase 9 §12.1) — distinct verbs for distinct intents avoids ambiguity in the API.

**Transaction-trace assertions use the key-milestones-in-order pattern** (Phase 2 §11). Tests assert `Preparing`, then (terminal state). Intermediate states (`ReadyToCommit`, `Committing`) may or may not appear as distinct trace entries.

**`requiredForSession` evaluation considers latest published version.** A bundle with three published versions where only v1 is required-for-session... ambiguous: does v1 still apply, or only the latest? Decision: the latest published version's flag is what counts. If v3 has `requiredForSession: false`, the readiness check ignores the bundle entirely (even if older versions had the flag).

**The sync system has no concept of session lifecycle.** Sessions are external; the sync system answers readiness queries. There is no `POST /api/sessions/start` or `POST /api/sessions/end` endpoint. Group membership (Phase 3's `POST /api/membership`) is what changes; the external session manager handles "start" and "end" as its own workflow built atop membership changes and readiness polls.

**Failure-capture includes per-transaction detail files.** Adds < 50 KB per transaction. Acceptable.
