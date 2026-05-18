# Phase 2 Test Design
## Master Skeleton, Agent State Machine, Stub Transfer

*Companion to Test Framework Architecture, Phases 1–2 System Designs, Phase 1 Test Design*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 2 Tests Cover

Phase 2's system deliverables introduce the **two long-running production processes** that all subsequent phases build on: the ASP.NET Core master and the Windows-service agent. With those running, the first end-to-end bundle deployment becomes observable: an operator-issued deploy intent translates into SignalR commands, the agent's state machine progresses through Queued → Transferring → Verifying → Staged → ReadyToActivate → Activating → Active, and the agent's `active/{bundleId}` junction points at the right version directory containing the right files.

Phase 2's test deliverables build on Phase 1's framework foundation, adding everything related to running processes:

1. **`TestCluster` facade** — replaces `Phase1Workspace` as the top-level test handle. Owns a master process, zero-or-more agent processes, and the lifecycle around them.
2. **`MasterProcess` and `AgentProcess`** — typed wrappers around the production binaries. Handle startup health-checks, log discovery (via `LOG_FILE=` stdout line), graceful stop, force-kill, restart.
3. **`TestMasterClient`** — strongly-typed HTTP client covering both the production master REST API and the test-only `/api/test/*` endpoints.
4. **`TestAgentClient`** — strongly-typed HTTP client for each agent's test-only endpoint surface (production agents have no inbound HTTP server; the test surface is compile-gated as documented in the test framework architecture §10).
5. **Topology builder** and pre-built templates (`Minimal`, `MasterPlusAgents(N)`).
6. **Eventual assertions** — `EventuallyAsync(condition, timeout)` and friends, with automatic diagnostic-bundle capture on timeout.
7. **`/api/test/state/master`, `/api/test/state/agent`, `/api/test/diagnostic-bundle`, `/api/test/trace/intent/{id}`, `/api/test/force-snapshot`** — the first wave of test-only endpoints to land.
8. **Phase 2 test cases** — covering registration, basic deploy flow, state-machine transitions, master snapshot persistence, agent and master restart resilience.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Site config and identity resolution | Phase 3 |
| Group membership and `requiredForSession` semantics | Phase 3 / Phase 9 |
| Real `DirectHttp` transfer engine and master pull cache | Phase 4 |
| Cache fill coalescing | Phase 4 |
| Byte-range resume during transfer | Phase 4 |
| Zip extraction with per-file hash verification | Phase 4 |
| Relays and cascade | Phase 5 |
| Cooperative safe-window | Phase 6 |
| Chunked huge-file transfer | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit | Phase 9 |
| Time control (`TimeProvider` injection) | Phase 10 (framework piece present from Phase 2 but unused) |
| Failure injection middleware | Phase 4 |
| Fake-app process | Phase 6 |

Phase 2's "stub HTTP transfer" is intentionally minimal: master serves files directly from NAS via a simple `/content/bundles/{bundleId}/{version}/{filename}` route with no caching, no byte-range, no chunking. The agent GETs the URL, streams the response to local disk, computes a whole-file SHA-256, compares to the manifest's `groupHash` (zip variant only; raw variant transfer is also a single GET in Phase 2 but its full validation arrives with chunked engine in Phase 7).

### 1.3 Definition of "Tests Pass"

After Phase 2 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-2` and:

- Exit code 0
- All tests pass deterministically across at least 10 consecutive runs (no flakes)
- Total wall-clock under 3 minutes on a developer laptop
- Phase 1 tests continue to pass (no regression from new framework code)
- Deliberately induced failures preserve diagnostic artifacts including the master's diagnostic-bundle JSON and per-process log directories

---

## 2. What's Under Test

### 2.1 The Master Process

A single ASP.NET Core process (`SyncMaster.dll`) running:

- REST endpoints on a configured port:
  - `POST /api/deploy` — create a deploy intent
  - `GET /api/status` — full fleet state (replaces the earlier "fleet snapshot" framing; same data)
  - `GET /api/intents` — list intents
  - `GET /api/intents/{intentId}` — single intent detail
  - `GET /api/bundles` — registered bundles
- SignalR hub at `/hub` for agent connections
- Static file serving for content at `/content/bundles/{bundleId}/{version}/{*path}` — Phase 2 stub transfer reads directly from NAS
- Test-only endpoints under `/api/test/*` when `Testing.Enabled: true`

State held in memory, persisted to a JSON snapshot file on a periodic interval and on graceful shutdown.

### 2.2 The Agent Process

A Windows-service-shaped .NET process (`SyncAgent.dll`) running:

- A SignalR client connected to the master's `/hub`
- A per-bundle state machine (see §2.3)
- Local SQLite database (`agent.db`) for persistent state
- A directory structure under `DataRoot`:
  ```
  versions/{bundleId}/{version}/
    manifest.json
    bundle.zip                    (zip variant; Phase 2 doesn't extract — that's Phase 4)
  staging/{bundleId}/{version}/   (in-progress downloads)
  active/{bundleId}               (NTFS junction → versions/{bundleId}/{ActiveVersion}/)
  ```
- A test-only HTTP listener on a separate port, exposing `/api/test/*` endpoints. Production agents have no inbound HTTP server; this listener is gated by `Testing.Enabled` compile-time symbol and absent from production binaries.

### 2.3 The State Machine

Per-bundle states an agent tracks for any bundle it's been told about:

```
None → Queued → Transferring → Transferred → Verifying → Staged
                                                            ↓
        Active ← Activating ← ReadyToActivate ←──────────────
        
        (TransferFailed, VerificationFailed, ActivationFailed are terminal-with-retry sidelines)
```

Phase 2 implements all of these. Per-bundle state is persisted in `agent.db`'s `BundleState` table; survives agent restart.

The state machine is driven by:
- `ReceiveCommand(Stage, ...)` from master → triggers Queued → Transferring → ... → ReadyToActivate
- `ReceiveCommand(Activate, ...)` from master → triggers Activating → Active
- Internal errors (transfer failure, hash mismatch) → respective `*Failed` states

In Phase 2, the simplest deploy translates to a single intent → two commands (Stage then Activate). Phase 9 generalizes to two-phase commit; Phase 6 introduces the cooperative-hot-swap branch in the activation step.

### 2.4 Master Snapshot

JSON file at `{master.DataRoot}/snapshots/master-state.json`. Contains:

- Schema version (currently 1)
- Bundle registry (which bundles exist on NAS)
- Active intents and their states
- Fleet view (per-agent presence, current versions per bundle)

Written:
- Periodically (every 30 seconds in production; configurable to 5 seconds in tests for faster verification)
- On graceful shutdown
- On-demand via `POST /api/test/force-snapshot`

### 2.5 The Stub Transfer Mechanism

For the zip variant (which is what Phase 2 tests use almost exclusively):

```
Master:
  GET /content/bundles/{bundleId}/{version}/manifest.json    → serve from NAS
  GET /content/bundles/{bundleId}/{version}/bundle.zip       → serve from NAS

Agent (on Stage command):
  state: Queued
  GET {master}/content/bundles/{id}/{v}/manifest.json
  parse manifest
  state: Transferring
  GET {master}/content/bundles/{id}/{v}/bundle.zip
  stream to staging/{id}/{v}/bundle.zip
  compute SHA-256 while streaming
  state: Transferred
  compare to manifest.archive.sha256
  state: Verifying → Staged
  move staging/{id}/{v}/ to versions/{id}/{v}/
  state: ReadyToActivate

Agent (on Activate command, atomic-directory-swap mode):
  state: Activating
  repoint active/{id} junction to versions/{id}/{v}/
    (Phase 2: junction points to the version directory; Phase 4 introduces extracted/)
  state: Active
```

For raw bundles in Phase 2: same as zip — single GET, whole-file SHA-256 compared to `manifest.groupHash` (which for raw is the Merkle root, but Phase 2's stub treats it as an opaque file-content hash). Chunked-aware transfer arrives in Phase 7.

The stub transfer is deliberately fragile in ways that later phases fix: a transfer interruption forces a complete restart, no two agents share a download from the master, no cache between NAS reads. Phase 2 tests do not interrupt transfers because that's not what Phase 2's transfer is built to handle — they exercise the happy path and the documented failure semantics.

---

## 3. Topology

Phase 2's tests use two pre-built templates:

### 3.1 `Minimal` — 1 Master + 1 Agent

```csharp
var topo = TestClusterTopologyBuilder.Minimal();
// Equivalent to:
//   TestClusterTopologyBuilder.Empty()
//     .WithMaster(port: <allocated>)
//     .WithAgent("SIM-01", segment: "master-segment")
//     .Build();
```

Smallest meaningful Phase 2 topology. Used by most test cases.

### 3.2 `MasterPlusAgents(n)` — 1 Master + n Agents

```csharp
var topo = TestClusterTopologyBuilder.MasterPlusAgents(5);
```

All agents in the master's segment (no relays yet). Used for multi-agent deploy scenarios.

### 3.3 Generated Configuration

For each process the framework writes a configuration file before launching:

**Master (`appsettings.json`)**:
```json
{
  "AgentId":  "master",
  "Server": {
    "Url":            "http://127.0.0.1:9001",
    "ListenPort":     9001
  },
  "Paths": {
    "NasRoot":        "C:/Users/.../SyncSystem.Tests/abc12345/nas",
    "DataRoot":       "C:/Users/.../SyncSystem.Tests/abc12345/machines/master/data",
    "LogsRoot":       "C:/Users/.../SyncSystem.Tests/abc12345/machines/master/logs"
  },
  "Snapshot": {
    "IntervalSeconds":  5
  },
  "Logging": {
    "LogLevel": { "Default": "Information", "SyncMaster": "Debug" }
  },
  "Testing": {
    "Enabled": true
  }
}
```

**Agent (`agent.json`)**:
```json
{
  "AgentId":   "SIM-01",
  "MasterUrl": "http://127.0.0.1:9001",
  "Paths": {
    "DataRoot":     "C:/Users/.../SyncSystem.Tests/abc12345/machines/SIM-01/data",
    "AppDataRoot":  "C:/Users/.../SyncSystem.Tests/abc12345/machines/SIM-01/app-data",
    "LogsRoot":     "C:/Users/.../SyncSystem.Tests/abc12345/machines/SIM-01/logs"
  },
  "Logging": {
    "LogLevel": { "Default": "Information", "SyncAgent": "Debug" }
  },
  "Testing": {
    "Enabled":    true,
    "ListenPort": 9101
  }
}
```

`Testing.ListenPort` is the per-agent test-only HTTP listener port (§4.5). Only present when `Testing.Enabled: true`.

The CAL-property check (architecture §6.3) runs at cluster startup, walking every generated config: only the master config has a `Paths.NasRoot`. If any agent's config accidentally inherited one, the framework throws `InvalidTopologyException` before launching any process.

---

## 4. Framework Pieces Introduced in Phase 2

### 4.1 `TestCluster` Facade

Replaces Phase 1's `Phase1Workspace`. Owns the cluster lifecycle.

```csharp
public sealed class TestCluster : IAsyncDisposable
{
    public TestFsLayout Fs { get; }
    public BundleFactory Bundles { get; }
    public PublishCli Publish { get; }

    public MasterProcess Master { get; }
    public IReadOnlyList<AgentProcess> Agents { get; }
    public AgentProcess Agent(string agentId);

    public TestMasterClient MasterClient { get; }
    public TestAgentClient AgentClient(string agentId);

    public string RunId { get; }
    public TestClusterTopology Topology { get; }

    public static Task<TestCluster> StartAsync(
        TestClusterTopology topology,
        ITestOutputHelper output,
        CancellationToken ct = default);

    public Task EventuallyAsync(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        string? description = null,
        CancellationToken ct = default);

    public Task<DiagnosticBundle> CaptureDiagnosticBundleAsync(CancellationToken ct = default);

    public async ValueTask DisposeAsync();
}
```

Lifecycle on `StartAsync`:

1. `StrayProcessKiller.KillAllDotnet()` (belt-and-suspenders alongside assembly fixture)
2. Generate `runId`, create directory tree, allocate ports
3. Write configuration files
4. Run `TestClusterValidator.AssertOnlyMasterHasNasConfig(topology)` — fails fast if CAL property violated
5. Launch master, await `/api/test/health` returning 200
6. Launch each agent process, await each agent's registration (master's `/api/status` shows it Online)
7. Return the cluster handle

Lifecycle on `DisposeAsync`:

1. Capture diagnostic bundle if test failed (via xUnit `TestContext` integration)
2. Preserve logs and bundle to `{TestRoot}/_artifacts/{testName}-{ts}/`
3. Send SIGTERM-equivalent to each agent, wait up to 5 s for graceful exit
4. Send SIGTERM-equivalent to master, wait up to 5 s
5. Force-kill any still alive
6. Delete `{RunRoot}` unless `KeepArtifacts` is set
7. `StrayProcessKiller.KillAllDotnet()`

### 4.2 `MasterProcess`

```csharp
public sealed class MasterProcess : IAsyncDisposable
{
    public string LogFilePath { get; }                    // parsed from LOG_FILE=
    public int ListenPort { get; }
    public string BaseUrl => $"http://127.0.0.1:{ListenPort}";
    public bool IsRunning { get; }
    public int ProcessId { get; }

    public Task StartAsync(CancellationToken ct);
    public Task StopAsync(CancellationToken ct);          // graceful: SIGTERM-equivalent
    public void Kill();                                   // hard: simulate crash
    public Task RestartAsync(CancellationToken ct);

    public async ValueTask DisposeAsync();
}
```

The framework writes the master's `LOG_FILE=` line to the test output during startup. `StopAsync` waits for the graceful-shutdown path; `Kill` simulates a crash (no flush, no orderly snapshot). Tests use one or the other depending on what they want to verify.

Production master listens for a graceful-shutdown signal — `IHostApplicationLifetime.StopApplication()` triggered by SIGTERM on Linux or a service stop on Windows. The test framework's `StopAsync` on Windows uses `Process.CloseMainWindow()` followed by a wait — but the master is a console/service app without a window, so the framework uses an alternative: a test-only `POST /api/test/shutdown` endpoint that calls `IHostApplicationLifetime.StopApplication()` from within the process. Gated by `Testing.Enabled`.

### 4.3 `AgentProcess`

Same shape as `MasterProcess`, with an additional property:

```csharp
public sealed class AgentProcess : IAsyncDisposable
{
    public string AgentId { get; }
    public int TestApiPort { get; }
    public string TestApiBaseUrl => $"http://127.0.0.1:{TestApiPort}";
    public string LogFilePath { get; }
    public bool IsRunning { get; }
    public int ProcessId { get; }

    public Task StartAsync(CancellationToken ct);
    public Task StopAsync(CancellationToken ct);          // graceful: POST /api/test/shutdown
    public void Kill();                                   // hard: simulate crash
    public Task RestartAsync(CancellationToken ct);
}
```

The agent doesn't have a production-facing HTTP port (until Phase 5 introduces relays). The `TestApiPort` is the test-only listener.

Graceful shutdown uses the same mechanism as the master: a `POST /api/test/shutdown` endpoint that calls `IHostApplicationLifetime.StopApplication()` from within the agent process. This makes `StopAsync` symmetric across master and agents. Compile-gated like every test endpoint.

Health-check on startup: poll `GET {TestApiBaseUrl}/api/test/health` until it returns 200. Then poll the master's `/api/status` until the agent appears as `Online` — this confirms the SignalR Register call completed.

### 4.4 `TestMasterClient`

```csharp
public sealed class TestMasterClient
{
    public TestMasterClient(string baseUrl, ITestOutputHelper output);

    // Production API
    public Task<DeployResponse> DeployAsync(DeployRequest request, CancellationToken ct = default);
    public Task<FleetSnapshot> GetFleetAsync(CancellationToken ct = default);
    public Task<IReadOnlyList<IntentSummary>> GetIntentsAsync(CancellationToken ct = default);
    public Task<IntentDetail> GetIntentAsync(string intentId, CancellationToken ct = default);
    public Task<IReadOnlyList<BundleSummary>> GetBundlesAsync(CancellationToken ct = default);

    // Test-only API
    public Task<MasterStateDump> GetTestStateAsync(CancellationToken ct = default);
    public Task<DiagnosticBundle> GetDiagnosticBundleAsync(CancellationToken ct = default);
    public Task<IntentTrace> GetIntentTraceAsync(string intentId, CancellationToken ct = default);
    public Task ForceSnapshotAsync(CancellationToken ct = default);
    public Task<bool> HealthAsync(CancellationToken ct = default);
}
```

Returns strongly-typed records. The DTOs are shared between the production code and the test framework — there's a small `SyncSystem.Contracts` project that both reference.

### 4.5 `TestAgentClient` and the Agent's Test API

Production agents have no inbound HTTP server. The test framework requires per-agent state introspection, so each agent runs a tiny Kestrel listener when `Testing.Enabled` is true.

```csharp
public sealed class TestAgentClient
{
    public TestAgentClient(string testApiBaseUrl, ITestOutputHelper output);

    public Task<AgentStateDump> GetStateAsync(CancellationToken ct = default);
    public Task<BundleState?> GetBundleStateAsync(string bundleId, CancellationToken ct = default);
    public Task<IReadOnlyList<InstalledVersion>> GetInstalledVersionsAsync(CancellationToken ct = default);
    public Task<IReadOnlyList<PendingCommand>> GetPendingCommandsAsync(CancellationToken ct = default);
    public Task ForceReplayCommandsAsync(CancellationToken ct = default);
    public Task<bool> HealthAsync(CancellationToken ct = default);
}
```

The agent's test-only listener serves these endpoints. No production code is involved in serving them — the listener and routes are compile-gated behind `#if TESTING_ENABLED`.

Specifically, when `Testing.Enabled` is true, the agent's `Program.cs` adds:

```csharp
#if TESTING_ENABLED
if (config.GetValue<bool>("Testing:Enabled"))
{
    services.AddTestingEndpoints();   // registers Kestrel on Testing:ListenPort with /api/test/* routes
}
#endif
```

In a production build, `TESTING_ENABLED` is not defined and the entire registration is absent.

### 4.6 Topology Builder

```csharp
public static class TestClusterTopologyBuilder
{
    public static TopologyBuilder Empty();
    public static TestClusterTopology Minimal();
    public static TestClusterTopology MasterPlusAgents(int agentCount);
}

public sealed class TopologyBuilder
{
    public TopologyBuilder WithMaster(int? port = null);
    public TopologyBuilder WithAgent(string agentId, string? segment = null, int? testApiPort = null);
    public TestClusterTopology Build();
}
```

Phase 2 implements `Empty()`, `Minimal()`, and `MasterPlusAgents(n)`. Phase 5 adds `OneSegmentWithRelay(n)`, `TwoSegments(n, m)`, `FullCascade(s, p)`. Phase 9 adds `GroupReady`.

### 4.7 Eventual Assertions

```csharp
public static class EventualAssertions
{
    public static Task EventuallyAsync(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        string? description = null,
        Func<Task<DiagnosticBundle>>? onTimeoutCapture = null,
        CancellationToken ct = default);
}
```

Defaults: 30 s timeout, 200 ms poll. On timeout, throws a `TestTimeoutException` with:

- The `description` argument (so the failure message is human-readable)
- The most recent return value of `condition` (typically `false` from the final attempt)
- A captured `DiagnosticBundle` (from `onTimeoutCapture` if provided — the framework wires this to `TestCluster.CaptureDiagnosticBundleAsync` by default)
- A pointer to where the bundle was written for forensic inspection

`TestCluster.EventuallyAsync` is the recommended entry point — it pre-wires the diagnostic capture.

### 4.8 Diagnostic Bundle Type

Per test framework architecture §18.1, returned by `GET /api/test/diagnostic-bundle`:

```csharp
public sealed record DiagnosticBundle(
    DateTimeOffset CapturedAt,
    MasterStateDump MasterState,
    IReadOnlyList<AgentStateDump> AgentStates,
    IReadOnlyList<IntentWithTrace> Intents,
    IReadOnlyList<CacheStateDump> Caches,                  // empty in Phase 2 (no cache yet)
    FleetSyncModeDump? FleetSyncMode,                      // null in Phase 2 (no fleet sync yet)
    IReadOnlyList<LogEntry> RecentWarnings,
    IReadOnlyList<ComponentHealth> ComponentHealth);

public sealed record IntentWithTrace(
    string IntentId,
    string Kind,
    string State,
    double AgeSeconds,
    IReadOnlyList<TraceEntry> Trace);

public sealed record TraceEntry(
    DateTimeOffset At,
    string Kind,                       // StateTransition | CommandSent | CommandAcked | Error
    string? FromState,
    string? ToState,
    string? AgentId,
    string? Detail);

public sealed record ComponentHealth(
    string Component,                  // "master" or "SIM-01" or "REL-A"
    double LastEventAgoSeconds,
    int ErrorCount);
```

On test failure, the framework saves this as `{TestRoot}/_artifacts/{testName}-{ts}/diagnostic-bundle.json` for an AI agent to inspect.

---

## 5. Test Fixtures

### 5.1 Bundle Fixtures Reused from Phase 1

Phase 1's `BundleFixtures` continue to serve. Phase 2 deploys these bundles to agents:

- `SingleSmallFile` — fastest happy path
- `ThreeJsonFiles` — typical Config bundle deploy
- `MixedContent` — small but multi-file deploy

The 192 MB raw fixture isn't used in Phase 2 because the stub transfer would take noticeably long and Phase 2's transfer mechanism doesn't yet need to be exercised at scale. Phase 7 (chunked transfer) is where raw-variant deployment gets exercised.

### 5.2 Pre-Published Test Bundles

Most Phase 2 tests need a bundle published to NAS before they start. The framework offers:

```csharp
public static class PreparedBundles
{
    public static async Task<PreparedBundle> SingleSmallFileAsync(
        TestCluster cluster, string bundleId, string version);

    public static async Task<PreparedBundle> ThreeJsonFilesAsync(
        TestCluster cluster, string bundleId, string version);
}

public sealed record PreparedBundle(
    string BundleId,
    string Version,
    string GroupHash,                   // for assertion convenience
    IReadOnlyDictionary<string, byte[]> Files,
    string NasVersionDir);
```

Each `Prepare...` method invokes `syncpub` (via the Phase 1 `PublishCli`) against a generated source directory and returns a typed handle. Calling this in a test setup is a single line:

```csharp
var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-A", "v1");
```

### 5.3 Test Cluster Configuration Tweaks

Most tests use default cluster config. A few override:

| Tweak | When |
|---|---|
| `SnapshotIntervalSeconds = 1` | Snapshot-persistence tests that need to observe writes |
| `KeepArtifactsOnSuccess = true` | When iterating on a specific test locally |

These are properties on `TestClusterTopology` and flow through to the generated `appsettings.json` and `agent.json`.

---

## 6. Test Scenarios

### 6.1 Cluster Startup and Health

| Scenario | Assertion summary |
|---|---|
| Minimal topology starts cleanly | Master reports healthy; agent reports healthy; agent visible in master's fleet as Online |
| Master fails to start (e.g., port already in use) | `TestCluster.StartAsync` throws with diagnostic detail; no leftover processes |
| Agent fails to start | Other processes started successfully are torn down; cluster start fails fast |
| Cluster disposes cleanly | All processes exit; runRoot deleted; no zombie dotnet processes remain (verified by post-test process scan) |
| `MasterPlusAgents(5)` all online | All 5 agents Online in fleet within 10 s |

### 6.2 SignalR Registration and Presence

SignalR's keepalive config (used in both production and tests, no test-mode override): `KeepAliveInterval = 15 s`, `ClientTimeoutInterval = 30 s`. Hard-killed clients show as Unreachable within 30 s. These are the standard ASP.NET Core SignalR defaults — keeping them avoids divergence between production and test behaviour.

| Scenario | Assertion summary |
|---|---|
| Agent registers on startup | Master's fleet shows the agent with correct `agentId`, `presence: Online`, recent `lastSeenAt` |
| Agent disconnects (graceful stop) | Master's fleet shows the agent as `Unreachable` within 5 s (SignalR `OnDisconnectedAsync` fires immediately on clean close) |
| Agent reconnects after restart | Master's fleet shows the agent back to `Online`; previous state intact (same `agentId`) |
| Agent killed hard | Master's fleet shows the agent as `Unreachable` within 30 s (SignalR `ClientTimeoutInterval`) |
| Multiple agents register simultaneously | All appear in fleet within 10 s |

The "agent killed hard" test uses an eventual-assertion timeout of 60 s, giving the 30 s keepalive detection ample headroom.

### 6.3 Basic Deploy Happy Path

| Scenario | Assertion summary |
|---|---|
| Deploy small bundle to one agent | Intent created; agent transitions through full state machine; reaches Active; files present in `versions/.../` and accessible via `active/{id}` junction |
| Manifest is correctly downloaded and parsed | Agent's `manifest.json` on disk matches NAS copy byte-for-byte; SHA-256s match |
| Bundle zip is correctly downloaded | Agent's local `bundle.zip` SHA-256 equals `manifest.archive.sha256` (which equals `groupHash`) |
| Agent's `active/{bundleId}` junction points to the right version | Junction target is `versions/{bundleId}/v1/` |
| Files visible through the junction | Reading `active/{bundleId}/...` returns the expected content (note: Phase 2 doesn't extract zips, so the junction points to a directory containing `bundle.zip` and `manifest.json`; Phase 4 introduces extraction) |
| Deploy to 5 agents | All 5 reach Active within 30 s |

### 6.4 State Machine Transitions

For a single deploy, observe each transition occurred and in the right order.

| Scenario | Assertion summary |
|---|---|
| Per-state milestones reported to master | Master's intent trace contains entries for `Queued`, `Transferring`, and `Active` in chronological order (other intermediate states may or may not appear as distinct trace entries; the milestone check is robust to that variance) |
| Each trace entry has a timestamp | Trace entries are monotonically non-decreasing in time |
| Transient states observable from agent | A poll of `/api/test/state/agent` during the deploy catches the agent in `Transferring` at some point (eventually-asserts state becomes `Transferring` before becoming `Active`) |
| Agent's SQLite `BundleState` reflects the final state | `current == "Active"` for the bundle after deploy |

The "key milestones in order" approach intentionally tolerates production tracing being coarser or finer-grained than the state machine's full enum. What matters is that the meaningful waypoints are recorded — start, in-progress, end — in the right temporal order. A test that asserted on every state transition in a fixed list would be brittle if the production code ever coalesces traces (e.g. emits `Transferring → Verifying` as one trace entry covering both).

### 6.5 Master Snapshot Persistence

| Scenario | Assertion summary |
|---|---|
| Snapshot file exists after configured period | `master-state.json` in `data/snapshots/` after SnapshotIntervalSeconds elapses |
| Snapshot contains intents | After a deploy completes, snapshot file's `intents[]` includes that intent |
| Force-snapshot endpoint works | After `POST /api/test/force-snapshot`, file mtime is within 1 s |
| Snapshot schemaVersion is 1 | Per Phase 2 design |
| Master graceful shutdown writes snapshot | After `StopAsync`, snapshot file's mtime is recent |

### 6.6 Restart Resilience

| Scenario | Assertion summary |
|---|---|
| Master restart after deploy completed | After restart, fleet view shows agent still Active for the bundle; intent still Complete; no duplicate intent created |
| Master crash (Kill) mid-deploy | After restart and agent reconnect, agent's state replayed via Register; intent resumed; eventually completes |
| Master crash before snapshot write | Loses last few seconds of intent state; on restart, master may re-send Stage to an agent that already has the bundle (agent handles idempotently — reports already-Staged) |
| Agent graceful restart after Active | Bundle remains Active; junction intact; no re-transfer triggered |
| Agent crash after Transferring (state machine mid-step) | After restart, agent re-reads `BundleState` from SQLite; if state was `Transferring`, restarts the transfer (stub transfer doesn't resume) |
| Agent restart while master is down | Agent reconnects when master comes back; state preserved |

### 6.7 Test API Endpoints

| Scenario | Assertion summary |
|---|---|
| `GET /api/test/state/master` returns full state | Includes fleet, intents, bundle registry |
| `GET /api/test/state/agent` returns full agent state | Per-bundle states, installed versions, pending commands |
| `GET /api/test/diagnostic-bundle` returns one-shot snapshot | All sub-sections populated; correct format |
| `GET /api/test/trace/intent/{id}` returns trace | Multiple entries for completed intent; chronological |
| `GET /api/test/health` returns 200 on both master and agent | Smoke test, always |

### 6.8 Diagnostic Capture on Failure

| Scenario | Assertion summary |
|---|---|
| A test that intentionally times out captures diagnostics | `{TestRoot}/_artifacts/{testName}-{ts}/` contains `diagnostic-bundle.json`, master log file copy, agent log file copies |
| A test that asserts incorrectly captures diagnostics | Same — diagnostic capture is in the test framework's failure hook |
| Diagnostic bundle JSON is parseable | Round-trip through `JsonSerializer` produces equivalent record |
| Failure summary printed to test output | Test runner stdout includes failure banner with paths |

---

## 7. Assertion Patterns

### 7.1 Smoke Test

```csharp
[Fact]
[Trait("Phase", "2")]
public async Task Cluster_MinimalTopology_StartsAndStops()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    Assert.True(await cluster.MasterClient.HealthAsync());
    Assert.True(await cluster.AgentClient("SIM-01").HealthAsync());

    var fleet = await cluster.MasterClient.GetFleetAsync();
    var agent = Assert.Single(fleet.Agents);
    Assert.Equal("SIM-01", agent.AgentId);
    Assert.Equal("Online", agent.Presence);
}
```

### 7.2 Basic Deploy

```csharp
[Fact]
[Trait("Phase", "2")]
public async Task Deploy_SingleAgent_ReachesActive()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-A", "v1");

    var resp = await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId:        Guid.NewGuid().ToString(),
        BundleId:        bundle.BundleId,
        Version:         bundle.Version,
        Target:          new TargetSpec("Agent", AgentIds: new[] { "SIM-01" }),
        Priority:        "Normal"));

    await cluster.EventuallyAsync(
        async () =>
        {
            var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
            return state?.State == "Active" && state.CurrentVersion == bundle.Version;
        },
        description: "agent reaches Active for Cfg-A v1");

    // Filesystem assertions on the agent's directory tree
    var agentDataRoot = cluster.Fs.AgentDataRoot("SIM-01");
    var versionDir = Path.Combine(agentDataRoot, "versions", bundle.BundleId, bundle.Version);
    FsAssertions.DirectoryExists(versionDir);
    FsAssertions.FileExists(Path.Combine(versionDir, "manifest.json"));
    FsAssertions.FileExists(Path.Combine(versionDir, "bundle.zip"));
    FsAssertions.FileSha256Is(Path.Combine(versionDir, "bundle.zip"), bundle.GroupHash);

    var junctionPath = Path.Combine(agentDataRoot, "active", bundle.BundleId);
    FsAssertions.JunctionTargetEquals(junctionPath, versionDir);
}
```

The eventual assertion captures the diagnostic bundle if it times out, so on failure the AI agent (or developer) gets a one-stop JSON file showing the master's fleet view, the agent's state machine state, the intent's transition trace, recent warnings, and component health timestamps.

### 7.3 Multi-Agent Deploy

```csharp
[Fact]
[Trait("Phase", "2")]
public async Task Deploy_FiveAgents_AllReachActive()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(5);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-B", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Agent",
                                 AgentIds: cluster.Agents.Select(a => a.AgentId).ToArray()),
        Priority: "Normal"));

    await cluster.EventuallyAsync(
        async () =>
        {
            foreach (var agent in cluster.Agents)
            {
                var s = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundle.BundleId);
                if (s?.State != "Active" || s.CurrentVersion != bundle.Version) return false;
            }
            return true;
        },
        timeout: TimeSpan.FromSeconds(60),
        description: "all 5 agents reach Active");
}
```

### 7.4 Master Restart Resilience

```csharp
[Fact]
[Trait("Phase", "2")]
public async Task Master_Restart_PreservesActiveDeployments()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-C", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Agent", AgentIds: new[] { "SIM-01" }), "Normal"));

    // Wait for Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "initial deploy reaches Active");

    // Force a snapshot, then restart master
    await cluster.MasterClient.ForceSnapshotAsync();
    await cluster.Master.RestartAsync(CancellationToken.None);

    // After restart, agent should still be Online and bundle still Active in master's view
    await cluster.EventuallyAsync(async () =>
        {
            var fleet = await cluster.MasterClient.GetFleetAsync();
            var agent = fleet.Agents.SingleOrDefault(a => a.AgentId == "SIM-01");
            if (agent?.Presence != "Online") return false;
            var bundleState = agent.BundleStates.SingleOrDefault(b => b.BundleId == bundle.BundleId);
            return bundleState?.State == "Active";
        },
        description: "after master restart, agent re-registers with bundle Active");

    // The intent should still exist and be Complete
    var intents = await cluster.MasterClient.GetIntentsAsync();
    var theIntent = intents.Single(i => i.BundleId == bundle.BundleId);
    Assert.Equal("Complete", theIntent.State);
}
```

### 7.5 Agent Crash Recovery

```csharp
[Fact]
[Trait("Phase", "2")]
public async Task Agent_HardCrash_MidTransfer_RecoversAfterRestart()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-D", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Agent", AgentIds: new[] { "SIM-01" }), "Normal"));

    // Wait until agent enters Transferring (transient state)
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Transferring",
        timeout: TimeSpan.FromSeconds(5),
        description: "agent is mid-transfer");

    // Hard-kill the agent
    cluster.Agent("SIM-01").Kill();

    // Restart the agent
    await cluster.Agent("SIM-01").StartAsync(CancellationToken.None);

    // Eventually reaches Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromSeconds(30),
        description: "after agent restart, deploy completes");
}
```

In Phase 2, the stub transfer doesn't support resume, so the post-restart transfer starts from scratch. That's fine — the assertion is just "eventually reaches Active", not "no bytes re-downloaded". Phase 4 introduces byte-range resume; Phase 4 tests verify the no-redownload property.

---

## 8. Logging and Diagnostics

### 8.1 Per-Process Logs

Each process writes its log to its own machine directory, as established by the test framework architecture §16. Master logs to `machines/master/logs/current.log`; each agent to `machines/{agentId}/logs/current.log`. Each process announces its log path on its first stdout line:

```
LOG_FILE=C:\Users\.../SyncSystem.Tests/abc12345/machines/master/logs/current.log
LOG_FILE=C:\Users\.../SyncSystem.Tests/abc12345/machines/SIM-01/logs/current.log
LOG_FILE=C:\Users\.../SyncSystem.Tests/abc12345/machines/SIM-02/logs/current.log
```

The framework parses each and records it in `MasterProcess.LogFilePath` / `AgentProcess.LogFilePath`.

### 8.2 Test Runner Stdout

The framework writes a setup banner naming each process and its log:

```
[setup] runId = abc12345
[setup] launched master (pid=12345) → http://127.0.0.1:9001
[setup]   log: C:\...\machines\master\logs\current.log
[setup] launched agent SIM-01 (pid=12346, test-port=9101) → registered with master in 1.2s
[setup]   log: C:\...\machines\SIM-01\logs\current.log
[setup] cluster ready in 3.4s
```

### 8.3 Failure Capture

When a test fails (via `xunit.runner` outcome detection), `TestCluster.DisposeAsync` captures:

```
{TestRoot}/_artifacts/{testFullName}-{timestampUtc}/
  diagnostic-bundle.json           ← /api/test/diagnostic-bundle at failure time
  failure-summary.json             ← test name, exception, paths
  machines/
    master/
      current.log                  ← copy of master's log file at failure time
    SIM-01/
      current.log
    ...
```

The diagnostic bundle is the canonical single-document answer to "what was the state of everything at the moment this test failed". For an AI agent debugging a failure, opening `diagnostic-bundle.json` is the first action.

### 8.4 Test Runner Failure Banner

On failure, before throwing the assertion:

```
[failure] test=Deploy_SingleAgent_ReachesActive
[failure] artifacts: C:\...\_artifacts\Deploy_SingleAgent_ReachesActive-20260518123456\
[failure]   diagnostic-bundle.json
[failure]   machines/master/current.log
[failure]   machines/SIM-01/current.log
[failure] master state at failure: { agents: 1 online, intents: 1 in flight (state: Transferring) }
```

Single line summary in the runner output; the JSON has the detail.

---

## 9. CI/CD Integration

Per Phase 1 §9, the canonical entry is `scripts/run-tests.ps1`. Phase 2 adds:

### 9.1 Phase 2 Workflow

```yaml
# .github/workflows/phase2-tests.yml
name: Phase 2 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase2:
    runs-on: windows-latest
    timeout-minutes: 15

    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '8.0.x'

      - name: Pre-job stray-process kill
        shell: pwsh
        run: |
          $names = @("dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp")
          foreach ($name in $names) {
            Get-Process -Name $name -ErrorAction SilentlyContinue |
              Where-Object { $_.Id -ne $PID } |
              Stop-Process -Force -ErrorAction SilentlyContinue
          }

      - name: Run Phase 1+2 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-2

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase2-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase2-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

Phase 2 PRs run `Phase 1-2` regression — Phase 1 tests must continue to pass alongside Phase 2.

### 9.2 Local Developer Usage

```pwsh
# Run Phase 2 only (iterating on new tests):
.\scripts\run-tests.ps1 -Phase 2

# Run Phase 1+2 regression before committing:
.\scripts\run-tests.ps1 -Phase 1-2

# Quick re-run without rebuild:
.\scripts\run-tests.ps1 -Phase 2 -NoBuild
```

Timeout budget: Phase 2 suite itself is ~2 minutes; Phase 1+2 combined ~3 minutes.

### 9.3 Resource Bounds

Phase 2's largest topology is `MasterPlusAgents(5)` = 6 processes. At ~150 MB resident each that's ~1 GB. Well within the 4 GB limit of standard CI runners.

---

## 10. Implementation Sequence

1. **`SyncSystem.Contracts` project** — shared DTOs between production and test code. Establish records: `DeployRequest`, `DeployResponse`, `FleetSnapshot`, `IntentSummary`, `IntentDetail`, `BundleState`, `MasterStateDump`, `AgentStateDump`, `DiagnosticBundle`, `TraceEntry`, `ComponentHealth`.

2. **`TestMasterClient`** scaffolding — `HttpClient` wrapper, JSON deserialization, error handling. Initially returns empty/null; gets fleshed out as endpoints exist.

3. **`TestAgentClient`** scaffolding — same pattern.

4. **`MasterProcess`** — launch `dotnet SyncMaster.dll`, parse `LOG_FILE=`, health-poll. Test: start and stop a real master with a generated config; verify `/api/test/health` returns 200; verify log file populated.

5. **`AgentProcess`** — analogous. Test against the production agent.

6. **`TestClusterTopologyBuilder.Minimal()`** and `MasterPlusAgents(n)`. Tests on the produced topologies.

7. **`TestCluster.StartAsync`** — orchestrates: directories, configs, port allocation, CAL property check, master launch, agent launches. Test: start Minimal, verify both processes alive and reachable; dispose; verify zombies cleaned.

8. **First Phase 2 smoke test**: `Cluster_MinimalTopology_StartsAndStops` (§7.1).

9. **`EventualAssertions.EventuallyAsync`** with timeout and diagnostic capture. Tests on synthetic conditions.

10. **`PreparedBundles.SingleSmallFileAsync`** — wraps `PublishCli` to make bundle setup one-line. Tests.

11. **`POST /api/deploy`** on master + `Deploy_SingleAgent_ReachesActive` test (§7.2). This is the major end-to-end milestone.

12. **State machine transition trace assertions** — `GET /api/test/trace/intent/{id}` round trip. Tests.

13. **`MasterPlusAgents(5)` multi-agent deploy** test (§7.3).

14. **`POST /api/test/force-snapshot` + snapshot persistence tests** (§6.5).

15. **`Master.RestartAsync`** and `Master.Kill` — restart resilience tests (§7.4).

16. **`Agent.RestartAsync`** and `Agent.Kill` — agent crash recovery (§7.5).

17. **Diagnostic capture on test failure** — write a deliberately-failing test, verify artifacts populated correctly.

18. **Phase 2 workflow YAML** committed; first push to a feature branch runs Phase 1+2.

After step 18, Phase 2 testing is complete.

---

## 11. Locked Decisions

**`TestCluster` replaces `Phase1Workspace`**: Phase 2 onward uses `TestCluster`. `Phase1Workspace` is retained only for Phase 1 tests (its own use case — degenerate topology with no processes). Phase 1 tests do not migrate to `TestCluster`.

**Agent test-only HTTP listener**: a small Kestrel listener on a separate per-agent port (different from any production data-plane port). Compile-gated by `TESTING_ENABLED` symbol — completely absent from production binaries. Phase 5's relays still need this when they don't already have a Kestrel (regular relays do; the relay's production data-plane Kestrel will also serve `/api/test/*` from Phase 5 onward, retiring the separate test listener for relays specifically).

**Graceful shutdown via `POST /api/test/shutdown` on both master and agents**: symmetric mechanism, both call `IHostApplicationLifetime.StopApplication()` from within the process. Compile-gated. Avoids platform-specific signal handling.

**Stub transfer is single-GET, no resume**: Phase 2's deliberate fragility. Tests do not interrupt transfers mid-stream. Crash recovery tests restart the agent from a documented state (`Transferring`) and accept that the transfer restarts from byte 0. Phase 4 tests will exercise byte-range resume.

**Junction in Phase 2 points to the version directory containing `bundle.zip`**: not to an extracted directory tree. Phase 4 introduces extraction; until then, the consuming app would have to unzip itself (in real Phase 2 production this would be temporary). Phase 2 tests assert the junction target without asserting extracted-file presence.

**Snapshot period 5 s in tests, 30 s in production**: configurable via `Snapshot.IntervalSeconds` in the master's `appsettings.json`. Default is 30 in production; the test framework writes 5 to the generated config for faster test verification.

**Eventual-assertion timeout default 30 s**: per architecture §11.3. Overridable per-call. The 30 s default works for all Phase 2 tests; later phases with larger transfers use longer per-call timeouts where needed.

**Topology builder API canonical, JSON optional**: Phase 2 uses programmatic builders only. JSON serialization of `TestClusterTopology` exists and is correct, but no Phase 2 tests use the JSON form. Pre-built templates (`Minimal`, `MasterPlusAgents(n)`) live alongside the builder.

**No artificial delays in tests**: tests rely on `EventuallyAsync` with realistic timeouts. There are no `Task.Delay`-based "wait for things to settle" patterns. If a test needs to wait for something, it expresses what it's waiting for as a condition.

**Single port pool**: master ports, future relay data-plane ports, and per-agent test API ports all draw from one allocator starting at 9000. Keeps the framework simple; ports are abundant on a single test host.

**`PreparedBundles` as static class**: methods like `PreparedBundles.SingleSmallFileAsync(cluster, ...)` rather than extension methods on `TestCluster`. Discoverable via IntelliSense as a single namespace; matches the framework's other helper-class conventions (`StrayProcessKiller`, `BundleManifestReader`).

**SignalR keepalive uses ASP.NET Core SignalR defaults**: `KeepAliveInterval = 15 s`, `ClientTimeoutInterval = 30 s`. Same in production and tests — no test-mode override. The "agent killed hard" detection takes up to 30 s; the corresponding test uses a 60 s eventual-assertion timeout for headroom.

**`Agent` with explicit `agentIds` is the canonical `TargetSpec` for Phase 2 tests**: Phase 2's `POST /api/deploy` accepts only `target.type == "Agent"` (system design §4); other target types return 400. Multi-agent tests enumerate `cluster.Agents.Select(a => a.AgentId)` to build the list. Group/Fleet/Capability/LogicalNode target types arrive in Phase 3 and Phase 9 tests, not Phase 2.

**Trace assertions check key milestones, not every transition**: Phase 2 trace assertions verify that `Queued`, `Transferring`, and `Active` appear in the intent trace in chronological order. Intermediate states (`Transferred`, `Verifying`, `Staged`, `ReadyToActivate`, `Activating`) may or may not appear as distinct trace entries — the assertion tolerates either. This makes tests robust to coarser-grained tracing in production code without sacrificing the meaningful-progression guarantee.
