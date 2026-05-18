# Phase 3 Test Design
## Site Config, Identity Mapping, Group Membership

*Companion to Test Framework Architecture, Phases 1–3 System Designs, Phase 1–2 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 3 Tests Cover

Phase 3 is the system's first encounter with **declarative topology** — the master no longer infers its world from connecting agents alone but reads a canonical site-config JSON file describing every agent, every logical node, every segment, every capability tag. The two-tier identity model (machine-level `agentId` plus app-level `logicalNodeId`) becomes meaningful. Group membership goes from a stub to a real concept that determines which agents receive which bundles.

Phase 3's test deliverables build on Phase 2's `TestCluster` foundation, adding everything related to declarative topology, identity resolution, and group/capability scoping:

1. **Topology with logical nodes, capabilities, and segments** — the `TestClusterTopologyBuilder` gets `WithLogicalNodes(int[])` and `WithCapabilities(string[])`. Each agent can host multiple logical node IDs.
2. **Generated `site-config.json`** — the framework writes this alongside `appsettings.json` and `agent.json`. The master's config points at it.
3. **`SiteConfigEditor`** — for tests that modify site config mid-test (validating the `POST /api/config/reload` path).
4. **`POST /api/bundles/rescan`** in master's API surface, formalised in Phase 3 — operators and tests use it to make newly-published bundles visible to the master.
5. **`TestMasterClient` extensions** — `ReloadConfigAsync`, `SetMembershipAsync`, `GetMembershipForGroupAsync`, `RescanBundlesAsync`.
6. **`TestAgentClient` extensions** — `GetSliceAsync` returns the slice the agent currently believes it has.
7. **Phase 3 test cases** — site config loading and validation, slice push on register and on reload, identity resolution, group membership, auto-deploy on group join, capability scope filtering, multi-logical-node-per-agent invariants.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Real `DirectHttp` transfer engine and master pull cache | Phase 4 |
| Relays and cascade | Phase 5 |
| Slice's `dataSource.url` presence-aware failover | Phase 5 (Phase 3's slice carries a fixed master URL) |
| Cooperative safe-window | Phase 6 |
| Chunked huge-file | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit / coordinated activation | Phase 9 |
| Fleet sync mode | Phase 10 |
| GC | Phase 11 |
| `requiredForSession` enforcement | Phase 9 (Phase 3 verifies the flag is parsed and visible) |
| Site-config file-watcher auto-reload | Not planned — reload is explicitly operator-triggered via `POST /api/config/reload` |

### 1.3 Definition of "Tests Pass"

After Phase 3 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-3` and:

- Exit code 0
- All Phase 1, 2, and 3 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 5 minutes on a developer laptop
- Earlier phases continue to pass with no regression
- A deliberately-induced failure preserves diagnostic artifacts including the site-config file copy alongside the standard diagnostic-bundle

---

## 2. What's Under Test

### 2.1 The Site Config File

A JSON document at `{master.DataRoot}/../config/site-config.json` (path configured via `appsettings.json`'s `Paths.SiteConfigPath`). Schema:

```json
{
  "schemaVersion": 1,
  "topology": {
    "master": {
      "agentId":      "master",
      "dataPlaneUrl": "http://127.0.0.1:9001"
    },
    "agents": [
      {
        "agentId":        "SIM-01",
        "segmentId":      "master-segment",
        "logicalNodeIds": [42, 43],
        "capabilities":   ["sim", "trainer"],
        "isRelay":        false
      },
      {
        "agentId":        "SIM-02",
        "segmentId":      "master-segment",
        "logicalNodeIds": [44],
        "capabilities":   ["sim"],
        "isRelay":        false
      }
    ],
    "segments": [
      {
        "id":             "master-segment",
        "relayAgentId":   "master"
      }
    ]
  },
  "bundles": {
    "ensured": []
  },
  "operational": {
    "diskWatermarkPercent": 10,
    "agentRetention": {
      "bundles": { "keepLastN": 2 }
    }
  }
}
```

The master loads this at startup and on `POST /api/config/reload`. Invalid configs cause master startup to fail with a structured error.

### 2.2 Two-Tier Identity

The system distinguishes:

- **`agentId`**: machine identifier. Stable across reboots. Used in SignalR connections, intent dispatch, junction paths.
- **`logicalNodeId`**: integer, app-level identifier. An agent may host one or more logical nodes (e.g., a single physical sim machine might run multiple sim instances on it). Used in app-facing APIs (safe-window in Phase 6, recordings in Phase 8).

The mapping is declared in site config (`agents[].logicalNodeIds[]`). The master's identity resolver answers two questions:

- `agentId ← logicalNodeId` (given a logical node, find its agent)
- `logicalNodeIds[] ← agentId` (given an agent, find its logical nodes)

A logical node ID is globally unique within the fleet (one logical node maps to exactly one agent at a time).

### 2.3 Per-Agent Slice

A subset of the site config that's relevant to one agent. The master computes the slice for each agent and pushes it over SignalR:

```json
{
  "agentId":        "SIM-01",
  "segmentId":      "master-segment",
  "logicalNodeIds": [42, 43],
  "capabilities":   ["sim", "trainer"],
  "isRelay":        false,
  "dataSource": {
    "kind": "Master",
    "url":  "http://127.0.0.1:9001"
  },
  "operational": {
    "diskWatermarkPercent": 10,
    "agentRetention": {
      "bundles": { "keepLastN": 2 }
    }
  }
}
```

Delivered to the agent:

- On `RegisterResponse` (the master's reply to the agent's SignalR `Register`) — covers initial connect and reconnect
- Via `ReceiveCommand` payload type `ConfigUpdate` — covers mid-session reloads

The agent persists the slice in `agent.db` (table `AgentSlice`, single row). It's the agent's authoritative view of "what is my role". The agent never reads the site-config file directly.

### 2.4 Group Membership

```
POST /api/membership
{
  "agentId":   "SIM-01",         // OR logicalNodeId
  "groupId":   "session-A"        // null to clear
}
```

Master maintains an in-memory map `(agentId → currentGroupId?)`, persisted in the snapshot. The mapping is *not* in site config — it's runtime state managed via API, because group memberships change frequently (every session start/end) while site config is stable.

```
GET /api/membership/agents?groupId=session-A
→ { "agents": ["SIM-01", "SIM-02"] }
```

### 2.5 Bundle Scope

A bundle's `defaultScope` (set at publish time, recorded in the manifest, mirrored in master's bundle registry):

```json
"defaultScope": {
  "type":              "Group" | "Fleet" | "Capability",
  "groupId":           "session-A",       // when type=Group
  "capability":        "trainer",         // when type=Capability
  "requiredForSession": true               // optional, used by Phase 9 readiness gate
}
```

Phase 3 introduces the scope evaluation:

- `Fleet` — every agent in the fleet (excluding master and relays)
- `Capability` — every agent whose `capabilities[]` contains the named capability
- `Group` — every agent whose `currentGroupId == groupId`

`POST /api/deploy` with `target.type == "Fleet"` (etc.) resolves the scope, creates one intent per matching agent, dispatches Stage commands. This is the Phase 2 flow extended to non-Fleet scopes.

### 2.6 Auto-Deploy on Membership Change

When `POST /api/membership` sets an agent's `groupId` to `G`:

1. Master looks up Group-scoped bundles with `defaultScope.groupId == G`
2. For each such bundle whose latest published version isn't already Active on the agent, creates an auto-deploy intent
3. Dispatches Stage commands to the agent

This is the canonical Phase 3 mechanism for "agent joins group X and gets the bundles group X needs". Phase 9 layers two-phase commit on top; Phase 3 just does N independent deploys.

When `groupId` is cleared (set to null), no intents are created. Bundles already Active stay Active — Phase 3 has no automatic uninstall semantics.

### 2.7 `POST /api/bundles/rescan`

Formalised in Phase 3 (was implied in Phase 2). Master scans the NAS, updates its in-memory bundle registry with anything new. Returns the count of bundles discovered:

```json
{ "discovered": 1, "totalKnown": 7, "newBundleIds": ["Cfg-A"] }
```

The master also scans NAS automatically at startup. `rescan` is for runtime updates between startup and the next restart. The publish CLI does *not* automatically call rescan — that's the operator's responsibility, or the test framework's via `PreparedBundles`.

---

## 3. Topology

### 3.1 Builder Extensions

```csharp
public sealed class TopologyBuilder
{
    public TopologyBuilder WithMaster(int? port = null);

    public TopologyBuilder WithAgent(
        string agentId,
        string? segment = null,
        int[]? logicalNodes = null,
        string[]? capabilities = null,
        int? testApiPort = null);

    public TopologyBuilder WithSegment(string segmentId, string relayAgentId);

    public TopologyBuilder WithInitialGroupMembership(string agentId, string groupId);

    public TestClusterTopology Build();
}
```

`segment` defaults to `"master-segment"` (the one segment Phase 3 has — Phase 5 introduces non-master segments). `logicalNodes` defaults to a single auto-assigned ID, monotonically increasing across the topology. `capabilities` defaults to empty.

### 3.2 New Pre-Built Template: `MultiLogicalNode`

```csharp
public static TestClusterTopology MultiLogicalNode();
// 1 master + 2 agents, each hosting 2 logical nodes:
//   SIM-01: logical nodes [42, 43]
//   SIM-02: logical nodes [44, 45]
```

Used by tests that exercise multi-logical-node-per-agent invariants. Phase 6 reuses this topology for safe-window AND-fan-in tests.

### 3.3 Generated `site-config.json`

The framework writes site-config.json into `{RunRoot}/machines/master/config/site-config.json` and points the master's `appsettings.json` at it via `Paths.SiteConfigPath`.

The framework's `SiteConfigBuilder` produces the JSON from the typed topology:

```csharp
public static class SiteConfigBuilder
{
    public static string Render(TestClusterTopology topo);   // returns JSON string
    public static void WriteToFile(TestClusterTopology topo, string filePath);
}
```

Includes `topology`, `bundles.ensured: []` (typically empty for tests), and `operational` (defaults appropriate for tests).

### 3.4 Logical Node ID Allocation

When the topology doesn't explicitly specify logical node IDs:

- Each agent gets one logical node ID by default
- IDs auto-assigned starting from 1, monotonically increasing across all agents
- IDs are stable within a topology (rebuilding the same topology gives the same IDs)

Tests that care about specific IDs declare them explicitly via `WithAgent("SIM-01", logicalNodes: new[] { 42, 43 })`.

### 3.5 Capability Tag Conventions

Phase 3 introduces capability tags but doesn't prescribe specific values. Tests use semantically meaningful tags:

- `"sim"` — generic simulation capability
- `"trainer"` — trainer-specific capability
- `"controller"` — controller-specific capability

The framework treats them as opaque strings; production code does too. Tests just need consistency within a single test.

---

## 4. Framework Pieces Introduced in Phase 3

### 4.1 `SiteConfigEditor`

For tests that modify site config mid-test:

```csharp
public sealed class SiteConfigEditor
{
    public string FilePath { get; }                       // absolute path to site-config.json

    public Task<SiteConfig> ReadAsync(CancellationToken ct = default);
    public Task WriteAsync(SiteConfig config, CancellationToken ct = default);
    public Task ModifyAsync(Action<SiteConfig> mutator, CancellationToken ct = default);
    public Task TriggerReloadAsync(CancellationToken ct = default);   // calls master's POST /api/config/reload

    public Task<SiteConfig> ModifyAndReloadAsync(Action<SiteConfig> mutator, CancellationToken ct = default);
}
```

Available via `cluster.SiteConfig`. A test that wants to add a logical node to an agent and trigger reload:

```csharp
await cluster.SiteConfig.ModifyAndReloadAsync(cfg =>
{
    var sim01 = cfg.Topology.Agents.Single(a => a.AgentId == "SIM-01");
    sim01.LogicalNodeIds = sim01.LogicalNodeIds.Concat(new[] { 99 }).ToArray();
});
```

The editor writes the file atomically (`.tmp` + `File.Move`) so the master never sees a half-written config.

### 4.2 `TestMasterClient` Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing Phase 2 methods ...

    // Phase 3 additions
    public Task ReloadConfigAsync(CancellationToken ct = default);
    public Task<SetMembershipResponse> SetMembershipAsync(
        SetMembershipRequest request, CancellationToken ct = default);
    public Task<MembershipQueryResponse> GetMembershipForGroupAsync(
        string groupId, CancellationToken ct = default);
    public Task<RescanResponse> RescanBundlesAsync(CancellationToken ct = default);
    public Task<BundleRegistryEntry?> GetBundleAsync(
        string bundleId, CancellationToken ct = default);
}

public sealed record SetMembershipRequest(string? AgentId, int? LogicalNodeId, string? GroupId);
public sealed record SetMembershipResponse(string AgentId, string? PreviousGroupId, string? CurrentGroupId);
public sealed record MembershipQueryResponse(string GroupId, IReadOnlyList<string> Agents);
public sealed record RescanResponse(int Discovered, int TotalKnown, IReadOnlyList<string> NewBundleIds);
```

`SetMembershipRequest` accepts either `agentId` or `logicalNodeId` (mutually exclusive). The master resolves `logicalNodeId → agentId` via the identity resolver before applying.

### 4.3 `TestAgentClient` Extensions

```csharp
public sealed class TestAgentClient
{
    // ... existing Phase 2 methods ...

    // Phase 3 additions
    public Task<AgentSlice> GetSliceAsync(CancellationToken ct = default);
}
```

Returns the slice the agent currently believes it has — the one in its `AgentSlice` SQLite row. Tests verify it matches what they expect from the topology.

### 4.4 `PreparedBundles` Enhancements

The Phase 2 helpers continue to work but now invoke `POST /api/bundles/rescan` after publishing so the master sees the bundle without manual intervention:

```csharp
public static class PreparedBundles
{
    // Existing — now also calls master's rescan endpoint
    public static async Task<PreparedBundle> SingleSmallFileAsync(
        TestCluster cluster, string bundleId, string version,
        BundleScopeSpec? scope = null);    // new: scope param

    public static async Task<PreparedBundle> ThreeJsonFilesAsync(
        TestCluster cluster, string bundleId, string version,
        BundleScopeSpec? scope = null);

    public static async Task<PreparedBundle> WithScopeAsync(
        TestCluster cluster, string bundleId, string version,
        BundleScopeSpec scope,
        IReadOnlyDictionary<string, byte[]>? files = null);
}

public sealed record BundleScopeSpec(
    string Type,                        // "Fleet" | "Capability" | "Group"
    string? GroupId = null,
    string? Capability = null,
    bool RequiredForSession = false);
```

If `scope` is null, defaults to `Fleet`. The `WithScopeAsync` helper is for the common case of "I just need a tiny bundle in a particular scope".

### 4.5 `CapturedConfigUpdates`

A small framework helper for tests that need to verify ConfigUpdate pushes happened:

```csharp
public sealed class CapturedConfigUpdates
{
    public IReadOnlyList<ConfigUpdateRecord> ForAgent(string agentId);
    public Task<ConfigUpdateRecord> WaitForNextAsync(string agentId, TimeSpan? timeout = null);
    public int CountFor(string agentId);
}

public sealed record ConfigUpdateRecord(
    DateTimeOffset At,
    string AgentId,
    AgentSlice NewSlice);
```

Implemented by reading the agent's local log file or, more cleanly, by exposing a counter via `/api/test/state/agent` that increments on each ConfigUpdate received. The latter is preferred — log scraping is the fallback per architecture §17.3.

### 4.6 Failure Capture Additions

When a test fails, the failure-capture hook (Phase 2 §8.3) now also copies the master's site-config.json file to artifacts:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  site-config.json                       ← new in Phase 3
  machines/...
```

The site config is small (< 10 KB typically) and crucial for diagnosing identity-resolution failures.

---

## 5. Test Fixtures

### 5.1 Reused Bundle Fixtures

Phase 1's `BundleFixtures` continue. Phase 3 tests typically use:

- `SingleSmallFile` — fastest happy path, used across most tests
- `ThreeJsonFiles` — typical Config bundle

### 5.2 Reused Topologies

| Topology | Used by |
|---|---|
| `Minimal` (1 master + 1 agent, 1 logical node, no capabilities) | Smoke tests, basic slice push |
| `MasterPlusAgents(N)` (N agents in 1 segment) | Fleet-scope deploys |
| `MultiLogicalNode` (2 agents × 2 logical nodes) | Identity tests, multi-LN-per-agent invariants |

### 5.3 Custom Site Configs

Tests that need specific configurations (capability mixes, group memberships at startup, etc.) build the topology programmatically with explicit per-agent capabilities and initial memberships. Example:

```csharp
var topo = TestClusterTopologyBuilder.Empty()
    .WithMaster()
    .WithAgent("SIM-01", logicalNodes: new[] { 42 }, capabilities: new[] { "sim", "trainer" })
    .WithAgent("SIM-02", logicalNodes: new[] { 43 }, capabilities: new[] { "sim" })
    .WithInitialGroupMembership("SIM-01", "session-A")
    .Build();
```

---

## 6. Test Scenarios

### 6.1 Site Config Loading

| Scenario | Assertion summary |
|---|---|
| Valid site config at master startup | Master starts, fleet endpoint shows declared agents (as Offline until they register), bundle registry has any `ensured[]` entries |
| Site config missing | Master fails to start with structured error mentioning the path |
| Site config malformed JSON | Master fails to start with parse error including line/column |
| Duplicate agentIds in config | Master fails to start with validation error naming the duplicates |
| Duplicate logicalNodeIds across different agents | Master fails to start with validation error naming the conflict |
| Segment references non-existent agent as relay | Master fails to start with validation error |
| Agent's segment references non-existent segment | Master fails to start with validation error |

### 6.2 Slice Push on Register

| Scenario | Assertion summary |
|---|---|
| Single agent registers | Master's RegisterResponse carries the agent's slice; agent's `GetSliceAsync` returns the same content |
| Slice content matches topology | `agentId`, `segmentId`, `logicalNodeIds`, `capabilities` all match the topology declaration |
| Slice's `dataSource.url` is master URL | In Phase 3, always equals the master's data-plane URL (Phase 5 introduces variation) |
| Agent reconnects after restart | Slice is re-delivered in RegisterResponse; matches the previous content (no drift) |
| Two agents register simultaneously | Each gets its own slice; no mixing |

### 6.3 Slice Push on Config Reload

| Scenario | Assertion summary |
|---|---|
| Add a logical node to an agent via reload | Affected agent receives ConfigUpdate; its slice's `logicalNodeIds` includes the new ID; unaffected agents receive no ConfigUpdate |
| Remove a logical node | Affected agent's slice loses the ID |
| Change an agent's capabilities | Affected agent receives ConfigUpdate with new capabilities |
| Change `operational.diskWatermarkPercent` | All agents receive ConfigUpdate (operational defaults apply fleet-wide) |
| Add a new agent (offline) to site config | Existing agents receive no ConfigUpdate (their slices don't reference the new agent); the new agent isn't online so it gets no slice |
| Remove an agent from site config | If the agent is online, it receives a `Deregister` signal (Phase 3 system spec; agent shuts down cleanly); other agents unaffected |
| Reload with same content | No ConfigUpdate messages sent (no-op reload is silent) |

### 6.4 Identity Resolution

| Scenario | Assertion summary |
|---|---|
| Deploy targeting `logicalNodeId: 42` | Master resolves to `agentId: SIM-01`; one Stage command sent to that agent |
| Deploy targeting `logicalNodeId` of an offline agent | Intent created, Stage command queued; delivered when agent reconnects |
| `SetMembership` by `logicalNodeId: 42` | Master resolves to agent; agent's membership set |
| `SetMembership` by unknown `logicalNodeId` | 404 with detail; no state change |
| `SetMembership` by `agentId` directly | Skips identity resolution; works as expected |

### 6.5 Group Membership

| Scenario | Assertion summary |
|---|---|
| Set agent's groupId via POST | `GET /api/membership/agents?groupId=...` shows the agent |
| Clear agent's groupId (set to null) | Agent no longer appears in any group query |
| Query group with no members | Returns empty array, not 404 |
| Set membership for offline agent | Membership stored; reflected in queries; takes effect for deploys when agent connects |
| Concurrent SetMembership calls for different agents | Both succeed; final state consistent |
| Membership persists across master restart | After restart, `GET /api/membership/agents` returns same content (loaded from snapshot) |

### 6.6 Auto-Deploy on Group Join

| Scenario | Assertion summary |
|---|---|
| Group-scoped bundle published, agent joins group | Auto-deploy intent created; agent reaches Active for the bundle |
| Agent already has Active bundle when joining group | No new intent created (idempotent) |
| Agent joins group with no Group-scoped bundles | No intents created |
| Agent joins group, then bundle published for that group | First publish triggers no auto-deploy (auto-deploy is on membership change, not on publish); operator manually deploys after publish |
| Agent joins group A, then joins group B | Bundles for both groups deployed |
| Agent leaves group | No automatic uninstall (Phase 3 behaviour); bundle stays Active |

### 6.7 Fleet vs Capability vs Group Scope

| Scenario | Topology | Deploy target | Assertion |
|---|---|---|---|
| Fleet-scope bundle | `MasterPlusAgents(3)` | Default Fleet | All 3 agents reach Active |
| Capability-scope bundle (`trainer`) | 2 agents, one with `trainer` capability | Capability scope | Only the trainer-capable agent reaches Active |
| Capability-scope bundle no matching agents | 2 agents, neither with the named capability | Capability scope | Zero intents created; deploy response indicates no targets |
| Group-scope bundle | 3 agents, 2 in group `A` | Group scope | The 2 in-group agents reach Active; the third stays uninvolved |
| Group-scope deploy targeting empty group | Group has no members | Group scope | Deploy response: zero intents; no errors |

### 6.8 `requiredForSession` Flag

| Scenario | Assertion |
|---|---|
| Bundle published with `requiredForSession: true` | Master's `GET /api/bundles/{id}` returns the flag as `true` |
| Bundle published without the flag | Defaults to `false` |
| Deploy of `requiredForSession: true` bundle in Phase 3 | Behaves identically to non-required (the gating logic is Phase 9) |

### 6.9 Multi-Logical-Node-Per-Agent

| Scenario | Topology | Assertion |
|---|---|---|
| Deploy targeting agent with two logical nodes | `MultiLogicalNode` topology, deploy to `SIM-01` | Exactly one Stage command sent to `SIM-01`; bundle installed once (not twice) |
| Deploy targeting one of the logical nodes | Deploy `logicalNodeId: 42` (on `SIM-01`) | One Stage to `SIM-01`; bundle Active on the agent (covers both LN 42 and LN 43) |
| Identity resolution for multi-LN agent | `GetSliceAsync` for `SIM-01` | Slice's `logicalNodeIds` lists both IDs |

---

## 7. Assertion Patterns

### 7.1 Slice Verification

```csharp
[Fact]
[Trait("Phase", "3")]
public async Task Slice_DeliveredOnRegister_MatchesTopology()
{
    var topo = TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42, 43 }, capabilities: new[] { "sim", "trainer" })
        .Build();

    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var slice = await cluster.AgentClient("SIM-01").GetSliceAsync();
    Assert.Equal("SIM-01",           slice.AgentId);
    Assert.Equal("master-segment",   slice.SegmentId);
    Assert.Equal(new[] { 42, 43 },   slice.LogicalNodeIds);
    Assert.Equal(new[] { "sim", "trainer" }, slice.Capabilities);
    Assert.False(slice.IsRelay);
    Assert.Equal("Master",                   slice.DataSource.Kind);
    Assert.Equal(cluster.Master.BaseUrl,     slice.DataSource.Url);
}
```

### 7.2 Config Reload

```csharp
[Fact]
[Trait("Phase", "3")]
public async Task ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent()
{
    var topo = TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42 })
        .WithAgent("SIM-02", logicalNodes: new[] { 43 })
        .Build();

    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var initialUpdates01 = (await cluster.AgentClient("SIM-01").GetStateAsync()).ConfigUpdatesReceived;
    var initialUpdates02 = (await cluster.AgentClient("SIM-02").GetStateAsync()).ConfigUpdatesReceived;

    await cluster.SiteConfig.ModifyAndReloadAsync(cfg =>
    {
        var sim01 = cfg.Topology.Agents.Single(a => a.AgentId == "SIM-01");
        sim01.LogicalNodeIds = new[] { 42, 99 };   // add LN 99
    });

    // SIM-01 must receive the update
    await cluster.EventuallyAsync(async () =>
        {
            var state = await cluster.AgentClient("SIM-01").GetStateAsync();
            return state.ConfigUpdatesReceived > initialUpdates01;
        },
        description: "SIM-01 receives ConfigUpdate after reload");

    var newSlice = await cluster.AgentClient("SIM-01").GetSliceAsync();
    Assert.Equal(new[] { 42, 99 }, newSlice.LogicalNodeIds);

    // SIM-02 must NOT receive an update (its slice didn't change)
    await Task.Delay(1000);   // small wait to give any spurious push time to arrive
    var sim02State = await cluster.AgentClient("SIM-02").GetStateAsync();
    Assert.Equal(initialUpdates02, sim02State.ConfigUpdatesReceived);
}
```

This is the one test that uses a `Task.Delay` — to give a *negative* assertion (no update arrived) a small settling window. The framework's general "no artificial delays" rule (Phase 2 §11) applies to *positive* assertions, where `EventuallyAsync` is the right tool. Asserting that nothing happens needs a small bounded wait; this is the documented exception. The 1-second wait is short enough not to slow tests appreciably and long enough that any in-flight push would have arrived.

### 7.3 Auto-Deploy on Join

```csharp
[Fact]
[Trait("Phase", "3")]
public async Task GroupMembership_Join_AutoDeploysGroupScopedBundle()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(2);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.WithScopeAsync(
        cluster,
        bundleId: "Session-A-Cfg",
        version:  "v1",
        scope:    new BundleScopeSpec(Type: "Group", GroupId: "session-A"));

    // Initially neither agent is in any group → no deploys triggered
    await Task.Delay(500);
    var sim01StateBefore = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
    Assert.True(sim01StateBefore is null || sim01StateBefore.State == "None");

    // SIM-01 joins session-A → auto-deploy
    await cluster.MasterClient.SetMembershipAsync(
        new SetMembershipRequest(AgentId: "SIM-01", LogicalNodeId: null, GroupId: "session-A"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "SIM-01 auto-deploys bundle after joining session-A");

    // SIM-02 (not in group) never gets it
    var sim02State = await cluster.AgentClient("SIM-02").GetBundleStateAsync(bundle.BundleId);
    Assert.True(sim02State is null || sim02State.State == "None");
}
```

### 7.4 Identity Resolution

```csharp
[Fact]
[Trait("Phase", "3")]
public async Task Deploy_TargetingLogicalNodeId_ResolvesToCorrectAgent()
{
    var topo = TestClusterTopologyBuilder.MultiLogicalNode();   // SIM-01 [42,43], SIM-02 [44,45]
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-X", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("LogicalNode", LogicalNodeId: 44),    // resolves to SIM-02
        Priority: "Normal"));

    // SIM-02 reaches Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-02").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "SIM-02 (host of logical node 44) reaches Active");

    // SIM-01 untouched
    var sim01State = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
    Assert.True(sim01State is null || sim01State.State == "None");
}
```

### 7.5 Invalid Config Rejection

```csharp
[Fact]
[Trait("Phase", "3")]
public async Task SiteConfig_DuplicateLogicalNodeIds_PreventsStartup()
{
    var topo = TestClusterTopologyBuilder.Empty()
        .WithMaster()
        .WithAgent("SIM-01", logicalNodes: new[] { 42 })
        .WithAgent("SIM-02", logicalNodes: new[] { 42 })   // duplicate
        .Build();

    var ex = await Assert.ThrowsAsync<ClusterStartupException>(
        () => TestCluster.StartAsync(topo, _output));

    Assert.Contains("logicalNodeId 42",  ex.Message);
    Assert.Contains("SIM-01",            ex.Message);
    Assert.Contains("SIM-02",            ex.Message);
    Assert.Contains("master",            ex.MasterStderr);   // master's process emitted the validation error
}
```

`ClusterStartupException` is thrown by `TestCluster.StartAsync` when any process fails its health check during startup. The exception carries the failing process's stderr so the test assertion can verify the validation message.

---

## 8. Logging and Diagnostics

### 8.1 Site Config in Failure Artifacts

Per §4.6, the failure-capture hook now copies the master's site-config.json into `{TestRoot}/_artifacts/{testName}-{ts}/`. For identity-resolution failures or unexpected-slice failures, having the site config side-by-side with the diagnostic bundle is the fastest path to diagnosis.

### 8.2 ConfigUpdate Visibility

The agent's `/api/test/state/agent` endpoint now includes:

- `slice` — the current AgentSlice the agent believes it has
- `configUpdatesReceived` — counter, increments on each ConfigUpdate command
- `lastConfigUpdateAt` — timestamp of most recent update

This is what `CapturedConfigUpdates` exposes, and what tests use to verify push semantics.

### 8.3 Diagnostic Bundle Enrichment

`/api/test/diagnostic-bundle` (Phase 2 §4.8) gains in Phase 3:

```json
{
  "capturedAt": "...",
  "masterState": { ... },
  "siteConfig":  { ... },                ← new in Phase 3
  "agentStates": [
    { "agentId": "SIM-01", "slice": { ... }, "configUpdatesReceived": 2, ... }
  ],
  ...
}
```

The site config is included verbatim — for an AI agent diagnosing a failure, having the topology context alongside fleet state and intent traces is essential.

---

## 9. CI/CD Integration

Per Phase 1 §9, the canonical entry is `scripts/run-tests.ps1`. Phase 3 adds:

### 9.1 Phase 3 Workflow

```yaml
# .github/workflows/phase3-tests.yml
name: Phase 3 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase3:
    runs-on: windows-latest
    timeout-minutes: 15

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

      - name: Run Phase 1-3 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-3

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase3-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase3-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Local Developer Usage

```pwsh
# Phase 3 only:
.\scripts\run-tests.ps1 -Phase 3

# Regression (Phase 1-3) before commit:
.\scripts\run-tests.ps1 -Phase 1-3
```

Timeout budget: Phase 3 suite ~3 minutes, Phase 1-3 combined ~5 minutes.

### 9.3 Resource Bounds

Phase 3's largest topology is still small — 3–4 agents max. Well within standard CI runner limits.

---

## 10. Implementation Sequence

1. **DTOs in `SyncSystem.Contracts`**: `SiteConfig`, `AgentSlice`, `SetMembershipRequest/Response`, `MembershipQueryResponse`, `BundleScopeSpec`, `RescanResponse`. Round-trip serialization tests.

2. **`SiteConfigBuilder.Render`** — converts `TestClusterTopology` to JSON. Unit tests on shape and field-by-field correctness.

3. **`SiteConfigEditor`** — read/write/modify-and-reload. Tests against a static file (no master running yet).

4. **`TopologyBuilder` extensions** — `WithLogicalNodes`, `WithCapabilities`, `WithInitialGroupMembership`. Tests.

5. **`MultiLogicalNode` template**. Tests it produces the documented shape.

6. **Master site-config loading** — extend the master's startup to read the file path from `appsettings.json` and parse it. The `TestCluster.StartAsync` flow writes site-config.json before launching master. Smoke test: cluster with valid config starts cleanly.

7. **Validation errors at master startup** — duplicate IDs, missing references. Tests via `ClusterStartupException`.

8. **`TestAgentClient.GetSliceAsync`** — agent's `/api/test/state/agent/slice` endpoint. Tests via the smoke topology.

9. **Slice push in RegisterResponse** — verify slice content matches topology. The §7.1 test.

10. **`POST /api/config/reload`** wired up; `TestMasterClient.ReloadConfigAsync`. Tests for trivial reload (no change → no push).

11. **`ConfigUpdate` SignalR command + slice diff logic** — only push to affected agents. The §7.2 test exercises this.

12. **Identity resolver** — `agentId ← logicalNodeId` map. Unit tests.

13. **`POST /api/membership`** with both `agentId` and `logicalNodeId` paths. `TestMasterClient.SetMembershipAsync`. Tests including 404 on unknown LN.

14. **Membership state persisted in snapshot**. Restart-resilience test.

15. **Bundle registry scan** — `POST /api/bundles/rescan`. `TestMasterClient.RescanBundlesAsync`. `PreparedBundles` invokes it automatically.

16. **`BundleScopeSpec` carried in publish + manifest + bundle registry**. Tests verify scope visible via `GET /api/bundles/{id}`.

17. **Deploy scope evaluation** — Fleet, Capability, Group. §6.7 tests.

18. **Auto-deploy on group join** — the canonical Phase 3 flow. §7.3 test.

19. **Identity resolution in deploy targets** — `TargetSpec("LogicalNode", LogicalNodeId: 44)`. §7.4 test.

20. **Multi-logical-node-per-agent invariants** — one Stage per agent regardless of LN count. §6.9 tests.

21. **`requiredForSession` flag plumbed through** — registry exposes it; behaviour deferred. §6.8 test.

22. **Failure-capture extension** — copy site-config.json to artifacts. Test with deliberately-failing test.

23. **Diagnostic-bundle enrichment** — includes site config and per-agent slice. Tests.

24. **Phase 3 workflow YAML** committed.

After step 24, Phase 3 testing is complete.

---

## 11. Locked Decisions

**Site config is a separate JSON file**, not embedded in `appsettings.json`. Path declared in `appsettings.json`'s `Paths.SiteConfigPath`. The framework generates both.

**Site config reload is operator-triggered** via `POST /api/config/reload`. No file-watcher auto-reload. Tests use `SiteConfigEditor.ModifyAndReloadAsync` for atomic write + reload.

**ConfigUpdate is push-only to affected agents.** Master computes per-agent slices, diffs against the previous slice for each agent, pushes `ConfigUpdate` only when slice content changed. Trivial reload (no change) sends no pushes.

**Slice persisted in agent SQLite.** Single-row `AgentSlice` table. Survives agent restart. Always-fresh on register via `RegisterResponse`.

**Logical node IDs are integers, globally unique within the fleet.** One LN maps to exactly one agent at a time. Validated at site-config load — duplicates cause master startup failure.

**`POST /api/bundles/rescan`** is a production endpoint, not test-only. `PreparedBundles` invokes it automatically after each publish. Operators call it manually after running `syncpub` outside the test harness.

**Auto-deploy on group join is per-bundle independent.** Phase 3 dispatches N independent Stage commands. Phase 9 layers two-phase commit on top. Group deploys in Phase 3 have no atomic-success guarantee.

**No automatic uninstall on group leave.** Bundles deployed via auto-deploy stay Active even after the agent leaves the group. Operator may manually uninstall (mechanism not in Phase 3) or wait for GC (Phase 11).

**Capability tags are opaque strings.** No predefined vocabulary. Framework and production code treat them as case-sensitive string identifiers.

**`TargetSpec` accepts five forms**: `Fleet`, `Capability`, `Group`, `Agent` (specific agentId), `LogicalNode` (specific logicalNodeId). Phase 3 implements all five. Phase 2 used only `Fleet`.

**`requiredForSession` is a flag, not a behaviour.** Phase 3 plumbs it through publish → manifest → registry → API response. Phase 9 introduces the session-readiness gate that actually consumes it.

**Negative assertions get a small bounded delay** (1 second in §7.2). General "no artificial delays" rule applies to positive assertions where `EventuallyAsync` is correct. Asserting that nothing happens requires a settling window; 1 second is the agreed bound, applied judiciously and only in tests that need to verify absence-of-event.

**Site config copied to failure artifacts.** Alongside diagnostic bundle and per-process logs. Adds < 10 KB to artifact size.
