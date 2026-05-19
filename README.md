# Sync

A distributed file deployment and synchronization system for a distributed game/simulation engine. Sync manages content distribution from a central NAS to up to ~200 Windows nodes across up to ~10 network segments, and collects per-node session recordings back to the NAS.

Built on **.NET 8**, **ASP.NET Core**, and **SignalR**. NAS-authoritative. No external dependencies beyond a Windows file share.

---

## Table of Contents

- [What it does](#what-it-does)
- [Core concepts](#core-concepts)
- [Architecture](#architecture)
- [Features](#features)
- [Components](#components)
- [Getting started](#getting-started)
- [Usage](#usage)
- [How it works](#how-it-works)
- [API surface](#api-surface)
- [Build phases](#build-phases)
- [What's out of scope](#whats-out-of-scope)

---

## What it does

Sync solves a specific shape of problem: you have a central content store (a NAS) holding versioned runtime assets, configs, datasets, and large pre-built blobs, and you need to keep ~200 Windows machines in agreement about which versions of which bundles are active on each machine — without melting the NAS, without blowing through Windows CAL limits, and without losing track of any in-flight work across process restarts.

It also runs in the other direction: when an app finishes a session, the participating nodes upload their per-node session recordings back to the NAS in chunked, resumable transfers.

The two flows are deliberately separate: downward distribution cascades through per-segment relays so the NAS is touched exactly once per published bundle version. Upward recording uploads go directly from each node to the master, because each node's contribution is unique and there's nothing to aggregate.

## Core concepts

**Bundle.** A named, versioned collection of files. Bundles have a `dataCategory` (`RuntimeAsset`, `Config`, `Dataset`, or `ChunkedHugeFile`), an `activationMode` (`atomic-directory-swap`, `in-place`, or `cooperative-hot-swap`), and a stable `bundleId`. Each version is immutable once published.

**Intent.** A persisted record of desired work: "bundle X version Y should be Active on agent Z." Intents are created via API, survive master and agent restarts, are visible to operators, and are cancellable. The system's central abstraction is **"Bundle version X should be active on node set Y under policy Z,"** and that abstraction is represented as an Intent.

**Agent.** A Windows service running on every machine in the fleet. Connects to the master via SignalR with automatic reconnect. Owns its local SQLite state DB and its local copy of any bundles it holds.

**Master.** A single ASP.NET Core process. Holds the bundle registry, the intent store, the fleet view, and the site config. The only SMB client in the system. Drives all coordination.

**Relay.** A regular agent designated by site config as the data-plane server for its segment. Pulls bundle bytes from the master once and serves them over HTTP to nodes in its segment. One relay per segment.

**Segment.** A single sub-LAN / broadcast domain. Intra-segment bandwidth is plentiful; inter-segment links are the constrained resource. Up to 10 segments per deployment.

**Publish gate.** The atomic moment a bundle version becomes valid. The CLI writes `published.json` last, after manifest and content are in place. Until that file exists, no reader treats the version as published.

**Site config.** A single canonical JSON file on the master describing topology (segments, agents, relays), identity mapping (`agentId` ↔ `logicalNodeId`), capabilities, and operational defaults. Reloadable at runtime; the master pushes per-agent slices over SignalR.

## Architecture

```
NAS  (Windows file server)
  Immutable published bundle versions, manifests
  Publish gate (published.json written last)
  Session recording archive

      ▲ SMB (1 session) or local FS
      │
Master  (ASP.NET Core, single process)
  SignalR Hub  /hubs/sync                  ← all agents connect here
  REST API     /api/...                    ← control plane
  Data plane   /content/...                ← bundle bytes, recording chunks
  Bundle registry, intent store, fleet state
  Pull cache (NAS reads happen once per bundle version)

      │ HTTP, byte-range capable
      ▼
Relays  (one per segment)
  SignalR client → master
  HTTP data plane → segment agents
  Local pull cache, LRU-evicted

      │ HTTP, byte-range capable
      ▼
Agents  (every other machine, Windows service)
  SignalR client → master
  Transfer + verify + activate engines
  Local SQLite (agent.db)
  Recording uploader (HTTP push → master)
```

**Three planes, deliberately separated:**

1. **Control plane** — SignalR + `/api/...`. Carries commands, status, events. No file bytes ever.
2. **Data plane** — `/content/...`. Carries bundle bytes and recording chunks. Byte-range capable. Resumable.
3. **State plane** — Master's JSON snapshot + each agent's SQLite. Independent persistence; either side can restart and resume.

**Key invariants:**

- The NAS is read exactly once per `(bundleId, version)`, regardless of fleet size.
- The master is the only SMB client.
- Each bundle crosses any inter-segment link at most once per segment.
- All desired work is a persisted Intent. No "fire and forget."
- Transfer and activation are always separate stages: `Stage → Verify → Activate`.

## Features

### Distribution

- **Cascading distribution** — NAS → master → per-segment relay → nodes. Bandwidth on each inter-segment link is amortized across all nodes in the destination segment.
- **Concurrent-request coalescing** — 10 agents requesting the same uncached version triggers one NAS read; the rest wait on the same fill.
- **Proactive cache warming** — when a deploy targets a non-master segment, the master pre-warms the relay's cache in parallel with dispatching commands to the segment's agents.
- **Presence-aware data source** — agents in a segment with an offline relay automatically fall back to the master; reconnection flips them back.
- **Byte-range resumable transfers** — network interruption resumes from where it left off, not from zero.
- **Chunked huge-file transfer** — for single files up to ~0.5 TB, parallel chunk download with per-chunk SHA-256 and per-chunk resume granularity. Lost progress on crash is bounded by chunks-in-flight (default 4 × 64 MB = 256 MB).
- **Single-pass stream-extract-verify** — zip bundles are extracted while computing per-file hashes; first mismatch aborts staging.

### Activation

- **Atomic directory swap** — the default for runtime assets. `active/{bundleId}` junction is repointed at the new version directory; old version stays on disk for rollback.
- **In-place activation** — for pre-built data blobs that must overwrite a fixed path.
- **Cooperative hot-swap** — for assets the consuming app is currently running but not actively using. The app posts `POST /api/safe-window`; when all logical nodes on an agent report safe for the bundle, the master signals the agent to swap.
- **Two-phase commit** — group-scoped deployments where all agents must activate together. Prepare phase brings everyone to `ReadyToActivate`; commit phase dispatches `Activate` to all simultaneously. Configurable failure policy: `RollbackAll` or `OperatorIntervention`.
- **Rollback** — `active/{bundleId}` repoints back to the previous version (retained on disk per the bundle's retention policy).

### Recordings

- **Per-node recording upload** — app declares files via `POST /api/recordings`; the agent zips and chunk-uploads to the master, which writes to NAS at `/Recordings/{sessionId}/{logicalNodeId}.zip`.
- **Resumable in both directions** — agent crash, master crash, network blip all resume from the last successful chunk.
- **Session finalize** — `POST /api/sessions/{sessionId}/finalize` writes `_session.json` with `status: "complete"` (all nodes uploaded) or, with `?force=true`, `status: "partial"` listing missing nodes.
- **Replay** — `POST /api/recordings/replay` dispatches a `RecordingDownload` intent to download a previously-uploaded session zip from the master back to a node and extract it.
- **NAS is a pure store** — recordings are never decompressed on the NAS; agents extract on replay.

### Coordination

- **Two-tier identity** — `agentId` for machine identity (SignalR routing, intent dispatch); `logicalNodeId` for app-facing identity (safe-window signals, recordings). One agent can host multiple logical nodes.
- **Group membership** — agents have at most one `currentGroupId`. Joining a group triggers `DesiredState` recomputation; group-scoped bundles auto-deploy.
- **Fleet sync window** — site config declares a daily window (e.g. `"01:00-05:00"`); during the window, the master auto-deploys the latest version of every fleet/capability-scoped bundle to every agent missing it, with per-segment concurrency limits. Mutually exclusive with active group memberships.
- **Site config reload** — `POST /api/config/reload` rereads the canonical JSON; the master diffs slices and pushes `ConfigUpdate` only to affected agents.

### Operations

- **Persisted intents survive restart** — master snapshots intents and bundle definitions to JSON; agents persist per-bundle state in SQLite (WAL mode). Either side restarts and reconstructs from the other.
- **Operator message queue** — warnings, errors, and noteworthy events accumulate in a queue exposed via `GET /api/messages`. Dismissible.
- **Garbage collection** — node-local versions, master pull cache, and NAS versions are all GC-able, with mandatory `POST /api/gc/preview` dry-run before `POST /api/gc/run`. Optional scheduled trigger.
- **Diagnostic bundle** — single-call snapshot of master + every connected agent's full state for troubleshooting.
- **Idempotency throughout** — client-supplied `intentId` makes repeated `POST /api/deploy` calls return the same intent; publishing the same `(bundleId, version, content)` twice is a no-op.

## Components

| Component | What it is | Where it runs |
|---|---|---|
| **Master** | ASP.NET Core process hosting SignalR hub, REST API, data-plane HTTP, orchestrator | One per fleet; optionally co-located with NAS |
| **Agent** | Windows service hosting SignalR client, transfer engines, activator | Every machine in the fleet (including relays) |
| **Relay** | An agent with `isRelay: true` in site config — additionally runs a data-plane HTTP listener serving its segment | One per segment |
| **syncpub** | CLI tool for publishing bundle versions to the NAS | Build pipelines, operator workstations |
| **Operator UI** | Web UI showing fleet state, intents, messages, sessions | Browser pointed at master |

## Getting started

### Prerequisites

- Windows machines for master, relays, and agents
- .NET 8 runtime on every machine
- A Windows file share accessible to the master (the NAS)
- A trusted network segment — **the entire system runs open; auth is out of scope for this revision**

### Layout on the NAS

```
{nas-root}/
  bundles/
    {bundleId}/
      versions/
        {version}/
          manifest.json
          published.json          ← the publish gate
          bundle.zip              ← or raw file for ChunkedHugeFile
      manifests/
      latest.json                 ← maintained by master
  recordings/
    {sessionId}/
      {logicalNodeId}.zip
      _session.json               ← session marker
```

### Installing

1. Drop the master binaries on the master host. Configure `appsettings.json` with `NasRoot` (UNC or local path), `DataRoot`, `LogsRoot`. Start the master.
2. Drop the agent binaries on each fleet machine. Configure `appsettings.json` with the master URL, `AgentId`, and `DataRoot`. Install as a Windows service. Start.
3. Write `site-config.json` on the master describing your segments, agents (which is a relay, which logical nodes each hosts, capabilities), and operational defaults. `POST /api/config/reload` to apply.

A more detailed install/config guide lives separately; this README focuses on what the system *is* and *does*.

## Usage

### Publishing a bundle version

Use the `syncpub` CLI. It runs on any machine with access to the NAS (UNC or local), validates inputs, packages content, writes the manifest, atomically moves the draft to its final location, and writes `published.json` last to open the gate.

```
syncpub publish TerrainTextures v42 \
  --source-dir D:\build\textures\v42 \
  --category RuntimeAsset \
  --nas-root \\nas\sync \
  --activation atomic-directory-swap \
  --master-url http://master.local:8080
```

The CLI is idempotent: re-running with the same `(bundleId, version)` and unchanged content reports success without re-uploading. Re-running with the same version but different content fails unless `--force` is passed.

Other `syncpub` commands:

```
syncpub verify   TerrainTextures v42 --nas-root \\nas\sync --level 4
syncpub list     --nas-root \\nas\sync
syncpub info     TerrainTextures v42 --nas-root \\nas\sync
syncpub clean-drafts --nas-root \\nas\sync --older-than 24h
syncpub notify-only TerrainTextures v42 --nas-root \\nas\sync --master-url http://master.local:8080
```

### Deploying

```bash
curl -X POST http://master.local:8080/api/deploy \
  -H 'Content-Type: application/json' \
  -d '{
    "intentId": "11111111-1111-1111-1111-111111111111",
    "bundleId": "TerrainTextures",
    "version":  "v42",
    "target":   { "type": "LogicalNode", "logicalNodeIds": [42, 43] },
    "priority": "Normal"
  }'
```

The master returns `202 Accepted` with the `intentId` and the resolved agent list. Poll `GET /api/intents/{intentId}` for progress, or watch `GET /api/status` for the full fleet view.

`target.type` accepts `Fleet`, `Group`, `Capability`, `LogicalNode`, or `Agent`.

### Setting group membership

The session manager assigns groups when a session starts:

```bash
curl -X POST http://master.local:8080/api/membership \
  -H 'Content-Type: application/json' \
  -d '{ "logicalNodeId": 42, "groupId": "session-A" }'
```

Group-scoped bundles auto-deploy to newly-joined agents. Clearing membership (`"groupId": null`) is always allowed.

### Enabling the fleet sync window

Either configure `operational.fleetSyncWindow: "01:00-05:00"` in site config and reload, or toggle manually:

```bash
curl -X POST http://master.local:8080/api/fleet-sync-mode \
  -d '{ "enabled": true }'
```

While the gate is on, new group memberships are refused (409). In-flight transfers continue when the window closes; new dispatches stop.

### Garbage collection

```bash
# Dry run first — always
curl -X POST http://master.local:8080/api/gc/preview
# Authorize the run
curl -X POST http://master.local:8080/api/gc/run
```

GC covers node-local versions, master cache, and NAS bundle versions. Recordings are never GC'd; they're deleted only via explicit `DELETE /api/sessions/{id}`.

## How it works

### Deploy flow

```
operator             master                 relay-A              agent (segment A)
   │                    │                       │                       │
   │ POST /api/deploy   │                       │                       │
   │ ──────────────────▶│                       │                       │
   │                    │ create Intent         │                       │
   │ 202 Accepted       │ resolve target        │                       │
   │ ◀──────────────────│                       │                       │
   │                    │                       │                       │
   │                    │ CacheWarm cmd (SignalR)                       │
   │                    │ ─────────────────────▶│                       │
   │                    │                       │ GET /content/...      │
   │                    │ ◀ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ │  (one NAS read)       │
   │                    │ ─ ─ bytes ─ ─ ─ ─ ─ ─▶│ cache fills           │
   │                    │                       │                       │
   │                    │ ReceiveCommand(Stage) │                       │
   │                    │ ──────────────────────┼──────────────────────▶│
   │                    │                       │                       │
   │                    │                       │ GET /content/...      │
   │                    │                       │ ◀──────────────────── │
   │                    │                       │ ─ ─ bytes ─ ─ ─ ─ ─ ─▶│
   │                    │                       │                       │
   │                    │ ReportStatus(Verifying, Staged, ReadyToActivate)
   │                    │ ◀ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─│
   │                    │                       │                       │
   │                    │ ReceiveCommand(Activate)                      │
   │                    │ ──────────────────────┼──────────────────────▶│
   │                    │                       │                       │
   │                    │                       │                       │ atomic swap
   │                    │                       │                       │ junction → v42
   │                    │ ReportStatus(Active)  │                       │
   │                    │ ◀ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─ ─│
```

### Agent state machine (per bundle)

```
Unknown → Queued → Transferring → Transferred → Verifying → Staged
                                                              │
                                            ReadyToActivate ◀─┘
                                                  │
                                  ┌───────────────┴───────────────┐
                                  ▼                               ▼
                              Activating                AwaitingSafeWindow
                                  │                               │
                                  │                               ▼
                                  │                          Activating
                                  ▼                               ▼
                               Active ◀────────────────────────────
```

The agent persists state in `agent.db` (SQLite, WAL mode). On restart, it reads `BundleState`, reconciles the filesystem, replays any `PendingIntent` rows the master didn't get an ack for, and reconnects.

### Recordings flow

```
app calls POST /api/recordings { sessionId, logicalNodeId, files: [...] }
  → master creates RecordingUpload intent, sends UploadRecording to agent
agent zips the files into a temp .zip
agent chunked PUT to /content/recordings/{sessionId}/{ln}/chunks/{N}
  → master verifies per-chunk SHA-256, writes to _staging/
agent POST /content/recordings/{sessionId}/{ln}/complete
  → master verifies all chunks present + final SHA, atomic move to NAS
agent AckCommand(Complete); deletes temp zip
later: app calls POST /api/sessions/{sessionId}/finalize
  → if all expected nodes uploaded: write _session.json status=complete
  → else 409, or with ?force=true: status=partial
```

### Restart resilience

| Side restarts | Other side does | Result |
|---|---|---|
| Master crash | Agents reconnect, call `Register`, send current state | Master rebuilds fleet view, re-delivers Pending intents |
| Agent crash | Agent rehydrates from `agent.db`, reports current state on `Register` | Master replays any commands not acked, agent skips already-done work |
| Both crash | Each restarts independently | They converge on reconnect |
| Mid-transfer | Either side restarts | Byte-range resume from `BytesDownloaded`; chunked transfers resume from last verified `ChunkState` row |
| Mid-upload | Agent or master restarts | Resume from `NextChunkIndex`; chunk PUTs are idempotent |

## API surface

A summary. Full request/response schemas are in `sync_system_api_spec.md`.

### Bundle registry

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/bundles` | Register a bundle |
| GET | `/api/bundles` | List bundles |
| GET | `/api/bundles/{bundleId}` | Bundle detail incl. all versions |
| PUT | `/api/bundles/{bundleId}` | Update mutable fields |
| DELETE | `/api/bundles/{bundleId}` | Deregister (refused if any Active version) |
| POST | `/api/bundles/{bundleId}/versions` | Publish notification from `syncpub` |
| POST | `/api/bundles/rescan` | Rescan NAS for newly-published versions |

### Deployment

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/deploy` | Create a deploy intent |
| GET | `/api/intents` | List intents (filterable) |
| GET | `/api/intents/{intentId}` | Intent detail |
| DELETE | `/api/intents/{intentId}` | Cancel |
| POST | `/api/intents/{intentId}/retry` | Retry a failed intent |
| GET | `/api/transactions` | List coordinated transactions |
| GET | `/api/transactions/{txId}` | Transaction detail |
| POST | `/api/transactions/{txId}/cancel` | Cancel |
| POST | `/api/transactions/{txId}/force-commit` | Force commit |

### Coordination

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/membership` | Set or clear an agent's group |
| POST | `/api/fleet-sync-mode` | Toggle fleet sync window manually |
| POST | `/api/safe-window` | App-asserted safe-window flag |
| POST | `/api/config/reload` | Reread site config |
| GET | `/api/groups/{groupId}/readiness` | Session-ready gate |

### Recordings

| Method | Path | Purpose |
|---|---|---|
| POST | `/api/recordings` | Declare files for one node's contribution |
| POST | `/api/sessions/{sessionId}/finalize` | Mark session complete (or partial with `?force`) |
| GET | `/api/sessions` | List sessions |
| GET | `/api/sessions/{sessionId}` | Session detail |
| DELETE | `/api/sessions/{sessionId}` | Delete session and broadcast `EvictSession` |
| POST | `/api/recordings/replay` | Dispatch a replay download |

### Status and operations

| Method | Path | Purpose |
|---|---|---|
| GET | `/api/status` | Full fleet state |
| GET | `/api/status/{agentId}` | Single agent state |
| GET | `/api/messages` | Operator message queue |
| DELETE | `/api/messages/{messageId}` | Dismiss |
| POST | `/api/gc/preview` | Dry-run GC |
| POST | `/api/gc/run` | Execute GC |

### Data plane

| Method | Path | Purpose |
|---|---|---|
| GET | `/content/bundles/{bundleId}/{version}/{path...}` | Bundle bytes; byte-range capable |
| PUT | `/content/recordings/{sessionId}/{logicalNodeId}/chunks/{N}` | Upload one recording chunk |
| POST | `/content/recordings/{sessionId}/{logicalNodeId}/complete` | Finalize an upload |

Relays serve the same `GET /content/bundles/...` paths from their local cache.

### SignalR hub (`/hubs/sync`)

**Agent → Master:** `Register`, `ReportStatus`, `AckCommand`.

**Master → Agent:** `ReceiveCommand` (Stage, Activate, Cancel, Verify, Rollback, UploadRecording, DownloadRecording, EvictSession, CacheWarm, ConfigUpdate, SignalSafeWindow, SetFleetSyncMode, Deregister).

## Build phases

The system is built in 11 phases, each independently useful and testable. The phase docs are the authoritative source for implementation detail.

| Phase | Theme |
|---|---|
| **1** | NAS layout, manifest schema, `syncpub` publish gate |
| **2** | Master skeleton, agent state machine, stub transfer |
| **3** | Site config, two-tier identity, group membership |
| **4** | `DirectHttp` engine, master pull cache, zip stream-extract-verify |
| **5** | Cascading via per-segment relays; CAL invariants |
| **6** | Cooperative safe-window activation, AND fan-in across logical nodes |
| **7** | Chunked huge-file transfer with per-chunk resume |
| **8** | Recordings upload, session finalize, replay |
| **9** | Two-phase commit, rollback, session-ready gating |
| **10** | Fleet sync window scheduler, time-driven dispatch |
| **11** | Garbage collection with dry-run preview, scheduled GC |

A full integration test framework exercises the production binaries (not in-process mocks) on a single development machine, with simulated multi-machine topologies, sparse-file support for huge-file scenarios, and `TimeProvider`-driven time control.

## What's out of scope

These were explicitly deferred for this revision:

- **Authentication / authorization** — the entire control and data plane runs open. Deploy on a trusted segment.
- **Master HA / failover** — extended master outage is a stop-the-line condition. No standby is designed in.
- **Executable / agent updates** — file data distribution only. Agent binaries follow a separate update cycle.
- **Multi-master or multi-NAS topologies** — single NAS, single master.
- **Multiple relays per segment, cross-segment failover** — not planned.
- **Multi-bundle transactions** — a Phase 9 transaction is one bundle, one version, many agents.

