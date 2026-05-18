# Phase 6 Test Design
## Cooperative Safe-Window Activation

*Companion to Test Framework Architecture, Phases 1–6 System Designs, Phase 1–5 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 6 Tests Cover

Phase 6 is the first phase where the consuming application's *state of mind* affects when activation happens. A bundle published with `activation.mode: "cooperative-hot-swap"` doesn't activate the moment its `Activate` command arrives — it sits in a new `AwaitingSafeWindow` state, waiting for every logical node mapped to its host agent to declare `windowOpen: true`. Only when the AND across all of them is true does the master fire `SignalSafeWindow`, and only then does the atomic junction repoint happen.

This requires a process the framework has so far been able to omit: the **fake-app**. The test framework now spawns one fake-app process per declared logical node, mimicking what the consuming simulation application would do — polling `/api/safe-window/pending`, posting to `/api/safe-window`, holding standing policies about which bundles are safe to swap. Phase 6 is the architectural reason fake-app exists (architecture §12).

Phase 6 test deliverables:

1. **`FakeAppProcess` wrapper** — launches `FakeApp.dll`, parses `LOG_FILE=`, exposes scripting API. The same `StrayProcessKiller.KillAllDotnet()` mechanism covers it.
2. **`WithFakeApp(logicalNodeId)` topology builder method** — adds a fake-app process to the cluster.
3. **`FakeAppHandle` scripting interface** — `SetWindowPolicyAsync`, `PostWindowOpenAsync`, `GetStateAsync`. Tests choose between fake-app-driven scenarios and direct-master-post scenarios.
4. **`TestMasterClient` extensions** — `PostSafeWindowAsync`, `GetPendingForLogicalNodeAsync`, `GetSafeWindowStatusAsync`.
5. **Diagnostic-bundle `safeWindow` section** — window flags and per-agent awaiting state.
6. **Phase 6 test cases** — single-LN happy path, multi-LN AND fan-in, pre-posted flags before deploy, master/agent restart resilience, activation-mode dispatch (cooperative vs atomic), operator cancel during `AwaitingSafeWindow`.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Chunked huge-file transfer | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit | Phase 9 — also where cooperative + RollbackAll incompatibility is enforced |
| Fleet sync mode | Phase 10 |
| GC | Phase 11 |
| Long-running app heartbeat realism (e.g., 30 s intervals) | Test arch §7.4 — heartbeats use the `Heartbeat` policy with a 1 s interval in tests; tests don't simulate the real 30 s cadence |

### 1.3 Definition of "Tests Pass"

After Phase 6 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-6` and:

- Exit code 0
- All Phase 1–6 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 12 minutes on a developer laptop
- The AND fan-in test (two LNs on one agent, both must report true) passes reliably
- The master-restart resilience test (apps re-heartbeat, AND becomes true) passes reliably

---

## 2. What's Under Test

### 2.1 The Cooperative-Hot-Swap Activation Mode

A bundle published with `activation.mode: "cooperative-hot-swap"` in its manifest. The publish CLI (Phase 1) already accepted this as one of the three valid modes; Phase 6 makes it meaningful.

For activation in this mode, the agent's state machine routes:

```
ReadyToActivate → Activating          # atomic-directory-swap, in-place modes
                ↓
ReadyToActivate → AwaitingSafeWindow → Activating → Active    # cooperative-hot-swap
                                  ↑
                       SignalSafeWindow(true) from master
```

The agent persists the pending Activate command in `agent.db`'s new `PendingActivate` table while it sits in `AwaitingSafeWindow`. The master persists the Activate intent in its snapshot (already part of Phase 2's intent state). Both survive restart.

### 2.2 AND Fan-In on the Master

The `SafeWindowCoordinator` on the master tracks two maps:

- `_windowFlags: (logicalNodeId, bundleId) → bool` — ephemeral, app-asserted
- `_agentAwaiting: (agentId, bundleId) → bool` — rebuilt from agent state reports

When the master receives `POST /api/safe-window`:

```
flag updated for (logicalNodeId, bundleId)
resolve agentId from logicalNodeId
fetch all logicalNodeIds for agentId from site config
AND across all of them for bundleId:
  if all true AND _agentAwaiting[(agentId, bundleId)] is true:
    fire SignalSafeWindow(bundleId, true) to agent
```

When the master receives a `ReportStatus` from an agent showing `AwaitingSafeWindow`:

```
_agentAwaiting[(agentId, bundleId)] = true
compute AND
  if true: fire SignalSafeWindow immediately
```

### 2.3 One-Way `SignalSafeWindow(true)`

The master only sends `SignalSafeWindow` with `windowOpen: true`. Sent at most once per (agent, bundle) activation — when the AND first becomes true while the agent is in `AwaitingSafeWindow`.

Subsequent app posts (e.g., `windowOpen: false` after the activation has already begun) are recorded in `_windowFlags` but produce no signal. Agent activation that has already started cannot be cancelled by a flag flip — operator cancel via `DELETE /api/intents/{id}` is the only way to abort.

### 2.4 Level-Triggered Model

`_windowFlags` is ephemeral on the master — not in the snapshot. After master restart, the map is empty. Apps must re-heartbeat their current `windowOpen` state.

`_agentAwaiting` is also ephemeral but is rebuilt during `Register` exchange when agents reconnect — each agent reports its per-bundle state, master sees `AwaitingSafeWindow`, updates the map.

The pending Activate command on the agent (`PendingActivate` SQLite table) is the durable record. Without it, an agent restart in `AwaitingSafeWindow` would lose the activation intent. With it, the agent restores state and re-reports `AwaitingSafeWindow` to master on reconnect; master re-evaluates AND.

### 2.5 `POST /api/safe-window` Response

```json
{
  "logicalNodeId":            42,
  "bundleId":                 "Cfg-A",
  "windowOpen":               true,
  "agentId":                  "SIM-01",
  "agentSwapEligible":        false,
  "agentSwapEligibleReason":  "Blocked by logicalNodes [43] (windowOpen=false or unreported)",
  "signalSent":               false
}
```

`signalSent` is true iff this particular request caused the master to fire `SignalSafeWindow`. Tests use this to verify timing — when did the post actually trigger the signal?

### 2.6 `GET /api/safe-window/pending`

App-facing discovery endpoint:

```json
{
  "logicalNodeId": 42,
  "agentId":       "SIM-01",
  "pending": [
    {
      "bundleId":             "Cfg-A",
      "version":              "v1",
      "manifestActivationMode": "cooperative-hot-swap",
      "enteredAwaitingAt":    "2026-05-18T10:00:00Z",
      "stalenessSeconds":     234,
      "currentWindowFlags":   { "42": true, "43": false },
      "agentSwapEligible":    false
    }
  ]
}
```

The `currentWindowFlags` map shows the master's view across all logical nodes mapped to this agent. Lets each app see whether it's the blocker or someone else is.

### 2.7 `GET /api/safe-window/status` (Operator)

Aggregated view of every (agent, bundle) currently in `AwaitingSafeWindow`. Used by the operator UI and by Phase 6 tests for assertions.

---

## 3. Topology

### 3.1 Builder Extensions

```csharp
public sealed class TopologyBuilder
{
    // ... existing methods ...

    // Phase 6 addition
    public TopologyBuilder WithFakeApp(
        int logicalNodeId,
        int? apiPort = null);
}
```

`apiPort` is allocated from the single port pool if not specified. The fake-app's logical node ID must already be declared on some agent in the topology — `Build()` validates this.

### 3.2 Pre-Built Templates

```csharp
public static class TestClusterTopologyBuilder
{
    // ... existing ...

    public static TestClusterTopology CooperativeMultiLogicalNode();
    //   master in master-segment
    //   SIM-01 with logical nodes [42, 43]
    //   SIM-02 with logical nodes [44, 45]
    //   fake-apps for all four logical nodes
    //   (5 processes total: 1 master + 2 agents + 4 fake-apps... wait no, 1+2+4=7 processes)
}
```

Six-process topology (1 master + 2 agents + 4 fake-apps... wait, count again: 1 master + 2 work agents + 4 fake-apps = 7 processes). Comfortable resource bound; not Heavy-tagged. The same shape as Phase 3's `MultiLogicalNode` but with fake-apps included.

`CooperativeSingleLogicalNode()` for the smallest interesting Phase 6 topology — 1 master + 1 agent (LN 42) + 1 fake-app = 3 processes.

### 3.3 Fake-App Configuration

Each fake-app's `fakeapp.json`:

```json
{
  "LogicalNodeId":  42,
  "MasterUrl":      "http://127.0.0.1:9001",
  "ApiPort":        9201,
  "PollingIntervalMs": 1000,
  "Paths": {
    "LogsRoot": "C:/.../machines/fake-app-LN-42/logs"
  },
  "Testing": { "Enabled": true }
}
```

The fake-app:
- Polls `/api/safe-window/pending?logicalNodeId=42` every `PollingIntervalMs` (default 1 s in tests)
- Acts per its current per-bundle policy (default Manual — does nothing automatically)
- Exposes its own HTTP API on `ApiPort` for test scripting
- Logs to `LogsRoot/current.log` with the same Serilog conventions as the production processes

---

## 4. Framework Pieces Introduced in Phase 6

### 4.1 `FakeAppProcess`

```csharp
public sealed class FakeAppProcess : IAsyncDisposable
{
    public int LogicalNodeId { get; }
    public int ApiPort { get; }
    public string ApiBaseUrl => $"http://127.0.0.1:{ApiPort}";
    public string LogFilePath { get; }
    public bool   IsRunning { get; }
    public int    ProcessId { get; }

    public Task StartAsync(CancellationToken ct);
    public Task StopAsync(CancellationToken ct);          // via POST /api/fakeapp/shutdown
    public void Kill();
    public Task RestartAsync(CancellationToken ct);
}
```

Mirrors `MasterProcess` / `AgentProcess`. Same launch mechanism (`dotnet FakeApp.dll`), same `LOG_FILE=` stdout convention, same graceful-shutdown endpoint, same kill semantics. The framework's `StrayProcessKiller` already covers `FakeApp.exe` (per architecture §15.0).

### 4.2 `FakeAppHandle` (Public Test API)

```csharp
public sealed class FakeAppHandle
{
    public int LogicalNodeId { get; }

    // Configure standing behavior
    public Task SetWindowPolicyAsync(
        string bundleId, WindowPolicy policy, CancellationToken ct = default);

    public Task ClearWindowPolicyAsync(
        string bundleId, CancellationToken ct = default);

    // Direct action (one-shot post)
    public Task<SafeWindowResponse> PostWindowOpenAsync(
        string bundleId, bool windowOpen, CancellationToken ct = default);

    // Observability
    public Task<FakeAppState> GetStateAsync(CancellationToken ct = default);
    public Task<IReadOnlyList<PendingActivation>> GetPendingActivationsAsync(
        CancellationToken ct = default);
}

public enum WindowPolicy
{
    Manual,           // do nothing automatically; tests drive via PostWindowOpenAsync
    AlwaysOpen,       // whenever the bundle appears in /api/safe-window/pending, immediately post windowOpen=true
    AlwaysClosed,     // post windowOpen=false (rarely useful, but symmetric)
    Heartbeat         // re-assert current state every PollingIntervalMs (for testing master restart resilience)
}

public sealed record FakeAppState(
    int LogicalNodeId,
    DateTimeOffset StartedAt,
    int WindowPostsSent,
    int PendingChecksPerformed,
    IReadOnlyDictionary<string, WindowPolicy> Policies);
```

Tests have three ways to drive safe-window behavior:

1. **Direct master post** via `TestMasterClient.PostSafeWindowAsync` — fastest, simulates the app's eventual state without running the fake-app's polling loop. Used by most Phase 6 tests.
2. **Fake-app one-shot** via `FakeAppHandle.PostWindowOpenAsync` — the post goes through the fake-app process, which forwards it to master. Equivalent observable behavior to direct post; verifies the path actually works.
3. **Fake-app standing policy** via `FakeAppHandle.SetWindowPolicyAsync` — the fake-app's polling loop sees pending bundles and acts. Used to test realistic async behavior, especially the master-restart resilience case where the app must heartbeat after master loses `_windowFlags`.

### 4.3 `TestMasterClient` Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing methods ...

    // Phase 6 additions
    public Task<SafeWindowResponse> PostSafeWindowAsync(
        SafeWindowRequest request, CancellationToken ct = default);

    public Task<SafeWindowPendingResponse> GetPendingForLogicalNodeAsync(
        int logicalNodeId, CancellationToken ct = default);

    public Task<SafeWindowStatusDump> GetSafeWindowStatusAsync(
        CancellationToken ct = default);
}

public sealed record SafeWindowRequest(int LogicalNodeId, string BundleId, bool WindowOpen);

public sealed record SafeWindowResponse(
    int LogicalNodeId,
    string BundleId,
    bool WindowOpen,
    string AgentId,
    bool AgentSwapEligible,
    string? AgentSwapEligibleReason,
    bool SignalSent);

public sealed record SafeWindowPendingResponse(
    int LogicalNodeId,
    string AgentId,
    IReadOnlyList<PendingActivationDetail> Pending);

public sealed record SafeWindowStatusDump(
    DateTimeOffset AsOf,
    IReadOnlyList<AgentAwaitingEntry> Agents);
```

### 4.4 Diagnostic Bundle Additions

The diagnostic bundle gains a `safeWindow` section:

```json
{
  ...
  "safeWindow": {
    "windowFlags": [
      { "logicalNodeId": 42, "bundleId": "Cfg-A", "windowOpen": true,  "lastUpdated": "..." },
      { "logicalNodeId": 43, "bundleId": "Cfg-A", "windowOpen": false, "lastUpdated": null }
    ],
    "agentAwaiting": [
      { "agentId": "SIM-01", "bundleId": "Cfg-A", "awaitingSince": "...", "swapEligible": false,
        "blockingLogicalNodes": [43] }
    ],
    "signalsSent": [
      { "agentId": "SIM-01", "bundleId": "Cfg-A", "at": "..." }
    ]
  }
}
```

The `signalsSent` history is a ring buffer (last 50 entries per agent) on the master, useful for verifying timing — "did the signal fire when we expected it to?"

### 4.5 Failure-Capture Additions

Per-fake-app log files copied to artifacts on failure:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  site-config.json
  master-cache/
  machines/
    master/
    SIM-01/
    SIM-02/
    fake-app-LN-42/
      logs/current.log
    fake-app-LN-43/
      logs/current.log
    fake-app-LN-44/
      logs/current.log
    fake-app-LN-45/
      logs/current.log
```

Fake-app logs include the poll-results and post-responses, so for a test failing because "the AND never fired", the fake-app logs show what the apps actually saw and posted.

### 4.6 `PreparedBundles` Extension for Cooperative Mode

```csharp
public static class PreparedBundles
{
    // ... existing ...

    public static Task<PreparedBundle> CooperativeAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        IReadOnlyDictionary<string, byte[]>? files = null);
}
```

Publishes a small bundle with `activation.mode: "cooperative-hot-swap"`. Defaults: `ThreeJsonFiles` content, Fleet scope.

---

## 5. Test Fixtures

### 5.1 Bundle Fixtures

Reused from earlier phases. Phase 6 uses small bundles — the transfer mechanics aren't what's being tested:
- `SingleSmallFile`
- `ThreeJsonFiles`

Phase 6 introduces no new bundle content fixtures.

### 5.2 Topology Fixtures

| Topology | Used by |
|---|---|
| `CooperativeSingleLogicalNode` (1 master + 1 agent + 1 fake-app) | Single-LN happy path, basic state-machine transition |
| `CooperativeMultiLogicalNode` (1 master + 2 agents × 2 LNs + 4 fake-apps) | AND fan-in, multi-LN cases |
| Custom with single LN + WithFakeApp | Mode-dispatch tests, restart resilience |

---

## 6. Test Scenarios

### 6.1 Single-Logical-Node Happy Path

| Scenario | Assertion |
|---|---|
| Cooperative bundle, post true after AwaitingSafeWindow | Agent reaches AwaitingSafeWindow; app posts true; SignalSafeWindow fires; agent reaches Active |
| Same with fake-app `AlwaysOpen` policy set before deploy | Deploy reaches AwaitingSafeWindow; fake-app polls, sees pending, posts true; agent reaches Active without test runner direct posting |
| App posts true *before* deploy (pre-flag) | Deploy triggers Stage → ReadyToActivate → AwaitingSafeWindow; master immediately sees AND=true (flag was pre-set); SignalSafeWindow fires; agent reaches Active |
| App posts false then true | Only the true post triggers the signal |
| App posts true twice (idempotent) | Signal fires once (at most one signal per activation cycle); second post returns `signalSent: false` |

### 6.2 Multi-Logical-Node AND Fan-In

| Scenario | Topology | Assertion |
|---|---|---|
| 2 LNs on one agent, only one app posts true | `CooperativeMultiLogicalNode`, deploy to SIM-01; post true for LN 42 only | Agent stays in AwaitingSafeWindow; `safeWindow/status` shows blocking by LN 43 |
| Both apps post true | Same | After second post, signal fires; agent reaches Active |
| Pre-set both flags before deploy | Both apps post true before deploy starts | Agent reaches AwaitingSafeWindow → immediately Active (signal fires on `NotifyAwaiting`) |
| Three of three flags must align | Custom: 3 LNs on one agent; deploy; verify only when all three posted true, signal fires | Two out of three: still stuck; third post triggers signal |
| Cancel deploy from one agent while in AwaitingSafeWindow | `DELETE /api/intents/{id}` while agent in AwaitingSafeWindow | Agent transitions back to ReadyToActivate; `_agentAwaiting` cleared |

### 6.3 Activation Mode Dispatch

| Scenario | Assertion |
|---|---|
| Bundle with atomic-directory-swap mode | Agent reaches Active without entering AwaitingSafeWindow |
| Bundle with in-place mode | Same — straight through |
| Bundle with cooperative-hot-swap mode | Agent enters AwaitingSafeWindow |
| Two bundles deployed concurrently, one cooperative, one atomic | Atomic one activates immediately; cooperative one waits for apps |
| Same bundle deployed twice (different versions), both cooperative | Each version has its own AwaitingSafeWindow; each requires its own signal |

### 6.4 Restart Resilience

| Scenario | Setup | Assertion |
|---|---|---|
| Agent restart in AwaitingSafeWindow | Deploy cooperative bundle, wait for AwaitingSafeWindow, kill agent, restart | Agent's `PendingActivate` row preserved; on Register reports AwaitingSafeWindow; master re-evaluates AND; if apps had posted true, signal re-fires |
| Master restart with flags set | Apps post true, master restart | After restart, `_windowFlags` is empty; agents reconnect, report AwaitingSafeWindow, master sees AND=false; apps must re-post (manual or `Heartbeat` policy) |
| Master restart with `Heartbeat` policy on fake-apps | Apps in `Heartbeat` policy, master restart | After restart, fake-apps' polling loop re-asserts windowOpen=true within 1 s; master sees AND=true, signal fires; agent reaches Active |
| Agent crash during junction repoint (post-signal) | Inject delay between Activating and Active completion (or just race with kill) | After agent restart, the bundle is either Active or back at AwaitingSafeWindow (depending on when crash hit); the contract is that no half-state is visible to apps |

### 6.5 Coordinator Status Visibility

| Scenario | Assertion |
|---|---|
| `GET /api/safe-window/pending?logicalNodeId=42` | Returns pending bundles for this LN; includes current flags for all LNs on the agent |
| `GET /api/safe-window/status` (operator view) | Returns all (agent, bundle) currently in AwaitingSafeWindow |
| Empty (no cooperative deploys in flight) | Endpoints return empty arrays, not 404 |

### 6.6 Edge Cases

| Scenario | Assertion |
|---|---|
| Post for unknown logicalNodeId | 404 |
| Post for unknown bundleId (no Active deploy for it) | 200 OK; flag stored harmlessly; `agentId` resolved from LN; `agentSwapEligible: false` |
| Cooperative bundle deployed to agent with zero logical nodes (architecturally weird) | Per system spec §5.1: AND over empty set is vacuously true → signal fires immediately; agent reaches Active without any post |
| Master receives `windowOpen=false` after agent already activated | Flag recorded; no effect on agent (activation cannot be undone via flag) |

---

## 7. Assertion Patterns

### 7.1 Single-LN Happy Path

```csharp
[Fact]
[Trait("Phase", "6")]
public async Task CooperativeActivation_SingleLogicalNode_HappyPath()
{
    var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Agent reaches AwaitingSafeWindow (not Active)
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "AwaitingSafeWindow",
        description: "agent enters AwaitingSafeWindow");

    // App's perspective via /api/safe-window/pending
    var pending = await cluster.MasterClient.GetPendingForLogicalNodeAsync(42);
    var entry = pending.Pending.Single(p => p.BundleId == bundle.BundleId);
    Assert.Equal("SIM-01", pending.AgentId);
    Assert.False(entry.AgentSwapEligible);

    // App posts windowOpen=true → signal fires immediately
    var response = await cluster.MasterClient.PostSafeWindowAsync(
        new SafeWindowRequest(LogicalNodeId: 42, BundleId: bundle.BundleId, WindowOpen: true));
    Assert.True(response.AgentSwapEligible);
    Assert.True(response.SignalSent);

    // Agent reaches Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "agent reaches Active after signal");
}
```

### 7.2 Two-LN AND Fan-In

```csharp
[Fact]
[Trait("Phase", "6")]
public async Task CooperativeActivation_TwoLogicalNodes_RequiresBothFlags()
{
    var topo = TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42, 43 })
        .WithFakeApp(42)
        .WithFakeApp(43);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Agent reaches AwaitingSafeWindow
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "AwaitingSafeWindow",
        description: "agent enters AwaitingSafeWindow");

    // Post true for LN 42 only — signal must NOT fire
    var r1 = await cluster.MasterClient.PostSafeWindowAsync(
        new SafeWindowRequest(42, bundle.BundleId, true));
    Assert.False(r1.AgentSwapEligible);
    Assert.Contains("43", r1.AgentSwapEligibleReason ?? "");
    Assert.False(r1.SignalSent);

    // Verify agent still in AwaitingSafeWindow after small wait
    await Task.Delay(1000);
    var stateMid = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
    Assert.Equal("AwaitingSafeWindow", stateMid?.State);

    // Post true for LN 43 — signal fires
    var r2 = await cluster.MasterClient.PostSafeWindowAsync(
        new SafeWindowRequest(43, bundle.BundleId, true));
    Assert.True(r2.AgentSwapEligible);
    Assert.True(r2.SignalSent);

    // Agent reaches Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "agent reaches Active after both LNs report safe");
}
```

The 1-second `Task.Delay` is the documented exception (Phase 3 §11): asserting that *nothing* happens needs a bounded settling window. We use it sparingly — only between the deliberate provocation (posting one flag) and the negative assertion (still in `AwaitingSafeWindow`).

### 7.3 Pre-Posted Flags Before Deploy

```csharp
[Fact]
[Trait("Phase", "6")]
public async Task CooperativeActivation_PreSetFlags_ActivatesImmediately()
{
    var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    // Pre-set the flag BEFORE deploying
    await cluster.MasterClient.PostSafeWindowAsync(
        new SafeWindowRequest(42, bundle.BundleId, true));

    // Now deploy
    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Agent should reach Active without staying in AwaitingSafeWindow noticeably
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "agent reaches Active via pre-set flag");

    // (Note: the agent does technically transit through AwaitingSafeWindow,
    //  but observably the transition AwaitingSafeWindow → Active is near-instantaneous
    //  because the master signals immediately on NotifyAwaiting.)
}
```

### 7.4 Master Restart Resilience With Heartbeat Policy

```csharp
[Fact]
[Trait("Phase", "6")]
public async Task CooperativeActivation_MasterRestart_RecoversViaHeartbeat()
{
    var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    // Set fake-app to Heartbeat policy: every 1 s, re-assert windowOpen=true for this bundle
    await cluster.FakeApp(42).SetWindowPolicyAsync(bundle.BundleId, WindowPolicy.Heartbeat);
    // Initial state: fake-app currently believes window is open. (Defaulting to open is part of the Heartbeat semantics for tests.)
    await cluster.FakeApp(42).PostWindowOpenAsync(bundle.BundleId, true);

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "first activation succeeds via initial post");

    // Deploy a new version, which puts us back into AwaitingSafeWindow
    var v2 = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v2");
    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), v2.BundleId, v2.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.CurrentVersion == "v1",
        timeout: TimeSpan.FromSeconds(15),
        description: "agent enters AwaitingSafeWindow for v2 (still showing Active=v1)");

    // Restart master — _windowFlags is wiped
    await cluster.Master.RestartAsync(CancellationToken.None);

    // Within a few heartbeat cycles, fake-app re-posts true; signal fires; agent reaches Active for v2
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.CurrentVersion == "v2",
        timeout: TimeSpan.FromSeconds(30),
        description: "agent reaches Active=v2 after master restart, via fake-app heartbeat");
}
```

This test validates the level-triggered model end-to-end: master forgets `_windowFlags`, fake-app continues to assert, the AND eventually re-becomes true.

### 7.5 Cancel During AwaitingSafeWindow

```csharp
[Fact]
[Trait("Phase", "6")]
public async Task CooperativeActivation_CancelDuringAwaiting_RestoresReadyToActivate()
{
    var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    var deployResp = await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "AwaitingSafeWindow",
        description: "agent enters AwaitingSafeWindow");

    // Cancel the intent — agent should return to ReadyToActivate
    await cluster.MasterClient.CancelIntentAsync(deployResp.IntentId);

    await cluster.EventuallyAsync(async () =>
    {
        var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
        return state?.State == "ReadyToActivate";
    },
    description: "agent transitions back to ReadyToActivate after cancel");

    // Master's _agentAwaiting should be cleared
    var status = await cluster.MasterClient.GetSafeWindowStatusAsync();
    Assert.DoesNotContain(status.Agents,
        a => a.AgentId == "SIM-01" && a.AwaitingBundles.Any(b => b.BundleId == bundle.BundleId));
}
```

### 7.6 Fake-App AlwaysOpen Policy End-to-End

```csharp
[Fact]
[Trait("Phase", "6")]
public async Task CooperativeActivation_FakeAppAlwaysOpenPolicy_AutoActivates()
{
    var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.CooperativeAsync(cluster, "Cfg-Coop", "v1");

    // Set fake-app to AlwaysOpen for any future cooperative bundle
    await cluster.FakeApp(42).SetWindowPolicyAsync(bundle.BundleId, WindowPolicy.AlwaysOpen);

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Without any direct test-runner posting, the agent reaches Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromSeconds(15),    // Allow time for fake-app's poll + post cycle
        description: "agent reaches Active via fake-app's AlwaysOpen policy");

    // Verify fake-app actually performed posts
    var fakeAppState = await cluster.FakeApp(42).GetStateAsync();
    Assert.True(fakeAppState.WindowPostsSent >= 1);
    Assert.True(fakeAppState.PendingChecksPerformed >= 1);
}
```

This test verifies the fake-app process actually does its job — polls, sees the pending bundle, posts. Most tests use direct posting for speed; this one specifically exercises the fake-app's async path.

---

## 8. Logging and Diagnostics

### 8.1 Per-Fake-App Logs

Each fake-app writes structured JSON logs (same Serilog conventions as master/agent). The first stdout line:

```
LOG_FILE=C:\...\machines\fake-app-LN-42\logs\current.log
```

The framework parses and records in `FakeAppProcess.LogFilePath`. Tests display these in the setup banner:

```
[setup] launched fake-app LN=42 (pid=12348) → http://127.0.0.1:9201
[setup]   log: C:\...\machines\fake-app-LN-42\logs\current.log
```

Per-bundle policy decisions, poll results, and post outcomes are all logged. For a test failure on "AND never fired", the fake-app logs answer "did the app actually try to post?"

### 8.2 Safe-Window Section in Diagnostic Bundle

The diagnostic bundle's `safeWindow` field (per §4.4) gives an AI agent debugging a failed cooperative-activation test the complete master-side view: which flags are set, which agents are awaiting, what's blocking each, and what signals fired and when.

Combined with each fake-app's log, the picture is complete:

- Master view: what coordinator state was at failure time
- Per-fake-app view: what each app actually saw and did

Failures like "AND fan-in misbehaved" or "signal fired too early/late" become diagnosable from artifacts alone.

### 8.3 Failure-Capture: Pending Activate Tables

When a test fails, the failure-capture hook copies each agent's `agent.db` (already done in Phase 4) — this now includes the `PendingActivate` table. For a test failing on agent-restart-resilience, the row that should have survived is recoverable from the snapshot.

---

## 9. CI/CD Integration

### 9.1 Phase 6 Workflow

```yaml
# .github/workflows/phase6-tests.yml
name: Phase 6 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase6:
    runs-on: windows-latest
    timeout-minutes: 25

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

      - name: Run Phase 1-6 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-6

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase6-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase6-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Local Developer Usage

```pwsh
.\scripts\run-tests.ps1 -Phase 6              # only Phase 6
.\scripts\run-tests.ps1 -Phase 1-6            # full regression
```

Timeout budget: Phase 6 suite ~3 minutes, Phase 1-6 combined ~12 minutes.

### 9.3 Resource Bounds

Phase 6's largest standard topology is `CooperativeMultiLogicalNode` at 7 processes — 1 master + 2 work agents + 4 fake-apps. Well within standard CI runner limits. No Phase 6 tests are Heavy-tagged.

---

## 10. Implementation Sequence

1. **`FakeApp.dll` production binary** — a small ASP.NET Core app with hosted polling service and HTTP API. Tests against a static stub master.

2. **DTOs**: `SafeWindowRequest`, `SafeWindowResponse`, `SafeWindowPendingResponse`, `PendingActivationDetail`, `SafeWindowStatusDump`, `FakeAppState`, `WindowPolicy` enum.

3. **`FakeAppProcess` wrapper** — launch, health check, parse `LOG_FILE=`. Tests by spinning up a fake-app alone.

4. **`FakeAppHandle` scripting client** — wraps fake-app's HTTP API. Tests against a running fake-app.

5. **`TopologyBuilder.WithFakeApp`** — declares fake-apps in topology; validates LN ID is declared elsewhere.

6. **Pre-built `CooperativeSingleLogicalNode` and `CooperativeMultiLogicalNode`**. Tests for shape.

7. **`TestCluster.StartAsync` extended** to launch fake-apps as part of cluster startup; teardown reverses.

8. **`TestMasterClient.PostSafeWindowAsync`** + `GetPendingForLogicalNodeAsync` + `GetSafeWindowStatusAsync`. Tests at HTTP level.

9. **`PreparedBundles.CooperativeAsync`** — wrapper for cooperative-mode publishing. Tests.

10. **Single-LN happy path test** (§7.1). First end-to-end Phase 6 test.

11. **Two-LN AND fan-in test** (§7.2). The central Phase 6 assertion.

12. **Pre-posted flag test** (§7.3).

13. **Activation-mode dispatch tests** (§6.3). Verifies non-cooperative modes still work unchanged.

14. **Fake-app `AlwaysOpen` policy test** (§7.6). End-to-end through the fake-app's async path.

15. **Fake-app `Heartbeat` policy** + master-restart-resilience test (§7.4). Most complex Phase 6 test.

16. **Cancel during `AwaitingSafeWindow`** test (§7.5).

17. **Agent restart in `AwaitingSafeWindow`** test (§6.4). PendingActivate table durability.

18. **Edge cases**: empty-LN-set vacuous AND, unknown LN, post for unrelated bundle.

19. **Diagnostic bundle `safeWindow` section** populated by master, included in capture. Tests.

20. **Failure-capture extension**: fake-app log dirs copied. Tests verified via deliberately-failing test.

21. **Phase 6 workflow YAML** committed.

After step 21, Phase 6 testing is complete.

---

## 11. Locked Decisions

**One fake-app process per declared logical node.** Each fake-app is bound to a specific LN ID at startup. Tests for multi-LN-per-agent topologies launch multiple fake-apps.

**Fake-app polling interval is 1 second in tests** (vs the realistic 30 s an actual sim app might use). Aggressive polling makes test wall-clock observable. Production app behavior would be slower, which is fine — the master coordinator doesn't care about cadence.

**Three driving modes available**: direct master post, fake-app one-shot, fake-app standing policy. Most Phase 6 tests use direct master post for simplicity. Async-realism tests use fake-app standing policy. Both are first-class.

**`WindowPolicy.Manual` is the default per-bundle policy** for a fake-app. The fake-app does nothing automatically until a test sets a policy or directly posts.

**Negative assertions get a 1-second bounded delay**, matching Phase 3 §7.2's exception. Used in §7.2 to verify the agent stayed in `AwaitingSafeWindow` after only one of two flags went true. The general "no artificial delays" rule still applies to positive assertions.

**Master `_windowFlags` is ephemeral** — not in snapshot. Apps must re-heartbeat after master restart. Tests verify this explicitly (§7.4).

**Agent `PendingActivate` table is durable** — survives agent restart. The contract: agent's view of "what activation is pending" is the persistent record; master's view of "what flags are set" is derived from app reports.

**Signal direction is one-way `true`-only.** Master never sends `SignalSafeWindow(false)`. Cancel uses the explicit `Cancel` command (Phase 2 mechanism). The system-design choice — race window between signal and activation is sub-millisecond; flag flips after that are irrelevant.

**`signalSent` field in `SafeWindowResponse`** is what tests assert against to verify timing — "did this specific post cause the signal to fire". Different from `agentSwapEligible` which is the durable post-condition.

**Cooperative + RollbackAll incompatibility** is enforced at Phase 9, not Phase 6. Phase 6 tests with `RollbackAll` failure policy in deploy requests will produce non-cooperative behavior (since Phase 6 doesn't have two-phase commit). Phase 9 tests cover the incompatibility check.

**Per-fake-app artifact copy adds ~1 MB per fake-app to failure artifacts.** For a 4-fake-app topology, ~4 MB. Acceptable.

**The fake-app's HTTP API is at `http://127.0.0.1:{port}/api/fakeapp/*`.** Tests interact via `FakeAppHandle`, never raw HTTP. The endpoints exist but are an implementation detail.
