# Sync System Integration Guide

*A practical guide for developers integrating the sync system into their content pipeline and operational fleet.*

*Companion to the system design documents. Where this guide says "how to do X," the relevant system design says "why X is designed this way."*

---

## How to Read This Guide

This document has three parts:

- **Part I — Tutorial.** A linear walk-through. Pick a quiet hour, open a terminal, and follow along. By the end, you'll have a working two-agent fleet that you can deploy bundles to, observe via REST, and recover from failures. Chapters build on each other; reading them out of order will leave gaps.
- **Part II — Reference.** Every CLI flag, every HTTP endpoint, every config field. Use this when you already know what you want and need to look up the exact syntax.
- **Part III — Operations.** Diagnostics, failure recovery, performance tuning, networking and firewall topics. Use this when something has gone wrong and you need to figure out why.

The tutorial uses a **continuous worked example**: a flight-simulator company called Aeropak is deploying scenarios to render nodes. Their bundles are `TerrainTextures` (large RuntimeAsset), `ScenarioA-Config` (small Config), and `TerrainDatabase` (multi-GB ChunkedHugeFile). Their agents are named `SIM-01` through `SIM-04`, with `REL-A` as the relay for one segment. Every example uses these names — when you see `SIM-01`, that's the same agent throughout.

This guide assumes you've read no system design documents. If you want the "why" behind a design choice, the system design docs are the source of truth; this guide is the source of "how do I actually use this thing."

---

## Table of Contents

### Part I — Tutorial

1. **What This System Does (and Doesn't Do)**
   1.1 The problem the system solves
   1.2 The four data categories with concrete examples
   1.3 The cascade: NAS → master → relay → agent
   1.4 Mental model: declarative state, not commands
   1.5 What this system is not
   1.6 When to use it; when to use something else

2. **Your First Publish — No Master Yet**
   2.1 Setting up a local NAS directory
   2.2 Building test source files for Aeropak's `ScenarioA-Config`
   2.3 Running `syncpub publish` — annotated command
   2.4 Touring the resulting NAS layout
   2.5 Reading `manifest.json`, field by field
   2.6 Verifying integrity with `syncpub verify`
   2.7 Re-publishing the same version: idempotency
   2.8 Common gotchas: case sensitivity, path separators, reserved names

3. **Master Up, First Deploy**
   3.1 Configuring the master process (`appsettings.json` walk-through)
   3.2 Starting the master, checking health
   3.3 Registering Aeropak's bundle with `POST /api/bundles`
   3.4 Publishing a version through `POST /api/bundles/{id}/versions`
   3.5 Starting `SIM-01` with a minimal `agent.json`
   3.6 Observing the fleet: `GET /api/status`
   3.7 First deploy: `POST /api/deploy` with `target.type = "Agent"`
   3.8 Tracing the intent: `GET /api/intents/{id}` showing state transitions
   3.9 Finding the bundle on `SIM-01`'s disk
   3.10 What the `active/` junction points at
   3.11 What happens if the master restarts mid-transfer

4. **Multiple Agents, Membership, and Groups**
   4.1 Adding `SIM-02` and `SIM-03` to the fleet
   4.2 Site config: capabilities, segments, logical nodes
   4.3 Assigning agents to a group: `POST /api/membership`
   4.4 Listing group membership: `GET /api/membership/agents`
   4.5 The five target types — when to use which
   4.6 Auto-deploy on group join
   4.7 Why Aeropak uses groups for per-session scenarios

5. **Relays and the Cascade**
   5.1 Why relays exist: segment bandwidth and master fan-out
   5.2 Promoting an agent to relay role (the `REL-A` setup)
   5.3 Site config: declaring segments and relay assignments
   5.4 What changes in the deploy flow (transparent to caller)
   5.5 Inspecting relay cache state: `GET /api/cache/status`
   5.6 The CAL invariant in plain English

6. **Coordinated Deploys — Two-Phase Commit**
   6.1 When you need this: session-coordinated activation
   6.2 The two-phase model: Prepare, then Commit
   6.3 `POST /api/deploy` with `requireCoordination: true`
   6.4 `failurePolicy`: `RollbackAll` vs `OperatorIntervention`
   6.5 Watching a transaction: states, sub-intents, the trace endpoint
   6.6 Operator endpoints: `commit?force=true`, `DELETE`, `rollback`
   6.7 Cooperative-hot-swap activation and safe-window signals
   6.8 Group-readiness polling: `GET /api/groups/{id}/readiness`

7. **Recordings — Upward Data Flow**
   7.1 The reverse direction: agent → master → NAS
   7.2 The per-LN model — one zip per logical node
   7.3 Declaring a recording: `POST /api/recordings`
   7.4 The chunked-PUT data plane (mechanical detail)
   7.5 Finalizing: `Complete` vs `Partial` with `?force=true`
   7.6 Replay via `RecordingDownload` intent
   7.7 Listing sessions: `GET /api/sessions`
   7.8 Deleting: the `EvictSession` broadcast
   7.9 Aeropak's workflow: recording a training session for review

8. **Fleet Sync Window**
   8.1 The use case: nightly bulk-refresh without operator action
   8.2 Configuring the window string and per-segment concurrency
   8.3 Previewing before enabling: `GET /api/fleet-sync-mode/preview`
   8.4 Enabling and monitoring: `GET /api/fleet-sync-mode`
   8.5 Mutual exclusion with active groups (the strict 409 gate)
   8.6 Window expiry behavior with `stopAtWindowEnd`

9. **Garbage Collection**
   9.1 What GC does (and what it doesn't — recordings are operator-owned)
   9.2 Configuring schedule, retention, and deferral
   9.3 Previewing impact: `POST /api/gc/preview`
   9.4 Manual run: `POST /api/gc/run`
   9.5 History and post-hoc inspection: `GET /api/gc/history`
   9.6 Recovery from `_trash`

10. **Tying It Together — Aeropak's Full Daily Cycle**
    10.1 Morning: publish day's scenarios via CI pipeline
    10.2 Daytime: per-session group assignments + coordinated deploys
    10.3 Evening: end-of-day recording uploads
    10.4 Overnight: fleet sync window for non-critical updates
    10.5 Early morning: scheduled GC

### Part II — Reference

11. **CLI Reference: `syncpub`**
    11.1 `syncpub publish` — full flag reference with examples
    11.2 `syncpub verify` — verification levels 1–5
    11.3 `syncpub list` and `syncpub info`
    11.4 `syncpub clean-drafts` and `syncpub clean-orphans`
    11.5 `syncpub notify-only` — re-trigger master notification
    11.6 Exit codes reference
    11.7 Environment variables, log file locations

12. **HTTP API Reference**
    12.1 Bundles: `/api/bundles/*`
    12.2 Versions: `/api/bundles/{id}/versions/*`
    12.3 Deploy and intents: `/api/deploy`, `/api/intents/*`
    12.4 Membership: `/api/membership`, `/api/membership/agents`
    12.5 Fleet observation: `/api/status`, `/api/fleet/*`
    12.6 Transactions: `/api/transactions/*`
    12.7 Groups: `/api/groups/{id}/readiness`
    12.8 Recordings: `/api/recordings`, `/api/sessions/*`, content data plane
    12.9 Fleet sync: `/api/fleet-sync-mode`, `/api/fleet-sync-mode/preview`
    12.10 GC: `/api/gc/{status,preview,run,history,runs}`
    12.11 Cache: `/api/cache/{status,evict}`
    12.12 Config: `/api/config`, `/api/config/reload`
    12.13 Diagnostics: `/api/messages`, `/api/test/*` (where appropriate)
    12.14 Common error codes and body shapes

13. **NAS Layout Reference**
    13.1 The root tree
    13.2 `bundles/{bundleId}/` — what each file and subdir means
    13.3 `Recordings/{sessionId}/` — session layout
    13.4 The three staging areas: `_draft/`, `_staging/`, `_trash/`
    13.5 Atomic operation rules
    13.6 Volume and path-length constraints

14. **State Machine Reference**
    14.1 Per-bundle agent states (full table)
    14.2 Intent states (Pending, Executing, Complete, Failed, Cancelled)
    14.3 `TransactionState` (Pending → Complete; failure branches)
    14.4 `AgentTxStage` and its relationship to `BundleState`
    14.5 `SessionStatus` for recordings
    14.6 State diagrams (full SVGs for the complex ones)

15. **Configuration Reference**
    15.1 Master `appsettings.json` — every key, default, valid range
    15.2 Agent `agent.json` — every key
    15.3 Site config — full schema
    15.4 The relationship between master config, agent config, and site config
    15.5 Defaults table

### Part III — Operations

16. **Diagnostics and Observability**
    16.1 `GET /api/messages` — the operator message queue
    16.2 The diagnostic bundle: `POST /api/test/diagnostic-bundle`
    16.3 Reading per-agent state: agent self-report endpoints
    16.4 Inspecting snapshots without restarting
    16.5 Log file structure (master, agent, relay, syncpub)
    16.6 Tracing a single intent end-to-end across processes

17. **Failure Recovery Cookbook**
    17.1 Master crash during a transfer — what survives, what doesn't
    17.2 Agent unreachable — diagnosis and recovery
    17.3 Stuck intent in `Executing` — flowchart
    17.4 "I deleted a published version" — recovery from `_trash`
    17.5 Transaction stuck in `AwaitingOperator` — operator decision matrix
    17.6 Recording session won't finalize — diagnosis
    17.7 Disk full on agent — GC or manual eviction
    17.8 NAS unreachable — fail-safe behaviour and recovery
    17.9 Snapshot file corrupted — rebuild procedure

18. **Performance and Capacity**
    18.1 Chunked huge-file behaviour and tuning
    18.2 The pull cache and CAL invariant
    18.3 Per-segment concurrency tuning
    18.4 Bandwidth shaping (cooperation with external QoS)
    18.5 Sizing relay caches
    18.6 Snapshot file size and write frequency

19. **Networking and Firewall**
    19.1 Production: binding, port choices, network segments
    19.2 Local development: 127.0.0.1 and the Windows Firewall dialog
    19.3 SignalR keepalives, reconnect, transport fallback
    19.4 SMB/NAS access requirements
    19.5 Worked example: opening firewall rules for a typical deployment

20. **Security Notes**
    20.1 The "trusted segment" assumption
    20.2 What's authenticated, what isn't
    20.3 NAS access control
    20.4 Audit trail: what's logged, what's not

### Appendices

A. **Glossary** — every term used in this guide
B. **Migration from earlier versions** — schema versioning, upgrade paths
C. **Example Pipelines** — CI/CD integration recipes for common build systems
D. **Index** — by concept and by endpoint

---

# PART I — TUTORIAL

---

## Chapter 1 — What This System Does (and Doesn't Do)

Before you write any integration code, it's worth a few pages making sure this is the right tool for your problem. The sync system makes very specific tradeoffs; if your needs don't fit those tradeoffs, you'll spend a long time being frustrated.

### 1.1 The Problem the System Solves

Imagine Aeropak's situation: they have 40 render nodes scattered across a few server racks. Every night, their build pipeline produces fresh content — new texture packs, updated scenario configs, refreshed weather models, occasionally a multi-gigabyte terrain database. By 6 AM, every render node needs the right version of every relevant bundle activated and ready for the morning's training sessions.

The straightforward approach — write a script that SCPs files to each node — falls apart at multiple points:

- One render node was offline overnight. Did it miss its update?
- A network blip dropped half the terrain database mid-transfer. Now what?
- Some bundles need *all* nodes to activate the same version at the same instant (for coordinated simulations); others need each node to switch when it's safe (when no flight session is running on that node).
- 40 nodes downloading the same 8 GB texture pack from a central server saturates the uplink.
- The next morning, a flight instructor asks "what version of scenario A is SIM-23 running?" Nobody knows because there's no record.

The sync system addresses these by treating bundle deployment as **state convergence** rather than file transfer. You tell the master "bundle X version Y should be active on agents A, B, C." The master figures out how to get there. Network blips, agent restarts, master restarts, partial failures — the system grinds toward the declared state. If you want to know what's deployed where, you query the master.

### 1.2 The Four Data Categories

Bundles fall into one of four categories. Picking the right one matters because it affects defaults for compression, chunking, activation, and verification.

**`RuntimeAsset`** — Many files that an application loads at runtime. Textures, meshes, shaders, audio. Typically tens of MB to a few GB, with hundreds or thousands of individual files. Aeropak's `TerrainTextures` is this.

- Container: `zip` (compressed)
- Activation: `atomic-directory-swap` (junction repoint)
- Why: many small files compress well; junction swap is instant and atomic.

**`Config`** — Small text or binary configuration data. JSON, YAML, INI files. Usually KB-range. Aeropak's `ScenarioA-Config` is this.

- Container: `zip` (compressed)
- Activation: `atomic-directory-swap`
- Why: small enough that the overhead of zipping is negligible; the application typically reads these once at startup.

**`Dataset`** — Read-only reference data that an app loads at startup. A weather model, a sensor calibration table. Often binary, moderate size (hundreds of MB).

- Container: `zip` (less aggressive compression, since binary data often doesn't compress)
- Activation: `atomic-directory-swap`
- Why: needs verification before use, but doesn't need per-file granularity.

**`ChunkedHugeFile`** — One single large file. Multi-GB. Cannot be zipped (or if it could, the compression wouldn't help). Aeropak's `TerrainDatabase` is this.

- Container: `none` (raw file)
- Activation: `in-place` (file overwrite, not directory swap)
- Why: single file, so directory swap is the wrong shape; chunked transfer with parallel chunks needed for performance.

You'll see these categories everywhere — in `syncpub --category`, in API requests, in agent state machine behavior. They're not labels; they change the system's behavior.

### 1.3 The Cascade: NAS → Master → Relay → Agent

The system has four roles, arranged in a tree:

```
                    ┌─────────┐
                    │   NAS   │   bundles + recordings on shared storage
                    └────┬────┘
                         │
                    ┌────▼────┐
                    │ Master  │   the brain; tracks state, dispatches commands
                    └────┬────┘
                         │
              ┌──────────┼──────────┐
              │                     │
         ┌────▼────┐           ┌────▼────┐
         │ Relay   │           │ Relay   │   per-segment cache; optional but common
         │  REL-A  │           │  REL-B  │
         └────┬────┘           └────┬────┘
              │                     │
        ┌─────┴────┐           ┌────┴────┐
        │          │           │         │
     ┌──▼──┐    ┌──▼──┐     ┌──▼──┐   ┌──▼──┐
     │SIM-1│    │SIM-2│     │SIM-3│   │SIM-4│   agents on render nodes
     └─────┘    └─────┘     └─────┘   └─────┘
```

- **NAS**: shared file storage holding all bundles and recordings. Usually SMB; can also be a local directory if the master is co-located.
- **Master**: the single source of truth for "what's deployed where." Single process. Tracks fleet state, dispatches commands, persists snapshots so it can recover from a restart.
- **Relay**: a special agent that caches bundles for its segment. Optional in single-segment deployments; valuable when you have many agents across multiple network segments.
- **Agent**: runs on each node that needs bundles. Connects to master via SignalR; downloads bundles from its relay (or master in single-segment).

Data flows down: NAS → master → relay → agent. Recordings flow up: agent → master → NAS. Relays are involved only on the way down.

### 1.4 Mental Model: Declarative State, Not Commands

This is the most important concept in the system. The sync system doesn't process commands like "transfer this file." It maintains **declared state**: "bundle X version Y should be active on agent Z."

When you call `POST /api/deploy`, you're not telling the master to do something *right now*. You're telling it that the future state should include this deployment. The master then figures out the steps to get there — and keeps trying, across restarts and failures, until the declared state matches reality.

Consequences:

- **Idempotency is free.** Sending the same `POST /api/deploy` twice produces the same outcome; the master deduplicates by intent ID.
- **Restart resilience is built in.** If the master crashes mid-deploy, on restart it reads its snapshot, sees the intent is still `Executing`, and resumes.
- **You can never directly "make X happen now."** You declare desired state. The master makes it happen as soon as it's able.

If you have a mental model of "command queue" — "I told it to deploy, why hasn't it deployed yet?" — adjust it. The right model is "I declared a target state; the master is converging to it. If it's not converging, that's a bug or a misconfiguration."

### 1.5 What This System Is Not

To save you research time later, here's what the sync system **deliberately doesn't do**:

- **It's not a CDN.** It's not optimized for many independent clients requesting different content. It's optimized for a known fleet receiving coordinated updates.
- **It's not Dropbox-style sync.** Bundles are versioned and immutable. You don't edit files in-place; you publish a new version.
- **It's not a service mesh.** It doesn't carry RPC traffic between your applications. Once a bundle is activated, your application reads files from disk normally.
- **It's not a deployment orchestrator** for arbitrary processes. It moves bundle files and signals "this version is now active." It doesn't restart services, run health checks, or do blue-green deploys at the process level.
- **It's not multi-master.** Exactly one master process per fleet. Failover, if you need it, is operator-driven (stop the master, copy the snapshot, start a new master).
- **It's not internet-scale.** It assumes a trusted network segment. Agents and master speak unauthenticated HTTP and SignalR by default.

### 1.6 When to Use It, When to Use Something Else

**Use this system when:**

- You have a known, enumerable fleet (tens to low hundreds of nodes)
- You're deploying versioned bundles (not arbitrary file changes)
- You need coordinated activation (some bundles must activate simultaneously across many nodes)
- You need restart resilience (transfers must survive node and master restarts)
- The fleet is on a trusted network segment

**Use something else when:**

- You're shipping software to thousands of customers (use a CDN with cache invalidation)
- You're syncing user documents (use a file-sync product)
- You need authenticated, end-to-end-encrypted distribution to untrusted clients (build a different system, or use a content distribution service)
- Your deployment unit is a running service, not a file bundle (use Kubernetes, Nomad, or similar)

### 1.7 Prerequisites for the Tutorial

To follow chapters 2-10:

- **.NET 8 SDK** installed
- **Windows 10/11 or Windows Server 2019+** (the system targets Windows; it'll mostly work on Linux but some Windows-specific behavior — junctions, file locking — won't replicate cleanly)
- **The sync system binaries**: `syncpub.exe`, `SyncMaster.dll`, `SyncAgent.dll`. If you've built from source, they're in your build output; if you've installed a release, they're in the install directory.
- **A working directory** with enough space for ~5 GB of test bundles (we'll use `D:\aeropak-*` paths throughout)
- **PowerShell 5.1 or newer**, or your shell of choice — examples are PowerShell but translate easily

You don't need an actual NAS to follow along — we'll use local directories with NAS-like layout.

### What You Just Learned

- The sync system delivers versioned bundles to a fleet of nodes via a NAS → master → relay → agent cascade
- Four data categories (`RuntimeAsset`, `Config`, `Dataset`, `ChunkedHugeFile`) drive defaults across the system
- The model is **declarative** — you state desired fleet state, the master converges to it
- It's not a CDN, not a generic deploy tool, not multi-master, not internet-scale

### What's Next

Chapter 2 covers the static side: publishing a bundle to a "NAS" (local directory) with no master involved at all. By the end of it you'll understand the on-disk format that everything downstream consumes.

---

## Chapter 2 — Your First Publish (No Master Yet)

The sync system has two sides:

- **Static side**: bundles on a NAS. They sit there until something moves them.
- **Dynamic side**: a master process, agents, and the protocol that gets bundles from the NAS onto agents.

This chapter is about the static side only. By the end you'll have a published bundle on a local "NAS" directory, and you'll understand the layout well enough to navigate it without a guide. We won't run a master process at all — that's chapter 3.

We're building Aeropak's first scenario config bundle: `ScenarioA-Config`, version `r12345`.

### 2.1 Setting Up a Local NAS Directory

In production, the NAS is a shared directory on a file server, accessed via SMB (`\\nas\sync`). For learning, we'll use a local directory and pretend it's the NAS. The system genuinely doesn't care.

Create the directory:

```powershell
> mkdir D:\aeropak-nas
```

That's it. The sync system creates everything else inside it on demand. The directory needs to be on a volume with enough space for the bundles you intend to publish — Aeropak's `ScenarioA-Config` is tiny (KB range); their `TerrainDatabase` is gigabytes.

### 2.2 Building Test Source Files

A bundle is a directory of files. The bundle's `dataCategory` determines what kind of content the system expects:

| Category | What's inside | Aeropak example |
|---|---|---|
| `Config` | Small text files (JSON, YAML, INI) | `ScenarioA-Config` |
| `RuntimeAsset` | Many binary or text files (textures, meshes, shaders) | `TerrainTextures` |
| `Dataset` | Read-only data that an app loads at startup | A weather model lookup table |
| `ChunkedHugeFile` | One single large file, possibly multi-GB | `TerrainDatabase` |

For `ScenarioA-Config`, create three small files:

```powershell
> mkdir D:\aeropak-build\scenarioA
> Set-Content D:\aeropak-build\scenarioA\airfield.json '{"name": "KSFO", "elevation_ft": 13}'
> Set-Content D:\aeropak-build\scenarioA\weather.json '{"wind_kt": 12, "visibility_mi": 10}'
> mkdir D:\aeropak-build\scenarioA\traffic
> Set-Content D:\aeropak-build\scenarioA\traffic\airliners.json '[{"id":"UAL451","type":"A320"}]'
```

This is the **source directory** — what your build system produces. `syncpub` reads from here and writes to the NAS.

### 2.3 Running `syncpub publish`

Here's the command, annotated:

```
> syncpub publish ScenarioA-Config r12345 `
    --source-dir D:\aeropak-build\scenarioA `
    --category Config `
    --container zip `
    --nas-root D:\aeropak-nas `
    --activation atomic-directory-swap `
    --target-path Data\Configs\ScenarioA `
    --description "Aeropak scenario A, build r12345"
```

Decoded:

- `publish ScenarioA-Config r12345` — the bundle's id and version. Both are case-sensitive strings, max 128 chars each. The bundle id is the stable name; the version is whatever string your build system produces. Aeropak uses `r{build-number}`.
- `--source-dir` — the directory whose contents become the bundle.
- `--category Config` — declares this is small config data. Affects defaults (compression, chunking) and how it's served downstream.
- `--container zip` — pack everything into a single zip file. The alternative `--container none` is used for `ChunkedHugeFile`.
- `--nas-root` — where to write the result. UNC paths (`\\nas\sync`) work too.
- `--activation atomic-directory-swap` — tells downstream agents to swap a directory junction when activating. Other modes: `in-place` (overwrite files; for `ChunkedHugeFile`), `cooperative-hot-swap` (wait for app to signal a safe window; see chapter 6).
- `--target-path Data\Configs\ScenarioA` — relative to the app's data root on the agent. After activation, the contents will appear under `{appDataRoot}\Data\Configs\ScenarioA\`.
- `--description` — optional, free-form. Shows up in `GET /api/bundles/{id}/versions/{v}` later.

Run it. You'll see something like:

```
[syncpub] Hashing 3 files (parallel=8)...
[syncpub] Building manifest (groupHash=sha256:e2b9...)
[syncpub] Staging draft at D:\aeropak-nas\bundles\ScenarioA-Config\_draft\r12345-7c91.../
[syncpub] Verifying on-NAS bytes
[syncpub] Atomic move: _draft → versions/r12345
[syncpub] Writing publish gate (published.json)
[syncpub] Done. Exit code: 0
```

Exit code 0 means success. Other codes mean specific failures — see §11.6 for the full table. The two you'll see most often are:

- `1` — bad arguments (typo'd flag, invalid bundle id)
- `4` — version already exists with different content (you tried to overwrite without `--force`)

### 2.4 Touring the NAS Layout

```powershell
> tree D:\aeropak-nas /F
```

```
D:\aeropak-nas
└── bundles
    └── ScenarioA-Config
        ├── _draft\                          (empty — drafts are cleaned after success)
        ├── _trash\                          (empty until you delete something)
        ├── latest.json                      (written later by master; absent for now)
        └── versions
            └── r12345
                ├── manifest.json
                ├── bundle.zip
                └── published.json
```

Every published version of every bundle lives under `bundles/{bundleId}/versions/{version}/`. That's the only directory anyone downstream cares about. Everything else (`_draft/`, `_trash/`, `latest.json`) is for the system's own bookkeeping.

The three files in the version directory:

- `manifest.json` — describes the bundle (size, hashes, file list, activation directive). Written first, in the draft area, then moved into place. We'll dissect it in §2.5.
- `bundle.zip` — the packed contents. For `--container none` bundles, this would instead be the raw file (e.g. `dataset.bin`).
- `published.json` — the "publish gate." Its existence makes the version real. Anyone reading the NAS treats a directory without `published.json` as in-progress and ignores it.

This three-file contract is the boundary between `syncpub` (writes them) and everything else (reads them).

### 2.5 Reading the Manifest

Open `D:\aeropak-nas\bundles\ScenarioA-Config\versions\r12345\manifest.json`:

```json
{
  "manifestVersion": 1,
  "bundleId":        "ScenarioA-Config",
  "version":         "r12345",
  "dataCategory":    "Config",
  "container":       "zip",
  "publishedAt":     "2026-05-21T14:32:18Z",
  "groupHash":       "sha256:e2b9f7...",
  "totalBytes":      1844,
  "fileCount":       3,
  "archive": {
    "name":   "bundle.zip",
    "size":   1844,
    "sha256": "sha256:e2b9f7..."
  },
  "files": [
    { "path": "airfield.json",          "size": 36, "sha256": "sha256:a1b2..." },
    { "path": "traffic/airliners.json", "size": 33, "sha256": "sha256:c3d4..." },
    { "path": "weather.json",           "size": 39, "sha256": "sha256:e5f6..." }
  ],
  "activation": {
    "mode":       "atomic-directory-swap",
    "targetPath": "Data\\Configs\\ScenarioA"
  },
  "description": "Aeropak scenario A, build r12345"
}
```

Field by field, the things that matter:

- **`groupHash`** — the single hash that identifies this version's content. For `--container zip` it's exactly `archive.sha256`. The system uses this to detect "I already have this content" and to skip redundant transfers. Two publishes of the same source files at different version strings produce identical `groupHash` values — that's by design.
- **`files[]`** — every file the zip contains, with size and individual hash. Agents use this for fine-grained verification.
- **`activation`** — instructions for the agent on how to make this bundle "live." `atomic-directory-swap` repoints a junction; `in-place` overwrites files at the target path; `cooperative-hot-swap` waits for an application signal first.
- **`totalBytes`** — for `zip` container, the zip size; for `none`, the raw file size.

The manifest is **immutable after publishing**. The system never edits it. If you need to change something, publish a new version.

For the full schema (every field, every category-specific variation), see §13 in the reference part.

### 2.6 Verifying Integrity

A few minutes from now, hours from now, or weeks from now, you can verify the bundle's bytes match the manifest:

```
> syncpub verify ScenarioA-Config r12345 --nas-root D:\aeropak-nas --level 4
```

The verification levels:

| Level | What it checks |
|---|---|
| 1 | `published.json` exists and points at the manifest |
| 2 | `manifest.json` parses and validates |
| 3 | `bundle.zip` (or raw file) opens and matches `archive.sha256` |
| 4 | Every entry inside the zip matches its `files[].sha256` |
| 5 | Re-extract, re-hash, re-compare (slowest; only for paranoia) |

Aeropak's CI runs level 4 on every published bundle after the publish command. Level 5 is for "we think the NAS may have been tampered with."

Output for a healthy bundle:

```
[verify] L1: gate present                                 OK
[verify] L2: manifest schema valid                        OK
[verify] L3: archive matches manifest.archive.sha256      OK
[verify] L4: 3 file entries match individual hashes       OK
[verify] PASS (level 4) in 84 ms
```

Exit code 0 on pass, non-zero with a specific diagnostic on fail.

### 2.7 Re-publishing the Same Version

Run the publish command again with the same arguments:

```
> syncpub publish ScenarioA-Config r12345 --source-dir D:\aeropak-build\scenarioA ...
[syncpub] Version ScenarioA-Config r12345 already published, content identical — idempotent success
[syncpub] Done. Exit code: 0
```

This is the **idempotency** contract: re-publishing the same `(bundleId, version, content)` is a no-op, exit code 0. CI pipelines depend on this so re-running a build doesn't fail.

Now change one source file:

```powershell
> Set-Content D:\aeropak-build\scenarioA\weather.json '{"wind_kt": 25, "visibility_mi": 3}'
> syncpub publish ScenarioA-Config r12345 --source-dir D:\aeropak-build\scenarioA ...
[syncpub] ERROR [code=4]: Version ScenarioA-Config/r12345 already exists with different content
[syncpub] Existing groupHash: sha256:e2b9f7...
[syncpub] New groupHash:      sha256:9a3c1e...
[syncpub] Use a new version string, or --force to overwrite (existing version moved to _trash)
```

The right thing to do here is bump the version: `r12346`. Use `--force` only when you're recovering from a botched build — it moves the existing version to `_trash/` and publishes fresh.

### 2.8 Common Gotchas

**Path separators.** Windows accepts both `\` and `/` in `--source-dir` and `--nas-root`. Inside the manifest, paths are normalized to forward slashes (`traffic/airliners.json`, not `traffic\airliners.json`). The `--target-path` flag preserves whatever you typed; Aeropak's convention is Windows-style (`Data\Configs\ScenarioA`) because that's what their render-node apps expect to see.

**Case sensitivity.** The system treats `bundleId` and `version` as case-sensitive. `ScenarioA-Config` is different from `scenarioa-config`. But Windows file systems are case-insensitive in lookup, which means `syncpub` will refuse to publish `bundleId` "ScenarioA-Config" if a directory `scenarioa-config` already exists. Pick a casing convention and stick with it.

**Reserved names.** The names `_draft`, `_publishing`, `_trash`, `_session.json`, `published.json`, `manifest.json`, `manifests`, `versions`, `latest.json`, `recordings`, and `bundles` cannot be used as `bundleId` or `version`. The CLI refuses with exit code 1.

**UNC vs local paths.** `--nas-root \\nas\sync` works the same as `--nas-root D:\aeropak-nas` — the CLI handles both. For UNC paths, make sure the account running `syncpub` has read+write+create permissions on the share.

**Long paths.** Windows historically capped paths at 260 characters. The CLI uses `\\?\`-prefixed paths internally to bypass that, but third-party tools you might use to inspect the NAS (Explorer, some text editors) may not. Aeropak's convention is to keep `bundleId` and `version` short (< 32 chars combined) to leave room.

### What You Just Learned

- The static side of the sync system is a NAS directory structured as `bundles/{bundleId}/versions/{version}/`
- Every version has three files: `manifest.json`, the content (`bundle.zip` or raw), and `published.json` (the gate)
- `syncpub publish` writes draft to `_draft/`, then atomically renames into `versions/{v}/`, then writes the gate — in that order, never reversed
- The manifest is immutable; idempotency means re-publishing the same content succeeds silently
- `syncpub verify` re-checks integrity at five increasing depths
- `groupHash` is the content's fingerprint and the system's key for "do we already have this"

### What's Next

Chapter 3 brings a master process into the picture. We'll register the bundle, start an agent (`SIM-01`), and watch the first deploy move bytes from this NAS to that agent's local disk.

---

## Chapter 3 — Master Up, First Deploy

This chapter is where the system comes alive. We'll stand up a master process, point it at the NAS from Chapter 2, register our bundle, start an agent (`SIM-01`), and trigger a deploy. By the end you'll have watched a real bundle flow from NAS to agent, observed each state transition, and seen how the master and agent recover from a mid-flight restart.

### 3.1 Configuring the Master

The master is an ASP.NET Core process configured via `appsettings.json`. Create a directory for its config and data:

```powershell
> mkdir D:\aeropak-master
> mkdir D:\aeropak-master\data
> mkdir D:\aeropak-master\logs
```

Create `D:\aeropak-master\appsettings.json`:

```json
{
  "AgentId":  "master",
  "Server": {
    "Url":        "http://0.0.0.0:8080",
    "ListenPort": 8080
  },
  "Paths": {
    "NasRoot":  "D:\\aeropak-nas",
    "DataRoot": "D:\\aeropak-master\\data",
    "LogsRoot": "D:\\aeropak-master\\logs"
  },
  "Snapshot": {
    "IntervalSeconds": 60
  },
  "SiteConfig": {
    "Path": "D:\\aeropak-master\\site-config.json"
  },
  "Logging": {
    "LogLevel": {
      "Default":    "Information",
      "SyncMaster": "Debug"
    }
  }
}
```

Decoded:

- **`AgentId: "master"`** — the master is itself an agent identity in the registration model. The string `"master"` is reserved.
- **`Server.Url`** — what the master's Kestrel binds to. For production use `0.0.0.0:8080` so agents on the network can connect. For local-only testing use `127.0.0.1:8080` to avoid the Windows Firewall prompt (see chapter 19 for the full firewall discussion).
- **`Paths.NasRoot`** — the NAS directory we created in Chapter 2. The master reads bundles from here and serves them via `/content/bundles/...`.
- **`Paths.DataRoot`** — where the master keeps its own state (snapshots, message queue persistence).
- **`Snapshot.IntervalSeconds: 60`** — how often the master persists its in-memory state to disk. Snapshots survive restart. 60s is the production default; lower values (5-10s) are fine for local testing.

We'll create `site-config.json` later — for now the master will start without one (everything works with sensible defaults).

### 3.2 Starting the Master

From the master's install directory:

```powershell
> dotnet SyncMaster.dll --content-root D:\aeropak-master
```

Expected output:

```
LOG_FILE=D:\aeropak-master\logs\master-20260521-100000.log
[10:00:00 INF SyncMaster] Starting master agent "master"
[10:00:00 INF SyncMaster] NAS root: D:\aeropak-nas
[10:00:00 INF SyncMaster] Loaded snapshot from D:\aeropak-master\data\master-state.json (empty)
[10:00:00 INF SyncMaster] Site config not found at D:\aeropak-master\site-config.json — using defaults
[10:00:00 INF SyncMaster] Now listening on: http://0.0.0.0:8080
[10:00:00 INF SyncMaster] Application started.
```

The first line is critical — `LOG_FILE=...` is emitted by every sync system process as its first stdout line. Bookmark that path; it's where deeper detail lives if anything goes wrong.

Verify the master is responding:

```bash
> curl http://localhost:8080/api/status

← 200 OK
{
  "master": {
    "agentId":  "master",
    "startedAt": "2026-05-21T10:00:00Z",
    "snapshotLastWrittenAt": null
  },
  "fleet": {
    "agents": []
  },
  "bundles": []
}
```

Empty fleet, no bundles. We haven't registered anything yet.

### 3.3 Registering the Bundle

Before the master can serve a bundle, you have to register it in the bundle registry. Registration declares the bundle's identity and metadata; it doesn't yet point at any specific version.

```bash
> curl -X POST http://localhost:8080/api/bundles `
       -H 'Content-Type: application/json' `
       -d '{
         "bundleId":       "ScenarioA-Config",
         "dataCategory":   "Config",
         "defaultScope":   { "type": "Fleet" },
         "activationMode": "atomic-directory-swap",
         "retentionCount": 5,
         "staleAfter":     "1h"
       }'

← 201 Created
{
  "bundleId":     "ScenarioA-Config",
  "dataCategory": "Config",
  "defaultScope": { "type": "Fleet" },
  "createdAt":    "2026-05-21T10:00:30Z",
  "versions":     []
}
```

Notes on the request body:

- **`bundleId`** must match what `syncpub publish` used. The system never auto-discovers bundles on the NAS — the registry is the master's source of truth, and you have to tell it explicitly.
- **`defaultScope`** is who this bundle is *normally* deployed to. `{"type":"Fleet"}` means everyone by default; you can override per-deploy. Other types: `Agent`, `Group`, `Capability`, `LogicalNode` — covered in chapter 4.
- **`retentionCount: 5`** — how many versions to keep on NAS before GC starts evicting old ones (chapter 9).
- **`staleAfter: "1h"`** — if a deploy intent stays Executing past this, the master writes an operator-message warning.

The bundle is now visible:

```bash
> curl http://localhost:8080/api/bundles

← 200 OK
{
  "items": [
    {
      "bundleId":          "ScenarioA-Config",
      "dataCategory":      "Config",
      "latestVersion":     null,
      "latestPublishedAt": null,
      "versionCount":      0
    }
  ]
}
```

`versionCount: 0`. The bundle exists in the registry but the master doesn't know about any versions yet. The version we published in Chapter 2 (`r12345`) is on the NAS but not in the master's mental model. We need to register that version too.

### 3.4 Publishing the Version to the Master

```bash
> curl -X POST http://localhost:8080/api/bundles/ScenarioA-Config/versions `
       -H 'Content-Type: application/json' `
       -d '{
         "version":   "r12345"
       }'

← 201 Created
{
  "bundleId":       "ScenarioA-Config",
  "version":        "r12345",
  "publishedAt":    "2026-05-21T14:32:18Z",
  "groupHash":      "sha256:e2b9f7...",
  "fileCount":      3,
  "totalBytes":     1844,
  "registeredAt":   "2026-05-21T10:01:00Z"
}
```

What just happened: the master read `manifest.json` from `D:\aeropak-nas\bundles\ScenarioA-Config\versions\r12345\`, verified the publish gate (`published.json` exists and its hash matches), and added the version to its in-memory registry. The fields `publishedAt`, `groupHash`, etc., come from the manifest — the master doesn't make them up.

**The shortcut**: if you'd run `syncpub publish` with `--master-url http://localhost:8080 --auto-register`, both registration and version publication would have happened automatically. We did it manually here to show the API surface.

### 3.5 Starting an Agent

The master is up but has no agents to deploy to. Time to start one.

Create directories for `SIM-01`:

```powershell
> mkdir D:\aeropak-sim01
> mkdir D:\aeropak-sim01\data
> mkdir D:\aeropak-sim01\app-data
> mkdir D:\aeropak-sim01\logs
```

Create `D:\aeropak-sim01\agent.json`:

```json
{
  "AgentId":   "SIM-01",
  "MasterUrl": "http://localhost:8080",
  "Paths": {
    "DataRoot":    "D:\\aeropak-sim01\\data",
    "AppDataRoot": "D:\\aeropak-sim01\\app-data",
    "LogsRoot":    "D:\\aeropak-sim01\\logs"
  },
  "Logging": {
    "LogLevel": {
      "Default":   "Information",
      "SyncAgent": "Debug"
    }
  }
}
```

The agent config is much smaller than the master's because the agent learns most of what it needs from the master at registration time.

Two paths matter:

- **`DataRoot`** — the agent's working directory. Houses `agent.db` (SQLite), staging area for in-progress transfers, and the agent's local cache of bundle versions (`versions/{bundleId}/{version}/`).
- **`AppDataRoot`** — where the agent puts *activated* bundles for the application to consume. After a deploy, this directory contains junctions or files that the application reads.

Start the agent:

```powershell
> dotnet SyncAgent.dll --content-root D:\aeropak-sim01
```

Output:

```
LOG_FILE=D:\aeropak-sim01\logs\agent-20260521-100200.log
[10:02:00 INF SyncAgent] Starting agent "SIM-01"
[10:02:00 INF SyncAgent] DataRoot: D:\aeropak-sim01\data
[10:02:00 INF SyncAgent] Initialized agent.db (4 tables, schema v1)
[10:02:00 INF SyncAgent] Connecting to master at http://localhost:8080
[10:02:00 INF SyncAgent] SignalR connected; calling Register
[10:02:00 INF SyncAgent] Register acknowledged; agent online
```

Meanwhile the master log shows:

```
[10:02:00 INF SyncMaster] Agent SIM-01 connected (connectionId=abc123...)
[10:02:00 INF SyncMaster] Register: SIM-01 with 0 installed versions
```

### 3.6 Observing the Fleet

```bash
> curl http://localhost:8080/api/status

← 200 OK
{
  "master": {
    "agentId":               "master",
    "startedAt":             "2026-05-21T10:00:00Z",
    "snapshotLastWrittenAt": "2026-05-21T10:01:00Z"
  },
  "fleet": {
    "agents": [
      {
        "agentId":      "SIM-01",
        "presence":     "Online",
        "lastSeenAt":   "2026-05-21T10:02:05Z",
        "connectedAt":  "2026-05-21T10:02:00Z",
        "installedVersions": []
      }
    ]
  },
  "bundles": [
    {
      "bundleId":      "ScenarioA-Config",
      "latestVersion": "r12345",
      "versionCount":  1
    }
  ]
}
```

`SIM-01` is `Online`. It has no installed versions yet (the `installedVersions` array is empty). The bundle is in the registry. We're ready to deploy.

### 3.7 Triggering the First Deploy

```bash
> curl -X POST http://localhost:8080/api/deploy `
       -H 'Content-Type: application/json' `
       -d '{
         "intentId":  "deploy-first-001",
         "bundleId":  "ScenarioA-Config",
         "version":   "r12345",
         "target":    { "type": "Agent", "agentIds": ["SIM-01"] },
         "priority":  "Normal"
       }'

← 202 Accepted
{
  "intentId":       "deploy-first-001",
  "transactionId":  null,
  "state":          "Pending",
  "resolvedAgents": ["SIM-01"],
  "createdAt":      "2026-05-21T10:03:00Z"
}
```

`202 Accepted` means: the master accepted the intent. It will work toward making this happen. There's no synchronous "deployed" response — the actual work is asynchronous.

Things to notice:

- **`intentId`** is supplied by you, the caller. The master uses it for idempotency: re-sending the same `POST /api/deploy` with the same `intentId` returns the existing intent, doesn't create a duplicate. Use a UUID or a build-system-correlated string.
- **`transactionId: null`** — this is a simple deploy, not a coordinated transaction (chapter 6 covers transactions). For non-Group targets, this is the default.
- **`target.type: "Agent"`** with `agentIds: ["SIM-01"]` — deploy to specific named agents. Other target types in chapter 4.
- **`state: "Pending"`** — the intent has been recorded but the master hasn't dispatched commands to agents yet.

### 3.8 Tracing the Intent

Query the intent immediately:

```bash
> curl http://localhost:8080/api/intents/deploy-first-001

← 200 OK
{
  "intentId":       "deploy-first-001",
  "state":          "Executing",
  "bundleId":       "ScenarioA-Config",
  "version":        "r12345",
  "target":         { "type": "Agent", "agentIds": ["SIM-01"] },
  "createdAt":      "2026-05-21T10:03:00Z",
  "lastUpdatedAt":  "2026-05-21T10:03:00Z",
  "childIntents": [
    {
      "subIntentId":  "deploy-first-001-SIM-01",
      "agentId":      "SIM-01",
      "state":        "Executing",
      "bundleState":  "Transferring",
      "progressPct":  47
    }
  ]
}
```

State moved from `Pending` → `Executing`. The master created a per-agent sub-intent for `SIM-01` and dispatched the `Stage` command. The agent is in the middle of transferring `bundle.zip`.

Poll a few times. You'll see the agent's `bundleState` progress through:

```
Queued → Transferring → Transferred → Verifying → Staged → ReadyToActivate
                                                              ↓ (after Activate command)
                                                          Activating → Active
```

This per-bundle state machine on the agent is the same one detailed in chapter 14 (state machine reference). For now, the key takeaway: the agent doesn't jump from "nothing" to "active." It progresses through observable, persistent states. Every transition is recorded in `agent.db`; on restart, the agent resumes from wherever it was.

After ~5 seconds (for a 2 KB bundle on local IO), the intent reaches:

```bash
> curl http://localhost:8080/api/intents/deploy-first-001

← 200 OK
{
  "intentId":  "deploy-first-001",
  "state":     "Complete",
  "completedAt": "2026-05-21T10:03:05Z",
  "childIntents": [
    {
      "subIntentId": "deploy-first-001-SIM-01",
      "agentId":     "SIM-01",
      "state":       "Complete",
      "bundleState": "Active",
      "currentVersion": "r12345"
    }
  ]
}
```

### 3.9 Finding the Bundle on Disk

The agent has files now. Look at `D:\aeropak-sim01\data`:

```
D:\aeropak-sim01\data
├── agent.db                         (SQLite — agent state)
└── versions
    └── ScenarioA-Config
        └── r12345
            ├── manifest.json        (copy of NAS manifest)
            ├── bundle.zip           (the downloaded zip)
            └── extracted            (extracted contents)
                ├── airfield.json
                ├── weather.json
                └── traffic
                    └── airliners.json
```

The agent downloaded `bundle.zip` from the master's `/content/bundles/...` endpoint, verified it against the manifest, and extracted it into the `extracted/` subdirectory. The original zip is kept — if `extracted/` ever gets corrupted, the agent can re-extract without re-downloading.

### 3.10 What the `active/` Junction Points At

The application reading the bundle doesn't go into `versions/`. It reads from `D:\aeropak-sim01\app-data`:

```
D:\aeropak-sim01\app-data
└── Data
    └── Configs
        └── ScenarioA           → JUNCTION → D:\aeropak-sim01\data\versions\ScenarioA-Config\r12345\extracted
```

`Data\Configs\ScenarioA` is a Windows NTFS junction pointing at the extracted directory. The application reads `D:\aeropak-sim01\app-data\Data\Configs\ScenarioA\airfield.json` and gets the file. It has no idea about the sync system, versions, or any of the indirection.

This is what **`atomic-directory-swap`** activation means in practice. The junction is repointed atomically — the application either sees the old version or the new one, never a partial state. To activate version `r12346`, the agent would extract it into `versions/ScenarioA-Config/r12346/extracted/` and then atomically repoint the `ScenarioA` junction to that path. The old version remains in `versions/` until GC evicts it (retention policy from `retentionCount`).

For `in-place` activation (used by `ChunkedHugeFile`), there's no junction — the agent overwrites a single file at the target path. For `cooperative-hot-swap`, the agent waits for an application-level signal before repointing the junction. Both covered in later chapters.

### 3.11 What Happens If the Master Restarts

Let's simulate a master crash mid-deploy. First, deploy version `r12346` to make something happen (this command assumes you've published `r12346` to NAS — repeat Chapter 2's commands with a new version string if you want a real test):

```bash
> curl -X POST http://localhost:8080/api/deploy `
       -d '{
         "intentId": "deploy-restart-001",
         "bundleId": "ScenarioA-Config",
         "version":  "r12346",
         "target":   { "type": "Agent", "agentIds": ["SIM-01"] },
         "priority": "Normal"
       }'
```

While the intent is `Executing`, kill the master process (Ctrl+C in its terminal). Wait a few seconds. Restart it:

```powershell
> dotnet SyncMaster.dll --content-root D:\aeropak-master
```

Master log on restart:

```
[10:05:00 INF SyncMaster] Loading snapshot from D:\aeropak-master\data\master-state.json
[10:05:00 INF SyncMaster] Snapshot has 2 intents, 1 agent
[10:05:00 INF SyncMaster] Now listening on http://0.0.0.0:8080
[10:05:01 INF SyncMaster] Agent SIM-01 reconnected (connectionId=def456...)
[10:05:01 INF SyncMaster] Register: SIM-01 with 1 installed version (ScenarioA-Config@r12345)
[10:05:01 INF SyncMaster] Replaying intent deploy-restart-001 to SIM-01 (state: Executing)
```

The intent didn't reset. The master loaded its snapshot (which records the intent's state from before the crash), the agent reconnected (SignalR auto-reconnects on the client side), and the master replayed the pending command. The agent — which was happily working away the whole time — receives the command idempotently (it sees the same `commandId` it already acked) and continues.

This is the **declarative state** model in practice. The master crash didn't cancel anything; the declared state ("`SIM-01` should have `r12346` active") survived, and the system continued converging toward it.

If the agent had been mid-`Transferring` when the master crashed, the situation depends on the data plane. For Phase 4+ transfers (the real engine), the agent's transfer is via HTTP GET to the master. When the master went down, the GET failed with a connection error, the agent went to `TransferFailed`, and started backoff retries. Once the master came back up, the next retry succeeded.

For chunked huge-file transfers (chapter 7), the agent's resume is more sophisticated — it preserves per-chunk progress and only re-fetches missing chunks. The principle is the same: state is durable, master restart is recoverable.

### What You Just Learned

- The master is configured via `appsettings.json` (NAS path, port, snapshot interval) and starts via `dotnet SyncMaster.dll`
- Bundles are registered explicitly via `POST /api/bundles`; versions via `POST /api/bundles/{id}/versions`
- Agents register on startup via SignalR; visible in `GET /api/status` as `Online`
- Deploy is triggered by `POST /api/deploy`; intents progress `Pending → Executing → Complete` asynchronously
- The agent's per-bundle state machine moves through `Queued → Transferring → ... → Active`
- Activated bundles surface to applications via junctions in `AppDataRoot`
- Master restart is recoverable: snapshot persists state, agent reconnects, intents resume

### What's Next

Chapter 4 adds more agents and introduces the membership and targeting model — capabilities, segments, groups, and logical nodes. By the end of it you'll understand how Aeropak's per-session deploy targeting works.

---

## Chapter 4 — Multiple Agents, Membership, and Groups

Chapter 3 had one agent and `target.type: "Agent"`. Real fleets have many agents, and you usually don't want to enumerate them by name every time. This chapter introduces the rest of the targeting model: **capabilities** (deploy to any agent with capability X), **segments** (network-topology grouping), **logical nodes** (workload identity, distinct from physical agent identity), and **groups** (per-session dynamic assignments).

### 4.1 Adding More Agents

Repeat Chapter 3's agent setup for `SIM-02` and `SIM-03`. Each needs its own directories and `agent.json` with its own `AgentId`. Different `DataRoot`, `AppDataRoot`, and `LogsRoot`. Same `MasterUrl`. Start each in its own terminal:

```powershell
# In one terminal:
> dotnet SyncAgent.dll --content-root D:\aeropak-sim02

# In another:
> dotnet SyncAgent.dll --content-root D:\aeropak-sim03
```

Master log:

```
[10:10:00 INF SyncMaster] Agent SIM-02 connected (connectionId=...)
[10:10:01 INF SyncMaster] Agent SIM-03 connected (connectionId=...)
```

Verify:

```bash
> curl http://localhost:8080/api/status

← 200 OK
{
  "fleet": {
    "agents": [
      { "agentId": "SIM-01", "presence": "Online", ... },
      { "agentId": "SIM-02", "presence": "Online", ... },
      { "agentId": "SIM-03", "presence": "Online", ... }
    ]
  }
}
```

Three online agents. None have any bundles installed yet because we haven't deployed to them. `SIM-01` still has `r12345` from chapter 3.

### 4.2 The Site Configuration

Up to now we've been running without a site config file. The master defaulted everything: every agent in one segment, no capabilities declared, no logical-node mapping.

For multi-agent fleets you need a site config. It declares the fleet's structure: segments, agent identities and capabilities, logical-node mappings, NAS topology. Create `D:\aeropak-master\site-config.json`:

```json
{
  "schemaVersion": 1,
  "topology": {
    "master":   { "agentId": "master", "dataPlaneUrl": "http://master.aeropak.local:8080" },
    "nas":      { "localPath": "D:/aeropak-nas" },
    "segments": [
      { "segmentId": "lab-floor", "relayAgentId": null, "description": "Main lab" }
    ],
    "agents": [
      { "agentId": "master", "hostname": "localhost",     "segmentId": "lab-floor",
        "capabilities": [],                  "isRelay": false, "isMaster": true,  "logicalNodeIds": [] },
      { "agentId": "SIM-01", "hostname": "localhost",     "segmentId": "lab-floor",
        "capabilities": ["render", "physics"], "isRelay": false, "logicalNodeIds": [42, 43] },
      { "agentId": "SIM-02", "hostname": "localhost",     "segmentId": "lab-floor",
        "capabilities": ["render"],           "isRelay": false, "logicalNodeIds": [44] },
      { "agentId": "SIM-03", "hostname": "localhost",     "segmentId": "lab-floor",
        "capabilities": ["render", "instructor"], "isRelay": false, "logicalNodeIds": [45] }
    ]
  },
  "bundles": { "ensured": [] },
  "categoryDefaults": {
    "Config":     { "verifyMode": "FullHash", "staleAfter": "1h" },
    "RuntimeAsset": { "chunkSize": "64MB", "verifyMode": "ChunkHash", "staleAfter": "24h" }
  },
  "operational": {
    "fleetSyncWindow":     "01:00-05:00",
    "diskWatermarkPercent": 10
  }
}
```

Several new concepts in here:

- **`segments`** — network-topology groupings. Each agent belongs to exactly one segment. In multi-segment deployments, each segment has a relay (`relayAgentId`) that caches bundles for the segment (chapter 5). Single-segment deployments like Aeropak's lab use one segment with `relayAgentId: null` (no relay needed).
- **`capabilities`** — string tags on each agent declaring what it can do. Aeropak uses `render` for any render node, `physics` for nodes that also run physics computation, `instructor` for instructor stations.
- **`logicalNodeIds`** — workload identities. The simulator software thinks in terms of "LN 42 is the pilot's primary display." When LN 42's workload moves from `SIM-01` to a backup node, the LN identity moves with it. Deploys can target logical nodes ("deploy to whoever's hosting LN 42 right now") rather than physical agents.

Reload the master config:

```bash
> curl -X POST http://localhost:8080/api/config/reload

← 200 OK
{
  "reloadedAt":      "2026-05-21T10:11:00Z",
  "schemaVersion":   1,
  "agentCount":      4,
  "segmentCount":    1,
  "logicalNodeCount": 4
}
```

The master is now aware of the full topology. Each agent receives a per-agent "slice" of the site config via SignalR — the parts relevant to it.

### 4.3 Target Types in Depth

Now we have five ways to target a deploy:

**`Agent`** — explicit list of agent IDs.

```json
"target": { "type": "Agent", "agentIds": ["SIM-01", "SIM-02"] }
```

Use when: you know exactly which physical agents you want. Common for testing and recovery. Not great for normal operations because it requires the operator to know the fleet by name.

**`Capability`** — any agent with all named capabilities.

```json
"target": { "type": "Capability", "capabilityFilter": "render" }
```

This deploys to `SIM-01`, `SIM-02`, and `SIM-03` (all have `render`). The filter is AND across multiple capabilities:

```json
"target": { "type": "Capability", "capabilityFilter": "render,physics" }
```

This deploys to only `SIM-01` (the only one with both `render` and `physics`).

Use when: you want to target a logical class of nodes regardless of which specific ones exist.

**`Fleet`** — every agent in the fleet.

```json
"target": { "type": "Fleet" }
```

Use when: a bundle truly applies to everyone (e.g., a shared library that all nodes need).

**`LogicalNode`** — the agent currently hosting specific logical node IDs.

```json
"target": { "type": "LogicalNode", "logicalNodeIds": [42, 43] }
```

Targets `SIM-01` (which hosts LNs 42 and 43 per site config). If LN 42 later moves to `SIM-02`, a *new* deploy with the same target hits `SIM-02` for LN 42.

Use when: your workload is identified by logical-node identity, not physical-agent identity. Aeropak uses this when deploying flight-specific configs (e.g., the cockpit config for LN 42, which is whichever render node is currently rendering the pilot's view).

**`Group`** — agents whose `currentGroupId` matches.

```json
"target": { "type": "Group", "groupId": "session-A" }
```

Groups are *dynamic*. There's no static declaration of "which agents are in session-A" in the site config — operators (or automation) assign agents to groups at runtime via `POST /api/membership`. See §4.5.

Use when: per-session, per-event, or other runtime-defined grouping. The most common targeting type for coordinated deploys.

### 4.4 Capability-Based Deploy

Let's deploy `ScenarioA-Config r12345` to all render nodes:

```bash
> curl -X POST http://localhost:8080/api/deploy `
       -d '{
         "intentId": "deploy-cap-001",
         "bundleId": "ScenarioA-Config",
         "version":  "r12345",
         "target":   { "type": "Capability", "capabilityFilter": "render" },
         "priority": "Normal"
       }'

← 202 Accepted
{
  "intentId":       "deploy-cap-001",
  "transactionId":  null,
  "state":          "Pending",
  "resolvedAgents": ["SIM-01", "SIM-02", "SIM-03"],
  "createdAt":      "2026-05-21T10:12:00Z"
}
```

`resolvedAgents` shows the master expanded `Capability: render` into three concrete agents. From here it's exactly the same flow as chapter 3: three child intents, three per-agent state machines, eventual `Complete`.

`SIM-01` already has `r12345` active (chapter 3 deploy). The master detects this and the agent's bundle state stays `Active` — no re-download. The child intent for `SIM-01` completes immediately.

### 4.5 Group Membership

Groups are how Aeropak handles per-flight-session assignments. Aeropak's typical pattern: when a training session begins, a controller process assigns specific render nodes to that session's group, then deploys the session-specific bundles to that group.

Assign `SIM-01` and `SIM-02` to a group:

```bash
> curl -X POST http://localhost:8080/api/membership `
       -d '{
         "agentId": "SIM-01",
         "groupId": "session-2026-05-21-A"
       }'

← 200 OK
{
  "agentId":       "SIM-01",
  "previousGroup": null,
  "currentGroup":  "session-2026-05-21-A",
  "updatedAt":     "2026-05-21T10:15:00Z"
}

> curl -X POST http://localhost:8080/api/membership `
       -d '{
         "agentId": "SIM-02",
         "groupId": "session-2026-05-21-A"
       }'

← 200 OK
{ ... }
```

Verify:

```bash
> curl 'http://localhost:8080/api/membership/agents?groupId=session-2026-05-21-A'

← 200 OK
{
  "groupId": "session-2026-05-21-A",
  "agents":  ["SIM-01", "SIM-02"]
}
```

Now deploy to the group:

```bash
> curl -X POST http://localhost:8080/api/deploy `
       -d '{
         "intentId": "deploy-grp-001",
         "bundleId": "ScenarioA-Config",
         "version":  "r12346",
         "target":   { "type": "Group", "groupId": "session-2026-05-21-A" },
         "priority": "Normal"
       }'

← 202 Accepted
{
  "intentId":      "deploy-grp-001",
  "transactionId": "txn-7e2a...",
  "state":         "Pending",
  "resolvedAgents": ["SIM-01", "SIM-02"]
}
```

Notice: `transactionId` is **not null** this time. Group deploys default to coordinated (transactional) deploys, because the common reason to target a group is "everyone in this session needs to be at the same version simultaneously." Chapter 6 covers transactions in depth. For now, the simple version: a transaction creates a coordinator that drives all targets through a prepare phase before activating any of them, so either everyone activates or no one does.

If you want a group deploy *without* the transactional wrapper, pass `requireCoordination: false`:

```json
"target": { "type": "Group", "groupId": "session-2026-05-21-A" },
"requireCoordination": false
```

### 4.6 Clearing Membership

End the session by clearing memberships:

```bash
> curl -X POST http://localhost:8080/api/membership `
       -d '{
         "agentId": "SIM-01",
         "groupId": null
       }'

← 200 OK
{
  "agentId":       "SIM-01",
  "previousGroup": "session-2026-05-21-A",
  "currentGroup":  null,
  "updatedAt":     "2026-05-21T16:00:00Z"
}
```

`groupId: null` clears the membership. The agent is now in no group.

Clearing membership doesn't undeploy the bundle — `SIM-01` still has `r12346` active. If you want to revert to `r12345` (the previous shared version), you'd deploy `r12345` to it. Bundle state and group membership are independent dimensions.

### 4.7 Auto-Deploy on Group Join

There's an automation worth knowing about: bundles with the right `defaultScope` auto-deploy to agents that join matching groups.

If you'd registered the bundle with:

```json
{
  "bundleId":       "ScenarioA-Config",
  ...
  "defaultScope":   { "type": "Group", "groupId": "session-2026-05-21-A" }
}
```

Then when `SIM-01` joined `session-2026-05-21-A` via `POST /api/membership`, the master would have automatically created a deploy intent for the bundle's latest version to `SIM-01`. No explicit deploy call needed.

Aeropak uses this for bundles that are tied to a specific session profile — register the bundle with `defaultScope.groupId: "session-2026-05-21-A"`, and any agent that joins gets the right config automatically.

For most bundles, default scope is `Fleet` or `Capability` — those don't auto-deploy on membership changes; they apply to anyone matching, and the master proactively deploys when versions change.

### 4.8 Aeropak's Membership Pattern

In production, Aeropak's flight scheduler does roughly this when a session starts at 09:00:

```
08:55  scheduler picks 3 render nodes for the 09:00 training session
       (based on availability, capabilities, geographic proximity)

08:55  scheduler calls (in parallel):
         POST /api/membership { agentId: "SIM-12", groupId: "session-09:00-A" }
         POST /api/membership { agentId: "SIM-15", groupId: "session-09:00-A" }
         POST /api/membership { agentId: "SIM-19", groupId: "session-09:00-A" }

08:55  any bundles registered with defaultScope = session-09:00-A auto-deploy
       (via group-scope auto-deploy)

08:56  scheduler additionally explicitly deploys session-specific configs:
         POST /api/deploy
           bundleId: ScenarioA-Config
           version:  r12345
           target:   { type: Group, groupId: "session-09:00-A" }
           requireCoordination: true
           failurePolicy:       RollbackAll

08:57  transaction enters Preparing
       all 3 agents Stage the bundle
       
08:58  all 3 reach ReadyToActivate; transaction enters Committing
       all 3 activate

08:59  session-readiness check: scheduler polls
         GET /api/groups/session-09:00-A/readiness
       returns ready when all 3 are at the target version

09:00  session starts

10:00  session ends
10:00  scheduler clears memberships:
         POST /api/membership { agentId: "SIM-12", groupId: null }
         POST /api/membership { agentId: "SIM-15", groupId: null }
         POST /api/membership { agentId: "SIM-19", groupId: null }
```

Chapter 6 covers transactions and the readiness endpoint in detail. The point of showing the full pattern here: groups + transactions + readiness polling are the three primitives that compose Aeropak's per-session deployment model. Each primitive is simple; their composition is powerful.

### What You Just Learned

- The site config declares fleet topology: segments, agents, capabilities, logical-node mappings
- Five target types: `Agent`, `Capability`, `Fleet`, `LogicalNode`, `Group`
- Capabilities are static (declared in site config); groups are dynamic (assigned at runtime)
- `POST /api/membership` assigns agents to groups; `groupId: null` clears
- `GET /api/membership/agents?groupId=X` lists the current members of a group
- Group deploys default to coordinated transactions (chapter 6); override with `requireCoordination: false`
- Auto-deploy on group join works when a bundle's `defaultScope` matches the group

### What's Next

Chapter 5 introduces relays — the per-segment caching layer that turns one master into a multi-segment cascade. If your fleet is all in one network segment, you can skip to chapter 6.

---

## Chapter 5 — Relays and the Cascade

If your fleet fits in one network segment with adequate bandwidth from master to agents, you don't need relays. Skip to chapter 6.

If you have multiple segments — say, two server racks connected by a 1 Gbps link, each holding 20 render nodes pulling 8 GB bundles — relays save you from a 40-way fan-out across that uplink. Each relay sits in its segment, downloads each bundle once, and serves it to the agents in its segment from local disk.

### 5.1 What a Relay Is

A relay is a regular agent with `isRelay: true` in the site config. It runs the same `SyncAgent.dll` process as a normal agent; the master treats it specially:

- The master tells agents in segment S to download from segment S's relay, not from the master directly
- The relay maintains a local pull cache of bundle versions
- When an agent asks the relay for a bundle the relay doesn't have, the relay fetches it from the master (once), caches it, and serves it (many times)

The agent doesn't know there's a relay. It downloads from the URL the master tells it to. The URL just happens to point at the relay instead of the master.

### 5.2 The CAL Invariant

Relays exist to enforce one principle: **NAS reads scale O(1) with fleet size**. Adding more agents doesn't add NAS reads. Adding more segments adds one relay's worth of NAS reads per segment. The system formalizes this as the **CAL invariant** (Cache At Layer): each layer of the cascade serves multiple consumers from a single upstream read.

```
                NAS (1 read per bundle version, ever, for any agent count)
                 │
              Master pull cache
                 │
        ┌────────┴────────┐
     Relay A           Relay B           (each pulls from master once per version)
        │                │
   ┌────┴────┐      ┌────┴────┐
 agt1 agt2 agt3   agt4 agt5 agt6        (each pulls from its relay)
```

If 20 agents in segment A all need bundle X version Y at the same time, the master sees one read attempt (relay A fetches it once); the NAS sees one read (master's pull cache fetches it once from NAS).

### 5.3 Setting Up `REL-A` as a Relay

For this chapter, we'll create a fourth agent process and configure it as the relay for our `lab-floor` segment. In a real deployment, the relay would run on a dedicated machine; for local testing, just another directory.

```powershell
> mkdir D:\aeropak-rela
> mkdir D:\aeropak-rela\data
> mkdir D:\aeropak-rela\logs
```

Create `D:\aeropak-rela\agent.json`:

```json
{
  "AgentId":   "REL-A",
  "MasterUrl": "http://localhost:8080",
  "Paths": {
    "DataRoot": "D:\\aeropak-rela\\data",
    "LogsRoot": "D:\\aeropak-rela\\logs"
  },
  "Relay": {
    "ListenPort":      8100,
    "CacheMaxSizeGB":  10,
    "WatermarkPercent": 90
  },
  "Logging": {
    "LogLevel": { "Default": "Information", "SyncAgent": "Debug" }
  }
}
```

The relay-specific config:

- **`Relay.ListenPort: 8100`** — the relay's own HTTP listener for content serving. Agents in this segment hit `http://relay-host:8100/content/...` for bundles.
- **`Relay.CacheMaxSizeGB: 10`** — local pull cache size cap. When exceeded by `WatermarkPercent`, the relay evicts LRU entries.
- **`Relay.WatermarkPercent: 90`** — eviction triggers at 90% of `CacheMaxSizeGB`.

No `AppDataRoot` — relays don't activate bundles, they just cache and serve. They don't run any application.

Update `D:\aeropak-master\site-config.json` to declare `REL-A`:

```json
{
  ...
  "topology": {
    ...
    "segments": [
      { "segmentId": "lab-floor", "relayAgentId": "REL-A", "description": "Main lab" }
    ],
    "agents": [
      { "agentId": "master", ... },
      { "agentId": "REL-A",  "hostname": "localhost", "segmentId": "lab-floor",
        "capabilities": ["relay"], "isRelay": true,  "logicalNodeIds": [] },
      { "agentId": "SIM-01", "hostname": "localhost", "segmentId": "lab-floor",
        ...
      }
    ]
  }
}
```

Note `segments[0].relayAgentId: "REL-A"`. This is the binding that tells the master "for any agent in segment `lab-floor`, route their downloads through `REL-A`."

Reload the master config:

```bash
> curl -X POST http://localhost:8080/api/config/reload
```

Start the relay:

```powershell
> dotnet SyncAgent.dll --content-root D:\aeropak-rela
```

The relay registers with the master and starts its listener:

```
[10:20:00 INF SyncAgent] Starting agent "REL-A" (relay mode)
[10:20:00 INF SyncAgent] Relay listener on http://0.0.0.0:8100
[10:20:00 INF SyncAgent] Connecting to master at http://localhost:8080
[10:20:00 INF SyncAgent] SignalR connected; calling Register (relay=true)
[10:20:00 INF SyncAgent] Register acknowledged
```

### 5.4 What Changes in the Deploy Flow

Deploy a new version. The intent flow looks identical from the caller's perspective:

```bash
> curl -X POST http://localhost:8080/api/deploy `
       -d '{
         "intentId": "deploy-relay-001",
         "bundleId": "ScenarioA-Config",
         "version":  "r12347",
         "target":   { "type": "Capability", "capabilityFilter": "render" },
         "priority": "Normal"
       }'
```

Behind the scenes:

1. Master creates child intents for `SIM-01`, `SIM-02`, `SIM-03`
2. For each child intent, master dispatches a Stage command. The command's `sourceUrl` now points at `http://localhost:8100/content/bundles/ScenarioA-Config/r12347/` (the relay), not the master
3. `SIM-01` issues GET to that URL
4. `REL-A` doesn't have the bundle yet → it fetches from master in the background (one fetch), starts streaming response to `SIM-01`
5. `SIM-02` and `SIM-03` also issue GETs; they piggyback on `REL-A`'s in-progress download via the cache coalescer
6. All three agents complete their transfers; `REL-A`'s cache now has the version
7. Future deploys of this same version to any agent in `lab-floor` segment serve from cache instantly

The bundle still arrives on each agent identically. The cascade is transparent to the agents and the caller.

### 5.5 Inspecting the Relay Cache

```bash
> curl http://localhost:8080/api/cache/status?agentId=REL-A

← 200 OK
{
  "agentId":       "REL-A",
  "cacheTotalBytes": 23814,
  "cacheCount":      3,
  "watermarkPercent": 90,
  "maxCacheBytes":   10737418240,
  "entries": [
    {
      "bundleId":      "ScenarioA-Config",
      "version":       "r12345",
      "sizeBytes":     1844,
      "lastAccessedAt": "2026-05-21T10:03:05Z",
      "state":         "Cached"
    },
    {
      "bundleId":      "ScenarioA-Config",
      "version":       "r12346",
      "sizeBytes":     1923,
      "lastAccessedAt": "2026-05-21T10:08:00Z",
      "state":         "Cached"
    },
    {
      "bundleId":      "ScenarioA-Config",
      "version":       "r12347",
      "sizeBytes":     20047,
      "lastAccessedAt": "2026-05-21T10:20:30Z",
      "state":         "Cached"
    }
  ]
}
```

Three versions cached, taking ~23 KB total. The cache is nowhere near the 10 GB cap.

### 5.6 Failure Modes

If `REL-A` goes down mid-deploy:

- Agents currently transferring see their HTTP GET fail
- They transition to `TransferFailed` and start auto-retry backoff
- The master notices `REL-A` is `Unreachable` (SignalR keepalive expires after 30s)
- The master's next dispatch falls back to **master direct** for affected intents (the same `sourceUrl` template, but pointed at the master's `/content/bundles/...`)
- Agents retry, succeed against the master directly

When `REL-A` comes back up:

- It re-registers
- The master resumes routing new deploys through `REL-A`
- The relay's cache is intact (it's on disk, not in memory)

The fallback adds latency (the keepalive detection window) but the system stays self-healing. There's no manual operator action needed.

### 5.7 Multi-Segment Topology

The setup above had one segment. For multi-segment, declare each segment with its own relay:

```json
"segments": [
  { "segmentId": "lab-east", "relayAgentId": "REL-EAST", "description": "East rack" },
  { "segmentId": "lab-west", "relayAgentId": "REL-WEST", "description": "West rack" }
],
"agents": [
  { "agentId": "REL-EAST", "segmentId": "lab-east", "isRelay": true, ... },
  { "agentId": "REL-WEST", "segmentId": "lab-west", "isRelay": true, ... },
  { "agentId": "SIM-01",   "segmentId": "lab-east", ... },
  { "agentId": "SIM-02",   "segmentId": "lab-west", ... }
]
```

Each segment's agents route through their segment's relay. The cascade fans out symmetrically.

### What You Just Learned

- A relay is a regular agent with `isRelay: true` and a content listener
- One relay per segment; agents in segment S route downloads through segment S's relay
- The relay maintains a pull cache (configurable size, watermark, LRU eviction)
- The CAL invariant: each layer serves multiple consumers from a single upstream fetch
- The cascade is transparent to agents and callers — same APIs, same intent semantics
- Relay outage triggers automatic fallback to master direct; healing is automatic

### What's Next

Chapter 6 introduces coordinated deploys — transactions, the two-phase commit, and the readiness polling pattern. This is how Aeropak ensures all session participants activate the same version at the same instant.

---

## Chapter 6 — Coordinated Deploys: Two-Phase Commit

Up to this chapter, every deploy was independent per-agent: each agent staged and activated on its own clock. For most bundle types that's fine. But when several agents participate in a single coordinated workload — Aeropak's flight session, with three render nodes that must all be at the same scenario version when the simulation starts — independent activation is wrong. If one of them lags, the session starts with inconsistent state.

This chapter is about deploys that are **atomic across a set of agents**: either everyone activates the new version together, or no one does.

### 6.1 The Problem in One Picture

```
WITHOUT COORDINATION                    WITH COORDINATION

10:00.00  master sends Stage to SIM-12   10:00.00  master sends Stage to SIM-12, 15, 19
10:00.05  SIM-12 activates v42           
10:00.07  SIM-15 starts transferring     10:01.00  SIM-12, 15 reach ReadyToActivate
10:00.30  SIM-19 hits TransferFailed     10:01.05  SIM-19 still transferring
10:00.45  SIM-15 activates v42                     ↓ (master waits)
                                         10:02.00  SIM-19 reaches ReadyToActivate
between 10:00.05 and 10:00.45 the                  ↓ (now all ready; commit phase)
fleet is INCONSISTENT: SIM-12 is on      10:02.01  master sends Activate to all three
v42 while SIM-15 is on v41 and           10:02.01  all three activate within milliseconds
SIM-19 is still on v41. A session                  
starting at 10:00.20 sees mixed          fleet is consistent throughout: either
state.                                   all on v41 (before 10:02.01) or all on v42.
```

The system's solution: **two-phase commit**. Master drives all targets through a "prepare" phase (Stage and verify, but don't activate). Once everyone is `ReadyToActivate`, master dispatches `Activate` to all of them simultaneously. If any agent fails to prepare, master chooses a recovery action based on the configured failure policy.

### 6.2 The Transaction Lifecycle

A transaction has its own state machine, distinct from the per-agent bundle state:

```
                ┌─────────┐
                │ Pending │  master accepted, not yet started
                └────┬────┘
                     │ master dispatches Stage to all targets
                     ▼
                ┌───────────┐
                │ Preparing │  some agents Transferring/Verifying
                └─┬───┬─────┘
       all Ready │   │ any TransferFailed/ActivationFailed
                 │   │ (failure policy decides branch)
                 ▼   │
       ┌─────────────┐
       │ ReadyToCommit │
       └─────┬─────────┘
             │ master dispatches Activate to all
             ▼
       ┌────────────┐
       │ Committing │
       └─┬───┬──────┘
all Active│   │ any ActivationFailed
          │   │
          ▼   ▼
     ┌─────────┐     ┌────────────────┐
     │Complete │     │ (failure mode) │
     └─────────┘     └────────────────┘

Failure modes branch by policy:
  RollbackAll          → PrepareFailed → RollingBack → RolledBack
  OperatorIntervention → AwaitingOperator (manual decision required)
  CommitFailed         → terminal (some agents activated, some didn't)
```

The transaction is a master-side construct. The agent doesn't know about transactions — it just runs commands. The master orchestrates the phases.

### 6.3 Triggering a Transaction

Deploy to a `Group` target. Group deploys default to coordinated, but you can be explicit:

```bash
> curl -X POST http://localhost:8080/api/deploy `
       -d '{
         "intentId":            "deploy-tx-001",
         "bundleId":            "ScenarioA-Config",
         "version":             "r12350",
         "target":              { "type": "Group", "groupId": "session-09:00-A" },
         "priority":            "Normal",
         "requireCoordination": true,
         "failurePolicy":       "RollbackAll"
       }'

← 202 Accepted
{
  "intentId":       "deploy-tx-001",
  "transactionId":  "txn-9b3f...",
  "state":          "Pending",
  "resolvedAgents": ["SIM-12", "SIM-15", "SIM-19"],
  "createdAt":      "2026-05-21T10:00:00Z"
}
```

The response has a non-null `transactionId`. The transaction owns sub-intents — one per resolved agent — that execute as a coordinated unit.

`failurePolicy: "RollbackAll"` means: if any agent fails to prepare, roll everyone back to their previous version. The alternative is `OperatorIntervention` — covered in §6.6.

### 6.4 Observing a Transaction

```bash
> curl http://localhost:8080/api/transactions/txn-9b3f...

← 200 OK
{
  "transactionId":       "txn-9b3f...",
  "bundleId":            "ScenarioA-Config",
  "version":             "r12350",
  "state":               "Preparing",
  "failurePolicy":       "RollbackAll",
  "requireCoordination": true,
  "createdAt":           "2026-05-21T10:00:00Z",
  "agents": [
    {
      "agentId":         "SIM-12",
      "stage":           "Preparing",
      "bundleState":     "Transferring",
      "progressPct":     34,
      "previousVersion": "r12345"
    },
    {
      "agentId":         "SIM-15",
      "stage":           "Preparing",
      "bundleState":     "Verifying",
      "progressPct":     100,
      "previousVersion": "r12345"
    },
    {
      "agentId":         "SIM-19",
      "stage":           "Ready",
      "bundleState":     "ReadyToActivate",
      "previousVersion": "r12345"
    }
  ]
}
```

Each agent's `stage` is the master-side view of where it is in the transaction (`Pending`, `Preparing`, `Ready`, `Activating`, `Active`, `Failed`, `RolledBack`). The `bundleState` is the underlying per-bundle state (the same state machine from chapter 3). The transaction is in `Preparing` because at least one agent isn't `Ready` yet.

The `previousVersion` field is captured at transaction-start time. It's what rollback will roll back to if needed — important to track because the agent's `currentVersion` will change once activation happens.

Poll a few times. Eventually:

```
"state": "ReadyToCommit"
"agents": [
  { "agentId": "SIM-12", "stage": "Ready", ... },
  { "agentId": "SIM-15", "stage": "Ready", ... },
  { "agentId": "SIM-19", "stage": "Ready", ... }
]
```

Then within a few ms:

```
"state": "Committing"
```

Then:

```
"state": "Complete"
"agents": [
  { "agentId": "SIM-12", "stage": "Active", "currentVersion": "r12350", ... },
  { "agentId": "SIM-15", "stage": "Active", "currentVersion": "r12350", ... },
  { "agentId": "SIM-19", "stage": "Active", "currentVersion": "r12350", ... }
]
```

All three agents activated within milliseconds of each other. The simulation can start with confidence that everyone is at `r12350`.

### 6.5 Failure Policy: `RollbackAll`

Now the failure path. Imagine `SIM-19` hits `ActivationFailed` mid-commit (maybe a disk error during the junction repoint). With `RollbackAll`:

```
"state": "RollingBack"
"agents": [
  { "agentId": "SIM-12", "stage": "RollingBack", "currentVersion": "r12350",
    "rollbackTarget": "r12345" },
  { "agentId": "SIM-15", "stage": "RollingBack", "currentVersion": "r12350",
    "rollbackTarget": "r12345" },
  { "agentId": "SIM-19", "stage": "Failed",      "currentVersion": "r12345",
    "error": "ActivationFailed: junction creation denied" }
]
```

Master dispatched `Rollback` commands to the two agents that had already activated. They repoint their junctions back to `r12345`. Eventually:

```
"state": "RolledBack"
"agents": [
  { "agentId": "SIM-12", "stage": "RolledBack", "currentVersion": "r12345" },
  { "agentId": "SIM-15", "stage": "RolledBack", "currentVersion": "r12345" },
  { "agentId": "SIM-19", "stage": "Failed",     "currentVersion": "r12345",
    "error": "ActivationFailed: junction creation denied" }
]
```

All three agents are now back on `r12345`. The session-coordinator (whoever's polling readiness) will see the deploy as failed and can decide whether to retry, investigate, or run the session on a different node set.

The operator-message queue gets an entry:

```bash
> curl http://localhost:8080/api/messages?limit=5

← 200 OK
{
  "messages": [
    {
      "id":          "msg-...",
      "level":       "Error",
      "createdAt":   "2026-05-21T10:05:00Z",
      "title":       "Transaction rolled back",
      "body":        "txn-9b3f... rolled back to r12345 due to SIM-19 ActivationFailed",
      "context":     { "transactionId": "txn-9b3f...", "failedAgent": "SIM-19" }
    }
  ]
}
```

### 6.6 Failure Policy: `OperatorIntervention`

Some situations are too important to auto-rollback. Maybe rolling back disrupts an in-progress simulation worse than leaving the partial state. For those, use `OperatorIntervention`:

```json
"failurePolicy": "OperatorIntervention"
```

If a prepare-phase failure occurs:

```
"state": "AwaitingOperator"
"agents": [
  { "agentId": "SIM-12", "stage": "Ready",  ... },
  { "agentId": "SIM-15", "stage": "Ready",  ... },
  { "agentId": "SIM-19", "stage": "Failed", "error": "TransferFailed: NAS read timeout" }
]
```

The transaction halts. Master takes no automatic action. Three operator decisions are available:

**Retry the failed agent:**
```bash
> curl -X POST http://localhost:8080/api/intents/{subIntentId}/retry
```
If retry succeeds, the agent reaches `Ready`, the transaction proceeds to `ReadyToCommit` automatically.

**Force-commit without the failed agent:**
```bash
> curl -X POST 'http://localhost:8080/api/transactions/txn-9b3f.../commit?force=true'

← 200 OK
{
  "transactionId":  "txn-9b3f...",
  "state":          "Committing",
  "skippedAgents":  ["SIM-19"]
}
```
The ready agents commit. The failed agent stays at its previous version. Use when the failed agent isn't strictly required for the session.

**Cancel the transaction:**
```bash
> curl -X DELETE http://localhost:8080/api/transactions/txn-9b3f...

← 200 OK
{
  "transactionId": "txn-9b3f...",
  "state":         "Cancelled"
}
```
No agents activate. Nothing to roll back (no one had activated). All sub-intents end at `Cancelled`.

If failure happens in **commit phase** under OperatorIntervention (some agents activated, others didn't), the transaction enters `CommitFailed`. From there, your only options are:

**Rollback explicitly:**
```bash
> curl -X POST http://localhost:8080/api/transactions/txn-9b3f.../rollback

← 200 OK
{
  "transactionId":  "txn-9b3f...",
  "state":          "RollingBack",
  "rollbackTarget": "r12345"
}
```
Already-activated agents are rolled back.

**Accept the partial state:**
```bash
> curl -X POST http://localhost:8080/api/transactions/txn-9b3f.../accept-partial

← 200 OK
{
  "transactionId":  "txn-9b3f...",
  "state":          "Complete",
  "partialCommit":  true,
  "activatedAgents": ["SIM-12", "SIM-15"],
  "skippedAgents":   ["SIM-19"]
}
```
The transaction finishes; the fleet is in mixed state. Use only when you've decided the partial state is operationally acceptable.

### 6.7 Cooperative-Hot-Swap and Safe Windows

For bundles whose activation can't happen at an arbitrary instant — for example, the application is mid-render and a config swap would crash it — the activation mode `cooperative-hot-swap` adds a synchronization step.

The bundle's manifest declares `activation.mode: "cooperative-hot-swap"` (set at publish time via `syncpub --activation cooperative-hot-swap`). For these bundles, the agent's flow is:

```
Activate command received
  → state: AwaitingSafeWindow
  → agent calls back to its app: "ready to activate, signal when safe"
  → app processes its current frame/transaction/etc
  → app calls back: SignalSafeWindow(bundleId, windowOpen=true)
  → state: Activating → Active
```

The activation is still atomic (junction repoint), but it happens at an app-determined moment, not immediately on command receipt.

For transactions involving cooperative bundles, the commit phase dispatches `Activate` to all agents in parallel — they each enter `AwaitingSafeWindow` independently. Each agent's app signals when ready; the agent activates and reports `Active`. The transaction reaches `Complete` when all agents have reported `Active`.

There's one important constraint: **`RollbackAll` is incompatible with `cooperative-hot-swap`**. Once the safe-window signal has fired and the activation has started, the operation can't be atomically rolled back at the transaction level. The system refuses this combination at deploy time:

```bash
> curl -X POST http://localhost:8080/api/deploy \
       -d '{ ..., "failurePolicy": "RollbackAll" }'

← 400 Bad Request
{
  "error": "Cooperative-hot-swap activation is incompatible with RollbackAll: once the safe-window signal has fired, the activation cannot be atomically rolled back."
}
```

For cooperative bundles, use `OperatorIntervention`. Aeropak's pattern for cooperative bundles is to deploy them well in advance of the session (giving apps plenty of time to find their safe window) and use OperatorIntervention so a stuck agent triggers an operator decision rather than disrupting agents that have already activated.

### 6.8 The Group-Readiness Endpoint

The session scheduler doesn't poll the transaction. The transaction is the master's coordination mechanism; the scheduler cares about a higher-level question: "is the group ready for the session to start?"

```bash
> curl 'http://localhost:8080/api/groups/session-09:00-A/readiness'

← 200 OK
{
  "groupId":         "session-09:00-A",
  "ready":           true,
  "agentCount":      3,
  "agents": [
    { "agentId": "SIM-12", "currentVersion": "r12350", "presence": "Online", "ready": true },
    { "agentId": "SIM-15", "currentVersion": "r12350", "presence": "Online", "ready": true },
    { "agentId": "SIM-19", "currentVersion": "r12350", "presence": "Online", "ready": true }
  ],
  "requiredBundles": [
    { "bundleId": "ScenarioA-Config", "version": "r12350", "satisfied": true }
  ]
}
```

`ready: true` at the top level means all agents in the group are online and at the latest version of every bundle marked `requiredForSession`. The scheduler polls this every few seconds until ready, then starts the session.

If not ready:

```json
{
  "groupId":         "session-09:00-A",
  "ready":           false,
  "agentCount":      3,
  "agents": [
    { "agentId": "SIM-12", "currentVersion": "r12350", "presence": "Online",     "ready": true },
    { "agentId": "SIM-15", "currentVersion": "r12345", "presence": "Online",     "ready": false,
      "reason": "Version r12345 != required r12350" },
    { "agentId": "SIM-19", "currentVersion": null,    "presence": "Unreachable", "ready": false,
      "reason": "Agent unreachable" }
  ]
}
```

The reasons are enough for the scheduler to decide what to do (wait, alert, swap nodes, etc.).

Note: the readiness endpoint and the transaction endpoint are different views of related state. Readiness is "is the group ready for a session"; the transaction state is "is the deploy currently in progress." A successfully completed transaction makes the group ready (assuming the deployed bundle is `requiredForSession`).

### 6.9 Idempotency and Retry

The `intentId` you supply on `POST /api/deploy` is the idempotency key. Re-posting with the same `intentId` returns the existing transaction:

```bash
> curl -X POST http://localhost:8080/api/deploy \
       -d '{ "intentId": "deploy-tx-001", ... same body as before ... }'

← 200 OK   (not 202)
{
  "intentId":      "deploy-tx-001",
  "transactionId": "txn-9b3f...",
  "state":         "Complete",
  ...
}
```

This makes it safe for the session scheduler to retry the deploy call on network failure without risking duplicate transactions.

A different `intentId` with the same target/bundle/version creates a separate transaction. If both run concurrently, they coordinate at the per-agent level (the second one waits for the first one's commands to ack); usually they collapse into a single effective deploy. Avoid by always using stable, scheduler-generated `intentId`s.

### 6.10 What You Just Learned

- A transaction wraps a coordinated deploy: all-or-nothing activation across multiple agents
- Triggered by `requireCoordination: true` (default for Group targets)
- Lifecycle: Pending → Preparing → ReadyToCommit → Committing → Complete (or failure branches)
- `failurePolicy: RollbackAll` auto-rolls-back on any failure; `OperatorIntervention` halts for manual decision
- Three operator endpoints: `commit?force=true`, `DELETE`, `rollback`
- `cooperative-hot-swap` activation incompatible with `RollbackAll` (system refuses at deploy)
- `GET /api/groups/{id}/readiness` is the high-level "is the group ready" check used by session schedulers
- `intentId` provides idempotency for retry-safety

### What's Next

Chapter 7 covers recordings — moving bytes upward from agents to NAS. This is the inverse direction of everything we've done so far. Already drafted above in the sample chapters.

---

## Chapter 7 — Recordings: Upward Data Flow

Every chapter so far has been about moving bytes *down* the cascade: NAS → master → relay → agent. This chapter is about moving bytes *up*: agent → master → NAS. Aeropak's render nodes record every flight session — pilot inputs, system states, video frames — and those recordings need to end up on the NAS where the review tools can read them.

This is a different protocol from deploys. Don't try to map your deploy mental model onto it; it has its own.

### 7.1 The Reverse Direction

In a deploy, the master decides what to send. In a recording, the agent decides what to push.

```
RECORDING                          DEPLOY (for contrast)

agent declares intent              master declares intent
agent zips locally                 master serves the zip
agent uploads in chunks            agent downloads in chunks
master assembles on NAS            agent extracts locally
session marker (_session.json)     bundle activation (junction repoint)
operator deletes when done         GC manages retention
```

Recordings have no version model — each (session, logical node) pair has exactly one zip, written once, never updated. There's also no relay involvement in the upload direction: agents push directly to the master. Relays serve only downward traffic.

### 7.2 The Per-LN Model

A **session** is a set of contributions from multiple logical nodes (LNs). One Aeropak training session might involve LN 42 (pilot's primary display), LN 43 (co-pilot's display), and LN 44 (instructor station). Each LN produces its own recording — its own file(s), zipped locally, uploaded as one unit.

On the NAS, a finalized session looks like this:

```
/aeropak-nas/Recordings/
  sess-2026-05-21-flight-007/
    _session.json
    42.zip
    43.zip
    44.zip
```

`_session.json` is the marker that says "this session is done; here's its status." Without it, the session is in-progress and tools that read recordings should skip it.

```json
{
  "sessionId":          "sess-2026-05-21-flight-007",
  "finalizedAt":        "2026-05-21T15:30:00Z",
  "participatingNodes": [42, 43, 44],
  "status":             "Complete",
  "missingNodes":       []
}
```

Two notable things about this shape:

- **No bundle manifest.** Recordings are not bundles. They have no version, no `groupHash`, no manifest schema. They're just zips on disk.
- **`status` is `Complete` or `Partial`.** A `Partial` session is one finalized while some LN was still uploading; its `missingNodes` lists which LNs didn't make it.

### 7.3 Declaring a Recording

The recording flow has three actors:

1. **The application on the agent** (the simulator software) — declares what it wants recorded.
2. **The agent process** — zips the declared files and uploads them.
3. **The master** — accepts chunked uploads, assembles them on the NAS.

The application doesn't talk to the master directly. It tells *its* agent what to record, and the agent makes the master call. We'll show that master call here for clarity:

```bash
> curl -X POST http://master.aeropak.local:8080/api/recordings \
       -H 'Content-Type: application/json' \
       -d '{
         "sessionId":     "sess-2026-05-21-flight-007",
         "logicalNodeId": 42,
         "files": [
           { "relativePath": "pilot-inputs.bin",  "size": 2400000 },
           { "relativePath": "system-state.bin",  "size": 850000 },
           { "relativePath": "frames/0.mp4",      "size": 47000000 }
         ]
       }'

← 202 Accepted
{
  "intentId":      "rec-up-7f3a...",
  "sessionId":     "sess-2026-05-21-flight-007",
  "logicalNodeId": 42
}
```

What just happened:

1. Master created (or found existing) session `sess-2026-05-21-flight-007`.
2. Master added LN 42 to the session's `expectedNodes`.
3. Master created a `RecordingUpload` intent and dispatched a command to the agent currently hosting LN 42 (call it `SIM-03`).
4. `SIM-03` will now zip the three declared files into a temporary local zip, then chunk-upload it.

You can declare more LNs at any time; each declaration creates one upload intent. The session auto-grows.

### 7.4 The Chunked-PUT Data Plane

After declaration, the agent does this (the master URL and chunk size come from config):

```
PUT /content/recordings/{sessionId}/{logicalNodeId}/chunks/{N}
Headers:
  Content-Length: 67108864
  X-Chunk-SHA256: sha256:abc123...
Body: 64 MB of raw zip bytes

← 204 No Content (chunk persisted)

(repeat for N = 0, 1, 2, ..., totalChunks-1)

POST /content/recordings/{sessionId}/{logicalNodeId}/complete
Body:
  {
    "totalChunks":   12,
    "totalBytes":    768432156,
    "finalSHA256":   "sha256:def456..."
  }

← 200 OK (zip assembled at /NAS/Recordings/{sessionId}/{logicalNodeId}.zip)
```

You don't normally call these endpoints from integration code — the agent does. They're documented here because:

1. If you're debugging an upload failure, you'll see these calls in the logs and you need to recognize them.
2. The chunked protocol is what makes uploads resumable across both agent and master restarts. Each chunk is durable on the master side (in `/NAS/Recordings/_staging/`) the instant the agent receives 204.

Resume behavior:

- **Agent restart mid-upload**: agent's local SQLite stores `nextChunkIndex`. After restart, agent re-sends from there. Already-uploaded chunks return 204 again (idempotent).
- **Master restart mid-upload**: master's `_staging/` directory survives. Agent reconnects and resumes from its `nextChunkIndex`; master still has chunks 0..N-1.
- **Either side mid-`complete`**: the agent retries `complete`; the master sees all chunks present and assembles.

### 7.5 Finalizing — `Complete` vs `Partial`

A session in `Pending` state has uploaded contributions but no `_session.json` yet. To produce the marker, call:

```bash
> curl -X POST http://master.aeropak.local:8080/api/sessions/sess-2026-05-21-flight-007/finalize

← 200 OK
{
  "status":       "Complete",
  "finalizedAt":  "2026-05-21T15:30:00Z",
  "missingNodes": []
}
```

This works only if every LN that was declared has completed its upload. If one is still in flight, you get:

```
← 409 Conflict
{
  "missingNodes":  [44],
  "pendingIntents": [
    { "intentId": "rec-up-9c2b...", "logicalNodeId": 44, "bytesUploaded": 432156000, "totalBytes": 768432156 }
  ]
}
```

Two responses to this:

- **Wait** until LN 44 finishes, then retry. Normal happy path.
- **Force finalize** with `?force=true`:

```bash
> curl -X POST 'http://master.aeropak.local:8080/api/sessions/sess-2026-05-21-flight-007/finalize?force=true'

← 200 OK
{
  "status":       "Partial",
  "finalizedAt":  "2026-05-21T15:35:00Z",
  "missingNodes": [44]
}
```

The session is now `Partial`. The marker file lists `missingNodes: [44]`. Replay tools can still pull LNs 42 and 43; trying to replay 44 will fail because there's no `44.zip` on the NAS.

Aeropak uses `?force=true` only when an LN failed permanently (e.g., the render node crashed and lost its source files). It's a one-way door — you can't un-finalize.

### 7.6 Replay via `RecordingDownload`

To get a recording back onto an agent (a different agent, or the same one after a cache wipe):

```bash
> curl -X POST http://master.aeropak.local:8080/api/recordings/replay \
       -H 'Content-Type: application/json' \
       -d '{
         "sessionId":      "sess-2026-05-21-flight-007",
         "logicalNodeIds": [42]
       }'

← 202 Accepted
{
  "intents": [
    { "intentId": "rec-dn-3e1f...", "agentId": "SIM-03", "logicalNodeId": 42, "state": "Pending" }
  ]
}
```

A `RecordingDownload` intent — **not** a `Deploy` intent — is created targeting the agent that hosts LN 42. The intent goes through:

```
Pending → Executing → Complete
```

After completion, the recording exists on the agent at:

```
{agent.DataRoot}/recordings/sess-2026-05-21-flight-007/42/
  pilot-inputs.bin
  system-state.bin
  frames/0.mp4
```

The agent's content layer keeps it there for as long as the agent's recording cache has room (see §9 for GC). A subsequent replay of the same `(session, LN)` is essentially free — the agent skips download, bumps `LastAccessedAt`, acks Complete.

### 7.7 Listing Sessions

```bash
> curl 'http://master.aeropak.local:8080/api/sessions?status=complete&since=2026-05-21'

← 200 OK
{
  "sessions": [
    {
      "sessionId":          "sess-2026-05-21-flight-007",
      "status":             "Complete",
      "createdAt":          "2026-05-21T14:00:00Z",
      "finalizedAt":        "2026-05-21T15:30:00Z",
      "participatingNodes": [42, 43, 44],
      "missingNodes":       [],
      "totalBytes":         1843200000
    },
    ...
  ]
}
```

Filter by `status` (`pending`, `complete`, `partial`), `since`, `until`. Useful for review-tool workflows: "find all complete sessions from today's training block."

### 7.8 Deleting and the `EvictSession` Broadcast

```bash
> curl -X DELETE http://master.aeropak.local:8080/api/sessions/sess-2026-05-21-flight-007

← 204 No Content
```

What happens behind that 204 is more interesting than the call:

1. Master moves `/NAS/Recordings/{sessionId}/` to `_trash/{timestamp}-{sessionId}/`.
2. Master broadcasts an `EvictSession` command to every agent (yes, every — even ones that never touched the session).
3. Agents that have any LN of the session extracted in their local recording cache delete it. Agents without it ack as a no-op.

The broadcast is intentional: in a fleet of 50 agents, you don't track which ones have which sessions cached. You tell everyone, they each clean up their own state, idempotently.

Trash retention is operator-configurable; default 7 days. During that window, you can manually move the directory back out of `_trash` to undelete.

If anyone has an in-flight upload for the session (i.e., still `Pending`), the DELETE returns 409 instead. Cancel the upload intent or wait for it to finish, then retry the delete.

### 7.9 Aeropak's Workflow

Putting it all together with Aeropak's actual operational pattern:

```
08:00  Training session starts. Instructor opens
       "Begin Recording" on the instructor station's UI.

08:00  Instructor app calls into Aeropak's recording controller,
       which calls: POST /api/recordings × 3 (one per LN: 42, 43, 44)
       Each agent starts zipping local files.

08:00-12:00  Session runs. Agents zip and upload in the background
             as files become available (the controller declares
             chunks of data periodically, not as one giant file).
             Each declaration creates a new RecordingUpload intent
             with a different (session, LN) pair... actually no —
             same (session, LN) is the same upload. The controller
             writes new files into the agent's recording staging dir
             continuously, and finalizes the session when the
             training block ends.

12:00  Instructor presses "End Recording." Aeropak's controller
       waits for all upload intents to reach Complete, then calls:
       POST /api/sessions/sess-.../finalize
       → 200 Complete

12:01  Session marker (_session.json) on NAS. Review tool can
       open the session.

12:15  Review tool, on instructor's workstation, wants to play back
       LN 42. It calls: POST /api/recordings/replay
       Master dispatches RecordingDownload intent to a review-tool
       agent (which hosts a "review" logical node). Bytes flow back.

T+30 days  Session no longer needed. Operator (or automated tool):
           DELETE /api/sessions/sess-...
           Master moves it to _trash; broadcasts EvictSession;
           agents clean up local caches.
```

The pieces fit together without the integration code having to know about chunk sizes, agent restarts, master snapshots, or any of the durability mechanics.

### What You Just Learned

- Recordings flow up from agents through master to NAS; relays are not involved
- Each (session, logical node) pair maps to exactly one zip on the NAS
- Declaration (`POST /api/recordings`) tells the agent what to upload; the chunked PUT/complete protocol is the data plane
- Sessions are finalized into `Complete` or `Partial` (`?force=true`) state via `_session.json`
- Replay is a `RecordingDownload` intent, not a Deploy intent
- Delete is operator-driven; GC never touches recordings

### What's Next

Chapter 8 covers the fleet sync window — how Aeropak refreshes non-critical bundles to every agent overnight without operator intervention.

---

## Chapter 8 — Fleet Sync Window

Some bundles aren't tied to a session. Aeropak's `WeatherModelData`, for instance, updates daily — it's not session-critical, but every render node should have the current day's data by morning. Manually deploying to every agent every morning is operationally annoying.

The **fleet sync window** is a scheduled time during which the master automatically deploys the latest version of every Fleet-scoped bundle to every agent. Operators set the window once; the master handles it nightly.

### 8.1 The Use Case

Aeropak's typical use:

- 01:00-05:00 — fleet sync window. Master proactively pushes the latest version of every Fleet-scoped bundle to every agent.
- 05:00-01:00 — window inactive. Bundle changes wait for the next window unless deployed manually.

The window isn't a separate process — it's a scheduling mode on the same master. During the window, the master scans for bundles where agents are behind, creates deploy intents automatically, and dispatches them with a per-segment concurrency limit so it doesn't saturate the network.

### 8.2 Configuration

The fleet sync window is configured in `site-config.json` under `operational`:

```json
{
  "operational": {
    "fleetSyncWindow":     "01:00-05:00",
    "fleetSyncEnabled":    true,
    "maxConcurrentPerSegment": 5,
    "stopAtWindowEnd":     false,
    "warmRelaysBeforeDispatch": true
  }
}
```

- **`fleetSyncWindow`** — wall-clock window in master TZ, format `"HH:MM-HH:MM"`. Crossing midnight (`"22:00-04:00"`) is supported.
- **`fleetSyncEnabled`** — master switch; set to `false` to disable scheduled sync entirely.
- **`maxConcurrentPerSegment`** — how many simultaneous transfers per segment. Higher = faster but more bandwidth pressure. 5 is a reasonable starting point.
- **`stopAtWindowEnd: false`** — when the window ends, do in-flight transfers get to finish? `false` (default): yes, they continue. `true`: master sends cancel commands to in-flight transfers at window end.
- **`warmRelaysBeforeDispatch`** — when `true`, relays pre-warm their cache by fetching new versions from the master *before* dispatching commands to agents. Reduces the agent-side wait when many agents converge at window-open.

Reload after editing:

```bash
> curl -X POST http://localhost:8080/api/config/reload
```

### 8.3 Previewing Before Enabling

Operators usually want to see "what would the next window do" before relying on it. The preview endpoint computes that without changing state:

```bash
> curl http://localhost:8080/api/fleet-sync-mode/preview

← 200 OK
{
  "wouldEnable":         true,
  "blockingGroups":      [],
  "wouldDispatchIntents": 28,
  "perSegment": [
    { "segmentId": "lab-east", "intentCount": 14, "bundleCount": 7 },
    { "segmentId": "lab-west", "intentCount": 14, "bundleCount": 7 }
  ]
}
```

What this means: if fleet sync mode were enabled right now, it would create 28 deploy intents across 7 distinct bundles per segment. No state changes; the preview is purely informational. Operators can re-run it after a deploy or a publish to see the impact.

`blockingGroups` lists any agents currently in a non-null group. If any agent has a group membership, the fleet sync mode refuses to enable (the gate covered in §8.5).

### 8.4 Enabling and Monitoring

Enable manually for testing:

```bash
> curl -X POST http://localhost:8080/api/fleet-sync-mode `
       -d '{ "enabled": true }'

← 200 OK
{
  "previousMode": "Disabled",
  "currentMode":  "Enabled",
  "source":       "Operator",
  "enabledAt":    "2026-05-21T22:00:00Z",
  "scheduledOff": null
}
```

During the window (or while manually enabled), the master is actively deploying. Observe:

```bash
> curl http://localhost:8080/api/fleet-sync-mode

← 200 OK
{
  "mode":            "Enabled",
  "source":          "Scheduled",
  "currentWindow": {
    "startedAt":     "2026-05-22T01:00:00Z",
    "endsAt":        "2026-05-22T05:00:00Z",
    "secondsRemaining": 12384
  },
  "configuredWindow": "01:00-05:00",
  "agentsWithGroup": 0,
  "intentCounts": {
    "pending":   14,
    "executing": 5,
    "complete":  120,
    "failed":    1
  },
  "inFlightBySegment": {
    "lab-east": 3,
    "lab-west": 2
  },
  "lastTickAt": "2026-05-22T03:14:00Z"
}
```

`inFlightBySegment` shows the concurrency limit being applied: each segment has at most 5 in-flight transfers (we set `maxConcurrentPerSegment: 5`).

`intentCounts` shows current progress. The failed count merits investigation — see §16 (operations chapter) for diagnostic procedures.

### 8.5 Mutual Exclusion With Active Groups

Here's the constraint that protects sessions: **fleet sync mode and active group memberships are mutually exclusive**. If any agent has a `currentGroupId != null`, fleet sync mode can't enable:

```bash
> curl -X POST http://localhost:8080/api/fleet-sync-mode `
       -d '{ "enabled": true }'

← 409 Conflict
{
  "activeGroups": ["session-09:00-A"],
  "agents":       ["SIM-12", "SIM-15", "SIM-19"],
  "scheduledOffAt": null
}
```

And conversely: if fleet sync is on and someone tries to set group membership:

```bash
> curl -X POST http://localhost:8080/api/membership `
       -d '{ "agentId": "SIM-12", "groupId": "session-12:00-A" }'

← 409 Conflict
{
  "scheduledOffAt": "2026-05-22T05:00:00Z"
}
```

The 409 body tells the caller when the conflict will clear (`scheduledOffAt`). The session scheduler can wait until then or, if a session must start sooner, manually disable fleet sync:

```bash
> curl -X POST http://localhost:8080/api/fleet-sync-mode `
       -d '{ "enabled": false }'
```

The mutual exclusion is intentionally strict (no soft "queue until clear" mechanism). Fleet sync is for bulk-update windows when no sessions are running; sessions are for session-time when fleet sync should be off. The two should never overlap.

### 8.6 Window Expiry Behavior

When the configured window ends and `stopAtWindowEnd: false` (default):

- Master stops creating new deploy intents
- Existing in-flight transfers continue to completion
- The mode transitions to `Disabled` only when all in-flight transfers finish

This means the window can effectively run longer than configured if some transfers were slow. For most use cases that's fine — better to finish what's started than abort.

With `stopAtWindowEnd: true`:

- Master sends `Cancel` commands to all in-flight transfers at the window end
- Pending intents are also cancelled (they remain in the master's intent store for inspection but won't be retried automatically)
- The mode transitions to `Disabled` immediately

Use `true` only when window discipline is critical (e.g., the window must be over before a known event).

### What You Just Learned

- The fleet sync window is a scheduled time when the master auto-deploys Fleet-scoped bundles to every agent
- Configured via `site-config.json operational.fleetSyncWindow` plus the related options
- `GET /api/fleet-sync-mode/preview` computes a dry-run without state change
- `POST /api/fleet-sync-mode { enabled: true|false }` toggles the mode
- Mutual exclusion with group memberships: 409 in either direction
- `stopAtWindowEnd: false` (default) lets in-flight transfers finish past the window

### What's Next

Chapter 9 covers garbage collection — how the system reclaims disk space on the NAS, in master cache, and on agents.

---

## Chapter 9 — Garbage Collection

Bundles accumulate. After a month of daily publishes, the NAS has 30 versions of each bundle; each agent's local cache has 30 extracted versions; the master pull cache has whatever it's read recently. Without active eviction, disks fill up.

The system's garbage collection (GC) is the cleanup mechanism. It runs on a schedule, evicts old/unused content per configurable retention rules, and writes a history record so you can see what happened.

### 9.1 What GC Does (And Doesn't)

**GC manages:**

- NAS bundle versions — keep the latest N, evict older ones (move to `_trash/`)
- Master pull cache — evict LRU entries when over watermark
- Agent bundle caches — evict LRU entries when over watermark
- Stale staging directories — clean up incomplete uploads/downloads after a configurable age

**GC does NOT manage:**

- Recordings on NAS — operator-driven only via `DELETE /api/sessions/{id}`. GC never touches `/NAS/Recordings/`.
- The currently-active bundle version on any agent (always retained)
- Any version flagged `requiredForSession` (extra retention; see §9.2)

The "GC doesn't touch recordings" rule is important. Recordings represent operator-recorded events that may have regulatory or business value; the system refuses to silently delete them.

### 9.2 Configuration

GC config in `site-config.json operational.gc`:

```json
{
  "operational": {
    "gc": {
      "enabled": true,
      "schedule": {
        "scheduledTime": "06:00",
        "scope":         "All"
      },
      "retention": {
        "nodeLocal":   { "keepLastN": 2 },
        "masterCache": { "maxCacheGB": 200, "watermarkPercent": 90, "minCacheAgeMinutes": 5 },
        "nas":         { "keepLastN": 5, "extraForRequiredForSession": 1 }
      },
      "trashRetentionHours":         168,
      "stagingOrphanHours":          48,
      "deferOnFleetSync":            true,
      "deferOnActiveTransaction":    false
    }
  }
}
```

- **`scheduledTime`** — daily run time in master TZ, format `"HH:MM"`. Outside the fleet sync window for obvious reasons.
- **`scope`** — what the scheduled run targets: `All`, `NodeLocal`, `MasterCache`, or `Nas`. `All` is typical.
- **`retention.nodeLocal.keepLastN: 2`** — agents keep two most recent versions of each bundle extracted. Older extracted versions go to local `_trash/`.
- **`retention.masterCache`** — Phase 4's master pull cache GC (now enabled by default in Phase 11). LRU eviction when over watermark.
- **`retention.nas.keepLastN: 5`** — NAS keeps five published versions of each bundle. Older ones moved to `/NAS/_trash/`.
- **`retention.nas.extraForRequiredForSession: 1`** — bundles flagged `requiredForSession` get one extra version of retention (so a session-critical bundle's previous version is always available).
- **`trashRetentionHours: 168`** — `_trash/` entries are kept for 7 days, then permanently deleted.
- **`stagingOrphanHours: 48`** — `_staging/` directories with no corresponding active intent are cleaned up after 48 hours.
- **`deferOnFleetSync: true`** — scheduled GC skips if a fleet sync window is currently active.
- **`deferOnActiveTransaction: false`** — scheduled GC runs even if a transaction is in flight.

### 9.3 Previewing Impact

Before running GC manually (or auditing what scheduled GC will do), preview:

```bash
> curl -X POST http://localhost:8080/api/gc/preview `
       -d '{ "scope": "All" }'

← 200 OK
{
  "previewId":      "preview-7f3e...",
  "generatedAt":    "2026-05-21T05:55:00Z",
  "scope":          "All",
  "nodeLocal": {
    "agents": [
      {
        "agentId":         "SIM-01",
        "wouldEvict": [
          { "bundleId": "TerrainTextures", "version": "v37", "sizeBytes": 524288000 },
          { "bundleId": "TerrainTextures", "version": "v38", "sizeBytes": 524288000 }
        ],
        "wouldEvictBytes": 1048576000
      },
      ...
    ]
  },
  "masterCache": {
    "wouldEvict": [
      { "bundleId": "ScenarioA-Config", "version": "r12340", "sizeBytes": 1844,
        "reason": "watermark + LRU" }
    ],
    "wouldEvictBytes": 1844
  },
  "nas": {
    "wouldEvict": [
      { "bundleId": "TerrainTextures", "version": "v35", "sizeBytes": 524288000,
        "reason": "exceeded keepLastN" },
      { "bundleId": "TerrainTextures", "version": "v36", "sizeBytes": 524288000,
        "reason": "exceeded keepLastN" }
    ],
    "wouldEvictBytes": 1048576000
  },
  "totalWouldEvict": 2097153688
}
```

The preview is a snapshot — running the same preview five minutes later might show different numbers if access times have changed. The preview ID can be passed to `POST /api/gc/run` to bind the run to "exactly what was previewed."

### 9.4 Running GC Manually

```bash
> curl -X POST http://localhost:8080/api/gc/run `
       -d '{
         "scope":     "All",
         "previewId": "preview-7f3e..."
       }'

← 202 Accepted
{
  "intentId":       "gc-2026-05-21-055500",
  "state":          "Executing",
  "previewMatched": true,
  "startedAt":      "2026-05-21T05:55:30Z"
}
```

Watch progress:

```bash
> curl http://localhost:8080/api/gc/status

← 200 OK
{
  "currentRun": {
    "intentId":  "gc-2026-05-21-055500",
    "state":     "Executing",
    "startedAt": "2026-05-21T05:55:30Z",
    "progress":  { "nas": "Complete", "masterCache": "Executing", "nodeLocal": "Pending" }
  },
  "lastRun":      null,
  "scheduledNext": "2026-05-22T06:00:00Z",
  "deferredFor":  null
}
```

When complete:

```json
{
  "currentRun": null,
  "lastRun": {
    "intentId":      "gc-2026-05-21-055500",
    "state":         "Complete",
    "startedAt":     "2026-05-21T05:55:30Z",
    "completedAt":   "2026-05-21T05:58:12Z",
    "bytesReclaimed": 2097153688
  },
  ...
}
```

### 9.5 History and Post-Hoc Inspection

```bash
> curl 'http://localhost:8080/api/gc/history?since=2026-05-01'

← 200 OK
{
  "runs": [
    {
      "intentId":     "gc-2026-05-21-055500",
      "triggeredBy":  "Operator",
      "state":        "Complete",
      "startedAt":    "2026-05-21T05:55:30Z",
      "completedAt":  "2026-05-21T05:58:12Z",
      "scope":        "All",
      "bytesReclaimed": 2097153688,
      "evictedBytes": { "nodeLocal": 1048576000, "masterCache": 1844, "nas": 1048576000 }
    },
    {
      "intentId":     "gc-2026-05-20-060000",
      "triggeredBy":  "Schedule",
      "state":        "Complete",
      ...
    },
    ...
  ]
}
```

For per-run detail:

```bash
> curl http://localhost:8080/api/gc/runs/gc-2026-05-21-055500

← 200 OK
{
  "intentId":      "gc-2026-05-21-055500",
  "triggeredBy":   "Operator",
  "state":         "Complete",
  ...
  "nas":         { "evictedVersions": [...] },
  "masterCache": { "evictedEntries":  [...] },
  "perAgent":    [
    { "agentId": "SIM-01", "state": "Complete", "evictedVersions": [...] },
    ...
  ]
}
```

The audit trail is durable — useful when investigating "why is bundle X version v37 missing?" months after the fact.

### 9.6 Recovery From `_trash`

GC moves things to `_trash/`, not directly deletes. During `trashRetentionHours`, the move can be reversed.

NAS trash is at `D:\aeropak-nas\bundles\TerrainTextures\_trash\{timestamp}-v37/`. To restore:

```powershell
# Stop the master to prevent concurrent operations
> Move-Item `
    'D:\aeropak-nas\bundles\TerrainTextures\_trash\20260521-055530-v37' `
    'D:\aeropak-nas\bundles\TerrainTextures\versions\v37'

# Restart master, register the version
> curl -X POST http://localhost:8080/api/bundles/TerrainTextures/versions -d '{"version":"v37"}'
```

After `trashRetentionHours` elapses (default 7 days), trash entries are permanently deleted by the next GC tick. Recovery is no longer possible.

Best practice: if you publish a version you immediately want to revert, do it explicitly rather than relying on trash:

```bash
> curl -X DELETE http://localhost:8080/api/bundles/TerrainTextures/versions/v37-bad
```

(This moves to trash with full operator audit. Trying to recover via filesystem manipulation is for "I really need that thing GC just took" situations.)

### What You Just Learned

- GC runs on a daily schedule (configured `scheduledTime`), with per-scope retention rules
- Three scopes: `nodeLocal`, `masterCache`, `nas`. Each configured independently.
- Preview (`POST /api/gc/preview`) shows what GC would evict without changing state
- Manual run (`POST /api/gc/run`) optionally binds to a previewId
- History (`GET /api/gc/history`) and per-run detail (`GET /api/gc/runs/{id}`) provide audit trail
- GC never touches recordings — operator-driven only
- `_trash/` retains evicted items for `trashRetentionHours` (default 7 days)

### What's Next

Chapter 10 ties Part I together with Aeropak's full daily operational cycle — publishing, deploying, recording, fleet-sync, GC — all in sequence.

---

## Chapter 10 — Tying It Together: Aeropak's Daily Cycle

This chapter walks through one operational day at Aeropak, end to end, showing how the primitives from chapters 1-9 compose. It's deliberately concrete: real API calls, real timing, real failure modes. If chapters 1-9 left any "but how does it actually run in production?" gaps, this chapter fills them.

### 10.1 The Cast

- **Fleet**: 16 render nodes (`SIM-01` through `SIM-16`), 4 instructor stations (`INS-01` through `INS-04`), 2 relay servers (`REL-EAST`, `REL-WEST`)
- **Network**: two segments (east rack, west rack); 1 master on its own server
- **Bundles**:
  - `TerrainTextures` (RuntimeAsset, ~8 GB, updated weekly)
  - `ScenarioA-Config`, `ScenarioB-Config`, ... `ScenarioZ-Config` (Config, ~50 KB each, updated per-session)
  - `TerrainDatabase` (ChunkedHugeFile, ~80 GB, updated monthly)
  - `WeatherModelData` (Dataset, ~500 MB, updated daily)
- **External system**: a flight-schedule controller that knows which sessions run when, which scenarios they use, and which physical nodes to assign

### 10.2 04:00 — CI Pipeline Publishes Day's Content

Aeropak's nightly build runs from 02:00-04:00. By 04:00, fresh `WeatherModelData` and any updated scenario configs are ready. The build pipeline publishes them:

```powershell
# Build agent runs:
> syncpub publish WeatherModelData 2026-05-21 `
    --source-dir D:\build\weather\2026-05-21 `
    --category Dataset `
    --nas-root \\nas\sync `
    --activation atomic-directory-swap `
    --target-path Data\Weather `
    --master-url http://master.aeropak.local:8080 `
    --auto-register `
    --tag pipeline=weather-nightly `
    --tag build-date=2026-05-21
```

`syncpub` returns exit code 0. The bundle is on the NAS, registered with the master. If any scenario configs changed (Aeropak's build figures this out via git diff), they're published similarly.

The build pipeline writes a success file: `\\build-server\publishes\2026-05-21\complete.txt`. The downstream scheduler watches for this file.

### 10.3 04:30 — Fleet Sync Window

The configured fleet sync window is 04:30-06:00. At 04:30 the master's scheduler detects:

```
[04:30:00 INF SyncMaster] FleetSyncScheduler: entering window (04:30-06:00)
[04:30:00 INF SyncMaster] FleetSyncMode: Enabled (source=Scheduled)
[04:30:01 INF SyncMaster] Computing planned deploys for fleet sync
[04:30:01 INF SyncMaster] WeatherModelData: 16/16 agents behind (latest=2026-05-21, current=2026-05-20)
[04:30:01 INF SyncMaster] Planned 16 deploy intents across 2 segments
[04:30:01 INF SyncMaster] Dispatching with maxConcurrentPerSegment=5
```

For 90 minutes the master converges the fleet. The 500 MB `WeatherModelData` reaches every node. Behind the scenes:

- `REL-EAST` pulls once from master (which pulls once from NAS); serves 8 east-rack agents from cache
- Same for `REL-WEST` and its 8 agents
- Each agent stages, verifies, activates (`atomic-directory-swap` repoints `Data\Weather` junction)

By 05:30 the fleet is converged. The window stays open through 06:00, but there's nothing more to do.

### 10.4 06:00 — Garbage Collection

At 06:00 the GC scheduler ticks. Fleet sync just ended (window 04:30-06:00 closed at 06:00); `deferOnFleetSync` check passes; GC proceeds:

```
[06:00:00 INF SyncMaster] GcScheduler: triggering scheduled run (scope=All)
[06:00:01 INF SyncMaster] GC intent gc-2026-05-21-060000 created
[06:00:01 INF SyncMaster] Phase: nas - scanning bundles
[06:00:03 INF SyncMaster] TerrainTextures has 6 versions, keepLastN=5, retiring v37 → _trash
[06:00:03 INF SyncMaster] WeatherModelData has 6 versions, keepLastN=5, retiring 2026-05-15 → _trash
[06:00:08 INF SyncMaster] Phase: nas complete, evicted 524288000 bytes
[06:00:08 INF SyncMaster] Phase: masterCache - evaluating watermark
[06:00:09 INF SyncMaster] Master cache at 87% of 200GB, below watermark, skipping
[06:00:09 INF SyncMaster] Phase: nodeLocal - dispatching to agents
[06:00:10 INF SyncMaster] Dispatched RunGarbageCollection to 20 agents
[06:08:00 INF SyncMaster] All agents acked GC
[06:08:00 INF SyncMaster] GC complete: reclaimed 8589934592 bytes total
```

The history is recorded for later audit.

### 10.5 06:30 — Schedule Controller Pre-Stages Sessions

The flight schedule for the day:

```
09:00-11:00  ScenarioA on SIM-01, SIM-02, SIM-05, INS-01
11:00-13:00  ScenarioB on SIM-03, SIM-04, INS-01
14:00-16:00  ScenarioA on SIM-10, SIM-11, SIM-12, INS-02
```

The schedule controller, at 06:30, fetches the day's plan and starts pre-staging. For the 09:00 session:

```python
# Pseudo-code; the actual integration is whatever the scheduler uses

assignments = [
    ("SIM-01", "session-09:00-A"),
    ("SIM-02", "session-09:00-A"),
    ("SIM-05", "session-09:00-A"),
    ("INS-01", "session-09:00-A"),
]

# Phase 1: assign membership (no group conflict, fleet sync window already closed)
for (agent, group) in assignments:
    requests.post(f"{master}/api/membership",
                  json={"agentId": agent, "groupId": group})

# Phase 2: deploy session-specific config as a coordinated transaction
intent_id = f"deploy-09:00-A-{date.today()}"
response = requests.post(f"{master}/api/deploy", json={
    "intentId":            intent_id,
    "bundleId":            "ScenarioA-Config",
    "version":             "r12350",  # today's version
    "target":              {"type": "Group", "groupId": "session-09:00-A"},
    "priority":            "High",
    "requireCoordination": True,
    "failurePolicy":       "OperatorIntervention"  # halt if anything's wrong; humans decide
})
transaction_id = response.json()["transactionId"]
```

The scheduler now waits for the deploy to complete. It polls the transaction:

```python
while True:
    state = requests.get(f"{master}/api/transactions/{transaction_id}").json()
    if state["state"] == "Complete":
        break
    if state["state"] in ("AwaitingOperator", "CommitFailed", "Cancelled"):
        alert_operator(state)
        return
    time.sleep(5)
```

By ~06:35 the transaction completes. All four agents are at `ScenarioA-Config r12350`.

### 10.6 08:55 — Final Readiness Check

Five minutes before session start, the scheduler verifies the group is ready:

```bash
> curl 'http://master.aeropak.local:8080/api/groups/session-09:00-A/readiness'

← 200 OK
{
  "groupId":         "session-09:00-A",
  "ready":           true,
  "agentCount":      4,
  "agents": [
    { "agentId": "SIM-01", "currentVersion": "r12350", "presence": "Online", "ready": true },
    { "agentId": "SIM-02", "currentVersion": "r12350", "presence": "Online", "ready": true },
    { "agentId": "SIM-05", "currentVersion": "r12350", "presence": "Online", "ready": true },
    { "agentId": "INS-01", "currentVersion": "r12350", "presence": "Online", "ready": true }
  ]
}
```

Ready. Scheduler signals "go" to the rest of the flight controller. At 09:00 the session starts.

### 10.7 09:00-11:00 — Session Running, Recordings Streaming

During the session, the simulator on each node records continuously. The application on each agent calls into Aeropak's recording controller, which calls:

```bash
> curl -X POST http://master.aeropak.local:8080/api/recordings -d '{
    "sessionId":     "rec-09:00-A-2026-05-21",
    "logicalNodeId": 42,
    "files": [
      { "relativePath": "pilot-inputs.bin", "size": 12000000 },
      { "relativePath": "video/cam1.mp4",   "size": 240000000 }
    ]
  }'
```

This happens at the start of recording. As the session progresses, the agent zips and chunk-uploads in the background. Files grow on the agent; the agent re-declares as needed. New chunks flow upward to the master, which assembles them in `/NAS/Recordings/rec-09:00-A-2026-05-21/_staging/42/chunks/`.

The data plane sees ~250 MB of recording data per LN, four LNs, over two hours. About 30 MB/min sustained per agent. Fits comfortably in the segment's bandwidth.

### 10.8 11:00 — Session Ends

Scheduler signals end-of-session. The recording controller calls finalize:

```bash
> curl -X POST 'http://master.aeropak.local:8080/api/sessions/rec-09:00-A-2026-05-21/finalize'

← 200 OK
{
  "status":       "Complete",
  "finalizedAt":  "2026-05-21T11:00:14Z",
  "missingNodes": []
}
```

`_session.json` is on the NAS. The instructor's review tool will be able to load it.

Then clear memberships:

```bash
> curl -X POST http://master.aeropak.local:8080/api/membership -d '{
    "agentId": "SIM-01", "groupId": null
  }'
# (same for SIM-02, SIM-05, INS-01)
```

The agents are no longer in any group. The scheduler can assign them to the next session (the 11:00 session was scheduled to start now — it gets these nodes plus or minus depending on the schedule).

### 10.9 13:00 — Instructor Reviews Morning Session

The instructor, on their workstation, opens the review tool. The tool triggers replay:

```bash
> curl -X POST http://master.aeropak.local:8080/api/recordings/replay -d '{
    "sessionId":      "rec-09:00-A-2026-05-21",
    "logicalNodeIds": [42, 43, 44, 45]
  }'

← 202 Accepted
{
  "intents": [
    { "intentId": "rec-dn-...", "agentId": "INS-02", "logicalNodeId": 42, "state": "Pending" },
    { "intentId": "rec-dn-...", "agentId": "INS-02", "logicalNodeId": 43, "state": "Pending" },
    { "intentId": "rec-dn-...", "agentId": "INS-02", "logicalNodeId": 44, "state": "Pending" },
    { "intentId": "rec-dn-...", "agentId": "INS-02", "logicalNodeId": 45, "state": "Pending" }
  ]
}
```

Master streams the recording zips from NAS to `INS-02`. The review tool loads them.

### 10.10 23:00 — Day's Quiet Period

By 23:00 sessions are done. The master is idle except for occasional health checks. Snapshots write every minute. Operator messages quiet.

### 10.11 01:00 Next Day — Cycle Repeats

The cycle from §10.2 starts again with the next build pipeline run. Yesterday's recordings, the bundles deployed today, the GC history — all of it is queryable, auditable, and recoverable.

### 10.12 What Goes Wrong (And What Doesn't)

Real days don't run this cleanly. A few common failures and their handling:

**Master restart at 09:30** — between scenes of the morning session. Agents reconnect within 30s of master restart. Recording uploads in flight on the agent side keep chunking; chunks go to the master once it's back. No recording data is lost.

**SIM-05 hardware failure at 09:45** — node dies mid-session. The master detects it `Unreachable` after 30s. The recording intent for SIM-05's LN sits at `Executing` because the agent isn't there to ack. At session end:
- Finalize without `?force=true` → 409 listing SIM-05 as missing
- Operator decides: this is a hardware failure, not transient. Finalize with `?force=true`. Session marker becomes `Partial`; missingNodes lists SIM-05's LN. Review tools handle Partial sessions gracefully.

**Schedule controller bug deploys wrong scenario at 11:00** — the controller deploys `ScenarioC-Config` to nodes that should have `ScenarioB-Config`. Discovered at 11:02. Roll forward:
- Deploy correct version as a new transaction
- The previous (wrong) deploy's transaction is already complete; nothing to roll back

If discovered fast enough (during prepare phase), `DELETE /api/transactions/{wrong-tx-id}` cancels it without anyone activating the wrong version.

**`REL-EAST` disk fills** — alerts page the operator. Operator runs `POST /api/gc/run { scope: "MasterCache" }` if applicable, or restarts the relay to clear in-memory state, or inspects the cache and identifies stale entries. The fallback path means agents in the east segment temporarily fetch directly from master while the relay recovers.

### 10.13 What You Just Learned

- A real operational day chains: publish → fleet sync → GC → schedule controller → coordinated deploy → readiness check → session → recordings → finalize → review → repeat
- The schedule controller is an *external* system that uses the sync system's API; the sync system doesn't know about flight schedules
- The patterns from chapters 2-9 compose without sharp edges: memberships and transactions, fleet sync and GC, recordings and replay all use the same intent and state-machine models
- Failures (master restart, agent failure, wrong deploy, relay outage) have well-defined recovery paths that don't require operator panic

### What's Next: Parts II and III

You've now completed Part I. You can run the system, understand its data flow, and integrate against its APIs. Part II is reference material — every endpoint, every flag, every state. Part III is operations material — how to diagnose problems, recover from failures, tune for performance, and configure networking and firewalls.

For most integrators, Part I is enough to get started. Come back to Part II when you need exact API shapes, and Part III when something needs investigation.

---

# PART II — REFERENCE

---

## Chapter 11 — CLI Reference: `syncpub`

The `syncpub` CLI has seven subcommands. This chapter documents each one with its full flag set, exit codes, and worked examples.

### 11.1 `syncpub publish`

Publish a new version of a bundle to the NAS.

**Synopsis**

```
syncpub publish <bundleId> <version>
    --source-dir <path>
    --category <RuntimeAsset|Config|Dataset|ChunkedHugeFile>
    --nas-root <path>
    [--container <zip|none>]
    [--activation <atomic-directory-swap|in-place|cooperative-hot-swap>]
    [--target-path <path>]
    [--chunk-size <size>]
    [--compression <store|deflate|auto>]
    [--compression-rules <path>]
    [--description <text>]
    [--tag <key>=<value>]
    [--master-url <url>]
    [--auto-register]
    [--parallel <N>]
    [--dry-run]
    [--force]
    [--required-for-session]
    [--log-file <path>]
    [--verbose|--quiet]
```

**Required arguments**

- `<bundleId>` — case-sensitive identifier. ASCII letters, digits, `-`, `_`, `.`. Max 128 chars. Reserved names (see §13.5) refused.
- `<version>` — version string. Same character rules as `bundleId`. Max 128 chars.
- `--source-dir <path>` — directory containing the files to publish. Must exist and be non-empty.
- `--category <enum>` — one of `RuntimeAsset`, `Config`, `Dataset`, `ChunkedHugeFile`. Determines defaults.
- `--nas-root <path>` — root of the NAS bundles tree. UNC (`\\nas\sync`) or local (`D:\Sync`).

**Optional arguments**

| Flag | Default | Meaning |
|---|---|---|
| `--container <type>` | `zip` for first three categories; `none` for `ChunkedHugeFile` | Container format. `none` means a single raw file. |
| `--activation <mode>` | category-dependent (see §11.1.5) | How the agent makes the bundle live |
| `--target-path <path>` | required for `atomic-directory-swap` / `cooperative-hot-swap` | Relative path under agent's app data root |
| `--chunk-size <size>` | `64MB` | Only valid for `--container none`. Examples: `64MB`, `128MB`, `1GB`. |
| `--compression <mode>` | `auto` | `store` / `deflate` / `auto` (file-type heuristics) |
| `--compression-rules <path>` | none | Override built-in auto-rules |
| `--description <text>` | empty | Surfaces in `GET /api/bundles/{id}/versions/{v}` |
| `--tag <key>=<value>` | none; repeatable | Opaque metadata in manifest's `customTags` |
| `--master-url <url>` | not set | POST notification to master after publish |
| `--auto-register` | false | Auto-call `POST /api/bundles` for unknown bundles |
| `--parallel <N>` | logical CPU count | Parallel hash workers |
| `--dry-run` | false | Validate; don't write anything |
| `--force` | false | Overwrite existing version with different content |
| `--required-for-session` | false | Sets bundle's `requiredForSession` flag in registry |
| `--log-file <path>` | stderr only | Additional structured-JSON log destination |
| `--verbose` | false | Per-file logging |
| `--quiet` | false | Suppress all output except errors |

**11.1.5 Activation Mode Defaults**

| Category | Default `activation` |
|---|---|
| `RuntimeAsset` | `atomic-directory-swap` |
| `Config` | `atomic-directory-swap` |
| `Dataset` | `atomic-directory-swap` |
| `ChunkedHugeFile` | `in-place` |

`cooperative-hot-swap` is incompatible with `--container none`.

**11.1.6 Compression Mode `auto`**

When `--compression auto`:

- *store* (no compression) for already-compressed types:
  - `.zip .gz .7z .rar`
  - `.png .jpg .jpeg .webp .dds .bc7 .bc3 .ktx2`
  - `.ogg .opus .mp3 .mp4 .webm .h264 .h265`
- *deflate* at `CompressionLevel.Optimal` for everything else

Override via `--compression-rules <file>`:

```json
{
  "store":   [".dds", ".jpg", ".my-already-compressed-ext"],
  "deflate": ["*"]
}
```

**11.1.7 Master Notification**

When `--master-url` is set, after publish, `syncpub` calls `POST {master-url}/api/bundles/{bundleId}/versions`. On 404 (unknown bundle), if `--auto-register` was passed, the CLI calls `POST /api/bundles` first to create the bundle, then retries.

Notification failure is non-fatal — NAS state is correct; exit code 10. Rerun `syncpub notify-only` later.

**Examples**

Standard config publish:

```bash
> syncpub publish ScenarioA-Config r12345 \
    --source-dir D:\build\scenarioA \
    --category Config \
    --nas-root \\nas\sync \
    --activation atomic-directory-swap \
    --target-path Data\Configs\ScenarioA
```

CI publish with auto-registration:

```bash
> syncpub publish TerrainTextures v42 \
    --source-dir D:\build\textures\v42 \
    --category RuntimeAsset \
    --nas-root \\nas\sync \
    --activation atomic-directory-swap \
    --target-path Data\Textures \
    --master-url http://master.aeropak.local:8080 \
    --auto-register \
    --tag build-pipeline=tex-nightly \
    --tag git-sha=8a3f291 \
    --description "Texture pack v42 (nightly)"
```

Huge-file with custom chunk size:

```bash
> syncpub publish TerrainDatabase 2026-05-21-001 \
    --source-dir D:\build\terrain \
    --category ChunkedHugeFile \
    --container none \
    --nas-root \\nas\sync \
    --chunk-size 128MB \
    --activation in-place \
    --target-path Data\Terrain\dataset.bin \
    --parallel 16
```

### 11.2 `syncpub verify`

Verify integrity of a published version.

```
syncpub verify <bundleId> <version> --nas-root <path> [--level <1-5>] [--verbose]
```

**Verification levels:**

| Level | What it checks | Speed |
|---|---|---|
| 1 | `published.json` exists; gate present | Instant |
| 2 | `manifest.json` parses and validates | Milliseconds |
| 3 | Archive (or raw file) matches `archive.sha256` | Seconds-minutes |
| 4 | Every zip entry matches `files[].sha256` (default) | Minutes |
| 5 | Re-extract zip; re-hash extracted; re-compare | Slowest |

**Examples:**

```bash
> syncpub verify TerrainTextures v42 --nas-root \\nas\sync --level 4

[verify] L1: gate present                                 OK
[verify] L2: manifest schema valid                        OK
[verify] L3: archive matches manifest.archive.sha256      OK
[verify] L4: 1248 file entries match individual hashes    OK
[verify] PASS (level 4) in 12.4 s
```

Failure output names the specific file and the mismatched hashes. Exit code 0 on pass; non-zero on failure.

### 11.3 `syncpub list` and `syncpub info`

```
syncpub list --nas-root <path> [--bundle <bundleId>]
syncpub info <bundleId> <version> --nas-root <path>
```

`list` enumerates bundles and versions:

```
ScenarioA-Config
  r12343    2026-05-19T14:30:00Z   3 files,   1.8 KB
  r12345    2026-05-21T14:32:18Z   3 files,   1.8 KB

TerrainTextures
  v42       2026-05-22T22:00:00Z   1248 files, 7.9 GB
```

`info` shows one version in detail (manifest summary, tags, hashes, etc.).

### 11.4 `syncpub clean-drafts` and `syncpub clean-orphans`

```
syncpub clean-drafts  --nas-root <path> [--older-than <duration>] [--dry-run]
syncpub clean-orphans --nas-root <path> [--dry-run]
```

`clean-drafts` removes stale `_draft/` directories (left behind by crashed publishes). `clean-orphans` removes `versions/{v}/` directories without a `published.json` gate.

Both move-to-trash rather than directly delete; trash retention applies.

### 11.5 `syncpub notify-only`

```
syncpub notify-only <bundleId> <version> --nas-root <path> --master-url <url> [--auto-register]
```

Re-sends master notification after a publish that exited with code 10. NAS-state-only; doesn't re-publish.

### 11.6 Exit Code Reference

| Code | Meaning | Common causes |
|---|---|---|
| `0` | Success | — |
| `1` | Argument or input validation error | Bad flags, invalid bundleId, missing required arg, reserved name |
| `2` | Source files unreadable | `--source-dir` missing, files locked, permission denied |
| `3` | NAS unreachable or write-denied | UNC unreachable, no write permission |
| `4` | Version already exists with different content | Bump version or use `--force` |
| `5` | On-NAS verification failed | Bytes mismatch after write; investigate NAS |
| `6` | Atomic rename failed | Cross-volume or permission |
| `10` | Publish succeeded but master notification failed | Rerun `notify-only` |
| `99` | Unhandled exception | Bug; capture log file |

Exit codes are stable — CI pipelines can branch on them.

### 11.7 Environment Variables and Log Files

| Variable | Equivalent flag |
|---|---|
| `SYNCPUB_NAS_ROOT` | `--nas-root` |
| `SYNCPUB_MASTER_URL` | `--master-url` |
| `SYNCPUB_PARALLEL` | `--parallel` |
| `SYNCPUB_LOG_FILE` | `--log-file` |
| `SYNCPUB_VERBOSE` | `--verbose` (`1`/`true`/`yes`) |

Command-line flags override environment variables.

Log files: default `%TEMP%\syncpub\syncpub-{timestamp}-{run-id}.log`. First stdout line is `LOG_FILE={path}` so wrapping scripts can find it. Structured JSON, one record per line.

Old logs (>30 days) are cleaned up automatically by future invocations.

---

## Chapter 12 — HTTP API Reference

The master exposes two HTTP surfaces:

- **Control plane**: `/api/*` — RESTful, JSON, the integration surface for tools and operators
- **Data plane**: `/content/*` — raw bytes, used by agents for bundle and recording transfer

This chapter documents the control plane endpoint by endpoint. The data plane is internal — agents handle it; you should never call `/content/*` directly from integration code.

### 12.1 Conventions

**Content type**: All control-plane requests and responses use `application/json; charset=utf-8` unless otherwise noted.

**Error format**: Errors return RFC 7807 problem details with `Content-Type: application/problem+json`:

```json
{
  "type":     "https://sync/errors/bundle-not-registered",
  "title":    "Bundle not registered",
  "status":   404,
  "detail":   "No bundle with id 'TerrainTextures' exists.",
  "instance": "/api/bundles/TerrainTextures/versions"
}
```

**Idempotency**: Three patterns:
- *Client-supplied intent id*: `POST /api/deploy` and `POST /api/recordings` accept an `intentId` (UUID) in the body. Repeating the call with the same id returns the existing intent.
- *Natural keys*: `POST /api/bundles/{bundleId}/versions` is idempotent on `(bundleId, version)`.
- *State-target endpoints*: `POST /api/membership`, `POST /api/fleet-sync-mode` set desired state; repeating converges.

**Pagination**: List endpoints use cursor-based pagination:

```
GET /api/intents?cursor=eyJpZCI6...&limit=50
```

Response includes `nextCursor` (null when no more). Default limit 50, max 500.

**Identity**: Endpoints take either `agentId` (machine-level identity, string) or `logicalNodeId` (app-facing identity, integer). Documented per endpoint.

### 12.2 Bundles — `/api/bundles/*`

The bundle registry defines what bundles the master knows about (independent of which versions are published).

**`POST /api/bundles`** — Register a bundle

Request:
```json
{
  "bundleId":       "TerrainTextures",
  "dataCategory":   "RuntimeAsset",
  "defaultScope":   { "type": "Fleet" },
  "activationMode": "atomic-directory-swap",
  "retentionCount": 5,
  "staleAfter":     "24h",
  "requiredForSession": false
}
```

| Field | Required | Notes |
|---|---|---|
| `bundleId` | yes | Must match what `syncpub publish` uses |
| `dataCategory` | yes | `RuntimeAsset` / `Config` / `Dataset` / `ChunkedHugeFile` |
| `defaultScope` | yes | `{type: "Fleet"}`, `{type: "Group", groupId: "..."}`, `{type: "Capability", capabilityFilter: "..."}` |
| `activationMode` | yes | `atomic-directory-swap` / `in-place` / `cooperative-hot-swap` |
| `retentionCount` | no, default 5 | How many versions to keep on NAS |
| `staleAfter` | no, default `"24h"` | Duration after which an Executing intent is marked stale |
| `requiredForSession` | no, default false | Affects retention (+1 extra version kept) and readiness checks |

Response: `201 Created`:
```json
{
  "bundleId":     "TerrainTextures",
  "dataCategory": "RuntimeAsset",
  "defaultScope": { "type": "Fleet" },
  "createdAt":    "2026-05-21T10:00:30Z",
  "versions":     []
}
```

Errors: `400` invalid body; `409` already registered (use PUT to update).

**`GET /api/bundles`** — List bundles

Query parameters: `cursor`, `limit` (pagination).

Response:
```json
{
  "items": [
    {
      "bundleId":          "TerrainTextures",
      "dataCategory":      "RuntimeAsset",
      "latestVersion":     "v42",
      "latestPublishedAt": "2026-05-22T22:00:00Z",
      "versionCount":      3
    }
  ],
  "nextCursor": null
}
```

**`GET /api/bundles/{bundleId}`** — Bundle detail

Response:
```json
{
  "bundleId":          "TerrainTextures",
  "dataCategory":      "RuntimeAsset",
  "defaultScope":      { "type": "Fleet" },
  "activationMode":    "atomic-directory-swap",
  "retentionCount":    5,
  "staleAfter":        "24h",
  "requiredForSession": false,
  "createdAt":         "2026-05-14T22:00:00Z",
  "versions": [
    { "version": "v40", "publishedAt": "2026-05-14T22:00:00Z", "sizeBytes": 7837214208 },
    { "version": "v41", "publishedAt": "2026-05-21T22:00:00Z", "sizeBytes": 7902341234 },
    { "version": "v42", "publishedAt": "2026-05-22T22:00:00Z", "sizeBytes": 7902341234 }
  ]
}
```

Errors: `404` unknown bundle.

**`PUT /api/bundles/{bundleId}`** — Update bundle metadata

Same body as POST. Only changeable fields: `defaultScope`, `activationMode`, `retentionCount`, `staleAfter`, `requiredForSession`. Changing `dataCategory` is refused (`409`).

Response: `200 OK` with the updated bundle.

**`DELETE /api/bundles/{bundleId}`** — Deregister bundle

Removes from registry. Does NOT delete NAS bundle data — only the master's awareness. Existing intents referencing the bundle stay; new deploys for it fail with 404 until re-registered.

Response: `204 No Content`. Errors: `404`, `409` (if intents in flight).

**`POST /api/bundles/rescan`** — Re-scan NAS for new versions

Tells the master to scan `{NasRoot}/bundles/` for new `published.json` files. Useful after manual `syncpub publish` without `--master-url`.

Response:
```json
{
  "rescannedAt":    "2026-05-21T10:30:00Z",
  "bundlesScanned": 12,
  "versionsAdded":  3,
  "newVersions": [
    { "bundleId": "ScenarioA-Config", "version": "r12345", "publishedAt": "..." }
  ]
}
```

Idempotent. Calling when nothing's new returns `versionsAdded: 0`.

**`POST /api/bundles/{bundleId}/versions`** — Register a new version

Called by `syncpub` after publish (when `--master-url` is set). The master reads the manifest from NAS at `{NasRoot}/bundles/{bundleId}/versions/{version}/`.

Request:
```json
{ "version": "v42" }
```

Response: `201 Created`:
```json
{
  "bundleId":     "TerrainTextures",
  "version":      "v42",
  "publishedAt":  "2026-05-22T22:00:00Z",
  "groupHash":    "sha256:8a3f291...",
  "fileCount":    1248,
  "totalBytes":   7902341234,
  "registeredAt": "2026-05-22T22:00:05Z"
}
```

Errors: `404` (bundle not registered — use `?autoRegister=true` to auto-create); `404` (version not present on NAS); `409` (manifest hash mismatch with `published.json.manifestSha256`).

**`GET /api/bundles/{bundleId}/versions/{version}`** — Version detail

Response includes the full manifest content plus master metadata:
```json
{
  "bundleId":      "TerrainTextures",
  "version":       "v42",
  "manifest": { /* full manifest.json content */ },
  "registeredAt":  "2026-05-22T22:00:05Z",
  "deployedAgents": ["SIM-01", "SIM-02", ...]
}
```

### 12.3 Deploy and Intents — `/api/deploy`, `/api/intents/*`

**`POST /api/deploy`** — Create a deploy intent

Request:
```json
{
  "intentId":  "deploy-001",
  "bundleId":  "TerrainTextures",
  "version":   "v42",
  "target":    { "type": "Capability", "capabilityFilter": "render" },
  "priority":  "Normal",
  "deadline":  null,
  "requireCoordination": null,
  "failurePolicy":       null
}
```

| Field | Required | Notes |
|---|---|---|
| `intentId` | yes | Client-supplied UUID. Idempotency key. |
| `bundleId` | yes | Must be registered |
| `version` | yes | Must be published |
| `target` | yes | See target types below |
| `priority` | no, default `Normal` | `Background` / `Normal` / `High` |
| `deadline` | no | ISO8601 timestamp; if intent isn't Complete by then, master warns |
| `requireCoordination` | no | `null` → default per target type. `true` → wrap in transaction. `false` → no transaction. |
| `failurePolicy` | no | Only meaningful when `requireCoordination` resolves to `true`. `RollbackAll` or `OperatorIntervention` |

**Target types:**

```json
{ "type": "Agent",       "agentIds": ["SIM-01", "SIM-02"] }
{ "type": "Capability",  "capabilityFilter": "render" }          // single capability
{ "type": "Capability",  "capabilityFilter": "render,physics" } // AND across capabilities
{ "type": "Fleet" }
{ "type": "LogicalNode", "logicalNodeIds": [42, 43] }
{ "type": "Group",       "groupId": "session-A" }
```

`requireCoordination` defaults: `true` for `Group` targets, `false` for all others.

Response: `202 Accepted`:
```json
{
  "intentId":       "deploy-001",
  "transactionId":  "txn-9b3f...",   // null when requireCoordination resolved to false
  "state":          "Pending",
  "resolvedAgents": ["SIM-01", "SIM-02", "SIM-03"],
  "createdAt":      "2026-05-21T10:00:00Z"
}
```

Errors:
- `400` — invalid body, unknown target type, cooperative-hot-swap + RollbackAll combination
- `404` — bundle, version, group, or capability not found
- `409` — target resolves to zero agents (no matching capability, empty group)

**`GET /api/intents`** — List intents

Query parameters:
- `state` — `Pending` / `Executing` / `Complete` / `Failed` / `Cancelled`
- `bundleId`, `agentId`, `transactionId`
- `since`, `until` — ISO8601
- `cursor`, `limit`

Response:
```json
{
  "items": [
    {
      "intentId":      "deploy-001",
      "bundleId":      "TerrainTextures",
      "version":       "v42",
      "target":        { "type": "Capability", "capabilityFilter": "render" },
      "state":         "Executing",
      "transactionId": "txn-9b3f...",
      "createdAt":     "2026-05-21T10:00:00Z",
      "lastUpdatedAt": "2026-05-21T10:01:30Z"
    }
  ],
  "nextCursor": null
}
```

**`GET /api/intents/{intentId}`** — Intent detail

```json
{
  "intentId":      "deploy-001",
  "bundleId":      "TerrainTextures",
  "version":       "v42",
  "target":        { "type": "Capability", "capabilityFilter": "render" },
  "state":         "Executing",
  "transactionId": "txn-9b3f...",
  "createdAt":     "2026-05-21T10:00:00Z",
  "lastUpdatedAt": "2026-05-21T10:01:30Z",
  "childIntents": [
    {
      "subIntentId":     "deploy-001-SIM-01",
      "agentId":         "SIM-01",
      "state":           "Executing",
      "bundleState":     "Transferring",
      "progressPct":     47,
      "lastError":       null
    },
    {
      "subIntentId":     "deploy-001-SIM-02",
      "agentId":         "SIM-02",
      "state":           "Complete",
      "bundleState":     "Active",
      "currentVersion":  "v42"
    }
  ]
}
```

Errors: `404` unknown intent.

**`DELETE /api/intents/{intentId}`** — Cancel intent

Pending intents are cancelled cleanly. Executing intents: the body explains why cancellation may not be possible mid-flight (the agent may already be activating). For mid-flight cancellation of transactions, use `DELETE /api/transactions/{id}` instead.

Response: `204 No Content`. Errors: `404`, `409` (already Complete/Failed/Cancelled).

**`POST /api/intents/{intentId}/retry`** — Retry a failed intent

Resets a `Failed` intent (or a child sub-intent) to Pending. Master re-dispatches.

Response: `200 OK` with the intent (state now `Pending`). Errors: `404`, `409` (not in Failed state).

### 12.4 Membership — `/api/membership`, `/api/membership/agents`

**`POST /api/membership`** — Set or clear group membership

Request:
```json
{
  "agentId": "SIM-01",
  "groupId": "session-09:00-A"
}
```

Or to clear: `"groupId": null`.

`agentId` may be substituted with `logicalNodeId` (integer); master resolves to the hosting agent.

Response: `200 OK`:
```json
{
  "agentId":          "SIM-01",
  "previousGroupId":  null,
  "currentGroupId":   "session-09:00-A",
  "triggeredIntents": ["...", "..."]
}
```

`triggeredIntents` lists intents created by auto-deploy on group join.

Errors:
- `404` — unknown agent or logical node
- `400` — both `agentId` and `logicalNodeId` provided and inconsistent
- `409` — agent already in another group (clear first with `groupId: null`); OR fleet sync mode is active (see §12.7)

**`GET /api/membership/agents`** — List agents in a group

```
GET /api/membership/agents?groupId=session-09:00-A
```

Response:
```json
{
  "groupId": "session-09:00-A",
  "agents":  ["SIM-01", "SIM-02"]
}
```

Empty group returns `{"groupId":"...","agents":[]}` with `200`, not `404`. Errors: `400` if `groupId` parameter is missing.

**`GET /api/groups`** — List all populated groups

Response:
```json
{
  "groups": [
    {
      "groupId": "session-09:00-A",
      "memberAgents": [
        { "agentId": "SIM-01", "logicalNodeIds": [42, 43] },
        { "agentId": "SIM-02", "logicalNodeIds": [44] }
      ]
    }
  ]
}
```

### 12.5 Fleet Observation — `/api/status`, `/api/status/{agentId}`

**`GET /api/status`** — Full fleet snapshot

Response:
```json
{
  "master": {
    "agentId":               "master",
    "startedAt":             "2026-05-21T10:00:00Z",
    "snapshotLastWrittenAt": "2026-05-21T10:30:00Z"
  },
  "fleet": {
    "agents": [
      {
        "agentId":            "SIM-01",
        "presence":           "Online",
        "lastSeenAt":         "2026-05-21T10:30:05Z",
        "connectedAt":        "2026-05-21T10:00:00Z",
        "segmentId":          "lab-floor",
        "capabilities":       ["render", "physics"],
        "logicalNodeIds":     [42, 43],
        "currentGroupId":     null,
        "appliedConfigVersion": "2026-05-21T10:11:00Z",
        "installedVersions": [
          { "bundleId": "TerrainTextures", "version": "v42", "state": "Active" },
          { "bundleId": "ScenarioA-Config", "version": "r12350", "state": "Active" }
        ]
      }
    ]
  },
  "bundles": [
    { "bundleId": "TerrainTextures", "latestVersion": "v42", "versionCount": 3 }
  ]
}
```

`presence` values: `Online`, `Unreachable`, `Disconnected`.

**`GET /api/status/{agentId}`** — Single agent state

Same shape as the agent record in the fleet snapshot, with additional detail:

```json
{
  "agentId":     "SIM-01",
  "presence":    "Online",
  ...
  "bundleStates": [
    {
      "bundleId":    "TerrainTextures",
      "currentVersion": "v42",
      "targetVersion":  "v42",
      "state":          "Active",
      "progressPct":    100,
      "lastActivityAt": "2026-05-21T10:05:00Z"
    }
  ],
  "pendingCommands": [
    { "commandId": "cmd-...", "action": "Stage", "bundleId": "ScenarioB-Config",
      "version": "r9001", "dispatchedAt": "..." }
  ]
}
```

### 12.6 Transactions — `/api/transactions/*`, `/api/groups/{id}/readiness`

**`GET /api/transactions`** — List

Query parameters: `state` (`Pending`/`Preparing`/`ReadyToCommit`/`Committing`/`Complete`/`RollingBack`/`RolledBack`/`PrepareFailed`/`AwaitingOperator`/`CommitFailed`/`Cancelled`), `bundleId`, `groupId`.

Response same shape as intents.

**`GET /api/transactions/{transactionId}`** — Detail

```json
{
  "transactionId":  "txn-9b3f...",
  "bundleId":       "ScenarioA-Config",
  "version":        "r12350",
  "scope":          { "type": "Group", "groupId": "session-09:00-A" },
  "failurePolicy":  "RollbackAll",
  "state":          "Committing",
  "requiredAgents": ["SIM-12", "SIM-15", "SIM-19"],
  "agentStates": [
    { "agentId": "SIM-12", "stage": "Active",     "previousVersion": "r12345" },
    { "agentId": "SIM-15", "stage": "Active",     "previousVersion": "r12345" },
    { "agentId": "SIM-19", "stage": "Activating", "previousVersion": "r12345" }
  ],
  "subIntents": [
    { "intentId": "...", "kind": "Deploy",   "agentId": "SIM-12", "state": "Complete" },
    { "intentId": "...", "kind": "Activate", "agentId": "SIM-12", "state": "Complete" }
  ],
  "createdAt":   "2026-05-21T10:00:00Z",
  "preparedAt":  "2026-05-21T10:01:30Z",
  "committedAt": "2026-05-21T10:02:00Z",
  "completedAt": null
}
```

**`POST /api/transactions/{transactionId}/commit?force=true`** — Force commit

Used when transaction is in `AwaitingOperator` and operator decides to proceed despite failed agents. Successful agents commit; failed agents stay at their previous version.

Response: `200 OK`:
```json
{
  "transactionId":  "txn-9b3f...",
  "state":          "Committing",
  "skippedAgents":  ["SIM-19"]
}
```

Errors: `404`, `409` (transaction not in a state where force-commit applies).

**`DELETE /api/transactions/{transactionId}?rollback=true`** — Cancel

Without `?rollback=true`: cancels Pending/Preparing transactions; `409` if mid-commit.
With `?rollback=true`: also reverts any agents that already committed (rolls them back to `previousVersion`).

Response: `200 OK` with updated state.

**`POST /api/transactions/{transactionId}/rollback`** — Explicit rollback

Reverts the transaction's agents back to `previousVersion`. Works from `CommitFailed`, `Complete`, or operator-initiated post-commit-rollback.

Response: `200 OK`:
```json
{
  "transactionId":  "txn-9b3f...",
  "state":          "RollingBack",
  "rollbackTarget": "r12345"
}
```

**`GET /api/groups/{groupId}/readiness`** — Readiness check

```json
{
  "groupId":         "session-09:00-A",
  "ready":           true,
  "agentCount":      3,
  "agents": [
    { "agentId": "SIM-12", "currentVersion": "r12350", "presence": "Online", "ready": true }
  ],
  "requiredBundles": [
    { "bundleId": "ScenarioA-Config", "version": "r12350", "satisfied": true }
  ]
}
```

`ready: true` iff every agent in group is `Online` AND has every `requiredForSession` bundle at the latest version. Errors: `404` (unknown group, ie no agents currently in it).

### 12.7 Fleet Sync Mode — `/api/fleet-sync-mode/*`

**`GET /api/fleet-sync-mode`** — Current state

```json
{
  "mode":            "Enabled",
  "source":          "Scheduled",
  "currentWindow": {
    "startedAt":     "2026-05-22T01:00:00Z",
    "endsAt":        "2026-05-22T05:00:00Z",
    "secondsRemaining": 12384
  },
  "configuredWindow": "01:00-05:00",
  "agentsWithGroup":  0,
  "intentCounts": {
    "pending":   14,
    "executing": 5,
    "complete":  120,
    "failed":    1
  },
  "inFlightBySegment": {
    "lab-east": 3,
    "lab-west": 2
  },
  "lastTickAt": "2026-05-22T03:14:00Z"
}
```

`mode` values: `Enabled`, `Disabled`. `source` values: `Operator`, `Scheduled`, `None`. `currentWindow` is null when not in a window.

**`POST /api/fleet-sync-mode`** — Enable/disable

```json
{ "enabled": true }
```

Response on success: `200 OK`:
```json
{
  "previousMode": "Disabled",
  "currentMode":  "Enabled",
  "source":       "Operator",
  "enabledAt":    "2026-05-22T01:00:00Z"
}
```

Response on conflict: `409 Conflict`:
```json
{
  "activeGroups": ["session-09:00-A"],
  "agents":       ["SIM-12", "SIM-15", "SIM-19"]
}
```

The 409 body identifies which groups/agents are blocking the enable. Clear those memberships first, then retry.

**`GET /api/fleet-sync-mode/preview`** — Dry-run

Computes what enabling the mode now would dispatch, without changing state.

Response:
```json
{
  "wouldEnable":         true,
  "blockingGroups":      [],
  "wouldDispatchIntents": 28,
  "perSegment": [
    { "segmentId": "lab-east", "intentCount": 14, "bundleCount": 7 }
  ]
}
```

If groups are blocking, `wouldEnable: false` and `blockingGroups` lists them; `wouldDispatchIntents` still reports the count that *would* dispatch if blockers were cleared. Side-effect-free.

### 12.8 Recordings — `/api/recordings`, `/api/sessions/*`

**`POST /api/recordings`** — Declare per-node recording

Request:
```json
{
  "sessionId":     "sess-2026-05-21-flight-007",
  "logicalNodeId": 42,
  "files": [
    { "relativePath": "pilot-inputs.bin", "size": 2400000 },
    { "relativePath": "video/cam1.mp4",   "size": 47000000 }
  ]
}
```

Response: `202 Accepted`:
```json
{
  "intentId":      "rec-up-7f3a...",
  "sessionId":     "sess-2026-05-21-flight-007",
  "logicalNodeId": 42
}
```

Errors: `400` (invalid file list, unknown logical node).

**`GET /api/sessions`** — List sessions

Query: `status` (`pending`/`complete`/`partial`), `since`, `until`, `cursor`, `limit`.

```json
{
  "items": [
    {
      "sessionId":          "sess-...",
      "status":             "Complete",
      "createdAt":          "2026-05-21T14:00:00Z",
      "finalizedAt":        "2026-05-21T15:30:00Z",
      "participatingNodes": [42, 43, 44],
      "missingNodes":       [],
      "totalBytes":         1843200000
    }
  ]
}
```

**`GET /api/sessions/{sessionId}`** — Detail, including upload intents

```json
{
  "summary":      { /* same as list item */ },
  "uploadIntents": [
    {
      "intentId":      "rec-up-...",
      "logicalNodeId": 42,
      "agentId":       "SIM-03",
      "state":         "Complete",
      "bytesUploaded": 49400000
    }
  ]
}
```

Errors: `404` unknown session.

**`POST /api/sessions/{sessionId}/finalize`** — Finalize

Query parameter `force=true` allowed.

Request body (optional):
```json
{
  "expectedNodes": [42, 43, 44]
}
```

If `expectedNodes` is present, it overrides the session's accumulated set.

Response (success): `200 OK`:
```json
{
  "status":       "Complete",
  "finalizedAt":  "2026-05-21T15:30:00Z",
  "missingNodes": []
}
```

Response (incomplete, no force): `409 Conflict`:
```json
{
  "missingNodes":   [44],
  "pendingIntents": [
    { "intentId": "rec-up-...", "logicalNodeId": 44, "bytesUploaded": 432156000, "totalBytes": 768432156 }
  ]
}
```

Response (force, partial): `200 OK`:
```json
{
  "status":       "Partial",
  "finalizedAt":  "2026-05-21T15:35:00Z",
  "missingNodes": [44]
}
```

**`DELETE /api/sessions/{sessionId}`** — Delete

Moves NAS folder to `_trash/` and broadcasts `EvictSession` to all agents.

Response: `204 No Content`. Errors: `404`, `409` (in-flight uploads — cancel them first).

**`POST /api/recordings/replay`** — Replay

Request:
```json
{
  "sessionId":      "sess-...",
  "logicalNodeIds": [42, 43]
}
```

Response: `202 Accepted`:
```json
{
  "intents": [
    { "intentId": "rec-dn-...", "agentId": "SIM-03", "logicalNodeId": 42, "state": "Pending" }
  ]
}
```

Errors: `404` (unknown session, missing LN in partial session).

### 12.9 Garbage Collection — `/api/gc/*`

**`POST /api/gc/preview`** — Dry-run

Request:
```json
{
  "scope":    "All",
  "agentIds": ["SIM-01", "SIM-02"]
}
```

`scope`: `All` / `NodeLocal` / `MasterCache` / `Nas`. `agentIds` restricts NodeLocal scope.

Response: `200 OK` (preview shape varies by scope; see Chapter 9 for full detail).

**`POST /api/gc/run`** — Execute

Request:
```json
{
  "scope":     "All",
  "previewId": "preview-7f3e..."
}
```

`previewId` is optional; when provided, the run binds to exactly what the preview saw (refused if state has changed since).

Response: `202 Accepted`:
```json
{
  "intentId":       "gc-2026-05-21-055500",
  "state":          "Executing",
  "previewMatched": true,
  "startedAt":      "2026-05-21T05:55:30Z"
}
```

**`GET /api/gc/status`** — Current/last run

See Chapter 9 for shape.

**`GET /api/gc/history`** — List recent runs

Query: `since`, `until`, `cursor`, `limit`. Response is list of run summaries.

**`GET /api/gc/runs/{runId}`** — Per-run detail

Returns full per-scope eviction breakdown plus per-agent disposition. Errors: `404`.

### 12.10 Master Cache — `/api/cache/*`

**`GET /api/cache/status`** — Master cache state

```json
{
  "cacheTotalBytes":    21314212032,
  "cacheCount":         47,
  "watermarkPercent":   90,
  "maxCacheBytes":      214748364800,
  "entries": [
    {
      "bundleId":       "TerrainTextures",
      "version":        "v42",
      "sizeBytes":      7902341234,
      "lastAccessedAt": "2026-05-22T03:15:00Z",
      "state":          "Cached"
    }
  ]
}
```

Query parameter `agentId={agentId}` returns relay cache state (when the agent is a relay).

**`POST /api/cache/evict`** — Force-evict a cached entry

Request:
```json
{
  "bundleId": "TerrainTextures",
  "version":  "v40"
}
```

Use with caution — agents that need this entry will re-fetch from NAS on next access.

Response: `200 OK`. Errors: `404` if entry not cached.

### 12.11 Configuration — `/api/config/*`

**`GET /api/config`** — Get current site config

```json
{
  "configVersion": "2026-05-21T10:11:00Z",
  "loadedFrom":    "C:\\ProgramData\\SyncMaster\\site-config.json",
  "config":        { /* full site config */ }
}
```

**`POST /api/config/reload`** — Reload from disk

Response:
```json
{
  "reloadedAt":      "2026-05-21T10:30:00Z",
  "schemaVersion":   1,
  "agentCount":      4,
  "segmentCount":    1,
  "logicalNodeCount": 4
}
```

Errors: `400` if file is malformed.

### 12.12 Operator Messages — `/api/messages`

**`GET /api/messages`** — Operator message queue

Query: `level` (`Info`/`Warning`/`Error`), `dismissed` (`true`/`false`/`all`), `since`, `cursor`, `limit`.

```json
{
  "items": [
    {
      "id":          "msg-...",
      "level":       "Error",
      "createdAt":   "2026-05-21T10:05:00Z",
      "title":       "Transaction rolled back",
      "body":        "txn-9b3f... rolled back to r12345 due to SIM-19 ActivationFailed",
      "context":     { "transactionId": "txn-9b3f...", "failedAgent": "SIM-19" },
      "dismissed":   false
    }
  ]
}
```

**`DELETE /api/messages/{messageId}`** — Dismiss

Response: `204 No Content`.

### 12.13 Common Error Codes

Across all endpoints, the following errors are uniformly handled:

| Status | Meaning | Typical body |
|---|---|---|
| `400` | Bad request | Validation error; body identifies the field |
| `401` | Unauthenticated | (Only if auth is enabled; default config is unauthenticated on trusted segment) |
| `403` | Forbidden | (Same — only with auth) |
| `404` | Not found | Resource doesn't exist; body says what wasn't found |
| `409` | Conflict | State precondition not met; body explains current state and required state |
| `429` | Too many requests | Rate-limited (extremely rare; primarily for SignalR reconnect storms) |
| `500` | Internal server error | Bug; check master logs |
| `503` | Service unavailable | Master is starting up or shutting down; retry shortly |

---

## Chapter 13 — NAS Layout Reference

### 13.1 The Root Tree

```
{NasRoot}/
├── bundles/
│   ├── {bundleId}/
│   │   ├── _draft/                  in-progress publishes (each in own UUID-suffixed subdir)
│   │   ├── _trash/                  evicted versions, retained for trashRetentionHours
│   │   ├── versions/
│   │   │   ├── {version}/
│   │   │   │   ├── manifest.json
│   │   │   │   ├── bundle.zip       (or raw file for ChunkedHugeFile)
│   │   │   │   └── published.json   the publish gate
│   │   │   └── ...
│   │   └── latest.json              optional — pointer to latest version
│   └── ...
└── Recordings/
    ├── {sessionId}/
    │   ├── _session.json            session marker
    │   ├── {logicalNodeId}.zip      one per LN contribution
    │   └── ...
    ├── _staging/                    in-progress recording uploads
    │   └── {sessionId}/
    │       └── {logicalNodeId}/
    │           ├── chunks/
    │           │   ├── 0
    │           │   └── ...
    │           └── _assembled.zip
    └── _trash/                      deleted sessions
```

### 13.2 `bundles/{bundleId}/`

Each registered bundle has one directory under `bundles/`. The directory is created lazily by the first `syncpub publish`.

**`_draft/{version}-{uuid}/`** — A publish-in-progress. Created by `syncpub`, atomically renamed to `versions/{version}/` on success. The UUID component lets concurrent publishes coexist without filename collision.

**`versions/{version}/`** — A completed version. Three files:
- `manifest.json` — describes the version (see Phase 1 design §3 for full schema)
- `bundle.zip` — the packed content (for `--container zip`)
- Or a raw filename (for `--container none`) — the filename is recorded in the manifest
- `published.json` — the publish gate. Its presence makes the version visible to downstream readers.

**`_trash/{timestamp}-{version}/`** — A retired version. Moved here by `--force` overrides or by GC. Retained for `trashRetentionHours` then permanently deleted.

**`latest.json`** — Optional pointer to the most recent version. Written by `syncpub publish` (the master treats this as advisory; rescan is the authoritative path).

### 13.3 `Recordings/{sessionId}/`

Each session is one directory. Auto-created on first `POST /api/recordings` for that session.

**`_session.json`** — The session marker. Written by the master on finalize. Its presence makes the session visible to downstream readers. Contains:
```json
{
  "sessionId":          "sess-...",
  "finalizedAt":        "2026-05-21T15:30:00Z",
  "participatingNodes": [42, 43, 44],
  "status":             "Complete",
  "missingNodes":       []
}
```

**`{logicalNodeId}.zip`** — One per LN. Written by the master after the chunked upload completes. Atomically renamed from `_staging/...`.

### 13.4 The Three Staging Areas

The system uses three separate staging directories, each for a different in-progress operation:

- **`bundles/{bundleId}/_draft/`** — `syncpub` publishes in progress. Cleaned up by `syncpub clean-drafts`.
- **`Recordings/_staging/`** — recording uploads in progress. Cleaned up automatically on master startup if no corresponding intent exists.
- **`{agent.DataRoot}/staging/`** — agent-local transfer staging. Lives on each agent's local disk, not on NAS. Cleaned up by the agent.

### 13.5 Atomic Operation Rules

The system relies on POSIX-style atomic filesystem operations:

- **Atomic directory move**: `bundles/{bundleId}/_draft/{v}-{uuid}/` → `bundles/{bundleId}/versions/{v}/`. This is the publish-commit moment. NTFS supports this within the same volume.
- **Atomic file move**: `published.json.tmp` → `published.json`. The gate-open moment.
- **Atomic chunk write**: `_staging/.../chunks/{N}.tmp` → `_staging/.../chunks/{N}`. Per-chunk durability.
- **Atomic session finalize**: `_session.json.tmp` → `_session.json`.

All atomic renames require source and destination to be on the same volume.

**Reserved names** (refused as `bundleId`, `version`, or `sessionId`):
- `_draft`, `_trash`, `_staging`, `_publishing`
- `_session.json`, `published.json`, `manifest.json`
- `manifests`, `versions`, `latest.json`
- `recordings`, `bundles`

### 13.6 Volume and Path Length Constraints

- **Volume**: The entire NAS tree (`bundles/`, `Recordings/`, all staging areas, all trash) must be on the same NTFS volume. Atomic rename across volumes is impossible.
- **Permissions**: The master service account needs read+write+create+rename on the entire tree. Agents need read on `bundles/`.
- **Path length**: Windows historically capped at 260 chars; the system uses `\\?\`-prefixed paths internally to bypass that. Tools that inspect NAS contents (Explorer, third-party file managers) may struggle with `\\?\` paths. Keep `bundleId` and `version` short to leave headroom.
- **Case sensitivity**: The system treats names as case-sensitive (`ScenarioA-Config` ≠ `scenarioa-config`). Underlying NTFS is case-insensitive in lookup; the system refuses publishes whose names differ only in case from existing directories.

---

## Chapter 14 — State Machine Reference

### 14.1 Per-Bundle Agent States

Each (agent, bundle) pair has a current state:

| State | Meaning | Triggers entry | Triggers exit |
|---|---|---|---|
| `Unknown` | Agent has never been told about this bundle | Initial | Stage command |
| `Queued` | Stage command received, transfer not yet started | Stage command from master | Transfer initiated |
| `Transferring` | Downloading from master or relay | Transfer begins | Transfer success/failure |
| `Transferred` | Bytes received, awaiting verification | Transfer completes | Verification begins |
| `Verifying` | Hash check in progress | After Transferred | Verification success/failure |
| `Staged` | Verified, awaiting Activate command | Verification passes | Auto-transitions to `ReadyToActivate` (or stays if no activate yet) |
| `ReadyToActivate` | Ready, waiting for Activate command | After Staged | Activate command from master |
| `Activating` | Activation in progress (junction repoint, file move, etc.) | Activate command | Activation success/failure |
| `Active` | Bundle is live; application can read it | Activation succeeds | Newer version's Activate command |
| `AwaitingSafeWindow` | Cooperative bundle waiting for app's safe-window signal | Activate command + cooperative-hot-swap mode | SignalSafeWindow received OR Cancel |
| `TransferFailed` | Transfer exhausted retries | Transfer fails 3× | Operator retry |
| `VerificationFailed` | Hash check failed | Verification fails | Operator retry |
| `ActivationFailed` | Activation step failed | Activation fails | Operator retry |
| `NotApplicable` | Bundle doesn't apply to this agent (e.g., scope mismatch) | Site config evaluation | Re-evaluation |
| `Corrupt` | Active version's files are corrupted (detected post-activate) | Integrity check fail | Re-stage |

The transitions in normal operation:

```
Unknown
  → Queued (Stage cmd)
  → Transferring
  → Transferred
  → Verifying
  → Staged
  → ReadyToActivate
  → Activating (Activate cmd)         [OR → AwaitingSafeWindow if cooperative]
  → Active
```

Failure paths (with auto-retry where applicable):

```
Transferring → TransferFailed → Queued (retry up to 3×; backoff 1s, 5s, 30s)
Verifying    → VerificationFailed → Queued (retry once)
Activating   → ActivationFailed → terminal until operator retry
```

`TransferFailed`, `VerificationFailed`, `ActivationFailed` are terminal in the sense that the agent stops auto-retrying after the budget; the intent stays Executing until operator action.

### 14.2 Intent States

| State | Meaning |
|---|---|
| `Pending` | Created, not yet dispatched (e.g., agent offline) |
| `Executing` | At least one command dispatched; agent(s) are working |
| `Complete` | All targets reached desired state |
| `Failed` | One or more targets failed terminally (without auto-retry left) |
| `Cancelled` | Operator-cancelled before completion |

Sub-intents have the same vocabulary. An intent with multiple sub-intents transitions to `Complete` when all sub-intents are Complete, or `Failed` when at least one is in a terminal failure state and no others are still Executing.

### 14.3 TransactionState

| State | Meaning |
|---|---|
| `Pending` | Transaction created, not yet started |
| `Preparing` | Stage commands dispatched; some agents progressing toward ReadyToActivate |
| `ReadyToCommit` | All required agents at ReadyToActivate; transitioning to Committing |
| `Committing` | Activate commands dispatched; activation in progress |
| `Complete` | All required agents at Active for target version |
| `PrepareFailed` | Prepare-phase failure under RollbackAll policy (transient; auto-transitions to RollingBack) |
| `AwaitingOperator` | Prepare-phase failure under OperatorIntervention policy; operator must act |
| `CommitFailed` | Commit-phase failure; some agents activated, some didn't; operator must decide |
| `RollingBack` | Reverting committed agents to previous version |
| `RolledBack` | All agents back at previous version; transaction terminal |
| `Cancelled` | Operator cancellation before commit |

Transitions are documented in Chapter 6 §6.2. The wire format uses these string values verbatim.

### 14.4 AgentTxStage

Each agent's progress within a transaction:

| Stage | Corresponding BundleState |
|---|---|
| `Pending` | (Stage command not yet dispatched) |
| `Preparing` | `Queued` / `Transferring` / `Transferred` / `Verifying` / `Staged` |
| `Ready` | `ReadyToActivate` |
| `Activating` | `Activating` / `AwaitingSafeWindow` |
| `Active` | `Active` (with target version) |
| `Failed` | `TransferFailed` / `VerificationFailed` / `ActivationFailed` |
| `RolledBack` | (after Rollback command acked) |

### 14.5 SessionStatus (Recordings)

| Status | Meaning | _session.json present? |
|---|---|---|
| `Pending` | Session has declared uploads but isn't finalized | No |
| `Complete` | Finalized; every expected LN completed | Yes |
| `Partial` | Finalized with `?force=true`; some LNs missing | Yes, with `missingNodes[]` populated |

`Pending` is master-only; never written to `_session.json`.

---

## Chapter 15 — Configuration Reference

### 15.1 Master `appsettings.json`

Standard ASP.NET Core appsettings format. Keys this system reads:

```json
{
  "AgentId": "master",
  "Server": {
    "Url":        "http://0.0.0.0:8080",
    "ListenPort": 8080
  },
  "Paths": {
    "NasRoot":  "D:\\aeropak-nas",
    "DataRoot": "D:\\aeropak-master\\data",
    "LogsRoot": "D:\\aeropak-master\\logs"
  },
  "Snapshot": {
    "IntervalSeconds": 60,
    "Path":            null
  },
  "SiteConfig": {
    "Path": "D:\\aeropak-master\\site-config.json"
  },
  "Logging": {
    "LogLevel": {
      "Default":    "Information",
      "SyncMaster": "Debug"
    }
  },
  "Testing": {
    "Enabled": false
  }
}
```

| Key | Default | Notes |
|---|---|---|
| `AgentId` | `"master"` | Always `"master"` for the master process |
| `Server.Url` | `"http://0.0.0.0:8080"` | Kestrel binding. Use `127.0.0.1` for local-only |
| `Server.ListenPort` | 8080 | Must match the port in `Server.Url` |
| `Paths.NasRoot` | required | Root of NAS bundles/recordings tree. UNC or local path. |
| `Paths.DataRoot` | required | Master's working directory (snapshots, message queue) |
| `Paths.LogsRoot` | required | Where master writes log files |
| `Snapshot.IntervalSeconds` | 60 | How often to persist state. 5-10s for testing. |
| `Snapshot.Path` | `{DataRoot}/master-state.json` | Snapshot file location |
| `SiteConfig.Path` | `C:\ProgramData\SyncMaster\site-config.json` | Site config location |
| `Logging.LogLevel.*` | `Information` | Standard ASP.NET Core logging |
| `Testing.Enabled` | false | Enables `/api/test/*` endpoints (production: leave off) |

### 15.2 Agent `agent.json`

```json
{
  "AgentId": "SIM-01",
  "MasterUrl": "http://master.aeropak.local:8080",
  "Paths": {
    "DataRoot":    "D:\\aeropak-sim01\\data",
    "AppDataRoot": "D:\\aeropak-sim01\\app-data",
    "LogsRoot":    "D:\\aeropak-sim01\\logs"
  },
  "Relay": {
    "ListenPort":       8100,
    "CacheMaxSizeGB":   10,
    "WatermarkPercent": 90
  },
  "Recordings": {
    "MaxCacheGB":            50,
    "WatermarkPercent":      90,
    "MinRecordingAgeMinutes": 30,
    "TrashRetentionHours":    24
  },
  "Logging": {
    "LogLevel": {
      "Default":   "Information",
      "SyncAgent": "Debug"
    }
  },
  "Testing": {
    "Enabled":    false,
    "ListenPort": 0
  }
}
```

| Key | Required | Notes |
|---|---|---|
| `AgentId` | yes | Unique fleet-wide identifier |
| `MasterUrl` | yes | Where SignalR connects |
| `Paths.DataRoot` | yes | Agent's working directory |
| `Paths.AppDataRoot` | yes | Where junctions/files are placed for the application |
| `Paths.LogsRoot` | yes | Log file location |
| `Relay.*` | only for relays | When `isRelay: true` in site config |
| `Recordings.*` | no, defaults shown | Agent's recording cache GC config |
| `Testing.*` | no | Test-only endpoints |

### 15.3 Site Configuration

Full schema documented in Chapter 4 §4.2. Key sections:

```json
{
  "schemaVersion": 1,
  "topology": {
    "master":   { "agentId": "master", "dataPlaneUrl": "http://..." },
    "nas":      { "uncPath": "\\\\nas\\sync", "localPath": "D:/sync" },
    "segments": [{ "segmentId": "...", "relayAgentId": "...", "description": "..." }],
    "agents":   [{ "agentId": "...", "segmentId": "...", "capabilities": [], "isRelay": false,
                   "isMaster": false, "logicalNodeIds": [] }]
  },
  "bundles": {
    "ensured": [{ "bundleId": "...", "dataCategory": "...", "defaultScope": { /* ... */ },
                  "activationMode": "...", "retentionCount": 5, "staleAfter": "24h" }]
  },
  "categoryDefaults": {
    "RuntimeAsset":    { "chunkSize": "64MB", "verifyMode": "ChunkHash", "staleAfter": "24h" },
    "Config":          { "verifyMode": "FullHash", "staleAfter": "1h" },
    "Dataset":         { "verifyMode": "FullHash", "staleAfter": "12h" },
    "ChunkedHugeFile": { "chunkSize": "64MB", "verifyMode": "ChunkHash", "staleAfter": "24h" }
  },
  "operational": {
    "fleetSyncWindow":     "01:00-05:00",
    "fleetSyncEnabled":    true,
    "maxConcurrentPerSegment": 5,
    "stopAtWindowEnd":     false,
    "warmRelaysBeforeDispatch": true,
    "diskWatermarkPercent": 10,
    "sessionQueueDepth":    5,
    "agentRetention": {
      "bundles":    { "keepActiveAndPrevious": true, "keepLastN": 2 },
      "recordings": { "keepLastNSessions": 5 }
    },
    "gc": {
      "enabled": true,
      "schedule": {
        "scheduledTime": "06:00",
        "scope":         "All"
      },
      "retention": {
        "nodeLocal":   { "keepLastN": 2 },
        "masterCache": { "maxCacheGB": 200, "watermarkPercent": 90, "minCacheAgeMinutes": 5 },
        "nas":         { "keepLastN": 5, "extraForRequiredForSession": 1 }
      },
      "trashRetentionHours":         168,
      "stagingOrphanHours":          48,
      "deferOnFleetSync":            true,
      "deferOnActiveTransaction":    false
    }
  },
  "appSettings": {
    "_comment": "Opaque pass-through to consuming app via the agent",
    "renderQuality": "high"
  }
}
```

### 15.4 Defaults Summary Table

Most-frequently-tweaked defaults:

| Setting | Default | Where |
|---|---|---|
| Master Kestrel port | 8080 | master `appsettings.json` |
| Master snapshot interval | 60s | master `appsettings.json` |
| Agent recording cache | 50 GB | agent `agent.json` |
| Relay cache | 10 GB | agent `agent.json` (if relay) |
| Fleet sync window | none (must be configured) | site config |
| Per-segment concurrency | 5 | site config |
| GC daily run | 06:00 | site config |
| Retention `keepLastN` (NAS) | 5 | site config |
| Retention `keepLastN` (node-local) | 2 | site config |
| Trash retention | 7 days | site config |
| Chunk size (`ChunkedHugeFile`) | 64 MB | per-publish via `syncpub --chunk-size` |
| Bundle stale-after | 24h (RuntimeAsset/Dataset/Chunked), 1h (Config) | per-category in site config |

---

# PART III — OPERATIONS

This part is for operators and integrators dealing with production realities: diagnosing problems, recovering from failures, tuning for performance, configuring networking, and security considerations. Use it when something is going wrong, when you're sizing a deployment, or when you're hardening for production.

---

## Chapter 16 — Diagnostics and Observability

The system gives you four primary diagnostic surfaces:

1. **The operator message queue** — `GET /api/messages`. The master writes warnings and errors here when something needs attention.
2. **The diagnostic bundle** — `POST /api/test/diagnostic-bundle`. A single JSON document containing complete master-side state for a forensic snapshot.
3. **Per-agent state endpoints** — agent self-reports including bundle states, in-flight transfers, cache state.
4. **Log files** — structured JSON logs from every process (master, agents, relays, syncpub).

This chapter walks through each one with concrete usage patterns.

### 16.1 The Operator Message Queue

The master accumulates messages whenever a human-relevant condition occurs:

```bash
> curl 'http://master.aeropak.local:8080/api/messages?level=Error&dismissed=false&limit=20'

← 200 OK
{
  "items": [
    {
      "id":          "msg-7c4e...",
      "level":       "Error",
      "createdAt":   "2026-05-22T03:42:17Z",
      "title":       "Transaction rolled back",
      "body":        "txn-9b3f... rolled back to r12345 due to SIM-19 ActivationFailed: junction creation denied",
      "context":     {
        "transactionId":  "txn-9b3f...",
        "failedAgent":    "SIM-19",
        "bundleId":       "ScenarioA-Config",
        "targetVersion":  "r12350"
      },
      "dismissed":   false
    },
    {
      "id":          "msg-3a8e...",
      "level":       "Warning",
      "createdAt":   "2026-05-22T02:15:00Z",
      "title":       "Intent stale",
      "body":        "Intent deploy-batch-007 for TerrainTextures v42 on SIM-08 has been Executing for 26h (staleAfter: 24h)",
      "context":     {
        "intentId":  "deploy-batch-007",
        "agentId":   "SIM-08",
        "bundleId":  "TerrainTextures"
      },
      "dismissed":   false
    }
  ],
  "nextCursor": null
}
```

Levels:

- **`Info`**: routine notable events (e.g., "fleet sync window entered"). Usually too verbose for human attention; useful for audit.
- **`Warning`**: something is taking longer than expected, or a non-critical failure occurred. Inspect when convenient.
- **`Error`**: requires operator action. Transactions failed, agents persistently unreachable, NAS access failed.

After investigating and resolving, dismiss the message:

```bash
> curl -X DELETE http://master.aeropak.local:8080/api/messages/msg-7c4e...

← 204 No Content
```

Dismissed messages are still queryable via `?dismissed=true` or `?dismissed=all` — the dismiss is logical, not a delete. The intent is operator audit: who saw what, when.

**Production pattern**: wire the message queue into your incident-management system. Periodically poll `?level=Error&dismissed=false`; any non-empty result pages an operator. The system is designed so that no errors going unread = system is healthy.

### 16.2 The Diagnostic Bundle

For deeper investigation, the diagnostic bundle gives you everything the master knows in one document:

```bash
> curl -X POST http://master.aeropak.local:8080/api/test/diagnostic-bundle > diag.json
```

(Note: this endpoint is gated by `Testing.Enabled` in production master config. For real production, enable it on demand, capture, then disable again — or leave on if your security model accepts it. The endpoint is read-only.)

The bundle is a single JSON document, several MB to tens of MB depending on fleet size. Structure:

```json
{
  "generatedAt": "2026-05-22T10:00:00Z",
  "master": {
    "agentId":                "master",
    "startedAt":              "2026-05-21T22:00:00Z",
    "siteConfigVersion":      "2026-05-21T10:11:00Z",
    "snapshotLastWrittenAt":  "2026-05-22T09:59:30Z",
    "kestrelEndpoints":       ["http://0.0.0.0:8080"]
  },
  "fleet": {
    "agents": [
      { "agentId": "SIM-01", "presence": "Online", "connectedAt": "...", "lastSeenAt": "...",
        "segmentId": "lab-east", "capabilities": ["render", "physics"],
        "logicalNodeIds": [42, 43], "currentGroupId": null,
        "installedVersions": [
          { "bundleId": "TerrainTextures", "version": "v42", "state": "Active",
            "transitionedAt": "2026-05-21T22:30:00Z" },
          { "bundleId": "ScenarioA-Config", "version": "r12350", "state": "Active",
            "transitionedAt": "2026-05-22T06:35:12Z" }
        ],
        "pendingCommands": []
      }
    ]
  },
  "bundles":      [ /* registered bundles */ ],
  "intents":      [ /* all intents, all states; recent first */ ],
  "transactions": [ /* all transactions */ ],
  "messages":     [ /* operator message queue, undismissed only */ ],
  "sessions":     [ /* recording sessions */ ],
  "fleetSync":    { /* fleet sync state */ },
  "gc":           { /* gc status + recent history */ },
  "recordings": {
    "sessions":      [ /* sessions */ ],
    "uploadIntents": [ /* in-flight uploads with chunk progress */ ]
  },
  "snapshots": {
    "lastWrittenAt":  "2026-05-22T09:59:30Z",
    "lastWriteBytes": 234567,
    "writeCount":     14920
  }
}
```

Two patterns for using the diagnostic bundle:

**Capture at problem occurrence:**

```bash
# When you notice something wrong, capture immediately
> curl -X POST http://master.aeropak.local:8080/api/test/diagnostic-bundle \
       > diag-$(date -u +%Y%m%d-%H%M%S).json
```

The capture is a single moment-in-time view. Subsequent state changes don't affect what you captured.

**Capture before-and-after:**

```bash
> curl -X POST .../diagnostic-bundle > diag-before.json
# Take some action (operator-retry, force-commit, etc.)
> curl -X POST .../diagnostic-bundle > diag-after.json
> diff diag-before.json diag-after.json | less
```

Useful for verifying an operator intervention had the expected effect.

The bundle is mostly self-describing JSON. Common things to inspect:

- **`intents[]`** — find your stuck intent by ID; check `state`, `lastUpdatedAt`, the per-agent `childIntents[].bundleState` and `lastError`
- **`fleet.agents[].installedVersions[]`** — see what each agent thinks is active
- **`messages[]`** — recent operator messages even if dismissed elsewhere
- **`recordings.uploadIntents[]`** — chunk-by-chunk progress for in-flight recording uploads

### 16.3 Per-Agent State

For investigating an issue on a specific agent without grabbing the whole bundle:

```bash
> curl http://master.aeropak.local:8080/api/status/SIM-01

← 200 OK
{
  "agentId":            "SIM-01",
  "presence":           "Online",
  "lastSeenAt":         "2026-05-22T10:00:05Z",
  "connectedAt":        "2026-05-21T22:00:00Z",
  "segmentId":          "lab-east",
  "capabilities":       ["render", "physics"],
  "logicalNodeIds":     [42, 43],
  "currentGroupId":     null,
  "appliedConfigVersion": "2026-05-21T10:11:00Z",
  "installedVersions": [...],
  "bundleStates": [
    {
      "bundleId":       "TerrainTextures",
      "currentVersion": "v42",
      "targetVersion":  "v42",
      "state":          "Active",
      "progressPct":    100,
      "lastActivityAt": "2026-05-21T22:30:00Z"
    },
    {
      "bundleId":       "ScenarioB-Config",
      "currentVersion": "r9000",
      "targetVersion":  "r9001",
      "state":          "Transferring",
      "progressPct":    34,
      "lastActivityAt": "2026-05-22T10:00:02Z"
    }
  ],
  "pendingCommands": [
    { "commandId": "cmd-...", "action": "Stage", "bundleId": "ScenarioB-Config",
      "version": "r9001", "dispatchedAt": "2026-05-22T09:58:00Z" }
  ]
}
```

`bundleStates[]` is the master's view of what the agent has reported. If it diverges from what the agent thinks (rare but possible if SignalR is lossy), investigate.

For relays specifically, query the relay's cache state:

```bash
> curl http://master.aeropak.local:8080/api/cache/status?agentId=REL-EAST
```

This shows what's actually cached, when each entry was last accessed, and whether eviction is imminent.

### 16.4 Log Files

Every process emits structured JSON logs. Path conventions:

| Process | Log file location |
|---|---|
| Master | `{Paths.LogsRoot}/master-{yyyyMMdd-HHmmss}.log` |
| Agent | `{Paths.LogsRoot}/agent-{yyyyMMdd-HHmmss}.log` |
| Relay | Same as agent (relay is an agent with relay capability) |
| `syncpub` | `%TEMP%\syncpub\syncpub-{yyyyMMdd-HHmmss}-{run-id}.log` |

Each process emits `LOG_FILE={absolute-path}` as the first stdout line for tooling integration.

**Log line format:**

```
{"ts":"2026-05-22T10:00:02.123Z","level":"info","category":"SyncMaster.IntentDispatcher","event":"intent.dispatch","intentId":"deploy-tx-001","agentId":"SIM-01","commandId":"cmd-9c2b"}
{"ts":"2026-05-22T10:00:02.456Z","level":"debug","category":"SyncMaster.IntentDispatcher","event":"intent.dispatch.success","intentId":"deploy-tx-001","durationMs":333}
```

Levels: `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`. Default verbosity is `Information` at the root; specific categories (e.g. `SyncMaster.IntentDispatcher`) can be raised to `Debug` via config without flooding the global log.

**Useful greps when investigating:**

```bash
# Everything related to a specific intent
> jq -c 'select(.intentId == "deploy-tx-001")' master-20260522-100000.log

# Errors only
> jq -c 'select(.level == "error" or .level == "critical")' master-*.log

# Intent dispatcher activity
> jq -c 'select(.category | startswith("SyncMaster.IntentDispatcher"))' master-*.log
```

For Windows operators without `jq`, PowerShell:

```powershell
Get-Content master-20260522-100000.log |
    ForEach-Object { $_ | ConvertFrom-Json } |
    Where-Object { $_.intentId -eq "deploy-tx-001" }
```

### 16.5 Tracing a Single Intent End-to-End

When something goes wrong with one intent, you usually need to trace it across processes. The intent ID is the join key.

**On the master side:**

```bash
> grep '"intentId":"deploy-tx-001"' master-*.log | jq -c
```

You'll see:
- `intent.create` — initial creation, target resolved
- `intent.dispatch` — command sent to agent(s)
- `intent.ack` — agent acked receipt
- `intent.statusReport` — agent reported state transitions
- `intent.complete` or `intent.fail` — terminal state

**On the agent side:**

The intent's commands are correlated by `commandId` (visible in master logs). Then on the agent log:

```bash
> grep '"commandId":"cmd-9c2b"' SIM-01-agent-*.log | jq -c
```

You'll see:
- `command.receive` — command arrived via SignalR
- `command.start` — agent began executing
- `bundle.state.transition` — each state machine step (Queued, Transferring, etc.)
- `transfer.start` / `transfer.byteRange` / `transfer.complete` — for the data plane work
- `verify.start` / `verify.complete`
- `activate.start` / `activate.complete`
- `command.ack` — final acknowledgement back to master

The full trace lets you pinpoint where time was spent or where things went wrong.

### 16.6 Snapshots

The master persists its in-memory state periodically to `{Paths.DataRoot}/master-state.json`. This is the recovery file on restart. Sometimes you want to inspect it directly:

```bash
> jq '.intents | length' /aeropak-master/data/master-state.json
347

> jq '.bundles | map({bundleId, latestVersion, versionCount})' /aeropak-master/data/master-state.json
```

Important: don't edit the snapshot directly while the master is running. The master writes it atomically (write-then-rename); your edits would be overwritten on the next snapshot tick (default every 60s).

If you need to make an emergency change to recover from a corrupt state:

1. Stop the master
2. Back up the snapshot: `cp master-state.json master-state.json.bak`
3. Edit carefully (use a JSON-aware editor)
4. Start the master
5. Verify via `GET /api/status` that the loaded state is what you intended

This is a break-glass procedure — the system isn't designed for routine snapshot editing.

---

## Chapter 17 — Failure Recovery Cookbook

This chapter is a flat list of common failures and what to do about them. Each entry follows the same format: **Symptom → Diagnose → Fix → Prevent**.

### 17.1 Master Crash During a Transfer

**Symptom**

The master process exits unexpectedly. Agents start logging connection failures. Deploys in progress appear to "freeze" from the operator's perspective.

**Diagnose**

This isn't really a failure — it's an expected recovery scenario. Verify:

1. The master process exited cleanly or crashed: check the OS event log and the master's log file's last lines.
2. The snapshot file is intact: `jq . master-state.json > /dev/null` should succeed.
3. Agents detect the disconnect: their logs show SignalR reconnect attempts with backoff.

**Fix**

Restart the master:

```powershell
> dotnet SyncMaster.dll --content-root D:\aeropak-master
```

On restart, the master:

1. Loads `master-state.json` (the snapshot)
2. Begins listening on the configured port
3. Agents reconnect via SignalR auto-reconnect (typically within 30s)
4. As agents call `Register`, the master compares their reported state to the snapshot and replays any unacked commands

What survives:

- All intents (their state, child intents, target resolution)
- All transactions (state, agent stages, failure policies)
- All bundle registrations and version registrations
- Per-agent installed-version records (the master's view of what agents have)

What DOES NOT survive:

- In-memory caches that are rebuilt on demand (these are by design)
- Operator messages older than the last snapshot (snapshots include the message queue, so usually fine)

For in-flight transfers: the agent was downloading via HTTP from master or relay. When master/relay went down, the agent's GET failed; it transitioned to `TransferFailed` and started backoff retries. Once master comes back up, the next retry succeeds. **No manual operator action needed for transfer resume** — it's automatic.

**Prevent**

- Run the master as a Windows Service (or systemd unit) so it auto-restarts on crash.
- Set up monitoring on the master process (uptime, port listening).
- Keep snapshot interval reasonably short (60s is fine for most; 5-30s for high-churn environments).
- Ensure `Paths.DataRoot` is on a reliable disk (snapshot writes must succeed).

If snapshot is corrupt (rare, indicates a power-loss mid-write or disk issue): see §17.9.

### 17.2 Agent Unreachable

**Symptom**

`GET /api/status` shows one agent with `presence: "Unreachable"`. Deploys targeting that agent stall in `Executing`. Membership-related operations for that agent return errors.

**Diagnose**

```bash
> curl http://master.aeropak.local:8080/api/status/SIM-08

← 200 OK
{
  "agentId":   "SIM-08",
  "presence":  "Unreachable",
  "lastSeenAt": "2026-05-22T08:42:00Z",   // 1.5 hours ago
  ...
}
```

The master marks an agent `Unreachable` after the SignalR keepalive (`ClientTimeoutInterval: 30s` default) elapses without ping. Three possibilities:

1. **Agent process down** — check the agent host: is the SyncAgent service running?
2. **Network partition** — the agent process is up but can't reach the master. Try ping/curl from the agent host to the master URL.
3. **Master's SignalR endpoint unavailable** (but other agents are online, so unlikely if just one agent is unreachable)

On the agent host:

```powershell
> Get-Service SyncAgent
> Get-Content D:\aeropak-sim08\logs\agent-*.log -Tail 50
```

Recent agent log entries reveal which case:

- Clean shutdown — last line is `agent.shutdown.complete` → agent was stopped intentionally
- Crash — last lines are an unhandled exception → agent crashed
- Reconnect attempts — `signalr.reconnect.attempt` with backoff → network or master-side issue

**Fix**

Case 1: agent process down.

```powershell
> Start-Service SyncAgent
```

Within 30s, the agent registers and master marks it `Online`. Any pending intents targeting it are replayed.

Case 2: network partition. Restore connectivity (firewall, routing, DNS). Agent auto-reconnects.

Case 3: master-side issue. See §17.1 for master diagnostics.

**Prevent**

- Run agents as Windows Services with auto-restart.
- Network-monitor the agent → master and agent → relay paths.
- Set `keepalive` aggressively if early detection matters (default 30s is fine for most).
- Watch the operator message queue — the master writes a warning when an agent goes Unreachable past a configurable threshold.

### 17.3 Stuck Intent in `Executing`

**Symptom**

`GET /api/intents/{intentId}` returns:

```json
{
  "intentId": "deploy-7c4e...",
  "state":    "Executing",
  "createdAt": "2026-05-21T14:00:00Z",
  "lastUpdatedAt": "2026-05-21T14:00:42Z",
  "targetAgentId": "SIM-03",
  "bundleId": "TerrainTextures",
  "version":  "v42"
}
```

`lastUpdatedAt` is hours ago. Nothing's progressing.

**Diagnose**

Walk this flowchart top to bottom. Stop at the first match.

```
1. Is the target agent online?
   GET /api/status → look for SIM-03's presence
   
   If "Unreachable":
     → The agent is down. See §17.2.
     → Once agent reconnects, master will replay the command.
       Intent should leave Executing within seconds.

2. What state is the bundle in on the agent?
   GET /api/agents/SIM-03/bundles/TerrainTextures
   
   If "Transferring" with progressPct stalled:
     → Network or NAS-read problem. See step 3.
   If "TransferFailed":
     → Auto-retry exhausted. See §17.3a below.
   If "Verifying" or "Activating":
     → Could be slow IO. Wait 60s. If still no progress:
       → Check agent logs for exceptions.

3. Is the agent able to reach the master's content endpoint?
   On the agent host:
   curl http://master.aeropak.local:8080/content/bundles/TerrainTextures/v42/manifest.json
   
   If hangs or refused: routing/firewall issue.
   If 404: master doesn't have the version. Check NAS:
     ls \\nas\sync\bundles\TerrainTextures\versions\v42\
   
4. Is the master able to read the NAS?
   On master host:
   ls \\nas\sync\bundles\TerrainTextures\versions\v42\
   
   If permission denied: master service account lost NAS access.
   If hangs: NAS unreachable. See §17.8.
```

**Fix**

Depending on what diagnosis revealed:

| Diagnosis | Fix |
|---|---|
| Agent unreachable | Restart agent; intent resumes automatically |
| TransferFailed | `POST /api/intents/{intentId}/retry` |
| Master can't reach NAS | Restore NAS connectivity; pending intents resume on next master tick |
| Agent can't reach master's content endpoint | Fix networking; agent retries automatically every 30s |
| Stuck in `Activating` for cooperative bundle | App isn't signaling safe-window; see §17.5 |

**Prevent**

- Set up alerting on `GET /api/messages` — the master writes warnings here when an intent stays Executing past `staleAfter` (configurable, default 1 hour).
- Monitor agent `Unreachable` count via `GET /api/status` aggregated.
- Health-check the NAS share from the master host periodically (sync system doesn't do this for you).

### 17.3a Bundle State `TransferFailed`

After three auto-retries (1s, 5s, 30s backoff), the agent gives up and leaves the bundle in `TransferFailed`. The intent in the master sits at `Executing` because there's nothing more for the agent to report — it's waiting for operator intervention.

**Diagnose**

```bash
> curl http://master.aeropak.local:8080/api/agents/SIM-03/bundles/TerrainTextures
{
  "bundleId":         "TerrainTextures",
  "currentVersion":   "v41",
  "targetVersion":    "v42",
  "state":            "TransferFailed",
  "lastError":        "Connection refused: http://master.aeropak.local:8080/content/...",
  "retryCount":       3,
  "lastFailureAt":    "2026-05-21T14:00:42Z"
}
```

The `lastError` is usually enough to root-cause. Common patterns:

- "Connection refused" → master was restarting, or network blip
- "404 Not Found" → bundle was deleted from NAS while transfer in progress
- "Hash mismatch: expected sha256:..., got sha256:..." → silent corruption between NAS and agent (rare; investigate the NAS or the network)

**Fix**

If the cause is transient and resolved, retry the intent:

```bash
> curl -X POST http://master.aeropak.local:8080/api/intents/deploy-7c4e.../retry
← 200 OK
{
  "intentId":   "deploy-7c4e...",
  "state":      "Executing",
  "retryCount": 4
}
```

The agent receives a fresh `Stage` command, resets the bundle to `Queued`, and tries again.

If the cause is persistent (e.g., the bundle really isn't on the NAS), don't retry. Instead:

- Cancel the intent: `DELETE /api/intents/deploy-7c4e...`
- Fix the underlying issue (re-publish the missing version, repair the network, etc.)
- Issue a fresh deploy.

**Prevent**

- Set `staleAfter` on bundles to a value matching your operational expectations (default 24h is reasonable for most). A stale intent emits an operator message; act on it.
- Make sure your bundle publish gate (`syncpub` exit code 0) is the only signal your CI uses to trigger downstream deploys — that ensures the NAS state is consistent before the master is told to deploy.

### 17.4 Deleted a Published Version You Need

**Symptom**

You ran `DELETE /api/bundles/{bundleId}/versions/{v}`, or used `--force` on a `syncpub publish`, or for some other reason a version moved to `_trash/`. Now you need it back.

**Diagnose**

Trash retention is configurable (default 7 days). If you're within that window, the version is recoverable.

```powershell
> ls D:\aeropak-nas\bundles\TerrainTextures\_trash\
```

If you see `{timestamp}-{version}/` matching the version you want, recovery is possible. If trash retention has passed, the version is gone — you must re-publish (which requires having the source files).

**Fix (within retention window)**

```powershell
# Stop the master to prevent concurrent activity on this bundle
> Stop-Service SyncMaster

# Move out of trash
> Move-Item `
    'D:\aeropak-nas\bundles\TerrainTextures\_trash\20260520-141500-v40' `
    'D:\aeropak-nas\bundles\TerrainTextures\versions\v40'

# Restart master
> Start-Service SyncMaster

# Re-register the version
> curl -X POST http://master.aeropak.local:8080/api/bundles/TerrainTextures/versions `
       -d '{"version":"v40"}'
```

Verify via `syncpub verify TerrainTextures v40 --nas-root \\nas\sync --level 4` that the recovered bytes are intact.

**Fix (outside retention window)**

The version is permanently gone. Options:

1. Re-publish from the original source files
2. Find another deployment that still has this version active and copy from its `versions/` directory back to NAS (be careful — the directory needs the original manifest, the bundle.zip, and the published.json gate)

**Prevent**

- Configure `trashRetentionHours` generously (defaults to 7 days; consider longer for production)
- Audit `DELETE` calls via the operator message queue (every deletion writes a message)
- For critical bundles, set `requiredForSession: true` so they get +1 extra retention by GC

### 17.5 Transaction Stuck in `AwaitingOperator`

**Symptom**

`GET /api/transactions/{id}` returns:

```json
{
  "transactionId": "txn-9b3f...",
  "state":         "AwaitingOperator",
  "agentStates": [
    { "agentId": "SIM-12", "stage": "Ready",  "previousVersion": "r12345" },
    { "agentId": "SIM-15", "stage": "Ready",  "previousVersion": "r12345" },
    { "agentId": "SIM-19", "stage": "Failed", "error": "TransferFailed: NAS read timeout",
      "previousVersion": "r12345" }
  ]
}
```

The transaction is using `failurePolicy: "OperatorIntervention"`. One agent failed during prepare. The transaction is halted, waiting for a human decision.

**Diagnose**

Look at the failed agent's error. Common patterns:

- `"TransferFailed: ..."` — network or NAS issue. Often transient.
- `"VerificationFailed: hash mismatch ..."` — content corruption. Investigate the NAS state.
- `"ActivationFailed: ..."` — disk full, permissions, junction creation denied. Investigate the agent host.

Check the agent's recent log for context:

```powershell
> Get-Content D:\aeropak-sim19\logs\agent-*.log -Tail 50
```

**Fix — Decision Matrix**

| Failure cause | Recommended action |
|---|---|
| Transient (network blip, NAS timeout) | Retry the agent: `POST /api/intents/{subIntentId}/retry`. If retry succeeds, transaction proceeds to `ReadyToCommit` automatically. |
| Persistent (corrupt NAS bytes, broken agent) | Force commit without the failed agent: `POST /api/transactions/{id}/commit?force=true`. Healthy agents commit; failed agent stays at previous version. Note: skipping `SIM-19` may not be acceptable if the session requires its participation. |
| Wrong choice — abort the whole transaction | `DELETE /api/transactions/{id}`. No agents activate; all stay at previous version. |

**Prevent**

- Use `OperatorIntervention` policy when a coordinated rollback isn't desirable (cooperative-hot-swap activations).
- Use `RollbackAll` policy when the transaction's atomicity is more important than the work invested in preparation.
- Pre-stage critical bundles outside session time so transient failures don't cascade into session delays.

### 17.6 Recording Session Won't Finalize

**Symptom**

```bash
> curl -X POST 'http://master.aeropak.local:8080/api/sessions/sess-abc/finalize'

← 409 Conflict
{
  "missingNodes":   [44],
  "pendingIntents": [
    { "intentId": "rec-up-...", "logicalNodeId": 44, "bytesUploaded": 432156000, "totalBytes": 768432156 }
  ]
}
```

Some LN's upload isn't complete.

**Diagnose**

Check the upload intent:

```bash
> curl http://master.aeropak.local:8080/api/intents/rec-up-...
```

If `state: "Executing"` and `bytesUploaded` is growing → just wait; the upload is in progress.

If `state: "Executing"` but `bytesUploaded` hasn't changed for 10+ minutes → upload is stuck. Investigate the agent hosting LN 44.

If `state: "Failed"` → the agent gave up. Read the error.

**Fix**

Wait, retry, or force.

**Wait**: do nothing. Poll the upload intent until it completes, then finalize.

**Retry**: if the upload failed:

```bash
> curl -X POST http://master.aeropak.local:8080/api/intents/rec-up-.../retry
```

The agent resumes from the last chunk it confirmed. If the agent host has lost the source files (e.g., session was on a separate temp store that was wiped), the agent will fail again — proceed to "force."

**Force**: accept the loss:

```bash
> curl -X POST 'http://master.aeropak.local:8080/api/sessions/sess-abc/finalize?force=true'

← 200 OK
{
  "status":       "Partial",
  "finalizedAt":  "2026-05-22T16:00:00Z",
  "missingNodes": [44]
}
```

The session is now `Partial`. Replay of LN 42 and 43 works; replay of LN 44 will fail.

**Prevent**

- Ensure render-node disks have headroom for the duration of a session.
- Configure recording chunk size appropriately (default 64 MB; smaller chunks mean less to re-upload after a failure).
- Monitor upload progress during sessions; alert the operator before the session ends if any LN is significantly behind.

### 17.7 Disk Full on an Agent

**Symptom**

Agent logs show `IOException: There is not enough space on the disk.` Bundle deploys to that agent fail in `Transferring` or `Activating`. Agent may go `Unreachable` if it can't even write its log file.

**Diagnose**

```powershell
> Get-PSDrive D | Select-Object Used, Free
```

`Free` < 1 GB is the danger zone for an agent. Find where the space went:

```powershell
> Get-ChildItem D:\aeropak-sim03\data\versions -Recurse | Measure-Object -Property Length -Sum
> Get-ChildItem D:\aeropak-sim03\data\recordings -Recurse | Measure-Object -Property Length -Sum
```

If `versions/` is huge: too many old versions kept locally. GC should be evicting these.
If `recordings/` is huge: old extracted recordings. GC should be evicting these too.
If `staging/`: an interrupted transfer left orphan staged content.

**Fix — Immediate**

Trigger manual GC:

```bash
> curl -X POST http://master.aeropak.local:8080/api/gc/run -d '{"scope":"NodeLocal","agentIds":["SIM-03"]}'
```

Eventually evictable content gets cleaned. If GC isn't aggressive enough, lower the agent's `Recordings.MaxCacheGB` or the bundle retention `keepLastN`.

For staging orphans specifically: stop the agent, delete `staging/*`, restart. The agent will re-stage any in-flight transfers.

**Fix — Structural**

If the agent's volume is too small for the bundle catalog you're trying to deploy:

- Move `DataRoot` to a larger volume
- Reduce `Recordings.MaxCacheGB`
- Reduce `agentRetention.bundles.keepLastN`
- Add a separate `AppDataRoot` on a different volume so the application's working data doesn't share space with sync's cache

**Prevent**

- Monitor disk usage on every agent host (any monitoring tool will do)
- Run GC daily; review `bytesReclaimed` in `/api/gc/history` to verify it's keeping up
- Size agent disks generously: a rule of thumb is `2 × (largest_bundle_size × keepLastN) + (recordings_per_day × cache_days_kept) + 20 GB headroom`

### 17.8 NAS Unreachable

**Symptom**

Master logs show `IOException` or `UnauthorizedAccessException` when reading bundle manifests or serving content. New deploys fail. Existing intents stall.

**Diagnose**

From the master host:

```powershell
> Get-Item D:\aeropak-nas\bundles
> ls \\nas\sync\bundles
```

If the local path fails: disk or filesystem issue.
If the UNC path fails: network or SMB/credential issue.

```powershell
> Test-NetConnection nas -Port 445
> net use \\nas\sync
```

**Fix**

Restore connectivity. The system is **fail-safe** on NAS errors — the master doesn't crash; it logs errors and returns 5xx for affected requests. Agents see their content-plane GETs fail; they go to `TransferFailed` and backoff.

Once NAS is reachable again:

1. Master serves manifests and content normally
2. Agents retrying after backoff succeed
3. No manual intervention required for the system itself; only fix the NAS

**Prevent**

- Treat the NAS as a critical dependency: RAID, redundant network paths, monitoring
- For master-co-located deployments (`Paths.NasRoot` is a local path), the NAS is the master's local disk; protect with RAID
- Don't try to fail over the NAS during operations — the system isn't designed for online NAS migration. Plan downtime.

### 17.9 Corrupted Master Snapshot

**Symptom**

Master fails to start. Log shows:

```
[ERR SyncMaster] Failed to load snapshot from D:\aeropak-master\data\master-state.json
[ERR SyncMaster] JsonReaderException: Unexpected character encountered while parsing value: ...
```

**Diagnose**

Likely cause: power loss or storage failure during a snapshot write. The system writes atomically (write-to-`.tmp`, rename), so corruption of the visible file is rare — but possible on some filesystems or with some hardware failures.

Check the directory:

```powershell
> ls D:\aeropak-master\data\
```

You might see `master-state.json.tmp` alongside `master-state.json` — leftover from the interrupted write. Or you might see only `master-state.json` but with malformed content.

**Fix**

The recovery path is: rebuild from observable state.

Options, in order of preference:

1. **Restore from backup**: if you have backup snapshots (recommended; see Prevent below), restore the latest known-good one. Some intent state will be lost (anything between the backup and the crash), but agents reporting their current state on register will restore most of it.

2. **Manual edit**: if the corruption is minor (one bad field), edit the JSON, validate with `jq . master-state.json > /dev/null`, retry start.

3. **Start fresh**: rename the corrupt snapshot, start the master with no snapshot. On agent register, the master rebuilds its view from each agent's reported state. You lose intent history and operator messages but the fleet's *current* installed-version state is preserved.

```powershell
> Stop-Service SyncMaster
> Move-Item D:\aeropak-master\data\master-state.json D:\aeropak-master\data\master-state.json.corrupt
> Start-Service SyncMaster
# Master starts with empty in-memory state; logs:
# [INF SyncMaster] Snapshot file not found; starting with empty state
# Agents reconnect via SignalR; their Register calls re-populate fleet state.
```

After option 3, you'll need to re-create any pending intents that were lost. Operator awareness of "what was in flight" before the crash is required.

**Prevent**

- Back up `master-state.json` periodically — a simple cron/Scheduled-Task copying it to a separate volume every hour is plenty.
- Ensure `Paths.DataRoot` is on a battery-backed or otherwise crash-safe storage system.
- Watch the operator message queue for "snapshot write failed" warnings — they're rare but precede this kind of corruption.

---

## Chapter 18 — Performance and Capacity

### 18.1 Chunked Huge-File Tuning

`ChunkedHugeFile` bundles use parallel chunked transfer. The defaults are tuned for typical scenarios; the knobs that matter:

**`--chunk-size` (publish-time, per bundle)**

Default: 64 MB.

- Smaller chunks (16-32 MB) → more parallelism, smaller resume granularity, more HTTP overhead
- Larger chunks (128-256 MB) → less HTTP overhead, bigger units to re-fetch on failure

For most cases 64 MB is a good balance. Increase to 128 MB if your network is fast (10 Gbps+) and reliable; decrease to 32 MB if you see frequent connection drops mid-chunk.

**`Transfer.ParallelChunks` (agent config)**

Default: 4. How many chunks the agent fetches in parallel for one bundle.

- 2-4 is typical for 100 Mbps-1 Gbps links
- 8 for 10 Gbps
- 1 if you specifically don't want parallelism (e.g., to keep memory bounded)

Going higher than 8 rarely helps — TCP handles parallelism well at the connection level, and you're more likely to saturate the agent's disk write bandwidth than the network.

### 18.2 The Pull Cache and CAL Invariant

The master's pull cache and the relay caches enforce **CAL (Cache At Layer)**: each layer fetches from upstream once per (bundle, version) and serves multiple consumers from cache.

For 20 agents requesting the same bundle:

- Without CAL: 20 NAS reads, 20 master serves
- With CAL: 1 NAS read (master pull cache), 20 master serves; or with relays: 1 NAS read, 1 master read (per relay), N relay serves

The cache works automatically — there's no API to "warm it" except via `CacheWarm` intents (which the fleet sync system uses automatically before window-open). Operator-facing: nothing to tune day-to-day except cache size limits (`masterCache.maxCacheGB`, agent `Relay.CacheMaxSizeGB`).

### 18.3 Per-Segment Concurrency

Fleet sync's `maxConcurrentPerSegment` controls how many simultaneous transfers happen per segment during a sync window. Defaults to 5.

| Network speed | Recommended `maxConcurrentPerSegment` |
|---|---|
| 10 Mbps | 2 |
| 100 Mbps | 5 |
| 1 Gbps | 10 |
| 10 Gbps | 20+ |

Tuning higher than necessary doesn't break anything; the bottleneck shifts to NAS read or agent disk write. The system doesn't enforce a hard cap — you can set 100 if you really want.

For non-fleet-sync deploys (operator-initiated, group deploys), there's no concurrency limit by default. The master dispatches all child intents at once and lets the network/disks figure it out.

### 18.4 Bandwidth Shaping

The sync system itself doesn't shape bandwidth — it issues HTTP GETs at full TCP speed. To limit, use:

- **External QoS**: most operating systems and network appliances support per-process or per-port bandwidth caps. Apply at the OS/router level.
- **Per-segment concurrency**: as above; lower concurrency reduces aggregate bandwidth use.
- **Fleet sync window scheduling**: schedule heavy deploys for off-hours.

There's no `--bandwidth-cap` flag because the system's design prefers operator-level traffic policy over per-process self-throttling. Most data-center deployments have QoS rules anyway; adding sync-side rate limiting would just duplicate that mechanism.

### 18.5 Sizing Relay Caches

A relay's cache size should fit:

- The N most recently active versions of every bundle deployed to its segment
- Plus headroom for in-flight transfers (typically 1-2 bundles' worth)

For Aeropak's lab (16 render nodes, 7 active bundles, largest 8 GB):

```
keep_active_and_previous = 2 versions
total per bundle ≈ 2 × largest = 2 × 8 = 16 GB worst case
7 bundles × 16 GB = 112 GB ceiling
+ headroom: 30%
→ relay cache: 150 GB
```

The relay's `CacheMaxSizeGB` should be at or above this. Cache size *too small* causes thrashing (constant eviction + refetch); too large is benign (just unused disk).

### 18.6 Snapshot Performance

The master writes its state to disk every `Snapshot.IntervalSeconds` (default 60s). The write is:

- Atomic (write-to-tmp, rename)
- JSON-serialized (size scales with fleet × bundles × intents)
- Single-threaded (one writer at a time; one snapshot in flight)

For typical fleets (≤100 agents, ≤50 bundles, ≤1000 intents in history), the snapshot is < 1 MB and writes in < 100 ms. Even at 60s intervals this is invisible.

For very large fleets (1000s of agents), the snapshot can reach 100+ MB. Consider:

- Increasing `Snapshot.IntervalSeconds` to 300 (5 min) — reduces write frequency
- Compacting intent history more aggressively (set `staleAfter` lower so intents Complete or Fail and stop being "active")
- Moving `Paths.DataRoot` to fast SSD storage

If you see "snapshot write failed" warnings in the operator message queue, investigate disk health and free space.

---

## Chapter 19 — Networking and Firewall

This chapter covers network-level configuration: ports, bindings, firewall rules, SignalR transport, and the SMB/NAS access requirements.

### 19.1 Production Topology

A production deployment uses these ports by default:

| Service | Port | Bound to | Direction |
|---|---|---|---|
| Master Kestrel | 8080 | `0.0.0.0` | Inbound from agents and integrators |
| Relay Kestrel | 8100 (or per-relay) | `0.0.0.0` | Inbound from agents in the relay's segment |
| Agent SignalR (outbound) | — | (client side) | Outbound to master:8080 |
| Agent content GET (outbound) | — | (client side) | Outbound to relay:8100 or master:8080 |
| NAS SMB | 445 | NAS server | Inbound from master |

The master and relays *listen*; agents *connect outbound only*. This simplifies firewall rules — agents don't need any inbound ports open. Only master and relay hosts need firewall rules permitting inbound.

For Aeropak's actual topology:

```
Firewall rules summary:

On master host:
  inbound TCP 8080 from 10.0.0.0/16 (the agent network)

On REL-EAST host:
  inbound TCP 8100 from 10.0.1.0/24 (the east segment subnet)

On REL-WEST host:
  inbound TCP 8100 from 10.0.2.0/24 (the west segment subnet)

On agent hosts:
  no inbound rules needed

On NAS server:
  inbound TCP 445 from the master host's IP
```

### 19.2 Local Development: 127.0.0.1 and the Windows Firewall

When you run the system on your dev machine for testing (the tutorial in Chapter 3 etc.), the Windows Firewall may prompt you the first time the master starts listening:

> Windows Defender Firewall has blocked some features of this app
>
> Do you want to allow `dotnet.exe` to communicate on these networks?
> ☑ Private networks
> ☐ Public networks

This dialog appears only when a process binds to a non-loopback interface (`0.0.0.0`, `*`, machine IP, etc.). To avoid the dialog entirely on dev machines, bind to loopback only:

```json
{
  "Server": {
    "Url":        "http://127.0.0.1:8080",
    "ListenPort": 8080
  }
}
```

`http://127.0.0.1:8080` binds to the loopback interface only. The kernel doesn't trigger a firewall prompt for loopback-only listeners.

Alternatives that ALSO avoid the prompt:

- `http://localhost:8080` (same effect; resolves via local hosts file to 127.0.0.1)

Bindings that DO trigger the prompt:

- `http://0.0.0.0:8080` (any interface — production setting)
- `http://*:8080` (same)
- `http://+:8080` (same)
- `http://10.0.0.1:8080` (specific non-loopback IP)

If you've already accepted the prompt once, you don't see it again — Windows remembers the allow rule.

**This is a Windows Firewall prompt, not UAC.** UAC asks for admin elevation when starting a program; the Firewall prompt asks whether to allow network communication. Different dialogs, different causes.

To pre-create a firewall rule (for unattended testing, CI runners):

```powershell
# Run elevated, once per machine
> New-NetFirewallRule -DisplayName "SyncMaster test" `
    -Direction Inbound -Program "C:\Program Files\dotnet\dotnet.exe" `
    -Action Allow -Profile Any
```

Or for the specific port:

```powershell
> New-NetFirewallRule -DisplayName "SyncMaster port 8080" `
    -Direction Inbound -LocalPort 8080 -Protocol TCP -Action Allow -Profile Any
```

GitHub Actions Windows runners and similar CI environments typically don't trigger this dialog at all — their firewall profile is configured for headless CI.

### 19.3 SignalR Transport, Keepalives, Reconnect

Agents talk to the master via SignalR — a persistent connection over HTTP (with WebSocket upgrade where possible). Three knobs matter:

**`KeepAliveInterval`** (default 15s): how often the server pings idle connections.

**`ClientTimeoutInterval`** (default 30s): how long the server waits for a ping before marking the connection dead.

**Reconnect backoff** (default: 0, 2, 10, 30s then give up): the agent's reconnect schedule on disconnect.

The defaults are intentionally Microsoft's ASP.NET Core defaults — the system doesn't override unless you specifically configure otherwise. For most deployments these are fine. The 30s timeout means a hard-crashed agent takes up to 30s to show as `Unreachable` to the master, which is acceptable for most use cases.

The agent uses *indefinite* reconnect with capped backoff (max 60s between attempts). This is different from SignalR's default give-up behavior — the system wants agents to keep trying forever, since a master restart should self-heal.

**Transport fallback**: SignalR tries transports in order: WebSockets → Server-Sent Events → Long Polling. On networks that block WebSockets (some restrictive firewalls), it falls back automatically. WebSocket is preferred (lowest latency); the others work but with higher overhead.

Transport choice is visible in the agent log on connect:

```
[INF SyncAgent] SignalR connected via WebSockets
```

If you see `Long Polling` in production, that's a sign WebSockets are being blocked somewhere; investigate the firewall path.

### 19.4 SMB/NAS Access Requirements

The master needs:

- **Read** access on all files under `{NasRoot}/bundles/` and `{NasRoot}/Recordings/`
- **Write** access for creating `_staging/` and writing per-chunk recording files
- **Create directory** + **rename directory** (atomic move) for publish-side and recording-finalize operations
- **Delete** for GC moving to `_trash/`

These require typical "modify" or "full control" share-level permissions. For Active Directory environments, grant the master's service account these permissions explicitly.

`syncpub` needs the same set when its `--nas-root` is a UNC path.

Agents don't talk to the NAS directly — only the master does. This simplifies network rules (agents need master/relay access only, not SMB access).

**SMB protocol version**: SMB3 is preferred (better performance, encryption support). The system uses standard .NET file-IO which honors the OS-default protocol. Force a specific version via OS-level SMB settings if needed.

**Latency tolerance**: the system tolerates moderate SMB latency (low single-digit milliseconds typical, low double-digit acceptable). Latencies > 100ms cause noticeable slowdown on bundle serves; consider a closer NAS or co-locating the master.

### 19.5 Worked Example: Aeropak's Network Setup

For reference, here's how Aeropak actually deploys the system:

```
Network 10.0.0.0/16
├── Server rack (10.0.0.0/24)
│   ├── 10.0.0.5  master.aeropak.local        port 8080 inbound from 10.0/16
│   ├── 10.0.0.6  REL-EAST.aeropak.local      port 8100 inbound from 10.0.1/24
│   ├── 10.0.0.7  REL-WEST.aeropak.local      port 8100 inbound from 10.0.2/24
│   └── 10.0.0.10 nas.aeropak.local           port 445  inbound from 10.0.0.5
│
├── East rack (10.0.1.0/24)
│   ├── 10.0.1.x  SIM-01 ... SIM-08            no inbound rules
│   └── 10.0.1.20 INS-01 ... INS-02            no inbound rules
│
└── West rack (10.0.2.0/24)
    ├── 10.0.2.x  SIM-09 ... SIM-16            no inbound rules
    └── 10.0.2.20 INS-03 ... INS-04            no inbound rules

Firewall rules:
  master.aeropak.local:
    allow inbound TCP 8080 from 10.0.0.0/16
  REL-EAST.aeropak.local:
    allow inbound TCP 8100 from 10.0.1.0/24
  REL-WEST.aeropak.local:
    allow inbound TCP 8100 from 10.0.2.0/24
  nas.aeropak.local:
    allow inbound TCP 445 from 10.0.0.5
  All agents:
    allow outbound TCP 8080 (to master)
    allow outbound TCP 8100 (to relay in same segment)

DNS:
  master.aeropak.local → 10.0.0.5
  REL-EAST.aeropak.local → 10.0.0.6
  REL-WEST.aeropak.local → 10.0.0.7

Master appsettings.json:
  Server.Url:    http://0.0.0.0:8080
  Paths.NasRoot: \\nas.aeropak.local\sync

Site config topology.master.dataPlaneUrl: http://master.aeropak.local:8080
Site config segments[].relayAgentId: REL-EAST or REL-WEST per segment
```

This is a typical "trusted segment" deployment — no authentication on the HTTP endpoints; security comes from the network being isolated. See Chapter 20 for security considerations.

---

## Chapter 20 — Security Notes

The sync system is designed for a **trusted network segment**. This chapter documents the security assumptions and what's protected vs what isn't.

### 20.1 The "Trusted Segment" Assumption

The system assumes:

- Agents and master communicate over a network segment that's already trusted (corporate network with firewall isolation, dedicated VLAN, etc.)
- No external internet exposure of master, relays, or agents
- All bundles published to the NAS are authored by trusted users (your build pipeline, your operators)
- NAS access control prevents unauthorized writes

Under this assumption, the system **does not** by default:

- Authenticate API callers (anyone who can reach `http://master:8080` can deploy bundles)
- Authenticate SignalR connections (anyone who can reach the SignalR hub can register as an agent)
- Encrypt traffic (it's plain HTTP)
- Sign bundle manifests (anything in `bundles/{bundleId}/versions/{v}/` is trusted)

For deployments outside this trust model (multi-tenant, internet-exposed, etc.), you need additional infrastructure: a reverse proxy with mutual TLS, network ACLs, signed manifests, etc. The system doesn't ship with this; you'd build it on top.

### 20.2 What Is Authenticated

By default: nothing. The system runs unauthenticated on its trusted segment.

If you enable authentication (via standard ASP.NET Core auth middleware in your master deployment):

- Bearer tokens or similar can gate `/api/*` access
- Mutual TLS can authenticate agent connections to SignalR
- The `/content/*` data plane can also be gated, but adds overhead per chunk request

The system's design doesn't depend on the absence of auth — adding it doesn't break anything. It just isn't included by default.

### 20.3 NAS Access Control

The NAS is the most important asset:

- Master needs read+write
- `syncpub` needs read+write (for publishing)
- Operators may need read (for inspection via SMB)
- Agents need **no NAS access at all** — they get bundles via HTTP from master/relay

Lock down the SMB share accordingly:

- Master service account: full control
- Build pipeline service account: full control on `bundles/`, no access on `Recordings/` (the build doesn't write recordings)
- Operator accounts: read access (for `syncpub list`, `syncpub info`, etc.)
- Agent accounts: no NAS access required

Agents getting NAS access wouldn't break anything functionally, but it's an unnecessary trust expansion.

### 20.4 Audit Trail

The system logs:

- Every API call to the master (in master logs at Information level): caller IP, endpoint, response status
- Every operator action that changes state (deploy, cancel, force-commit, delete, fleet-sync-toggle, etc.) — written to the operator message queue with context
- Every GC eviction — visible in `GET /api/gc/history` with per-run detail
- Every transaction state transition

The system does NOT log:

- Bundle content (only metadata)
- Recording content (only chunk hashes and progress)
- Caller identity beyond IP (no user attribution without auth)

For compliance scenarios requiring user-level attribution, enable authentication (above) and ensure your auth middleware logs the authenticated principal alongside the request.

### 20.5 Bundle Content Integrity

The system uses SHA-256 hashes throughout:

- `manifest.json` lists per-file hashes
- `published.json` contains `manifestSha256` to detect tampered manifests
- Chunked uploads/downloads include per-chunk hashes
- Agents verify on transfer-complete

A malicious actor with write access to the NAS could replace bundle content + manifest + published.json consistently — the system would deploy the malicious bundle. The defense is NAS access control, not cryptographic signatures. If you need signed bundles (defense against compromised NAS), add a signing step in your publish pipeline and a verification step in the master/agent — neither is included by default.

---

## Appendices

### Appendix A — Glossary

**Activation mode** — How an agent makes a bundle live. `atomic-directory-swap` (junction repoint), `in-place` (file overwrite), `cooperative-hot-swap` (wait for app signal). Set at publish time via `syncpub --activation`.

**Agent** — A process running on each node that connects to the master via SignalR. Identified by `AgentId`. Hosts logical nodes, downloads bundles, activates them.

**AppDataRoot** — Where activated bundles surface to the application on an agent. Set in `agent.json`. Contains junctions (or files) that the application reads.

**Bundle** — A versioned unit of content that can be deployed to agents. Has a `bundleId` (stable identity) and multiple versions over time.

**CAL invariant (Cache At Layer)** — Each layer of the cascade serves multiple consumers from a single upstream fetch. Enforced by master's pull cache and per-segment relay caches.

**Capability** — A string tag on an agent (`render`, `physics`, etc.) declared in site config. Used by `target.type: "Capability"` deploys.

**Cascade** — The path bundles take from NAS down to agents: NAS → master → relay → agent. Each step caches.

**ChunkedHugeFile** — One of the four data categories. A single very large file, transferred in parallel chunks of (default) 64 MB.

**Container** — `zip` (compressed archive) or `none` (raw single file). Set at publish time.

**Cooperative-hot-swap** — Activation mode where the agent waits for an application-level signal (`SignalSafeWindow`) before activating, allowing the app to choose its switchover moment.

**Data plane** — The HTTP endpoints serving raw bytes (`/content/bundles/...`, `/content/recordings/...`). Separate from the control plane (`/api/*`).

**Declarative state** — The system's mental model: you state desired state ("agent X should have bundle Y active"), the master converges. Not commands.

**Deploy intent** — A request that the master should make some bundle/version active on some target set of agents. Has `intentId`, lifecycle Pending → Executing → Complete/Failed/Cancelled.

**Fleet sync window** — A scheduled time during which the master automatically pushes the latest version of Fleet-scoped bundles to every agent.

**Group** — A dynamic per-runtime grouping of agents, assigned via `POST /api/membership`. Used by `target.type: "Group"` deploys.

**Logical node** — A workload identity, distinct from physical agent identity. Multiple logical nodes can be hosted on one agent; identity moves when workload moves.

**Manifest** — `manifest.json` in a published version. Lists files, hashes, activation directive, total bytes.

**Master** — The single central process that tracks fleet state and dispatches commands.

**NAS** — Network-attached storage where bundles and recordings live. The shared filesystem accessed by master and `syncpub`.

**published.json** — The publish gate file. Its presence makes a version visible to downstream readers.

**Relay** — A special agent (with `isRelay: true`) that caches bundles for its segment, reducing master fan-out.

**Recording** — Per-session data uploaded from agents to NAS. Direction-reverse of bundles.

**RequiredForSession** — A flag on a bundle indicating it's session-critical. Affects retention (+1 extra version kept) and readiness checks.

**Segment** — A network-topology grouping in site config. Each agent belongs to one segment; relays are per-segment.

**Site config** — `site-config.json`. Declares fleet topology: segments, agents, capabilities, logical-node mappings.

**Snapshot** — `master-state.json`. The master's periodically-persisted state file; restored on restart.

**Stage** — The Phase-2 command that initiates a transfer. Triggers `Queued → Transferring → ... → ReadyToActivate`.

**Transaction** — A coordinated deploy across multiple agents. Atomic: all activate or none does. State machine: Pending → Preparing → ReadyToCommit → Committing → Complete (or failure branches).

**Trash** — The `_trash/` directory used for soft-deletion. Items retained for `trashRetentionHours` before permanent deletion.

### Appendix B — Migration Notes

This system uses a schema version (`schemaVersion: 1`) embedded in `manifest.json`, `site-config.json`, and `master-state.json`. The current version is 1.

For future schema changes (currently none):
- Increment `schemaVersion`
- Add a migration step to the master that detects v1 and rewrites to vN on first read
- `syncpub` writes new manifests at the latest schema version
- Backward read compatibility: the master reads both v1 and vN

There's no migration tooling needed yet because there's only one schema version.

### Appendix C — Example CI/CD Pipeline Integration

A complete example of integrating `syncpub` into a build pipeline (GitHub Actions):

```yaml
name: Build and Publish Bundles

on:
  push:
    branches: [main]

jobs:
  publish-textures:
    runs-on: windows-latest
    steps:
      - uses: actions/checkout@v4
      
      - name: Build texture pack
        run: |
          python tools/build_textures.py `
            --input art/textures `
            --output dist/textures
      
      - name: Publish to sync system
        env:
          SYNCPUB_NAS_ROOT:   '\\nas.aeropak.local\sync'
          SYNCPUB_MASTER_URL: 'http://master.aeropak.local:8080'
        run: |
          $version = "v$(git rev-list --count HEAD)"
          $sha = git rev-parse --short HEAD
          
          syncpub publish TerrainTextures $version `
            --source-dir dist/textures `
            --category RuntimeAsset `
            --activation atomic-directory-swap `
            --target-path Data\Textures `
            --auto-register `
            --tag build-pipeline=ci `
            --tag git-sha=$sha `
            --tag commit-msg="$(git log -1 --pretty=%s)" `
            --description "Texture pack $version (CI from main)"
        shell: pwsh
      
      - name: Verify on NAS
        run: |
          syncpub verify TerrainTextures "v$(git rev-list --count HEAD)" `
            --nas-root '\\nas.aeropak.local\sync' --level 4
        shell: pwsh
```

The pattern: use environment variables for NAS root and master URL (set per environment), let CI pipelines provide everything else.

### Appendix D — Index

(In a hosted version of this document, this would be auto-generated by the docs platform. For the markdown source, use your editor's text search.)

Key concept → primary chapter:

- Activation modes → §1.2, §11.1.5
- Bundle states → §14.1
- CLI flags → §11.1 (publish), §11.2 (verify), §11.3-§11.5 (others)
- Endpoints → §12 (full reference)
- Failure recovery → §17
- Firewall → §19.2 (dev), §19.5 (production)
- Fleet sync window → §8, §12.7
- Groups → §4.5, §12.4
- Recordings → §7, §12.8
- Site config → §15.3 (full schema)
- Transactions → §6, §12.6
- Worked example (Aeropak full day) → §10

---

*End of integration guide.*
