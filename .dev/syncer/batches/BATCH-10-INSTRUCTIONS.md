# BATCH-10 Developer Instructions

**Batch:** BATCH-10  
**Phase:** 6 — Cooperative Safe-Window Activation  
**Base:** BATCH-09 complete (all Phase 5 tasks done, 12/12 Phase 5 tests passing)  
**Solution Root:** `d:\Work\Syncer\`  
**Report Target:** `d:\Work\Syncer\.dev\syncer\reports\BATCH-10-REPORT.md`  

---

## Phase Overview

Phase 6 delivers the cooperative safe-window activation mechanism: agents can wait in `AwaitingSafeWindow` rather than activating immediately, and the master coordinates `SignalSafeWindow` based on app-reported readiness flags. See `doc/phase6_design.md` for the full design.

The central flow:
1. Master deploys bundle with `activation.mode: "cooperative-hot-swap"`
2. Agent transitions to `AwaitingSafeWindow` after staging/verifying
3. App posts `POST /api/safe-window { logicalNodeId, bundleId, windowOpen: true }`
4. Master evaluates AND-gate across all logical nodes mapped to agent
5. When AND = true AND agent is in `AwaitingSafeWindow` → master sends `SignalSafeWindow` to agent
6. Agent activates

---

## Task Order

Implement tasks in this order to build up dependencies correctly:

1. **SYN-P6-008** — FakeApp process (standalone executable, no dependencies on other P6 tasks)
2. **SYN-P6-001** — AwaitingSafeWindow state (agent-side state machine change)
3. **SYN-P6-002** — POST /api/safe-window + `SafeWindowCoordinator` foundation
4. **SYN-P6-003** — AND fan-in logic in coordinator
5. **SYN-P6-004** — SignalSafeWindow SignalR push (master → agent)
6. **SYN-P6-005** — GET /api/safe-window/pending endpoint
7. **SYN-P6-007** — GET /api/safe-window/status + operator UI panel
8. **SYN-P6-011** — Staleness checker
9. **SYN-P6-006** — Restart survival (integration work on top of the above)
10. **SYN-P6-009** — Test framework additions
11. **SYN-P6-010** — Phase 6 integration tests

---

## SYN-P6-008: FakeApp Process

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-008](TASK-DETAIL.md#syn-p6-008-fakeapp-process)  
**Test Design Reference:** phase6_test_design.md §3, §4.1

Create a new top-level project `src/SyncSystem.FakeApp/`:
- `SyncSystem.FakeApp.csproj` — ASP.NET Core `<OutputType>Exe</OutputType>`, targets `net8.0`, add to `SyncSystem.sln` and the integration test project's `dotnet build` dependency
- `fakeapp.json` — default config (same `agent.json` pattern)
- `Program.cs` — bootstrap: load config, setup Serilog (write `LOG_FILE=...` as first stdout line), start Kestrel on `ApiPort`
- `PollingService : BackgroundService` — polls `GET /api/safe-window/pending?logicalNodeId={id}` on master every `PollingIntervalMs` ms; applies registered `WindowPolicy` per bundle; posts `windowOpen: true/false` via `POST /api/safe-window` accordingly
- Scripting API endpoints:
  - `PUT /api/fakeapp/policy/{bundleId}` — body `{ "policy": "AlwaysOpen" }`
  - `DELETE /api/fakeapp/policy/{bundleId}`
  - `POST /api/fakeapp/window/{bundleId}` — body `{ "windowOpen": true }`; forwards to master
  - `GET /api/fakeapp/state` — returns `FakeAppState` JSON
  - `POST /api/fakeapp/shutdown` — graceful stop

**WindowPolicy enum:** `Manual`, `AlwaysOpen`, `AlwaysClosed`, `Heartbeat`

**Key config fields:** `LogicalNodeId` (int), `MasterUrl` (string), `ApiPort` (int), `PollingIntervalMs` (int, default 1000), `Paths.LogsRoot`

---

## SYN-P6-001: AwaitingSafeWindow State in Agent State Machine

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-001](TASK-DETAIL.md#syn-p6-001-awaitingsafewindow-state-in-agent-state-machine)  
**Design Reference:** phase6_design.md §6, §6.1–§6.5

- Add `PendingActivate` SQLite table to `AgentDb` (schema migration in `InitializeAsync`): `BundleId TEXT PK`, `Version TEXT NOT NULL`, `CommandId TEXT NOT NULL`, `EnteredAt TEXT NOT NULL`
- `AgentDb` new methods: `RecordPendingActivateAsync`, `GetPendingActivateAsync`, `DeletePendingActivateAsync`
- `StateMachineRunner.HandleActivateAsync` — split on `manifest.Activation.Mode`:
  - `"atomic-directory-swap"` / `"in-place"` (default): existing behavior unchanged
  - `"cooperative-hot-swap"`: transition bundle state to `AwaitingSafeWindow`, record in `PendingActivate`, report status to master, do NOT ack the Activate command yet
- `StateMachineRunner.SignalSafeWindowAsync(string bundleId, bool windowOpen, ct)` — if `windowOpen` is false: no-op; if true: look up `PendingActivate` row; if absent: no-op; if present: perform activation, clear row, ack command
- Agent startup: on `SyncAgentWorker.ExecuteAsync`, after `_db.InitializeAsync`, load any `PendingActivate` rows and set bundle state to `AwaitingSafeWindow` (repair idempotent)
- `SyncAgentWorker` registers `_hub.On<SignalSafeWindowMessage>("SignalSafeWindow", ...)` handler routing to `SignalSafeWindowAsync`
- `ActivationMode` manifest constant: ensure `"cooperative-hot-swap"` is a recognized literal in `StateMachineRunner.HandleActivateAsync`
- `Contracts.cs`: add `SignalSafeWindowMessage(string BundleId, bool WindowOpen)` record
- `InstalledVersionInfo` in the `Register` request must include bundles in `AwaitingSafeWindow` state so master can rebuild `_agentAwaiting` on reconnect — update `SyncAgentWorker.GetInstalledVersionsAsync` to also include `AwaitingSafeWindow` bundles with state `"AwaitingSafeWindow"`

---

## SYN-P6-002: POST /api/safe-window + SafeWindowCoordinator Foundation

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-002](TASK-DETAIL.md#syn-p6-002-post-apisafe-window-endpoint)  
**Design Reference:** phase6_design.md §4, §8.1

- `ISafeWindowCoordinator` + `SafeWindowCoordinator` in `SyncSystem.Master/Services/`:
  - `ConcurrentDictionary<(int logicalNodeId, string bundleId), bool> _windowFlags`
  - `ConcurrentDictionary<(string agentId, string bundleId), bool> _agentAwaiting`
  - `Task<SafeWindowResult> SetWindowAsync(int logicalNodeId, string bundleId, bool open, ct)` — updates `_windowFlags`, evaluates AND, fires signal if AND is true and agent is awaiting
  - `Task NotifyAwaitingAsync(string agentId, string bundleId, ct)` — sets `_agentAwaiting[(agentId, bundleId)] = true`, evaluates AND, fires signal if AND is true
  - `Task NotifyNotAwaitingAsync(string agentId, string bundleId, ct)` — sets `_agentAwaiting[(agentId, bundleId)] = false`
  - `SafeWindowSnapshot GetSnapshot()` — returns current state of both maps
- `POST /api/safe-window` endpoint:
  - Body: `{ "logicalNodeId": int, "bundleId": string, "windowOpen": bool }`
  - Resolve `logicalNodeId` → `agentId` via `ISiteConfigStore.Current.Topology.Agents.FirstOrDefault(a => a.LogicalNodeIds.Contains(logicalNodeId))`
  - 404 if unknown; 400 if missing fields
  - Call `coordinator.SetWindowAsync(logicalNodeId, bundleId, windowOpen, ct)`
  - Response: `SafeWindowResponse { AgentSwapEligible: bool, SignalSent: bool, BlockingLogicalNodeIds: int[], Reason: string? }`
- `SafeWindowResult` internal record carrying `(bool AllOpen, bool SignalSent, List<int> Blocking, string AgentId)`

---

## SYN-P6-003: AND Fan-In Semantics

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-003](TASK-DETAIL.md#syn-p6-003-and-fan-in-semantics-on-master)  
**Design Reference:** phase6_design.md §4.2, §5

- `ComputeAnd(string agentId, string bundleId)` private method in `SafeWindowCoordinator`:
  - Gets `logicalNodeIds` for `agentId` from site config
  - For each LN: checks `_windowFlags.GetValueOrDefault((ln, bundleId), false)`
  - Accumulates `blocking` list of LNs with flag = false
  - Returns `(AllOpen: blocking.Count == 0, Blocking: blocking)`
- Both `SetWindowAsync` and `NotifyAwaitingAsync` call `ComputeAnd` after their state update
- If AND = true AND `_agentAwaiting[(agentId, bundleId)] == true`: call `SendSignalAsync(agentId, bundleId, true, ct)`
- Vacuous AND: agent with no logical nodes → `blocking` is empty → AND is true → signal fires immediately on `NotifyAwaitingAsync`

---

## SYN-P6-004: SignalSafeWindow SignalR Push

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-004](TASK-DETAIL.md#syn-p6-004-signalsafewindow-signalr-push-master--agent)  
**Design Reference:** phase6_design.md §7, §4.2

- `SendSignalAsync(string agentId, string bundleId, bool windowOpen, ct)` in coordinator: resolves `connId` from `IFleetState.GetConnectionId(agentId)`; no-op if null (offline); calls hub `Clients.Client(connId).SendAsync("SignalSafeWindow", new SignalSafeWindowMessage(bundleId, windowOpen), ct)`; logs at Info level
- `SyncHub.ReportStatus` updated:
  - When bundle state is `"AwaitingSafeWindow"`: call `await _coordinator.NotifyAwaitingAsync(agentId, bundleId, ct)`
  - Any other state: call `await _coordinator.NotifyNotAwaitingAsync(agentId, bundleId, ct)`
- `SyncHub.Register` updated: after processing commands, for each entry in `req.CurrentVersions` with `State == "AwaitingSafeWindow"`, call `await _coordinator.NotifyAwaitingAsync(agentId, entry.BundleId, ct)` (rebuilds `_agentAwaiting` on reconnect, may fire signal immediately if AND is already satisfied)

---

## SYN-P6-005: GET /api/safe-window/pending Endpoint

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-005](TASK-DETAIL.md#syn-p6-005-get-apisafe-windowpending-endpoint)

- `GET /api/safe-window/pending?logicalNodeId={id}`:
  - 400 if `logicalNodeId` missing
  - 404 if unknown LN
  - Resolve `agentId`; get snapshot from coordinator
  - For each `(agentId, bundleId)` pair with `_agentAwaiting == true`, compute `currentWindowFlags` from snapshot for all LNs on that agent
  - Response: `SafeWindowPendingResponse { LogicalNodeId, AgentId, Pending: [...] }` where each entry has `BundleId`, `Version`, `ManifestActivationMode`, `EnteredAwaitingAt`, `StalenessSeconds`, `CurrentWindowFlags: Dictionary<int, bool>`, `AgentSwapEligible`
  - Returns 200 with `Pending: []` when nothing awaiting (not 404)

---

## SYN-P6-007: Operator UI Safe-Window Panel + GET /api/safe-window/status

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-007](TASK-DETAIL.md#syn-p6-007-operator-ui-safe-window-panel)

- `GET /api/safe-window/status` endpoint: returns all `(agentId, bundleId)` pairs in `_agentAwaiting == true` with full `windowFlags` context
- `SafeWindowStatusDump` DTO: `AsOf: DateTimeOffset`, `Agents: AgentAwaitingEntry[]` (each: `AgentId`, `LogicalNodeIds[]`, `Awaiting[]` per bundle: `BundleId`, `Version`, `WindowFlags`, `AgentSwapEligible`, `EnteredAwaitingAt`)
- Operator UI panel in `SyncSystem.Master/wwwroot/`: polling the status endpoint every 5 seconds; table showing `Agent`, `Bundle`, `Version`, `Entered`, `Stale`, `Blocking LNs`; hidden when `agents: []`

---

## SYN-P6-011: AwaitingSafeWindow Staleness Checker

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-011](TASK-DETAIL.md#syn-p6-011-awaitingsafewindow-staleness-checker)

- `StaleAwaitingWindowChecker : BackgroundService` in master: every `SafeWindow.StaleCheckIntervalSeconds` (default 60, test override = 1) scans intents; for each `AwaitingSafeWindow` intent whose `staleAfter` has elapsed: emit warning via `IOperatorMessageService`; de-duplicate with `lastWarnedAt` per intent
- `appsettings.json`: add `"SafeWindow": { "StaleCheckIntervalSeconds": 60 }`
- `staleAfter` field: read from `activation.StaleAfter` in manifest; parsed via `System.Xml.XmlConvert.ToTimeSpan`; if absent, skip

---

## SYN-P6-006: Safe-Window Intent Survival Across Restarts

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-006](TASK-DETAIL.md#syn-p6-006-safe-window-intent-survival-across-restarts)

This task is largely already covered by SYN-P6-001 (agent-side `PendingActivate` table) and SYN-P6-004 (`Register` handler re-primes coordinator). Explicit deliverables:
- Agent startup loads `PendingActivate` rows and calls `_db.UpsertBundleStateAsync(bundleId, "AwaitingSafeWindow")` for each
- `GetInstalledVersionsAsync` in `SyncAgentWorker` includes `AwaitingSafeWindow` bundles with `State = "AwaitingSafeWindow"` in the registration payload
- Integration test coverage is part of SYN-P6-010

---

## SYN-P6-009: Test Framework Phase 6 Additions

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-009](TASK-DETAIL.md#syn-p6-009-test-framework-phase-6-additions)  
**Test Design Reference:** phase6_test_design.md §3–§4

**New files to create:**

### `Framework/FakeAppProcess.cs`
Mirror pattern from `AgentProcess.cs`:
- Constructor: `int LogicalNodeId`, `int ApiPort`, `string masterUrl`, `ITestOutputHelper output`
- Static `Create(int logicalNodeId, TestFsLayout fs, string masterUrl, int apiPort, ITestOutputHelper output)`: sets up env vars (`LogicalNodeId`, `MasterUrl`, `ApiPort`, `Paths__LogsRoot`, `Testing__Enabled = true`, `ASPNETCORE_URLS`)
- `StartAsync(ct)`: launches process, reads `LOG_FILE=`, drains stdout, polls `/api/fakeapp/state` health check
- `StopAsync`, `Kill`, `RestartAsync`, `GetPid()`
- Properties: `ApiBaseUrl`, `LogFilePath`, `IsRunning`

### `Framework/FakeAppHandle.cs`
Typed HTTP client wrapping fake-app scripting API:
- `SetWindowPolicyAsync(string bundleId, WindowPolicy policy)`
- `ClearWindowPolicyAsync(string bundleId)`
- `PostWindowOpenAsync(string bundleId, bool windowOpen)` → `SafeWindowResponse`
- `GetStateAsync()` → `FakeAppState`
- `GetPendingActivationsAsync()` → `IReadOnlyList<PendingActivationDetail>`

### `Framework/TestClusterTopologyBuilder.cs` — additions
- `TestClusterTopology.FakeAppDefs` property (list of `(logicalNodeId: int, port: int)`)
- `WithFakeApp(int logicalNodeId, int? port = null)` extension method (validates LN is declared in topology)
- `CooperativeSingleLogicalNode()` — 1 agent (SIM-01, LNs: [42]) + 1 fake-app (LN 42) — no relay
- `CooperativeMultiLogicalNode()` — 2 agents (SIM-01: LNs [42,43]; SIM-02: LNs [44,45]) + 4 fake-apps

### `Framework/TestCluster.cs` — additions
- `IReadOnlyList<FakeAppHandle> FakeApps`
- `FakeAppHandle FakeApp(int logicalNodeId)`
- `TestCluster.StartAsync` extended: launch fake-app processes after work agents; stop them in `DisposeAsync`
- Failure-capture: on `DisposeAsync` with test failure flag, copy fake-app logs to `_artifacts/`

### `Framework/TestMasterClient.cs` — additions
- `PostSafeWindowAsync(SafeWindowRequest request, ct)` → `SafeWindowResponse`
- `GetPendingForLogicalNodeAsync(int logicalNodeId, ct)` → `SafeWindowPendingResponse`
- `GetSafeWindowStatusAsync(ct)` → `SafeWindowStatusDump`

### `Framework/SafeWindowDtos.cs` (new file for all new DTOs):
- `SafeWindowRequest(int LogicalNodeId, string BundleId, bool WindowOpen)`
- `SafeWindowResponse(bool AgentSwapEligible, bool SignalSent, int[] BlockingLogicalNodeIds, string? Reason)`
- `SafeWindowPendingResponse(int LogicalNodeId, string AgentId, PendingActivationDetail[] Pending)`
- `PendingActivationDetail(string BundleId, string Version, string ManifestActivationMode, DateTimeOffset EnteredAwaitingAt, double StalenessSeconds, Dictionary<int, bool> CurrentWindowFlags, bool AgentSwapEligible)`
- `SafeWindowStatusDump(DateTimeOffset AsOf, AgentAwaitingEntry[] Agents)`
- `AgentAwaitingEntry(string AgentId, int[] LogicalNodeIds, AwaitingBundleEntry[] Awaiting)`
- `AwaitingBundleEntry(string BundleId, string Version, Dictionary<int, bool> WindowFlags, bool AgentSwapEligible, DateTimeOffset EnteredAwaitingAt)`
- `FakeAppState(int LogicalNodeId, DateTimeOffset StartedAt, int WindowPostsSent, int PendingChecksPerformed, Dictionary<string, string> Policies)`
- `WindowPolicy` enum: `Manual`, `AlwaysOpen`, `AlwaysClosed`, `Heartbeat`

### `Framework/PreparedBundles.cs` — addition
- `CooperativeAsync(TestCluster cluster, string bundleId, string version)` — publishes bundle with `activation.mode: "cooperative-hot-swap"` in the manifest's `activation` section

### `Framework/TestClusterTopology.cs` — addition
- `FakeAppDefs` property: `IReadOnlyList<(int LogicalNodeId, int Port)>`

### `Framework/Phase6CollectionDef.cs` (new)
- `[CollectionDefinition("Phase6")] public class Phase6CollectionDef { }`
- `Phase6Startup : IAsyncLifetime` if needed for per-suite setup

---

## SYN-P6-010: Phase 6 Integration Tests

**Task Detail Reference:** [TASK-DETAIL.md#syn-p6-010](TASK-DETAIL.md#syn-p6-010-phase-6-integration-tests)  
**Test Design Reference:** phase6_test_design.md §6–§7

All tests in `test/SyncSystem.Tests.Integration/Phase6/Phase6IntegrationTests.cs`  
All have `[Collection("Phase6")]` and `[Trait("Phase", "6")]`.  

**Tests to implement** (see TASK-DETAIL.md for exact assertions and code patterns):

1. `CooperativeActivation_SingleLogicalNode_HappyPath` — §7.1
2. `CooperativeActivation_TwoLogicalNodes_RequiresBothFlags` — §7.2
3. `CooperativeActivation_ThreeLogicalNodes_AllThreeMustReport`
4. `CooperativeActivation_PreSetFlags_ActivatesImmediately` — §7.3
5. `CooperativeActivation_FlagsPreSetPartially_PartiallyBlockedThenResolved`
6. `ActivationMode_AtomicDirectorySwap_BypassesAwaitingSafeWindow`
7. `ActivationMode_InPlace_BypassesAwaitingSafeWindow`
8. `CooperativeActivation_AgentRestart_AwaitingStateSurvives`
9. `CooperativeActivation_MasterRestart_RecoversViaHeartbeat` — §7.4
10. `CooperativeActivation_CancelDuringAwaiting_RestoresReadyToActivate` — §7.5
11. `CooperativeActivation_FakeAppAlwaysOpenPolicy_AutoActivates` — §7.6
12. `CooperativeActivation_IdempotentSignal_SignalFiredOnce`
13. `SafeWindowPending_EmptyWhenNoDeploy`
14. `SafeWindowPending_ShowsCurrentFlags`
15. `SafeWindowStatus_FullSnapshotShowsAllAwaiting`
16. `SafeWindowStatus_EmptyWhenNoCooperativeDeploys`
17. `SafeWindow_UnknownLogicalNodeId_Returns404`
18. `SafeWindow_UnknownBundleId_Returns200FlagStored`
19. `SafeWindow_VacuousAnd_AgentWithZeroLogicalNodes_ActivatesImmediately`
20. `CooperativeActivation_WindowFlipsFalseAfterSignal_NoEffect`
21. `CooperativeActivation_StaleAfterThreshold_EmitsWarning` (SYN-P6-011)

---

## TASK-TRACKER Updates

After all tests pass (`dotnet test --filter "Phase=6"` exits 0), update `doc/TASK-TRACKER.md`:
- Mark SYN-P6-001 through SYN-P6-011 as `[x]`

---

## Build and Test Requirements

1. `dotnet build SyncSystem.sln -c Debug` → 0 errors
2. `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=6"` → all Phase 6 tests pass
3. `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=5"` → 12/12 pass (no regression)
4. `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4"` → 24/24 pass (no regression)

## Report Format

Write `d:\Work\Syncer\.dev\syncer\reports\BATCH-10-REPORT.md` covering:
- Summary of changes (files created/modified per task)
- Build result
- Phase 6 test results (count, pass rate)
- Phase 4 and 5 regression checks
- Design decisions made during implementation
- Known limitations or deferred items

---

## Key Context Files

**Design docs:**
- `doc/phase6_design.md` — full Phase 6 architecture
- `doc/phase6_test_design.md` — full test specification with code examples
- `doc/TASK-DETAIL.md` — per-task success conditions (SYN-P6-001 through SYN-P6-011)

**Existing codebase patterns:**
- `src/SyncSystem.Agent/StateMachineRunner.cs` — state machine; `HandleActivateAsync` to be modified
- `src/SyncSystem.Agent/SyncAgentWorker.cs` — hub connection; `SignalSafeWindow` handler to be registered
- `src/SyncSystem.Agent/AgentDb.cs` — SQLite schema; `PendingActivate` table to be added
- `src/SyncSystem.Master/Hubs/SyncHub.cs` — `ReportStatus` and `Register` handlers to be extended
- `src/SyncSystem.Master/Services/FleetState.cs` — `IFleetState.GetConnectionId()` used by coordinator
- `src/SyncSystem.Master/Services/SiteConfigStore.cs` — `ISiteConfigStore.Current.Topology` used for LN → agent resolution
- `src/SyncSystem.Contracts/Contracts.cs` — `InstalledVersionInfo` record (must include `AwaitingSafeWindow` bundles)
- `test/.../Framework/AgentProcess.cs` — pattern for new `FakeAppProcess.cs`
- `test/.../Framework/TestCluster.cs` — startup sequence (add fake-app start/stop)
- `test/.../Framework/TestClusterTopology.cs` — `FakeAppDefs` property to add
- `test/.../Framework/TestClusterTopologyBuilder.cs` — new topology templates
- `test/.../Framework/TestMasterClient.cs` — new safe-window extension methods
