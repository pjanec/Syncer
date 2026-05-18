# Phase 11 Test Design
## Garbage Collection — All Scopes, Dry-Run, Scheduled

*Companion to Test Framework Architecture, Phases 1–11 System Designs, Phase 1–10 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 11 Tests Cover

Phase 11 closes the system's lifecycle story. Every prior phase added things — bundles published, cached, transferred, activated, recorded, scheduled. Phase 11 is the only phase that *removes* things, and it does so across three scopes:

1. **Node-local versions** — each agent's `versions/{bundleId}/{oldVersion}/` directories for versions no longer Active
2. **Master cache** — the master's pull cache, where Phase 4 disabled GC and Phase 11 finally enables it
3. **NAS** — old bundle versions on NAS, beyond per-bundle retention policy

The architectural through-line is **dry-run preview**: operators inspect what GC *would* delete before authorizing the actual run. This contract makes GC operationally trustworthy — no surprise deletions, all destructive actions reviewed.

Phase 11 also gives the master a second scheduler (alongside Phase 10's fleet sync window) — a scheduled GC trigger. The two schedulers coexist via mutual exclusion: GC defers when fleet sync is dispatching, and fleet sync defers when GC is running. Phase 11 verifies both directions of this exclusion.

This is the **final phase** in the test framework progression. After Phase 11, the test suite covers every system feature end-to-end. The framework itself isn't extended further — Phase 11 reuses everything from Phases 1–10 (time control, network failure injection, fake-apps, sparse bundles, transactions, sessions) and adds only GC-specific endpoints and observability.

Phase 11 test deliverables:

1. **`TestMasterClient` GC endpoints** — preview, run, history, schedule configuration.
2. **Per-scope GC observability** — diagnostic-bundle `gc` section showing recent runs, current run state, schedule.
3. **Retention policy in topology builder** — `WithRetentionPolicy(scope, options)`.
4. **GC schedule in topology builder** — `WithGcSchedule(...)`.
5. **Phase 11 test cases** — dry-run preview correctness per scope, run-mode atomic execution, ActiveReads protection during cache GC, retention-policy correctness, scheduled-trigger correctness, mutual exclusion with fleet sync, master crash mid-GC.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| (Nothing — Phase 11 is final) | — |
| Per-bundle retention overrides at publish time | Not in Phase 11 scope; retention is system-wide via site config |
| GC of recordings on NAS (long-term retention policies) | Not in Phase 11 scope — recordings are kept until manual deletion; tests verify GC doesn't touch them |
| Operator-cancellable in-flight GC | Not in Phase 11 — GC runs are short enough that cancellation isn't needed |

### 1.3 Definition of "Tests Pass"

After Phase 11 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-11` and:

- Exit code 0
- All Phase 1–11 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 25 minutes on a developer laptop (regular suite, excluding Heavy)
- The dry-run preview test reliably shows "would delete" content matching the subsequent run's actual deletions
- The CAL invariant — no operation in any prior phase regresses — holds: every prior-phase test still passes alongside Phase 11

---

## 2. What's Under Test

### 2.1 GC Scopes

The three scopes operate independently:

**Node-local GC**: each agent maintains `versions/{bundleId}/{version}/` directories. Versions not currently Active and exceeding retention policy are eligible for eviction. Active version always protected. Eviction moves to `versions/_trash/{ts}-{bundleId}-{version}/`; cleaned after `TrashRetentionHours`. `ChunkState` rows for evicted versions also cleaned (closing Phase 7's deferral).

**Master cache GC**: the cache (`{master.DataRoot}/cache/bundles/`) holds bundle copies fetched from NAS. Phase 4 left this with `Cache.GcEnabled: false`; Phase 11 turns it on by default. LRU eviction with ActiveReads protection (a cache entry currently being served has `ActiveReads > 0` and is skipped). MinCacheAge respected. Trash retention.

**NAS GC**: NAS has the source-of-truth bundle history under `bundles/{bundleId}/versions/{version}/`. Per-bundle retention (`keepLastN`) determines how many versions to retain. Excess versions move to NAS `_trash/`. Latest version (the one referenced in `latest.json`) never evicted. `requiredForSession: true` versions get extra protection — the most recent N+1 are retained (one extra above the configured `keepLastN`) so session-readiness checks always have a target.

### 2.2 Dry-Run Preview

```
POST /api/gc/preview
{
  "scope":     "All" | "NodeLocal" | "MasterCache" | "Nas",
  "agentIds":  ["SIM-03", "SIM-04"]     // optional, restricts NodeLocal scope to these agents
}

→ 200 {
  "previewId":      "preview-...",
  "generatedAt":    "...",
  "scope":          "All",
  "nodeLocal": {
    "agents": [
      { "agentId": "SIM-01",
        "evictions": [
          { "bundleId": "Cfg-A", "version": "v1", "sizeBytes": 12345, "reason": "ExceedsRetention" }
        ],
        "totalSizeBytes": 12345 }
    ]
  },
  "masterCache": {
    "evictions": [
      { "bundleId": "Cfg-A", "version": "v1", "sizeBytes": 12345, "reason": "WatermarkExceeded",
        "lastAccessedAt": "..." }
    ],
    "totalSizeBytes": 12345
  },
  "nas": {
    "evictions": [
      { "bundleId": "Cfg-A", "version": "v1", "sizeBytes": 12345, "reason": "ExceedsRetention" }
    ],
    "totalSizeBytes": 12345
  },
  "grandTotalBytes": 37035
}
```

Critical contract: the preview *does not modify any state*. Tests verify that calling preview multiple times returns identical results, and that no file/cache-entry changes occur on the master, agents, or NAS during a preview operation.

The `previewId` is durable for a short time (15 minutes default, configurable). Operators can reference it when calling Run:

```
POST /api/gc/run
{
  "previewId": "preview-..."
}
```

This binds the run to a specific preview, defending against the case where state changed between preview and run. If the current state no longer matches what the preview captured, the run fails with `409 Conflict` and the operator must re-preview.

Alternatively (more common for scheduled GC), `POST /api/gc/run` without a `previewId` re-evaluates the current state and runs immediately — this is what the scheduler does.

### 2.3 Atomic Execution Semantics

"Atomic" in Phase 11 doesn't mean "transactional across scopes" (the three GC scopes don't have a join). It means: within each scope, the move-to-trash operations use `Directory.Move` (same atomic primitive as Phase 1's publish), and the bundle-registry / cache-coordinator state updates are linearized.

If a GC operation crashes mid-run:
- Entries already moved to trash stay there
- Entries not yet moved stay in place
- No partial-eviction state (e.g., a directory that's half-deleted)

The cache coordinator's in-memory state is rebuilt from on-disk presence at startup (Phase 4 behavior), so a master crash mid-GC results in the master correctly seeing whatever was successfully evicted.

### 2.4 Scheduled GC

The master gains a second scheduler (alongside Phase 10's fleet sync):

```json
"gc": {
  "enabled": true,
  "schedule": {
    "scheduledTime": "04:00",        // daily at 04:00 in master TZ; "HH:MM" format
    "scope":         "All"            // or per-scope, e.g. "NodeLocal"
  },
  "retention": {
    "nodeLocal":   { "keepLastN": 2 },
    "masterCache": { "maxCacheGB": 200, "watermarkPercent": 90, "minCacheAgeMinutes": 5 },
    "nas":         { "keepLastN": 5, "extraForRequiredForSession": 1 }
  },
  "trashRetentionHours": 24,
  "deferOnFleetSync": true,
  "deferOnActiveTransaction": true
}
```

The scheduler uses Phase 10's `TimeProvider` infrastructure. Tests advance time to scheduled instants and observe GC runs trigger.

### 2.5 Mutual Exclusion With Fleet Sync

`deferOnFleetSync: true` means: if a fleet sync window is currently active and dispatching, scheduled GC waits until the window ends. Symmetrically, Phase 10's fleet sync may defer if GC is running (already partly covered by Phase 10's `deferOnActiveTransaction`).

The combined rule: only one *coordinated* operation runs at a time — either fleet sync, GC, or a two-phase commit transaction. The exception is the `Independent` deploy policy, which doesn't participate in this exclusion.

`deferOnActiveTransaction: true` means: scheduled GC waits while any transaction (Phase 9) is in Preparing / Committing / AwaitingOperator states.

### 2.6 Three-Scope History

`GET /api/gc/history` returns recent GC runs:

```json
{
  "runs": [
    {
      "runId":          "run-...",
      "scope":          "All",
      "triggeredBy":    "Schedule" | "Manual",
      "startedAt":      "...",
      "completedAt":    "...",
      "status":         "Complete" | "Failed" | "InProgress",
      "evictedBytes":   {
        "nodeLocal":    12345,
        "masterCache":  67890,
        "nas":          11111
      },
      "perAgent": [ ... ]
    }
  ]
}
```

Tests assert on history to verify scheduled GC runs happened at expected times.

---

## 3. Topology

### 3.1 Reused Topology Shapes

Phase 11 reuses Phase 5/10 shapes. The new dimension is the *bundle history* — Phase 11 tests typically need multiple versions deployed to exercise retention:

| Topology | Used by |
|---|---|
| `Minimal` | Single-agent GC tests, NAS retention |
| `MasterPlusAgents(N)` | Multi-agent node-local GC |
| `TwoSegments(2, 2)` | Combined master-cache + node-local GC across cascade |
| `FullCascade(3, 2)` | Full-scope GC under all topology layers |

### 3.2 Retention Policy Builder

```csharp
public sealed class TopologyBuilder
{
    // ... existing ...

    public TopologyBuilder WithRetentionPolicy(
        int? nasKeepLastN = null,
        int? nodeLocalKeepLastN = null,
        double? masterCacheMaxGB = null,
        int? masterCacheWatermarkPercent = null,
        int? minCacheAgeMinutes = null,
        TimeSpan? trashRetention = null);

    public TopologyBuilder WithGcSchedule(
        string scheduledTime,                       // "HH:MM" wall-clock in master TZ
        string scope = "All",
        bool enabled = true);

    public TopologyBuilder WithGcEnabled(bool enabled = true);
}
```

Test defaults are aggressive:

```csharp
.WithRetentionPolicy(
    nasKeepLastN: 2,
    nodeLocalKeepLastN: 1,
    masterCacheMaxGB: 0.05,                     // 50 MB
    masterCacheWatermarkPercent: 80,
    minCacheAgeMinutes: 0,                       // immediate eligibility
    trashRetention: TimeSpan.FromMinutes(1))
```

Production defaults stay realistic (NAS keepLastN: 5, master cache 200 GB, etc.).

---

## 4. Framework Pieces Introduced in Phase 11

### 4.1 GC DTOs

```csharp
public sealed record GcPreviewRequest(
    string Scope = "All",
    IReadOnlyList<string>? AgentIds = null);

public sealed record GcPreview(
    string PreviewId,
    DateTimeOffset GeneratedAt,
    string Scope,
    NodeLocalPreview? NodeLocal,
    MasterCachePreview? MasterCache,
    NasPreview? Nas,
    long GrandTotalBytes);

public sealed record NodeLocalPreview(
    IReadOnlyList<AgentEvictionPreview> Agents,
    long TotalBytes);

public sealed record AgentEvictionPreview(
    string AgentId,
    IReadOnlyList<EvictionEntry> Evictions,
    long TotalSizeBytes);

public sealed record MasterCachePreview(
    IReadOnlyList<EvictionEntry> Evictions,
    long TotalSizeBytes);

public sealed record NasPreview(
    IReadOnlyList<EvictionEntry> Evictions,
    long TotalSizeBytes);

public sealed record EvictionEntry(
    string BundleId,
    string Version,
    long SizeBytes,
    string Reason,                              // "ExceedsRetention" | "WatermarkExceeded"
    DateTimeOffset? LastAccessedAt);

public sealed record GcRunRequest(string? PreviewId = null, string? Scope = "All");
public sealed record GcRunResponse(string RunId);

public sealed record GcRunSummary(
    string RunId,
    string Scope,
    string TriggeredBy,                         // "Schedule" | "Manual"
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string Status,                              // "InProgress" | "Complete" | "Failed"
    GcEvictedBytes EvictedBytes,
    IReadOnlyList<PerAgentGcResult>? PerAgent);

public sealed record GcEvictedBytes(long NodeLocal, long MasterCache, long Nas);

public sealed record PerAgentGcResult(string AgentId, int EvictionCount, long EvictedBytes);
```

### 4.2 `TestMasterClient` GC Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing ...

    // Phase 11 additions
    public Task<GcPreview> PreviewGcAsync(
        GcPreviewRequest request, CancellationToken ct = default);

    public Task<GcRunResponse> RunGcAsync(
        GcRunRequest request, CancellationToken ct = default);

    public Task<IReadOnlyList<GcRunSummary>> GetGcHistoryAsync(
        CancellationToken ct = default);

    public Task<GcRunSummary> GetGcRunAsync(
        string runId, CancellationToken ct = default);
}
```

### 4.3 Diagnostic-Bundle GC Section

```json
{
  ...
  "gc": {
    "schedule": {
      "enabled":       true,
      "scheduledTime": "04:00",
      "scope":         "All",
      "nextRunAt":     "..."
    },
    "currentRun": null,
    "recentRuns": [
      { "runId": "...", "status": "Complete", "startedAt": "...", "completedAt": "...",
        "evictedBytes": { "nodeLocal": 0, "masterCache": 12345, "nas": 67890 } }
    ],
    "lastTickAt": "...",
    "deferredFor": null                        // or { activeWindow, activeTransactions }
  }
}
```

For tests that fail on "GC didn't run at expected time", the bundle's `recentRuns` and `currentRun` answer immediately.

### 4.4 Failure-Capture: GC State

Per-test failure capture adds:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  fleet-sync-state.json
  gc-state.json                                ← new in Phase 11
  ...
```

Full GC state and recent runs at failure time. ~10 KB per failure.

### 4.5 Multi-Version Setup Helpers

Phase 11 tests typically need a bundle history with multiple versions deployed and known states. The framework provides:

```csharp
public static class MultiVersionSetup
{
    public static async Task<IReadOnlyList<PreparedBundle>> PublishMultipleVersionsAsync(
        TestCluster cluster,
        string bundleId,
        IReadOnlyList<string> versions,
        BundleScopeSpec? scope = null);

    public static async Task DeployAllToFleetAsync(
        TestCluster cluster,
        IReadOnlyList<PreparedBundle> bundles,
        TimeSpan? perDeployTimeout = null);
}
```

A typical Phase 11 setup:

```csharp
var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
    cluster, "Cfg-A", new[] { "v1", "v2", "v3" });
await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);
// Now: NAS has v1, v2, v3; agents are Active on v3; agents' versions/ contains all three
```

---

## 5. Test Fixtures

### 5.1 Reused Bundles

Phase 1's fixtures suffice for most Phase 11 tests. The `SingleSmallFile` is ideal — fast to publish, fast to deploy, easy to inspect.

### 5.2 Pre-Built GC Configurations

```csharp
public static class GcConfigurations
{
    public static TopologyBuilder WithAggressiveTestRetention(this TopologyBuilder b) =>
        b.WithRetentionPolicy(
            nasKeepLastN: 2,
            nodeLocalKeepLastN: 1,
            masterCacheMaxGB: 0.05,
            masterCacheWatermarkPercent: 80,
            minCacheAgeMinutes: 0,
            trashRetention: TimeSpan.FromMinutes(1));

    public static TopologyBuilder WithGcDisabled(this TopologyBuilder b) =>
        b.WithGcEnabled(false);

    public static TopologyBuilder WithFastTestGcSchedule(this TopologyBuilder b) =>
        b.WithGcSchedule("* * * * *", scope: "All", enabled: true);   // every minute
}
```

---

## 6. Test Scenarios

### 6.1 Dry-Run Preview Correctness

| Scenario | Topology | Assertion |
|---|---|---|
| Preview NAS GC with 5 versions, keepLastN=3 | `Minimal` + 5 published versions | Preview lists v1, v2 as eligible; v3, v4, v5 retained |
| Preview node-local with 3 versions, keepLastN=1 | `Minimal` + deploy all 3 (v3 Active) | Preview lists v1, v2 on the agent; v3 retained (Active) |
| Preview master cache at watermark | Cache with 10 small entries, max=50MB, watermark=80% | Preview lists oldest entries until under watermark |
| Preview is idempotent | Call preview twice in succession | Identical results returned; state unchanged |
| Preview doesn't modify state | Compare NAS, cache, agents before and after preview | All filesystems unchanged; cache state unchanged |
| Preview with scope filter | scope=NasOnly | Only `nas` section populated; `nodeLocal` and `masterCache` null |
| Preview with no eligible evictions | Recently-deployed cluster with no excess versions | All eviction lists empty; grandTotalBytes=0 |

### 6.2 Run-Mode Atomic Execution

| Scenario | Assertion |
|---|---|
| Run NAS GC after preview | Evicted versions moved to NAS `_trash/`; latest.json unaffected; subsequent rescan reflects fewer versions |
| Run node-local GC after preview | Agent's `versions/{evicted}/` moved to `versions/_trash/`; agent's BundleState for Active version unchanged |
| Run master cache GC after preview | Evicted entries moved to master cache `_trash/`; cache coordinator state reflects fewer entries |
| Run with previewId from earlier preview | Successfully matches; same evictions occur |
| Run with stale previewId (state changed since) | 409 Conflict; operator must re-preview |
| Run without previewId | Re-evaluates state; runs immediately (scheduled-GC behavior) |
| Run completes atomically — crash midway | Master killed mid-run; on restart, partial state is consistent: some evictions completed, others didn't, but no half-states exist |

### 6.3 ActiveReads Protection

| Scenario | Assertion |
|---|---|
| Cache entry being served when GC runs | Entry with ActiveReads > 0 NOT evicted; GC selects a different LRU candidate |
| Multiple entries with ActiveReads | All such entries skipped; GC may evict less than the preview computed |
| ActiveReads drops to 0 mid-GC | Entry might become eligible mid-run; current implementation snapshots at run start and doesn't re-evaluate (tests document this contract) |

### 6.4 Retention Policy Correctness

| Scenario | Topology | Assertion |
|---|---|---|
| NAS retention with `keepLastN=3` | 7 published versions | Versions 1-4 evicted; 5-7 retained |
| Node-local retention with `keepLastN=2` | Agent has 5 versions, v5 Active | v1, v2, v3 evicted; v4 retained (recent, within retention); v5 retained (Active) |
| `requiredForSession` bundle gets +1 retention | Bundle marked `requiredForSession=true`, keepLastN=3, 7 versions | Versions 1-3 evicted; 4-7 retained (extra protection) |
| Master cache watermark+LRU | Fill cache, run GC | Cache size drops below watermark; oldest non-Active entries evicted first |
| Active version always retained | Many versions, current Active is v2 of 10 | v2 never evicted regardless of `keepLastN` setting |

### 6.5 Trash Retention

| Scenario | Assertion |
|---|---|
| GC moves to trash, time advances past TrashRetentionHours | Trash directory permanently cleared on next GC tick or trash-cleanup pass |
| Inspect trash mid-retention | Trash directory has entries; can be inspected for forensic purposes |
| Trash cleared atomically | No partial trash deletions visible |

### 6.6 Scheduled GC Triggers

| Scenario | Setup | Assertion |
|---|---|---|
| GC schedule fires daily | `WithGcSchedule("04:00", "All")`; advance time to 04:00 | GC run starts; history shows triggered-by=Schedule |
| GC schedule respects scope | Schedule with scope=NasOnly | Only NAS evictions in the run; node-local and master-cache untouched |
| GC schedule disabled | `WithGcEnabled(false)` | Time advances past scheduled instant; no GC run created |
| Multiple GC runs over time | Time advances past multiple schedule triggers | History shows multiple runs in chronological order |

### 6.7 Mutual Exclusion

| Scenario | Setup | Assertion |
|---|---|---|
| GC defers during fleet sync window | GC scheduled while fleet sync window is active | GC waits until window ends; `gc.deferredFor.activeWindow` populated; runs after window expires |
| GC defers during active transaction | Phase 9 transaction in Preparing state | GC waits; resumes after transaction Complete or RolledBack |
| Fleet sync defers during GC | GC running, fleet sync window enters | Fleet sync's `deferredFor.activeGc` populated; resumes after GC completes |
| Independent deploys don't block GC | Phase 3-style independent deploy in flight | GC runs normally; independent deploys not in the exclusion set |

### 6.8 Master Crash Mid-GC

| Scenario | Phase at crash | Assertion |
|---|---|---|
| Crash during NAS GC | Some versions moved to NAS trash, others not yet | After restart, registry shows the moved versions as gone; un-moved versions still present; system consistent |
| Crash during master-cache GC | Some entries moved to cache trash, coordinator state un-updated | After restart, coordinator re-scans cache directory and reflects current on-disk state correctly |
| Crash during node-local GC dispatch | Master sent commands to agents but not all completed | After master restart, master re-issues GC requests; agents idempotently report current state |

### 6.9 ChunkState Cleanup (Phase 7 Deferred)

| Scenario | Assertion |
|---|---|
| Node-local GC for a chunked-bundle version | `ChunkState` rows for that (bundleId, version) deleted from agent.db |
| Multiple chunked-bundle versions evicted | All corresponding ChunkState rows cleaned in single transaction |
| Verification after eviction | `GetChunkStateAsync(evictedBundleId, evictedVersion)` returns 404 or empty |

### 6.10 GC Doesn't Touch Recordings

| Scenario | Assertion |
|---|---|
| Run All-scope GC with recordings on NAS | Recordings under `{NasRoot}/recordings/` untouched; only `bundles/` affected |
| Run All-scope GC with agent recording cache populated | Agent's `recordings-cache/` untouched by Phase 11 GC (its own GC was Phase 8's separate mechanism) |

---

## 7. Assertion Patterns

### 7.1 Dry-Run Preview

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_Preview_DoesNotModifyState()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        .WithAggressiveTestRetention();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Publish 5 versions, deploy each
    var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
        cluster, "Cfg-A", new[] { "v1", "v2", "v3", "v4", "v5" });
    await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);

    // Capture pre-preview state
    var preNasVersions = await GetNasVersions(cluster, "Cfg-A");
    var preCacheState = await cluster.MasterClient.GetCacheStateAsync();
    var preAgentState = await cluster.AgentClient("SIM-01").GetStateAsync();

    // Preview
    var preview = await cluster.MasterClient.PreviewGcAsync(
        new GcPreviewRequest(Scope: "All"));

    Assert.NotNull(preview.PreviewId);
    Assert.True(preview.GrandTotalBytes > 0);
    Assert.NotNull(preview.Nas);

    // Verify state UNCHANGED
    var postNasVersions = await GetNasVersions(cluster, "Cfg-A");
    Assert.Equal(preNasVersions, postNasVersions);

    var postCacheState = await cluster.MasterClient.GetCacheStateAsync();
    Assert.Equal(preCacheState.Entries.Count, postCacheState.Entries.Count);

    var postAgentState = await cluster.AgentClient("SIM-01").GetStateAsync();
    Assert.Equal(
        preAgentState.InstalledVersions.Select(v => v.Version).OrderBy(v => v),
        postAgentState.InstalledVersions.Select(v => v.Version).OrderBy(v => v));

    // Preview is idempotent
    var preview2 = await cluster.MasterClient.PreviewGcAsync(
        new GcPreviewRequest(Scope: "All"));
    Assert.Equal(preview.GrandTotalBytes, preview2.GrandTotalBytes);
}
```

### 7.2 NAS Retention Run

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_Run_NasRetention_EvictsExcessVersions()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        .WithRetentionPolicy(nasKeepLastN: 3);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Publish 5 versions
    var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
        cluster, "Cfg-A", new[] { "v1", "v2", "v3", "v4", "v5" });
    await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);

    var preview = await cluster.MasterClient.PreviewGcAsync(
        new GcPreviewRequest(Scope: "Nas"));

    Assert.NotNull(preview.Nas);
    var evictedVersions = preview.Nas.Evictions.Select(e => e.Version).OrderBy(v => v).ToList();
    Assert.Equal(new[] { "v1", "v2" }, evictedVersions);

    var run = await cluster.MasterClient.RunGcAsync(
        new GcRunRequest(PreviewId: preview.PreviewId));

    await cluster.EventuallyAsync(async () =>
    {
        var summary = await cluster.MasterClient.GetGcRunAsync(run.RunId);
        return summary.Status == "Complete";
    },
    description: "GC run completes");

    // Verify NAS state
    var remainingVersions = await GetNasVersions(cluster, "Cfg-A");
    Assert.Equal(new[] { "v3", "v4", "v5" }, remainingVersions.OrderBy(v => v).ToArray());

    // latest.json points to v5
    var latestJson = await File.ReadAllTextAsync(cluster.Fs.NasLatestPointerPath("Cfg-A"));
    var latest = JsonSerializer.Deserialize<LatestPointer>(latestJson);
    Assert.Equal("v5", latest!.Version);
}
```

### 7.3 Node-Local Retention With Active Protection

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_Run_NodeLocal_PreservesActiveVersion()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        .WithRetentionPolicy(nodeLocalKeepLastN: 1);
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
        cluster, "Cfg-A", new[] { "v1", "v2", "v3" });
    await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);

    // SIM-01 should be Active on v3 (latest deployed)
    var initialState = await cluster.AgentClient("SIM-01").GetBundleStateAsync("Cfg-A");
    Assert.Equal("v3",     initialState!.CurrentVersion);
    Assert.Equal("Active", initialState.State);

    // SIM-01's versions/ should contain all three
    var versionsDir = cluster.Fs.AgentVersionsDir("SIM-01", "Cfg-A");
    var preGcVersions = Directory.GetDirectories(versionsDir).Select(Path.GetFileName).OrderBy(v => v).ToList();
    Assert.Equal(new[] { "v1", "v2", "v3" }, preGcVersions);

    // Run GC on node-local
    var preview = await cluster.MasterClient.PreviewGcAsync(
        new GcPreviewRequest(Scope: "NodeLocal"));
    var run = await cluster.MasterClient.RunGcAsync(
        new GcRunRequest(PreviewId: preview.PreviewId));

    await cluster.EventuallyAsync(async () =>
    {
        var summary = await cluster.MasterClient.GetGcRunAsync(run.RunId);
        return summary.Status == "Complete";
    },
    description: "GC run completes");

    // versions/ should now have only v3 (Active) plus trash
    var postGcVersions = Directory.GetDirectories(versionsDir)
        .Select(Path.GetFileName)
        .Where(n => n != "_trash")
        .OrderBy(v => v).ToList();
    Assert.Equal(new[] { "v3" }, postGcVersions);

    // Active state preserved
    var postState = await cluster.AgentClient("SIM-01").GetBundleStateAsync("Cfg-A");
    Assert.Equal("v3",     postState!.CurrentVersion);
    Assert.Equal("Active", postState.State);
}
```

### 7.4 ActiveReads Protection

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_MasterCache_ActiveReadsProtected()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(2)
        .WithRetentionPolicy(masterCacheMaxGB: 0.005, masterCacheWatermarkPercent: 80,
            minCacheAgeMinutes: 0)
        .WithMasterConfig(c => c.Cache.NasReadDelayMs = 2000);   // slow fill, observable in-flight
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundleA = await PreparedBundles.MediumZipAsync(cluster, "A", "v1");
    var bundleB = await PreparedBundles.MediumZipAsync(cluster, "B", "v1");
    var bundleC = await PreparedBundles.MediumZipAsync(cluster, "C", "v1");

    // Deploy A and B to cache them (and they're not active reads anymore after deploy)
    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundleA.BundleId, bundleA.Version,
        new TargetSpec("Agent", AgentId: "SIM-01"), "Normal"));
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundleA.BundleId))?.State == "Active",
        description: "A active on SIM-01");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundleB.BundleId, bundleB.Version,
        new TargetSpec("Agent", AgentId: "SIM-01"), "Normal"));
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundleB.BundleId))?.State == "Active",
        description: "B active on SIM-01");

    // Start deploying C to SIM-02 — it'll fill cache and become an in-flight read
    var deployTask = cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundleC.BundleId, bundleC.Version,
        new TargetSpec("Agent", AgentId: "SIM-02"), "Normal"));

    // Wait until cache shows C as Filling (active read)
    await cluster.EventuallyAsync(async () =>
    {
        var cache = await cluster.MasterClient.GetCacheStateAsync();
        var entryC = cache.Entries.FirstOrDefault(e => e.BundleId == "C");
        return entryC?.State is "Filling" or "Cached" && entryC.ActiveReads > 0;
    },
    description: "C is being actively served");

    // Trigger GC — C should not be evicted despite being LRU-eligible
    var preview = await cluster.MasterClient.PreviewGcAsync(
        new GcPreviewRequest(Scope: "MasterCache"));
    Assert.DoesNotContain(preview.MasterCache!.Evictions,
        e => e.BundleId == "C");

    await deployTask;
}
```

### 7.5 Scheduled GC

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_Scheduled_TriggersAtCronTime()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        .WithAggressiveTestRetention()
        .WithFastTestGcSchedule();      // every minute, scope=All
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
        cluster, "Cfg-A", new[] { "v1", "v2", "v3" });
    await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);

    var historyBefore = await cluster.MasterClient.GetGcHistoryAsync();
    var beforeCount = historyBefore.Count;

    // Advance time to next minute boundary
    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T04:00:00Z"),
        TimeDriftMode.Advancing);

    // Wait for a scheduled run to appear in history
    await cluster.EventuallyAsync(async () =>
    {
        var history = await cluster.MasterClient.GetGcHistoryAsync();
        return history.Any(r => r.TriggeredBy == "Schedule"
                              && r.StartedAt >= DateTimeOffset.Parse("2026-12-25T04:00:00Z"));
    },
    timeout: TimeSpan.FromSeconds(60),
    description: "scheduled GC run appears in history");

    var scheduledRun = (await cluster.MasterClient.GetGcHistoryAsync())
        .First(r => r.TriggeredBy == "Schedule");

    Assert.Equal("Complete", scheduledRun.Status);
    Assert.True(scheduledRun.EvictedBytes.Nas > 0
            || scheduledRun.EvictedBytes.NodeLocal > 0
            || scheduledRun.EvictedBytes.MasterCache > 0);
}
```

### 7.6 Mutual Exclusion With Fleet Sync

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_DefersDuringFleetSyncWindow()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(2)
        .WithAggressiveTestRetention()
        .WithFastTestWindow()                                  // Phase 10's fast fleet-sync window
        .WithFastTestGcSchedule();                             // every-minute GC
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
        cluster, "Cfg-A", new[] { "v1", "v2", "v3" });
    await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);

    // Advance into a fleet sync window — fleet sync starts running
    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T04:00:00Z"),
        TimeDriftMode.Advancing);

    // Eventually, fleet sync should be active AND a GC tick should observe deferral
    await cluster.EventuallyAsync(async () =>
    {
        var fs = await cluster.MasterClient.GetFleetSyncStateAsync();
        return fs.CurrentWindow is not null;
    },
    description: "fleet sync window active");

    // GC should be deferred — preview returns immediately but no scheduled run executes
    await cluster.EventuallyAsync(async () =>
    {
        var gcStateRaw = await cluster.MasterClient.GetTestStateAsync();   // master state dump includes gc
        return gcStateRaw.Gc?.DeferredFor?.ActiveWindow != null;
    },
    timeout: TimeSpan.FromSeconds(30),
    description: "GC deferred due to active fleet sync window");

    // The deferral persists while the window is active
    var historyDuringWindow = await cluster.MasterClient.GetGcHistoryAsync();
    var scheduledRunsDuringWindow = historyDuringWindow.Count(r => r.TriggeredBy == "Schedule");

    // Wait for window to end (window duration is 2 minutes; advance time past)
    await cluster.SetTimeAsync(
        DateTimeOffset.Parse("2026-12-25T04:03:00Z"),    // past the 2-min window
        TimeDriftMode.Advancing);

    await cluster.EventuallyAsync(async () =>
    {
        var fs = await cluster.MasterClient.GetFleetSyncStateAsync();
        return fs.CurrentWindow is null;
    },
    description: "fleet sync window ended");

    // After window ends, GC should eventually run
    await cluster.EventuallyAsync(async () =>
    {
        var history = await cluster.MasterClient.GetGcHistoryAsync();
        return history.Count(r => r.TriggeredBy == "Schedule") > scheduledRunsDuringWindow;
    },
    timeout: TimeSpan.FromSeconds(90),
    description: "GC runs after fleet sync window ends");
}
```

### 7.7 Stale PreviewId Rejected

```csharp
[Fact]
[Trait("Phase", "11")]
public async Task Gc_Run_WithStalePreview_Returns409()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        .WithAggressiveTestRetention();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var versions = await MultiVersionSetup.PublishMultipleVersionsAsync(
        cluster, "Cfg-A", new[] { "v1", "v2", "v3" });
    await MultiVersionSetup.DeployAllToFleetAsync(cluster, versions);

    var preview = await cluster.MasterClient.PreviewGcAsync(
        new GcPreviewRequest(Scope: "Nas"));

    // Mutate state: publish another version, making the preview stale
    var newBundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Cfg-A", "v4");

    // Run with the now-stale previewId
    var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
    {
        await cluster.MasterClient.RunGcAsync(
            new GcRunRequest(PreviewId: preview.PreviewId));
    });

    Assert.Contains("409", ex.Message);
    Assert.Contains("preview", ex.Message, StringComparison.OrdinalIgnoreCase);
}
```

---

## 8. Logging and Diagnostics

### 8.1 GC State in Diagnostic Bundle

Per §4.3, the diagnostic bundle's `gc` section gives an AI agent the complete GC scheduler and run-state view. For tests that fail on "GC didn't run as expected", the bundle answers: was the schedule active? Was there a deferral? When was the last tick? What were the recent runs?

### 8.2 GC Run Logging

Each GC run produces structured log entries:

```json
{ "@l": "Information", "@m": "GC run started: runId={RunId}, scope={Scope}, triggeredBy={TriggeredBy}", ... }
{ "@l": "Information", "@m": "GC evicting bundle={BundleId} version={Version} from {Scope}: size={SizeBytes}, reason={Reason}", ... }
{ "@l": "Information", "@m": "GC run complete: runId={RunId}, evictedBytes={Total}", ... }
```

The `evictedBytes` aggregate makes scheduled-GC monitoring trivial in production — operators can grep the master log for these events.

### 8.3 Failure-Capture: GC State Files

Per §4.4, `gc-state.json` is saved on every test failure regardless of whether the test exercised GC. The reason: many other tests (Phase 5 GC, Phase 8 recording GC) could be affected by Phase 11 GC running unexpectedly, and having the state visible aids diagnosis.

---

## 9. CI/CD Integration

### 9.1 Phase 11 Workflow

```yaml
# .github/workflows/phase11-tests.yml
name: Phase 11 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase11:
    runs-on: windows-latest
    timeout-minutes: 40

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

      - name: Run Phase 1-11 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-11

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase11-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase11-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Local Developer Usage

```pwsh
.\scripts\run-tests.ps1 -Phase 11              # only Phase 11
.\scripts\run-tests.ps1 -Phase 1-11            # full regression
.\scripts\run-tests.ps1                        # all phases (same as 1-11 once Phase 11 is the last)
.\scripts\run-tests.ps1 -IncludeHeavy          # include all Heavy tests
```

Timeout budgets: Phase 11 suite ~5 minutes, Phase 1-11 combined ~25 minutes.

### 9.3 Heavy CI Workflow Final State

The nightly heavy CI workflow now runs the complete `-Phase 1-11 -IncludeHeavy` matrix, covering everything including Phase 7's 100 GB sparse transfer and Phase 5's `FullCascade(5, 4)`.

---

## 10. Implementation Sequence

1. **DTOs**: `GcPreview`, `GcRunSummary`, `EvictionEntry`, `GcEvictedBytes`, `PerAgentGcResult`, `GcPreviewRequest`, `GcRunRequest`. Round-trip serialization tests.

2. **`POST /api/gc/preview`** endpoint — master orchestrates per-scope preview, fans out to agents for node-local. Tests at endpoint level.

3. **`POST /api/gc/run`** endpoint with optional `previewId`. Tests for both modes.

4. **`GET /api/gc/history`** + `GET /api/gc/runs/{runId}`. Tests for empty history, populated history.

5. **`TestMasterClient` GC extensions**. Tests.

6. **Master cache GC enablement** — Phase 4's disabled GC turned on by default. Tests verify pre-Phase-11 cache-GC behavior continues to work (regression for Phase 5's relay cache GC tests, which were similar).

7. **NAS GC implementation** — eligibility computation, atomic move-to-trash, `latest.json` invariants. Tests at filesystem level.

8. **Node-local GC dispatch** — master sends GC command via SignalR; agent runs local logic; reports back. Tests.

9. **ChunkState row cleanup** on node-local eviction. Tests (closes Phase 7 deferral).

10. **`requiredForSession` extra retention** in NAS GC. Tests.

11. **First end-to-end Phase 11 test**: §7.1 dry-run preview correctness.

12. **NAS retention run** test (§7.2).

13. **Node-local retention with Active protection** (§7.3).

14. **ActiveReads protection during master-cache GC** (§7.4).

15. **Scheduled GC** test (§7.5) — uses Phase 10 time control.

16. **Mutual exclusion with fleet sync window** (§7.6).

17. **Stale previewId 409** (§7.7).

18. **Master crash mid-GC** test — verify on-disk state consistency after restart.

19. **Trash retention** test — advance time past TrashRetentionHours, verify trash cleared.

20. **GC doesn't touch recordings** (§6.10).

21. **Diagnostic-bundle `gc` section** populated. Tests.

22. **Failure-capture extension**: `gc-state.json` always saved. Tests.

23. **Phase 11 workflow YAML** committed.

After step 23, Phase 11 testing is complete. **The integration test framework progression ends here.**

---

## 11. Locked Decisions

**Three GC scopes are independent.** Node-local, master cache, and NAS each have their own eligibility, retention, and trash mechanisms. A single `All`-scope GC run executes all three, but they don't share transactional boundaries — each completes or fails independently. Tests verify each scope in isolation and the combined run.

**Dry-run preview must be idempotent and non-modifying.** Two consecutive previews return identical results; state on master, agents, and NAS is byte-for-byte identical before and after a preview call. Tests verify this property explicitly.

**`previewId` binds runs to specific preview snapshots.** A run with a stale `previewId` (state changed since the preview) is rejected with 409. Operators must re-preview. Scheduled GC bypasses the previewId requirement (re-evaluates state at run time).

**Active version on each agent is unevictable.** Regardless of retention policy, the Active version's `versions/{bundleId}/{version}/` directory is never evicted. Tests verify with `keepLastN: 1` and many installed versions.

**Latest version on NAS is unevictable.** The version referenced by `latest.json` for each bundle is never evicted. Older versions are eligible based on retention policy.

**`requiredForSession` gets +1 retention on NAS.** A bundle with `requiredForSession: true` retains `keepLastN + 1` versions. Tests verify this with a flag-toggled bundle.

**Master cache GC was disabled in Phase 4; Phase 11 enables it by default.** Production master config gets `GcEnabled: true` after Phase 11. Phase 4 tests continue to pass because they used `MasterCacheMaxGB` values larger than any test bundle's cache would consume — eviction never triggers for those tests.

**ChunkState rows clean up on node-local eviction.** Phase 7's deferred concern is closed in Phase 11. Tests verify the cleanup.

**Scheduled GC uses the same `TimeProvider` infrastructure as fleet sync.** No new time-control mechanism — Phase 10's tools cover Phase 11 too.

**Mutual exclusion is symmetric.** Fleet sync defers when GC is running; GC defers when fleet sync is active. Two-phase commit transactions block both. Independent deploys don't block either.

**GC runs are not cancellable.** Once started, a run completes. Operator wanting to abort waits until the run finishes. Tests don't exercise cancellation paths.

**Phase 11 doesn't touch recordings.** Recordings on NAS and agent recording caches have their own lifecycle (Phase 8). Phase 11 GC only handles bundles and the master cache. Tests verify the boundary explicitly (§6.10).

**Failure capture always includes `gc-state.json`** regardless of whether the test exercised GC. Aids diagnosis when unexpected GC behavior contributes to another test's failure.

**Phase 11 is the final phase in the test framework progression.** Future system features get their own phase test designs following the same pattern (Phase Scope → Topology → Framework Pieces → Test Scenarios → Assertion Patterns → Logging → CI/CD → Implementation Sequence → Locked Decisions), but the framework infrastructure itself is complete. Time control, transactions, sparse files, network failure injection, fake-apps, recording flow, multi-segment cascade, retention/GC — every cross-cutting concern has a phase that establishes its test patterns.
