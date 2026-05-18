# Integration Test Framework
## Architecture Design Document

*Companion to Sync System Architecture Revision 2, API Specification, Phases 1–11 Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Purpose and Scope

This document specifies an integration test framework that runs the entire sync system on a single development machine while preserving the illusion of a real multi-machine fleet. Tests exercise the system through its public HTTP and SignalR surfaces, using the *actual production binaries* of master, relay, and agent — not in-process simulations. Each simulated machine has its own isolated filesystem under the test root, its own configuration, its own bound localhost port, and its own process identity.

Test sequences are autonomous: no GUI, no manual steps, fully scriptable from an AI coding agent or a CI/CD pipeline. They are repeatable: every test starts from a known clean state. They are fast: small fixture files plus sparse files for huge-file scenarios. They are decisive: every assertion compares observed file paths/contents and observed API state against expected values.

This document covers:

- The process model and how simulated "machines" map to OS processes
- Filesystem isolation per simulated machine
- Network model: localhost port allocation
- The NAS abstraction and how production SMB is substituted for tests
- Time control without breaking production code paths
- Sparse-file support for chunked transfer tests
- Cluster topology declaration
- Test-only API additions that make the system observable
- The test framework's structure, helpers, and assertion model
- Failure injection
- Lifecycle: setup, run, teardown, repeatability
- CI/CD integration
- The per-phase progression of test designs

It does **not** cover any individual phase's tests — those go in per-phase test design documents, one per phase, mirroring the system phase docs. This document is the common foundation each of them builds on.

---

## 2. Goals and Non-Goals

### 2.1 Goals

- **High fidelity**: tests exercise the production code paths of master, relay, and agent. No "in-memory" mock variants of these components. The only substitutions are for SMB (replaced by direct local FS access) and time (controllable for window/schedule tests).
- **Single-host execution**: any developer or CI runner can run the full test suite on one Windows machine with no external infrastructure (no real NAS appliance, no real SMB server, no real network topology).
- **Repeatability**: every test starts from a clean filesystem, clean SQLite, clean snapshot. State carried over from prior tests is treated as a defect.
- **Speed**: the full suite for any single phase runs in under 5 minutes on a developer laptop. Phase 7 (chunked huge-file) uses sparse files to keep wall-clock times short even for declared sizes in the tens of GB.
- **Determinism**: tests rely on eventual-consistency primitives (poll-until-condition with timeouts) rather than fixed sleeps. Flaky tests are bugs.
- **Public-API-only**: tests interact with master via REST and SignalR exactly the way production clients do. They never reach into master internals via reflection or in-process service injection. Direct filesystem inspection is permitted (and central to many assertions) but only on the simulated machine filesystems, never via private methods of running processes.
- **Composability**: a topology declared once for a test can be reused across many tests. A topology is data, not code.

### 2.2 Non-Goals

- Performance benchmarking. The framework's job is *correctness* verification, not throughput characterization. Some tests have wall-clock assertions ("transfer completes in under N seconds") but only as sanity checks.
- Production deployment automation. The same configuration files used by tests are deliberately *not* meant to be the deployment artifacts for real fleets — different concerns (security, monitoring, machine layout) apply.
- True multi-host testing. Tests that prove "the system works across actual physical machines on actual subnets" are a separate, manual concern handled in a staging environment.
- GUI test automation. The operator UI is reachable from tests via REST (because it's a thin shell over REST) but its DOM is not driven via headless browsers.

### 2.3 Hard Constraints

- Tests run on Windows. Production runs on Windows. There is no Linux/macOS test target — the framework code uses Windows-specific primitives directly (NTFS junctions, `FSCTL_SET_SPARSE`) without platform conditional branches.
- No admin privileges required. Tests do not bind to privileged ports, do not modify system services, do not require elevated PowerShell.
- No external network. The localhost loopback is the only network in play. The framework binds all listeners to `127.0.0.1`.
- No third-party process-introspection libraries. Standard .NET BCL only for process management.

---

## 3. The Single-Host, Multi-Process Model

### 3.1 Why Real Processes

The framework spawns each simulated machine as its own OS process running the actual production binary, configured to point at a per-machine working directory. The alternative — hosting all components in one process via DI containers — was rejected because:

- Production code paths run a Generic Host with hosted services, scoped DI, file IO, SQLite, Kestrel. In-process hosting either duplicates that infrastructure (writing two production stacks side by side) or shortcuts past it (losing fidelity).
- Real processes have real failure modes: crashes, hangs, resource exhaustion. The framework can kill any process at any time and verify recovery. An in-process variant can't simulate a master crash without also crashing the test runner.
- The SignalR connection from agent to master is a real connection over loopback HTTP. The auto-reconnect logic, the Register replay, the per-connection backpressure — all exercised exactly as in production.

The startup cost of a .NET 8 process on a modern laptop is ~100–200 ms. A 10-process cluster takes a few seconds to come up. Acceptable for test setup.

### 3.2 Process Types

| Process | Production binary | Role in test |
|---|---|---|
| Master | `SyncMaster.exe` (or `dotnet SyncMaster.dll`) | The one master, hosting the master REST + SignalR endpoints |
| Relay | `SyncAgent.exe` with `isRelay: true` in slice | An agent process designated as relay; runs its data-plane HTTP listener (Phase 5) |
| Agent | `SyncAgent.exe` with `isRelay: false` | Regular workload-running agent (or pretending to be) |
| Test runner | xUnit host | Orchestrates: spawns processes, drives test scenarios, makes assertions |
| Fake-app probe | `FakeApp.exe` (new, framework-supplied) | Simulates the consuming app from Phase 6 onward — issues `POST /api/safe-window`, calls finalize, reads files |
| NAS host | None — directory in test root | NAS is just a folder under the test root; master accesses via local FS |

Each is a separate process, separate working directory, separate identity. The test runner is the only process that watches everything.

### 3.3 Process Lifetime per Test

The default lifecycle is **per-test**: each `[Fact]` spins up the topology, executes assertions, tears down. For tests that share an expensive setup (e.g. a five-segment topology with 50 agents), an `xUnit IClassFixture` brings up the topology once for the test class and tears down at the end, with each test responsible for resetting state via API.

The framework supplies both patterns. Most tests use per-test because resetting state via API is harder than just restarting. Tests for slow scenarios use the fixture pattern.

### 3.4 Resource Bounds

A test cluster of (1 master + 3 relays + 20 agents + 5 fake-apps) = 29 processes. At ~150 MB per .NET process steady-state, that's ~4 GB resident. Within the bounds of a 16 GB developer machine. Larger clusters (200 agents) are doable but typically don't add coverage; we cap most tests at 20 agents and rely on Phase-5/Phase-10 specific tests for the larger fleet shapes.

---

## 4. Filesystem Isolation

### 4.1 The Per-Machine Filesystem

Every simulated machine has a directory that *is* its filesystem from the perspective of the running process. The process's `appsettings.json` and `agent.json` point all paths inside this directory. The process never reads or writes outside of it (except to the NAS path, which is by design a different directory shared with the master).

For a test with run-ID `xyz123`, the layout is:

```
{TestRoot}/{runId}/
  nas/                                    ← The NAS, accessed only by master
    bundles/
      {bundleId}/
        latest.json
        versions/{version}/...
        _trash/
    Recordings/
      {sessionId}/...
      _staging/...
      _trash/
  machines/
    master/
      data/                               ← Master's DataRoot
        master.db
        cache/
          bundles/
          _fill/
          _trash/
        snapshots/
      logs/
      config/
        appsettings.json                  ← references nas/ at absolute path
        site-config.json
    REL-A/                                ← A relay agent's "machine"
      data/                               ← Its DataRoot
        agent.db
        versions/
        staging/
        active/
        relay-cache/                      ← Phase 5 relay cache
          bundles/
          _fill/
          _trash/
      logs/
      config/
        agent.json
    SIM-01/                               ← A regular agent's "machine"
      data/
        agent.db
        versions/
        staging/
        active/
        recordings/
      app-data/                           ← What the "consuming app" sees
        Data/                             ← The active/ junction points here
      logs/
      config/
        agent.json
    fake-app-LN-42/                       ← Fake-app instance for logical node 42
      logs/
  publish-source/                         ← Where syncpub reads source files for test bundles
    {bundleId}/
      source-files/
  artifacts/                              ← Test runner's own output
    test-run.log
    cluster-state-dumps/
```

Every path the master, agent, or relay knows about is rooted under one of these per-machine directories. Cross-contamination (an agent writing to another agent's directory) is impossible because no process knows the other's paths.

### 4.2 Configuration Generation

The test framework generates `appsettings.json` and `agent.json` for each process at test setup. The fields are computed from the topology declaration:

```csharp
public sealed record TestMasterConfig(
    string AgentId,                  // "master"
    int ListenPort,                  // e.g. 9000
    string DataRoot,                 // {TestRoot}/{runId}/machines/master/data
    string NasRoot,                  // {TestRoot}/{runId}/nas
    string LogsRoot,                 // ...
    string ConfigRoot,
    TestSiteConfig SiteConfig);

public sealed record TestAgentConfig(
    string AgentId,
    int ListenPort,                  // 0 for non-relay (no listener)
    string DataRoot,
    string AppDataRoot,              // Where active/ junction points reach
    string MasterUrl,                // http://127.0.0.1:{masterPort}
    string LogsRoot,
    string ConfigRoot);
```

Site config is generated similarly with all paths absolute (master TZ is local; URLs are localhost-bound). Generation happens once at test setup; configs are written to disk before processes start.

### 4.3 Cleanup and Repeatability

```
on test setup:
  testRoot = Path.Combine(globalTestRoot, GenerateRunId())
  Directory.CreateDirectory(testRoot)
  generate configs, create directory structure
  
on test teardown:
  for each process: SendStopSignal + Wait + KillIfStillAlive
  if not config.KeepArtifactsOnSuccess and test passed:
    Directory.Delete(testRoot, recursive)
  else if not config.KeepArtifactsOnFailure and test failed:
    copy logs to artifacts dir; delete data dirs
```

The `runId` is unique per test (typically a GUID prefix); two tests can run in parallel against different `testRoot` directories without colliding. The framework can also serialize tests via a SemaphoreSlim if needed for diagnosing process-explosion issues.

### 4.4 Windows-Specific Concerns

- The system uses NTFS junctions for the `active/` directory. Junctions require the test runner to have permission to create them — typically yes for non-elevated users on developer machines and CI runners.
- Long paths: `{TestRoot}/{runId}/machines/SIM-XX/data/versions/{bundleId}/{version}/extracted/{nested deep}` can exceed Windows 260-char limit. The framework writes to `\\?\` prefixed paths when on Windows, and rejects topology configs whose generated paths would exceed 260 chars without the prefix (some tools won't traverse `\\?\` paths cleanly).

---

## 5. Network Model

### 5.1 Loopback Only

Everything binds to `127.0.0.1`. The master listens on a port; each relay listens on a port; agents don't listen (they only outbound-connect to master/relay). The framework assigns ports per test from a pool starting at 9000.

URLs in generated configs are always `http://127.0.0.1:{port}`. There's no DNS, no hostname resolution, no name-server config. This avoids the entire class of "works on my machine because of /etc/hosts" issues.

### 5.2 Port Allocation

```csharp
public sealed class TestPortAllocator
{
    private int _next = 9000;
    private readonly HashSet<int> _claimed = new();

    public int Allocate()
    {
        while (true)
        {
            var port = Interlocked.Increment(ref _next);
            if (!IsListening("127.0.0.1", port) && _claimed.Add(port))
                return port;
        }
    }
}
```

`IsListening` does a synchronous TCP probe. The allocator is per-test-process. Parallel test processes won't collide because they each consume different ports from their own ranges; a small lockfile in the test root reserves port ranges per process when running in CI.

For most tests, a single master + few-to-many agents needs only a handful of ports. Phase 10's larger-fleet test takes 30+ ports; well within bounds.

### 5.3 No Production-Path Changes

The system's production code is unmodified. The master's Kestrel listener happens to bind to `127.0.0.1:9000` instead of `0.0.0.0:8080` based on config. The agent's HTTP client happens to dial `http://127.0.0.1:9000` instead of `http://master.local:8080` based on config. No `if (Testing)` branches in production code.

### 5.4 SignalR

SignalR over loopback works without special handling. The agent's `HubConnection` connects to `http://127.0.0.1:{masterPort}/hub`. Reconnect, heartbeats, replay-on-reconnect — all exercised by production code. The framework can sever a SignalR connection by killing the master process or, when needed, by inserting test middleware (§9.2) that drops requests to the SignalR endpoint specifically.

---

## 6. The NAS Abstraction

### 6.1 Production Reality

The system designs the NAS as either:
- A directory on the master's local filesystem (master-co-located config) — accessed via direct File IO
- A remote SMB share (master-separate config) — accessed via UNC paths and SMB protocol

The master is the only NAS client in either config.

### 6.2 Test Substitution

For tests, NAS is **always** a directory on the test root. The master accesses it via direct File IO. We don't simulate SMB.

This is a deliberate choice. Adding a fake SMB server (or even an SMB-shaped HTTP server) to the test path would either:
- Replace production code paths with test-specific code (reduces fidelity), or
- Require running a real SMB server on the test machine (complex, platform-specific, admin-privileged on Windows).

Neither is worth it. The production code's split between "local FS" and "SMB" NAS is encapsulated behind `INasReader` / `INasWriter` interfaces (Phase 4 / Phase 5). Tests exercise the `LocalFsNasReader` implementation. The `SmbNasReader` implementation is tested separately via a deployment-time procedure (Phase 5 CAL validation, manual).

### 6.3 The CAL Property in Tests

Phase 5's central architectural claim — "the NAS sees exactly one SMB session, namely the master's" — is empirically verified in production by the CAL procedure (Phase 5 §8). In tests, the equivalent property is verified **structurally** through configuration inspection, without any runtime process introspection.

The property holds in tests by construction:
1. The framework writes per-process configuration files before launching any process.
2. By design, only the master's `appsettings.json` contains a `NasRoot` setting.
3. Agent and relay `agent.json` files have no NAS-related fields whatsoever — the production schema doesn't allow them, and the framework doesn't generate them.

A framework-level assertion runs at every cluster startup: it walks every generated config and verifies the master is the only one with a NAS path. If this assertion ever fails, the framework refuses to start the cluster (treats it as a bug in the topology generator). No runtime introspection of file handles or process activity is performed — the property is established at config-generation time and trusted thereafter.

In production with a real SMB NAS, the CAL session count is verified via the Phase 5 §8 procedure (`Get-SmbSession`, manual run). The test framework does not attempt to reproduce this in any automated way; it would require either elevated privileges or third-party tooling, both of which the framework explicitly avoids.

### 6.4 NAS Variants for Tests

Even though SMB itself is not simulated, the framework supports two test-time NAS configurations:

- **Master-co-located**: NAS is a directory directly accessible to the master. Master uses `LocalFsNasReader`. This is the default for most tests.
- **Master-separate**: NAS is a *different* directory under the test root that the master accesses via... a directly-accessible local path, but through a `LocalFsNasReader` configured as if it were remote. This exercises the same code, but with topology configured as `topology.master.colocatedWithNas: false`. In real production, this config would use SMB; in tests, it just uses a different mounted path. The point is to exercise the master's "I'm not the NAS host" code paths around startup, snapshot location, etc.

This split is enough to catch most config-driven bugs. The remaining production-only paths (SMB session setup, UNC path handling) are verified manually in staging.

---

## 7. Time Control

### 7.1 The Need

Phase 10's fleet sync window scheduler tests need to verify behavior across window boundaries (1 AM enable, 5 AM disable). Phase 11's GC scheduler likewise. Naive tests using real wall-clock waits ("sleep 4 hours") are unacceptable. We need a way to fast-forward time without breaking production code's clock-reading.

### 7.2 TimeProvider Injection

.NET 8's built-in `TimeProvider` abstraction is used throughout the production code wherever the system reads "now". Concrete instances:

- Production: `TimeProvider.System`
- Tests: `TimeProvider.System` for processes that don't need control; `FakeTimeProvider` (from `Microsoft.Extensions.TimeProvider.Testing`) for processes that need it.

This requires the system to be written with `TimeProvider` injected into every clock-reading service. This is a small, one-time discipline. The framework's existence makes the discipline mandatory.

### 7.3 Per-Process Time Control

Each process has its own `TimeProvider`. The framework communicates with each process via a test-only API endpoint:

```
POST /api/test/time
{
  "mode":  "system" | "fake",
  "now":   "2026-05-18T01:00:00Z",      // when mode=fake
  "offset": "PT0S"                       // optional: time-since-now offset for advance
}
```

The endpoint sets the process's clock state. Tests then advance it as needed:

```
POST /api/test/time/advance
{ "seconds": 3600 }
```

Each process maintains its own time independently. Tests that need synchronized time across processes (rare) call advance on each in sequence.

This endpoint is gated behind `Testing:Enabled` in config (off in production).

### 7.4 SignalR Clocks

SignalR's internal heartbeats and timeouts use real time regardless of `TimeProvider`. This is intentional — fake-time-ing SignalR heartbeats would mask connection issues that real production has to handle. Tests that need to verify "agent reconnects after X seconds of no heartbeat" use real wall-clock waits within a small budget (a few seconds).

### 7.5 Scheduler Polling

The fleet sync scheduler and GC scheduler poll every 60 seconds in production (Phase 10 §3.2; Phase 11 §8.2). Tests configure a shorter `pollIntervalSeconds` for these schedulers (e.g. 1 second) so that fake-time advances cross window/schedule boundaries within a single tick. This is via existing config, no new code paths.

---

## 8. Sparse Files for Chunked Tests

### 8.1 The Need

Phase 7's chunked huge-file engine needs a 0.5 TB file to exercise its chunk plan fully. Allocating 0.5 TB on a developer machine is unacceptable. Sparse files solve this: the filesystem records "file is 0.5 TB long" without allocating physical blocks until something is written.

### 8.2 The Framework Helper

```csharp
public static class SparseFile
{
    public static async Task CreateAsync(string path, long size, CancellationToken ct = default)
    {
        await using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
        SetSparse(fs.SafeFileHandle);
        fs.SetLength(size);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle h, uint c, IntPtr i, uint iSize,
        IntPtr o, uint oSize, out uint bytesReturned, IntPtr overlapped);

    private const uint FSCTL_SET_SPARSE = 0x000900C4;

    private static void SetSparse(SafeFileHandle h)
    {
        if (!DeviceIoControl(h, FSCTL_SET_SPARSE, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero))
            throw new IOException("FSCTL_SET_SPARSE failed", Marshal.GetLastWin32Error());
    }
}
```

A 500 GB sparse file takes ~256 KB on disk (just the file table entry and sparse hints).

### 8.3 Hash-Conformant Sparse Bundles

A sparse file reads back as all-zeros for any byte the OS hasn't explicitly written. So a sparse 64 MB chunk reads as 64 MB of zeros, whose SHA-256 is a deterministic constant. The framework's `BundleFactory` pre-computes:

- The SHA-256 of a 64 MB zero block (one constant)
- The SHA-256 of the last partial chunk's zero bytes (for any specific tail length)
- The Merkle root over those chunk hashes

A bundle of declared size N bytes can have its manifest filled in deterministically without ever reading the file's content. The agent's chunked engine, when reading the bytes back, will see all-zeros, hash to the same constant, and verify successfully.

```csharp
public sealed class SparseBundleFactory
{
    public static readonly string ZeroChunk64MbSha256 = "sha256:fa05[...]";  // pre-computed

    public async Task<BundleManifest> CreateSparseRawBundleAsync(
        string sourceDir, string bundleId, string version, long sizeBytes, int chunkSizeBytes,
        CancellationToken ct)
    {
        var fileName = "dataset.bin";
        var path = Path.Combine(sourceDir, fileName);
        await SparseFile.CreateAsync(path, sizeBytes, ct);
        // Compose manifest with zero-block chunk hashes
        var chunks = ComputeZeroChunks(sizeBytes, chunkSizeBytes);
        var groupHash = ComputeMerkleRoot(chunks);
        return new BundleManifest { /* ... */ };
    }
}
```

Tests for the chunked engine use bundles produced this way. The publish CLI accepts them normally — it doesn't inspect content. The agent's transfer engine reads sparse zeros via HTTP byte-range from master, hashes them, accepts them. End-to-end fidelity without consuming disk space.

### 8.4 Zip-Container Bundles

For zip-container bundles (most categories), the test fixtures use small real files (KB to MB range). No sparse machinery needed. The framework's `BundleFactory` knows how to build a temp directory of small files and run the publish CLI against it.

---

## 9. Cluster Topology Declaration

### 9.1 Topology as Data

Each test declares its topology either programmatically (preferred for typed access) or via JSON (for fixtures shared across many tests).

Programmatic:

```csharp
var topo = TestClusterTopologyBuilder.Empty()
    .WithMaster(port: 9000)
    .WithSegment("seg-A", relayAgentId: "REL-A", relayPort: 9100)
    .WithSegment("seg-B", relayAgentId: "REL-B", relayPort: 9101)
    .WithAgent("SIM-01", segment: "seg-A", logicalNodes: new[] { 42 })
    .WithAgent("SIM-02", segment: "seg-A", logicalNodes: new[] { 43 })
    .WithAgent("SIM-03", segment: "seg-B", logicalNodes: new[] { 44, 45 })
    .WithFakeApp(logicalNodeId: 42)
    .WithFakeApp(logicalNodeId: 43)
    .WithFakeApp(logicalNodeId: 44)
    .WithFakeApp(logicalNodeId: 45)
    .Build();

await using var cluster = await TestCluster.StartAsync(topo);
```

Equivalent JSON file (for sharing across tests):

```json
{
  "master": { "port": 9000 },
  "segments": [
    { "id": "seg-A", "relayAgentId": "REL-A", "relayPort": 9100 },
    { "id": "seg-B", "relayAgentId": "REL-B", "relayPort": 9101 }
  ],
  "agents": [
    { "id": "REL-A", "isRelay": true, "segmentId": "seg-A" },
    { "id": "REL-B", "isRelay": true, "segmentId": "seg-B" },
    { "id": "SIM-01", "segmentId": "seg-A", "logicalNodeIds": [42] },
    { "id": "SIM-02", "segmentId": "seg-A", "logicalNodeIds": [43] },
    { "id": "SIM-03", "segmentId": "seg-B", "logicalNodeIds": [44, 45] }
  ],
  "fakeApps": [
    { "logicalNodeId": 42 },
    { "logicalNodeId": 43 },
    { "logicalNodeId": 44 },
    { "logicalNodeId": 45 }
  ]
}
```

### 9.2 Pre-Built Topology Templates

The framework supplies named templates for common shapes used across many tests:

| Template | Composition | Suitable phases |
|---|---|---|
| `Minimal` | 1 master + 1 agent | 1, 2 |
| `MasterPlusAgents(n)` | 1 master + n agents, no relays, all in master's segment | 1, 2, 3, 4 |
| `OneSegmentWithRelay(n)` | 1 master + 1 relay + n agents in one segment | 5 |
| `TwoSegments(n,m)` | 1 master + 2 relays + n+m agents across two segments | 5, 6 |
| `FullCascade(segments, perSegment)` | 1 master + S relays + S×P agents | 5, 7, 10 |
| `MultiLogicalNode` | 1 master + 2 agents, each hosting 2 logical nodes | 6, 9 |
| `GroupReady` | 1 master + 4 agents in 1 group, with cooperative bundles | 9 |

Templates accept parameters for sizing and capability tags. They produce `TestClusterTopology` instances ready to start.

### 9.3 Topology Variants

A topology can be combined with one of two NAS configurations:

```csharp
var cluster = await TestCluster.StartAsync(topo, NasMode.MasterColocated);
// or
var cluster = await TestCluster.StartAsync(topo, NasMode.MasterSeparate);
```

Phase 5 and Phase 11 tests run both variants to cover the master-co-located and master-separate paths. Other phases use master-co-located by default.

---

## 10. Test-Only API Surface

To make the system observable without scraping logs or peering into databases, the framework adds a small set of test-only HTTP endpoints. All endpoints live under `/api/test/` and are gated by `Testing.Enabled: true` in config (default `false` in production). When the flag is off, requests to these endpoints return 404.

### 10.1 Endpoint Catalog

**Time control** (per §7.3):
- `POST /api/test/time` — set TimeProvider mode/now
- `POST /api/test/time/advance` — advance time by N seconds
- `GET /api/test/time` — read current time as the process sees it

**State dumps** (read-only introspection):
- `GET /api/test/state/master` — full in-memory master state: fleet, intents, bundle registry, transactions, fleet-sync mode, cache entries, session state
- `GET /api/test/state/cache` — master or relay cache coordinator's entry list with state, sizes, last-accessed times
- `GET /api/test/state/agent` — on the agent: bundle states, installed versions, chunk states, pending intents

**Forced operations** (for setting up scenarios):
- `POST /api/test/force-snapshot` — write master snapshot now (instead of waiting for periodic save)
- `POST /api/test/agent/replay-commands` — force agent to re-replay its persisted commands
- `POST /api/test/force-eviction` — bypass MinCacheAge and force LRU eviction now

**Failure injection** (controllable failures for resilience tests):
- `POST /api/test/inject/network-failure` — start dropping requests matching a filter (path, agent ID, etc.)
- `POST /api/test/inject/network-recovery` — stop dropping
- `POST /api/test/inject/cache-corruption` — overwrite a byte range in a cache file (for Phase 7 chunk-corruption tests)

**Process-level controls** (test runner only, via process signal not HTTP):
- SIGTERM (or Windows equivalent) → graceful shutdown
- SIGKILL (taskkill /f) → hard crash; for restart-recovery tests

### 10.2 No Production Behavior Changes

When `Testing.Enabled` is false, the test endpoints don't even exist (their routes aren't registered). The system has zero awareness of "test mode" at runtime — all hidden behind a single startup check.

When `Testing.Enabled` is true, every endpoint is best-effort and idempotent. The framework treats their results as observations, not contracts.

### 10.3 The `Testing.Enabled` Flag Mechanism

In `appsettings.json`:

```json
{
  "Testing": {
    "Enabled": true,
    "ClockMode": "fake",
    "InitialNow": "2026-05-18T00:00:00Z",
    "SchedulerPollSeconds": 1
  }
}
```

Production deployments never set this. CI/CD pipelines that build production artifacts disable the entire `Testing` namespace at compile time via `#if TESTING_ENABLED` regions guarding the endpoint registrations — making the test API code physically absent from production binaries. The framework's tests use a build configuration that includes those regions.

---

## 11. Test Framework Structure

### 11.1 Project Layout

```
SyncSystem.Tests.Integration/
  Framework/
    TestCluster.cs                       ← Top-level facade
    TestClusterTopology.cs
    TestClusterTopologyBuilder.cs
    Processes/
      ProcessLauncher.cs
      MasterProcess.cs
      AgentProcess.cs
      FakeAppProcess.cs
    Filesystem/
      TestFsLayout.cs
      SparseFile.cs
      JunctionInspector.cs
    Network/
      TestPortAllocator.cs
      HealthChecker.cs
    Clients/
      TestMasterClient.cs                ← Strongly-typed HTTP client for system API + test API
      TestAgentClient.cs                 ← For the agent's local API (Phase 6+ has app endpoints)
      SignalRObserver.cs                 ← Optional: passively watch SignalR traffic
    Probes/
      FleetProbe.cs                      ← Get-fleet-snapshot helper
      CacheProbe.cs                      ← Cache state introspection
      FsProbe.cs                         ← Filesystem assertions
      LogProbe.cs                        ← Tail logs, await patterns
    Bundles/
      BundleFactory.cs                   ← Builds source dirs of test data
      SparseBundleFactory.cs             ← Sparse-file raw bundles
      PublishCli.cs                      ← Wrapper around `syncpub`
    Assertions/
      EventualAssertions.cs              ← Eventually(cond, timeout, interval)
      FleetAssertions.cs
      FsAssertions.cs
  Fixtures/
    NasMasterColocatedFixture.cs
    NasMasterSeparateFixture.cs
  Phase01/
    PublishAndManifestTests.cs           ← Test files for Phase 1
    ...
  Phase02/
    ...
  ...
  Phase11/
    ...
  TopologyTemplates/
    Minimal.json
    OneSegmentWithRelay.json
    ...
```

Tests reference `Framework`. Per-phase folders hold the test fact files for each phase.

### 11.2 The `TestCluster` Facade

The top-level handle a test holds:

```csharp
public sealed class TestCluster : IAsyncDisposable
{
    public TestMasterClient Master { get; }
    public IReadOnlyList<TestAgentClient> Agents { get; }
    public IReadOnlyList<TestAgentClient> Relays { get; }
    public IReadOnlyList<FakeAppHandle> FakeApps { get; }
    public TestFsLayout Fs { get; }                  // path helpers
    public BundleFactory Bundles { get; }
    public PublishCli Publish { get; }

    public TestAgentClient Agent(string agentId);
    public FakeAppHandle FakeApp(int logicalNodeId);
    public Task<T> ApiAsync<T>(Func<TestMasterClient, Task<T>> call);
    public Task EventuallyAsync(Func<Task<bool>> condition, TimeSpan? timeout = null);
    public async ValueTask DisposeAsync();
}
```

Typical test method:

```csharp
[Fact]
public async Task Phase4_AgentReceivesBundleFromMasterCache()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(1).Build();
    await using var cluster = await TestCluster.StartAsync(topo);

    // Publish a small bundle
    var manifest = await cluster.Bundles.CreateZipAsync(
        bundleId: "TestBundle", version: "v1", contents: new Dictionary<string, byte[]>
        {
            ["config.json"] = Encoding.UTF8.GetBytes("{\"x\": 1}")
        });
    await cluster.Publish.RunAsync(manifest);

    // Deploy
    var intentId = await cluster.Master.DeployAsync("TestBundle", "v1", target: TargetAllAgents());

    // Verify
    await cluster.EventuallyAsync(async () =>
    {
        var fleet = await cluster.Master.GetFleetAsync();
        return fleet.Agents.All(a => a.GetBundleState("TestBundle")?.State == "Active");
    });

    // Filesystem assertion
    var agent = cluster.Agent("SIM-01");
    var activeFile = Path.Combine(agent.Fs.ActiveJunctionPath("TestBundle"), "config.json");
    Assert.True(File.Exists(activeFile));
    Assert.Equal("{\"x\": 1}", File.ReadAllText(activeFile));
}
```

### 11.3 Assertions

Two categories: *eventual* (state changes are async, polled) and *immediate* (filesystem state at a known-quiescent point).

```csharp
public static class EventualAssertions
{
    public static Task EventuallyAsync(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        string? message = null);

    public static Task EventuallyAssertAsync(
        Func<Task> assertion,         // throws on failure; success = the condition is met
        TimeSpan? timeout = null);
}
```

Defaults: 30 s timeout, 200 ms poll. On failure, the framework dumps the master's `GET /api/test/state/master` to artifacts so the test failure shows the full system state at the moment of failure.

Filesystem assertions:

```csharp
public static class FsAssertions
{
    public static void FileExists(string path);
    public static void FileDoesNotExist(string path);
    public static void DirectoryExists(string path);
    public static void DirectoryHasExactly(string path, params string[] expectedNames);
    public static void FileContentEquals(string path, byte[] expected);
    public static void FileContentEquals(string path, string expectedUtf8);
    public static void JunctionTargetEquals(string junctionPath, string expectedTarget);
    public static void FileIsSparseWithSize(string path, long expectedSize);
}
```

### 11.4 Process Health and Failure Detection

The framework continuously monitors all child processes. If any process exits unexpectedly during a test, the test fails with a diagnostic showing the process's stderr tail. This catches accidentally-broken builds before they look like test-logic failures.

A test that *expects* a process to die (Phase 9 rollback after master restart) explicitly opts in via `cluster.Agent("SIM-03").ExpectShutdownDuring(async () => { ... })`.

---

## 12. The Fake App

### 12.1 What It Is

The fake app is a small standalone process that mimics what the consuming simulation app would do, for testing purposes. It does not run any real simulation — it just talks to the sync system through the same APIs a real app would, and pretends to "use" files in its app-data directory.

It's needed from Phase 6 onward, because:
- Phase 6 needs `POST /api/safe-window` calls per logical node
- Phase 8 needs `POST /api/recordings` and `POST /api/sessions/.../finalize` calls
- Phase 9 needs cooperative-hot-swap signaling and possibly recording uploads
- Phase 10 doesn't need it directly (no group sessions during fleet sync window)
- Phase 11 doesn't need it directly

### 12.2 Fake App Process Per Logical Node

The framework launches one fake-app process per logical node declared in the topology. Each fake-app:

- Knows its `logicalNodeId` and master URL from its config
- Polls `GET /api/safe-window/pending?logicalNodeId={N}` periodically
- Posts `windowOpen: true` for declared bundles when scripted
- Issues recording uploads when scripted
- Reads files from its agent's `app-data/` directory to simulate "using" a bundle

Scripting happens via the fake-app's own test-only API:

```
POST /api/fakeapp/safe-window-policy
{
  "bundleId": "Scenario-Cfg",
  "policy":   "always-open"   // or "always-closed" or "scripted-sequence"
}

POST /api/fakeapp/finalize-session
{
  "sessionId":   "5b2f-...",
  "files":       [{"path": "...", "sizeKB": 1024}]
}

GET /api/fakeapp/state
```

The fake-app embeds a tiny HTTP server on a per-instance localhost port. Tests drive it via `FakeAppHandle.SetSafeWindowPolicyAsync(...)`.

### 12.3 Fake App Lifecycle

Fake-apps start with the rest of the cluster and die with it. Their working directory is alongside the agents' (`{TestRoot}/{runId}/machines/fake-app-LN-42/`). They are *not* in the master's site config — they're outside the sync system's awareness.

### 12.4 Why a Real Process and Not In-Test-Code

For the same reasons agents are real processes. The fake-app exercises the system as an outside HTTP client would. If we faked it as in-test-code SignalR/HTTP calls, we'd lose the natural concurrency model: agent reports state → master updates state → fake-app's separate polling loop observes the change → fake-app reacts. That sequence is what the production system needs to handle, and the fake-app reproduces it faithfully.

---

## 13. Failure Injection

### 13.1 What's Inject-able

- **Process crash**: `Process.Kill()` from the test runner. Used for testing restart-recovery on master, agent, relay.
- **Network drop**: test middleware on master/relay drops requests matching a filter. Used for testing reconnection, byte-range resume.
- **Network delay**: test middleware adds latency. Used for testing backoff behavior.
- **Cache corruption**: test endpoint flips bytes in a cache file. Used for Phase 7 chunk-failure tests.
- **NAS file removal**: test removes a file from the NAS while master/agents are running. Used for testing missing-version recovery.
- **Disk full**: harder to simulate; mostly skipped. A few tests mock it via test-only filesystem wrappers, but it's a small minority.

### 13.2 Middleware Architecture

The test middleware is a wedge in the master/relay's HTTP pipeline, registered conditionally on `Testing.Enabled`. It exposes per-test configurable rules:

```csharp
public sealed class NetworkFailureMiddleware
{
    private readonly ConcurrentDictionary<string, FailureRule> _rules = new();

    public async Task InvokeAsync(HttpContext ctx, RequestDelegate next)
    {
        foreach (var rule in _rules.Values)
        {
            if (rule.Matches(ctx.Request))
            {
                if (rule.Action == FailureAction.Drop) { ctx.Response.StatusCode = 503; return; }
                if (rule.Action == FailureAction.Delay) await Task.Delay(rule.DelayMs, ctx.RequestAborted);
            }
        }
        await next(ctx);
    }
}
```

Rules added/removed via `POST /api/test/inject/network-failure` and `network-recovery`.

### 13.3 Restart-Recovery Pattern

The framework provides a helper that's used repeatedly:

```csharp
public async Task RestartMasterAsync()
{
    await _master.StopAsync();      // SIGTERM, wait for graceful exit
    await _master.StartAsync();     // re-launches with same config; master loads snapshot
}

public async Task KillMasterAsync()
{
    _master.ForceKill();            // simulates crash
    await Task.Delay(100);
    await _master.StartAsync();
}
```

Tests use one or the other depending on whether they're verifying graceful-restart or crash-recovery behavior.

---

## 14. Verification Patterns

### 14.1 The Three Layers of Truth

For any assertion, the framework consults three sources in priority order:

1. **Master's view of state** via `/api/test/state/master` — the master is the system's authority. If master says agent X has bundle Y at version Z in state Active, that's true for purposes of the system.
2. **Agent's local filesystem** — what the agent actually has on disk.
3. **Agent's local SQLite state** via `/api/test/state/agent` — the agent's own record of what it has.

A consistent test asserts all three align. Inconsistencies are bugs in the system or the framework.

### 14.2 Typical Assertion Patterns

**Bundle reaches Active on agent**:
```csharp
await cluster.EventuallyAsync(async () =>
{
    var state = await cluster.Agent("SIM-01").GetBundleStateAsync("X");
    return state.State == "Active" && state.Version == "v1";
});

var versionDir = cluster.Fs.AgentVersionDir("SIM-01", "X", "v1");
Assert.True(Directory.Exists(versionDir));
var activeDir = cluster.Fs.AgentActiveJunction("SIM-01", "X");
JunctionTargetEquals(activeDir, versionDir);
```

**Master cache filled and serving**:
```csharp
var cache = await cluster.Master.GetCacheStateAsync();
var entry = cache.Entries.Single(e => e.BundleId == "X" && e.Version == "v1");
Assert.Equal("Cached", entry.State);
```

**Master-only-NAS-config invariant** (asserted at cluster startup, not after every test):
```csharp
// Framework-level startup check. Walks every generated config; verifies no
// agent or relay has any NAS-related setting. Throws InvalidTopologyException
// if any non-master process's config mentions a NAS path.
// Tests don't call this directly — TestCluster.StartAsync() runs it before
// launching any process.
TestClusterValidator.AssertOnlyMasterHasNasConfig(cluster.Topology);
```

**Eventual exhaustion**:
```csharp
// For tests that verify "nothing more should happen", we wait a quiet period
await cluster.QuietForAsync(TimeSpan.FromSeconds(2));
```

### 14.3 What to Assert Per Operation

Each phase test design enumerates assertions per scenario. The framework provides primitives; the per-phase docs orchestrate them.

---

## 15. Lifecycle and Repeatability

### 15.0 Aggressive Process Cleanup — Hard Prerequisite

Before every test setup and after every test teardown, the framework kills **every** running `dotnet` process on the machine. This is unconditional and non-negotiable.

The reason: zombie test processes from a prior crashed test (interrupted by a test runner signal, a debugger detach, a SIGKILL during diagnosis, or a CI step abort) hold ports, file handles, and SQLite locks. A subsequent test run encountering these zombies will fail in confusing ways — port collisions look like configuration bugs, SQLite locks look like data-corruption bugs, none of which point at the actual cause.

The framework treats the test machine as **dedicated to testing**: the only `dotnet` processes that should ever run on it are the ones the framework spawns. Killing all of them is safe by assumption.

```csharp
public static class StrayProcessKiller
{
    public static void KillAllDotnet()
    {
        var selfPid = Environment.ProcessId;

        foreach (var p in Process.GetProcessesByName("dotnet"))
        {
            if (p.Id == selfPid) continue;     // never kill ourselves
            try
            {
                if (!p.HasExited) p.Kill(entireProcessTree: true);
                p.WaitForExit(2_000);
            }
            catch (InvalidOperationException) { /* already exited; fine */ }
            catch (Win32Exception)             { /* access denied; rare on test machine */ }
        }

        // Also kill any test-launched executables that aren't named "dotnet"
        foreach (var name in new[] { "SyncMaster", "SyncAgent", "FakeApp" })
            foreach (var p in Process.GetProcessesByName(name))
            {
                if (p.Id == selfPid) continue;
                try { if (!p.HasExited) p.Kill(entireProcessTree: true); }
                catch { }
            }
    }
}
```

When this runs:

| Phase | Trigger |
|---|---|
| **Before setup** | First action of `TestCluster.StartAsync()` — before any directory creation, before any config generation, before any process launch |
| **After teardown** | Final action of `TestCluster.DisposeAsync()` — after graceful stop attempts, after the framework's own `Process.Kill` calls on tracked children |
| **On test-process startup** | xUnit `AssemblyFixture` runs `KillAllDotnet()` once when the test assembly loads, before any tests in that assembly run |
| **On test-process shutdown** | xUnit `AssemblyFixture` runs it again on assembly unload, even if tests crashed |

The kill is best-effort but exhaustive: every `dotnet` process, every `SyncMaster.exe`, every `SyncAgent.exe`, every `FakeApp.exe`. Failures to kill (e.g., access denied) are logged but don't stop the test from proceeding.

The test runner itself, when running under `dotnet test`, is hosted in `testhost.dll` (a separate executable from `dotnet.exe`), so the framework's `KillAllDotnet` does not match its own process by name. The explicit `Environment.ProcessId` exclusion is belt-and-suspenders against future changes to the runner host model.

### 15.1 The Setup Sequence

```
test setup:
  0. StrayProcessKiller.KillAllDotnet()    [unconditional; see §15.0]
  1. Allocate runId (Guid prefix)
  2. Create directory structure under {TestRoot}/{runId}/
  3. Allocate ports
  4. Generate per-process config files
  5. Run TestClusterValidator.AssertOnlyMasterHasNasConfig (CAL property; §6.3)
  6. Launch master process → wait for /api/test/health to return 200
  7. Launch relay processes → wait for each to be ready
  8. Launch agent processes → wait for each to register with master
  9. Launch fake-app processes → wait for ready
  10. (optional) Publish initial bundles via syncpub
  11. (optional) Configure initial fleet-sync mode, group memberships, etc.
```

Total setup time for a Minimal topology: ~1.5 seconds (the extra ~500 ms is the dotnet kill sweep). For a 30-process FullCascade topology: ~5–6 seconds.

### 15.2 The Teardown Sequence

```
test teardown (regardless of pass/fail):
  1. SendStopSignal to all child processes in reverse order (fake-apps, agents, relays, master)
  2. Wait up to 5 seconds for graceful exit
  3. ForceKill any that didn't exit
  4. If test failed:
     - Snapshot logs to artifacts dir
     - Snapshot master state JSON to artifacts dir
     - Copy data/ directories to artifacts (so failing-test forensics is possible)
  5. Delete {TestRoot}/{runId}/ (unless keepArtifacts flag)
  6. StrayProcessKiller.KillAllDotnet()    [unconditional; see §15.0; catches any forks the framework didn't track]
```

Total teardown: 1–3 seconds.

### 15.3 Parallel Test Execution

xUnit runs tests in parallel by default (one test class per thread). The framework supports this: each test allocates its own runId and port range, so no contention. Tests within the same class are still serialized (xUnit default).

For phases with very heavy fixtures (Phase 10 fleet-wide), some test classes can be marked `[CollectionDefinition("Heavy", DisableParallelization = true)]` to serialize them when running locally. CI runs them in any order.

### 15.4 Snapshot of Last Failing State

When a test fails, the framework writes a `failure-summary.json` to artifacts containing:

```json
{
  "testName":   "Phase4_AgentReceivesBundleFromMasterCache",
  "failedAt":   "2026-05-18T12:34:56Z",
  "topology":   { /* declared topology */ },
  "masterState": { /* full /api/test/state/master dump */ },
  "agents":     [ { /* per-agent state dumps */ } ],
  "processes":  [ { /* per-process: pid, exit code, log path */ } ],
  "fsSnapshot": { /* recursive listing of {TestRoot}/{runId}/ with sizes */ }
}
```

This makes triaging a CI failure tractable without re-running locally.

---

## 16. Logging

### 16.1 One Policy, Production and Tests

Logging is part of the production system, not a test-framework concern. The production system already needs rich on-disk logs for trouble analysis in deployed fleets — operators inspecting incidents must have detailed records of what each master, relay, and agent did. The test framework consumes exactly the same logs the production system already writes. There is no "test mode increases verbosity" toggle. If production logging isn't already detailed enough to diagnose a failure, the production logging needs to be enriched — not the test mode.

The benefit of this stance is invariant detection: any logging gap caught during test development is a real production logging gap that operators would have suffered in the field. The test framework is, among other things, a continuous quality check on production observability.

### 16.2 What Each Process Logs

Every long-running process (master, agent, relay, fake-app) writes to its own log file in its own machine directory:

```
{TestRoot}/{runId}/machines/{machineId}/logs/
  current.log           ← actively being written
  current.log.1         ← rotated; rotation happens on size or on process restart
  current.log.2
  ...
```

In production the layout is the same shape but the root is `C:\ProgramData\SyncMaster\logs\` or `C:\ProgramData\SyncAgent\logs\`.

Log format is structured JSON, one event per line, using Serilog's CompactJsonFormatter (or equivalent). Each line includes:

- ISO-8601 timestamp
- Level (`Verbose`, `Debug`, `Information`, `Warning`, `Error`, `Fatal`)
- Source component (e.g. `SyncMaster.Hub`, `SyncAgent.Transfer.ChunkedHugeFile`)
- Message template + structured properties (e.g. `BundleId`, `Version`, `AgentId`, `IntentId`)
- Optional exception with stack trace

The verbosity level is configured in each process's `appsettings.json` / `agent.json`. The default in both production and tests is `Information` at root with `Debug` for transfer-related and intent-related namespaces (which produce the bulk of useful diagnostic detail).

The test framework reads these log files when failures occur (§16.5) and exposes them via `GET /api/test/logs/tail` for live inspection during a test (§17.3).

### 16.3 Log Location Announced on Standard Output

Every process prints, as the very first line of its standard output, a line of the form:

```
LOG_FILE=C:\Test\xyz123\machines\master\logs\current.log
```

This single-line, machine-parseable announcement lets the AI agent (or any other consumer) know exactly where to look without inferring paths from config. The framework parses this line when launching each process and records the path in `TestCluster.Logs` for diagnostic lookup:

```csharp
public sealed class TestCluster
{
    // ...
    public IReadOnlyDictionary<string, string> Logs { get; }   // machineId → log path
}
```

In production, the same announcement appears in the Windows Service stdout (captured by the Service Control Manager's logging if configured, or visible when running the binary interactively for troubleshooting). Operators can also discover log paths from `appsettings.json`, but the stdout line is the canonical authoritative answer at runtime.

### 16.4 Pre-Test Log Cleanup

The test framework's setup sequence (§15.1) clears the log directory along with all other per-machine state. Specifically: after killing strays (§15.0) and before launching any process, the framework deletes any `{TestRoot}/{runId}/` from a previous run with the same runId. In practice `runId` is freshly generated per test, so log files of *previous* tests live under *different* `runId` directories and are not touched by this test's cleanup.

The framework provides a separate facility to clean up *all* old test artifacts on demand:

```csharp
TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
```

This is wired into the CI's pre-job step and into the optional developer-mode "tidy" command. The retention default is 24 hours: logs from the last day's test runs are kept for forensic inspection; older ones are removed. Failure-of-a-failing-test-from-yesterday remains diagnosable.

### 16.5 On Test Failure: Log Preservation

When a test fails, the teardown sequence (§15.2) preserves logs by copying them to a stable artifacts directory:

```
{TestRoot}/_artifacts/{testFullName}-{timestampUtc}/
  failure-summary.json
  diagnostic-bundle.json           ← captured at moment of failure via /api/test/diagnostic-bundle
  machines/
    master/
      current.log
      current.log.1
      ...
    SIM-01/
      current.log
      ...
```

The `_artifacts` directory is *outside* the per-test `{runId}` directory and is not deleted during normal cleanup — only by `TestArtifacts.ClearAllOlderThan` or explicit operator action. CI uploads this directory wholesale to its artifact store after the test job finishes.

For a passing test, logs are *not* preserved by default — the per-test `{runId}` directory is deleted entirely. A developer who wants to keep logs for a passing test (e.g. for performance investigation) sets `TestConfig.KeepArtifactsOnSuccess = true` or the env var `TEST_KEEP_ARTIFACTS=1`.

### 16.6 Standard Output of the Test Runner Itself

xUnit's default output captures whatever the test code writes via `ITestOutputHelper`. The framework's `TestCluster.StartAsync` writes a summary line per process it launches:

```
[setup] killed N stray dotnet processes
[setup] runId = a1b2c3d4
[setup] launched master (pid=12345) → http://127.0.0.1:9000
[setup]   log: C:\Test\a1b2c3d4\machines\master\logs\current.log
[setup] launched relay REL-A (pid=12346) → http://127.0.0.1:9100
[setup]   log: C:\Test\a1b2c3d4\machines\REL-A\logs\current.log
[setup] launched agent SIM-01 (pid=12347) → registered with master
[setup]   log: C:\Test\a1b2c3d4\machines\SIM-01\logs\current.log
[setup] cluster ready in 4.2s
```

On test failure, before throwing the assertion exception, the framework writes:

```
[failure] test=Phase4_AgentReceivesBundleFromMasterCache
[failure] diagnostic-bundle saved: C:\Test\_artifacts\Phase4_...\diagnostic-bundle.json
[failure] logs preserved in: C:\Test\_artifacts\Phase4_...\
[failure] master state at failure: { agents: 1, intents: [...] }
```

The AI agent inspecting the test failure has — in the test runner's stdout alone — every path it needs to drill in further.

---

## 17. CI/CD Integration

### 17.1 Ready From Phase 1 Onward — Locked Requirement

The integration test suite must be CI-ready from the end of every phase. That is: at the moment Phase N's tests pass on the developer machine, the same test suite must run unmodified in the CI/CD pipeline against the same Phase N production binaries.

Concretely, every per-phase test design document must:

1. Demonstrate the test suite running headlessly with no GUI, no manual steps, no interactive prompts (`dotnet test` end-to-end).
2. Show the test job definition for the CI pipeline. The framework supplies a reusable definition (Azure Pipelines, GitHub Actions, or whichever the team uses); each phase doc references and extends it as needed.
3. Define explicit pass/fail criteria — the test job's exit code, what artifacts get uploaded, what the success and failure summaries look like.
4. Document any phase-specific CI runner requirements (e.g. RAM headroom for Phase 5's larger topologies).

By the end of Phase 1, the CI pipeline runs Phase 1 tests on every commit. By the end of Phase 2, Phase 1 + Phase 2 tests both run. And so on. Earlier phases' tests are never broken by later phases' development — that's a regression to fix immediately.

### 17.2 What "Pass" Means in CI

`dotnet test SyncSystem.Tests.Integration.csproj --filter "Trait=Phase&Phase=N"` runs all tests for phase N. The CI pipeline runs `--filter "Phase<=N"` for the current target phase, exercising all phases up to and including the one being merged.

Test execution time budget: 30 minutes for the full suite across all 11 phases on a single 8-core CI runner. Individual phase suites are ~3 minutes each.

CI job exit code: 0 if all tests pass; non-zero if any test fails. xUnit's default behavior — no special wrapping needed.

### 17.3 Resource Headroom

CI runners typically have 4 GB RAM. A 30-process FullCascade topology runs close to that. To stay safe:
- Heavy tests are tagged `[Trait("Heavy", "true")]` and run on dedicated higher-RAM runners
- Default runners run only `[Trait("Heavy", "false")]` (or untagged) tests
- The full CI matrix runs everything on the higher-RAM runner nightly

### 17.4 Flakiness Policy

A test that fails intermittently is treated as a defect. The framework's design (no fixed sleeps; explicit eventual conditions with diagnostics) is meant to make flakes traceable. When a flake appears, the fix is one of:
- Increase a too-tight timeout (rare)
- Tighten an under-specified assertion that races (common)
- Fix a real product race condition that the test caught (sometimes)

The framework supplies a `[Trait("KnownFlaky", "true")]` tag for tests temporarily under investigation. CI fails the build if any test trips this tag — it must be removed (with the underlying issue resolved) before merge.

### 17.5 Artifacts

On test failure, CI uploads `{TestRoot}/_artifacts/` to its artifact store. This gives investigators the failure-summary.json, the diagnostic-bundle.json, all process logs, and the filesystem snapshot at failure time. Per §16.5, artifacts are organized per-failing-test in subdirectories named with the test's full name and a timestamp, making batch failures (multiple tests failing in the same run) easy to triage.

### 17.6 Pre-Job Cleanup

Every CI job starts with:

```yaml
- name: Kill stray dotnet processes
  run: pwsh -Command "Get-Process dotnet -ErrorAction SilentlyContinue | Stop-Process -Force"

- name: Clean old test artifacts
  run: pwsh -Command "Remove-Item -Recurse -Force C:\Test\_artifacts -ErrorAction SilentlyContinue"
```

The dotnet kill is belt-and-suspenders alongside the framework's own §15.0 sweep — CI runners are sometimes reused between jobs, and a hung process from a prior cancelled job could otherwise sabotage this one. After this, `dotnet test` runs normally.

---

## 18. Test API Additions — Summary

The test framework's primary consumer is an AI development agent that authors tests, runs them, diagnoses failures, and iterates — autonomously. The API surface is designed for that consumer specifically: every endpoint returns dense, structured JSON; every diagnostic question an agent might ask after a failed assertion has a single endpoint that answers it; nothing requires log scraping or file-system spelunking.

For convenience, the additions to the system's HTTP API that exist solely for tests:

| Method | Path | Gated By | Purpose |
|---|---|---|---|
| GET | `/api/test/health` | Always | Liveness probe |
| POST | `/api/test/time` | `Testing.Enabled` | Set TimeProvider mode/now |
| POST | `/api/test/time/advance` | `Testing.Enabled` | Advance time |
| GET | `/api/test/time` | `Testing.Enabled` | Read current time |
| GET | `/api/test/state/master` | `Testing.Enabled` | Full master state dump (fleet, intents, transactions, cache, sessions, fleet-sync mode) |
| GET | `/api/test/state/cache` | `Testing.Enabled` | Cache coordinator state (master or relay) |
| GET | `/api/test/state/agent` | `Testing.Enabled` | Per-agent local state (bundle states, installed versions, chunk states, pending intents) |
| GET | `/api/test/trace/intent/{intentId}` | `Testing.Enabled` | Full lifecycle trace of an intent: every state transition with timestamps, every SignalR command sent/acked, every error |
| GET | `/api/test/trace/transaction/{transactionId}` | `Testing.Enabled` | Same for a deployment transaction (Phase 9) |
| GET | `/api/test/logs/tail?count=N&level=Warning&since=ISO8601` | `Testing.Enabled` | Recent log entries with filtering |
| GET | `/api/test/diagnostic-bundle` | `Testing.Enabled` | Single endpoint returning everything an AI agent needs to diagnose a failure: master state, all known agent states, recent warnings/errors, in-flight intents with traces, cache states, time-since-last-event-per-component. Returns one JSON document, typically 10–100 KB. |
| POST | `/api/test/force-snapshot` | `Testing.Enabled` | Write master snapshot now |
| POST | `/api/test/agent/replay-commands` | `Testing.Enabled` | Force agent to re-replay |
| POST | `/api/test/force-eviction` | `Testing.Enabled` | Bypass MinCacheAge, force LRU eviction |
| POST | `/api/test/inject/network-failure` | `Testing.Enabled` | Add failure rule to middleware |
| POST | `/api/test/inject/network-recovery` | `Testing.Enabled` | Clear failure rule |
| POST | `/api/test/inject/cache-corruption` | `Testing.Enabled` | Corrupt bytes in a cache entry |

### 18.1 The `diagnostic-bundle` Endpoint

The single most-useful endpoint for an autonomous agent. Returns:

```json
{
  "capturedAt":     "2026-05-18T12:34:56Z",
  "masterState": { /* full /api/test/state/master payload */ },
  "agentStates": [ { "agentId": "SIM-01", /* full agent state */ }, ... ],
  "intents": [
    {
      "intentId":   "...",
      "kind":       "Deploy",
      "state":      "Executing",
      "ageSeconds": 12.4,
      "trace":      [ /* trace entries from /api/test/trace/intent/... */ ]
    }
  ],
  "transactions": [ /* same shape for any in-flight transactions */ ],
  "caches":       [ { "owner": "master", /* cache state */ }, ... ],
  "fleetSyncMode": { /* current mode if enabled */ },
  "recentWarnings": [ /* last 50 warning+error log entries from master and all agents */ ],
  "componentHealth": [
    { "component": "master",   "lastEventAgoSeconds": 0.1,  "errorCount": 0 },
    { "component": "SIM-01",   "lastEventAgoSeconds": 1.2,  "errorCount": 0 },
    { "component": "SIM-02",   "lastEventAgoSeconds": 45.0, "errorCount": 1 }
  ]
}
```

For an AI agent diagnosing a failure, one GET request answers most questions. The framework's failure-summary.json (§15.4) is built by calling this endpoint at the moment of test failure.

### 18.2 The `trace` Endpoints

Intent and transaction traces are recorded by the master in a ring buffer (last 1000 events per intent/transaction, eviction when terminal state reached + 10 minutes). Each trace entry:

```json
{
  "at":         "2026-05-18T12:34:56.123Z",
  "kind":       "StateTransition" | "CommandSent" | "CommandAcked" | "Error" | "ChildIntentCreated",
  "fromState":  "Preparing",
  "toState":    "ReadyToCommit",
  "agentId":    "SIM-01",
  "detail":     "all required agents reported Ready",
  "extra":      { /* kind-specific fields */ }
}
```

An AI agent debugging a stuck-in-Preparing transaction gets a precise narrative of every event that happened, in order, with timestamps.

### 18.3 Log Tails as a Last Resort

`GET /api/test/logs/tail` exposes recent log entries. The framework prefers structured endpoints (state dumps, traces) over log scraping, but logs are the fallback when something happens that wasn't captured in a structured trace. Filtering by level and time avoids returning multi-megabyte log dumps.

In addition, the fake-app has its own per-instance API (§12.2) for scripting its behavior.

None of these surface in production. The endpoints are physically absent from production binaries via `#if TESTING_ENABLED` compilation directives.

---

## 19. Required Production-Code Changes

The framework asks for a small set of production-code adjustments. Each is justified independently of tests but the test framework makes them mandatory:

1. **`TimeProvider` injection everywhere**. Every service that reads current time takes a `TimeProvider` via DI. The default for production is `TimeProvider.System`. This is good practice regardless; the framework makes it required.
2. **`INasReader` / `INasWriter` interfaces**. The Phase 4 / Phase 5 abstraction over NAS access. The framework's `LocalFsNasReader` is the same one used in production master-co-located config.
3. **Test API endpoints gated by `Testing.Enabled`**, registered conditionally at startup. Behind a compile-time symbol so they're physically absent from production binaries.
4. **Configurable scheduler poll intervals** for fleet-sync and GC schedulers. Default 60s in production; tests use 1s.
5. **`appsettings.json` accepts absolute paths everywhere** — `DataRoot`, `NasRoot`, `LogsRoot`, etc. Already required by the system designs; the framework just exercises it.
6. **Structured JSON logging to per-process log files** with rotation (Serilog or equivalent). Already implied by the production designs' troubleshooting needs; the framework makes it explicit. Same configuration for production and tests — verbosity at `Information` root with `Debug` for transfer/intent namespaces.
7. **`LOG_FILE={path}` announced on stdout** as the first line of every process's standard output. Same in production and tests; lets operators and the test framework alike discover log paths without parsing config.

These are minor and align with the production design's stated principles.

---

## 20. Per-Phase Progression Overview

Each phase test design document covers the features added in that phase. Topologies grow over the phases roughly as follows. Detail per phase comes in the per-phase test design docs.

**Phase 1** — Publish gate, NAS layout. Topology: master only (no agents needed). Tests verify `syncpub` outputs match expected files in NAS, manifest schema is correct, atomic operations behave atomically.

**Phase 2** — Master skeleton + agent state machine + stub transfer. Topology: master + 1–2 agents (Minimal, MasterPlusAgents). Tests deploy via REST, verify state machine transitions, verify stub HTTP transfer delivers files. Multiple agents pulling same bundle exercises basic concurrency.

**Phase 3** — Site config + identity + groups. Topology: master + several agents with logical nodes mapped per site config. Tests verify site-config reload pushes slices, identity resolution works (logical → agent), group membership creates intents.

**Phase 4** — Real DirectHttp engine + master pull cache + extract. Topology: same as Phase 3, but now using real transfer. Tests verify cache fill coalescing (10 agents → 1 NAS read), byte-range resume across network failure, zip extract and hash verification.

**Phase 5** — Cascade via relays. Topology: master + 2–3 relays + agents across segments (OneSegmentWithRelay, TwoSegments, FullCascade). Tests verify cascade fill (NAS → master → relay → agent), CAL property (only master accesses NAS), relay failover (relay offline → agents fall back to master), cache GC on relays.

**Phase 6** — Safe-window. Topology: MultiLogicalNode (multi-LN per agent) with fake-apps. Tests verify AND-fan-in for safe-window across logical nodes per agent.

**Phase 7** — Chunked huge-file. Topology: TwoSegments. Tests use sparse files (e.g. 100 GB declared) to exercise chunk plan, parallel chunk download, per-chunk verification, resume from last verified chunk, master cache corruption recovery.

**Phase 8** — Recordings. Topology: TwoSegments with fake-apps. Tests verify recordings flow node → master → NAS, finalize with/without partial, replay, GC of extracted recordings.

**Phase 9** — Two-phase commit. Topology: GroupReady with fake-apps. Tests verify prepare-then-commit semantics, rollback on failure (RollbackAll policy), operator-intervention on failure, session-readiness gate.

**Phase 10** — Fleet sync window. Topology: FullCascade. Tests use TimeProvider control to cross window boundaries, verify auto-deploy at enable, throttled per-segment dispatch, mutual exclusion with groups.

**Phase 11** — Garbage collection. Topology: FullCascade with multiple bundle versions. Tests verify dry-run preview correctness, run-mode atomic execution, all three scopes (node-local, master cache, NAS), scheduled-trigger correctness.

The per-phase test design documents follow this document's conventions: open questions, code sketches, acceptance test tables.

---

## 21. Locked Decisions

The following decisions are locked. They drive the per-phase test design documents.

**Process launch**: plain `dotnet {published-dll}`. No self-contained executables. Build pipeline publishes the production projects to a known output path; tests launch from there.

**Aggressive stray-process cleanup** (§15.0): the framework unconditionally kills every `dotnet` process on the test machine before setup and after teardown. The test machine is treated as dedicated to testing — no other `dotnet` workloads are assumed to be running, and killing all is safe.

**Test framework**: xUnit. Each test class runs in parallel by default; within-class tests serialise. Heavy tests marked with `[Trait("Heavy", "true")]`.

**Cluster lifecycle default**: per-test. The cluster is created fresh for each `[Fact]` and disposed at the end. The `IClassFixture` pattern is used only for explicitly-marked slow tests; not the default.

**Sparse file cap**: tests declare bundles up to 100 GB. Phase 7's production support extends to 0.5 TB by extrapolation; the framework supports any size but CI tests stop at 100 GB to keep wall-clock time short.

**Test API surface**: optimised for autonomous AI agent observability. The `/api/test/diagnostic-bundle` endpoint is the canonical "tell me everything" diagnostic. Intent and transaction traces (§18.2) provide per-operation narratives. Log tails (§18.3) are the fallback. All test endpoints gated behind `Testing.Enabled` and compiled out of production binaries.

**CAL property verification** (§6.3): config-inspection only. The framework asserts at cluster startup that no non-master process's config contains a NAS path. No runtime process introspection, no admin tools, no third-party libraries. The production CAL session count is verified manually via the Phase 5 §8 procedure, not automated.

**Platform**: Windows only. The framework uses Windows-specific primitives directly (NTFS junctions, `FSCTL_SET_SPARSE`) without cross-platform branches. Linux/macOS are explicitly out of scope for both production and tests.

**Topology declaration**: programmatic builder is canonical; JSON is its serialised form. Both are supported and equivalent. Pre-built templates (`Minimal`, `OneSegmentWithRelay(n)`, etc.) are builder-API helpers that produce the same `TestClusterTopology` instances.

**Test runner**: `dotnet test SyncSystem.Tests.Integration.csproj`. CI invokes this directly. No custom test driver, no shell scripts wrapping the runner.

**Logging policy** (§16): one logging configuration, shared by production and tests. No test-mode verbosity toggle — the production system already emits the detailed logs needed for both fleet trouble analysis and test diagnosis. Each process writes structured JSON logs to its own per-machine `logs/current.log` (with rotation), and announces the log path on its first stdout line as `LOG_FILE={path}`. Test setup cleans the test's own log directory; failure preserves logs to `{TestRoot}/_artifacts/{testName}-{timestamp}/` for AI-agent inspection.

**CI/CD readiness from Phase 1 onward** (§17.1): the integration test suite must be usable as automated CI tests at the end of every phase, not just at the end of the project. Every per-phase test design document specifies the CI job that runs that phase's tests (and all prior phases) and the pass/fail criteria. Earlier phases' tests must not regress as later phases are developed.

Per-phase test design documents follow as separate deliverables, one per phase, each covering the features added in that phase, the topology used, the assertions, and any phase-specific framework extensions.
