# Phase 11 Detailed Design
## Garbage Collection

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–10 Designs*
*Targets `Phase 11` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 11 Adds

Earlier phases established narrow GC capabilities — Phase 5 introduced LRU eviction for relay caches under disk pressure; Phase 8 added node-local LRU for extracted recordings. Phase 11 unifies and completes the GC story: explicit operator-driven cleanup across all three scopes (node-local, master cache, NAS), with dry-run preview and atomic run semantics.

Deliverables:

1. **Node-local bundle-version GC** — agents prune installed versions per retention policy (currently Active + previous + N most recent). Triggered by master command, not just disk watermark.
2. **Master cache GC enabled by default** — Phase 5's gated code (`Cache.GcEnabled`) becomes default-on for the master. Continuous LRU eviction runs alongside explicit GC.
3. **NAS GC** — new and substantial. Per-bundle retention (`retentionCount`); safety floors (latest pointer, any Active version, in-flight intents); trash with retention period.
4. **Dry-run preview API** — `POST /api/gc/preview` produces a comprehensive report without making changes.
5. **Run API** — `POST /api/gc/run` executes the same plan, tracked as a `Gc` intent.
6. **Scheduled trigger** — optional daily GC run via site config; defaults to manual-only.
7. **Manual eviction endpoint** — `POST /api/cache/evict` for forcing a specific master-cache entry out (operator recovery for corrupted cache, suggested in Phase 7).
8. **ChunkState row cleanup** — orphaned chunk-state rows for evicted versions get pruned.
9. **`_staging` orphan cleanup** — for both NAS recording uploads and master cache fills, stale staging directories without active intents are removed.

### 1.2 Explicitly Deferred / Not Planned

| Concern | Status |
|---|---|
| Recordings NAS deletion via GC | Out of scope — recordings are user data, operator-deletion only |
| Cross-volume archive (move evicted versions to long-term storage) | Not planned |
| Compression of old versions in place | Not planned |
| Time-based retention (keep anything newer than N days) | Use `retentionCount` for now; calendar retention can be added later |

### 1.3 Definition of Done

After Phase 11 an operator can:

- Call `POST /api/gc/preview` and see exactly what would be deleted across all agents, the master cache, and the NAS, with byte counts per scope
- Compare the preview against expectations, then `POST /api/gc/run` to execute the same plan
- Watch the run progress as a `Gc` intent, with per-scope and per-agent status visible in the operator UI
- Cancel a running GC intent and verify nothing partial breaks the system
- Configure a daily scheduled GC at 06:00 and observe it runs automatically
- See a master cache file persistently corrupted, call `POST /api/cache/evict`, and trigger a fresh fill from NAS

---

## 2. The Three GC Scopes

| Scope | Owner | Trigger options | What's protected | What gets evicted |
|---|---|---|---|---|
| **Agent-local** (bundle versions) | Each agent | Continuous LRU on watermark + master `RunGc` command | Active version, immediately previous, anything in non-terminal state ({Staged, ReadyToActivate, AwaitingSafeWindow, ActivationPending}) | Older unreferenced versions; keep up to `keepLastN` total |
| **Agent-local** (recordings) | Each agent | Continuous LRU on watermark + master `RunGc` command | Active uploads, in-progress downloads | Older extracted sessions; keep last N sessions |
| **Master cache** (bundles) | Master | Continuous LRU on watermark + explicit eviction | Currently-published versions of every bundle, versions in any in-flight transfer, recently-warmed entries (within `MinCacheAgeMinutes`) | LRU evictees when over watermark or per explicit eviction |
| **Relay cache** | Each relay | Continuous LRU on watermark (Phase 5) | Same as master cache | Same as master cache |
| **NAS bundles** | Master (only SMB client) | Master `RunGc` only | `latest.json` target, any version Active on any agent, versions referenced by Pending/Executing intents, last N published versions per bundle (`retentionCount`) | Older versions outside retention |
| **NAS recordings** | Operator only | None (no automatic GC) | Everything | Nothing — only `DELETE /api/sessions/{id}` evicts |
| **`_staging` orphans** (master cache, NAS recording uploads) | Master | Run-time sweep on master start + on each GC run | Staging belonging to active intents | Staging directories older than configured threshold with no corresponding intent |
| **`_trash` retention** (relay, master, NAS) | Each owner | Continuous time-based sweep | Trash newer than threshold | Trash older than `TrashRetentionHours` (default 168 hours = 7 days for NAS bundles; 24 hours for relay cache) |

### 2.1 Continuous vs. Explicit GC

Two GC modalities coexist:

- **Continuous** — disk-watermark or time-driven, runs in the background, evicts to keep the system healthy. No operator interaction. Already in place for relay cache and node-local recordings; Phase 11 enables it for master cache and adds it for node-local bundle versions.
- **Explicit** — operator runs `POST /api/gc/run`. Walks the full retention policy across all scopes. May evict more aggressively than continuous (e.g. enforce `keepLastN` even when there's no disk pressure).

The continuous modality keeps the system from filling disks. The explicit modality cleans up "for housekeeping" — removing old versions that haven't been touched in months.

### 2.2 Idempotency

GC is idempotent. Running it twice in a row evicts on the first run; the second run finds nothing left to evict (or only items newly aged into eligibility). This means `preview` followed by `run` is safe even if other operations happened in between — the second pass just re-evaluates from current state.

---

## 3. Agent-Local Bundle GC

### 3.1 Retention Rules

For each `bundleId`, the agent keeps:

1. The version with `BundleState.State == Active`.
2. The version that was `Active` immediately before — the rollback target. Determined from `ActivationHistory` (Phase 4 §6.1 retention rule).
3. Any version in `{Queued, Transferring, Transferred, Verifying, Staged, ReadyToActivate, AwaitingSafeWindow, ActivationPending, Activating}` — these are non-terminal states.
4. Up to `keepLastN - 2` additional unreferenced versions, ordered by `InstalledVersion.InstalledAt` descending.

`keepLastN` comes from the agent's slice (`operational.agentRetention.bundles.keepLastN`), defaulting to 2 (meaning rules 1+2 cover it; no extras kept).

Anything else is evictable. The agent computes the eviction set and removes:
- `versions/{bundleId}/{version}/` directory recursively
- `InstalledVersion` row for `(bundleId, version)`
- `ChunkState` rows for `(bundleId, version)`

### 3.2 Continuous Eviction

A periodic hosted service on the agent (every 30 minutes by default):

```
on tick OR after successful Stage/Activate:
  freePercent = computeDiskFreePercent(DataRoot)
  if freePercent >= diskWatermarkPercent: skip
  walk InstalledVersion ordered by InstalledAt ascending
  for each (bundleId, version):
    if version is protected by retention rules 1-3: skip
    delete versions/{bundleId}/{version}/, related rows
    recompute freePercent
    if freePercent >= diskWatermarkPercent: stop
```

This protects against disk exhaustion. It does **not** enforce `keepLastN` — that's the explicit run's job.

### 3.3 Explicit Eviction (Triggered by Master)

The agent receives `ReceiveCommand(RunGarbageCollection)`:

```csharp
public sealed record GarbageCollectionResult(
    int BundleVersionsEvicted,
    long BundleBytesReclaimed,
    int RecordingsEvicted,
    long RecordingBytesReclaimed,
    int ChunkStateRowsPruned,
    string? FailureDetail);
```

Agent:
1. Computes the bundle eviction set per all four retention rules.
2. Computes the recording eviction set per `keepLastNSessions`.
3. Evicts each (filesystem + SQLite).
4. Returns the result in `AckCommand(commandId, Complete, JSON.Serialize(result))`.

The master collects results from all agents into the GC run summary.

### 3.4 Preview on the Agent Side?

For the preview API, the master does **not** ask each agent to compute its preview. Instead, the master uses its own view of each agent's state (from Register reports) to compute what *would* be evicted:

- Master knows each agent's `InstalledVersion` list (delivered via Register's `currentVersions[]`).
- Master knows the slice's retention policy.
- Master computes the projected eviction set per agent without a round trip.

This means preview is fast: no per-agent SignalR commands, just a few computations. Trade-off: if an agent's local state has changed since the last Register report, the preview may be slightly stale. This is acceptable — preview is an estimate, not a contract.

---

## 4. Master Cache GC

### 4.1 Enabling It

Phase 5 introduced the code; Phase 11 sets `Cache.GcEnabled: true` by default for the master. The behaviour is identical to relay cache GC:

- Continuous LRU under `WatermarkPercent`
- Skip rules: `State != Cached`, `ActiveReads > 0`, age < `MinCacheAgeMinutes`
- Move evictees to `_trash/{timestamp}-{bundleId}-{version}/`
- Trash retention: `TrashRetentionHours` (default 24)

### 4.2 Explicit Eviction Endpoint

`POST /api/cache/evict`:

```
POST /api/cache/evict
{
  "bundleId": "TerrainTextures",
  "version":  "v42"
}

Response (200):
{
  "evicted":      true,
  "wasState":     "Cached",
  "bytesReclaimed": 1073741824,
  "trashPath":    "C:/...../cache/_trash/2026-05-18-014523-TerrainTextures-v42"
}
```

When called:
- If state is `Cached`: move to `_trash/`, mark `NotCached` in coordinator.
- If state is `Filling`: refuse with 409 ("wait for fill to complete or cancel its triggering intent").
- If state is `NotCached`: return 200 with `evicted: false`.

This is the recovery path mentioned in Phase 7 §11 for persistent chunk-hash failures: operator evicts the cache entry, the next agent request triggers a fresh fill from NAS.

### 4.3 In Explicit GC

When `POST /api/gc/run` executes the master cache step, it applies the full retention rule (not just watermark):

- Keep: every (bundleId, version) for which a `PublishedVersion` exists in the registry.
- Keep: every entry being actively served (`ActiveReads > 0`).
- Keep: every entry referenced by an in-flight Stage or CacheWarm intent.
- Evict: everything else.

This is more aggressive than the continuous watermark eviction — it'll clean up cache entries for unpublished versions that have been sitting around taking space (e.g. if a publish was aborted).

---

## 5. NAS GC

The most consequential of the three scopes — these deletions destroy data that no agent currently has and that won't be re-fetchable.

### 5.1 Retention Rules per Bundle

For each `bundleId`:

```
protected_versions = {
  latest_pointer_target,
  ∪ (any version Active on any agent, per FleetState),
  ∪ (any version referenced by a Pending or Executing intent),
  ∪ (top N versions ordered by publishedAt desc, where N = bundle.retentionCount)
}

evictable = (all_versions_on_nas) - protected_versions
```

`bundle.retentionCount` defaults to 3 (Phase 1 §2.7's bundle definition default). Operators can set higher for critical bundles.

### 5.2 Eviction Mechanics

For each evictable version:
- Move `bundles/{bundleId}/versions/{version}/` to `bundles/_trash/{timestamp}-{bundleId}-{version}/`
- The version's `published.json` is part of the directory; it moves with it
- `manifest.json` and zip/raw file also move
- After move, no readers can see the version

Trash retention: configurable, default 168 hours (7 days). Operator may manually recover within the window by moving directories back from `_trash/` to `versions/`.

### 5.3 Recordings on NAS — Not Affected

NAS GC does **not** touch `/NAS/Recordings/`. Recordings are operator-deletion only via `DELETE /api/sessions/{id}` (Phase 8). The `_trash/` cleanup for recordings is its own scheduled task.

### 5.4 `_staging` Cleanup (Recording Uploads)

Phase 8 §5.3 noted "delete contents of `/NAS/Recordings/_staging/{sid}/{ln}/` for any (sid, ln) where no corresponding UploadIntent in snapshot OR corresponding UploadIntent is in Complete state". Phase 11 adds this as part of the GC run plus a periodic sweep:

```
every 6 hours OR during GC run:
  for each directory in /NAS/Recordings/_staging/{sid}/{ln}/:
    matchingIntent = intentRepository.Find(kind: UploadRecording, sessionId: sid, logicalNodeId: ln)
    if matchingIntent is null OR matchingIntent.State in {Complete, Failed, Cancelled}:
      if directory mtime > stagingOrphanHours ago:
        delete directory recursively
```

`stagingOrphanHours` defaults to 48 (configurable). Active uploads are protected.

### 5.5 Master Cache `_fill/` Cleanup

Phase 5 §2.7 specified: on master startup, `_fill/` directories are cleared. Phase 11 extends this to run during GC too — any `_fill/` directory older than 48 hours with no active fill task is removed.

### 5.6 Concurrency With Other Operations

Two specific concerns:

**Concern 1**: An agent is currently transferring a version, and GC tries to evict it from NAS.

Protected by rule 3: any version referenced by a Pending or Executing intent is protected. The intent tracking captures this. As long as the intent exists, the NAS version is safe.

**Concern 2**: A new publish lands during GC's run.

The new publish creates a new `PublishedVersion` record before any version is moved to `_trash/`. GC's retention computation reads from a snapshot of the registry taken at GC start; the new publish's version is in the registry by the time GC examines that bundle.

To avoid race conditions, the master takes a single-bundle lock when computing and applying retention for that bundle. New publishes for that bundle wait briefly (locks are sub-second). The publish CLI sees a small additional latency under heavy GC activity; acceptable.

---

## 6. Dry-Run Preview

### 6.1 Endpoint

```
POST /api/gc/preview

Body (optional, all default to "all"):
{
  "scope":    "all" | "agents" | "masterCache" | "nas",
  "agentIds": ["SIM-03", ...]      // restrict agents scope
}

Response (200):
{
  "asOf":           "2026-05-18T03:00:00Z",
  "scope":          "all",
  "nas": {
    "bundlesToDelete": [
      { "bundleId": "TerrainTextures", "version": "v38", "bytes": 12345678,
        "reason": "older than retentionCount=3 and not Active on any agent" }
    ],
    "stagingOrphans": [
      { "path": "/NAS/Recordings/_staging/5b2f.../42/", "bytes": 268435456,
        "reason": "no active upload intent; age 50h" }
    ],
    "bytesReclaimable": 280781134
  },
  "masterCache": {
    "bundlesToEvict": [
      { "bundleId": "OldDataset", "version": "v3", "bytes": 5000000,
        "reason": "no longer published; not in any in-flight intent" }
    ],
    "bytesReclaimable": 5000000
  },
  "agents": [
    {
      "agentId": "SIM-03",
      "bundlesToEvict": [
        { "bundleId": "TerrainTextures", "version": "v40", "bytes": 9876543,
          "reason": "older than keepLastN=2; not Active or rollback target" }
      ],
      "recordingsToEvict": [
        { "sessionId": "5b2f...", "bytes": 12000000000,
          "reason": "older than keepLastNSessions=5" }
      ],
      "chunkStatePruneCount": 16,
      "bytesReclaimable": 12009876543
    }
  ],
  "totalBytesReclaimable": 12294657677
}
```

### 6.2 Implementation

Master computes preview from in-memory state:

1. NAS scope: walk `BundleRegistry`, for each bundle compute retention, walk NAS directory listing to find files.
2. Master cache scope: walk cache coordinator's entries.
3. Agents scope: walk `FleetState.AgentBundleStates`, apply retention per agent's slice.

The preview report is generated synchronously. For typical fleet sizes (200 agents × tens of bundles), it completes in under a second.

The result is **not persisted** — preview is a snapshot of current state, repeatable but ephemeral.

### 6.3 What the Preview Doesn't Show

- Continuous LRU evictions that may happen between preview and run (negligible at typical operation).
- Cache `_fill/` cleanups (small).
- Time-based `_trash/` retention sweeps (also continuous).

These are bookkeeping. Preview shows the operator-significant changes only.

---

## 7. Triggered Run

### 7.1 Endpoint

```
POST /api/gc/run

Body (same shape as preview, with optional previewId binding):
{
  "scope":     "all",
  "agentIds":  null,
  "previewId": "preview-7f3a..."        // optional, see §7.1.1
}

Response (202):
{
  "intentId":       "gc-2026-05-18-030000",
  "state":          "Executing",
  "previewMatched": true,
  "startedAt":      "2026-05-18T03:00:00Z"
}
```

The response is `202 Accepted`. The full operation may take minutes (NAS scan + deletes + per-agent commands). The operator polls `GET /api/intents/{intentId}` for progress and final summary.

### 7.1.1 Preview Binding (Optional)

Each preview response carries a `previewId` (a short-lived correlation token) and a hash of the plan. Operators who want strict "the plan I reviewed is exactly what gets executed" semantics pass that `previewId` in the run request body. The master then:

1. Looks up the cached preview by `previewId`
2. Computes the current plan from current state
3. Compares hashes
4. If equal: proceeds with the run (`previewMatched: true`)
5. If different: rejects with **409 Conflict** and a body explaining what changed, prompting the operator to re-preview

```
409 Conflict
{
  "error":     "PreviewStale",
  "previewId": "preview-7f3a...",
  "reason":    "Plan changed since preview generated; 2 new bundle versions published in the interim",
  "previewedAt":   "2026-05-18T02:55:00Z",
  "currentAsOf":   "2026-05-18T03:00:00Z"
}
```

Calls without `previewId` are accepted unconditionally and run against the freshly-computed plan — this is the scheduled-GC path, which has no operator preview step.

`previewId` is valid for 15 minutes after preview generation; older preview IDs return 410 Gone. The master keeps recent previews in memory (not snapshotted — they're transient).

### 7.2 Intent Body

A `Gc` intent's body carries the plan:

```json
{
  "intentId":  "gc-2026-05-18-030000",
  "kind":      "Gc",
  "state":     "Executing",
  "createdAt": "...",
  "scope":     "all",
  "plan": {
    "nas":         { "bundleVersionCount": 12, "stagingOrphanCount": 3, "bytesReclaimable": 280781134 },
    "masterCache": { "entryCount": 1, "bytesReclaimable": 5000000 },
    "agents":      { "agentCount": 200, "totalBytesReclaimable": 1200000000000 }
  },
  "progress": {
    "nas":              "Complete",
    "masterCache":      "Complete",
    "agentsTotal":      200,
    "agentsCompleted":  187,
    "agentsFailed":     1
  },
  "completedAt":   null
}
```

`progress` updates in real-time as phases complete.

### 7.3 Execution Order

```
1. Compute plan (same as preview)
2. Snapshot the plan into the intent body
3. NAS phase:
   - For each bundle: take lock, move evictable versions to _trash/, release lock
   - Clean staging orphans
   - Clean master cache _fill/ orphans (already on master, but counted in this phase)
   - Update intent.progress.nas = "Complete"
4. Master cache phase:
   - Walk coordinator, evict per plan
   - Update intent.progress.masterCache = "Complete"
5. Agents phase:
   - For each agent:
     - Send ReceiveCommand(RunGarbageCollection)
     - Wait for AckCommand with result
     - Aggregate into intent
   - Update progress as each agent completes
6. Mark intent.state = "Complete"
7. Final summary written to operator message queue
```

Phases run sequentially. NAS first (safest order — agents are unaffected; master cache may need to drop entries that were just evicted from NAS; agents are last so they see the cleaned state).

### 7.4 Cancellation

`DELETE /api/intents/{gcIntentId}`:

- During NAS or master cache phase: best-effort stop. Already-moved evictees stay in `_trash/`.
- During agents phase: the master stops sending new RunGarbageCollection commands. Already-dispatched ones complete on their respective agents.

No rollback. Evictees in `_trash/` can be manually recovered if needed.

### 7.5 Concurrent GC Runs

Only one GC intent in `Pending` or `Executing` state at a time. A second `POST /api/gc/run` while one is in flight returns **409 Conflict** with the existing `gcIntentId`.

### 7.6 Master Restart Mid-Run

If the master crashes during a GC run, the intent is in `Executing` state in the snapshot. On restart:

- NAS evictions in progress when the crash happened may have moved some directories to `_trash/` but not yet updated the intent. The system is still consistent (the NAS truth is the file system).
- Master cache: same — coordinator state in `_trash/` reflects what was evicted; the coordinator rebuilds from on-disk presence.
- Agents phase: per-agent commands that were in flight may have completed without master receiving the ack.

On restart, master examines the in-flight GC intent. Three options:

A. **Resume**: re-execute from where it left off (re-running already-completed phases is idempotent — they'll find less to do).
B. **Mark Failed**: stop, leave the intent in Failed state, operator inspects and retries if needed.
C. **Auto-cancel**: mark the intent Cancelled.

Default in Phase 11: **A (resume)**. The whole flow is idempotent; re-running phases is safe.

---

## 8. Scheduled Trigger

### 8.1 Site Config

```json
"operational": {
  ...,
  "gc": {
    "enabled":   true,

    "schedule": {
      "scheduledTime":  "06:00",        // "HH:MM" wall-clock, master TZ; empty/absent → no schedule
      "scope":          "All"           // "All" | "NodeLocal" | "MasterCache" | "Nas"
    },

    "retention": {
      "nodeLocal":   { "keepLastN": 2 },
      "masterCache": { "maxCacheGB": 200, "watermarkPercent": 90, "minCacheAgeMinutes": 5 },
      "nas":         { "keepLastN": 5, "extraForRequiredForSession": 1 }
    },

    "trashRetentionHours":         168,
    "stagingOrphanHours":          48,
    "deferOnFleetSync":            true,    // default true: skip scheduled runs while fleet sync window is active
    "deferOnActiveTransaction":    false    // default false: transactions are short, GC can run alongside
  }
}
```

`schedule.scheduledTime` is wall-clock time in the master's local TZ, format `"HH:MM"`. Empty or absent → no schedule (manual `POST /api/gc/run` only). One run per day at most.

`schedule.scope` is what the scheduled run targets. `"All"` (the typical setting) runs across NodeLocal, MasterCache, and NAS. Per-scope values let operators run narrower scheduled GC if they prefer different cadences (e.g., NodeLocal nightly, NAS weekly via cron/operator-driven).

`retention` is nested by scope so each scope's policy can be tuned independently. Defaults:
- `nodeLocal.keepLastN: 2` — keep two most recent bundle versions extracted on each agent.
- `masterCache.maxCacheGB: 200` / `watermarkPercent: 90` / `minCacheAgeMinutes: 5` — Phase 4's master pull-cache GC, now enabled by default.
- `nas.keepLastN: 5` / `extraForRequiredForSession: 1` — keep five published versions on NAS, plus one extra for `requiredForSession` bundles (insurance against accidental deletion of the version an active session depends on).

`deferOnFleetSync` and `deferOnActiveTransaction` are gating flags for scheduled GC only (manual `POST /api/gc/run` always proceeds — operators have explicitly asked for it):

- `deferOnFleetSync: true` (default): if the fleet sync window is currently active (`FleetSyncMode.Enabled == true`), the scheduled GC tick skips this minute and tries again next minute. Once the window ends, the next scheduled GC time is honored. This protects bandwidth-heavy fleet sync from competing with GC's per-agent commands.
- `deferOnActiveTransaction: false` (default): scheduled GC runs even if a `DeploymentTransaction` is in flight. Rationale: transactions are short, GC is throttled internally, and FIFO command ordering on per-agent SignalR means GC commands queue safely. Set to `true` if your environment has long-running transactions you want to protect from GC interference.

Both flags are observable in `GET /api/gc/status` via the `deferredFor` field — see §11.2.

### 8.2 Scheduler

A hosted service identical in shape to Phase 10's `FleetSyncScheduler`:

```
every 60 seconds:
  cfg = SiteConfig.Operational.Gc
  if not cfg.Enabled: skip
  if cfg.Schedule.ScheduledTime is empty: skip
  parse cfg.Schedule.ScheduledTime → TimeOnly
  now = master local time
  if not within 60 seconds of scheduledTime AND not already run today: skip

  // Gate checks (deferral flags)
  if cfg.DeferOnFleetSync AND fleetSyncMode.Enabled:
    record deferredFor = { reason: "FleetSyncActive", scheduledOffAt: ... }; skip
  if cfg.DeferOnActiveTransaction AND any DeploymentTransaction in Preparing/Committing:
    record deferredFor = { reason: "ActiveTransaction", transactionId: ... }; skip

  if a GC intent is currently Pending or Executing: skip (operator-driven takes precedence)

  trigger POST /api/gc/run internally
  mark "last run today" to prevent duplicate firing on the same minute
  clear deferredFor
```

Last-run-today is tracked in master state (single timestamp `gc.lastScheduledRun`). Persisted in snapshot.

When a deferral causes the scheduled run to skip, the `deferredFor` field on `/api/gc/status` reflects the current reason; it's cleared once a run actually proceeds or the deferral cause goes away. If a deferral persists past the scheduled time AND past the next minute's check, the day's run is considered lost — the scheduler doesn't backfill. The next scheduled run is tomorrow at the same time.

### 8.3 Interaction With Fleet Sync Window

By default (`deferOnFleetSync: true`), scheduled GC defers while a fleet sync window is active. Operators can opt out by setting `deferOnFleetSync: false`, in which case GC's per-agent commands queue alongside fleet sync's deploy commands. Per-agent SignalR is FIFO; commands execute in order. This is the same independence model the system supported before Phase 11's deferral flags existed.

Manual `POST /api/gc/run` always proceeds regardless of fleet sync state — the operator has explicitly asked for it.

In practice, operators usually configure GC outside the fleet sync window (e.g. fleet sync `01:00-05:00`, GC at `06:00`), which makes the deferral flag rarely fire in normal operation but provides protection against the awkward overlap case.

---

## 9. ChunkState Cleanup

Phase 7 introduced the `ChunkState` SQLite table on agents. Rows persist after transfers complete. Phase 11 prunes:

- When a bundle version is evicted from `versions/`, all `ChunkState` rows for that `(bundleId, version)` are deleted at the same time. Done within the same SQLite transaction as the InstalledVersion row deletion.

This keeps the table bounded. For a fleet operating for years, the table contains rows only for currently-installed versions.

No separate operator command — the cleanup is implicit in agent GC.

---

## 10. SignalR Hub

### 10.1 New Command Action

```csharp
public enum CommandAction
{
    Stage, Activate, Cancel, Verify, CacheWarm,
    UploadRecording, DownloadRecording, EvictSession,
    Rollback,
    RunGarbageCollection                  // new in Phase 11
}
```

Command payload:
```json
{
  "commandId":   "gc-agent-SIM-03-...",
  "action":      "RunGarbageCollection"
}
```

No additional parameters — the agent runs GC per its slice's retention policy. The result is reported via `AckCommand`:

```json
{
  "commandId": "gc-agent-SIM-03-...",
  "result":    "Complete",
  "errorDetail": null,
  "payload": {
    "bundleVersionsEvicted":  3,
    "bundleBytesReclaimed":   12345678,
    "recordingsEvicted":      2,
    "recordingBytesReclaimed": 12000000000,
    "chunkStateRowsPruned":   16,
    "failureDetail":          null
  }
}
```

`CommandAck` gains an optional `payload` field for command-specific result data:

```csharp
public sealed record CommandAck(
    string CommandId,
    AckResult Result,
    string? ErrorDetail,
    object? Payload);          // new in Phase 11
```

For non-GC commands, `Payload` is null.

---

## 11. REST Endpoints

### 11.1 Endpoints Added or Promoted in Phase 11

| Method | Path | Status | Purpose |
|---|---|---|---|
| POST | `/api/gc/preview` | New | Dry-run report |
| POST | `/api/gc/run` | New | Execute GC; returns intent |
| GET | `/api/gc/status` | New | Last/current GC intent summary |
| GET | `/api/gc/history` | New | List of recent GC runs |
| GET | `/api/gc/runs/{runId}` | New | Full detail of a specific past GC run |
| POST | `/api/cache/evict` | Promoted from Phase 7 | Force-evict a master cache entry |
| GET | `/api/cache/status` | Existing (Phase 4) | Now includes GC-related fields |

### 11.2 `GET /api/gc/status`

```json
{
  "currentRun": {
    "intentId":       "gc-2026-05-18-030000",
    "state":          "Executing",
    "startedAt":      "2026-05-18T03:00:00Z",
    "progress":       { "nas": "Complete", "masterCache": "Executing", ... }
  },
  "lastRun": {
    "intentId":       "gc-2026-05-17-030000",
    "state":          "Complete",
    "startedAt":      "2026-05-17T03:00:00Z",
    "completedAt":    "2026-05-17T03:12:00Z",
    "bytesReclaimed": 1234567890
  },
  "scheduledNext": "2026-05-19T06:00:00Z",
  "deferredFor":   null
}
```

`currentRun` is null when no GC is in flight. `lastRun` is the most recent completed run.

`deferredFor` reflects the current state of the scheduler's deferral gates (see §8.2). `null` when no deferral is active. When the scheduled time has come and a deferral applies, it takes one of these shapes:

```json
"deferredFor": {
  "reason":         "FleetSyncActive",
  "scheduledOffAt": "2026-05-18T05:00:00Z"
}
```

```json
"deferredFor": {
  "reason":          "ActiveTransaction",
  "transactionIds":  ["txn-..."]
}
```

When the deferral clears (window ends or transactions complete), the field returns to `null` on the next scheduler tick. Operators can poll this to understand why a scheduled run hasn't kicked off.

### 11.3 `GET /api/gc/history`

Returns recent GC runs (most-recent first), regardless of whether they were operator-triggered or scheduled.

```
GET /api/gc/history?since=2026-05-01&until=2026-05-18&limit=50&cursor=...
```

All query parameters are optional. Defaults: last 50 runs, newest first.

Response (`200 OK`):

```json
{
  "runs": [
    {
      "intentId":         "gc-2026-05-18-030000",
      "triggeredBy":      "Schedule",
      "state":            "Complete",
      "startedAt":        "2026-05-18T03:00:00Z",
      "completedAt":      "2026-05-18T03:12:00Z",
      "scope":            "All",
      "bytesReclaimed":   1234567890,
      "evictedBytes":     { "nodeLocal": 0, "masterCache": 12345, "nas": 1234555545 }
    },
    {
      "intentId":         "gc-2026-05-17-150000",
      "triggeredBy":      "Operator",
      "state":            "Complete",
      "startedAt":        "2026-05-17T15:00:00Z",
      "completedAt":      "2026-05-17T15:02:00Z",
      "scope":            "MasterCache",
      "bytesReclaimed":   67890123,
      "evictedBytes":     { "nodeLocal": 0, "masterCache": 67890123, "nas": 0 }
    }
  ],
  "nextCursor": null
}
```

`triggeredBy` is `"Schedule"` for automatic runs, `"Operator"` for manual runs via `POST /api/gc/run`.

History is computed from the persisted `GcRun` records in the master snapshot. Each completed GC run writes one record; records are retained indefinitely (small footprint; operator audit-trail value outweighs the cost). A future garbage-collection-of-the-garbage-collection-history is deferred.

Errors:
- `400` — malformed query parameters (e.g. `since` after `until`)

### 11.4 `GET /api/gc/runs/{runId}`

Returns the full per-run detail for one historical run, including per-scope eviction breakdown and per-agent disposition.

```
GET /api/gc/runs/gc-2026-05-18-030000
```

Response (`200 OK`):

```json
{
  "intentId":      "gc-2026-05-18-030000",
  "triggeredBy":   "Schedule",
  "state":         "Complete",
  "startedAt":     "2026-05-18T03:00:00Z",
  "completedAt":   "2026-05-18T03:12:00Z",
  "scope":         "All",
  "bytesReclaimed": 1234567890,
  "evictedBytes":   { "nodeLocal": 0, "masterCache": 12345, "nas": 1234555545 },
  "nas": {
    "evictedVersions": [
      { "bundleId": "TerrainTextures", "version": "v37", "sizeBytes": 524288000, "reason": "exceeded keepLastN" },
      ...
    ]
  },
  "masterCache": {
    "evictedEntries": [
      { "bundleId": "ScenarioA-Config", "version": "v12", "sizeBytes": 12345, "reason": "watermark + LRU" }
    ]
  },
  "perAgent": [
    {
      "agentId":         "SIM-03",
      "state":           "Complete",
      "evictedVersions": [ { "bundleId": "...", "version": "v36", "sizeBytes": 1234 } ],
      "skippedVersions": [ { "bundleId": "...", "version": "v37", "reason": "Active" } ]
    },
    ...
  ]
}
```

Errors:
- `404` — unknown `runId`

The `perAgent[]` reflects what each agent reported back via `RunGarbageCollection` command acks. Agents that were offline at the time of the run appear with `state: "Skipped", reason: "Offline"`.

---

## 12. Code Sketches

### 12.1 GC Plan Builder

```csharp
public interface IGcPlanBuilder
{
    Task<GcPlan> BuildAsync(GcScope scope, IReadOnlyList<string>? agentIds, CancellationToken ct);
}

public sealed record GcPlan(
    DateTimeOffset AsOf,
    GcScope Scope,
    NasGcPlan Nas,
    MasterCacheGcPlan MasterCache,
    IReadOnlyList<AgentGcPlan> Agents);

public sealed class GcPlanBuilder : IGcPlanBuilder
{
    private readonly IBundleRegistry _bundles;
    private readonly IFleetState _fleet;
    private readonly IIntentRepository _intents;
    private readonly ICacheCoordinator _masterCache;
    private readonly INasReader _nas;
    private readonly ISiteConfigStore _config;

    public async Task<GcPlan> BuildAsync(GcScope scope, IReadOnlyList<string>? agentIds, CancellationToken ct)
    {
        var asOf = DateTimeOffset.UtcNow;
        var nas = scope.Includes(GcScope.Nas) ? await BuildNasPlanAsync(ct) : NasGcPlan.Empty;
        var cache = scope.Includes(GcScope.MasterCache) ? BuildMasterCachePlan() : MasterCacheGcPlan.Empty;
        var agents = scope.Includes(GcScope.Agents) ? await BuildAgentPlansAsync(agentIds, ct) : Array.Empty<AgentGcPlan>();
        return new GcPlan(asOf, scope, nas, cache, agents);
    }

    private async Task<NasGcPlan> BuildNasPlanAsync(CancellationToken ct)
    {
        var evictable = new List<NasVersionEvict>();
        var bytesReclaimable = 0L;

        foreach (var bundle in await _bundles.ListAsync(ct))
        {
            // Compute protected set
            var protectedVersions = new HashSet<string>(StringComparer.Ordinal);

            var latest = await _bundles.GetLatestVersionAsync(bundle.BundleId, ct);
            if (latest is not null) protectedVersions.Add(latest.Version);

            foreach (var agent in _fleet.GetAllAgents())
                if (agent.GetActiveVersion(bundle.BundleId) is { } v)
                    protectedVersions.Add(v);

            foreach (var intent in await _intents.GetInFlightForBundleAsync(bundle.BundleId, ct))
                protectedVersions.Add(intent.Version);

            var recent = (await _bundles.GetPublishedVersionsAsync(bundle.BundleId, ct))
                .OrderByDescending(v => v.PublishedAt)
                .Take(bundle.RetentionCount)
                .Select(v => v.Version);
            protectedVersions.UnionWith(recent);

            // Scan NAS for actual on-disk versions; subtract protected
            var onDisk = _nas.ListVersionsOnDisk(bundle.BundleId);
            foreach (var version in onDisk)
            {
                if (protectedVersions.Contains(version)) continue;
                var size = _nas.ComputeVersionSize(bundle.BundleId, version);
                evictable.Add(new NasVersionEvict(bundle.BundleId, version, size,
                    "older than retentionCount and not Active or pending"));
                bytesReclaimable += size;
            }
        }

        var stagingOrphans = await ComputeStagingOrphansAsync(ct);
        bytesReclaimable += stagingOrphans.Sum(o => o.Bytes);

        return new NasGcPlan(evictable, stagingOrphans, bytesReclaimable);
    }

    private MasterCacheGcPlan BuildMasterCachePlan()
    {
        var protectedKeys = new HashSet<(string, string)>();

        // Currently published
        foreach (var bundleId in _bundles.GetBundleIdsSync())
        foreach (var v in _bundles.GetPublishedVersionsSync(bundleId))
            protectedKeys.Add((bundleId, v.Version));

        // In-flight intents
        foreach (var intent in _intents.GetInFlightSync())
            if (intent.BundleId is not null && intent.Version is not null)
                protectedKeys.Add((intent.BundleId, intent.Version));

        var evictable = new List<MasterCacheEvict>();
        foreach (var entry in _masterCache.ListEntries())
        {
            if (entry.State != CacheFillState.Cached) continue;
            if (entry.ActiveReads > 0) continue;
            if (protectedKeys.Contains((entry.BundleId, entry.Version))) continue;
            evictable.Add(new MasterCacheEvict(entry.BundleId, entry.Version, entry.TotalBytes,
                "not published and not in-flight"));
        }
        return new MasterCacheGcPlan(evictable, evictable.Sum(e => e.Bytes));
    }

    private async Task<IReadOnlyList<AgentGcPlan>> BuildAgentPlansAsync(IReadOnlyList<string>? agentIds, CancellationToken ct)
    {
        var targets = agentIds ?? _fleet.GetAllAgents().Select(a => a.AgentId).ToList();
        var plans = new List<AgentGcPlan>();

        foreach (var agentId in targets)
        {
            var agent = _fleet.GetAgent(agentId);
            if (agent is null) continue;
            var slice = _config.ComputeSlice(agentId);

            var bundleEvictions = ComputeAgentBundleEvictions(agent, slice);
            var recordingEvictions = ComputeAgentRecordingEvictions(agent, slice);
            var chunkStateRows = CountChunkStateRowsForEvicted(agent, bundleEvictions);

            plans.Add(new AgentGcPlan(agentId, bundleEvictions, recordingEvictions, chunkStateRows));
        }
        return plans;
    }

    // ComputeAgentBundleEvictions, ComputeAgentRecordingEvictions, etc. omitted
}
```

### 12.2 GC Runner

```csharp
public interface IGcRunner
{
    Task<string> RunAsync(GcPlan plan, CancellationToken ct);    // returns intentId
}

public sealed class GcRunner : IGcRunner
{
    private readonly IIntentRepository _intents;
    private readonly INasGcExecutor _nasExec;
    private readonly IMasterCacheGcExecutor _cacheExec;
    private readonly IIntentDispatcher _dispatcher;
    private readonly IOperatorMessageQueue _messages;
    private readonly ILogger<GcRunner> _log;

    public async Task<string> RunAsync(GcPlan plan, CancellationToken ct)
    {
        // Concurrency guard
        var inFlight = await _intents.GetInFlightGcAsync(ct);
        if (inFlight is not null)
            throw new ConflictException($"GC already in flight: {inFlight.IntentId}");

        var intent = await _intents.CreateGcIntentAsync(plan, ct);
        _ = Task.Run(() => ExecuteAsync(intent.IntentId, plan, CancellationToken.None));
        return intent.IntentId;
    }

    private async Task ExecuteAsync(string intentId, GcPlan plan, CancellationToken ct)
    {
        try
        {
            // NAS phase
            if (plan.Scope.Includes(GcScope.Nas))
            {
                await _nasExec.ExecuteAsync(plan.Nas, ct);
                await _intents.UpdateGcProgressAsync(intentId, "nas", "Complete", ct);
            }

            // Master cache phase
            if (plan.Scope.Includes(GcScope.MasterCache))
            {
                await _cacheExec.ExecuteAsync(plan.MasterCache, ct);
                await _intents.UpdateGcProgressAsync(intentId, "masterCache", "Complete", ct);
            }

            // Agents phase
            if (plan.Scope.Includes(GcScope.Agents))
            {
                var totalAgents = plan.Agents.Count;
                var completed = 0;
                var failed = 0;

                foreach (var agentPlan in plan.Agents)
                {
                    var cmdResult = await SendAgentGcCommandAsync(agentPlan.AgentId, ct);
                    if (cmdResult.Success) completed++; else failed++;
                    await _intents.UpdateGcAgentProgressAsync(intentId, completed, failed, totalAgents, ct);
                }
            }

            await _intents.MarkCompleteAsync(intentId, ct);
            _messages.Enqueue(OperatorMessage.Info("GC complete",
                $"GC intent {intentId} reclaimed approximately {plan.TotalBytesReclaimable / (1L<<30):N0} GB"));
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "GC intent {Id} failed", intentId);
            await _intents.MarkFailedAsync(intentId, ex.Message, ct);
            _messages.Enqueue(OperatorMessage.Error("GC failed",
                $"GC intent {intentId} failed: {ex.Message}"));
        }
    }

    private async Task<(bool Success, GarbageCollectionResult? Result)> SendAgentGcCommandAsync(string agentId, CancellationToken ct)
    {
        var intent = await _intents.CreateAsync(IntentRequest.RunGc(agentId), ct);
        await _dispatcher.DispatchAsync(intent, ct);
        return await _intents.WaitForCompletionAsync(intent.IntentId, TimeSpan.FromMinutes(30), ct);
    }
}
```

### 12.3 NAS GC Executor

```csharp
public sealed class NasGcExecutor : INasGcExecutor
{
    private readonly INasWriter _nas;
    private readonly IBundleRegistry _bundles;
    private readonly ILogger<NasGcExecutor> _log;

    public async Task ExecuteAsync(NasGcPlan plan, CancellationToken ct)
    {
        var grouped = plan.VersionEvictions.GroupBy(e => e.BundleId);

        foreach (var bundleGroup in grouped)
        {
            using var _ = await _bundles.AcquireBundleLockAsync(bundleGroup.Key, ct);

            foreach (var eviction in bundleGroup)
            {
                var versionDir = _nas.VersionDir(eviction.BundleId, eviction.Version);
                var trashDir = _nas.TrashDir(eviction.BundleId, eviction.Version, DateTimeOffset.UtcNow);

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(trashDir)!);
                    Directory.Move(versionDir, trashDir);
                    _log.LogInformation("Evicted {Bundle}/{Version} → {Trash} ({Bytes} bytes)",
                        eviction.BundleId, eviction.Version, trashDir, eviction.Bytes);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to evict {Bundle}/{Version}", eviction.BundleId, eviction.Version);
                }
            }
        }

        foreach (var orphan in plan.StagingOrphans)
        {
            try { Directory.Delete(orphan.Path, recursive: true); }
            catch (Exception ex) { _log.LogWarning(ex, "Failed to delete staging orphan {Path}", orphan.Path); }
        }
    }
}
```

### 12.4 Agent GC Handler

```csharp
private async Task HandleRunGarbageCollectionAsync(Command cmd, CancellationToken ct)
{
    try
    {
        var slice = _slice.Current;
        var retention = slice.Operational?.AgentRetention ?? AgentRetention.Default;

        var bundleEvictions = await ComputeBundleEvictionsAsync(retention, ct);
        var recordingEvictions = await ComputeRecordingEvictionsAsync(retention, ct);

        long bytesReclaimed = 0;
        var chunkRowsPruned = 0;

        // Bundle evictions
        foreach (var (bundleId, version) in bundleEvictions)
        {
            var size = ComputeVersionDirSize(bundleId, version);
            Directory.Delete(_paths.VersionDir(bundleId, version), recursive: true);
            await _db.DeleteInstalledVersionAsync(bundleId, version, ct);
            var pruned = await _db.DeleteChunkStateRowsAsync(bundleId, version, ct);
            chunkRowsPruned += pruned;
            bytesReclaimed += size;
        }

        // Recording evictions (Phase 8 logic; now also explicit-driven)
        foreach (var (sessionId, logicalNodeId) in recordingEvictions)
        {
            var size = ComputeRecordingSize(sessionId, logicalNodeId);
            Directory.Delete(_paths.RecordingDir(sessionId, logicalNodeId), recursive: true);
            await _db.DeleteExtractedRecordingAsync(sessionId, logicalNodeId, ct);
            bytesReclaimed += size;
        }

        var result = new GarbageCollectionResult(
            BundleVersionsEvicted: bundleEvictions.Count,
            BundleBytesReclaimed: bytesReclaimed,
            RecordingsEvicted: recordingEvictions.Count,
            RecordingBytesReclaimed: 0,    // tracked separately if desired
            ChunkStateRowsPruned: chunkRowsPruned,
            FailureDetail: null);

        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null, result));
        await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
    }
    catch (Exception ex)
    {
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, ex.Message, null));
    }
}
```

---

## 13. Acceptance Tests

### 13.1 Preview

| Test | Pass condition |
|---|---|
| Empty fleet, no bundles | Preview returns empty plan, totalBytesReclaimable=0 |
| Fleet with old versions on agents, none Active | Versions older than keepLastN reported as evictable per agent |
| NAS has old versions, not Active anywhere | Versions outside retentionCount reported as evictable |
| Master cache has entries for unpublished versions | Entries reported as evictable |
| Scope=agents | Only agent plans populated; nas and masterCache empty |
| Scope=nas | Only nas plan; agents and masterCache empty |
| Specific agentIds | Only those agents in the plan |

### 13.2 Run

| Test | Pass condition |
|---|---|
| Run after preview | Same bytes reclaimed (modulo small concurrent activity) |
| Two concurrent /api/gc/run calls | Second returns 409 |
| Run includes all scopes | NAS phase completes, then master cache, then agents in order |
| Agent fails to run GC | Other agents complete; intent marked partially-failed with the failed agent listed |
| Cancel mid-run | NAS / cache already done stay done; remaining agents not commanded |
| Master restart during run | Resume from where left off; idempotent re-execution |

### 13.3 NAS GC

| Test | Pass condition |
|---|---|
| Bundle with retentionCount=3 and 6 versions | 3 oldest moved to _trash/ (assuming none Active or pending) |
| Bundle's `latest.json` target | Never evicted, even if older than retentionCount |
| Version Active on any agent | Never evicted |
| Concurrent publish during GC | New publish lands; GC's snapshot doesn't see it; race-safe |
| Staging orphan older than 48h | Deleted |
| `_trash/` retention | Items older than 168h removed in periodic sweep |

### 13.4 Master Cache

| Test | Pass condition |
|---|---|
| Cache entry with ActiveReads > 0 | Not evicted (busy) |
| Cache entry recently warmed (under MinCacheAgeMinutes) | Not evicted |
| `POST /api/cache/evict` for Cached entry | Evicted; trash path returned |
| `POST /api/cache/evict` for Filling entry | 409 |
| `POST /api/cache/evict` for non-existent entry | 200 with evicted=false |

### 13.5 Agent GC

| Test | Pass condition |
|---|---|
| Agent has 4 versions, keepLastN=2 | Active + previous kept; rest evicted |
| Active version | Never evicted |
| Rollback target (previous Active) | Never evicted |
| Version in Staged state | Never evicted |
| ChunkState rows for evicted version | Pruned |
| Continuous LRU under watermark | Triggers eviction without explicit command |

### 13.6 Scheduling

| Test | Pass condition |
|---|---|
| Scheduled at 06:00 | Runs at 06:00 |
| Master starts at 07:00 | Already-ran today flag set; doesn't re-run |
| Scheduled run while operator GC in progress | Skipped (operator takes precedence) |
| Empty scheduledTime | Never auto-runs |

---

## 14. Implementation Sequence

1. **DTOs**: `GcPlan`, `NasGcPlan`, `MasterCacheGcPlan`, `AgentGcPlan`, `GcScope`. Round-trip serialization tests.
2. **`IGcPlanBuilder`** core logic: NAS plan, master cache plan, per-agent plans. Unit tests with fake registry/fleet/intents.
3. **`POST /api/gc/preview`** endpoint wired to plan builder. HTTP tests.
4. **`INasGcExecutor`** with bundle lock + atomic-move to trash. Tests with simulated NAS layout.
5. **`IMasterCacheGcExecutor`** reusing the existing Phase 5 trash machinery.
6. **`Gc` intent kind** in `IIntentRepository`. Migration tests.
7. **`IGcRunner`** orchestrating phases. Unit tests for ordering and progress updates.
8. **`POST /api/gc/run`** endpoint wired to runner. Concurrency guard test (409 on duplicate).
9. **`GET /api/gc/status`** endpoint. Smoke tests.
10. **Agent `RunGarbageCollection` handler** in `StateMachineRunner`. Tests on real agent.db.
11. **ChunkState row pruning** integrated into agent GC. Tests verify rows match installed versions.
12. **Agent recording GC integration** with explicit command path (Phase 8 had continuous; Phase 11 adds explicit). Tests.
13. **`POST /api/cache/evict`** endpoint. Tests for all three states.
14. **`master cache GcEnabled = true` flip** with continuous LRU on master. Tests verify eviction at watermark.
15. **`GcScheduler` hosted service** with 60s polling. Tests with mocked clock.
16. **Master restart resumption** for in-flight GC intent. Integration test.
17. **Operator UI panel**: "Garbage Collection" with preview / run / cancel controls and per-scope progress.
18. **End-to-end acceptance tests** (§13).

After step 18, Phase 11 is complete — and so is the full system.

---

## 15. Operator UI

Phase 11 adds a "Maintenance" tab to the operator UI:

```
┌─────────────────────────────────────────────────────────────────────────────┐
│ Garbage Collection                                                          │
│                                                                             │
│ Last run:    2026-05-17 03:00 UTC  · Complete · reclaimed 12.3 GB           │
│ Next scheduled: 2026-05-18 06:00                                            │
│                                                                             │
│ [Preview] [Run Now]    Scope: [All ▼]    Agents: [All ▼]                    │
│                                                                             │
│ ── Preview Results (2026-05-18 02:45) ──                                    │
│                                                                             │
│ NAS                       12 versions, 3 staging orphans  →   85.4 GB       │
│ Master cache              1 entry                          →     5 MB       │
│ Agents (200)              avg 4 versions / 2 recordings    →   2.4 TB       │
│ ─────────────────────────────────────────────────────────                   │
│ Total reclaimable:                                            2.48 TB       │
│                                                                             │
│ [Execute This Plan]                                                         │
└─────────────────────────────────────────────────────────────────────────────┘
```

When a run is in progress, the UI shows live progress for each phase. Per-agent breakdown is available via drill-down.

---

## 16. Open Questions for Implementation

A few decisions:

- **Master restart mid-GC behaviour**: I default to **resume** (re-execute idempotently). Alternative: mark Failed and require operator retry. Resume is more forgiving; Failed is more conservative (operator sees explicit signal that GC was interrupted). My default: resume. Confirm.

- **`POST /api/gc/run` returning 202 vs synchronous**: I've made it asynchronous (202 with intent). For very small GC plans (just master cache, a few entries), the operator might prefer synchronous. Alternative: query param `?async=false` for synchronous up to a timeout. My default: always async, simpler model. Confirm.

- **Agent recording GC: continuous (Phase 8) vs explicit (Phase 11) overlap**: continuous keeps disk healthy; explicit applies the full policy. Both coexist. Tell me if you'd want one to disable the other (e.g. only continuous, never explicit, since they apply the same rules). My default: keep both — continuous is "always-on watchdog", explicit is "do it now even without disk pressure".

- **Scheduled GC and fleet sync overlap**: in §8.3 I noted they coexist. If a deployment is ongoing during the GC run, the GC's per-agent commands queue with the deploy's commands. No special handling. Confirm OK.

- **`trashRetentionHours` defaults**: 168 (7 days) for NAS bundles, 24 for relay/master cache, 168 for NAS recordings. Recordings get 7 days because they're user data; cache trash is 24 hours because the contents can be regenerated. Confirm or adjust.

- **NAS `_trash` recovery procedure**: I've noted operators can manually `Move-Item` from `_trash/` back to `versions/`. Should there be a `POST /api/gc/restore` endpoint to do this with master state coordination? Small but useful. Defer or add now? My default: defer; manual recovery is rare and the manual file-move is straightforward when needed.

- **GC of partially-uploaded recording staging on the master cache side**: Phase 11 sweeps `_staging/` orphans on NAS for recording uploads. The master cache's `_fill/` has its own startup-cleanup (Phase 5) and now also GC-time cleanup. Both run on the master. Single sweep that handles all staging-like directories, or keep them separate? My default: keep them separate — each has its own context.

These are minor; flag preferences and the build can proceed.
