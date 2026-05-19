# BATCH-06: Phase 3 Correctives + Phase 4 Production Code

**Batch Number:** BATCH-06  
**Tasks:** Phase 3 correctives (from BATCH-05 review) + SYN-P4-001, SYN-P4-002, SYN-P4-003, SYN-P4-004, SYN-P4-005, SYN-P4-006, SYN-P4-007, SYN-P4-008  
**Phase:** Phase 3 fixes + Phase 4 (foundation through test framework)  
**Priority:** HIGH  
**Dependencies:** BATCH-05 must be complete (it is)

---

## 📋 Onboarding & Workflow

### Developer Instructions

This batch has two parts:

1. **Task 0 (Mandatory Correctives):** Fix the Phase 3 test gaps identified in the BATCH-05 review. These must be done first before any Phase 4 work begins. All 251 existing tests must continue to pass throughout.

2. **Tasks 1–8 (Phase 4 Production Code):** Implement the master pull cache, DirectHttp transfer engine, zip extraction pipeline, and failure injection middleware — along with all supporting test framework pieces.

### Required Reading (IN ORDER)
1. **Workflow Guide:** `.github/skills/developer/SKILL.md`
2. **BATCH-05 Review:** `.dev/syncer/reviews/BATCH-05-REVIEW.md` — mandatory correctives listed here
3. **Phase 3 Test Design (for correctives):** `doc/phase3_test_design.md` — specifically §7.1, §7.2, §7.3, §4.1, §4.4
4. **Phase 4 System Design:** `doc/phase4_design.md` — read in full before writing any Phase 4 code
5. **Phase 4 Test Design:** `doc/phase4_test_design.md` — read in full before writing any Phase 4 code
6. **Task Details:** `doc/TASK-DETAIL.md` — SYN-P4-001 through SYN-P4-008

### Source Code Locations
- **Master:** `src/SyncSystem.Master/`
- **Agent:** `src/SyncSystem.Agent/`
- **Contracts:** `src/SyncSystem.Contracts/Contracts.cs`
- **Integration Tests:** `test/SyncSystem.Tests.Integration/`
- **Test Framework:** `test/SyncSystem.Tests.Integration/Framework/`
- **Solution:** `d:\Work\Syncer\SyncSystem.sln`

### Build & Test
```powershell
# Build
dotnet build d:\Work\Syncer\SyncSystem.sln -c Debug

# All integration tests
dotnet test d:\Work\Syncer\test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug

# Phase-specific
dotnet test d:\Work\Syncer\test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=3"
dotnet test d:\Work\Syncer\test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4"

# Kill stray dotnet processes if build fails due to locked DLLs
Get-Process -Name "dotnet" -ErrorAction SilentlyContinue | Stop-Process -Force
```

### Report Submission
Write your report to: `.dev/syncer/reports/BATCH-06-REPORT.md`  
If you have questions: `.dev/syncer/questions/BATCH-06-QUESTIONS.md`

---

## 🔄 MANDATORY WORKFLOW: Test-Driven Task Progression

**CRITICAL: You MUST complete tasks in sequence with passing tests at each step:**

1. **Task 0:** Apply all correctives → **ALL 251+ tests pass** ✅
2. **Task 1 (SYN-P4-001):** Master pull cache infrastructure → unit tests pass ✅
3. **Task 2 (SYN-P4-002):** Coalescing → unit tests pass ✅
4. **Task 3 (SYN-P4-003):** Byte-range serving → unit tests pass ✅
5. **Task 4 (SYN-P4-004):** DirectHttp engine → unit tests pass ✅
6. **Task 5 (SYN-P4-005):** Stream-extract-verify → unit tests pass ✅
7. **Task 6 (SYN-P4-006):** NAS→Cache fill pipeline → unit tests pass ✅
8. **Task 7 (SYN-P4-007):** Failure injection middleware → unit tests pass ✅
9. **Task 8 (SYN-P4-008):** Test framework Phase 4 additions → all tests pass ✅

**DO NOT move to the next task until all existing tests still pass.**

**DO NOT stop to ask permission to run tests, fix failures, or proceed with obvious steps. Complete the entire batch until ALL tests pass, then write the report.**

---

## ✅ Task 0: Phase 3 Corrective Fixes

These are P1 issues from `BATCH-05-REVIEW.md`. All must be resolved before Phase 4 work starts.

### 0a. Create `SiteConfigEditor`

**File:** `test/SyncSystem.Tests.Integration/Framework/SiteConfigEditor.cs` (NEW FILE)  
**Spec:** `doc/phase3_test_design.md §4.1`

Implement exactly the API described in the spec:
- `FilePath`, `ReadAsync`, `WriteAsync`, `ModifyAsync(Action<SiteConfig>)`, `TriggerReloadAsync`, `ModifyAndReloadAsync(Action<SiteConfig>)` 
- Atomic write: write to `.tmp` file first, then `File.Move(tmp, FilePath, overwrite: true)`
- Expose as `cluster.SiteConfig` property on `TestCluster` (add `public SiteConfigEditor? SiteConfig { get; private set; }` initialized when `SiteConfigPath` is not null)

### 0b. Add `PreparedBundles.WithScopeAsync`

**File:** `test/SyncSystem.Tests.Integration/Framework/PreparedBundles.cs` (MODIFY)  
**Spec:** `doc/phase3_test_design.md §4.4`

- Add `WithScopeAsync(cluster, bundleId, version, scope, files?)` method
- Fix `PublishAndRegisterAsync` to pass `scope.GroupId` and `scope.Capability` to `RegisterBundleAsync` (check what `TestMasterClient.RegisterBundleAsync` accepts; extend it if needed to forward scope fields)
- Existing `SingleSmallFileAsync` and `ThreeJsonFilesAsync` already have `scope` parameter — verify it's wired correctly all the way to the master's bundle registration

### 0c. Fix `MultiLogicalNode()` Template

**File:** `test/SyncSystem.Tests.Integration/Framework/TestClusterTopologyBuilder.cs` (MODIFY)

Fix to match `doc/phase3_test_design.md §3.2`:
```csharp
public static TestClusterTopology MultiLogicalNode() => new()
{
    AgentCount = 2,
    AgentIds   = ["SIM-01", "SIM-02"],
    SnapshotIntervalSeconds = 5,
    Segments = [new SegmentDef("master-segment", ["SIM-01", "SIM-02"])],
    LogicalNodeAssignments = new()
    {
        ["SIM-01"] = [42, 43],
        ["SIM-02"] = [44, 45],
    },
    Capabilities = new()
    {
        ["SIM-01"] = ["sim", "trainer"],
        ["SIM-02"] = ["sim"],
    },
};
```

After this change, update test 3.23 (`Deploy_TargetLogicalNode_ResolvesToCorrectAgent`) to target `LogicalNodeIds: [42]` (not `[1]`).

### 0d. Add `SetMembershipAsync(SetMembershipRequest)` Overload to `TestMasterClient`

**File:** `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` (MODIFY)

Add overload: `public Task<HttpResponseMessage> SetMembershipAsync(SetMembershipRequest req, CancellationToken ct = default)`  
Existing `SetMembershipAsync(string agentId, string groupId)` can delegate to this.

### 0e. Add Missing Phase 3 Tests

**File:** `test/SyncSystem.Tests.Integration/Phase3IntegrationTests.cs` (MODIFY)

Add the following tests (they are specified verbatim in `doc/phase3_test_design.md`):

**3.33 `Slice_DeliveredOnRegister_MatchesTopology`** — per `doc/phase3_test_design.md §7.1`:
- Use `MultiLogicalNode()` topology (SIM-01 [42,43] capabilities ["sim","trainer"])
- Assert `slice.AgentId == "SIM-01"`, `slice.SegmentId == "master-segment"`, `slice.LogicalNodeIds` contains 42 and 43, `slice.Capabilities` contains "sim" and "trainer", `slice.IsRelay == false`, `slice.DataSource.Kind == "Master"`, `slice.DataSource.Url == cluster.Master.BaseUrl`

**3.34 `ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent`** — per `doc/phase3_test_design.md §7.2`:
- Build topology with SIM-01 [42] and SIM-02 [43] (use `TestClusterTopologyBuilder.Empty().WithMaster().WithAgent(...)` if the fluent builder exists, otherwise construct `TestClusterTopology` directly)
- Capture `configUpdatesReceived` for both agents
- Use `cluster.SiteConfig.ModifyAndReloadAsync(cfg => { var a = cfg.Topology.Agents.Single(a => a.AgentId == "SIM-01"); a.LogicalNodeIds = [42, 99]; })`
- EventuallyAsync: SIM-01's counter increases; slice.LogicalNodeIds contains 99
- Wait 1 second; assert SIM-02's counter is still the same (negative assertion per §7.2 note about `Task.Delay`)

**3.35 `GroupMembership_Join_AutoDeploysGroupScopedBundle`** — per `doc/phase3_test_design.md §7.3`:
- Use `PreparedBundles.WithScopeAsync` to create a group-scoped bundle for "session-A"
- Verify SIM-01 starts with no Active state for the bundle
- Call `SetMembershipAsync("SIM-01", "session-A")`
- EventuallyAsync: SIM-01 reaches Active for that bundle
- Assert SIM-02 (not in group) has no Active state

**3.36 `Deploy_TargetCapability_OnlyCapableAgentsGetIntent`**:
- Use `MultiLogicalNode()` topology (SIM-01 has "trainer", SIM-02 does not)
- Deploy with `TargetSpec("Capability", Capability: "trainer")`
- Assert exactly 1 intent, and SIM-01 eventually reaches Active

**3.37 `Deploy_CapabilityScope_NoMatchingCapability_ZeroIntents`**:
- Use `Minimal()` topology (no capabilities)
- Deploy with `TargetSpec("Capability", Capability: "no-such-cap")`
- Assert 202 with 0 intents

**Fix test 3.27** `AgentStatus_LogicalNodeIds_PopulatedWhenConfigured`:
- Replace `Assert.NotNull(status!.LogicalNodeIds)` with `Assert.Contains(42, status!.LogicalNodeIds!)` and `Assert.Contains(43, status!.LogicalNodeIds!)`

**Fix test 3.07** `Slice_AgentNotInTopology_SliceIsEmpty`:
- Add assertion that `slice.LogicalNodeIds == null || slice.LogicalNodeIds.Length == 0`

All Phase 3 tests must still pass after these changes.

---

## ✅ Tasks 1–8: Phase 4 Production Code

For all Phase 4 tasks, read `doc/TASK-DETAIL.md` for the task's complete deliverables and success conditions. Read `doc/phase4_design.md` and `doc/phase4_test_design.md` for the design context. The task details below are summaries — the TASK-DETAIL.md entries are the authoritative specification.

### Task 1: Master Pull Cache — On-Disk Structure and Sentinel Atomicity (SYN-P4-001)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-001` and `doc/phase4_design.md §2.1–2.7`

Implement the complete master pull cache infrastructure:
- Directory layout under `{CacheRoot}/bundles/`, `_fill/`, `_trash/`
- `CacheFillState` enum, `CacheEntry` record, `ICacheCoordinator` interface, `CacheCoordinator` implementation
- `.nas-reads.json` sidecar (written after successful fill, survived master restart)
- Startup: scan `bundles/` → populate Cached entries; delete `_fill/` entirely; clean old `_trash/` entries
- `INasReader` interface + `NasReader` implementation (prefers LocalPath, falls back to UncPath)
- `CacheOptions` bound from `"Cache"` appsettings block
- `GET /api/cache/status` endpoint (read-only, informational) — `doc/phase4_design.md §3.4`
- `POST /api/cache/evict` endpoint — `doc/phase4_design.md §3.5`

**Test requirement:** Unit tests for the coordinator (at least those listed in TASK-DETAIL.md#syn-p4-001 Success Conditions). Place in `test/SyncSystem.Tests.Integration/` with `[Trait("Phase","4")]`.

### Task 2: Concurrent Request Coalescing on Master (SYN-P4-002)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-002` and `doc/phase4_design.md §2.3–2.5`

Implement the coalescing logic inside `CacheCoordinator.EnsureCachedAsync`:
- When `State == Filling`: await existing `FillTask`, no second NAS read
- When `State == NotCached` or `Failed`: transition to `Filling`, create `TaskCompletionSource`, fire `ExecuteFillAsync` on thread pool
- `SemaphoreSlim _fillSlots` with capacity `CacheOptions.MaxConcurrentFills`
- `Cache.NasReadDelayMs` test knob (compile-gated with `#if DEBUG` or `TESTING_ENABLED`)

**Critical unit test:** `CacheCoordinator_TenConcurrentRequests_OneNasRead` — 10 simultaneous `EnsureCachedAsync` calls with `NasReadDelayMs = 500` must call `INasReader.CopyAsync` exactly once.

### Task 3: Master Data-Plane Byte-Range Serving from Cache (SYN-P4-003)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-003` and `doc/phase4_design.md §3.1–3.3`

Upgrade `GET /content/bundles/{bundleId}/{version}/{**path}` endpoint:
- Call `ICacheCoordinator.EnsureCachedAsync` on miss
- Serve via `Results.File(fullPath, contentType, enableRangeProcessing: true, entityTag: ...)`
- ETag derived from manifest's `archive.sha256` — stable across restarts
- HTTP 503 + `Retry-After: 300` when cache entry is `Failed`
- HTTP 404 when path not found in cached directory
- Path traversal prevention: reject `..` segments

### Task 4: DirectHttp Transfer Engine on Agent (SYN-P4-004)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-004` and `doc/phase4_design.md §4.1–4.5`

Replace the Phase 2 stub `ITransferEngine` with `DirectHttpEngine`:
- `SocketsHttpHandler` with `PooledConnectionLifetime=2min`, `MaxConnectionsPerServer=4`, no auto-decompression
- Resume logic: `Range: bytes={BytesDownloaded}-` when staging file exists and size matches `BytesDownloaded`
- Handle 200 (overwrite), 206 (append), 416 (delete staging + restart)
- Error classification per `doc/phase4_design.md §4.4`
- Manifest prefetch with local cache at `{DataRoot}/manifests/{bundleId}/{version}.json`
- Progress reported every 500 ms; `BytesDownloaded` updated in SQLite every 500 ms

**`GET /api/test/state/agent` extension:** Add `transfers` array with `bundleId`, `version`, `stagingPath`, `totalBytes`, `bytesDownloaded`, `attempts`, `lastError`, `lastErrorAt`.

### Task 5: Stream-Extract-Verify Pipeline on Agent (SYN-P4-005)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-005` and `doc/phase4_design.md §5.1–5.3`

Implement `ZipExtractVerifier` replacing the Phase 2 post-extraction re-read:
- Whole-zip SHA-256 check first (fail fast)
- Per-entry: stream to `extracted/` while computing `SHA256.TransformBlock`; fail immediately on hash mismatch
- Atomic promotion: `Directory.Move` staging-extracted → versions-extracted; `File.Move` staging-zip → versions-zip
- `Activating → Active`: junction now points to `versions/{id}/{v}/extracted/` (not version root as in Phase 2)
- Restart recovery in `Verifying`: delete partial staging-extracted, re-extract from staging zip

### Task 6: NAS→Cache Fill Pipeline on Master (SYN-P4-006)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-006` and `doc/phase4_design.md §2.4`

Implement `ExecuteFillAsync` inside `CacheCoordinator`:
- Steps a–h per `doc/phase4_design.md §2.4`: mkdir _fill, copy manifest.json, parse manifest, copy zip/raw with 4 MB buffer, verify zip SHA-256 (skip for raw), `Directory.Move` to bundles, write `.nas-reads.json`, complete FillTask
- Failure path: delete `_fill/{id}/{v}/`, set `State = Failed`, increment `FailedAttempts`, fault FillTask
- Retry policy: 5 s, 30 s, 5 min; after `MaxFillRetries`, enqueue `OperatorMessage` and stay `Failed`
- Volume validation at startup: assert `_fill/` and `bundles/` on same volume
- `BytesPulled` updated every 4 MB (visible in `GET /api/cache/status`)

### Task 7: Failure Injection Middleware (SYN-P4-007)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-007` and `doc/phase4_test_design.md §4.1`

Implement `NetworkFailureMiddleware` on the master's HTTP pipeline (compile-gated with `TESTING_ENABLED`):
- `NetworkFailureAction` enum: `Drop`, `Delay`, `ReturnStatus`
- `NetworkFailureRule` record: `RuleId`, `PathPattern` (glob), `Action`, `AfterBytes?`, `DelayMs?`, `Status?`, `MatchCount?`
- Glob path matching against `HttpContext.Request.Path`
- `Drop` action: `HttpContext.Abort()` at `AfterBytes` position (stream bytes up to that point first)
- `Delay` action: `await Task.Delay(DelayMs)` before forwarding to next middleware
- `ReturnStatus` action: return given HTTP status code without forwarding
- `MatchCount` auto-removes rule when decremented to 0
- Test API endpoints (all gated by `Testing.Enabled`):
  - `POST /api/test/inject/network-failure` → 200 `{ ruleId }`
  - `POST /api/test/inject/network-recovery { ruleId }` → 200
  - `GET /api/test/inject/network-failure` → active rules list
  - `DELETE /api/test/inject/network-failure` → 200 (clears all)
- `TestMasterClient` additions: `InjectNetworkFailureAsync(rule)`, `RemoveNetworkFailureAsync(ruleId)`, `ClearAllNetworkFailuresAsync()`
- `TestCluster.DisposeAsync` calls `ClearAllNetworkFailuresAsync()` defensively

### Task 8: Test Framework Phase 4 Additions (SYN-P4-008)

**Design Reference:** `doc/TASK-DETAIL.md#syn-p4-008` and `doc/phase4_test_design.md §4.2–4.7, §5.1–5.2`

Add all Phase 4 test framework infrastructure:

1. **Cache state endpoint on master:** `GET /api/test/state/cache` per `doc/phase4_test_design.md §4.2`. Strongly-typed `CacheStateDump` and `CacheEntryDump` DTOs.
2. **`TestMasterClient.GetCacheStateAsync()`** returning `CacheStateDump`
3. **`TestMasterClient.ForceCacheRescanAsync()`** — re-walks `bundles/` on master
4. **`TestClusterTopologyBuilder.WithMasterConfig(Action<MasterTestConfig>)`** — wires `Cache.NasReadDelayMs` and `Cache.GcEnabled` into generated `appsettings.json`
5. **`TransferAssertions` static class** per `doc/phase4_test_design.md §4.7`:
   - `AssertNasReadCountAsync(cluster, bundleId, version, expected)` — polls until count equals expected
   - `AssertCacheStateAsync(cluster, bundleId, version, expectedState)` — polls until state matches
   - `AssertJunctionPointsToExtractedAsync(cluster, agentId, bundleId, version)` — validates junction target ends with `extracted`
6. **`PreparedBundles.MediumZipAsync(cluster, bundleId, version, scope?)`** — 5 files totaling ~500 KB; `PreparedBundle` gains `Files: IReadOnlyDictionary<string, byte[]>`
7. **`PreparedBundles.OneMegabyteZipAsync(cluster, bundleId, version, scope?)`** — single ~1 MB file in a zip
8. **`TestCluster.Fs` extensions:**
   - `AgentExtractedDir(agentId, bundleId, version)` → `{agentDataRoot}/versions/{bundleId}/{version}/extracted/`
   - `AgentActiveJunction(agentId, bundleId)` → `{agentDataRoot}/active/{bundleId}`
   - `NasManifestPath(bundleId, version)` → `{NasRoot}/bundles/{bundleId}/versions/{version}/manifest.json`
9. **Failure-capture hook extension:** On test failure, copy master's `{CacheRoot}/bundles/` to `_artifacts/{name}/master-cache/`; copy each agent's `agent.db` via `VACUUM INTO`
10. **`[Collection("Phase4")]` definition** created; Phase 4 tests will use this

---

## 🧪 Testing Requirements

### Phase 3 (post-correctives)
- All 251 existing tests still pass
- 5 new tests (3.33–3.37) added and passing
- Fixes to tests 3.07 and 3.27 done
- Total Phase 3 integration tests: ~39

### Phase 4 Unit/Integration Tests
After Task 8, there should be unit tests in `test/SyncSystem.Tests.Integration/` covering:
- Cache fill and coalescing: see success conditions in `doc/TASK-DETAIL.md` for each task
- DirectHttp engine: `DirectHttp_FullDownload_WritesAllBytes`, `DirectHttp_ResumesFrom50Percent`, `DirectHttp_416Response_ClearsStagingFile`, `DirectHttp_404_ReturnsPermanentFailure`
- ZipExtractVerifier: `Extractor_ValidZip_ExtractsAllFiles`, `Extractor_WrongFileHash_ReturnsFailedForFirstMismatch`, `Extractor_WholeZipHashMismatch_FailsFastBeforeExtraction`
- NetworkFailureMiddleware: `Middleware_DropAction_AbortsConnection`, `Middleware_MatchCount1_RemovesAfterFirstHit`, `Middleware_PatternMatch_OnlyMatchingPathsAffected`

---

## ⚠️ Quality Standards

**Test quality bar (learned from BATCH-05 review):**

- **NOT ACCEPTABLE:** Tests that only check HTTP 200, `Assert.NotNull(obj)`, or counter increments without verifying actual content
- **REQUIRED:** Tests that verify actual values: file content, field values, specific counts, state transitions
- **REQUIRED:** For slice tests: verify all fields (AgentId, SegmentId, LogicalNodeIds, Capabilities, DataSource)
- **REQUIRED:** For cache tests: verify `nasReadCount == 1` after coalescing (not just "all agents Active")
- **REQUIRED:** Negative assertions where spec requires them (e.g., "unaffected agent does NOT receive ConfigUpdate")

**Framework completeness:**
- `SiteConfigEditor` must be fully functional (atomic writes, ModifyAndReloadAsync)
- `PreparedBundles.WithScopeAsync` must correctly register scope fields with master

---

## 📊 Report Requirements

When done, write `.dev/syncer/reports/BATCH-06-REPORT.md` including:

**Q1:** What issues did you encounter during implementation? How were they resolved?

**Q2:** How did you implement the `Drop`-after-N-bytes behavior in the failure injection middleware? What was the tricky part?

**Q3:** What design decisions did you make beyond the spec? What alternatives did you consider?

**Q4:** What edge cases did you discover that weren't mentioned in the spec?

**Q5:** Suggested commit message for this batch.

---

## 📚 Reference Materials

- **Task Details:** `doc/TASK-DETAIL.md` — SYN-P4-001 through SYN-P4-008
- **Phase 4 Design:** `doc/phase4_design.md` — read §2–§6 carefully
- **Phase 4 Test Design:** `doc/phase4_test_design.md` — read §4–§7 carefully
- **Phase 3 Test Design (correctives):** `doc/phase3_test_design.md` — §4.1 (SiteConfigEditor), §4.4 (PreparedBundles.WithScopeAsync), §7.1–7.3 (test patterns)
- **BATCH-05 Review:** `.dev/syncer/reviews/BATCH-05-REVIEW.md` — lists all correctives precisely
- **Architecture:** `doc/sync_system_architecture_v2.md` — §13 (failure injection), §17 (test endpoints)
- **Contracts:** `src/SyncSystem.Contracts/Contracts.cs` — add Phase 4 DTOs here
