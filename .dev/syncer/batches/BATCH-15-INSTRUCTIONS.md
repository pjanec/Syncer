# BATCH-15: Garbage Collection (Phase 11 — Final Phase)

**Batch Number:** BATCH-15  
**Tasks:** SYN-P11-001 through SYN-P11-012  
**Phase:** Phase 11 — Garbage Collection (Final Phase)  
**Priority:** HIGH  
**Dependencies:** BATCH-14 (Phase 10, committed at `1acbae1`)

---

## 📋 Onboarding & Workflow

### Developer Instructions
Implement Phase 11: the final phase of the sync system. This adds operator-driven GC across three scopes (node-local agent bundle versions, master pull cache, NAS bundle storage) with dry-run preview, scheduled trigger, and mutual exclusion with Phase 10's fleet sync. After Phase 11, the system is complete.

### Required Reading (IN ORDER)
1. **Task Definitions:** `d:\Work\Syncer\doc\TASK-DETAIL.md` — tasks SYN-P11-001 through SYN-P11-012
2. **Design Document:** `d:\Work\Syncer\doc\phase11_design.md` — full production design
3. **Test Design:** `d:\Work\Syncer\doc\phase11_test_design.md` — test infrastructure and all test cases
4. **Previous Review:** `d:\Work\Syncer\.dev\syncer\reviews\BATCH-14-REVIEW.md`
5. **Contracts:** `src\SyncSystem.Contracts\Contracts.cs` — `CommandAck` (needs `Payload?`), `InstalledVersionInfo`, `Command`
6. **CacheCoordinator:** `src\SyncSystem.Cache\CacheCoordinator.cs` — `ICacheCoordinator`, `CacheFillState`, `GcEnabled=false`
7. **AgentDb:** `src\SyncSystem.Agent\AgentDb.cs` — existing InstalledVersion, ChunkState, ActivationHistory tables
8. **FleetState:** `src\SyncSystem.Master\Services\FleetState.cs` — `IFleetState` interface (has `GetFleetSnapshot`, `GetActiveVersion`)
9. **BundleRegistry:** `src\SyncSystem.Master\Services\BundleRegistry.cs` — `IBundleRegistry.ListAsync`
10. **PublishedVersionStore:** `src\SyncSystem.Master\Services\PublishedVersionStore.cs`
11. **StateMachineRunner:** `src\SyncSystem.Agent\StateMachineRunner.cs` — add `RunGarbageCollection` case
12. **Test Framework:** `test\SyncSystem.Tests.Integration\Framework\TestFsLayout.cs` — NAS and agent path helpers
13. **Program.cs (Master):** `src\SyncSystem.Master\Program.cs` — DI registration patterns

### Source Code Location
- **Agent production:** `src\SyncSystem.Agent\`
- **Master production:** `src\SyncSystem.Master\`
- **Cache library:** `src\SyncSystem.Cache\`
- **Contracts:** `src\SyncSystem.Contracts\Contracts.cs`
- **Test framework:** `test\SyncSystem.Tests.Integration\Framework\`
- **Test project:** `test\SyncSystem.Tests.Integration\Phase11\` (create new directory)

### Build Commands
```powershell
# Build all
dotnet build SyncSystem.sln -c Debug

# Run Phase 11 tests only
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=11" --no-build

# Full regression
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --no-build
```

### Report Submission
Write report to: `d:\Work\Syncer\.dev\syncer\reports\BATCH-15-REPORT.md`

---

## Context

Phase 11 is the GC phase — the first phase that actually *deletes* data. The three scopes are:
- **Node-local** — each agent's installed bundle versions (enforcing retention rules via master command)
- **Master pull cache** — turning on the already-coded Phase 5 LRU eviction (just flip `GcEnabled` default) + explicit eviction endpoint
- **NAS** — moving old published versions to `_trash/` using `Directory.Move`, protected by safety floor

**Key existing infrastructure:**
- `ICacheCoordinator` in `SyncSystem.Cache/CacheCoordinator.cs` has `GcEnabled = false` — change default to `true`
- `ICacheCoordinator.ListEntries()` already exists
- `IFleetState.GetFleetSnapshot()` returns all agents with their `InstalledVersionInfo` (bundle state on each agent)
- `IFleetState.GetActiveVersion(agentId, bundleId)` exists
- `INasReader` in `CacheCoordinator.cs` gives NAS path helpers — needs extensions for listing versions and computing sizes
- `AgentDb.cs` has `InstalledVersion` and `ChunkState` tables but NO delete methods — must add
- `CommandAck` record in Contracts.cs has 3 fields — must add `object? Payload`
- `TestFsLayout` has `NasRoot`, `AgentDataRoot(agentId)`, `MachinesRoot`
- NAS layout: `{NasRoot}/bundles/{bundleId}/versions/{version}/`
- Agent versions layout: `{AgentDataRoot(agentId)}/versions/{bundleId}/{version}/`
- Agent active link: `{AgentDataRoot(agentId)}/active/{bundleId}/`
- Snapshot currently at schema v5 (Phase 10); Phase 11 bumps to v6 (adds `gcLastScheduledRun`)
- Phase 10's `FleetSyncScheduler` needs a new check: defer if GC is in-flight

---

## 🎯 Batch Objectives

Deliver:
1. Agent-side bundle GC: continuous LRU service + explicit `RunGarbageCollection` command handler
2. Master cache GC: enable by default, explicit `/api/cache/evict` endpoint
3. NAS GC: retention-floor computation, trash mechanics, `_staging` orphan cleanup
4. `POST /api/gc/preview` dry-run API — zero mutations
5. `POST /api/gc/run` with preview binding, sequential 3-scope execution, crash-safe resume
6. `GET /api/gc/status`, `GET /api/gc/history`, `GET /api/gc/runs/{runId}`
7. `GcScheduler` hosted service with `deferOnFleetSync` + `deferOnActiveTransaction`
8. Bidirectional exclusion: Phase 10 `FleetSyncScheduler` defers if GC in-flight
9. Full Phase 11 test suite (~40+ tests)
10. Operator UI Maintenance tab

---

## ✅ Tasks

### Task 1: Node-Local Bundle-Version GC (SYN-P11-001)

**Design Reference:** `phase11_design.md` §3 (§3.1–§3.4)  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-001`

**Key types:**
```csharp
public sealed record GarbageCollectionResult(
    int BundleVersionsEvicted,
    long BundleBytesReclaimed,
    int RecordingsEvicted,
    long RecordingBytesReclaimed,
    int ChunkStateRowsPruned,
    string? FailureDetail);
```

**Files to create/modify:**
- `src\SyncSystem.Contracts\Contracts.cs` — add `object? Payload` to `CommandAck` record; add `RunGarbageCollection` as a constant or to documentation (it's a string-based enum — just use `"RunGarbageCollection"` in code)
- `src\SyncSystem.Agent\AgentDb.cs` — add:
  - `DeleteInstalledVersionAsync(string bundleId, string version, CancellationToken ct)`
  - `DeleteChunkStateRowsAsync(string bundleId, string version, CancellationToken ct) → int` (returns count pruned)
  - Both within a single SQLite transaction where called
- `src\SyncSystem.Agent\AgentBundleGcService.cs` (NEW) — continuous disk-watermark LRU service (30-min interval, skips if free > watermark)
- `src\SyncSystem.Agent\StateMachineRunner.cs` — add case `"RunGarbageCollection"`:
  - Load slice retention policy from `_slice.Current.Operational.AgentRetention`
  - Compute bundle eviction set (4-rule retention per `phase11_design.md §3.1`)
  - Compute recording eviction set from `keepLastNSessions` (reuse Phase 8 logic)
  - Execute evictions with dir delete + DB row deletes
  - Return `AckCommand(cmd.CommandId, "Complete", null, result)` via `_hub.AckAsync`
- `src\SyncSystem.Agent\Program.cs` — register `AgentBundleGcService` as `AddHostedService`

**`CommandAck` change:** `record CommandAck(string CommandId, string Result, string? ErrorDetail, object? Payload = null)` — default null for backward compatibility. All existing `CommandAck` construction keeps working since `Payload` is optional.

**Retention rules** (§3.1):
1. Active version (where `State == "Active"`)
2. Version previously Active (from `ActivationHistory` — most recent before current Active)
3. Any version with state in `{Queued, Transferring, Transferred, Verifying, Staged, ReadyToActivate, AwaitingSafeWindow, ActivationPending, Activating}`
4. Up to `keepLastN - 2` additional newest versions ordered by `InstalledAt` descending

**Disk size computation:** `ComputeVersionDirSize(bundleId, version)` — walk directory recursively summing file sizes.

---

### Task 2: Master Cache GC Enabled (SYN-P11-002)

**Design Reference:** `phase11_design.md` §4  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-002`

**Files to modify:**
- `src\SyncSystem.Cache\CacheCoordinator.cs` — change `GcEnabled = false` default to `GcEnabled = true`; add `EvictEntry(string bundleId, string version)` method to `ICacheCoordinator` if not present (move to trash + mark `NotCached`)
- `src\SyncSystem.Master\Endpoints\CacheEndpoints.cs` (modify or create) — add `POST /api/cache/evict` full implementation:
  - `Cached` state → `Directory.Move` to `_trash/`, call `coordinator.EvictEntry(...)`, return `200 {evicted:true, wasState:"Cached", bytesReclaimed, trashPath}`
  - `Filling` state → `409` with `{error:"EntryFilling"}`
  - `NotCached` or unknown → `200 {evicted:false}`

**Note:** Look at existing `CacheCoordinator` for how trash directory is currently structured (search for `_trash` in the file). The coordinator already has `EvictToTrash` or similar logic — check the existing code before adding new methods.

---

### Task 3: NAS GC Implementation (SYN-P11-003)

**Design Reference:** `phase11_design.md` §5 (all sub-sections)  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-003`

**Files to create:**
- `src\SyncSystem.Master\Services\NasGcService.cs` (NEW):
  - `INasGcExecutor` interface with `ExecuteAsync(NasGcPlan, CancellationToken)` and `PreviewAsync(CancellationToken) → NasGcPlan`
  - NAS path helpers: `VersionDir(bundleId, version)`, `TrashDir(bundleId, version, DateTimeOffset)`, `ListVersionsOnDisk(bundleId) → IReadOnlyList<string>`, `ComputeVersionSize(bundleId, version) → long`
  - Bundle lock acquisition via `IBundleRegistry` (or use a `ConcurrentDictionary<string, SemaphoreSlim>` for per-bundle locking)
  - `Directory.Move` to trash per evictable version
  - `_staging` orphan cleanup: walk `{NasRoot}/recordings/_staging/` — but check IntentRepository before deleting
  - Trash retention sweep: remove dirs in `{NasRoot}/bundles/_trash/` older than `TrashRetentionHours`

**NAS path convention:**
- Version dir: `{NasRoot}/bundles/{bundleId}/versions/{version}/`
- Trash dir: `{NasRoot}/bundles/_trash/{timestamp}-{bundleId}-{version}/`
- Latest pointer: `{NasRoot}/bundles/{bundleId}/latest.json` — NEVER delete

**`protected_versions` formula** (per §5.1):
```
latest_pointer_target
∪ (any version Active or non-terminal on any agent, per FleetState)
∪ (any version referenced by Pending/Executing intent)
∪ (top N by publishedAt desc where N = bundle.RetentionCount)
```

**`requiredForSession` extra retention:** `bundle.RequiredForSession == true` → keep `retentionCount + extraForRequiredForSession` versions.

**Lookup `RetentionCount` on `BundleDefinition`** — check if this field exists; if not, add it to `BundleDefinition` in `Contracts.cs` (default 3).

**Register `INasGcExecutor` in Program.cs.**

---

### Task 4: GC Safety Floor Computation (SYN-P11-004)

**Design Reference:** `phase11_design.md` §5.1, §5.6  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-004`

**File:** Integrate into `GcPlanBuilder` (see Task 5) — safety floor is computed inline during plan build, not a separate class.

**Key rules:**
- NAS protected = latest pointer + any version Active/non-terminal on any agent + any version in Pending/Executing intent + top-N by `publishedAt` desc
- Agent protected = Active version + rollback target + any non-terminal version
- Master cache protected = `ActiveReads > 0` + `State != Cached` + referenced by in-flight Stage/CacheWarm intent

The `reason` field in each `EvictionEntry` explains why others were chosen (e.g. `"ExceedsRetention"`).

---

### Task 5: POST /api/gc/preview Dry-Run API (SYN-P11-005)

**Design Reference:** `phase11_design.md` §6  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-005`

**Files to create:**
- `src\SyncSystem.Master\Services\GcPlanBuilder.cs` (NEW) — `IGcPlanBuilder.BuildAsync(GcScope, agentIds?, ct) → GcPlan`
  - Uses `IFleetState.GetFleetSnapshot()` for all agents' installed versions
  - Uses `IBundleRegistry.ListAsync()` for bundle definitions
  - Uses `IPublishedVersionStore` for published version history
  - Uses `IIntentRepository` for in-flight intent protection
  - Uses `ICacheCoordinator.ListEntries()` for master cache plan
  - NAS plan uses `INasGcExecutor.PreviewAsync` or inline NAS path enumeration

- `src\SyncSystem.Master\Endpoints\GcEndpoints.cs` (NEW):
  - `POST /api/gc/preview` → build plan, wrap as `GcPreview`, store in bounded `ConcurrentDictionary<string, (GcPlan, DateTimeOffset)>` for TTL; return `previewId`
  - `POST /api/gc/run` (see Task 6)
  - `GET /api/gc/status` (see Task 6)
  - `GET /api/gc/history` (see Task 6)
  - `GET /api/gc/runs/{runId}` (see Task 6)

**GC Plan types** (in `src\SyncSystem.Master\Models\GcModels.cs` NEW):
```csharp
public enum GcScope { All, NodeLocal, MasterCache, Nas }

public sealed record GcPlan(DateTimeOffset AsOf, GcScope Scope, string PlanHash, NasGcPlan Nas, MasterCacheGcPlan MasterCache, IReadOnlyList<AgentGcPlan> Agents);
public sealed record NasGcPlan(IReadOnlyList<NasVersionEvict> VersionEvictions, long BytesReclaimable);
public sealed record NasVersionEvict(string BundleId, string Version, long Bytes, string Reason);
public sealed record MasterCacheGcPlan(IReadOnlyList<MasterCacheEvict> Evictions, long BytesReclaimable);
public sealed record MasterCacheEvict(string BundleId, string Version, long Bytes, string Reason);
public sealed record AgentGcPlan(string AgentId, IReadOnlyList<AgentVersionEvict> BundleEvictions, IReadOnlyList<AgentRecordingEvict> RecordingEvictions, int ChunkStateRowsToPrune);
public sealed record AgentVersionEvict(string BundleId, string Version, long Bytes, string Reason);
public sealed record AgentRecordingEvict(string SessionId, int LogicalNodeId, long Bytes, string Reason);
```

**`previewId`** — UUID string; stored with `DateTimeOffset.UtcNow` expiry. TTL default 15 minutes. `PlanHash` = SHA256 of serialized plan for stale-check.

**Scope filter:**
- `GcScope.Nas` → only NAS plan populated, others empty
- `GcScope.NodeLocal` → only agents populated
- `GcScope.MasterCache` → only master cache populated
- `GcScope.All` → all three

---

### Task 6: POST /api/gc/run API + Status + History (SYN-P11-006)

**Design Reference:** `phase11_design.md` §7, §11.1–§11.4  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-006`

**File:** `src\SyncSystem.Master\Endpoints\GcEndpoints.cs` (extend Task 5 file)

**Files to create:**
- `src\SyncSystem.Master\Services\GcRunner.cs` (NEW) — `IGcRunner` with `RunAsync(GcPlan, ct) → string intentId`

**`POST /api/gc/run`** (returns `202`):
1. Parse `GcRunRequest` — optional `previewId`, optional `scope`
2. If `previewId` provided: look up cached plan; compute current plan; compare hashes; 409 if stale (`PreviewStale`)
3. Check for in-flight GC intent (409 if running — `GcAlreadyRunning`)
4. Create `Gc` intent in repository
5. Fire `_ = Task.Run(() => ExecuteGcAsync(intentId, plan, ct))` and return `202`

**Execution order** (`ExecuteGcAsync`):
1. NAS phase: call `INasGcExecutor.ExecuteAsync(plan.Nas, ct)`; update intent progress
2. Master cache phase: walk `ICacheCoordinator.ListEntries()`, evict per plan; update progress
3. Agents phase: for each `AgentGcPlan`, dispatch `ReceiveCommand("RunGarbageCollection")`; await `AckCommand`; aggregate results; update progress per-agent
4. Mark intent `Complete`

**GC intent kind:** Add `"Gc"` to the intent tracking. The existing `IIntentRepository` handles intents; check if `Kind` field exists on Intent. If not, add it or use a naming convention (e.g. `IntentId` prefixed with `"gc-"`).

**Master restart resume:** On startup, check for any `Executing` GC intent. If found, re-execute from current state (idempotent — already-moved files are gone; re-scan finds less to do).

**`GET /api/gc/status`** → `currentRun` (null if idle), `lastRun`, `scheduledNext`, `deferredFor`.

**`GET /api/gc/history`** → `{ runs: [GcRunSummary], nextCursor? }` newest first.

**`GET /api/gc/runs/{runId}`** → full `GcRunDetail` with per-scope breakdown and `perAgent[]`.

**`DELETE /api/intents/{gcIntentId}`** → best-effort cancel (use existing cancel infrastructure).

**Snapshot v6:** Bump schema from 5 → 6. Add `gcLastScheduledRun: DateTimeOffset?` to snapshot (for daily-run deduplication). Migration: missing field defaults to `null`.

---

### Task 7: Scheduled GC Trigger (SYN-P11-007)

**Design Reference:** `phase11_design.md` §8  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-007`

**File:** `src\SyncSystem.Master\Services\GcScheduler.cs` (NEW):
- `BackgroundService` identical in shape to `FleetSyncScheduler`
- Polls every 60 seconds (1 second in tests via `TimeProvider`)
- Reads `operational.gc.schedule.scheduledTime` (`HH:MM` format in master local TZ)
- Fires when within the 60-second window of scheduled time AND `gcLastScheduledRun` is not today
- `deferOnFleetSync: true` → skip if `IFleetSyncModeService.Current.Enabled`
- `deferOnActiveTransaction: false` → only block if flag explicitly `true` AND transactions in `Preparing`/`Committing`/`AwaitingOperator`
- Updates `deferredFor` state observable via `GET /api/gc/status`
- Persists `gcLastScheduledRun` to snapshot on each run

**Bidirectional exclusion** — modify `FleetSyncScheduler.ReconcileOnceAsync`:
- Before calling `TryEnableAsync`, check `IIntentRepository.GetInFlightGcAsync()` (or query by kind)
- If GC in-flight: record `deferredFor.activeGc` and skip that tick

**Site config extension** — add to `SiteConfigOperational`:
```csharp
public SiteConfigGc Gc { get; init; } = new();
```
And new record:
```csharp
public sealed record SiteConfigGc
{
    public bool Enabled { get; init; } = true;
    public SiteConfigGcSchedule Schedule { get; init; } = new();
    public SiteConfigGcRetention Retention { get; init; } = new();
    public int TrashRetentionHours { get; init; } = 168;
    public int StagingOrphanHours { get; init; } = 48;
    public bool DeferOnFleetSync { get; init; } = true;
    public bool DeferOnActiveTransaction { get; init; } = false;
    public int PollIntervalSeconds { get; init; } = 60;  // 1 in tests
}

public sealed record SiteConfigGcSchedule
{
    public string ScheduledTime { get; init; } = "";
    public string Scope { get; init; } = "All";
}

public sealed record SiteConfigGcRetention
{
    public int NasKeepLastN { get; init; } = 5;
    public int NasExtraForRequiredForSession { get; init; } = 1;
    public int NodeLocalKeepLastN { get; init; } = 2;
    public double MasterCacheMaxGB { get; init; } = 200;
    public int MasterCacheWatermarkPercent { get; init; } = 90;
    public int MasterCacheMinAgeMinutes { get; init; } = 5;
}
```

**Register `GcScheduler` in Program.cs.**

---

### Task 8: Manual Cache Eviction Endpoint (SYN-P11-008)

**Design Reference:** `phase11_design.md` §4.2  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-008`

Already partially described in Task 2. This task makes it a full production endpoint.

**`POST /api/cache/evict`** detailed behavior:
- Look up cache entry in `ICacheCoordinator.ListEntries()`
- `Cached` → `Directory.Move` to `{cacheRoot}/_trash/{ts}-{bundleId}-{version}/`; call coordinator eviction method; return 200
- `Filling` → 409
- `NotCached` or not found → 200 with `{evicted:false}`
- Idempotent: second call for same entry returns `{evicted:false}` (already `NotCached`)

Check if `ICacheCoordinator` already has a method for explicit eviction to trash (search `CacheCoordinator.cs` for `EvictToTrash` or `MarkEvicted`). If not, add it.

---

### Task 9: ChunkState and _staging Orphan Cleanup (SYN-P11-009)

**Design Reference:** `phase11_design.md` §9, §5.4, §5.5  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-009`

**`AgentDb.cs` additions** (extend Task 1's additions):
- `DeleteChunkStateRowsAsync(string bundleId, string version, CancellationToken ct) → int` (already listed in Task 1 — confirm it's called within the same transaction as `DeleteInstalledVersionAsync`)

**`NasGcService.cs` additions** (extend Task 3):
- `SweepStagingOrphansAsync(ct)` — walks `{NasRoot}/recordings/_staging/`; checks IntentRepository; deletes if: no intent or terminal AND mtime > `StagingOrphanHours` ago
- `SweepFillOrphansAsync(ct)` — walks master cache `_fill/` directories; removes if > 48h old and no active fill task

**Hosted staging sweep:** add 6-hour periodic sweep service in master (`StagingOrphanSweepService.cs`).

---

### Task 10: Test Framework Phase 11 Additions (SYN-P11-010)

**Design Reference:** `phase11_test_design.md` §3.2, §4.1–§4.5, §5.2  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-010`

**Files to create:**

**`test\SyncSystem.Tests.Integration\Framework\GcDtos.cs`** (NEW):
All types from `phase11_test_design.md §4.1` — `GcPreviewRequest`, `GcPreview`, `NodeLocalPreview`, `AgentEvictionPreview`, `MasterCachePreview`, `NasPreview`, `EvictionEntry`, `GcRunRequest`, `GcRunResponse`, `GcRunSummary`, `GcEvictedBytes`, `PerAgentGcResult`.

**`test\SyncSystem.Tests.Integration\Framework\GcConfigurations.cs`** (NEW):
```csharp
public static class GcConfigurations
{
    public static TestClusterTopology WithAggressiveTestRetention(this TestClusterTopology t);
    public static TestClusterTopology WithGcDisabled(this TestClusterTopology t);
    public static TestClusterTopology WithFastTestGcSchedule(this TestClusterTopology t);
}
```
`WithAggressiveTestRetention`: `nasKeepLastN=2`, `nodeLocalKeepLastN=1`, `masterCacheMaxGB=0.05`, `masterCacheWatermarkPercent=80`, `minCacheAgeMinutes=0`, `trashRetention=1 minute`, `PollIntervalSeconds=1`.

**`test\SyncSystem.Tests.Integration\Framework\MultiVersionSetup.cs`** (NEW):
```csharp
public static class MultiVersionSetup
{
    public static Task<IReadOnlyList<PreparedBundle>> PublishMultipleVersionsAsync(
        TestCluster cluster, string bundleId, IReadOnlyList<string> versions, BundleScopeSpec? scope = null);
    public static Task DeployAllToFleetAsync(
        TestCluster cluster, IReadOnlyList<PreparedBundle> bundles, TimeSpan? timeout = null);
}
```
`PublishMultipleVersionsAsync` creates each version using `PreparedBundles.SingleSmallFileAsync` or equivalent.  
`DeployAllToFleetAsync` deploys each version to all non-relay, non-master agents sequentially (waits for Active before deploying next).

**`TestMasterClient.cs` additions:**
```csharp
public Task<GcPreview> PreviewGcAsync(GcPreviewRequest request, CancellationToken ct = default);
public Task<GcRunResponse> RunGcAsync(GcRunRequest request, CancellationToken ct = default);
public Task<IReadOnlyList<GcRunSummary>> GetGcHistoryAsync(CancellationToken ct = default);
public Task<GcRunSummary> GetGcRunAsync(string runId, CancellationToken ct = default);
public Task<object?> GetGcStatusAsync(CancellationToken ct = default);  // or a typed dto
```

**`TestClusterTopology.cs` additions:**
```csharp
public int NasKeepLastN { get; init; } = 5;
public int NodeLocalKeepLastN { get; init; } = 2;
public double MasterCacheMaxGB { get; init; } = 200;
public int MasterCacheWatermarkPercent { get; init; } = 90;
public int MasterCacheMinAgeMinutes { get; init; } = 5;
public int TrashRetentionMinutes { get; init; } = 7 * 24 * 60;  // 7 days default
public string GcScheduledTime { get; init; } = "";
public string GcScheduleScope { get; init; } = "All";
public bool GcEnabled { get; init; } = true;
public int GcPollIntervalSeconds { get; init; } = 60;
```

**Builder extension methods** (add to `TestClusterTopologyBuilder.cs` or a new `GcTopologyExtensions.cs`):
```csharp
public static TestClusterTopology WithRetentionPolicy(this TestClusterTopology t, int? nasKeepLastN = null, int? nodeLocalKeepLastN = null, double? masterCacheMaxGB = null, int? masterCacheWatermarkPercent = null, int? minCacheAgeMinutes = null, TimeSpan? trashRetention = null);
public static TestClusterTopology WithGcSchedule(this TestClusterTopology t, string scheduledTime, string scope = "All", bool enabled = true);
public static TestClusterTopology WithGcEnabled(this TestClusterTopology t, bool enabled = true);
```

**`TestFsLayout.cs` additions:**
```csharp
public string AgentVersionsDir(string agentId, string bundleId) =>
    Path.Combine(AgentDataRoot(agentId), "versions", bundleId);
public string NasVersionsDir(string bundleId) =>
    Path.Combine(NasRoot, "bundles", bundleId, "versions");
public string NasLatestPointerPath(string bundleId) =>
    Path.Combine(NasRoot, "bundles", bundleId, "latest.json");
public string NasTrashDir() =>
    Path.Combine(NasRoot, "bundles", "_trash");
```

**`test\SyncSystem.Tests.Integration\Framework\NasTrashAssertions.cs`** (NEW):
```csharp
public static class NasTrashAssertions
{
    public static void AssertVersionInTrash(TestFsLayout fs, string bundleId, string version);
    public static void AssertVersionNotInTrash(TestFsLayout fs, string bundleId, string version);
    public static void AssertNasTrashEmpty(TestFsLayout fs);
}
```

**`test\SyncSystem.Tests.Integration\Framework\GcRunObserver.cs`** (NEW) — polls `GetGcRunAsync` and records phase transitions.

**`TestCluster.StartAsync` must pass GC topology settings** to the master's site-config JSON: `operational.gc.retention.*`, `operational.gc.schedule.*`, `operational.gc.enabled`, `operational.gc.pollIntervalSeconds`.

**Diagnostic bundle `gc` section**: Add `gc` to the existing `GET /api/test/state/master` or diagnostic endpoint on master.

---

### Task 11: Phase 11 Integration Tests (SYN-P11-011)

**Design Reference:** `phase11_test_design.md` §6–§7  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-011`

**Files to create:**
- `test\SyncSystem.Tests.Integration\Phase11\Phase11CollectionDef.cs` (NEW)
- `test\SyncSystem.Tests.Integration\Phase11\Phase11IntegrationTests.cs` (NEW)

**Collection definition:**
```csharp
[CollectionDefinition("Phase11")]
public sealed class Phase11CollectionDef : ICollectionFixture<Phase11Startup> { }
public sealed class Phase11Startup : IDisposable
{
    public Phase11Startup() { StrayProcessKiller.KillAllDotnet(); TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24)); }
    public void Dispose() { }
}
```

Every test:
- `[Collection("Phase11")]`, `[Trait("Phase", "11")]`
- Creates own `TestCluster`, disposes in `IAsyncDisposable`

**Required test methods** (implement ALL of the following, per `TASK-DETAIL.md#SYN-P11-011`):

**Preview correctness:**
- `Gc_Preview_NasScope_ListsCorrectEvictions`
- `Gc_Preview_NodeLocalScope_ListsCorrectEvictions`
- `Gc_Preview_MasterCacheScope_ListsOldestEntries`
- `Gc_Preview_IsIdempotent`
- `Gc_Preview_DoesNotModifyState` (use §7.1 assertion pattern from test design)
- `Gc_Preview_ScopeFilter_NasOnly`
- `Gc_Preview_NoEligibleEvictions`

**Run-mode:**
- `Gc_Run_NasRetention_EvictsExcessVersions` (use §7.2 pattern)
- `Gc_Run_NodeLocal_PreservesActiveVersion` (use §7.3 pattern)
- `Gc_Run_MasterCache_EvictsPerPlan`
- `Gc_Run_WithPreviewId_MatchesPlanExactly`
- `Gc_Run_StalePreviewId_Returns409`
- `Gc_Run_WithoutPreviewId_Succeeds`
- `Gc_Run_ConcurrentRun_Returns409`

**ActiveReads protection:**
- `Gc_MasterCache_ActiveReadsProtected` (use §7.4 pattern — use `WithMasterConfig(c => c["Cache__NasReadDelayMs"] = "2000")`)
- `Gc_MasterCache_MultipleActiveReads_AllSkipped`

**Retention policy:**
- `Gc_Retention_Nas_KeepLastN`
- `Gc_Retention_NodeLocal_KeepLastN`
- `Gc_Retention_RequiredForSession_ExtraRetention`
- `Gc_Retention_ActiveVersion_AlwaysRetained`

**Safety floor:**
- `Gc_SafetyFloor_ReadyToActivate_Blocks_NasEviction`
- `Gc_SafetyFloor_AllNonTerminalStates_Protect`
- `Gc_SafetyFloor_PendingIntent_Protects_NasVersion`

**Trash retention:**
- `Gc_Trash_RetentionPeriod_TrashClearedAfterTime`
- `Gc_Trash_InspectableWithinRetention`

**Scheduled GC:**
- `Gc_Scheduled_TriggersAtScheduledTime` (use §7.5 pattern)
- `Gc_Scheduled_ScopeRespected`
- `Gc_Scheduled_Disabled_NoRuns`
- `Gc_Scheduled_MultipleDays_MultipleRunsInHistory`

**Mutual exclusion:**
- `Gc_DefersDuringFleetSyncWindow` (use §7.6 pattern)
- `Gc_FleetSync_DefersDuringGcRun`
- `Gc_IndependentDeploys_NotBlocked`

**Master crash mid-GC:**
- `Gc_Crash_DuringNasPhase_ResumesConsistently`
- `Gc_Crash_DuringMasterCachePhase_CoordinatorRebuilds`
- `Gc_Crash_DuringAgentsPhase_MasterReissuesCommands`

**ChunkState cleanup:**
- `Gc_NodeLocal_ChunkStateRows_PrunedWithVersion`
- `Gc_NodeLocal_ChunkState_MultipleVersions_PrunedAtomically`

**Staging orphan:**
- `Gc_Staging_OrphanWithNoIntent_Cleaned`
- `Gc_Staging_OrphanWithActiveIntent_Protected`
- `Gc_Staging_CompletedIntent_Cleaned`

**GC does not touch recordings:**
- `Gc_AllScope_DoesNotTouchRecordingsNas`
- `Gc_AllScope_DoesNotTouchAgentRecordingCache`

**Workflow:**
- `Gc_Workflow_PreviewThenRun_OperatorFlow`
- `Gc_Workflow_ScheduledDailyAt0600_FiresAndCleans`
- `Gc_Workflow_CorruptedCacheEntry_EvictAndRefill`

**Timeout guidance:**
- Preview tests: 30 s
- Run tests (NAS/cache only): 60 s
- Run tests (with agents): 120 s
- Scheduled GC tests: 60 s
- Crash/restart tests: 90 s
- Mutual exclusion tests: 90 s

---

### Task 12: Operator UI Maintenance Tab (SYN-P11-012)

**Design Reference:** `phase11_design.md` §15  
**Task Definition:** `TASK-DETAIL.md#SYN-P11-012`

**File:** `src\SyncSystem.Master\wwwroot\index.html`

**UI additions:**
- "Maintenance" tab in nav bar
- GC Preview section: "Run Preview" button → `POST /api/gc/preview`; renders 3 scope rows with byte counts and grand total
- Execute GC section: "Execute GC" button (disabled until preview done) → `POST /api/gc/run` with `previewId`; shows progress area
- GC run progress: polls `GET /api/gc/runs/{id}` every 2s; renders per-scope status and agent progress
- Cancel GC button: `DELETE /api/gc/runs/{id}` (or equivalent cancel endpoint)
- Scheduled GC status: reads `GET /api/gc/status`; shows next scheduled run time and last run summary

---

## 🔑 Important Implementation Notes

1. **`CommandAck` record change** — adding `object? Payload = null` is a **breaking change** if any code constructs `CommandAck` positionally. Search for all usages and update. Positional record constructors break when new params are added unless you add a default. Best pattern: use named parameters or add `Payload` at the end with a default.

2. **`GcEnabled = false` in CacheCoordinator** — this is at `SyncSystem.Cache/CacheCoordinator.cs` line ~45. Change to `true`. Verify that setting this to true doesn't cause test failures in earlier phases (Phase 4-5 tests that test cache behavior). If earlier tests set explicit config, they should override this default.

3. **NAS directory listing** — the `INasReader` interface currently only has path helpers and a `CopyAsync`. Add `ListVersionsOnDisk(string bundleId) → IReadOnlyList<string>` that walks `{nasRoot}/bundles/{bundleId}/versions/` and returns directory names. Also add `ComputeVersionSize(string bundleId, string version) → long`. Implement in `NasReader`.

4. **`IFleetState.GetAllAgentsInstalled`** — to get all agents' installed versions for the node-local GC plan, use `IFleetState.GetFleetSnapshot().Agents` and look at each agent's `InstalledVersions` (the `AgentSummary` should have this from the `RegisterAgent` data). Verify what `AgentSummary` looks like.

5. **Bundle `RetentionCount` field** — check if `BundleDefinition` in Contracts.cs has a `RetentionCount` property. If not, add `int RetentionCount { get; init; } = 3` to it.

6. **`Gc` intent kind** — the existing intent system uses `Kind` or `Type` or `Action` fields. Check the existing `Intent` class/record in the master. If it only has `BundleId`/`AgentId`/`Version`, add a `Kind` property to differentiate GC intents (or use a naming convention like `IntentId.StartsWith("gc-")`). `IIntentRepository.GetInFlightGcAsync()` → look for intents with `Kind == "Gc"` in non-terminal states.

7. **Snapshot v6** — bump `SnapshotWriter.SchemaVersion` from 5 → 6. Add `GcLastScheduledRun: DateTimeOffset?` to `MasterSnapshot`. Update Phase 2's stale schema assertion again (it was fixed in Phase 10 from `2` → `5`; now becomes `6`).

8. **`TestCluster.StartAsync` site-config generation** — when topology has GC settings, write them to the master's site-config JSON. Look at how `FleetSyncWindow` was wired in Phase 10 (the `GenerateSiteConfigJson` or equivalent method in `TestCluster.cs`).

9. **Crash tests** — for `Gc_Crash_DuringNasPhase_ResumesConsistently`, you need to kill the master process mid-GC. Use `_cluster.MasterProcess.Kill()` (or equivalent) then `_cluster.MasterProcess.RestartAsync()`. Before killing, ensure NAS GC has started by observing intent progress or inserting a delay. The master's `_fill/` cleanup and cache rebuild on restart are already coded; verify they work.

10. **`WithMasterConfig`** topology option — if needed for `NasReadDelayMs` knob, use the existing `SetTestKnobAsync("Cache.NasReadDelayMs", "2000")` from Phase 10's test framework (it was added in BATCH-14).

11. **`ActivationHistory` for rollback target** — in `AgentDb.cs`, look for `GetActivationHistoryAsync` or `GetLastActivationAsync`. The rollback target is the version that was Active immediately before the current one. Use `ActivationHistory` ordered by `activated_at` descending and take the second entry (first is current; second is rollback).

12. **Non-terminal states** on agents — the `InstalledVersionInfo.State` from `RegisterRequest.CurrentVersions` is the state that matters. The states to protect are: `Queued`, `Transferring`, `Transferred`, `Verifying`, `Staged`, `ReadyToActivate`, `AwaitingSafeWindow`, `ActivationPending`, `Activating`. States to NOT protect: `Active`, `Failed`, `Cancelled`, `Complete`.

---

## 📊 Report Requirements

Write `d:\Work\Syncer\.dev\syncer\reports\BATCH-15-REPORT.md` with:

1. **Test Results**: `dotnet test --filter "Phase=11"` output (pass/fail, total)
2. **Regression**: `dotnet test` (all phases) output
3. **Architecture Decisions**: Any deviations from design, with rationale
4. **Files Changed**: Complete list of new/modified files
5. **Known Issues**: Any deferred items
