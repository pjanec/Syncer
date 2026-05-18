# Phase 2 Detailed Design
## Master Skeleton, Agent State Machine, Stub Transfer

*Companion to Architecture Design Document Revision 2, API Specification, and Phase 1 Design*
*Targets `Phase 2` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · SignalR · SQLite · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 2 Adds On Top of Phase 1

Phase 1 produced the static NAS-side artifact: published bundle versions with manifests and gates. Phase 2 puts living processes around it.

Deliverables:

1. **Master process** (`SyncMaster`) — ASP.NET Core, single host, single binary
   - SignalR Hub at `/hubs/sync` for agent connections
   - REST API subset (bundle registry, version registration, deploy, intents, status, messages)
   - Data plane HTTP at `/content/bundles/...` (serves directly from NAS in Phase 2; no caching layer yet)
   - In-memory state with periodic JSON snapshot
2. **Agent process** (`SyncAgent`) — Windows service
   - SignalR client with automatic reconnect
   - Local state in SQLite (`agent.db`)
   - Agent state machine driving per-bundle lifecycle
   - Stub transfer engine: plain HTTP GET, single file at a time, no resume
   - Atomic activation (directory swap for zip, in-place for raw)
3. **Operator monitoring page** at `/` on the master — read-only HTML + JS that polls `GET /api/status` every 5 seconds. Shows fleet table.
4. **End-to-end happy path**:
   - Publish via Phase 1 CLI →
   - Master sees the new version →
   - Operator calls `POST /api/deploy` targeting specific agents →
   - Agents transfer, verify, activate →
   - Operator UI shows `Active`

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| `logicalNodeId` mapping, `POST /api/membership` | Phase 3 |
| Site config distribution, `ConfigUpdate` | Phase 3 |
| Cascading via relays | Phase 5 |
| Cooperative safe-window | Phase 6 |
| Chunked huge-file transfer with resume | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit, rollback automation | Phase 9 |
| Fleet sync window, `FleetSyncMode` gate | Phase 10 |
| GC | Phase 11 |

In Phase 2, targeting is by `agentId` only. Bundle `defaultScope` exists in the registry but is purely informational — it does not auto-trigger deployment.

### 1.3 Definition of Done

After Phase 2 an operator can:
- Register a bundle, observe the master accepting it
- Publish a version with the Phase 1 CLI, observe the master recording it
- Issue a deploy targeting 3 specific agents, watch all 3 transition through `Queued → Transferring → Verifying → Staged → Activating → Active`
- See the result on the operator monitoring page
- Restart any agent at any point in the flow and have it resume cleanly
- Restart the master and see fleet state reconstruct from agent reports plus the snapshot

### 1.4 Cross-Cutting Requirements

Phase 2 is the first phase where long-running processes exist, so it is the phase where the architecture's cross-cutting implementation requirements (architecture §22) first take effect. Specifically:

- **`TimeProvider` injection** (architecture §22.1) — Phase 2 has few time-driven behaviours (mainly snapshot cadence and presence-tracking heartbeat staleness), but the wiring must be in place from this phase forward. Both master and agent receive `TimeProvider` via DI.
- **Structured JSON logging and `LOG_FILE=` stdout** (architecture §22.2, §22.3) — both processes write JSON-per-line logs and announce their log path as the first stdout line on startup.
- **`Testing.Enabled` compile-time gate** (architecture §22.4) — Phase 2 introduces `/api/test/*` endpoints (notably `POST /api/test/shutdown` and `POST /api/test/force-snapshot`) on both master and agent. These are physically absent from production builds.
- **`IHostApplicationLifetime` graceful shutdown** (architecture §22.8) — both processes wire the lifetime protocol. The agent's clean shutdown commits pending SQLite work; the master's writes a final snapshot before exit. This is what `POST /api/test/shutdown` invokes; in production it's triggered by SIGTERM / service stop.
- **Absolute paths in configuration** (architecture §22.7) — `DataRoot`, `Snapshot.Path`, `LogsRoot`, `Nas.Root` all require absolute paths.

The `Snapshot.IntervalSeconds` value (default 60 s in production) is configurable specifically so tests can override to a few seconds for faster restart-resilience verification. Master startup reads the value from `appsettings.json` and uses it for the snapshot service's loop period.

---

## 2. Process Architecture

### 2.1 Master Process Layout

```
SyncMaster (ASP.NET Core Web Host, single process)
  Program.cs — Kestrel + DI wiring

  Endpoints
    /hubs/sync               SignalR Hub
    /api/...                 REST control plane (minimal-API or controllers)
    /content/bundles/...     Data plane, static file middleware
    /                        Operator monitoring page (static HTML + JS)

  Background services
    StateSnapshotService     periodic JSON snapshot (every 60s + on critical events)
    IntentDispatcher         delivers Pending intents to online agents on connect

  In-process state
    IBundleRegistry          bundle definitions
    IPublishedVersionStore   per-bundle version records
    IIntentRepository        all intents (Pending, Executing, Complete, ...)
    IFleetState              connected agents and their reported state
    IOperatorMessageQueue    warnings and errors

  Persistence
    master-state.json        atomically written; reloaded on startup
    Location: configurable, default C:\ProgramData\SyncMaster\master-state.json

  Config (Phase 2 minimal)
    appsettings.json
      "Nas": { "Root": "\\\\nas\\sync" }     UNC or local
      "Snapshot": { "Path": "...", "IntervalSeconds": 60 }
      "Kestrel": { "Endpoints": { ... } }
```

### 2.2 Agent Process Layout

```
SyncAgent (Windows Service, .NET 8)
  Program.cs — Generic Host + Worker

  Hosted services
    SyncAgentWorker          owns the SignalR connection, dispatches commands
    StateMachineRunner       drives per-bundle state transitions
    SnapshotReporter         periodic ReportStatus to master

  Local state
    agent.db                 SQLite, location C:\ProgramData\SyncAgent\
    manifests/               cached manifest.json per (bundleId, version)
    staging/                 in-progress downloads
    versions/                installed versions
    active/                  junction → current active version per bundle

  Config (Phase 2 minimal)
    agent.json
      "AgentId": "SIM-03"               default: machine hostname
      "MasterUrl": "http://master.local:8080"
      "DataRoot": "C:\\ProgramData\\SyncAgent"
      "Capabilities": ["render", "physics"]
      "AppDataRoot": "C:\\AppData"      where activation targetPaths resolve
```

### 2.3 Component Boundaries

```
┌──────────────────────────────────────────────────────────────────────────┐
│                                Master                                    │
│  ┌─────────────┐  ┌─────────────┐  ┌─────────────┐  ┌─────────────────┐  │
│  │  Hub Layer  │  │  REST Layer │  │ Data Plane  │  │  Operator UI    │  │
│  │  SyncHub    │  │  Endpoints  │  │  /content   │  │  static + poll  │  │
│  └──────┬──────┘  └──────┬──────┘  └──────┬──────┘  └────────┬────────┘  │
│         │                │                │                  │           │
│         └────────┬───────┴────────┬───────┴──────────────────┘           │
│                  │                │                                      │
│           ┌──────▼─────────┬──────▼──────────┐                           │
│           │  Orchestrator  │  Intent Store   │                           │
│           │   FleetState   │   Repository    │                           │
│           └──────┬─────────┴──────┬──────────┘                           │
│                  │                │                                      │
│                  └────────┬───────┘                                      │
│                           ▼                                              │
│                    ┌────────────────┐                                    │
│                    │   Snapshot     │  master-state.json                 │
│                    │   (atomic)     │                                    │
│                    └────────────────┘                                    │
└────────────┬───────────────────┬───────────────────────────────┬─────────┘
             │                   │                               │
   SignalR over WebSocket   HTTP GET /content/...         HTTP GET /api/...
             │                   │                               │
┌────────────▼───────────────────▼────────────┐         ┌────────▼────────┐
│                  Agent                       │         │   Operator UI    │
│                                              │         │   (browser)      │
│  ┌─────────────────────────────────────────┐ │         └──────────────────┘
│  │  SignalR Client (auto-reconnect)         │ │
│  │  StateMachineRunner                      │ │
│  │  TransferEngine (stub: HTTP GET)         │ │
│  │  Verifier                                │ │
│  │  Activator                               │ │
│  └─────────────────────────────────────────┘ │
│  ┌─────────────────────────────────────────┐ │
│  │  agent.db (SQLite)                       │ │
│  │  versions/, staging/, active/            │ │
│  └─────────────────────────────────────────┘ │
└──────────────────────────────────────────────┘
```

---

## 3. SignalR Hub and Connection Lifecycle

### 3.1 Hub Methods (Phase 2 subset)

**Agent → Master**

| Method | Signature | Purpose |
|---|---|---|
| `Register` | `Register(RegisterRequest req) → RegisterResponse` | Called on connect / reconnect. Master rebuilds agent state and replies. |
| `ReportStatus` | `ReportStatus(StatusReport report) → void` | Per-bundle state updates during transfer. Throttled to every 5% or 2s on the agent side. |
| `AckCommand` | `AckCommand(CommandAck ack) → void` | Acknowledges a previously received command. |

**Master → Agent**

| Method | Signature | Purpose |
|---|---|---|
| `ReceiveCommand` | `ReceiveCommand(Command cmd)` | Dispatch a deploy / activate / cancel / verify command. |

DTOs:

```csharp
public sealed record RegisterRequest(
    string AgentId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<InstalledVersion> CurrentVersions);

public sealed record InstalledVersion(
    string BundleId,
    string Version,
    string GroupHash,
    DateTimeOffset InstalledAt,
    BundleState State);                   // Active, Staged, etc.

public sealed record RegisterResponse(
    string AssignedAgentId,
    DateTimeOffset ServerTime,
    IReadOnlyList<Command> ReplayedCommands);  // pending intents addressed to this agent

public sealed record StatusReport(
    string BundleId,
    BundleState State,
    string? Version,
    int? ProgressPct,
    string? ErrorDetail);

public sealed record Command(
    string CommandId,                     // = intentId for traceability
    CommandAction Action,                 // Stage | Activate | Cancel | Verify
    string? BundleId,
    string? Version,
    string? SourceUrl);

public enum CommandAction { Stage, Activate, Cancel, Verify }

public sealed record CommandAck(
    string CommandId,
    AckResult Result,                     // Received, Complete, Failed, NotApplicable
    string? ErrorDetail);
```

### 3.2 Connection Lifecycle

**Agent startup:**

```
1. Agent service starts
2. Load agent.db; reconstruct in-memory state
3. Build HubConnection with WithAutomaticReconnect()
4. Start HubConnection
5. Wait for Connected state, then call Register(...)
6. Receive RegisterResponse with ReplayedCommands
7. Dispatch each ReplayedCommand to the state machine
   (commands are idempotent on CommandId)
```

**Master receives Register:**

```
1. Look up or create AgentRecord by AgentId
2. Mark presence = Online; record ConnectionId
3. Update agent's reported InstalledVersions
4. Reconcile: detect "unknown bundle reported by agent" → warn to message queue
5. Query Intents for this agent in state {Pending, Executing}
6. Compose ReplayedCommands list
7. Return RegisterResponse
8. Trigger snapshot (within the next snapshot interval)
```

**Master disconnect handling:**

```
OnDisconnectedAsync(exception):
  1. Mark agent presence = Unreachable
  2. If any intent for this agent was in Executing state and not Ack'd as Complete,
     leave it in Executing — it will be re-delivered on reconnect (idempotent)
  3. Write warning to operator message queue if intents were in-flight
```

**SignalR reconnection:**

`HubConnectionBuilder.WithAutomaticReconnect()` defaults to retry after 0, 2, 10, 30 seconds, then gives up. In Phase 2 we override to retry indefinitely with backoff capped at 60 seconds:

```csharp
new HubConnectionBuilder()
    .WithUrl(masterUrl)
    .WithAutomaticReconnect(new IndefiniteRetryPolicy())
    .Build();

public sealed class IndefiniteRetryPolicy : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext ctx) =>
        TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(6, ctx.PreviousRetryCount))));
}
```

### 3.3 Idempotency Rules

- `Register` is idempotent. Repeated calls within a connection are accepted; later state replaces earlier.
- `ReceiveCommand` is idempotent on `CommandId`. The agent records each accepted `CommandId` in `PendingIntent` table; duplicates are detected and Ack'd as `Complete` (if already done) or ignored (if currently executing).
- `ReportStatus` is fire-and-forget. The master accepts the latest; older arriving out-of-order are ignored via the report's implicit ordering (most recent wins for a given `BundleId`).
- `AckCommand` is informational. Repeated acks are merged.

---

## 4. REST Endpoints in Phase 2

The full surface is documented in the API spec. Phase 2 implements the subset below. Other endpoints exist as 404 placeholders or are not routed.

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/bundles` | Register bundle |
| GET | `/api/bundles` | List bundles |
| GET | `/api/bundles/{bundleId}` | Bundle detail |
| PUT | `/api/bundles/{bundleId}` | Update bundle |
| DELETE | `/api/bundles/{bundleId}` | Deregister bundle |
| POST | `/api/bundles/{bundleId}/versions` | Publish notification (from CLI) |
| POST | `/api/deploy` | Request deployment (target.type = `Agent` only in Phase 2) |
| GET | `/api/intents` | List intents |
| GET | `/api/intents/{intentId}` | Intent detail |
| DELETE | `/api/intents/{intentId}` | Cancel intent |
| POST | `/api/intents/{intentId}/retry` | Retry failed intent |
| GET | `/api/status` | Full fleet state |
| GET | `/api/status/{agentId}` | Single agent state |
| GET | `/api/messages` | List operator messages |
| DELETE | `/api/messages/{messageId}` | Dismiss message |
| GET | `/content/bundles/{bundleId}/{version}/{*path}` | Bundle bytes (data plane) |

`POST /api/deploy` in Phase 2:
- Only accepts `target: { "type": "Agent", "agentIds": [...] }`. Other targeting types return 400.
- Creates one Pending sub-intent per resolved agent.
- For online agents, immediately dispatches `ReceiveCommand`. For offline agents, the intent stays Pending until reconnect.

`POST /api/bundles/{bundleId}/versions` in Phase 2:
- Validates bundle exists (or auto-registers with `?autoRegister=true`)
- Reads `manifest.json` from the NAS path
- Validates the manifest passes Phase 1 validation
- Records `PublishedVersion(bundleId, version, publishedAt, groupHash)` in master state
- Triggers snapshot
- Returns 201
- Does **not** auto-deploy. Deployment is operator-driven via `POST /api/deploy`.

---

## 5. Bundle Registry & Version Registration

### 5.1 In-Memory Shape

```csharp
public sealed class BundleRegistry : IBundleRegistry
{
    private readonly ConcurrentDictionary<string, BundleDefinition> _defs = new();
    private readonly ConcurrentDictionary<string, List<PublishedVersion>> _versions = new();
    private readonly ISnapshotWriter _snapshot;
    private readonly ILogger<BundleRegistry> _log;

    public Task<BundleDefinition> RegisterAsync(BundleDefinition def, CancellationToken ct)
    {
        if (!_defs.TryAdd(def.BundleId, def))
            throw new ConflictException($"Bundle {def.BundleId} already registered");
        _versions.TryAdd(def.BundleId, new List<PublishedVersion>());
        _snapshot.MarkDirty();
        return Task.FromResult(def);
    }

    public Task<PublishedVersion> RecordVersionAsync(
        string bundleId, BundleManifest manifest, CancellationToken ct)
    {
        if (!_defs.ContainsKey(bundleId))
            throw new NotFoundException($"Bundle {bundleId} not registered");

        var list = _versions[bundleId];
        lock (list)
        {
            var existing = list.FirstOrDefault(v => v.Version == manifest.Version);
            if (existing is not null)
            {
                if (existing.GroupHash != manifest.GroupHash)
                    throw new ConflictException("Version exists with different content");
                return Task.FromResult(existing);   // idempotent
            }

            var pv = new PublishedVersion(
                BundleId:    bundleId,
                Version:     manifest.Version,
                PublishedAt: manifest.PublishedAt,
                GroupHash:   manifest.GroupHash,
                ManifestPath: $"bundles/{bundleId}/versions/{manifest.Version}/manifest.json"
            );
            list.Add(pv);
            _snapshot.MarkDirty();
            return Task.FromResult(pv);
        }
    }

    // ... other methods
}

public sealed record BundleDefinition(
    string BundleId,
    DataCategory DataCategory,
    DeploymentScope DefaultScope,
    ActivationMode ActivationMode,
    int RetentionCount,
    TimeSpan StaleAfter,
    int ChunkSizeBytes);

public sealed record PublishedVersion(
    string BundleId,
    string Version,
    DateTimeOffset PublishedAt,
    string GroupHash,
    string ManifestPath);
```

### 5.2 Registration Flow End-to-End

```
syncpub publish ... --master-url http://master.local
  │
  │ HTTP POST /api/bundles/TerrainTextures/versions
  │   body: { "version": "v42", "manifestPath": "...", "publishedAt": "..." }
  │
  ▼
Master (BundleVersionEndpoint)
  1. Validate input shape (400 if malformed)
  2. Look up BundleDefinition by bundleId
       - if missing and ?autoRegister=true: synthesize from category defaults
       - if missing and not autoRegister: 404
  3. Resolve manifestPath against Nas.Root, read file
  4. Run Phase 1 ManifestValidator on the read manifest
       - if invalid: 400 with details
  5. Cross-check manifest.bundleId matches URL bundleId (400 if mismatch)
  6. Cross-check manifest.version matches body.version
  7. registry.RecordVersionAsync(bundleId, manifest, ct)
       - idempotent: returns existing PublishedVersion if content matches
  8. Trigger immediate snapshot (critical event)
  9. Return 201 with PublishedVersion summary
```

The master does **not** download or cache bundle contents at registration time. It only reads the manifest. Content stays on the NAS until an agent requests it via `GET /content/...`, at which point the master streams from NAS to agent.

---

## 6. Persistence

### 6.1 Master JSON Snapshot

Single file `master-state.json`. Atomic write: serialize to `master-state.json.tmp`, then `File.Move(.tmp, ., overwrite: true)`.

Schema:

```json
{
  "schemaVersion": 1,
  "snapshotAt":    "2026-05-17T12:00:00Z",
  "bundles": [
    {
      "bundleId":       "TerrainTextures",
      "dataCategory":   "RuntimeAsset",
      "defaultScope":   { "type": "Fleet" },
      "activationMode": "atomic-directory-swap",
      "retentionCount": 3,
      "staleAfter":     "24:00:00",
      "chunkSize":      67108864,
      "createdAt":      "2026-05-01T08:00:00Z"
    }
  ],
  "publishedVersions": [
    {
      "bundleId":     "TerrainTextures",
      "version":      "v42",
      "publishedAt":  "2026-05-15T11:00:00Z",
      "groupHash":    "sha256:7a2f...",
      "manifestPath": "bundles/TerrainTextures/versions/v42/manifest.json"
    }
  ],
  "intents": [
    {
      "intentId":       "11111111-...",
      "kind":           "Deploy",
      "agentId":        "SIM-03",
      "bundleId":       "TerrainTextures",
      "version":        "v42",
      "state":          "Pending",
      "createdAt":      "2026-05-17T10:00:00Z",
      "updatedAt":      "2026-05-17T10:00:00Z",
      "deadline":       null,
      "history": [
        { "at": "2026-05-17T10:00:00Z", "state": "Pending" }
      ]
    }
  ],
  "messages": [
    {
      "messageId": "msg-...",
      "severity":  "warning",
      "title":     "...",
      "detail":    "...",
      "createdAt": "2026-05-18T10:01:00Z"
    }
  ]
}
```

**Snapshot triggers:**
- Periodic, every 60 seconds (configurable)
- On critical events: bundle registered, version recorded, intent created, intent state change to terminal, message enqueued

The `StateSnapshotService` debounces: critical events set a dirty flag; the writer fires either immediately if the dirty flag has been set for more than 1 second, or at the next periodic tick, whichever comes first. Ensures bursts of intent updates don't write the file 100 times per second.

**Agent state is NOT in the snapshot.** Reconstructed from agent `Register` reports on startup. Master keeps an in-memory `FleetState` indexed by `agentId` that is purely volatile.

### 6.2 Master Startup

```
1. Load master-state.json (or create empty if missing)
2. Validate schemaVersion
3. Hydrate BundleRegistry, IntentRepository, MessageQueue, etc.
4. Start Kestrel
5. Start StateSnapshotService
6. Wait for agents to connect via Register
7. Agents arriving in Register provide currentVersions[] which populates FleetState
```

### 6.3 Agent SQLite Schema

```sql
CREATE TABLE BundleState (
    BundleId         TEXT PRIMARY KEY,
    State            TEXT NOT NULL,           -- Unknown, Outdated, Queued, ..., Active
    CurrentVersion   TEXT,                    -- the version currently Active
    TargetVersion    TEXT,                    -- the version we're working toward
    ProgressPct      INTEGER,
    UpdatedAt        TEXT NOT NULL
);

CREATE TABLE InstalledVersion (
    BundleId         TEXT NOT NULL,
    Version          TEXT NOT NULL,
    InstalledAt      TEXT NOT NULL,
    GroupHash        TEXT NOT NULL,
    LocalPath        TEXT NOT NULL,           -- versions/{bundleId}/{version}
    PRIMARY KEY (BundleId, Version)
);

CREATE TABLE PendingIntent (
    CommandId        TEXT PRIMARY KEY,        -- == master's intentId
    Kind             TEXT NOT NULL,           -- Stage, Activate, Cancel, Verify
    BundleId         TEXT,
    Version          TEXT,
    SourceUrl        TEXT,
    Payload          TEXT NOT NULL,           -- full JSON for forward compat
    ReceivedAt       TEXT NOT NULL,
    State            TEXT NOT NULL            -- Received, Executing, Done, Failed
);

CREATE TABLE TransferJob (
    JobId            TEXT PRIMARY KEY,        -- agent-generated GUID
    CommandId        TEXT NOT NULL,
    BundleId         TEXT NOT NULL,
    Version          TEXT NOT NULL,
    SourceUrl        TEXT NOT NULL,
    State            TEXT NOT NULL,           -- Queued, Transferring, Transferred, Failed
    BytesTotal       INTEGER,
    BytesDownloaded  INTEGER,
    StartedAt        TEXT,
    CompletedAt      TEXT,
    LastError        TEXT
);

CREATE TABLE VerificationResult (
    BundleId         TEXT NOT NULL,
    Version          TEXT NOT NULL,
    Level            INTEGER NOT NULL,
    Success          INTEGER NOT NULL,
    Detail           TEXT,
    VerifiedAt       TEXT NOT NULL,
    PRIMARY KEY (BundleId, Version, Level)
);

CREATE TABLE FailedFile (
    BundleId         TEXT NOT NULL,
    Version          TEXT NOT NULL,
    RelativePath     TEXT NOT NULL,
    ExpectedHash     TEXT NOT NULL,
    ActualHash       TEXT,
    Reason           TEXT,
    DetectedAt       TEXT NOT NULL,
    PRIMARY KEY (BundleId, Version, RelativePath, DetectedAt)
);

CREATE TABLE ActivationHistory (
    Id               INTEGER PRIMARY KEY AUTOINCREMENT,
    BundleId         TEXT NOT NULL,
    FromVersion      TEXT,
    ToVersion        TEXT NOT NULL,
    Result           TEXT NOT NULL,            -- Success, Failed, RolledBack
    ActivatedAt      TEXT NOT NULL
);

CREATE INDEX IX_PendingIntent_State ON PendingIntent(State);
CREATE INDEX IX_TransferJob_State   ON TransferJob(State);
```

`agent.db` uses WAL mode for crash safety: `PRAGMA journal_mode=WAL`. All writes are within transactions.

### 6.4 Agent Startup

```
1. Open agent.db (create schema if missing)
2. Reconcile filesystem with InstalledVersion table:
   - For each row, verify versions/{bundleId}/{version}/ exists
   - For each versions/{bundleId}/{version}/ dir, ensure it's in the table
3. Reconcile active/ junctions against table
4. Build initial RegisterRequest.CurrentVersions from InstalledVersion + BundleState
5. Connect to master, call Register
6. Apply replayed commands sequentially, each producing PendingIntent rows
```

---

## 7. Agent State Machine

### 7.1 State Diagram (Phase 2 Subset)

```
                       ┌──────────┐
                       │ Unknown  │  initial state, never registered for this bundle
                       └────┬─────┘
                            │ master sends Stage command
                            ▼
                       ┌──────────┐
            ┌──────────│  Queued  │ ◄────────────┐
            │          └────┬─────┘              │ retry
            │               │ start              │
            │               ▼                    │
            │          ┌──────────────┐          │
            │          │ Transferring │          │
            │          └────┬───┬─────┘          │
            │       fail   │   │ success         │
            │   ┌──────────┘   └─────────┐       │
            │   ▼                        ▼       │
            │ ┌─────────────────┐  ┌──────────┐  │
            │ │ TransferFailed  │──┤Transferred│ │
            │ └────────┬────────┘  └────┬─────┘  │
            │          │                │        │
            │          │            verify       │
            │          │                ▼        │
            │          │           ┌──────────┐  │
            │          │           │Verifying │  │
            │          │           └────┬───┬─┘  │
            │          │       fail  │   │ pass  │
            │          │ ┌───────────┘   └───┐   │
            │          │ ▼                   ▼   │
            │          │┌────────────────┐ ┌─────────┐
            │          ││VerificationFail│ │ Staged  │
            │          │└────────┬───────┘ └────┬────┘
            │          │         │              │ master sends Activate
            └──────────┴─────────┘              ▼
                                          ┌─────────────────┐
                                          │ ReadyToActivate │
                                          └────────┬────────┘
                                                   │ activate
                                                   ▼
                                          ┌────────────┐
                                          │ Activating │
                                          └─────┬──┬───┘
                                       fail │      │ success
                                  ┌─────────┘      └─────────┐
                                  ▼                          ▼
                          ┌──────────────────┐         ┌──────────┐
                          │ActivationFailed  │         │  Active  │
                          └──────────────────┘         └──────────┘
                                  │
                          (Phase 2: stay in failed state;
                          operator-driven retry via API)
```

`NotApplicable`, `Corrupt`, `RollbackPending`, `RolledBack`, `AwaitingSafeWindow`, `ActivationPending` exist in the architecture model but are not exercised by Phase 2's stub transfer engine. They are valid state column values; the machine simply does not transition into them in Phase 2.

### 7.2 Transition Triggers

| From | To | Trigger |
|---|---|---|
| `Unknown` | `Queued` | `ReceiveCommand(Stage, bundleId, version, sourceUrl)` for an unknown bundle |
| any | `Queued` | `ReceiveCommand(Stage, ...)` for a different version than currently Active |
| `Queued` | `Transferring` | `TransferEngine.Start` succeeds in initial HTTP request |
| `Transferring` | `Transferred` | HTTP body fully read, written to staging |
| `Transferring` | `TransferFailed` | HTTP error, IO error, connection drop |
| `TransferFailed` | `Queued` | Auto-retry after backoff (3 attempts: 1s, 5s, 30s) |
| `TransferFailed` | terminal | After max retries, an operator message is written; state stays Failed |
| `Transferred` | `Verifying` | Immediate, automatic |
| `Verifying` | `Staged` | All per-file hashes match manifest |
| `Verifying` | `VerificationFailed` | Any file hash mismatch |
| `VerificationFailed` | `Queued` | Auto-retry once; second failure terminal |
| `Staged` | `ReadyToActivate` | Immediate, automatic |
| `ReadyToActivate` | `Activating` | `ReceiveCommand(Activate, bundleId, version)` |
| `Activating` | `Active` | Activation succeeds |
| `Activating` | `ActivationFailed` | Activation throws |

### 7.3 Persistence Per Transition

Every transition writes to `BundleState`:
- `State` column updated
- `UpdatedAt` set to now
- `ProgressPct` updated during `Transferring`

Plus a `ReportStatus` SignalR call to the master, throttled to every 5 % progress or every 2 seconds, whichever comes first.

### 7.4 Idempotency on Restart

The agent's `agent.db` records `BundleState` at all times. On restart:

- `Queued`: re-dispatch the transfer
- `Transferring`: re-dispatch (Phase 2 has no chunked resume; just restart)
- `Transferred`: re-dispatch verification
- `Verifying`: re-dispatch verification
- `Staged` / `ReadyToActivate`: wait for next `Activate` command
- `Activating`: re-attempt activation (atomic operations make this safe)
- `Active`: nothing to do

The `PendingIntent` table holds the `CommandId` for in-flight work. On restart, the runner reloads pending intents and re-applies them.

---

## 8. Stub Transfer Engine

### 8.1 What "Stub" Means

Phase 2 uses the simplest possible transfer:
- Single HTTP GET per bundle (downloads the whole `bundle.zip` or single huge file)
- No chunking, no resume, no byte-range
- No relays — direct from master's `/content/bundles/...`
- No retry within a single transfer attempt; the state machine handles retry by going back to `Queued`

For huge files (ChunkedHugeFile category), Phase 2 also downloads as a single GET — it works but is slow and resume-unsafe. Phase 7 replaces this with chunked download.

### 8.2 Interface

```csharp
public interface ITransferEngine
{
    string MethodId { get; }
    Task<TransferResult> ExecuteAsync(
        TransferJob job,
        BundleManifest manifest,
        IProgress<TransferProgress> progress,
        CancellationToken ct);
}

public sealed record TransferJob(
    string JobId,
    string CommandId,
    string BundleId,
    string Version,
    string SourceUrl,                 // e.g. http://master.local/content/bundles/X/v42/bundle.zip
    string StagingPath);              // local destination

public sealed record TransferResult(
    bool Success,
    long BytesTransferred,
    string? ErrorDetail);

public sealed record TransferProgress(long BytesDownloaded, long? BytesTotal);
```

### 8.3 Stub Implementation

```csharp
public sealed class DirectHttpStubEngine : ITransferEngine
{
    public string MethodId => "DirectHttpStub";

    private readonly HttpClient _http;
    private readonly ILogger<DirectHttpStubEngine> _log;

    public async Task<TransferResult> ExecuteAsync(
        TransferJob job, BundleManifest manifest,
        IProgress<TransferProgress> progress, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(job.SourceUrl,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();

            var total = response.Content.Headers.ContentLength;
            Directory.CreateDirectory(Path.GetDirectoryName(job.StagingPath)!);

            await using var src = await response.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(job.StagingPath);

            var buffer = new byte[81920];
            long copied = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                copied += read;
                progress.Report(new TransferProgress(copied, total));
            }

            return new TransferResult(true, copied, null);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Transfer failed for {Bundle}/{Version}",
                job.BundleId, job.Version);
            return new TransferResult(false, 0, ex.Message);
        }
    }
}
```

After the engine returns success, the runner moves to `Verifying`.

### 8.4 Data Plane URL Resolution

The master's `/content/bundles/{bundleId}/{version}/{*path}` route maps directly to NAS:

```csharp
app.MapGet("/content/bundles/{bundleId}/{version}/{*path}",
    async (string bundleId, string version, string path,
           INasPaths paths, HttpContext ctx) =>
{
    var nasPath = paths.Resolve(bundleId, version, path);
    if (!File.Exists(nasPath))
        return Results.NotFound();

    return Results.File(nasPath, "application/octet-stream",
        enableRangeProcessing: true);   // free byte-range for future use
});
```

In Phase 2 the agent ignores range support and just downloads the whole file. Range processing is enabled here so it's available for Phases 5 and 7 without changing the master.

---

## 9. Operator Monitoring Page

### 9.1 Minimum Viable

A single static page served at `/`, plus client-side JavaScript polling `GET /api/status` every 5 seconds.

`wwwroot/index.html`:

```html
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>SyncMaster · Fleet</title>
  <style>
    body { font: 14px system-ui, sans-serif; margin: 1rem; }
    table { border-collapse: collapse; width: 100%; }
    th, td { padding: 4px 8px; border-bottom: 1px solid #ddd; text-align: left; }
    .state-Active { color: #080; }
    .state-Transferring { color: #06f; }
    .state-TransferFailed, .state-VerificationFailed, .state-ActivationFailed { color: #c00; }
    .presence-Online { color: #080; }
    .presence-Unreachable { color: #999; }
  </style>
</head>
<body>
  <h1>SyncMaster · Fleet</h1>
  <p id="updated"></p>
  <table id="fleet">
    <thead>
      <tr><th>Agent</th><th>Presence</th><th>Last Seen</th><th>Bundles</th></tr>
    </thead>
    <tbody></tbody>
  </table>
  <h2>Recent Intents</h2>
  <table id="intents">
    <thead>
      <tr><th>Intent</th><th>Kind</th><th>Agent</th><th>Bundle</th><th>State</th><th>Progress</th></tr>
    </thead>
    <tbody></tbody>
  </table>
  <h2>Messages</h2>
  <ul id="messages"></ul>
  <script src="app.js"></script>
</body>
</html>
```

`wwwroot/app.js`:

```javascript
async function refresh() {
  const [status, intents, messages] = await Promise.all([
    fetch('/api/status').then(r => r.json()),
    fetch('/api/intents?limit=50').then(r => r.json()),
    fetch('/api/messages?dismissed=false&limit=20').then(r => r.json())
  ]);

  document.getElementById('updated').textContent =
    `Updated ${new Date().toLocaleTimeString()}`;

  const fleetBody = document.querySelector('#fleet tbody');
  fleetBody.innerHTML = status.agents.map(a => `
    <tr>
      <td>${a.agentId}</td>
      <td class="presence-${a.presence}">${a.presence}</td>
      <td>${a.lastSeen ?? '—'}</td>
      <td>${Object.entries(a.bundles).map(([id, s]) =>
        `<span class="state-${s.state}">${id}: ${s.state}${s.version ? ' @ ' + s.version : ''}${s.progressPct != null ? ` (${s.progressPct}%)` : ''}</span>`
      ).join(' · ')}</td>
    </tr>
  `).join('');

  const intentsBody = document.querySelector('#intents tbody');
  intentsBody.innerHTML = intents.items.map(i => `
    <tr>
      <td><code>${i.intentId.slice(0, 8)}</code></td>
      <td>${i.kind}</td>
      <td>${i.agentId}</td>
      <td>${i.bundleId} @ ${i.version}</td>
      <td class="state-${i.state}">${i.state}</td>
      <td>${i.progressPct ?? '—'}</td>
    </tr>
  `).join('');

  document.getElementById('messages').innerHTML = messages.items.map(m =>
    `<li><strong>${m.severity}</strong>: ${m.title} — ${m.detail}</li>`
  ).join('');
}

refresh();
setInterval(refresh, 5000);
```

Deliberately ugly, fully read-only, no framework. Phase 3 grows controls (cancel intent, trigger deploy). Phase 4 onwards can upgrade to SignalR push for live updates.

---

## 10. Intent Reliability and Reconnection

### 10.1 Happy Path

```
operator POST /api/deploy {target=Agent,SIM-03; bundle=X; version=v42}
  → master creates Intent #i1 (Pending, agent=SIM-03)
  → master finds SIM-03 connected, sends ReceiveCommand(i1, Stage, X, v42, url)
  → master updates Intent #i1 → Executing
  → agent receives, stores in PendingIntent, ack Received
  → agent state machine: Unknown → Queued → Transferring → ... → Active
  → agent sends ReportStatus updates along the way
  → final: agent sends AckCommand(i1, Complete)
  → master updates Intent #i1 → Complete
```

### 10.2 Agent Disconnects Mid-Transfer

```
[Agent at state=Transferring, 40% complete]
[Agent process dies or network drops]
master OnDisconnectedAsync(SIM-03): presence=Unreachable
  Intent #i1 stays in Executing
[SignalR reconnect after backoff]
[Agent process restarts; loads agent.db; finds BundleState row in Transferring]
agent.SignalR.Connected → calls Register(SIM-03, ..., currentVersions=[...])
master Register handler:
  finds Intent #i1 (Executing, agent=SIM-03)
  composes ReplayedCommands = [Command(i1, Stage, X, v42, url)]
  returns RegisterResponse with replay
agent receives, dispatches to state machine
state machine sees existing BundleState in Transferring:
  → restart transfer (Phase 2: from scratch; Phase 7+ would resume)
...continues to Active
```

### 10.3 Master Restarts Mid-Transfer

```
[Master process dies]
[Agents detect disconnect via heartbeat / read timeout]
[Agents continue with whatever transfer is in flight if it's still going]
  - If transfer was direct from master, the GET request fails when master dies →
    state machine moves Transferring → TransferFailed → retries → Queued
  - Agent SignalR client tries to reconnect (indefinite backoff)
[Master restarts]
  Loads master-state.json → BundleRegistry, IntentRepository, MessageQueue rehydrated
  Starts SignalR Hub
[Agents reconnect]
  agent.Register(...): master rebuilds FleetState
  Pending and Executing intents for this agent are replayed
[State machine resumes]
```

### 10.4 Intent Cancellation

```
operator DELETE /api/intents/i1
master:
  if state == Pending → mark Cancelled (no command was sent; nothing to undo)
  if state == Executing → ?
```

In Phase 2, cancelling an Executing intent is best-effort:
- Master sets state = Cancelled.
- Master sends `ReceiveCommand(Cancel, bundleId)` to the agent.
- Agent's runner checks: if its current job for this bundle matches the cancelled intent, it aborts the transfer or rolls back staging.
- Agent acks Cancel with `AckResult.Complete`.

If the agent is offline, the intent is marked Cancelled immediately and a `Cancel` command is queued in `ReplayedCommands` for the next reconnect. If the agent has already moved to `Active` by then, the Cancel is a no-op.

---

## 11. Code Sketches

### 11.1 Master Program.cs

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSignalR();

builder.Services.Configure<NasOptions>(builder.Configuration.GetSection("Nas"));
builder.Services.Configure<SnapshotOptions>(builder.Configuration.GetSection("Snapshot"));

builder.Services.AddSingleton<INasPaths, NasPaths>();
builder.Services.AddSingleton<IBundleRegistry, BundleRegistry>();
builder.Services.AddSingleton<IIntentRepository, IntentRepository>();
builder.Services.AddSingleton<IFleetState, FleetState>();
builder.Services.AddSingleton<IOperatorMessageQueue, OperatorMessageQueue>();
builder.Services.AddSingleton<ISnapshotWriter, SnapshotWriter>();
builder.Services.AddSingleton<IIntentDispatcher, IntentDispatcher>();

builder.Services.AddHostedService<StateSnapshotService>();
builder.Services.AddHostedService<StartupRehydrationService>();

var app = builder.Build();

app.UseDefaultFiles();              // serves /index.html for /
app.UseStaticFiles();               // serves /wwwroot/*

app.MapHub<SyncHub>("/hubs/sync");

// REST endpoints
app.MapBundleEndpoints();
app.MapIntentEndpoints();
app.MapStatusEndpoints();
app.MapMessageEndpoints();
app.MapDeployEndpoint();

// Data plane
app.MapDataPlaneEndpoints();

app.Run();
```

### 11.2 SignalR Hub

```csharp
public sealed class SyncHub : Hub
{
    private readonly IFleetState _fleet;
    private readonly IIntentRepository _intents;
    private readonly IBundleRegistry _registry;
    private readonly IOperatorMessageQueue _messages;
    private readonly ILogger<SyncHub> _log;

    public async Task<RegisterResponse> Register(RegisterRequest req)
    {
        var connectionId = Context.ConnectionId;

        _fleet.RegisterAgent(req.AgentId, connectionId, req.Capabilities, req.CurrentVersions);

        // Reconcile unknown bundles reported by agent
        foreach (var iv in req.CurrentVersions)
        {
            if (!await _registry.ExistsAsync(iv.BundleId, Context.ConnectionAborted))
            {
                _messages.Enqueue(new OperatorMessage(
                    Severity.Warning,
                    "Agent reports unknown bundle",
                    $"Agent {req.AgentId} reports {iv.BundleId}@{iv.Version}; bundle not registered."));
            }
        }

        var pending = await _intents.GetPendingForAgentAsync(req.AgentId, Context.ConnectionAborted);
        var replay = pending.Select(i => i.ToCommand()).ToList();

        _log.LogInformation("Agent {AgentId} registered; replaying {Count} commands",
            req.AgentId, replay.Count);

        return new RegisterResponse(req.AgentId, DateTimeOffset.UtcNow, replay);
    }

    public Task ReportStatus(StatusReport report)
    {
        var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId is null) return Task.CompletedTask;
        _fleet.UpdateBundleStatus(agentId, report);
        return Task.CompletedTask;
    }

    public async Task AckCommand(CommandAck ack)
    {
        var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId is null) return;

        switch (ack.Result)
        {
            case AckResult.Received:
                await _intents.UpdateStateAsync(ack.CommandId, IntentState.Executing, Context.ConnectionAborted);
                break;
            case AckResult.Complete:
                await _intents.UpdateStateAsync(ack.CommandId, IntentState.Complete, Context.ConnectionAborted);
                break;
            case AckResult.Failed:
                await _intents.UpdateStateAsync(ack.CommandId, IntentState.Failed, Context.ConnectionAborted);
                _messages.Enqueue(new OperatorMessage(
                    Severity.Error, "Intent failed",
                    $"Agent {agentId} reported failure on intent {ack.CommandId}: {ack.ErrorDetail}"));
                break;
            case AckResult.NotApplicable:
                await _intents.UpdateStateAsync(ack.CommandId, IntentState.Complete, Context.ConnectionAborted);
                break;
        }
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId is not null)
        {
            _fleet.MarkUnreachable(agentId);
            _log.LogInformation("Agent {AgentId} disconnected", agentId);
        }
        await base.OnDisconnectedAsync(exception);
    }
}
```

### 11.3 Agent State Machine Runner

```csharp
public sealed class StateMachineRunner
{
    private readonly IAgentDb _db;
    private readonly IHubProxy _hub;            // wraps HubConnection
    private readonly ITransferEngine _transfer;
    private readonly IVerifier _verifier;
    private readonly IActivator _activator;
    private readonly ILogger<StateMachineRunner> _log;

    private readonly Channel<Command> _inbox =
        Channel.CreateUnbounded<Command>(new() { SingleReader = true });

    public ValueTask EnqueueAsync(Command cmd) => _inbox.Writer.WriteAsync(cmd);

    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var cmd in _inbox.Reader.ReadAllAsync(ct))
        {
            try
            {
                await HandleAsync(cmd, ct);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "Command handling failed: {CommandId}", cmd.CommandId);
                await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, ex.Message));
            }
        }
    }

    private async Task HandleAsync(Command cmd, CancellationToken ct)
    {
        // Idempotency: if we've already processed this CommandId to Done state, ack and return
        if (await _db.IsCommandDoneAsync(cmd.CommandId, ct))
        {
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
            return;
        }

        await _db.UpsertPendingIntentAsync(cmd, ct);
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Received, null));

        switch (cmd.Action)
        {
            case CommandAction.Stage:    await HandleStageAsync(cmd, ct); break;
            case CommandAction.Activate: await HandleActivateAsync(cmd, ct); break;
            case CommandAction.Cancel:   await HandleCancelAsync(cmd, ct); break;
            case CommandAction.Verify:   await HandleVerifyAsync(cmd, ct); break;
        }
    }

    private async Task HandleStageAsync(Command cmd, CancellationToken ct)
    {
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Queued, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Queued, cmd.Version);

        var attempts = 0;
        const int maxAttempts = 3;

        while (true)
        {
            attempts++;
            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Transferring, cmd.Version, ct);
            await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Transferring, cmd.Version, 0);

            var stagingPath = _paths.StagingPath(cmd.BundleId!, cmd.Version!);
            var job = new TransferJob(
                JobId:        Guid.NewGuid().ToString(),
                CommandId:    cmd.CommandId,
                BundleId:     cmd.BundleId!,
                Version:      cmd.Version!,
                SourceUrl:    cmd.SourceUrl!,
                StagingPath:  stagingPath);

            var progress = new Progress<TransferProgress>(p =>
            {
                if (p.BytesTotal is long total && total > 0)
                {
                    var pct = (int)(100 * p.BytesDownloaded / total);
                    _ = _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Transferring, cmd.Version, pct);
                }
            });

            var manifest = await ReadManifestAsync(cmd, ct);   // separate small GET for manifest.json
            var result = await _transfer.ExecuteAsync(job, manifest, progress, ct);

            if (result.Success)
            {
                await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Transferred, cmd.Version, ct);
                break;
            }

            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.TransferFailed, cmd.Version, ct);
            if (attempts >= maxAttempts)
            {
                await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed,
                    $"Transfer failed after {maxAttempts} attempts: {result.ErrorDetail}"));
                return;
            }
            await Task.Delay(BackoffFor(attempts), ct);
        }

        // Verifying
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Verifying, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Verifying, cmd.Version);

        var manifest2 = await ReadManifestAsync(cmd, ct);
        var verify = await _verifier.VerifyAsync(manifest2,
            _paths.StagingPath(cmd.BundleId!, cmd.Version!), VerificationMode.FullHash, ct);

        if (!verify.Success)
        {
            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.VerificationFailed, cmd.Version, ct);
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed,
                $"Verification failed: {verify.Detail}"));
            return;
        }

        // Move from staging → versions/
        Directory.Move(
            _paths.StagingPath(cmd.BundleId!, cmd.Version!),
            _paths.VersionPath(cmd.BundleId!, cmd.Version!));

        await _db.RecordInstalledVersionAsync(cmd.BundleId!, cmd.Version!, manifest2.GroupHash, ct);
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Staged, cmd.Version, ct);
        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.ReadyToActivate, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.ReadyToActivate, cmd.Version);

        // Phase 2: Stage command finishes here, returning Complete.
        // Activation requires a separate Activate command.
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
        await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
    }

    private async Task HandleActivateAsync(Command cmd, CancellationToken ct)
    {
        var state = await _db.GetBundleStateAsync(cmd.BundleId!, ct);
        if (state.State != BundleState.ReadyToActivate)
        {
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed,
                $"Cannot activate from state {state.State}"));
            return;
        }

        await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Activating, cmd.Version, ct);
        await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Activating, cmd.Version);

        var result = await _activator.ActivateAsync(cmd.BundleId!, cmd.Version!, ct);

        if (result.Success)
        {
            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.Active, cmd.Version, ct);
            await _hub.ReportStatusAsync(cmd.BundleId!, BundleState.Active, cmd.Version);
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
        }
        else
        {
            await _db.SetBundleStateAsync(cmd.BundleId!, BundleState.ActivationFailed, cmd.Version, ct);
            await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, result.ErrorDetail));
        }
        await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
    }

    private static TimeSpan BackoffFor(int attempt) =>
        attempt switch { 1 => TimeSpan.FromSeconds(1),
                         2 => TimeSpan.FromSeconds(5),
                         _ => TimeSpan.FromSeconds(30) };
}
```

### 11.4 Atomic Activation (Directory Swap)

```csharp
public sealed class DirectorySwapActivator : IActivator
{
    private readonly IAgentPaths _paths;
    private readonly ILogger<DirectorySwapActivator> _log;

    public async Task<ActivationResult> ActivateAsync(string bundleId, string version, CancellationToken ct)
    {
        var manifest = await ReadManifestAsync(bundleId, version, ct);

        if (manifest.Container == ContainerKind.Zip)
        {
            // Extract zip into versions/{bundleId}/{version}/extracted/
            var extractedPath = _paths.ExtractedPath(bundleId, version);
            var zipPath       = _paths.ArchivePath(bundleId, version, manifest.Archive!.Name);
            if (!Directory.Exists(extractedPath))
                ZipFile.ExtractToDirectory(zipPath, extractedPath);
        }

        // Repoint junction
        var targetRoot = _paths.ActiveJunction(bundleId);
        var newTarget = manifest.Container == ContainerKind.Zip
            ? _paths.ExtractedPath(bundleId, version)
            : _paths.RawFilePath(bundleId, version, manifest.File!.Name);

        try
        {
            await JunctionWriter.RepointAsync(targetRoot, newTarget);
        }
        catch (Exception ex)
        {
            return new ActivationResult(false, ex.Message);
        }

        return new ActivationResult(true, null);
    }
}
```

`JunctionWriter` uses `CreateSymbolicLink` Win32 API or `mklink /J` shell-out; the rename trick (create new junction at temp name + atomic rename over old) gives atomic activation. Details deferred to implementation.

### 11.5 Intent Dispatcher

When a new Intent is created (via `POST /api/deploy`), the dispatcher delivers immediately if the agent is online:

```csharp
public sealed class IntentDispatcher : IIntentDispatcher
{
    private readonly IHubContext<SyncHub> _hub;
    private readonly IFleetState _fleet;
    private readonly IIntentRepository _intents;

    public async Task DispatchAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return;     // agent offline; will replay on next Register

        var cmd = intent.ToCommand();
        await _hub.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intents.UpdateStateAsync(intent.IntentId, IntentState.Executing, ct);
    }
}
```

### 11.6 Agent Hub Proxy

```csharp
public sealed class HubProxy : IHubProxy
{
    private readonly HubConnection _conn;
    private readonly StateMachineRunner _runner;
    private readonly ILogger<HubProxy> _log;

    public HubProxy(IOptions<AgentOptions> opts, StateMachineRunner runner, ILogger<HubProxy> log)
    {
        _runner = runner;
        _log = log;

        _conn = new HubConnectionBuilder()
            .WithUrl($"{opts.Value.MasterUrl}/hubs/sync")
            .WithAutomaticReconnect(new IndefiniteRetryPolicy())
            .Build();

        _conn.On<Command>("ReceiveCommand", async cmd =>
        {
            _log.LogDebug("Received command {Id} {Action}", cmd.CommandId, cmd.Action);
            await _runner.EnqueueAsync(cmd);
        });

        _conn.Reconnected += async _ =>
        {
            await ReregisterAsync(CancellationToken.None);
        };
    }

    public async Task StartAsync(AgentOptions opts, IReadOnlyList<InstalledVersion> current, CancellationToken ct)
    {
        await _conn.StartAsync(ct);
        var resp = await _conn.InvokeAsync<RegisterResponse>("Register",
            new RegisterRequest(opts.AgentId, opts.Capabilities, current), ct);

        foreach (var cmd in resp.ReplayedCommands)
            await _runner.EnqueueAsync(cmd);
    }

    public Task ReportStatusAsync(string bundleId, BundleState state, string? version, int? pct = null) =>
        _conn.InvokeAsync("ReportStatus", new StatusReport(bundleId, state, version, pct, null));

    public Task AckAsync(CommandAck ack) =>
        _conn.InvokeAsync("AckCommand", ack);
}
```

---

## 12. Acceptance Tests

The test inventory for "Phase 2 done":

### 12.1 Master Unit Tests

| Test | Pass condition |
|---|---|
| `POST /api/bundles` with valid body | 201, bundle in registry |
| `POST /api/bundles` with duplicate id | 409 |
| `POST /api/bundles/{id}/versions` for unregistered bundle | 404 |
| `POST /api/bundles/{id}/versions ?autoRegister=true` for unregistered | 201, bundle auto-created |
| `POST /api/bundles/{id}/versions` twice with same content | 201 then 200 (idempotent) |
| `POST /api/bundles/{id}/versions` twice with different content | 201 then 409 |
| Snapshot write then process restart | All registered bundles and intents recovered |

### 12.2 Agent Unit Tests

| Test | Pass condition |
|---|---|
| Empty agent.db on startup | Schema created, RegisterRequest.CurrentVersions = [] |
| InstalledVersion row but no versions/ directory | Reconciler flags inconsistency, writes to operator queue via next Register |
| ReceiveCommand(Stage) idempotent: same command twice | Second call ack'd Complete without re-running transfer |
| Transfer succeeds → state Active | All state transitions persisted in BundleState; final InstalledVersion row exists |
| Transfer fails 3 times → state TransferFailed | LastError recorded; AckCommand(Failed) sent |
| Verification mismatch → state VerificationFailed | FailedFile row recorded; one retry; second failure terminal |

### 12.3 End-to-End

| Test | Pass condition |
|---|---|
| Single agent, single bundle, happy path | After deploy, state reaches Active on agent and master sees it |
| 3 agents, fleet deploy | All 3 reach Active within reasonable time |
| Agent killed mid-transfer | On restart and reconnect, transfer restarts; reaches Active |
| Master killed mid-transfer | On restart, agent reconnects; intent state matches; transfer completes |
| Cancel pending intent (agent offline) | Intent marked Cancelled; agent on reconnect does not receive the command |
| Cancel executing intent (agent online) | Agent receives Cancel, aborts current transfer, ack Complete |

### 12.4 Operator UI

| Test | Pass condition |
|---|---|
| Fresh open after 3 agents connected | Table shows 3 rows with `Online` |
| Mid-transfer state | Bundle column shows `Transferring (NN%)` and updates every 5s |
| Intent failure | Messages section shows the error |

---

## 13. Implementation Sequence

A suggested order within Phase 2. Each step independently testable.

1. **DTOs** in a shared library (`SyncSystem.Contracts`): `RegisterRequest`, `Command`, `StatusReport`, `CommandAck`, `BundleDefinition`, `PublishedVersion`, etc. Phase 1's `BundleManifest` is reused.
2. **Master state primitives** (`SyncSystem.Master.State`): `BundleRegistry`, `IntentRepository`, `FleetState`, `OperatorMessageQueue` — all in-memory, no persistence yet. Unit tests.
3. **Snapshot writer**: serialize state to JSON, load back. Atomic write. Test by snapshotting, mutating, reloading.
4. **`StateSnapshotService`**: hosted service, debounced writes. Test with critical-event triggers.
5. **REST endpoints — bundle registry** (no SignalR yet). `POST /api/bundles`, `GET`, `PUT`, `DELETE`. Tests against HTTP.
6. **REST endpoint — `POST /api/bundles/{id}/versions`**. Reads manifest from NAS, validates, records. Tests with Phase 1's CLI as input.
7. **Data plane endpoint** `/content/bundles/{*}` mapping to NAS. Test with curl.
8. **SignalR Hub `SyncHub`** with `Register`, `ReportStatus`, `AckCommand` methods. No `ReceiveCommand` dispatch yet.
9. **Agent skeleton**: Windows service, agent.db schema, HubProxy connecting to master with Register. Agents appear in `/api/status` after connect.
10. **`POST /api/deploy`** with `Agent` target. Creates intents; `IntentDispatcher` sends `ReceiveCommand`. Test against an agent that just acks.
11. **Stub `DirectHttpStubEngine`** in the agent. Downloads `bundle.zip` from master into staging.
12. **`StateMachineRunner`** with the Phase 2 state subset. Test with a real transfer.
13. **`Verifier`** implementation: re-hash each file in the extracted zip, compare to manifest. Test with intentional corruption.
14. **`DirectorySwapActivator`**: extract zip, repoint junction, atomic. Test on a real Windows directory.
15. **Activate command path** end-to-end: agent reaches `Active`, master sees `Complete`.
16. **Operator UI**: static HTML + JS polling. Verify the table populates correctly.
17. **Restart resilience tests** from §12.3.

After step 17, Phase 2 is complete. Phase 3 can build site config and identity mapping on top.

---

## 14. Open Questions for Implementation

A few decisions that can be deferred but should be made before Phase 2 starts coding:

- **Manifest fetch protocol on agent side**: in §11.3 the runner calls `ReadManifestAsync(cmd, ct)` separately from the bundle.zip download. The simplest implementation is a small HTTP GET against `/content/bundles/{id}/{ver}/manifest.json` before the main transfer. Confirm this matches your taste, or push it into the transfer engine as a two-step operation.

- **Activation path target for zip bundles in Phase 2**: the agent extracts zip into `versions/{bundleId}/{version}/extracted/` and points `active/{bundleId}` at that. The app data root for the consuming app is separate (`AppDataRoot` in agent.json). If you want a junction in the app's data tree (e.g. `C:\AppData\TerrainTextures` → agent's versions dir), that needs an extra step. Confirm preference.

- **In-place activation in Phase 2**: ChunkedHugeFile category uses `in-place` activation. Phase 2 will write the downloaded file directly to `activation.targetPath` (or default location). Confirm this is acceptable for the file types in question — there should be no app process holding open file handles during activation.

- **Operator UI hosting**: served from `wwwroot/` under the master process. No separate web server. OK?

- **Logging destination**: in Phase 2, both master and agent log to console (and Windows Event Log for service). No structured log aggregation. Defer log shipping to a later phase. OK?

These are minor; flag preferences and the build can proceed.
