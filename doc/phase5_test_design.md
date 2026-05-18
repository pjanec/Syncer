# Phase 5 Test Design
## Cascading via Segment Relays

*Companion to Test Framework Architecture, Phases 1–5 System Designs, Phase 1–4 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 5 Tests Cover

Phase 5 turns the master-as-NAS-gateway architecture into the full cascade: each segment gets a designated relay that pulls from the master and serves agents in its segment. The CAL property generalizes — a multi-segment deploy of N agents across S segments produces exactly **1 NAS read, S master→relay transfers, and one cached entry per relay**. Phase 4 tested the master cache's coalescing; Phase 5 tests that this property holds with the relay layer interposed.

Phase 5 also introduces dynamic behavior the slice didn't have before: the agent's `dataSource.url` points to its segment's relay when the relay is Online, and falls back to the master URL when the relay is Unreachable. Relay failover mid-deploy is the most consequential resilience test the framework has run so far — it composes Phase 3's slice push, Phase 4's byte-range resume, and Phase 5's failure detection into one end-to-end recovery scenario.

Phase 5 test deliverables:

1. **Multi-segment topology builder** — `WithSegment(segmentId, relayAgentId)`, `WithAgent(..., isRelay: true)`. Pre-built `OneSegmentWithRelay(n)`, `TwoSegments(n, m)`, `FullCascade(s, p)`.
2. **Relay process model** — production `SyncAgent.dll` with `isRelay: true` in config runs a data-plane Kestrel on its `dataPlaneUrl` port. The same `AgentProcess` framework wrapper handles regular agents and relays; the framework knows from the topology which is which.
3. **Test API on relays** — relays serve `/api/test/*` from their data-plane Kestrel (compile-gated). The separate test-only listener Phase 2 introduced applies to regular agents only; relays don't need it.
4. **Generalized `upstreamReadCount`** — Phase 4's `nasReadCount` on the master generalizes. A cache entry carries `upstreamKind` ("Nas" or "Master") and `upstreamReadCount`. Tests assert against the count regardless of the kind.
5. **`CacheWarm` intent visibility** — Phase 5's proactive cache-warming creates first-class intents visible via `GET /api/intents` with `kind: "CacheWarm"`. Tests verify they're dispatched for each non-master-segment relay on each multi-segment deploy.
6. **Phase 5 test cases** — single-segment cascade, multi-segment fleet deploy, relay-side coalescing, presence-aware slice, relay failover mid-transfer, slice-update throttling, basic relay cache GC.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Cooperative safe-window | Phase 6 |
| Chunked huge-file transfer | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit | Phase 9 |
| Fleet sync mode and scheduled triggers | Phase 10 |
| Master cache LRU eviction (code present from Phase 5, disabled in master config) | Phase 11 |
| Manual CAL session count verification with `Get-SmbSession` | Not automated (architecture §6.3 — manual operator procedure only) |
| Two relays per segment, cross-segment failover | Not planned |

### 1.3 Definition of "Tests Pass"

After Phase 5 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-5` and:

- Exit code 0
- All Phase 1–5 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 10 minutes on a developer laptop
- The cascade-CAL invariant test (multi-segment deploy → 1 NAS read, 1 master→relay per segment) passes reliably
- Earlier phases continue passing

---

## 2. What's Under Test

### 2.1 Relay Process

A `SyncAgent.dll` instance with `isRelay: true` in its config. Differences from a regular agent:

- Runs an HTTP listener on `dataPlaneUrl` (Kestrel)
- Serves `GET /content/bundles/{id}/{v}/{...}` — proxies into its own pull cache
- Owns a `CacheCoordinator` identical in structure to the master's, with `IBundleSource` pointing at the master (not NAS)
- Receives `CacheWarm` SignalR commands and acts on them by triggering a fill
- Receives a slice with `isRelay: true` so the agent process knows to start its data-plane host

The relay is otherwise an agent — it still has SignalR connection to master, agent.db, etc. — but those parts are unused in Phase 5 (a relay machine has no logical-node workload). Phase 6+ doesn't deploy bundles to relay machines either; relays are dedicated to serving their segment.

### 2.2 Cascade Fill Path

```
First agent in segment-A requests bundle:
  agent.GET http://relay-A:port/content/bundles/X/v1/bundle.zip
    → relay-A's CacheCoordinator: NotCached → Filling
      → relay-A.GET http://master:port/content/bundles/X/v1/bundle.zip
        → master's CacheCoordinator: NotCached → Filling
          → master reads from NAS → master cache _fill/ → atomic-move to bundles/
          → master serves to relay-A
        → master.upstreamReadCount = 1 (NAS read happened once)
      → relay-A receives bytes, writes to relay-A's _fill/ → atomic-move to bundles/
      → relay-A serves to agent
    → relay-A.upstreamReadCount = 1 (master read happened once)
  → agent receives bytes, completes transfer

Subsequent agents in segment-A:
  agent.GET http://relay-A:port/content/bundles/X/v1/bundle.zip
  → relay-A cache: Cached → serves directly
  → relay-A.upstreamReadCount stays at 1
```

The invariants:

| Quantity | Multi-agent same-segment | Multi-segment same bundle |
|---|---|---|
| Master `nasReadCount` per (bundle, version) | 1 | 1 |
| Each relay's `upstreamReadCount` for that bundle | 1 | 1 (per relay) |
| Total master→relay transfers | 1 | S (one per non-master segment) |
| Total relay→agent transfers | N agents | sum of agents-per-segment |

The strongest claim: regardless of how many agents are deployed across how many segments, the NAS is read once per (bundle, version), period.

### 2.3 Presence-Aware Slice

The agent's slice now has a non-static `dataSource.url`:

```json
"dataSource": {
  "kind": "Relay",                        // or "Master"
  "url":  "http://relay-A:port",
  "relayAgentId": "REL-A"                 // present when kind=Relay; null when kind=Master
}
```

Computed by the master per agent:

- If the agent's segment has a relay other than master, and that relay's presence is `Online`: `kind=Relay`, URL = relay's `dataPlaneUrl`
- Otherwise (relay is the master itself OR relay's presence is `Unreachable`): `kind=Master`, URL = master's data-plane URL

Slice diffs trigger `ConfigUpdate` to affected agents. A relay flipping Online → Unreachable causes all agents in its segment to receive a `ConfigUpdate` with the new master URL. A relay flipping back to Online causes another update.

Throttling: presence changes within a 2-second window are coalesced — a relay that flaps rapidly produces at most one `ConfigUpdate` per coalesce window.

### 2.4 `CacheWarm` Command and Intent

When the master dispatches Stage commands to agents in a non-master segment, it also creates a `CacheWarm` intent targeting that segment's relay and dispatches a `CacheWarm` SignalR command.

```
CacheWarm intent:
  kind: CacheWarm
  agentId: REL-A           // the relay
  bundleId, version: <target>

Effect on relay:
  relay's coordinator: EnsureCachedAsync(bundleId, version)
  fills cache from master (coalesces with any in-flight fill for same key)
  ack Complete when cached
```

The intent is first-class: visible via `GET /api/intents`, can be cancelled, has its own state transitions. Tests verify it's dispatched and completes.

### 2.5 Relay Cache GC

Phase 5 enables LRU eviction on relays (master cache GC stays disabled until Phase 11). When the relay's disk usage exceeds `WatermarkPercent`:

- Evict cache entries with `state == Cached`, `activeReads == 0`, age >= `MinCacheAge`
- Order by `lastAccessedAt` ascending
- Move evictee to `_trash/{ts}-{bundleId}-{version}/`
- Trash cleaned after `TrashRetentionHours` (default 24 h on relays, configurable per-test)

Defaults: `MaxCacheGB: 200` in production (much smaller in tests, e.g. 100 MB to make watermark easy to trip), `WatermarkPercent: 90`, `MinCacheAgeMinutes: 5` (test override 0 minutes so eviction is observable immediately).

### 2.6 Relay Failover Mid-Transfer

```
state machine of an interrupted transfer:
  agent.transferring with dataSource.url = http://relay-A
  relay-A killed mid-stream
  agent's HttpClient connection closed (IOException)
  agent's DirectHttp engine records bytesDownloaded; retries
  meanwhile: master detects relay-A SignalR disconnect (within keepalive window)
  master recomputes slices for seg-A agents
  agents receive ConfigUpdate with dataSource.url = http://master
  agent's retry uses new URL — Range: bytes={bytesDownloaded}-
  master serves byte range from master cache
  transfer completes against master
```

The byte-range resume works across the URL change because the staging file on disk is preserved and the master's content endpoint is byte-range-capable (Phase 4 capability). The transfer doesn't restart from byte zero — the failover preserves all the bytes downloaded against the relay.

---

## 3. Topology

### 3.1 Builder Extensions

```csharp
public sealed class TopologyBuilder
{
    // ... existing methods ...

    // Phase 5 additions
    public TopologyBuilder WithSegment(
        string segmentId,
        string? relayAgentId = null);            // if null, this segment has no separate relay (master serves it directly)

    public TopologyBuilder WithRelay(
        string agentId,
        string segmentId,
        int? port = null,
        int? testApiPort = null);                // ignored for relays — production port serves test endpoints

    public TopologyBuilder WithAgent(
        string agentId,
        string? segment = null,
        int[]? logicalNodes = null,
        string[]? capabilities = null,
        int? testApiPort = null);
}
```

Validation at `Build()` time:
- Every `segmentId` referenced by an agent must be declared via `WithSegment`
- Every segment's `relayAgentId` must be either null (no relay) or reference a relay agent
- Every relay must have a `segmentId` matching one of the declared segments

### 3.2 Pre-Built Templates

```csharp
public static class TestClusterTopologyBuilder
{
    // ... existing ...

    public static TestClusterTopology OneSegmentWithRelay(int agentCount);
    //   master in "master-segment" (no separate relay)
    //   1 relay REL-A in "seg-A"
    //   N agents SIM-A1, SIM-A2, ... in "seg-A"

    public static TestClusterTopology TwoSegments(int agentsA, int agentsB);
    //   master in "master-segment"
    //   REL-A in "seg-A", agentsA agents
    //   REL-B in "seg-B", agentsB agents

    public static TestClusterTopology FullCascade(int segmentCount, int agentsPerSegment);
    //   master in "master-segment"
    //   S relays in S segments
    //   S × P agents distributed
}
```

`FullCascade(5, 4)` produces 26 processes — 1 master + 5 relays + 20 agents — close to the framework's resource ceiling (architecture §3.4). Useful for the most stringent CAL-cascade test; rarely needed beyond that.

### 3.3 Generated Configs

Relay's `agent.json` adds:

```json
{
  "AgentId":      "REL-A",
  "MasterUrl":    "http://127.0.0.1:9001",
  "IsRelay":      true,
  "DataPlaneUrl": "http://127.0.0.1:9101",
  "Paths": {
    "DataRoot":      "C:/.../machines/REL-A/data",
    "RelayCacheRoot": "C:/.../machines/REL-A/data/relay-cache",
    "LogsRoot":      "C:/.../machines/REL-A/logs"
  },
  "Cache": {
    "MaxCacheGB":          0.1,             // tiny in tests — 100 MB
    "WatermarkPercent":    90,
    "MinCacheAgeMinutes":  0,                // immediate eviction eligibility (tests)
    "TrashRetentionHours": 0.0167,           // 1 minute (tests)
    "GcEnabled":           true,
    "UpstreamReadDelayMs": 0                 // test knob, default off; coalescing tests set to 500
  },
  "Testing": { "Enabled": true }
}
```

No `Paths.NasRoot` — relays cannot reach the NAS by configuration. The framework's CAL property check (architecture §6.3) verifies this at cluster startup.

Site config declares the segment and relay assignment:

```json
"topology": {
  "master": { ... },
  "agents": [
    {
      "agentId":      "REL-A",
      "segmentId":    "seg-A",
      "isRelay":      true,
      "dataPlaneUrl": "http://127.0.0.1:9101",
      "logicalNodeIds": [],
      "capabilities": ["relay"]
    },
    {
      "agentId":      "SIM-A1",
      "segmentId":    "seg-A",
      "logicalNodeIds": [42]
    }
  ],
  "segments": [
    { "id": "master-segment", "relayAgentId": null     },   // master serves its own segment
    { "id": "seg-A",          "relayAgentId": "REL-A" }
  ]
}
```

---

## 4. Framework Pieces Introduced in Phase 5

### 4.1 Relay Awareness in `AgentProcess`

The same `AgentProcess` wrapper handles relays. The `IsRelay` flag is set from the topology:

```csharp
public sealed class AgentProcess : IAsyncDisposable
{
    public string AgentId { get; }
    public bool   IsRelay { get; }
    public int    Port { get; }                       // production data-plane port for relays, test API port for non-relays
    public int    TestApiPort { get; }                // same as Port for relays; separate for non-relays
    public string TestApiBaseUrl => $"http://127.0.0.1:{TestApiPort}";
    public string DataPlaneBaseUrl => $"http://127.0.0.1:{Port}";    // only meaningful for relays
    // ... rest as Phase 2 ...
}
```

For relays, `TestApiPort == Port` (the production Kestrel hosts test endpoints when `Testing.Enabled`). For regular agents, the framework allocates a separate `TestApiPort`.

### 4.2 `TestCluster.Relays` Accessor

```csharp
public sealed class TestCluster
{
    public IReadOnlyList<AgentProcess> Agents { get; }       // all agents including relays
    public IReadOnlyList<AgentProcess> Relays => Agents.Where(a => a.IsRelay).ToList();
    public IReadOnlyList<AgentProcess> WorkAgents => Agents.Where(a => !a.IsRelay).ToList();

    public AgentProcess Relay(string agentId) => Agents.Single(a => a.AgentId == agentId && a.IsRelay);
}
```

The `TestAgentClient` factory (`cluster.AgentClient(id)`) selects the right base URL based on whether the named agent is a relay.

### 4.3 Generalized Cache State

Phase 4's `CacheStateDump` is extended:

```csharp
public sealed record CacheEntry(
    string BundleId,
    string Version,
    string State,                       // "Cached" | "Filling" | "NotCached"
    long SizeBytes,
    string UpstreamKind,                // "Nas" | "Master"  ← new in Phase 5
    int UpstreamReadCount,              // generalizes Phase 4's nasReadCount
    int ActiveReads,
    DateTimeOffset? LastAccessed,
    DateTimeOffset? FilledAt);
```

The `nasReadCount` field is gone — replaced by `upstreamReadCount` with `upstreamKind` for context. Master cache entries have `upstreamKind: "Nas"`; relay cache entries have `upstreamKind: "Master"`. The semantic is the same: how many times has this entry been filled from upstream over its lifetime.

For tests, the assertion is consistent regardless of layer:

```csharp
// Master:
var ms = await cluster.MasterClient.GetCacheStateAsync();
Assert.Equal(1, ms.Entries.Single(e => e.BundleId == "...").UpstreamReadCount);

// Relay:
var rs = await cluster.AgentClient("REL-A").GetCacheStateAsync();
Assert.Equal(1, rs.Entries.Single(e => e.BundleId == "...").UpstreamReadCount);
```

### 4.4 Relay Failure Injection

The same Phase 4 middleware (architecture §13) is registered on each relay's data-plane Kestrel. Tests inject failures against a specific relay:

```csharp
await cluster.AgentClient("REL-A").InjectNetworkFailureAsync(new NetworkFailureRule
{
    PathPattern = "/content/bundles/*/v1/bundle.zip",
    Action      = NetworkFailureAction.Drop,
    AfterBytes  = 200_000,
    MatchCount  = 1
});
```

This drops responses from REL-A specifically, leaving REL-B (if any) and the master untouched. Useful for "relay degrades, agents fall back to master" tests.

### 4.5 CacheWarm Intent Observability

`GET /api/intents` results now include `CacheWarm` intents alongside `Deploy`, `Activate`, etc. Each has:

```json
{
  "intentId":  "...",
  "kind":      "CacheWarm",
  "agentId":   "REL-A",
  "bundleId":  "Cfg-A",
  "version":   "v1",
  "state":     "Complete",       // typical terminal
  "createdAt": "...",
  "completedAt": "..."
}
```

Test assertions for the Phase 5 cascade flow verify that:

1. On every multi-segment deploy, exactly one `CacheWarm` intent is created per (non-master segment × bundle × version) combination.
2. CacheWarm intents reach `Complete` within a reasonable time bound.

### 4.6 Slice with Relay-Awareness

The `AgentSlice` DTO gains:

```csharp
public sealed record AgentSlice(
    // ... existing fields ...
    DataSource DataSource);

public sealed record DataSource(
    string Kind,                          // "Relay" | "Master"
    string Url,
    string? RelayAgentId);                // present when Kind=Relay
```

Tests verify the URL flips between relay and master based on relay presence.

### 4.7 Relay Cache GC Test Knobs

Per §3.3, relay configs in tests use aggressive GC knobs:

- `MaxCacheGB: 0.1` — 100 MB cache size (vs production 200 GB)
- `MinCacheAgeMinutes: 0` — entries immediately eligible for eviction
- `TrashRetentionHours: 0.0167` — 1 minute trash retention

Combined, tests can fill a relay cache to over-watermark in a few seconds and observe eviction. The framework's `OneMegabyteZip` and `MediumZip` fixtures are sized so that ~10–20 distinct bundles fill the cache past watermark.

### 4.8 `TestMasterClient` Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing methods ...

    // Phase 5 additions
    public Task<IReadOnlyList<IntentSummary>> GetCacheWarmIntentsAsync(
        string? agentId = null, CancellationToken ct = default);

    public Task<RelayStatusDump> GetRelaysStatusAsync(CancellationToken ct = default);  // aggregated relay info
}

public sealed record RelayStatusDump(
    DateTimeOffset AsOf,
    IReadOnlyList<RelayStatus> Relays);

public sealed record RelayStatus(
    string AgentId,
    string SegmentId,
    string DataPlaneUrl,
    string Presence,
    CacheStateDump Cache,
    IReadOnlyList<TransferInProgress> CurrentFills);
```

`GetRelaysStatusAsync` mirrors the master's production `GET /api/relays/status` (Phase 5 system §10.2) — the master aggregates from each relay's cache state. Test-time check that data flows correctly.

---

## 5. Test Fixtures

### 5.1 Reused Bundle Fixtures

Phase 1–4 fixtures continue:
- `SingleSmallFile`, `ThreeJsonFiles`, `MixedContent`
- `MediumZip` (~500 KB)
- `OneMegabyteZip`

For relay-cache-GC tests, Phase 5 introduces:
- `TwoHundredKBZip` — small enough to make filling a 100 MB cache take ~500 entries; but the GC tests typically use a smaller batch (10-20 bundles) and reduce the cache size proportionally.

### 5.2 Relay Cache Fixtures

```csharp
public static class RelayCacheFixtures
{
    // Pre-populate a relay's cache with N synthetic bundles.
    // Useful for "cache is full" eviction tests.
    public static Task FillRelayCacheToCapacityAsync(
        TestCluster cluster, string relayAgentId, int bundleCount);
}
```

Internally publishes N small bundles, deploys each to a single agent in the relay's segment, and waits for all to be cached on the relay. Returns when the relay's cache is near watermark.

---

## 6. Test Scenarios

### 6.1 Basic Cascade

| Scenario | Topology | Assertion |
|---|---|---|
| Single agent in one non-master segment | `OneSegmentWithRelay(1)` | Agent reaches Active; master.nasReadCount=1; REL-A.upstreamReadCount=1; relay cache shows bundle Cached |
| Two agents in same segment, same bundle | `OneSegmentWithRelay(2)` | Both reach Active; master.nasReadCount=1; REL-A.upstreamReadCount=1 |
| 10 agents in same segment | `OneSegmentWithRelay(10)` with `Cache.UpstreamReadDelayMs=500` on relay | All 10 reach Active; relay-side coalescing → REL-A.upstreamReadCount=1 |

### 6.2 Multi-Segment Cascade (CAL Invariant)

| Scenario | Topology | Assertion |
|---|---|---|
| 2 segments, fleet deploy | `TwoSegments(2, 2)` | All 4 agents reach Active; master.nasReadCount=1; REL-A.upstreamReadCount=1; REL-B.upstreamReadCount=1 |
| 3 segments, fleet deploy | `FullCascade(3, 3)` | All 9 work-agents reach Active; master.nasReadCount=1; each of 3 relays' upstreamReadCount=1 |
| Multi-segment with agent in master-segment too | Custom: 1 work-agent in master-segment, 2 segments with 2 agents each | Master-segment agent pulls directly from master; non-master agents go through relays; master.nasReadCount=1 still |

### 6.3 CacheWarm Intents

| Scenario | Assertion |
|---|---|
| Multi-segment deploy generates CacheWarm intents | One `CacheWarm` intent per non-master-segment relay; visible in `/api/intents` |
| CacheWarm completes before agent transfers | Relay's cache shows Cached state shortly after deploy starts; agent transfers find warm cache (no waiting through master→relay fill if timing is favorable) |
| CacheWarm cancel | Operator cancels CacheWarm intent; relay's coordinator aborts the fill (or it had already completed — both outcomes accepted) |
| CacheWarm for master-segment | When master serves its own segment, no CacheWarm intent created |

### 6.4 Presence-Aware Slice

| Scenario | Assertion |
|---|---|
| Agent in non-master segment, relay online | Agent's slice has `dataSource.kind == "Relay"`, URL = relay URL |
| Agent in master-segment | Slice has `dataSource.kind == "Master"` always |
| Kill relay → slice flips to master | After ~5 s (SignalR disconnect detection on graceful stop), agent receives ConfigUpdate; slice's URL is master URL |
| Restart relay → slice flips back | Slice's URL returns to relay URL after relay reconnects |
| Relay flaps rapidly (Online → Offline → Online within 1 s) | Slice push throttling: at most one ConfigUpdate per affected agent |

### 6.5 Relay Failover Mid-Transfer

| Scenario | Setup | Assertion |
|---|---|---|
| Kill relay while agent transferring | Topology `OneSegmentWithRelay(1)`, large enough bundle that transfer is observable mid-stream; kill relay during Transferring | Agent's HTTP connection drops; agent records bytesDownloaded; slice updates to master URL; agent retries against master with Range header; transfer completes; agent reaches Active |
| Master also has the bundle cached when relay fails | Agent's failover targets master; master serves from its cache; one consolidated master→agent transfer | Verify master serves the byte-range request; no NAS re-read |
| Relay comes back during failover | Agent already failed-over to master; transfer continues against master | New transfers (after Active) would use relay again, but the current one doesn't re-route mid-stream |

### 6.6 Relay Cache GC

| Scenario | Topology | Assertion |
|---|---|---|
| Fill cache past watermark | `OneSegmentWithRelay(1)`, MaxCacheGB=0.1, deploy 20 distinct bundles | LRU eviction kicks in; cache stays under watermark; oldest entries evicted to `_trash/` |
| ActiveReads protection | Inject delay on relay so a serve is in flight; trigger fill that would normally evict the actively-served entry | That entry not evicted (ActiveReads > 0) — eviction picks a different LRU candidate |
| MinCacheAge respected | Tests with `MinCacheAgeMinutes > 0` confirm just-warmed entries aren't evicted | Recently-cached entries skipped in eviction round |
| Trash cleaned up | TrashRetentionHours=0.0167 (1 min); wait 90 s after eviction; trash directory is empty | Trash cleanup runs |

### 6.7 Failure-Injection Per-Relay

| Scenario | Assertion |
|---|---|
| Inject Drop on REL-A, REL-B unaffected | Agents in seg-A retry / fail-over; agents in seg-B succeed normally |
| Inject persistent failure on relay → all agents in segment fail-over to master | All seg-A agents reach Active via master URL after slice updates fire |

---

## 7. Assertion Patterns

### 7.1 Multi-Segment Cascade CAL

```csharp
[Fact]
[Trait("Phase", "5")]
public async Task Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment()
{
    var topo = TestClusterTopologyBuilder.TwoSegments(agentsA: 3, agentsB: 3)
        .WithMasterConfig(c => c.Cache.NasReadDelayMs = 500)
        .WithRelayConfig("REL-A", c => c.Cache.UpstreamReadDelayMs = 200)
        .WithRelayConfig("REL-B", c => c.Cache.UpstreamReadDelayMs = 200);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.MediumZipAsync(cluster, "Cfg-A", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Fleet"),
        Priority: "Normal"));

    await cluster.EventuallyAsync(async () =>
    {
        foreach (var agent in cluster.WorkAgents)
        {
            var s = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundle.BundleId);
            if (s?.State != "Active") return false;
        }
        return true;
    },
    timeout: TimeSpan.FromSeconds(90),
    description: "all work agents in both segments reach Active");

    // Master read NAS exactly once
    var masterCache = await cluster.MasterClient.GetCacheStateAsync();
    Assert.Equal(1, masterCache.Entries.Single(e => e.BundleId == bundle.BundleId).UpstreamReadCount);

    // Each relay read master exactly once
    foreach (var relayId in new[] { "REL-A", "REL-B" })
    {
        var rs = await cluster.AgentClient(relayId).GetCacheStateAsync();
        var entry = rs.Entries.Single(e => e.BundleId == bundle.BundleId);
        Assert.Equal("Cached", entry.State);
        Assert.Equal(1,        entry.UpstreamReadCount);
        Assert.Equal("Master", entry.UpstreamKind);
    }

    // CacheWarm intents were created and completed
    var warmIntents = await cluster.MasterClient.GetCacheWarmIntentsAsync();
    Assert.Equal(2, warmIntents.Count);   // one per non-master segment
    Assert.All(warmIntents, i => Assert.Equal("Complete", i.State));
}
```

This is Phase 5's most important test — the cascade-CAL invariant for a non-trivial multi-segment deploy.

### 7.2 Relay Failover Mid-Transfer

```csharp
[Fact]
[Trait("Phase", "5")]
public async Task RelayFailover_MidTransfer_AgentResumesAgainstMaster()
{
    var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1)
        .WithMasterConfig(c => c.Cache.NasReadDelayMs = 200)
        .WithRelayConfig("REL-A", c => c.Cache.UpstreamReadDelayMs = 200);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.OneMegabyteZipAsync(cluster, "Cfg-A", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    var agentId = cluster.WorkAgents.Single().AgentId;

    // Wait until agent is mid-transfer with some bytes
    await cluster.EventuallyAsync(async () =>
    {
        var state = await cluster.AgentClient(agentId).GetStateAsync();
        var transfer = state.Transfers.SingleOrDefault(t => t.BundleId == bundle.BundleId);
        return transfer is { BytesDownloaded: > 100_000 };
    },
    description: "agent has downloaded some bytes from relay");

    var sliceBefore = await cluster.AgentClient(agentId).GetSliceAsync();
    Assert.Equal("Relay", sliceBefore.DataSource.Kind);

    var midState = await cluster.AgentClient(agentId).GetStateAsync();
    var bytesBefore = midState.Transfers.Single(t => t.BundleId == bundle.BundleId).BytesDownloaded;

    // Kill the relay
    cluster.Relay("REL-A").Kill();

    // Slice should flip to master URL
    await cluster.EventuallyAsync(async () =>
    {
        var slice = await cluster.AgentClient(agentId).GetSliceAsync();
        return slice.DataSource.Kind == "Master";
    },
    timeout: TimeSpan.FromSeconds(45),       // SignalR keepalive (30s) + slice push throttle
    description: "slice updates to Master after relay killed");

    // Agent eventually reaches Active via master
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient(agentId).GetBundleStateAsync(bundle.BundleId))?.State == "Active",
    timeout: TimeSpan.FromSeconds(90),
    description: "agent reaches Active via master after relay failure");

    // Master's NAS read count is still 1 (one fill, served to relay first then to agent on failover)
    var ms = await cluster.MasterClient.GetCacheStateAsync();
    Assert.Equal(1, ms.Entries.Single(e => e.BundleId == bundle.BundleId).UpstreamReadCount);
}
```

### 7.3 Presence-Aware Slice With Throttling

```csharp
[Fact]
[Trait("Phase", "5")]
public async Task Slice_RelayPresenceChange_PushedWithThrottling()
{
    var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var agentId = cluster.WorkAgents.Single().AgentId;

    // Initial slice: relay online
    var initial = await cluster.AgentClient(agentId).GetSliceAsync();
    Assert.Equal("Relay",   initial.DataSource.Kind);
    Assert.Equal("REL-A",   initial.DataSource.RelayAgentId);

    var initialUpdates = (await cluster.AgentClient(agentId).GetStateAsync()).ConfigUpdatesReceived;

    // Kill and immediately restart relay (within throttle window of 2s)
    cluster.Relay("REL-A").Kill();
    await Task.Delay(500);                                    // brief gap, well within throttle
    await cluster.Relay("REL-A").StartAsync(CancellationToken.None);

    // Wait for things to settle
    await cluster.EventuallyAsync(async () =>
    {
        var slice = await cluster.AgentClient(agentId).GetSliceAsync();
        return slice.DataSource.Kind == "Relay";   // back to relay after recovery
    },
    timeout: TimeSpan.FromSeconds(60),
    description: "relay is back online and slice reflects it");

    // Agent should have received at most 2 ConfigUpdates during the flap
    // (and possibly 0 if throttling fully coalesced; 1 or 2 are both acceptable)
    var finalUpdates = (await cluster.AgentClient(agentId).GetStateAsync()).ConfigUpdatesReceived;
    var delta = finalUpdates - initialUpdates;
    Assert.InRange(delta, 0, 2);
}
```

This test exercises throttling without over-specifying the exact count — the throttle's behavior is "at most one per coalesce window", which could yield 0, 1, or 2 updates depending on timing relative to the window boundaries. The assertion is bounded, not exact.

### 7.4 Relay Cache GC

```csharp
[Fact]
[Trait("Phase", "5")]
public async Task RelayCache_OverWatermark_LRUEviction()
{
    var topo = TestClusterTopologyBuilder.OneSegmentWithRelay(1)
        .WithRelayConfig("REL-A", c =>
        {
            c.Cache.MaxCacheGB         = 0.005;    // 5 MB cache
            c.Cache.WatermarkPercent   = 80;
            c.Cache.MinCacheAgeMinutes = 0;
            c.Cache.TrashRetentionHours = 0.0167;  // 1 min
        });
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var agentId = cluster.WorkAgents.Single().AgentId;

    // Publish 10 bundles of ~1 MB each, deploy each in sequence to trigger relay cache fills
    var deployedBundles = new List<PreparedBundle>();
    for (int i = 0; i < 10; i++)
    {
        var b = await PreparedBundles.OneMegabyteZipAsync(cluster, $"B{i:D2}", "v1");
        deployedBundles.Add(b);

        await cluster.MasterClient.DeployAsync(new DeployRequest(
            Guid.NewGuid().ToString(), b.BundleId, b.Version,
            new TargetSpec("Fleet"), "Normal"));

        await cluster.EventuallyAsync(async () =>
            (await cluster.AgentClient(agentId).GetBundleStateAsync(b.BundleId))?.State == "Active",
            description: $"deploy {b.BundleId} reaches Active");
    }

    // Relay cache should now have evicted older entries. Latest 4 bundles should be present,
    // older ones evicted (cache size ~5 MB ≈ 4 of the ~1 MB bundles after watermark).
    var rs = await cluster.AgentClient("REL-A").GetCacheStateAsync();
    Assert.True(rs.TotalSizeBytes < 5_000_000 * 0.9);   // under watermark
    Assert.True(rs.Entries.Count <= 5,
        $"expected ≤5 entries after eviction, saw {rs.Entries.Count}");

    // Most recent bundles should still be Cached
    var mostRecent = deployedBundles[^1];
    Assert.Contains(rs.Entries, e =>
        e.BundleId == mostRecent.BundleId && e.State == "Cached");

    // Oldest bundle should be gone
    var oldest = deployedBundles[0];
    Assert.DoesNotContain(rs.Entries, e =>
        e.BundleId == oldest.BundleId && e.State == "Cached");
}
```

### 7.5 CacheWarm Intent Visibility

```csharp
[Fact]
[Trait("Phase", "5")]
public async Task Deploy_NonMasterSegment_CreatesCacheWarmIntent()
{
    var topo = TestClusterTopologyBuilder.TwoSegments(1, 1);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-A", "v1");

    var initialWarmCount = (await cluster.MasterClient.GetCacheWarmIntentsAsync()).Count;

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    await cluster.EventuallyAsync(async () =>
    {
        var warm = await cluster.MasterClient.GetCacheWarmIntentsAsync();
        return warm.Count == initialWarmCount + 2;   // one per non-master relay
    },
    description: "two CacheWarm intents created (one per non-master segment)");

    var warmIntents = await cluster.MasterClient.GetCacheWarmIntentsAsync();
    var targetRelays = warmIntents.Select(i => i.AgentId).ToHashSet();
    Assert.Equal(new[] { "REL-A", "REL-B" }.ToHashSet(), targetRelays);
}
```

---

## 8. Logging and Diagnostics

### 8.1 Relay State in Diagnostic Bundle

The diagnostic bundle (architecture §18.1) gains per-relay entries:

```json
{
  ...
  "agentStates": [
    {
      "agentId": "REL-A",
      "isRelay": true,
      "cache":   { "entries": [ ... ], "totalSizeBytes": ... },
      ...
    },
    {
      "agentId": "SIM-A1",
      "isRelay": false,
      "slice":   { "dataSource": { "kind": "Relay", "url": "...", "relayAgentId": "REL-A" } },
      ...
    }
  ],
  "relays": [
    {
      "agentId":   "REL-A",
      "segmentId": "seg-A",
      "presence":  "Online",
      "dataPlaneUrl": "http://127.0.0.1:9101",
      "cache":     { ... }
    }
  ]
}
```

A failure during cascade testing — say a CacheWarm intent that never completed — is diagnosable from the bundle alone: see the intent's trace, see the relay's cache state (still NotCached? still Filling?), see the relay's presence (was it actually Online when the master tried to dispatch?).

### 8.2 Per-Relay Failure-Capture

When a test fails, the failure-capture hook copies each relay's cache directory (just `bundles/` subtree) and `agent.db` to artifacts:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  site-config.json
  master-cache/...
  machines/
    master/...
    REL-A/
      logs/current.log
      agent.db
      relay-cache/
        bundles/.../
        .nas-reads-equivalent.json
    SIM-A1/...
```

For larger topologies, the artifact size can grow — `FullCascade(5, 4)` failure could produce 50+ MB of artifacts. Acceptable for forensics; CI's artifact retention is the bound.

### 8.3 Slice Update Trace

Each agent's state dump now includes a recent ConfigUpdate history:

```json
{
  ...
  "configUpdatesReceived": 3,
  "lastConfigUpdateAt": "2026-05-18T12:34:56Z",
  "recentSliceChanges": [
    { "at": "2026-05-18T12:34:50Z", "change": "dataSource.url: relay → master" },
    { "at": "2026-05-18T12:34:55Z", "change": "dataSource.url: master → relay" }
  ]
}
```

This history (last 10 updates) is what makes the throttling test (§7.3) tractable — the diagnostic bundle shows what actually happened during a relay flap, even if the test's exact count assertion is bounded rather than exact.

---

## 9. CI/CD Integration

### 9.1 Phase 5 Workflow

```yaml
# .github/workflows/phase5-tests.yml
name: Phase 5 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase5:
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

      - name: Run Phase 1-5 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-5

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase5-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase5-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Heavy Tests

`FullCascade(5, 4)` produces 26 processes — pushes against standard-CI-runner RAM. Tagged `[Trait("Heavy", "true")]`. The regular Phase 5 CI job filters them out by default:

```pwsh
.\scripts\run-tests.ps1 -Phase 5    # excludes Heavy tests
```

A separate nightly workflow runs everything including Heavy:

```yaml
# .github/workflows/phase5-heavy-nightly.yml
on:
  schedule: [{ cron: '0 3 * * *' }]    # 3 AM nightly

jobs:
  phase5-heavy:
    runs-on: windows-latest-large       # high-RAM runner
    steps:
      - ...
      - name: Run Phase 1-5 incl. Heavy
        run: .\scripts\run-tests.ps1 -Phase 1-5 -IncludeHeavy
```

The `-IncludeHeavy` switch on `scripts/run-tests.ps1` removes the `Heavy != true` filter so all tests run.

### 9.3 Resource Bounds

Phase 5 standard test topologies (excluding Heavy):

- `Minimal`, `MasterPlusAgents(N)` for N ≤ 10 — Phase 4 sizes
- `OneSegmentWithRelay(2)` — 4 processes
- `OneSegmentWithRelay(10)` — 12 processes (cache coalescing test)
- `TwoSegments(3, 3)` — 8 processes (cascade CAL test)

`FullCascade(5, 4)` is the only Heavy-tagged topology, at 26 processes.

---

## 10. Implementation Sequence

1. **DTOs**: `DataSource` (with `Kind`, `Url`, `RelayAgentId`), `RelayStatus`, `RelayStatusDump`. Generalize `CacheEntry` to use `UpstreamReadCount` + `UpstreamKind`. Round-trip serialization tests.

2. **`SiteConfigBuilder` extended** to emit `agents[].isRelay` and `agents[].dataPlaneUrl`. Tests.

3. **`TopologyBuilder.WithSegment`, `WithRelay`** + validation. Tests.

4. **Pre-built templates**: `OneSegmentWithRelay`, `TwoSegments`, `FullCascade`. Tests verify shape.

5. **`AgentProcess.IsRelay`** + adapted launch logic — for relays, `TestApiPort == Port` (the production data-plane port serves test endpoints). Tests by spinning up a relay alone, hitting `/api/test/health` on the data-plane port.

6. **Per-agent failure injection** (the middleware was Phase 4's; extending registration to relays' Kestrel). Tests that injected rules apply.

7. **First Phase 5 smoke test**: launch `OneSegmentWithRelay(1)`, verify all 3 processes alive, slice has `Kind=Relay`.

8. **CacheCoordinator on relay** with `MasterBundleSource` (HTTP from master, byte-range-aware, same semantics as Phase 4's `IBundleSource`). Tests at the coordinator level.

9. **Relay's data-plane endpoint** serving `/content/...` from its own cache. Test: deploy a bundle to an agent in seg-A, observe relay's cache state populated.

10. **Cascade fill end-to-end** test (single segment): §6.1 — verify `upstreamReadCount` on master and relay.

11. **Multi-segment fleet deploy** test: §6.2 with `TwoSegments`.

12. **`CacheWarm` SignalR command** + intent: master dispatches on multi-segment deploy. `GetCacheWarmIntentsAsync` returns them. §6.3 tests.

13. **Slice's `DataSource` field** — master computes per-agent based on relay presence. Tests for the `Relay` vs `Master` cases (§6.4).

14. **Slice push on relay presence change** + 2-second throttle. §7.3 test.

15. **Relay failover mid-transfer** end-to-end (§7.2). Composes byte-range resume, slice push, master cache.

16. **Relay cache GC** — watermark eviction, ActiveReads protection, MinCacheAge respect, trash retention. §6.6 / §7.4 tests.

17. **`GetRelaysStatusAsync` aggregation** on master. Test that data flows correctly from each relay.

18. **`-IncludeHeavy` switch** in `scripts/run-tests.ps1`. Heavy-test trait. Tests tagged appropriately.

19. **Diagnostic-bundle and failure-capture extensions**: relay state included, per-relay logs and SQLite preserved.

20. **`FullCascade(5, 4)` heavy test** for CAL invariant at scale — pinned to nightly job.

21. **Phase 5 workflow YAML** committed (regular + heavy-nightly).

After step 21, Phase 5 testing is complete.

---

## 11. Locked Decisions

**Relays use the same `AgentProcess` wrapper** as regular agents. The `IsRelay` flag distinguishes them. Test framework's `cluster.AgentClient(id)` returns a client targeting the right base URL — production data-plane port for relays, test-only port for regular agents.

**Relay test endpoints live on its production Kestrel** (data-plane port), gated by `Testing.Enabled`. The separate test-only listener Phase 2 introduced applies only to non-relay agents. This keeps the port count tight and matches the architecture's hint (test framework arch §2.5).

**`upstreamReadCount` generalizes Phase 4's `nasReadCount`.** Field on `CacheEntry`; `UpstreamKind` ("Nas" or "Master") provides context. Phase 4's per-entry `.nas-reads.json` sidecar file is renamed to `.upstream-reads.json` and accommodates both layer types. Phase 4 tests are updated as part of Phase 5 implementation (step 1).

**CAL property verified structurally** (architecture §6.3) — no runtime introspection. Phase 5's strongest assertion is `upstreamReadCount == 1` per cache layer per (bundle, version), persisted across master/relay restarts. This is the empirical contract.

**Relay cache GC enabled by default** (`Cache.GcEnabled: true` on relays). Master cache GC stays disabled until Phase 11.

**Test cache size for relays is 100 MB by default**, with `MinCacheAgeMinutes: 0` and `TrashRetentionHours: 0.0167` (1 minute) — aggressive defaults for observing eviction in test wall-clock time. Production defaults (200 GB, 5 min, 24 h) apply outside tests.

**Slice update throttle is 2 seconds**, matching production. Test assertions on throttle effects use bounded `Assert.InRange(updates, 0, 2)` rather than exact counts — the exact count depends on timing relative to the throttle window.

**Relay failover assertion timing**: hard-killed relay shows as Unreachable within 30 s (SignalR `ClientTimeoutInterval`, same as Phase 2). Slice updates within ~5 s of presence change (throttle window). Test §7.2 uses a 45 s timeout for the slice-flip assertion and 90 s for the eventual-Active assertion.

**Master serving its own segment**: if no relay is declared for a segment (or the segment's `relayAgentId` equals the master's `agentId`), agents in that segment have slices with `kind=Master`. Phase 5 tests cover this case via `OneSegmentWithRelay` (which puts the test agent in seg-A, leaving master-segment empty) and via custom topologies that mix master-segment work agents with relayed segments.

**`FullCascade(5, 4)` is the only Heavy-tagged Phase 5 topology.** Standard CI runs the smaller topologies; the heavy nightly job runs everything.

**Per-relay failure-capture adds ~10 MB per relay to artifact size.** Acceptable. The diagnostic bundle remains compact (KB).

**`POST /api/test/inject/network-failure` works against any process with the middleware** — master, any relay. Tests target by base URL (the relay's data-plane URL or master's URL). The framework's `cluster.AgentClient(id).InjectNetworkFailureAsync(...)` selects the right target automatically.
