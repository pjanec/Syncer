# BATCH-08 Instructions
## Phase 5 — Core Cascade (SYN-P5-001 through SYN-P5-004 + SYN-P5-008 partial)

**Batch:** BATCH-08  
**Tasks:** SYN-P5-001, SYN-P5-002, SYN-P5-003, SYN-P5-004, SYN-P5-008 (partial)  
**Baseline:** 280 tests, 279 deterministically passing (1 pre-existing flaky Phase 1 test)  
**Design:** `doc/phase5_design.md`  
**Test Design:** `doc/phase5_test_design.md`  
**Task Details:** `doc/TASK-DETAIL.md` §SYN-P5-001 through SYN-P5-008  

---

## Overview

Phase 5 introduces the cascade architecture: segment relays that sit between the master's NAS-backed cache and the agents in each segment. After this batch, the complete data flow is operational:

```
NAS → master cache (NasBundleSource) → relay cache (MasterBundleSource) → agent
```

The CAL invariant generalizes: a fleet deploy of N agents across S segments produces exactly 1 NAS read, S master→relay fills, and N relay→agent serves. Each relay's cache is structurally identical to the master's but with a different upstream source.

**BATCH-09 will cover**: SYN-P5-005 (CacheWarm), SYN-P5-006 (relay GC), SYN-P5-007 (CAL validation), SYN-P5-008 (remaining framework: RelayCacheFixtures, CalValidation helper, TestMasterClient extensions), SYN-P5-009 (full integration test suite), SYN-P5-010 (relay status aggregator).

---

## Implementation Order

Implement in this order; build and smoke-test after each step:

1. **SYN-P5-002** — `IBundleSource` abstraction + `NasBundleSource` + `CacheCoordinator` refactor  
2. **SYN-P5-001** — `RelayDataPlaneHost` + relay `agent.json` config additions + site-config validation  
3. **SYN-P5-003** — Presence-aware slice computation + 2-second coalesce + `Stage` command schema change  
4. **SYN-P5-004** — Cascade fill path wiring + `MasterBundleSource`  
5. **SYN-P5-008 (partial)** — Test framework extensions for relay topology + basic integration tests  

---

## Task 1: SYN-P5-002 — IBundleSource Abstraction and Relay Pull Cache

See `doc/TASK-DETAIL.md §SYN-P5-002` for full deliverables and success conditions.  
See `doc/phase5_design.md §3.2` for `IBundleSource` interface definition and the cascade fill invariants.

### Key deliverables

**`IBundleSource` interface** (`src/SyncSystem.Master/`):
```csharp
public interface IBundleSource
{
    string ManifestUrl(string bundleId, string version);
    Task CopyManifestAsync(string bundleId, string version, string dstPath, CancellationToken ct);
    Task CopyArchiveAsync(string bundleId, string version, string archiveName, string dstPath,
                          IProgress<long>? progress, CancellationToken ct);
    Task CopyRawAsync(string bundleId, string version, string fileName, string dstPath,
                      IProgress<long>? progress, CancellationToken ct);
}
```

**`NasBundleSource : IBundleSource`**: adapter wrapping the existing `INasReader`/NAS file copy. Behavior unchanged. DI registration updated on master.

**`CacheCoordinator` refactor**: accept `IBundleSource` in constructor instead of hardcoded NAS reader. All fill paths call `IBundleSource.Copy*Async`.

**Sidecar file rename**: Phase 4 wrote `.nas-reads.json`. Phase 5 generalizes to `.upstream-reads.json` with fields:
- `upstreamKind`: `"Nas"` (written by `NasBundleSource`) or `"Master"` (written by `MasterBundleSource`)
- `upstreamReadCount`: same semantics as Phase 4

On read: accept both `.upstream-reads.json` and `.nas-reads.json` as synonyms (backwards compatibility). New files always written as `.upstream-reads.json`.

**API DTO change** (`CacheEntryDump` / `CacheStateDump`):  
- Remove `NasReadCount: int`  
- Add `UpstreamReadCount: int` and `UpstreamKind: string`  
- Update `TransferAssertions.AssertNasReadCountAsync` to read `UpstreamReadCount` (method signature stays the same — Phase 4 tests don't change)  
- Update Phase 4 integration tests' `CacheEntryDump` record in test project if needed  

**Relay cache root**: `{DataRoot}/relay-cache/`. Separate from `versions/`.  

**`Cache.UpstreamReadDelayMs` config knob** on relay (mirrors master's `NasReadDelayMs`): delays upstream fill for coalescing tests.

**Relay startup scan**: on `CacheCoordinator.InitializeAsync()`:
- For every `bundles/{bundleId}/{version}/` directory → mark `Cached`
- Delete any `_fill/{bundleId}/{version}/` (crash leftovers)
- Delete `_trash/*` older than `TrashRetentionHours` (default 24h)

**Unit tests to write** (in existing test projects or a new `SyncSystem.Agent.Tests`/`SyncSystem.Master.Tests`):
- `CacheCoordinator_NasBundleSource_WritesUpstreamKindNas`
- `CacheCoordinator_MasterBundleSource_WritesUpstreamKindMaster` (can be a stub; `MasterBundleSource` can be a fake at this stage)
- `RelayCacheCoordinator_StartupScan_MarksCachedEntries`

---

## Task 2: SYN-P5-001 — Relay Data-Plane HTTP Listener

See `doc/TASK-DETAIL.md §SYN-P5-001` for full deliverables and success conditions.  
See `doc/phase5_design.md §4.1, §4.2, §4.3` for process shape, lifecycle pseudocode, and binding config.

### Key deliverables

**`RelayDataPlaneHost : BackgroundService`** in `src/SyncSystem.Agent/`:
- Always registered in DI (unconditionally)
- `ReconcileAsync` checks `slice.IsRelay` — only starts Kestrel when true
- `slice.IsRelay` is read from the agent's current slice (`AgentSlice.IsRelay` field)
- Lifecycle per `phase5_design.md §4.2` pseudocode: start on isRelay=true, stop on isRelay=false, restart when `dataPlaneUrl` changes while running
- Binds to `0.0.0.0:{port}` where port is derived from `dataPlaneUrl`
- `Relay.BindAddress` config overrides the bind address (default `"0.0.0.0"`)
- `Relay.MaxConcurrentFills` config (default 2)

**Endpoints served on relay Kestrel**:
1. `GET /content/bundles/{bundleId}/{version}/{*path}` — calls `_relayCacheCoordinator.EnsureCachedAsync(bundleId, version)` then serves file; returns `404` if `NotCached` after a reasonable probe; returns `202` with `Retry-After: 1` header if `Filling`; serves bytes (with byte-range support) when `Cached`
2. `GET /api/cache/status` — returns `CacheStateDump` (same shape as master's; entries have `upstreamKind: "Master"`)
3. When `Testing.Enabled == true`: `/api/test/*` endpoints (failure injection, shutdown, etc.) same as master's compile-gated test endpoints

**`AgentSlice` additions**:
- `bool IsRelay` — set when the agent's slice designates this agent as a relay
- `string? DataPlaneUrl` — the relay's data-plane URL from slice
- `DataSource DataSource` — see SYN-P5-003

**Agent `agent.json` schema additions**:
```json
{
  "IsRelay": false,
  "DataPlaneUrl": null,
  "Paths": {
    "RelayCacheRoot": null
  },
  "Cache": {
    "MaxCacheGB": 200,
    "WatermarkPercent": 90,
    "MinCacheAgeMinutes": 5,
    "TrashRetentionHours": 24.0,
    "GcEnabled": true,
    "UpstreamReadDelayMs": 0
  },
  "Relay": {
    "BindAddress": "0.0.0.0",
    "MaxConcurrentFills": 2
  }
}
```

**Site-config validation additions** (per `phase5_design.md §2.1`):
- Every `segments[].relayAgentId` references an agent with `isRelay: true` OR `isMaster: true`
- Every agent with `isRelay: true` has a non-empty `dataPlaneUrl` parseable as absolute HTTP URL
- Each segment has exactly one relay (or none — which means master serves it)
- An agent cannot be both `isRelay` and `isMaster`
- HTTP 400 with descriptive message on any violation

**Unit tests**:
- `SiteConfig_RelayWithoutDataPlaneUrl_Returns400`
- `SiteConfig_AgentBothIsRelayAndIsMaster_Returns400`

---

## Task 3: SYN-P5-003 — Presence-Aware Slice Computation

See `doc/TASK-DETAIL.md §SYN-P5-003` for full deliverables and success conditions.  
See `doc/phase5_design.md §2.2, §2.3, §2.4, §2.5` for `ComputeDataSource` pseudocode, new ConfigUpdate triggers, and bootstrap order.

### Key deliverables

**`DataSource` sealed record** (in Contracts or Master/Models):
```csharp
public sealed record DataSource(
    string Kind,           // "Relay" | "Master"
    string Url,
    string? RelayAgentId); // non-null when Kind="Relay"
```

**`AgentSlice` gains `DataSource DataSource`** field (replaces the static Phase 3 `dataSource.url` string in the JSON).

**`ComputeDataSource(AgentDescriptor agent)` on `ConfigPushService` (or `SliceComputer`)**:  
Exactly five cases per `phase5_design.md §2.2`:
1. `agent.isMaster` → `("Master", master.dataPlaneUrl)`
2. `agent.isRelay` → `("Master", master.dataPlaneUrl)` (relays always pull from master)
3. `segment.relayAgentId == master.agentId` → `("Master", master.dataPlaneUrl)` (master serves its own segment)
4. `fleet.GetPresence(relay.agentId) == "Online"` → `("Relay", relay.dataPlaneUrl, relay.agentId)`
5. relay `Unreachable` → `("Master", master.dataPlaneUrl)`

**Presence-change event wiring**:
- `FleetState.UpdatePresence(agentId, state)` raises `IPresenceChanged` event  
- `ConfigPushService` subscribes; on presence change for a relay, recomputes slices for all non-relay agents in that segment; enqueues ConfigUpdate to online agents
- 2-second coalesce window: per-segment `CancellationTokenSource` reset on each presence event within the window; slice push deferred until window expires

**Stage command schema change** (breaking but backwards-compatible in test terms):
- `Command.SourceUrl` field **removed** from the `Command` record and SignalR contract
- Agent's `StateMachineRunner.HandleStageAsync`: reads `_slice.Current.DataSource.Url` at the start of each transfer attempt to get the base URL; constructs `manifestUrl` and `archiveUrl` from this base URL
- Phase 4 topology: agents in master's own segment → `DataSource.Url = master.dataPlaneUrl` (same as before; Phase 4 tests continue to pass)
- On empty/invalid `DataSource.Url` in slice: `AckResult.Failed` with "no valid dataSource in slice"

**Unit tests**:
- `ComputeDataSource_RelayOnline_ReturnsRelayKind`
- `ComputeDataSource_RelayUnreachable_ReturnsMasterKind`
- `ComputeDataSource_MasterSegment_AlwaysMasterKind`

---

## Task 4: SYN-P5-004 — Cascade Fill Path

See `doc/TASK-DETAIL.md §SYN-P5-004` for full deliverables and success conditions.  
See `doc/phase5_design.md §3.1, §3.3, §3.4, §9.1` for cascade walkthrough, coalescing at each layer, and `Stage` command removal of `SourceUrl`.

### Key deliverables

**`MasterBundleSource : IBundleSource`** in `src/SyncSystem.Agent/` (or a shared library):
- Uses `HttpClient` to pull from master's data-plane URL
- `CopyArchiveAsync`: HTTP GET with byte-range resume on `IOException` (same pattern as `DirectHttpEngine`)
- `CopyManifestAsync`: simple GET, no byte-range needed (manifests are small)
- `CopyRawAsync`: same as `CopyArchiveAsync`
- Master's data-plane URL comes from the relay's own slice: `_slice.Current.DataSource.Url` (which `ComputeDataSource` always sets to master URL for relays)

**Relay's `CacheCoordinator`** configured with `MasterBundleSource`; relay's cache root is `relay-cache/` per Task 1.

**Relay startup enforcement**: if `Paths.NasRoot` is present and non-null in relay config, throw `InvalidOperationException` at startup with message "Relay agents must not have NasRoot configured". This enforces the CAL invariant architecturally.

**Data-plane endpoint serve logic**: relay's `GET /content/bundles/{id}/{v}/{*path}` calls `_relayCacheCoordinator.EnsureCachedAsync(bundleId, version)`. When fill is in progress (`Filling`): return `202 Accepted` with `Retry-After: 1` so the agent's `HttpClient` knows to retry. After `Cached`: serve the file with byte-range support.

**Unit tests**:
- `MasterBundleSource_CopiesArchive_SuccessfulFill`
- `Relay_NasRootPresent_ThrowsOnStartup`
- `Agent_StageCommand_ReadsDataSourceFromSlice`

---

## Task 5: SYN-P5-008 (partial) — Test Framework Phase 5 Basics

See `doc/TASK-DETAIL.md §SYN-P5-008` for the full list; implement only what is needed for this batch's integration tests.  
See `doc/phase5_test_design.md §3.1–§3.3, §4.1–§4.4, §4.6, §4.7` for specifics.

### Required for this batch

**`TestClusterTopologyBuilder` extensions**:
- `TestClusterTopology.WithSegment(segmentId, relayAgentId?)` — declares a segment
- `TestClusterTopology.WithRelay(agentId, segmentId, port?)` — for relays: `testApiPort == port` (relay hosts test endpoints on its production Kestrel); relay `agent.json` has no `Paths.NasRoot`; has `IsRelay: true`, `DataPlaneUrl`, `Paths.RelayCacheRoot`
- `TestClusterTopologyBuilder.OneSegmentWithRelay(int agentCount)` — 1 master (master-segment) + 1 relay REL-A (seg-A) + N agents (seg-A with IDs SIM-A1, SIM-A2 ...)
- `TestClusterTopologyBuilder.TwoSegments(int agentsA, int agentsB)` — 1 master + REL-A (seg-A, agentsA agents) + REL-B (seg-B, agentsB agents)
- `TestClusterTopologyBuilder.FullCascade(int segmentCount, int agentsPerSegment)` — 1 master + S relays + S×P agents
- `WithRelayConfig(string agentId, Action<RelayTestConfig> configure)` fluent builder; `RelayTestConfig.Cache.UpstreamReadDelayMs` wires into relay's `agent.json` as `Cache__UpstreamReadDelayMs` env var

**`AgentProcess` additions**:
- `bool IsRelay` — from topology
- `string DataPlaneBaseUrl` — `$"http://127.0.0.1:{Port}"` for relays
- `int TestApiPort` — same as `Port` for relays; separate for non-relays

**`TestCluster` additions**:
- `IReadOnlyList<AgentProcess> Relays` — agents where `IsRelay == true`
- `IReadOnlyList<AgentProcess> WorkAgents` — agents where `IsRelay == false`
- `AgentProcess Relay(string agentId)` — throws if not found or not relay
- `AgentClient(id)` for relay agents: uses `DataPlaneBaseUrl` as base URL (relay's Kestrel hosts test API)

**Relay `agent.json` generation** (in `AgentProcess.Create` or equivalent):
- `IsRelay: true`
- `DataPlaneUrl: "http://127.0.0.1:{port}"`
- `Paths.RelayCacheRoot`: set to `{RunRoot}/machines/{agentId}/relay-cache`
- No `Paths.NasRoot` key (or explicitly null)
- `Cache.UpstreamReadDelayMs`: from `RelayTestConfig`
- Site config entry for relay: `{ "agentId": "REL-A", "segmentId": "seg-A", "isRelay": true, "dataPlaneUrl": "...", "logicalNodeIds": [] }`
- Segments array in site config: `[ { "id": "master-segment", "relayAgentId": null }, { "id": "seg-A", "relayAgentId": "REL-A" } ]`

**`CacheEntry` DTO update** (in `test/.../Framework/CacheStateDump.cs`):
- Replace `int NasReadCount` with `string UpstreamKind` and `int UpstreamReadCount`
- Update `TransferAssertions.AssertNasReadCountAsync` to assert `entry.UpstreamReadCount` (method signature unchanged; Phase 4 tests continue to call it the same way)

**`TestAgentClient.GetCacheStateAsync()`**: already calls `/api/cache/status`; works on relay agents automatically since relay hosts this endpoint on its data-plane Kestrel (same as `TestApiBaseUrl`).

**`TestAgentClient.GetSliceAsync()`**: return type extended with `DataSource` field (`Kind`, `Url`, `RelayAgentId?`).

**`Phase5CollectionDef.cs`**: `[CollectionDefinition("Phase5")]` + `Phase5Startup` fixture (same pattern as Phase4).

### Basic Phase 5 Integration Tests

File: `test/SyncSystem.Tests.Integration/Phase5/Phase5IntegrationTests.cs`  
All tests: `[Collection("Phase5")]`, `[Trait("Phase", "5")]`

Implement these **5 tests** in this batch (remaining tests deferred to BATCH-09):

**5.01 — `Cascade_SingleAgent_RelayServes_NasReadOnce`**  
Topology: `OneSegmentWithRelay(1)`.  
Deploy bundle to SIM-A1. Wait for `Active`. Assert:
- `master.UpstreamReadCount == 1`, `UpstreamKind == "Nas"`
- `REL-A.UpstreamReadCount == 1`, `UpstreamKind == "Master"`, `State == "Cached"`
- SIM-A1 reaches `Active`

**5.02 — `Cascade_TwoAgentsSameSegment_BothActive_UpstreamReadOnce`**  
Topology: `OneSegmentWithRelay(2)`.  
Deploy fleet. Wait for both `Active`. Assert relay and master `UpstreamReadCount == 1`.

**5.03 — `Cascade_TenAgentsSameSegment_RelaySideCoalescing`**  
Topology: `OneSegmentWithRelay(10)` with `WithRelayConfig("REL-A", c => c.Cache.UpstreamReadDelayMs = 500)`.  
Deploy fleet. Wait all 10 `Active`. Assert relay `UpstreamReadCount == 1`, master `UpstreamReadCount == 1`.

**5.04 — `Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment`**  
Topology: `TwoSegments(3, 3)` with `NasReadDelayMs=500` on master + `UpstreamReadDelayMs=200` on both relays.  
Deploy fleet. Wait all 6 `Active`. Assert master `UpstreamReadCount == 1`; `REL-A.UpstreamReadCount == 1`; `REL-B.UpstreamReadCount == 1`. Both relay entries `UpstreamKind == "Master"`.

**5.05 — `Slice_AgentInNonMasterSegment_InitialSliceHasRelayKind`**  
Topology: `OneSegmentWithRelay(1)`.  
After cluster starts, call `cluster.AgentClient("SIM-A1").GetSliceAsync()`. Assert `DataSource.Kind == "Relay"`, `DataSource.Url` contains the relay's port, `DataSource.RelayAgentId == "REL-A"`.

---

## Critical Constraints and Notes

### Backwards Compatibility
- Phase 4 `TestClusterTopologyBuilder.Minimal()` continues to work. Master's own segment has `relayAgentId == null` (or master acts as relay). Agents in the master segment get `DataSource.Kind == "Master"`. Phase 4 tests continue to pass unchanged.
- The `SourceUrl` removal from `Command` is a breaking change in the SignalR contract. Ensure both old agents (in tests running against the same master) handle missing `SourceUrl` gracefully — but since tests use the same compiled binary, this is fine.
- `TransferAssertions.AssertNasReadCountAsync` method signature stays the same; internal implementation switches to `UpstreamReadCount`.

### Sidecar file compatibility
Master's existing Phase 4 cache directories on disk may have `.nas-reads.json`. The `CacheCoordinator` startup scan must read both `.upstream-reads.json` and `.nas-reads.json` (falling back to the latter if the former is absent).

### Relay Has No NasRoot
Relay's generated `agent.json` must have no `Paths.NasRoot` key (or explicitly `null`). The startup enforcement in `SYN-P5-004` will fail the relay if this is present.

### Test Cluster Process Count
`OneSegmentWithRelay(n)`: 1 master + 1 relay + n agents = n+2 processes.  
`TwoSegments(a, b)`: 1 master + 2 relays + a+b agents = a+b+3 processes.  
Keep `Phase5` collection serial to prevent port conflicts (same pattern as Phase4 collection).

### Port Allocation
Relay's data-plane Kestrel port is the same port the relay uses for everything (test API included). Allocate ports uniquely per process in `TestFsLayout`/`PortAllocator` (existing pattern from Phase 2). Ensure relay ports don't conflict with master or agent ports.

### Relay Startup Sequencing
The test cluster must start the relay process and wait for it to connect to the master (SignalR online) before dispatching intents. The existing `WaitForAgentConnectedAsync` logic should work for relays since they also connect via SignalR.

---

## Build and Test Verification

After each task, build:
```powershell
dotnet build d:\Work\Syncer\SyncSystem.sln -c Debug
```

After all tasks, run the full test suite:
```powershell
dotnet test d:\Work\Syncer\test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug
```

**Expected result**: 279+ tests pass (280 + new Phase 5 tests), 0 failures (excluding the pre-existing flaky `ManifestContent_ZipContent_MatchesManifestFiles` Phase 1 test under parallel execution).

Phase 4 tests **must still pass** — the `Stage` command schema change and `CacheEntry` DTO rename are the highest regression risk. Run Phase 4 in isolation to confirm:
```powershell
dotnet test d:\Work\Syncer\test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4"
```

---

## Report

Write to `d:\Work\Syncer\.dev\syncer\reports\BATCH-08-REPORT.md` following the developer skill guide pattern.  
Include:
- Build status
- Task completion table
- Any bugs discovered and fixed
- Final test counts (Phase 4 isolation + full suite)
- Files modified
