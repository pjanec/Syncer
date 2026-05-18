# Phase 3 Detailed Design
## Site Configuration, Identity Mapping, Group Membership

*Companion to Architecture Design Document Revision 2, API Specification, Phase 1 and Phase 2 Designs*
*Targets `Phase 3` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · SignalR · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 3 Adds On Top of Phase 2

Phase 2 delivered fleet visibility and direct deployment to specific agents. Phase 3 introduces the topology layer above it: who is where, who serves which logical node, who belongs to which group, and the configuration that ties it all together.

Deliverables:

1. **Site configuration system**
   - Canonical JSON file on master (single source of truth for topology, identity, defaults, and app pass-through)
   - `POST /api/config/reload` endpoint
   - Per-agent slice computation
   - `ConfigUpdate` SignalR push (master → agent) on reload
   - Agent local cache of its slice for restart resilience
   - `bundles.ensured` mechanism (config-declared bundles that must always exist)
2. **Two-tier identity**
   - `agentId` ↔ `logicalNodeIds` mapping in site config
   - Master-side resolution of `logicalNodeId → agentId`
   - API extended: `POST /api/deploy` accepts `target.type ∈ { Fleet, Agent, LogicalNode, Group, Capability }`
3. **Group membership**
   - `POST /api/membership` endpoint
   - Per-agent `currentGroupId` state
   - Auto-deploy on membership change for Group-scoped bundles
4. **Operator UI**
   - Segments as visual grouping
   - Logical nodes shown per agent
   - Capabilities, current group, and any topology data from site config visible

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Relay agents as data-plane HTTP servers within segments | Phase 5 |
| Cooperative safe-window activation | Phase 6 |
| Chunked transfer / huge file resume | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit, rollback automation | Phase 9 |
| Auto-deploy on publish, fleet sync window | Phase 10 |
| Garbage collection | Phase 11 |

Site config in Phase 3 declares segments and identifies which agent in each segment is the relay. The *relay role* is described and persisted — but **relays in Phase 3 still serve no traffic**. The master remains the only data-plane source. Phase 5 lights up the data-plane HTTP role on relays.

`operational` fields like `fleetSyncWindow`, `diskWatermarkPercent`, `sessionQueueDepth`, and `agentRetention` exist in the config schema for forward compatibility but are not yet consumed in Phase 3.

### 1.3 Definition of Done

After Phase 3 an operator can:

- Edit `site-config.json` on the master, call `POST /api/config/reload`, and see every affected agent receive its updated slice within seconds
- Issue a deploy targeting logical nodes (`target.type: "LogicalNode"`) and see the master resolve to the correct agents
- Issue a deploy targeting a capability (`target.type: "Capability"`) and have it land on every agent that declares that capability in config
- Call `POST /api/membership` to put an agent in a group; for any Group-scoped bundle the agent is missing, the master creates Pending intents automatically
- See the fleet on the operator UI organised by segment, with logical nodes, capabilities, and group membership visible per agent

---

## 2. Site Configuration System

### 2.1 File Location and Format

A single JSON file on the master.

- Default path: `C:\ProgramData\SyncMaster\site-config.json`
- Override via `appsettings.json`:
  ```json
  { "SiteConfig": { "Path": "D:/conf/site-config.json" } }
  ```
- UTF-8, no BOM; LF line endings preferred but CRLF accepted
- Hot-reloadable via `POST /api/config/reload`

The master does not watch the file for changes — reload is explicit. This matches the operator-driven model (file edit, then API call to reload) and avoids partial-read races during a multi-line edit.

### 2.2 Schema

```json
{
  "schemaVersion": 1,
  "topology": {
    "master":   { "agentId": "MASTER-01", "dataPlaneUrl": "http://10.0.0.1:8080" },
    "nas":      { "uncPath": "\\\\nas\\sync", "localPath": "D:/sync" },
    "segments": [
      { "segmentId": "seg-A", "relayAgentId": "REL-A1", "description": "Primary lab" },
      { "segmentId": "seg-B", "relayAgentId": "REL-B1", "description": "East annex" }
    ],
    "agents": [
      { "agentId": "MASTER-01", "hostname": "master.local", "segmentId": "seg-A",
        "capabilities": [], "isRelay": false, "isMaster": true, "logicalNodeIds": [] },
      { "agentId": "REL-A1",   "hostname": "relay-a.local", "segmentId": "seg-A",
        "capabilities": ["relay"], "isRelay": true,  "logicalNodeIds": [] },
      { "agentId": "SIM-03",   "hostname": "sim03.local",  "segmentId": "seg-A",
        "capabilities": ["render", "physics"], "isRelay": false, "logicalNodeIds": [42, 43] },
      { "agentId": "SIM-04",   "hostname": "sim04.local",  "segmentId": "seg-B",
        "capabilities": ["render"], "isRelay": false, "logicalNodeIds": [44] }
    ]
  },
  "bundles": {
    "ensured": [
      {
        "bundleId":       "GlobalAITables",
        "dataCategory":   "Dataset",
        "defaultScope":   { "type": "Fleet" },
        "activationMode": "atomic-directory-swap",
        "retentionCount": 5,
        "staleAfter":     "24h",
        "chunkSize":      "64MB"
      }
    ]
  },
  "categoryDefaults": {
    "RuntimeAsset":    { "chunkSize": "64MB", "verifyMode": "ChunkHash", "staleAfter": "24h" },
    "ChunkedHugeFile": { "chunkSize": "64MB", "verifyMode": "ChunkHash", "staleAfter": "24h" },
    "Config":          { "verifyMode": "FullHash", "staleAfter": "1h" },
    "Dataset":         { "verifyMode": "FullHash", "staleAfter": "12h" },
    "Recording":       { "chunkSize": "64MB", "compressionLevel": "Optimal" }
  },
  "operational": {
    "fleetSyncWindow":     "01:00-05:00",
    "diskWatermarkPercent": 10,
    "sessionQueueDepth":    5,
    "agentRetention": {
      "bundles":    { "keepActiveAndPrevious": true, "keepLastN": 2 },
      "recordings": { "keepLastNSessions": 5 }
    }
  },
  "appSettings": {
    "_comment": "Opaque pass-through to consuming app via the agent",
    "renderQuality": "high",
    "physicsTimestep": "0.016"
  }
}
```

### 2.3 Field Reference

**`topology.master`** — declares which `agentId` is the master agent and the URL relays/nodes use for the data plane.

**`topology.nas`** — both `uncPath` and `localPath` may be set:
- If `localPath` is set and resolves to an existing directory on the master machine, the master uses local filesystem access (no SMB).
- Otherwise the master uses `uncPath` via SMB.
- The master may use both: `localPath` for itself, `uncPath` exposed to other tooling (like the publish CLI on a separate build machine).

**`topology.segments[]`** — one entry per network segment. `relayAgentId` must match an agent's `agentId`. In Phase 3 this is recorded but not yet used for traffic routing.

**`topology.agents[]`** — every machine in the system, including the master and relays.

| Field | Type | Notes |
|---|---|---|
| `agentId` | string | Unique. Must match the agent's bootstrap config. |
| `hostname` | string | Informational; not used for connectivity. |
| `segmentId` | string | Must reference `segments[].segmentId`. |
| `capabilities` | string[] | Free-form labels. Used for capability-scoped targeting. Empty array is valid. |
| `isRelay` | bool | If true, this agent is the relay for its segment. Phase 5 activates the role. |
| `isMaster` | bool | If true, this agent is co-located with the master process. Affects NAS access optimization. Defaults to false. |
| `logicalNodeIds` | int[] | Integer IDs the consuming app uses on this machine. Empty for master/relay machines. |

**`bundles.ensured[]`** — bundles guaranteed to exist after every config reload. Same shape as the body of `POST /api/bundles`. See §2.5 for behaviour.

**`categoryDefaults`** — per-data-category defaults applied when a bundle definition omits the corresponding field. The master fills in missing values when registering a bundle. Existing registrations are not retroactively rewritten.

**`operational`** — reserved for later phases. Master validates the schema but does not consume these fields in Phase 3.

**`appSettings`** — free-form object. Forwarded to every agent's slice verbatim. The agent forwards it to the consuming app via the local IPC channel between agent and app (which is itself a separate, out-of-band concern — Phase 3 just makes the data available to the agent process).

### 2.4 Validation Rules

Master validates on load and on reload. On reload, validation runs before any state change. Old config remains in effect if new config is invalid.

| Rule | Failure mode |
|---|---|
| `schemaVersion == 1` | 400, "Unsupported schemaVersion" |
| All `agentId` values unique | 400, lists duplicates |
| All `logicalNodeId` values unique across all agents | 400, lists duplicates |
| Every `agents[].segmentId` references a defined segment | 400, lists missing |
| Every `segments[].relayAgentId` references an existing `agentId` with `isRelay: true` | 400, lists mismatches |
| Exactly one agent has `isMaster: true`, and it matches `topology.master.agentId` | 400 |
| `bundles.ensured[].bundleId` follows filename safety rules (§2.6 of Phase 1 design) | 400 |
| `categoryDefaults` keys are valid data categories | 400, lists invalid |
| Durations parse (`"24h"`, `"1h"`, `"30m"`) | 400 |
| Sizes parse (`"64MB"`, `"1GB"`) | 400 |

A non-blocking warning is written to the operator message queue for each of:
- Capabilities referenced by registered bundles (via `defaultScope.capabilityFilter`) that no agent declares
- Connected agents whose `agentId` is not present in `topology.agents[]`

### 2.5 `bundles.ensured[]` Semantics

On every successful reload:

1. For each `ensured` entry, check the bundle registry.
2. If the bundle does **not** exist: register it using the entry. Operator message queue gets an `info` message: "Bundle X auto-registered from site config."
3. If the bundle **does** exist with byte-identical shape: no action.
4. If the bundle exists with a *different* shape: log to operator message queue as a `warning`; **do not** modify the existing registration. The operator must resolve via `PUT /api/bundles/{bundleId}` or by editing the config to match.

Removing an entry from `ensured[]` does **not** remove the bundle from the registry. Deletion is explicit via `DELETE /api/bundles/{bundleId}`.

### 2.6 Bootstrap: First Run With Empty Config

If `site-config.json` is missing on master startup:

- Master logs: "site-config.json not found; running with empty topology"
- All agents that connect are accepted; each gets an empty slice (no segment, no capabilities, no logical nodes)
- Deployment by `agentId` or `Fleet` works
- Deployment by `LogicalNode`, `Group`, or `Capability` returns 404 (unable to resolve)
- Operator UI shows an "Unassigned" pseudo-segment containing the connected agents
- Operator message queue carries a `warning`: "No site config loaded; topology features disabled."

Operator creates the file and calls `POST /api/config/reload` to bring topology online.

### 2.7 Reload Flow

```
POST /api/config/reload
  ├─ read file from configured path
  ├─ parse JSON
  ├─ validate schema (§2.4)
  │     fail → 400, body lists errors; old config still in effect
  ├─ apply bundles.ensured (§2.5)
  ├─ compute new slices for all agents
  ├─ diff old slices vs new slices
  ├─ atomic swap: in-memory SiteConfig replaced
  ├─ for each agent with changed slice:
  │     if online: SignalR ConfigUpdate(agentSlice)
  │     if offline: change will be delivered on next Register
  ├─ trigger immediate state snapshot
  └─ 200 with diff summary
```

Atomicity: the in-memory `SiteConfig` reference is replaced under a single lock. Slice computations and ConfigUpdate sends happen after the swap. Concurrent reads during the swap see either the old or the new value — never a partial.

### 2.8 Per-Agent Slice

The slice sent to each agent. Computed from the canonical config:

```json
{
  "agentId":        "SIM-03",
  "segmentId":      "seg-A",
  "isRelay":        false,
  "isMaster":       false,
  "capabilities":   ["render", "physics"],
  "logicalNodeIds": [42, 43],
  "dataSource": {
    "kind":         "Master",
    "url":          "http://master.local:8080"
  },
  "appDataRoot":    "C:\\AppData",
  "categoryDefaults": {
    "RuntimeAsset":    { "chunkSize": "64MB", "verifyMode": "ChunkHash", "staleAfter": "24h" },
    "Config":          { "verifyMode": "FullHash", "staleAfter": "1h" }
  },
  "ensuredBundles": [
    { "bundleId": "GlobalAITables", "dataCategory": "Dataset" }
  ],
  "appSettings": {
    "renderQuality":   "high",
    "physicsTimestep": "0.016"
  },
  "configVersion":  "2026-05-17T12:00:00Z"
}
```

`dataSource.kind` is always `"Master"` in Phase 3. In Phase 5 it becomes `"Relay"` with the relay's URL when the agent should pull from its segment relay. The field name `kind` matches the canonical `DataSource` record defined in Phase 5 system design §9.1 (`public sealed record DataSource(string Kind, string Url, string? RelayAgentId)`).

`configVersion` is the slice's source timestamp — used by agents to detect "I'm running on a stale slice" if the local cache and master's reply diverge after reconnect.

The slice deliberately omits `master.dataPlaneUrl` and `topology` — agents need only what's relevant to themselves. The master URL is in agent bootstrap config; the data-plane URL is derived from it (or replaced by the relay URL in Phase 5).

`appDataRoot` is currently fixed in agent bootstrap config (`agent.json`). It is *not* in site config; tell me if you'd want to move it.

### 2.9 Slice Caching On Agent

Agent persists its current slice locally:

- Path: `{DataRoot}/agent-config-cache.json`
- Atomic write (temp + rename)
- Written whenever a `ConfigUpdate` or `Register` response delivers a new slice
- Read on agent startup, before connecting to master
- The cache lets the agent run for restart if the master is briefly unavailable on cold start (e.g. ordering during reboot of the whole rack); see §10.2 for behavior when cache and master eventually disagree

---

## 3. Two-Tier Identity

### 3.1 Identity Model

- `agentId` — the machine/process identity. SignalR client identity. One per computer.
- `logicalNodeId` — the integer the consuming application uses. Many per agent.

Mapping lives in `topology.agents[].logicalNodeIds`. Master holds the inverse map `logicalNodeId → agentId` in memory; it is rebuilt on every config reload.

### 3.2 Resolution Rules

- A single `logicalNodeId` belongs to exactly one `agentId`. Enforced by validation.
- Multiple `logicalNodeId`s may map to the same `agentId`.
- An `agentId` with zero `logicalNodeIds` is valid (e.g. master, relay, non-simulating utility machines).

### 3.3 API Resolution

The API spec already documents this; Phase 3 implements it.

**`POST /api/deploy` with `target.type == "LogicalNode"`:**

```json
{
  "intentId":  "...",
  "bundleId":  "TerrainTextures",
  "version":   "v42",
  "target":    { "type": "LogicalNode", "logicalNodeIds": [42, 43, 44] },
  "priority":  "Normal"
}
```

Resolution:
1. Each `logicalNodeId` resolves to its `agentId` via the mapping.
2. The resulting agent set is deduplicated. `[42, 43]` both mapping to `SIM-03` becomes `{SIM-03}`.
3. One sub-intent per unique resolved `agentId`. Each sub-intent records `appliesToLogicalNodes: [42, 43]` for traceability.
4. If any `logicalNodeId` is unknown, the entire deploy fails with 404 — body lists which ids didn't resolve. No sub-intents created. Caller fixes the request and retries.

**`POST /api/membership` accepts either `agentId` or `logicalNodeId`:**

If `logicalNodeId` given, master resolves to `agentId`. If both given and inconsistent, 400. Membership is stored per `agentId`.

**Status responses include both identities:**

```json
{
  "agentId":         "SIM-03",
  "logicalNodeIds":  [42, 43],
  "presence":        "Online",
  ...
}
```

### 3.4 Safe-Window Resolution (Forward Reference)

`POST /api/safe-window` accepts a `logicalNodeId`. The master resolves to its `agentId`, then ANDs the safe-window flags across **all** logical nodes mapped to that agent before sending `SignalSafeWindow` to the agent. Phase 6 implements this fully; Phase 3 lays the resolution groundwork.

---

## 4. Group Membership

### 4.1 Model

- Each agent has at most one `currentGroupId` (nullable).
- Groups are identified by free-form string `groupId`.
- The master holds membership in memory and snapshots it.
- Membership changes trigger `DesiredState` recomputation for the affected agent.

### 4.2 `POST /api/membership`

Body:

```json
{
  "agentId":       "SIM-03",         // or logicalNodeId
  "logicalNodeId": 42,                // resolves to agentId
  "groupId":       "session-2026-05-17-A"
}
```

To clear membership: `"groupId": null`.

Response (`200 OK`):

```json
{
  "agentId":          "SIM-03",
  "previousGroupId":  null,
  "currentGroupId":   "session-2026-05-17-A",
  "triggeredIntents": ["aaaa-...", "bbbb-..."]
}
```

`triggeredIntents` lists intents created by `DesiredState` recomputation in response to this membership change.

Errors:
- `404` — unknown agent or logical node
- `400` — both `agentId` and `logicalNodeId` provided and inconsistent
- `409` — agent is already in another group; body lists current group
  - Caller must clear first (`{"groupId": null}`) before joining a new one

### 4.2.1 `GET /api/membership/agents`

List the agents currently in a specified group.

```
GET /api/membership/agents?groupId=session-2026-05-17-A
```

Response (`200 OK`):

```json
{
  "groupId": "session-2026-05-17-A",
  "agents":  ["SIM-01", "SIM-02", "SIM-04"]
}
```

`agents[]` lists agent IDs whose `currentGroupId` matches the query parameter, ordered by `agentId` ascending. The list is computed from in-memory fleet state — cheap, no NAS read.

Query semantics:
- `groupId` is required.
- An empty group returns `{ "groupId": "...", "agents": [] }`, not 404.
- Omitting `groupId` or passing an empty value returns `400 Bad Request`.

This is the inverse of `POST /api/membership`: where the latter sets one agent's group, this query lists all agents in one group. Both endpoints view the same underlying state.

### 4.3 Auto-Deploy Logic

When an agent's `currentGroupId` becomes `G`:

```
for each bundle B in registry:
  if B.defaultScope.type == "Group" and B.defaultScope.groupId == G:
    latest = B.latestPublishedVersion
    if latest is null: continue                  // no published version yet
    if agent.activeVersionOf(B) != latest:
      create Intent(Deploy, agentId, B.bundleId, latest)
```

This is the **only** automatic-deploy trigger in Phase 3. New publishes do **not** auto-deploy in this phase — that lands in Phase 10 with the fleet sync scheduler.

When `currentGroupId` becomes `null`:
- No automatic cleanup of bundles. Anything currently Active stays Active.
- Phase 11 GC eventually evicts unreferenced versions if disk pressure warrants.

### 4.4 Conflict Policy

Two simultaneous membership requests for the same agent: the master serializes via a per-agent lock. The first wins; the second sees the post-first state and either succeeds (clearing then setting) or fails (already in another group).

The session manager calling this endpoint is expected to clear before re-joining; the system does not auto-clear.

---

## 5. SignalR Hub Additions

### 5.1 New Method: `ConfigUpdate` (Master → Agent)

```csharp
public sealed record ConfigUpdateMessage(
    AgentSlice Slice,
    string ConfigVersion);
```

Sent on:
- A reload that produced a changed slice for this agent
- The first `Register` after master startup (if slice has changed since cache)

Agent behaviour:
- Apply slice to in-memory state
- Atomically write to `agent-config-cache.json`
- Forward `appSettings` to the consuming app via the local IPC channel (out of scope here)
- If `categoryDefaults` changed mid-operation: in-flight intents continue with the values they were dispatched with; new intents use updated values

The agent does **not** acknowledge `ConfigUpdate` with a separate hub method. The next `ReportStatus` from the agent carries an implicit "I've applied configVersion X" via an additional field:

```csharp
public sealed record StatusReport(
    string BundleId,
    BundleState State,
    string? Version,
    int? ProgressPct,
    string? ErrorDetail,
    string? AppliedConfigVersion);     // new in Phase 3
```

Master uses `AppliedConfigVersion` to track which agents have caught up to which config version. Reported on the UI.

### 5.2 Updated Method: `Register` Response

`RegisterResponse` gains a slice field:

```csharp
public sealed record RegisterResponse(
    string AssignedAgentId,
    DateTimeOffset ServerTime,
    AgentSlice Slice,                              // new
    IReadOnlyList<Command> ReplayedCommands);
```

The slice in the response is authoritative — overrides whatever the agent had cached. The agent immediately writes it to `agent-config-cache.json`.

---

## 6. REST Endpoints Added in Phase 3

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/api/config/reload` | Reload site config |
| `GET` | `/api/config` | Return the canonical config (for inspection) |
| `POST` | `/api/membership` | Set or clear group membership |
| `GET` | `/api/membership/agents?groupId=...` | List agents in a group |
| `GET` | `/api/groups` | List currently populated groups and members |
| `POST` | `/api/bundles/rescan` | Re-scan NAS for newly-published bundle versions |

Existing endpoints extended:
- `POST /api/deploy` — `target.type` now supports `LogicalNode`, `Group`, `Capability`
- `GET /api/status` — agent objects include `logicalNodeIds`, `capabilities`, `segmentId`, `currentGroupId`, `appliedConfigVersion`
- `GET /api/status/{agentId}` — same additions

`POST /api/bundles/rescan` is the formalized mechanism for making bundle versions published since master startup (or since the last config reload) visible to the master. The master scans `{NasRoot}/bundles/` for `latest.json` files newer than its in-memory registry's view and updates accordingly:

```
POST /api/bundles/rescan

200 OK
{
  "rescannedAt":    "2026-05-17T12:00:00Z",
  "bundlesScanned": 12,
  "versionsAdded":  3,
  "newVersions": [
    { "bundleId": "Cfg-A", "version": "v17", "publishedAt": "..." },
    { "bundleId": "Cfg-B", "version": "v3",  "publishedAt": "..." },
    { "bundleId": "RA-Q",  "version": "v9",  "publishedAt": "..." }
  ]
}
```

This is idempotent. Calling it when nothing has changed returns `versionsAdded: 0`. The endpoint is operator-callable (typically wired to a UI button) and is also invoked automatically by the test framework after publishing a bundle.

`GET /api/config` returns the canonical config as currently loaded — useful for verifying what the master is actually using vs what's on disk:

```json
{
  "configVersion":  "2026-05-17T12:00:00Z",
  "loadedFrom":     "C:\\ProgramData\\SyncMaster\\site-config.json",
  "config": { /* full schema */ }
}
```

`GET /api/groups` shows live membership:

```json
{
  "groups": [
    {
      "groupId": "session-2026-05-17-A",
      "memberAgents": [
        { "agentId": "SIM-03", "logicalNodeIds": [42, 43] },
        { "agentId": "SIM-04", "logicalNodeIds": [44] }
      ]
    }
  ]
}
```

---

## 7. Persistence Updates

### 7.1 Master Snapshot Additions

`master-state.json` gains:

```json
{
  "schemaVersion": 2,                          // bumped from Phase 2's 1
  "snapshotAt":    "...",
  "bundles":          [ ... ],
  "publishedVersions":[ ... ],
  "intents":          [ ... ],
  "messages":         [ ... ],
  "membership": [
    { "agentId": "SIM-03", "currentGroupId": "session-A", "since": "2026-05-17T10:00:00Z" }
  ]
}
```

`SiteConfig` is **not** snapshotted — it lives in its own file (`site-config.json`) and is reloaded on startup by reading that file. If the file is missing on startup, master starts with empty topology (§2.6).

Migration from Phase 2's `schemaVersion: 1`: master detects, treats `membership` as empty, writes back as v2 at next snapshot.

### 7.2 Agent Local Files

In addition to Phase 2's `agent.db`, `manifests/`, `staging/`, `versions/`, `active/`:

- `agent-config-cache.json` — last received slice, written atomically.

`agent.json` (bootstrap, set at install time) shrinks to the minimum:

```json
{
  "AgentId":    "SIM-03",                       // optional; defaults to hostname
  "MasterUrl":  "http://master.local:8080",
  "DataRoot":   "C:\\ProgramData\\SyncAgent",
  "AppDataRoot": "C:\\AppData"
}
```

Capabilities, segment assignment, logical nodes, category defaults, and app settings come from the slice. The agent's local config has only what it needs to connect.

---

## 8. Targeting Resolution

Full resolution logic for every `target.type` value:

| `target.type` | Resolution to agent set |
|---|---|
| `Fleet` | Every `agentId` in `topology.agents[]` minus `isMaster: true` and `isRelay: true` agents (these don't run app workloads in Phase 3) |
| `Agent` | `target.agentIds` directly. Each must exist in `topology.agents[]` or be a currently-connected agent (the "Unassigned" pseudo-segment case from §2.6). 404 if any missing. |
| `LogicalNode` | Map each `target.logicalNodeIds[]` to its `agentId` via the master's mapping. Deduplicate. 404 if any missing. |
| `Group` | All agents whose `currentGroupId == target.groupId`. Empty set is valid (no error). |
| `Capability` | All agents where `target.capabilityFilter ∈ agent.capabilities`. Empty set is valid. |

After resolution, the deploy creates one sub-intent per unique agent. Each sub-intent's body records `appliesToLogicalNodes` (or `appliesToGroup`, etc.) for traceability.

`Fleet` excludes `isRelay` and `isMaster` agents because they don't run the consuming app and shouldn't receive runtime asset / config deployments. They can still be targeted explicitly by `Agent` if needed.

---

## 9. Operator UI Updates

Phase 2's flat agent table becomes a segment-grouped view. Same polling-every-5s approach.

### 9.1 Page Structure

```
┌────────────────────────────────────────────────────────────────────────┐
│ SyncMaster · Fleet                                  [Updated 12:00:05] │
│                                                                        │
│ Config: 2026-05-17T12:00:00Z  loaded from C:\ProgramData\...           │
│                                                                        │
│ ▼ Segment seg-A — Primary lab — relay REL-A1                          │
│   Agent          Presence  Logical Nodes  Capabilities    Group       │
│   MASTER-01      Online    —              —               —           │
│   REL-A1         Online    —              relay           —           │
│   SIM-03         Online    42, 43         render,physics  session-A   │
│      └── Bundles: TerrainTextures:Active@v42, AITables:Transferring  │
│                                                                        │
│ ▼ Segment seg-B — East annex — relay REL-B1                          │
│   ...                                                                  │
│                                                                        │
│ ▼ Unassigned (3 agents)                                                │
│   ...                                                                  │
│                                                                        │
│ Groups                                                                 │
│   session-2026-05-17-A:  SIM-03, SIM-04                                │
│                                                                        │
│ Recent Intents                                                         │
│   ...                                                                  │
│                                                                        │
│ Messages                                                               │
│   warning: bundle GlobalAITables shape mismatch with config            │
│   info:    bundle GlobalAITables auto-registered from site config      │
└────────────────────────────────────────────────────────────────────────┘
```

Still HTML + vanilla JS polling `GET /api/status` plus `GET /api/groups` and `GET /api/config`. Three parallel fetches every 5 seconds; results rendered.

### 9.2 Read-Only

Still no controls in the UI. Cancel-intent, deploy, and membership remain operator-issued through curl or a script. Adding interactive controls is deferred to a later phase (or to a separate operator-tool project).

---

## 10. Code Sketches

### 10.1 Site Config Loader

```csharp
public interface ISiteConfigStore
{
    SiteConfig Current { get; }
    AgentSlice ComputeSlice(string agentId);
    Task<ReloadResult> ReloadAsync(CancellationToken ct);
    event EventHandler<ConfigChangedEventArgs>? Changed;
}

public sealed class SiteConfigStore : ISiteConfigStore
{
    private readonly string _path;
    private readonly ILogger<SiteConfigStore> _log;
    private readonly IBundleRegistry _registry;
    private readonly IOperatorMessageQueue _messages;
    private SiteConfig _current = SiteConfig.Empty;
    private readonly object _swapLock = new();

    public SiteConfig Current => Volatile.Read(ref _current);

    public async Task<ReloadResult> ReloadAsync(CancellationToken ct)
    {
        if (!File.Exists(_path))
            return new ReloadResult(success: true, configVersion: _current.ConfigVersion, isEmpty: true);

        var bytes = await File.ReadAllBytesAsync(_path, ct);
        SiteConfig newConfig;
        try
        {
            newConfig = SiteConfigSerializer.Deserialize(bytes);
        }
        catch (JsonException ex)
        {
            return ReloadResult.Failure($"JSON parse error: {ex.Message}");
        }

        var validation = SiteConfigValidator.Validate(newConfig);
        if (!validation.IsValid)
            return ReloadResult.Failure(validation.Errors);

        // Apply ensured bundles BEFORE swap — failures should not change config state
        foreach (var entry in newConfig.Bundles.Ensured)
        {
            await ApplyEnsuredAsync(entry, ct);
        }

        SiteConfig old;
        lock (_swapLock)
        {
            old = _current;
            _current = newConfig with { ConfigVersion = DateTimeOffset.UtcNow };
        }

        var diff = SiteConfigDiff.Compute(old, _current);
        Changed?.Invoke(this, new ConfigChangedEventArgs(diff));

        _log.LogInformation("Site config reloaded. {Diff}", diff.Summary);
        return new ReloadResult(success: true, configVersion: _current.ConfigVersion, diff: diff);
    }

    public AgentSlice ComputeSlice(string agentId)
    {
        var cfg = Current;
        var agent = cfg.Topology.Agents.FirstOrDefault(a => a.AgentId == agentId);
        if (agent is null)
            return AgentSlice.Empty(agentId, cfg.ConfigVersion);

        return new AgentSlice
        {
            AgentId        = agent.AgentId,
            SegmentId      = agent.SegmentId,
            IsRelay        = agent.IsRelay,
            IsMaster       = agent.IsMaster,
            Capabilities   = agent.Capabilities,
            LogicalNodeIds = agent.LogicalNodeIds,
            DataSource     = new DataSource("Master", cfg.Topology.Master.DataPlaneUrl),
            CategoryDefaults = cfg.CategoryDefaults,
            EnsuredBundles = cfg.Bundles.Ensured
                .Select(e => new EnsuredBundleHint(e.BundleId, e.DataCategory))
                .ToList(),
            AppSettings    = cfg.AppSettings,
            ConfigVersion  = cfg.ConfigVersion
        };
    }

    private async Task ApplyEnsuredAsync(BundleDefinition entry, CancellationToken ct)
    {
        var existing = await _registry.GetAsync(entry.BundleId, ct);
        if (existing is null)
        {
            await _registry.RegisterAsync(entry, ct);
            _messages.Enqueue(OperatorMessage.Info(
                "Bundle auto-registered from site config",
                $"Bundle {entry.BundleId} auto-registered from ensured list."));
        }
        else if (!BundleDefinitionComparer.ShapeEqual(existing, entry))
        {
            _messages.Enqueue(OperatorMessage.Warning(
                "ensured bundle shape mismatch",
                $"Bundle {entry.BundleId} is in ensured list with a different shape than the registry. Resolve via PUT /api/bundles/{entry.BundleId} or align the config."));
        }
    }
}
```

### 10.2 Identity Resolver

```csharp
public interface IIdentityResolver
{
    string? ResolveAgentId(int logicalNodeId);
    IReadOnlyList<int> GetLogicalNodes(string agentId);
    AgentResolutionResult ResolveTarget(DeployTarget target);
}

public sealed class IdentityResolver : IIdentityResolver
{
    private readonly ISiteConfigStore _config;
    private readonly IFleetState _fleet;

    public string? ResolveAgentId(int logicalNodeId)
    {
        var cfg = _config.Current;
        foreach (var a in cfg.Topology.Agents)
            if (a.LogicalNodeIds.Contains(logicalNodeId))
                return a.AgentId;
        return null;
    }

    public AgentResolutionResult ResolveTarget(DeployTarget target)
    {
        var cfg = _config.Current;
        return target.Type switch
        {
            DeployTargetType.Fleet =>
                Success(cfg.Topology.Agents
                    .Where(a => !a.IsMaster && !a.IsRelay)
                    .Select(a => a.AgentId)),

            DeployTargetType.Agent =>
                ResolveAgents(target.AgentIds, cfg),

            DeployTargetType.LogicalNode =>
                ResolveLogicalNodes(target.LogicalNodeIds, cfg),

            DeployTargetType.Group =>
                Success(_fleet.GetAgentsInGroup(target.GroupId)),

            DeployTargetType.Capability =>
                Success(cfg.Topology.Agents
                    .Where(a => a.Capabilities.Contains(target.CapabilityFilter))
                    .Select(a => a.AgentId)),

            _ => AgentResolutionResult.BadRequest($"Unknown target type {target.Type}")
        };
    }

    private AgentResolutionResult ResolveLogicalNodes(IReadOnlyList<int> ids, SiteConfig cfg)
    {
        var resolved = new HashSet<string>();
        var missing = new List<int>();
        foreach (var id in ids)
        {
            var agentId = ResolveAgentId(id);
            if (agentId is null) missing.Add(id);
            else resolved.Add(agentId);
        }
        return missing.Count > 0
            ? AgentResolutionResult.NotFound($"Unknown logicalNodeIds: {string.Join(',', missing)}")
            : AgentResolutionResult.Success(resolved);
    }
}
```

### 10.3 Membership Service

```csharp
public sealed class MembershipService
{
    private readonly IFleetState _fleet;
    private readonly IIdentityResolver _resolver;
    private readonly IBundleRegistry _registry;
    private readonly IIntentRepository _intents;
    private readonly IIntentDispatcher _dispatcher;
    private readonly ISnapshotWriter _snapshot;

    public async Task<MembershipResult> SetMembershipAsync(MembershipRequest req, CancellationToken ct)
    {
        var agentId = req.AgentId ?? _resolver.ResolveAgentId(req.LogicalNodeId!.Value);
        if (agentId is null) throw new NotFoundException("Unknown agent or logical node");

        using var _ = await _fleet.LockAgentAsync(agentId, ct);

        var current = _fleet.GetCurrentGroup(agentId);

        if (req.GroupId is not null && current is not null && current != req.GroupId)
            throw new ConflictException($"Agent {agentId} currently in group {current}");

        _fleet.SetCurrentGroup(agentId, req.GroupId);

        var triggered = new List<string>();
        if (req.GroupId is not null)
        {
            var bundlesForGroup = await _registry.GetBundlesForGroupAsync(req.GroupId, ct);
            var agentState = _fleet.GetAgent(agentId);

            foreach (var bundle in bundlesForGroup)
            {
                var latest = await _registry.GetLatestVersionAsync(bundle.BundleId, ct);
                if (latest is null) continue;

                var activeOnAgent = agentState.GetActiveVersion(bundle.BundleId);
                if (activeOnAgent == latest.Version) continue;

                var intent = await _intents.CreateAsync(IntentRequest.Deploy(
                    agentId, bundle.BundleId, latest.Version,
                    appliesToGroup: req.GroupId), ct);
                triggered.Add(intent.IntentId);
                await _dispatcher.DispatchAsync(intent, ct);
            }
        }

        _snapshot.MarkDirty();

        return new MembershipResult(agentId, current, req.GroupId, triggered);
    }
}
```

### 10.4 Hub Method Wiring

```csharp
public sealed class SyncHub : Hub
{
    // ... fields from Phase 2 ...
    private readonly ISiteConfigStore _config;

    public async Task<RegisterResponse> Register(RegisterRequest req)
    {
        // ... Phase 2 registration logic ...

        var slice = _config.ComputeSlice(req.AgentId);
        var pending = await _intents.GetPendingForAgentAsync(req.AgentId, Context.ConnectionAborted);
        var replay  = pending.Select(i => i.ToCommand()).ToList();

        return new RegisterResponse(req.AgentId, DateTimeOffset.UtcNow, slice, replay);
    }
}

// Wiring: subscribe to ISiteConfigStore.Changed to fan out ConfigUpdate
public sealed class ConfigPushService : BackgroundService
{
    private readonly ISiteConfigStore _config;
    private readonly IHubContext<SyncHub> _hub;
    private readonly IFleetState _fleet;

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _config.Changed += async (sender, args) =>
        {
            foreach (var agentId in args.Diff.AgentsWithChangedSlices)
            {
                var connId = _fleet.GetConnectionId(agentId);
                if (connId is null) continue;
                var slice = _config.ComputeSlice(agentId);
                await _hub.Clients.Client(connId)
                    .SendAsync("ConfigUpdate",
                        new ConfigUpdateMessage(slice, _config.Current.ConfigVersion.ToString("O")),
                        CancellationToken.None);
            }
        };
        return Task.CompletedTask;
    }
}
```

### 10.5 Agent Slice Application

```csharp
public sealed class AgentSliceManager
{
    private readonly string _cachePath;
    private readonly ILogger<AgentSliceManager> _log;
    private AgentSlice _current = AgentSlice.Empty();

    public AgentSlice Current => Volatile.Read(ref _current);

    public AgentSlice LoadFromCache()
    {
        if (!File.Exists(_cachePath)) return _current;
        try
        {
            _current = JsonSerializer.Deserialize<AgentSlice>(File.ReadAllBytes(_cachePath))!;
            _log.LogInformation("Loaded slice from cache, configVersion={V}", _current.ConfigVersion);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to load slice cache; starting with empty");
        }
        return _current;
    }

    public async Task ApplyAsync(AgentSlice slice, CancellationToken ct)
    {
        Volatile.Write(ref _current, slice);
        var tmp = _cachePath + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(slice);
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, _cachePath, overwrite: true);
        _log.LogInformation("Applied new slice configVersion={V}", slice.ConfigVersion);

        // Forward appSettings to the consuming app (local IPC, out of scope here)
    }
}
```

### 10.6 Hub Methods on Agent Side

```csharp
public sealed class HubProxy
{
    // ... Phase 2 setup ...

    public HubProxy(...)
    {
        // ... Phase 2 ...

        _conn.On<ConfigUpdateMessage>("ConfigUpdate", async msg =>
        {
            await _sliceManager.ApplyAsync(msg.Slice, CancellationToken.None);
        });
    }

    public async Task ReportStatusAsync(string bundleId, BundleState state, string? version, int? pct = null)
    {
        await _conn.InvokeAsync("ReportStatus", new StatusReport(
            BundleId: bundleId, State: state, Version: version, ProgressPct: pct,
            ErrorDetail: null, AppliedConfigVersion: _sliceManager.Current.ConfigVersion));
    }
}
```

---

## 11. Acceptance Tests

### 11.1 Site Config

| Test | Pass condition |
|---|---|
| Reload with valid config that adds a new agent | New agent visible in `GET /api/config`; if connected, receives slice via ConfigUpdate |
| Reload with invalid JSON | 400; old config still in effect; verify `GET /api/config` unchanged |
| Reload with duplicate `agentId` | 400; specific error in body |
| Reload with `logicalNodeId` mapped to two agents | 400 |
| Reload that adds an ensured bundle missing from registry | Bundle auto-registered; info message in queue |
| Reload that adds an ensured bundle with shape conflict | Warning in queue; registry unchanged |
| Reload that removes an agent from config | Connected agent still visible in fleet; warning in queue |
| Master startup with missing site config | Empty topology; agents connect to "Unassigned"; warning in queue |
| Master startup with malformed site config | Master starts with empty topology; error message in queue with details |

### 11.2 Identity Resolution

| Test | Pass condition |
|---|---|
| `POST /api/deploy` with `LogicalNode [42, 43]` both on SIM-03 | One sub-intent for SIM-03 with `appliesToLogicalNodes: [42, 43]` |
| `POST /api/deploy` with unknown `logicalNodeId` | 404; lists the unknown ids; no intents created |
| `POST /api/deploy` with `Capability "render"` | Sub-intents for every agent with `render` capability |
| `POST /api/deploy` with `Capability` matching no agent | 200 with empty `resolvedAgents`; no intents created |
| `POST /api/deploy` with `Fleet` | Excludes master and relay agents |

### 11.3 Membership

| Test | Pass condition |
|---|---|
| Set membership for an agent currently in no group | 200; `currentGroupId` set; auto-deploy intents created for Group-scoped bundles |
| Set membership for an agent already in another group | 409 |
| Clear membership and re-set | Works; intents created on re-set |
| Set membership via `logicalNodeId` | Resolves to agent; behaves same as agent-targeted membership |
| Set membership where the group has no associated bundles | 200 with empty `triggeredIntents` |
| `GET /api/groups` after several memberships | Shows all current groupings |

### 11.4 SignalR `ConfigUpdate`

| Test | Pass condition |
|---|---|
| Online agent, reload changes its slice | Agent receives ConfigUpdate; `agent-config-cache.json` is rewritten; next ReportStatus carries new `AppliedConfigVersion` |
| Offline agent, reload changes its slice | No SignalR message sent; on next connect, Register response carries new slice |
| Reload that does not change agent's slice | No ConfigUpdate sent to that agent |
| Agent restart with valid cached slice and master unreachable | Agent runs on cached slice; reconnects when master available |

### 11.5 Operator UI

| Test | Pass condition |
|---|---|
| Open UI with 3 segments populated | Each segment renders as a section with its agents |
| Agent in an unassigned segment (not in config but connected) | Shows in "Unassigned" pseudo-segment |
| Agent in a group | Group cell shows groupId |
| Bundle in Transferring state | Cell shows state and percent, updates on poll |
| `appliedConfigVersion` divergence between two agents | Both shown with their respective versions |

---

## 12. Implementation Sequence

1. **DTOs for site config**: `SiteConfig`, `AgentSlice`, `ConfigUpdateMessage`, all immutable records. Round-trip JSON tests.
2. **`SiteConfigValidator`**. Cover all rules in §2.4. Tests with malformed inputs.
3. **`SiteConfigStore` — load, validate, hold in memory**. No reload yet. Tests using stub registry.
4. **`POST /api/config/reload`** wired to store. Tests against stub registry and message queue.
5. **`bundles.ensured` application**. Tests for new bundle, existing matching, existing mismatch.
6. **`AgentSlice` computation**. Tests verifying slices contain correct subsets.
7. **`SiteConfigStore.Changed` event + `ConfigPushService`**. Tests that online agents get ConfigUpdate; offline agents don't.
8. **Agent: `AgentSliceManager` with cache**. Tests for cache write/read, atomicity, missing-cache fallback.
9. **Hub `ConfigUpdate` handler on agent**. Tests against a stub master.
10. **`Register` response carrying slice**. Tests for first-connect, reconnect with stale cache, etc.
11. **`IdentityResolver`**. Tests for all five target types.
12. **`POST /api/deploy` extended targets**. Integration tests for each target type.
13. **`MembershipService`**. Tests for set, clear, conflict, auto-deploy.
14. **`POST /api/membership`** wired to service. HTTP-level tests.
15. **`GET /api/groups`** and `GET /api/config`. Smoke tests.
16. **Operator UI updates**. Segment grouping, group panel, applied config version display.
17. **End-to-end Phase 3 acceptance tests** (§11).

After step 17, Phase 3 is complete. Phase 4 introduces the real `DirectHttp` transfer engine and the master's pull cache on top of this topology.

---

## 13. Open Questions for Implementation

A few decisions that should be made before Phase 3 coding starts:

- **`appDataRoot` location**: currently in agent bootstrap (`agent.json`). Tell me if you'd want to move it into site config so the operator can override per-agent. My default is to keep it in bootstrap — it's machine-specific and rarely changes.

- **Slice push timing under heavy reload**: when a reload changes 100 agents' slices, the master sends 100 ConfigUpdate messages. SignalR handles fan-out, but tell me if you want any rate limiting or batching. My default: send all at once; SignalR's per-connection queue handles backpressure.

- **`isRelay` and `isMaster` exclusion from `Fleet` target**: I've defined `Fleet` to exclude them. If you have a use case for fleet-wide deploys that *include* utility machines (operator may want `GlobalAITables` everywhere), this is wrong. Alternative: include them by default; let `target.exclude` filter. Confirm.

- **`Group` target with no matching agents**: I've defined as success-with-empty-result, not 404. The session manager creating a group before any agent has joined should not error. Confirm.

- **`POST /api/membership` with `logicalNodeId`**: membership is set per agent. If `logicalNodeId 42` and `logicalNodeId 43` both map to `SIM-03`, calling membership for one sets the agent's group; calling for the other while still in the same group is a no-op. Setting for `logicalNodeId 43` to a *different* group raises 409. Confirm semantics.

- **Removal of an agent from site config when it's currently in a group**: my current behaviour is "leave the agent's membership intact; emit a warning". Alternative: clear membership on removal. The first is safer (no surprise side effects from config edits); the second is cleaner. Confirm.

These are minor; flag preferences and the build can proceed.
