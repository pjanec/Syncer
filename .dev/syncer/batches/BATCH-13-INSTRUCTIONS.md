# BATCH-13 Instructions — Phase 9: Coordinated Deployment (Two-Phase Commit)

**Batch:** BATCH-13  
**Phase:** 9  
**Tasks:** SYN-P9-001 through SYN-P9-012  

---

## Primary Design References

Read these before starting:
- `d:\Work\Syncer\doc\phase9_design.md` — full production design
- `d:\Work\Syncer\doc\phase9_test_design.md` — full test design
- `d:\Work\Syncer\doc\TASK-DETAIL.md` — tasks SYN-P9-001 through SYN-P9-012

---

## Current Codebase State (important context)

**Agent state machine** already implements `ReadyToActivate`:
- After staging, agent enters `State = "ReadyToActivate"`, reports it to master, then **waits** for an explicit `Activate` command
- `HandleActivateAsync` and `HandleStageAsync` already exist in `StateMachineRunner.cs`
- The agent's behavior is correct; Phase 9 only changes the **master's** dispatch logic

**Master current behavior for ReadyToActivate**:  
Currently when an agent reports `ReadyToActivate`, the master's `ReportStatus` handler immediately dispatches `Activate`. In Phase 9, for **coordinated** transactions, the master must instead wait until ALL required agents reach `ReadyToActivate` before dispatching `Activate` to any of them.

**Backward compatibility constraint**:
- `DeployRequest` currently has no `RequireCoordination` or `FailurePolicy` fields. Add them as `nullable` optional fields — existing tests that don't set these fields must continue to compile and work.
- For Group-scoped deploys, the design says `RequireCoordination` defaults to `true`. However, existing Phase 3 tests deploy Group bundles and expect immediate activation without transactions. **Either**: update existing Phase 3 tests to pass `RequireCoordination: false` explicitly, OR make the production default `false` (requiring Phase 9 tests to explicitly pass `true`). The latter is safer for avoiding regressions. Choose the approach that keeps Phase 3 tests green.

---

## Implementation Plan

### Task 1: Contracts Extensions (SYN-P9-001, SYN-P9-009)

**File: `src/SyncSystem.Contracts/Contracts.cs`**

1. Add `Rollback` to the `Command.Action` string constants (no enum needed — it's already a string in the existing `Command` record). Document valid values: `"Stage"`, `"Activate"`, `"Cancel"`, `"Verify"`, `"CacheWarm"`, `"UploadRecording"`, `"DownloadRecording"`, `"EvictSession"`, `"Rollback"` (new).

2. Extend `DeployRequest` with optional fields:
```csharp
public sealed record DeployRequest(
    string IntentId,
    string BundleId,
    string Version,
    TargetSpec Target,
    string Priority = "Normal",
    DateTimeOffset? Deadline = null,          // already used by some tests
    bool? RequireCoordination = null,         // null = use server default per target type
    string? FailurePolicy = null);            // null = "RollbackAll" for non-cooperative; "OperatorIntervention" for cooperative
```

3. Extend `DeployResponse` (currently `record DeployResponse(IReadOnlyList<IntentSummary> Intents)`):
```csharp
public sealed record DeployResponse(
    IReadOnlyList<IntentSummary> Intents,
    string? TransactionId = null,
    string? State = null,
    IReadOnlyList<string>? ResolvedAgents = null,
    DateTimeOffset? CreatedAt = null);
```

4. Extend `IntentSummary` with optional `TransactionId`:
```csharp
public sealed record IntentSummary(
    string IntentId,
    string AgentId,
    string BundleId,
    string Version,
    string State,
    DateTimeOffset CreatedAt,
    string Kind = "Deploy",
    string? TransactionId = null);           // new in Phase 9; null when not part of a transaction
```

---

### Task 2: DeploymentTransaction Aggregate (SYN-P9-001)

**New file: `src/SyncSystem.Master/Services/DeploymentTransactionService.cs`**

Implement all types and the service:

```csharp
// Types (can also live in Models/TransactionModels.cs)
public enum TransactionState { Pending, Preparing, ReadyToCommit, Committing, Complete, PrepareFailed, AwaitingOperator, CommitFailed, RollingBack, RolledBack, Cancelled }
public enum FailurePolicy { RollbackAll, OperatorIntervention }
public enum AgentTxStage { Pending, Preparing, Ready, Activating, Active, Failed, RolledBack }

public sealed record AgentTxState(string AgentId, AgentTxStage Stage, string? PreviousVersion, DateTimeOffset UpdatedAt, string? Error);

public sealed record DeploymentTransaction(
    string TransactionId,
    string BundleId,
    string Version,
    string Scope,                // "Group:{groupId}"
    FailurePolicy FailurePolicy,
    TransactionState State,
    IReadOnlySet<string> RequiredAgents,
    IReadOnlyDictionary<string, AgentTxState> AgentStates,  // mutable snapshot via "with"
    IReadOnlyList<string> SubIntentIds,
    IReadOnlyList<string> CommitIntentIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? CommittedAt,
    DateTimeOffset? CompletedAt);
```

`IDeploymentTransactionService` interface:
```csharp
public interface IDeploymentTransactionService
{
    Task<DeploymentTransaction> CreateAsync(string bundleId, string version, string scope,
        FailurePolicy failurePolicy, IReadOnlySet<string> requiredAgents, CancellationToken ct);

    Task ObserveAgentStateAsync(string bundleId, string version, string agentId,
        string bundleState, CancellationToken ct);

    Task<DeploymentTransaction?> GetAsync(string transactionId, CancellationToken ct);
    Task<IReadOnlyList<DeploymentTransaction>> ListAsync(CancellationToken ct);

    Task CancelAsync(string transactionId, bool rollback, CancellationToken ct);
    Task ForceCommitAsync(string transactionId, CancellationToken ct);
    Task RollbackAsync(string transactionId, CancellationToken ct);
}
```

Key service implementation points:
- In-memory `ConcurrentDictionary<string, DeploymentTransaction>` storage
- `CreateAsync`: creates transaction, dispatches Stage sub-intents in parallel via `Task.WhenAll`, returns transaction in `Preparing` state
- `ObserveAgentStateAsync`: maps `bundleState` string → `AgentTxStage` (see mapping table below), updates `AgentStates`, calls `EvaluateTransitionAsync`
- `EvaluateTransitionAsync`: if all RequiredAgents have `Stage == Ready` in `Preparing` → auto-transition to `ReadyToCommit → Committing`
- Enforce one-active-transaction-per-(`bundleId`, `groupId`): return 409 if a non-terminal transaction exists for the same bundle+group

**BundleState → AgentTxStage mapping** (from phase9_design.md §10.3):
```
"Queued" | "Transferring" | "Transferred" | "Verifying" | "Staged" → Preparing
"ReadyToActivate" → Ready
"Activating" | "AwaitingSafeWindow" → Activating
"Active" → Active (only for target version)
"TransferFailed" | "VerificationFailed" | "ActivationFailed" → Failed
```

---

### Task 3: Master's ReadyToActivate Handler — Transactional vs. Non-Transactional

**File: `src/SyncSystem.Master/Hubs/SyncHub.cs`** (or wherever `ReportStatus` is handled)

Current behavior: when agent reports `ReadyToActivate`, master immediately dispatches `Activate`.

Phase 9 new behavior:
```
when agent reports ReadyToActivate for bundleId + version:
    check if there is an active transaction that covers this agent + bundleId + version
    if YES → call txService.ObserveAgentStateAsync(bundleId, version, agentId, "ReadyToActivate", ct)
              (the transaction service will auto-dispatch Activate when all agents are Ready)
    if NO  → dispatch Activate command immediately (non-coordinated path, same as before)
```

The non-coordinated path MUST still work for backward compatibility with Phase 3-8 tests.

---

### Task 4: Rollback on Agent (SYN-P9-007)

**File: `src/SyncSystem.Agent/StateMachineRunner.cs`**

Add `HandleRollbackAsync`:
```csharp
private async Task HandleRollbackAsync(Command cmd, CancellationToken ct)
{
    var bundleId = cmd.BundleId!;
    var targetVersion = cmd.Version!;

    // 1. Check target version on disk
    var installed = await _db.GetInstalledVersionAsync(bundleId, targetVersion, ct);
    if (installed is null || !Directory.Exists(installed.LocalPath))
    {
        await AckAsync(cmd.CommandId, "Failed", $"Rollback target {targetVersion} not on disk", ct);
        return;
    }

    // 2. Repoint active junction
    var activePath = Path.Combine(_dataRoot, "active", bundleId);
    _junctionWriter.Repoint(activePath, installed.LocalPath);  // or DirectorySwapActivator

    // 3. Update InstalledVersion row: mark current active as RolledBack
    await _db.MarkVersionRolledBackAsync(bundleId, targetVersion, ct);

    // 4. Update BundleState
    await _db.UpsertBundleStateAsync(new BundleStateRow
    {
        BundleId = bundleId,
        State = "Active",
        Version = targetVersion,
        ProgressPct = 100,
    }, ct);

    // 5. Report + Ack
    await SafeReportAsync(bundleId, targetVersion, "Active", 100, ct);
    await AckAsync(cmd.CommandId, "Complete", null, ct);
}
```

Also dispatch `HandleRollbackAsync` from the command dispatcher where other command types are handled.

---

### Task 5: Transaction REST API Endpoints (SYN-P9-009)

**New file: `src/SyncSystem.Master/Endpoints/TransactionEndpoints.cs`**

```csharp
app.MapGet("/api/transactions", async (IDeploymentTransactionService txService, string? state, string? bundleId, CancellationToken ct) => {
    var list = await txService.ListAsync(ct);
    // filter by state/bundleId if provided
    return list.Select(t => t.ToSummary());
});

app.MapGet("/api/transactions/{transactionId}", async (string transactionId, IDeploymentTransactionService txService, CancellationToken ct) => {
    var t = await txService.GetAsync(transactionId, ct);
    return t is null ? Results.NotFound() : Results.Ok(t.ToDetail());
});

app.MapDelete("/api/transactions/{transactionId}", async (string transactionId, IDeploymentTransactionService txService, [FromQuery] bool rollback = false, CancellationToken ct) => {
    await txService.CancelAsync(transactionId, rollback, ct);
    // 200/404/409
});

app.MapPost("/api/transactions/{transactionId}/commit", async (string transactionId, IDeploymentTransactionService txService, CancellationToken ct) => {
    await txService.ForceCommitAsync(transactionId, ct);
});

app.MapPost("/api/transactions/{transactionId}/rollback", async (string transactionId, IDeploymentTransactionService txService, CancellationToken ct) => {
    await txService.RollbackAsync(transactionId, ct);
});
```

**Group readiness endpoint:**
```csharp
app.MapGet("/api/groups/{groupId}/readiness", async (string groupId, ISessionReadinessService svc, CancellationToken ct) => {
    return await svc.ComputeReadinessAsync(groupId, ct);
});
```

**Modify `POST /api/deploy`** to:
- Accept `RequireCoordination` and `FailurePolicy` from `DeployRequest`
- If `RequireCoordination` resolves to `true` → create transaction → return `DeployResponse` with `TransactionId`
- If `RequireCoordination` resolves to `false` → existing flow, return `DeployResponse` with `TransactionId: null`
- Validate cooperative + RollbackAll: `400` if bundle's `activationMode == "cooperative-hot-swap"` and `failurePolicy == "RollbackAll"`

---

### Task 6: Session Readiness Service (SYN-P9-008)

**New file: `src/SyncSystem.Master/Services/SessionReadinessService.cs`**

```csharp
public interface ISessionReadinessService {
    Task<GroupReadinessResult> ComputeReadinessAsync(string groupId, CancellationToken ct);
}
```

Computation logic (per phase9_design.md §7.2 and §13.2):
- Members = agents with `currentGroupId == groupId`
- Required bundles = bundles where `defaultScope.groupId == groupId AND requiredForSession == true`
- For each member × required bundle: check if agent's Active version == bundle's latest published version
- Return `readyToStart: bool`, per-agent breakdown, `memberAgents`, `missingBundles`
- Empty group → `readyToStart: true`, `memberCount: 0`

---

### Task 7: Master Snapshot v4 (SYN-P9-001, SYN-P9-002)

**File: `src/SyncSystem.Master/Services/SnapshotService.cs`** (or wherever snapshot is written)

- Bump schema version to 4
- Add `transactions[]` array to snapshot: serialize all non-GC'd transactions
- On load: if schema version < 4, hydrate `transactions` as empty list
- On startup with transactions in `Preparing` or `Committing`: restore transactions and resume state evaluation as agents reconnect

---

### Task 8: Test Framework Additions (SYN-P9-010)

**File: `test/SyncSystem.Tests.Integration/Framework/TransactionDtos.cs`** (new)

```csharp
public sealed record TransactionSummary(
    string TransactionId, string BundleId, string Version,
    string FailurePolicy, string State,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt,
    int TargetCount, int PreparedCount, int ActivatedCount, int FailedCount);

public sealed record TransactionDetail(
    TransactionSummary Summary,
    IReadOnlyList<TransactionChildIntent> Children,
    IReadOnlyList<TransactionTraceEntry> Trace);

public sealed record TransactionChildIntent(
    string IntentId, string AgentId, string State,
    DateTimeOffset CreatedAt, string? LastError);

public sealed record TransactionTraceEntry(
    DateTimeOffset At, string Kind, string? AgentId, string? Detail);

public sealed record GroupReadiness(
    string GroupId, bool ReadyToStart, int MemberCount, int ReadyCount,
    IReadOnlyList<MissingBundle> MissingBundles);

public sealed record MissingBundle(
    string BundleId, string Version, string AgentId, string CurrentState);
```

**File: `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs`** (modify)

Add:
```csharp
Task<IReadOnlyList<TransactionSummary>> GetTransactionsAsync(string? state = null, string? bundleId = null, CancellationToken ct = default);
Task<TransactionDetail?> GetTransactionAsync(string transactionId, CancellationToken ct = default);
Task<HttpResponseMessage> CancelTransactionRawAsync(string transactionId, bool rollback = false, CancellationToken ct = default);
Task CancelTransactionAsync(string transactionId, bool rollback = false, CancellationToken ct = default);
Task<HttpResponseMessage> ForceCommitTransactionRawAsync(string transactionId, CancellationToken ct = default);
Task ForceCommitTransactionAsync(string transactionId, CancellationToken ct = default);
Task RollbackTransactionAsync(string transactionId, CancellationToken ct = default);
Task<GroupReadiness> GetGroupReadinessAsync(string groupId, CancellationToken ct = default);
Task<GroupReadiness> WaitForGroupReadyAsync(string groupId, TimeSpan timeout, CancellationToken ct = default);
```

**File: `test/SyncSystem.Tests.Integration/Framework/TransactionAssertions.cs`** (new)

```csharp
public static class TransactionAssertions
{
    public static async Task WaitForStateAsync(
        TestMasterClient masterClient, string transactionId, string expectedState,
        TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var t = timeout ?? TimeSpan.FromSeconds(60);
        var deadline = DateTimeOffset.UtcNow + t;
        TransactionDetail? lastDetail = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            lastDetail = await masterClient.GetTransactionAsync(transactionId, ct);
            if (lastDetail?.Summary.State == expectedState) return;
            if (IsTerminalState(lastDetail?.Summary.State) && lastDetail?.Summary.State != expectedState)
                throw new InvalidOperationException(
                    $"Transaction {transactionId} reached terminal state '{lastDetail?.Summary.State}' but expected '{expectedState}'. " +
                    $"Trace: {JsonSerializer.Serialize(lastDetail?.Trace)}");
            await Task.Delay(500, ct);
        }
        throw new TimeoutException(
            $"Transaction {transactionId} did not reach '{expectedState}' within {t}. " +
            $"Last state: '{lastDetail?.Summary.State}'. " +
            $"Trace: {JsonSerializer.Serialize(lastDetail?.Trace)}");
    }

    private static bool IsTerminalState(string? state) =>
        state is "Complete" or "RolledBack" or "Cancelled";
}
```

**File: `test/SyncSystem.Tests.Integration/Framework/PreparedBundles.cs`** (modify)

Add:
```csharp
// Phase 9: required-for-session bundle
public static Task<PreparedBundle> RequiredForSessionAsync(
    TestCluster cluster, string bundleId, string version,
    string groupId, IReadOnlyDictionary<string, byte[]>? files = null)
```

Publishes a Group-scoped bundle with `requiredForSession: true`.

---

### Task 9: Phase 9 Integration Tests (SYN-P9-011)

**New file: `test/SyncSystem.Tests.Integration/Phase9/Phase9IntegrationTests.cs`**  
**New file: `test/SyncSystem.Tests.Integration/Phase9/Phase9CollectionDef.cs`**

Use `[Trait("Phase", "9")]` on all test methods.

**Standard topology helper:**
```csharp
private static TestClusterTopology ThreeAgentGroupTopo(string groupId = "session-A") =>
    TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42 })
        .WithAgent("SIM-02", logicalNodes: new[] { 43 })
        .WithAgent("SIM-03", logicalNodes: new[] { 44 })
        .WithInitialGroupMembership("SIM-01", groupId)
        .WithInitialGroupMembership("SIM-02", groupId)
        .WithInitialGroupMembership("SIM-03", groupId)
        .Build();
```

**Required test methods** (implement ALL of these):

```
// ── Happy Path ─────────────────────────────────────────────────────────────
P9T001: Transaction_RollbackAll_ThreeAgents_AllReachActive
  - ThreeAgentGroupTopo; RollbackAll; WaitForStateAsync("Complete", 90s)
  - Assert ActivatedCount==3, FailedCount==0; all agents BundleState=="Active"
  - Assert deploy response TransactionId non-null

P9T002: Transaction_SingleAgent_FullStateMachineCompletes
  - 1-agent group; RequireCoordination:true; WaitForStateAsync("Complete", 60s)
  - Assert ActivatedCount==1

P9T003: Transaction_TwoConsecutive_BothComplete_NoInterference
  - Deploy two different bundles back-to-back; both reach Complete; no 409

// ── RollbackAll Failures ──────────────────────────────────────────────────
P9T004: Transaction_OneAgentFailsDuringPrepare_RollbackAll_ReachesRolledBack
  - 3 agents; inject persistent network failure on all transfer paths (MatchCount=null)
  - WaitForStateAsync("RolledBack", 90s)
  - Assert 0 agents have new version Active; ActivatedCount==0

P9T005: Transaction_CommitPhaseFailure_RollbackAll_RevertsActivatedAgents
  - Need to inject ActivationFailed on one agent during commit
  - Use failure injection (StubEngine?) to make activation fail
  - Assert: agents that activated get Rollback; BundleState reverts to PreviousVersion
  - State reaches RolledBack

// ── OperatorIntervention ──────────────────────────────────────────────────
P9T006: Transaction_OperatorIntervention_EntersAwaitingOperator
  - 3 agents; inject persistent failure; OperatorIntervention policy
  - WaitForStateAsync("AwaitingOperator", 90s)
  - Assert transaction stays AwaitingOperator for at least 5 seconds (it doesn't auto-resolve)

P9T007: Transaction_OperatorIntervention_ProceedWithForceCommit
  - Same as P9T006; once AwaitingOperator:
  - ForceCommitTransactionAsync
  - WaitForStateAsync("Complete", 60s)
  - Assert ActivatedCount >= 2, FailedCount >= 1

P9T008: Transaction_OperatorIntervention_Cancel_TransitionsToCancelled
  - Same as P9T006; once AwaitingOperator:
  - CancelTransactionAsync
  - WaitForStateAsync("Cancelled", 30s)
  - Assert no agents activate

// ── Cooperative Validation ─────────────────────────────────────────────────
P9T009: Deploy_CooperativeBundle_WithRollbackAll_Returns400
  - Publish cooperative-hot-swap bundle
  - DeployAsync with RequireCoordination:true, FailurePolicy:"RollbackAll"
  - Assert HttpRequestException with 400 status
  - Assert response body contains "cooperative-hot-swap" and "RollbackAll"
  - GetTransactionsAsync returns empty list for that bundle

P9T010: Deploy_CooperativeBundle_WithOperatorIntervention_Accepted
  - Same setup but FailurePolicy:"OperatorIntervention"
  - Assert 202; TransactionId non-null; transaction created

P9T011: Deploy_CooperativeBundle_RequireCoordinationFalse_Accepted
  - RequireCoordination:false
  - Assert 202; TransactionId null; per-agent intents created

// ── Group Readiness Gate ──────────────────────────────────────────────────
P9T012: GroupReadiness_AllRequiredBundlesActive_ReadyToStartTrue
  - RequiredForSessionAsync bundle; deploy; WaitForStateAsync("Complete")
  - GetGroupReadinessAsync → ReadyToStart==true, MissingBundles empty

P9T013: GroupReadiness_PolledUntilReady_EventuallyReady
  - Deploy required bundle; immediately poll readiness
  - WaitForGroupReadyAsync(60s) → resolves to ReadyToStart==true

P9T014: GroupReadiness_BundleNotActive_ReportsAsMissing
  - Inject persistent transfer failure
  - GetGroupReadinessAsync → ReadyToStart==false; MissingBundles has entry with correct BundleId

P9T015: GroupReadiness_EmptyGroup_ReadyToStartTrue
  - Non-existent group "empty-group"
  - GetGroupReadinessAsync → ReadyToStart==true, MemberCount==0

P9T016: GroupReadiness_NonRequiredBundle_DoesNotBlockReadiness
  - Deploy bundle where requiredForSession==false and it's not Active
  - GetGroupReadinessAsync → ReadyToStart==true (missing bundle not blocking)

// ── Master Restart ─────────────────────────────────────────────────────────
P9T017: Transaction_MasterRestart_DuringPreparing_ResumesToComplete
  - ThreeAgentGroupTopo; deploy with RollbackAll
  - Wait until PreparedCount >= 1 (at least 1 agent ReadyToActivate)
  - Master.ForceSnapshotAsync(); Master.RestartAsync()
  - WaitForStateAsync("Complete", 120s)
  - All 3 agents Active

P9T018: Transaction_MasterRestart_DuringCommitting_ResumesToComplete
  - ThreeAgentGroupTopo; wait for State=="Committing"
  - Master.RestartAsync()
  - WaitForStateAsync("Complete", 120s)

// ── Operator Resolution Endpoints ─────────────────────────────────────────
P9T019: Cancel_DuringPreparing_TransitionsToCancelled
  - Mid-prepare (slow download via DelayMs config or large bundle); CancelTransactionAsync
  - WaitForStateAsync("Cancelled", 60s); no agents activate

P9T020: Cancel_UnknownTransactionId_Returns404
  - CancelTransactionRawAsync("txn-does-not-exist") → 404

P9T021: Cancel_AlreadyComplete_Returns409WithTerminalState
  - Complete transaction; CancelTransactionRawAsync → 409; body contains "terminalState"

P9T022: ForceCommit_DuringPreparing_Returns409
  - Transaction in Preparing; ForceCommitTransactionRawAsync → 409

P9T023: Rollback_AfterComplete_RevertsAgents
  - Complete transaction; RollbackTransactionAsync
  - All agents revert to PreviousVersion; active/{bundleId} junction points to prior version

// ── Cooperative + OperatorIntervention Transaction ────────────────────────
P9T024: Transaction_Cooperative_AllSafeWindowsFire_Complete
  - 3-agent cooperative topology (use CooperativeMultiLogicalNode or similar)
  - Deploy cooperative bundle with OperatorIntervention
  - All agents enter AwaitingSafeWindow; fake apps post flags; all activate
  - WaitForStateAsync("Complete", 120s)
```

**For restart tests (P9T017, P9T018)**:
Look at how Phase 2 tests call `cluster.Master.StopAsync()`. If `TestCluster` has `Master.RestartAsync()` method, use it; if not, you may need to implement it (stop master + start new master process using same config). Also check if `ForceSnapshotAsync()` exists on `TestMasterClient`; if not, add it: `POST /api/test/snapshot/force`.

---

### Task 10: UI Transactions Panel (SYN-P9-012)

**Files: `src/SyncSystem.Master/wwwroot/index.html`** and **`app.js`**

Add a Transactions panel below the fleet table:
- Polls `GET /api/transactions` every 5 seconds
- Shows each transaction: `transactionId` (first 8 chars), `bundleId`, `version`, `state` (color-coded badge), `failurePolicy`, `{preparedCount}/{targetCount} prepared, {activatedCount}/{targetCount} committed`
- Expandable per-agent section
- Force-Commit button visible in `AwaitingOperator` state
- Cancel button visible in `Preparing` and `AwaitingOperator` states

---

## Phase 9 Compatibility with Phase 3 Tests

Phase 3 tests deploy Group-scoped bundles. With Phase 9, `RequireCoordination` is added to `DeployRequest`. 

**Resolution**: Set `requireCoordination = false` as the production default for ALL target types (including Group). Phase 9 tests that want coordinated behavior must explicitly pass `RequireCoordination: true`. This avoids breaking existing Phase 3 tests.

If you find that Phase 3-8 tests are broken by the changes, update them to explicitly pass `RequireCoordination: false` where Group targets are used.

---

## Build and Test Commands

```powershell
cd d:\Work\Syncer
dotnet build SyncSystem.sln -c Debug

# Phase 9 tests only
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=9" --logger "console;verbosity=normal"

# Regression: Phases 4-8
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4|Phase=5|Phase=6|Phase=7|Phase=8" --no-build

# All phases
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --logger "console;verbosity=normal"
```

**Target: ≥ 24 Phase 9 tests passing (P9T001–P9T024).**

---

## Output

Write report to `d:\Work\Syncer\.dev\syncer\reports\BATCH-13-REPORT.md`.

Include:
- List of all new/modified files
- Test count: `Phase 9: X/X`, `Regression (P4-P8): X/X`
- Any deviations from the design and reasons
- Any assumptions made (especially around restart test infrastructure)
