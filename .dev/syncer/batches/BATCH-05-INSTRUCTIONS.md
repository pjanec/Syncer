# BATCH-05: Phase 3 — Site Configuration, Identity Mapping, Group Membership

**Batch Number:** BATCH-05  
**Tasks:** P1 Fix (test infra), SYN-P3-001 through SYN-P3-009  
**Phase:** 3 — Site Configuration, Identity Mapping, Group Membership  
**Estimated Effort:** 20–25 hours  
**Priority:** HIGH  
**Dependencies:** BATCH-04 (Phase 2 complete, 85 tests passing after fix)

---

## 📋 Onboarding & Workflow

### Developer Instructions

This batch has two goals:
1. **Fix a P1 test infrastructure bug** (first task — do this before any Phase 3 work)
2. **Implement Phase 3 in full** — site config, two-tier identity, group membership, operator UI topology view, test framework extensions, and Phase 3 integration tests

### Required Reading (IN ORDER)
1. **Workflow Guide:** `.github/skills/developer/SKILL.md`
2. **BATCH-04 Review:** `.dev/syncer/reviews/BATCH-04-REVIEW.md` — understand the P1 fix required
3. **Phase 3 Design:** `doc/phase3_design.md` — full implementation specification
4. **Phase 3 Test Design:** `doc/phase3_test_design.md` — full test specification
5. **Task Details (P3):** `doc/TASK-DETAIL.md` lines for SYN-P3-001 through SYN-P3-009

### Source Code Location
- **Master:** `src/SyncSystem.Master/`
- **Agent:** `src/SyncSystem.Agent/`
- **Contracts:** `src/SyncSystem.Contracts/Contracts.cs`
- **Integration Tests:** `test/SyncSystem.Tests.Integration/`
- **Test Framework:** `test/SyncSystem.Tests.Integration/Framework/`
- **Design Docs:** `doc/`

### Report Submission
**When done, submit your report to:**  
`.dev/syncer/reports/BATCH-05-REPORT.md`

**If you have questions, create:**  
`.dev/syncer/questions/BATCH-05-QUESTIONS.md`

---

## 🔄 MANDATORY WORKFLOW: Test-Driven Task Progression

**CRITICAL: You MUST complete tasks in sequence with ALL tests passing after each step:**

1. **Task 0 (Fix):** Fix StrayProcessKiller → run `dotnet test` (all phases) → **ALL 85 tests pass** ✅
2. **Tasks 1–6 (Phase 3 core):** Implement each task → **Phase 1+2 tests still pass** ✅
3. **Task 7 (UI):** Update operator page
4. **Task 8 (Framework):** Add test framework Phase 3 extensions
5. **Task 9 (Tests):** Write all Phase 3 integration tests → **ALL tests pass including Phase 3** ✅

**DO NOT** move to the next task until:
- ✅ Current task implementation complete
- ✅ ALL previously passing tests still pass (no regression)
- ✅ For tasks 8 and 9: all new Phase 3 tests also pass

**DO NOT STOP AND ASK for permission to run tests, fix failures, or proceed with obvious next steps. Complete the entire batch, all tests passing, then write the report.**

---

## Context

Phase 2 delivered two running processes (master + agent) with stub HTTP transfer. Phase 3 introduces declarative topology: a `site-config.json` that describes agents, segments, logical nodes, capabilities, and ensured bundles. This powers:
- Identity resolution (logical node ID → agent ID)
- Capability/group-scoped deploy targeting
- Group membership with auto-deploy
- Config push to affected agents on reload

The Phase 2 code is fully implemented. BATCH-04 has one known P1 test infrastructure bug that must be fixed first.

**Related Tasks (Phase 3):**
- [SYN-P3-001](../../../doc/TASK-DETAIL.md#syn-p3-001-site-config-schema-and-loading) — Site-Config Schema and Loading
- [SYN-P3-002](../../../doc/TASK-DETAIL.md#syn-p3-002-per-agent-slice-computation-and-configupdate-push) — Per-Agent Slice Computation and ConfigUpdate Push
- [SYN-P3-003](../../../doc/TASK-DETAIL.md#syn-p3-003-two-tier-identity-mapping) — Two-Tier Identity Mapping
- [SYN-P3-004](../../../doc/TASK-DETAIL.md#syn-p3-004-extended-deploy-targeting) — Extended Deploy Targeting
- [SYN-P3-005](../../../doc/TASK-DETAIL.md#syn-p3-005-group-membership) — Group Membership
- [SYN-P3-006](../../../doc/TASK-DETAIL.md#syn-p3-006-bundlesensured-mechanism) — `bundles.ensured` Mechanism
- [SYN-P3-007](../../../doc/TASK-DETAIL.md#syn-p3-007-operator-ui-topology-view) — Operator UI Topology View
- [SYN-P3-008](../../../doc/TASK-DETAIL.md#syn-p3-008-test-framework-phase-3-additions) — Test Framework Phase 3 Additions
- [SYN-P3-009](../../../doc/TASK-DETAIL.md#syn-p3-009-phase-3-integration-tests) — Phase 3 Integration Tests

---

## 🎯 Batch Objectives

- Fix the test parallelism bug (P1 from BATCH-04 review)  
- Implement complete Phase 3 feature set  
- All 85 existing tests continue to pass + 40+ Phase 3 integration tests added

---

## ✅ Tasks

### Task 0 (Corrective): Fix StrayProcessKiller Test Parallelism Bug

**Files to change:**
- `test/SyncSystem.Tests.Integration/Framework/TestCluster.cs` — REMOVE one line
- `test/SyncSystem.Tests.Integration/GlobalSetup.cs` — ADD one line
- `test/SyncSystem.Tests.Integration/Phase2CollectionDef.cs` — CREATE new file
- `test/SyncSystem.Tests.Integration/Phase2IntegrationTests.cs` — ADD `[Collection]` attribute

**Problem:** `StrayProcessKiller.KillAllDotnet()` is called in `TestCluster.StartAsync()` (line 51). This fires once per Phase 2 test, killing processes owned by other parallel tests: Phase 1's `syncpub` subprocess and other Phase 2 cluster processes. Tests fail with `IOException: Access to the path ... is denied`.

**Fix (exact changes):**

1. In `GlobalSetup.cs` constructor, add `StrayProcessKiller.KillAllDotnet();` **before** the artifact cleanup line so it runs once at session start.

2. In `TestCluster.cs` `StartAsync`, **delete** the line `StrayProcessKiller.KillAllDotnet();`

3. Create `test/SyncSystem.Tests.Integration/Phase2CollectionDef.cs`:
```csharp
using Xunit;

namespace SyncSystem.Tests.Integration;

[CollectionDefinition("Phase2")]
public sealed class Phase2CollectionDef { }
```

4. On `Phase2IntegrationTests` class, add `[Collection("Phase2")]`:
```csharp
[Collection("Phase2")]
[Trait("Phase", "2")]
public sealed class Phase2IntegrationTests
```

**Verify:** After the fix, run:
```powershell
cd d:\Work\Syncer
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug
```
All 85 tests must pass across at least 2 consecutive runs.

---

### Task 1: Site-Config Schema and Loading (SYN-P3-001)

**Design Reference:** `doc/phase3_design.md` §2.1–§2.9, §6, §7.1, §7.2  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-001-site-config-schema-and-loading

Read the full task detail entry (it is very precise). Key deliverables:

- New DTO records in `src/SyncSystem.Contracts/Contracts.cs`: `SiteConfig`, `SiteConfigTopology`, `SiteConfigAgent`, `SiteConfigSegment`, `SiteConfigMaster`, `SiteConfigNas`, `BundleEnsuredEntry`, `CategoryDefault`, `SiteConfigOperational`, `AgentSlice`
- `SiteConfigValidator` in `src/SyncSystem.Master/Services/`
- `SiteConfigSerializer` (UTF-8 deserialize/serialize with structured error on malformed JSON)
- `ISiteConfigStore` interface + `SiteConfigStore` implementation (atomic swap, `Changed` event)
- `POST /api/config/reload` and `GET /api/config` endpoints
- Master snapshot schema bumped to `schemaVersion: 2`; migration from v1 reads absent `membership` as empty
- Agent `agent.json` reduced to 4 fields: `AgentId`, `MasterUrl`, `DataRoot`, `AppDataRoot`
- Startup: fail with structured error + non-zero exit if config present but invalid; warn + continue if file absent

**Validation path (`Paths.SiteConfigPath`):** configured via `appsettings.json`, default `{DataRoot}/../config/site-config.json`.

---

### Task 2: Per-Agent Slice Computation and ConfigUpdate Push (SYN-P3-002)

**Design Reference:** `doc/phase3_design.md` §2.8, §2.9, §5.1, §5.2, §10.1, §10.4, §10.5, §10.6  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-002-per-agent-slice-computation-and-configupdate-push

Key deliverables:
- `AgentSlice` record in `SyncSystem.Contracts` (full schema from design §2.8)
- `SiteConfigStore.ComputeSlice(string agentId)` — returns `AgentSlice.Empty` if agent not in topology
- `SiteConfigDiff` computation in `ReloadAsync` — only changed slices trigger push
- `ConfigPushService : BackgroundService` — subscribes to `ISiteConfigStore.Changed`, sends `ConfigUpdate` via `IHubContext<SyncHub>` to affected online agents only
- `RegisterResponse` gains `AgentSlice Slice` field; `SyncHub.Register` populates it
- Agent `HubProxy`: adds `ConfigUpdate` handler calling `_sliceManager.ApplyAsync`
- `AgentSliceManager`: loads from `agent-config-cache.json` at startup, writes atomically on update, upserts `AgentSlice` SQLite row
- `StatusReport` gains `string? AppliedConfigVersion` field
- Agent test API `/api/test/state/agent` extended: `slice`, `configUpdatesReceived`, `lastConfigUpdateAt`
- Agent test API `/api/test/state/agent/slice` sub-endpoint

---

### Task 3: Two-Tier Identity Mapping (SYN-P3-003)

**Design Reference:** `doc/phase3_design.md` §3.1–§3.3, §10.2  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-003-two-tier-identity-mapping

Key deliverables:
- `IIdentityResolver` interface: `ResolveAgentId(int logicalNodeId)`, `GetLogicalNodes(string agentId)`, `ResolveTarget(DeployTarget)`
- `IdentityResolver : IIdentityResolver` — inverse map rebuilt on `ISiteConfigStore.Changed`
- `AgentResolutionResult` discriminated union: `Success`, `NotFound`, `BadRequest`, `EmptySet`
- `GET /api/status` agent objects extended: `logicalNodeIds`, `capabilities`, `segmentId`, `currentGroupId`, `appliedConfigVersion`
- `POST /api/membership` extended: accepts `logicalNodeId` as alternative identifier

---

### Task 4: Extended Deploy Targeting (SYN-P3-004)

**Design Reference:** `doc/phase3_design.md` §8, §2.5, §3.3, §6, §10.2  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-004-extended-deploy-targeting

Key deliverables:
- `DeployTarget` extended record with type-specific fields for all 5 target types
- `IdentityResolver.ResolveTarget` for all 5 types (Fleet/Agent/LogicalNode/Group/Capability)
- `POST /api/deploy` handler wired to `ResolveTarget`: HTTP 404 on `NotFound`, HTTP 400 on `BadRequest`, HTTP 202 with `intentCount: 0` on `EmptySet`
- Sub-intent traceability fields: `appliesToLogicalNodes`, `appliesToGroup`, `appliesToCapability`
- `GET /api/intents/{id}` includes `target` and `resolvedAgentIds`

---

### Task 5: Group Membership (SYN-P3-005)

**Design Reference:** `doc/phase3_design.md` §4.1–§4.4, §6, §7.1, §10.3  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-005-group-membership

Key deliverables:
- `IFleetState` extended: `SetCurrentGroup`, `GetCurrentGroup`, `GetAgentsInGroup`, `GetAllMemberships`; per-agent `SemaphoreSlim` lock
- `MembershipService`: resolve identity, lock, set group, auto-deploy logic, mark snapshot dirty
- Auto-deploy: for each Group-scoped bundle where `defaultScope.groupId == newGroupId`, get latest version, skip if already active, else create `Intent`
- `POST /api/membership`, `GET /api/membership/agents`, `GET /api/groups` endpoints
- Snapshot `membership[]` with `since` timestamp; rehydrated on master restart

---

### Task 6: `bundles.ensured` Mechanism (SYN-P3-006)

**Design Reference:** `doc/phase3_design.md` §2.5, §2.7, §6, §10.1  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-006-bundlesensured-mechanism

Key deliverables:
- `SiteConfigStore.ApplyEnsuredAsync`: auto-register absent bundles; warn on shape mismatch; no-op on identical
- `BundleDefinitionComparer.ShapeEqual` comparing: `bundleId`, `dataCategory`, `defaultScope.type`, `activationMode`, `retentionCount`, `staleAfter`, `chunkSize`
- `POST /api/bundles/rescan`: scans `{NasRoot}/bundles/` for `latest.json`, updates registry; idempotent; invoked at master startup
- `BundleScopeSpec` record in `SyncSystem.Contracts`; `defaultScope` field added to bundle records; `GET /api/bundles/{id}` includes `defaultScope` and `requiredForSession`

---

### Task 7: Operator UI Topology View (SYN-P3-007)

**Design Reference:** `doc/phase3_design.md` §9.1, §9.2  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-007-operator-ui-topology-view

Key deliverables (see task detail for full column list and CSS requirements):
- `wwwroot/index.html`: updated `<thead>` with columns `Agent`, `Presence`, `Last Seen`, `Segment`, `Logical Nodes`, `Capabilities`, `Group`, `Config Ver`, `Bundles`; segment header rows; Groups section; config-version banner
- `wwwroot/app.js`: `refresh()` makes 5 parallel fetches (`Promise.all`); groups agents by `segmentId`; renders per-segment headers; applies `config-stale` CSS class when `appliedConfigVersion !== configVersion`
- CSS additions: `.segment-header`, `.segment-unassigned`, `.agent-row`, `.config-stale`

---

### Task 8: Test Framework Phase 3 Additions (SYN-P3-008)

**Design Reference:** `doc/phase3_test_design.md` §3–§4, §8, §9.1, §10  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-008-test-framework-phase-3-additions

Key deliverables:
- `TopologyBuilder.WithAgent` gains `int[]? logicalNodes`, `string[]? capabilities` parameters
- `TopologyBuilder.WithSegment(segmentId, relayAgentId)` and `WithInitialGroupMembership(agentId, groupId)` methods
- `TestClusterTopology` record extended with segments, logical node assignments, capabilities, initial memberships
- `TestClusterTopologyBuilder.MultiLogicalNode()` template: `SIM-01` (`[42, 43]`) + `SIM-02` (`[44, 45]`) in `master-segment`
- `SiteConfigBuilder` static class: `Render(topo)`, `WriteToFile(topo, path)`
- `TestCluster.StartAsync` updated: writes `site-config.json` before master launch, sets `Paths.SiteConfigPath` in master config, applies initial memberships after cluster online
- `SiteConfigEditor` with `FilePath`, `ReadAsync`, `WriteAsync`, `ModifyAsync`, `TriggerReloadAsync`, `ModifyAndReloadAsync`; accessible as `cluster.SiteConfig`
- `TestMasterClient` Phase 3 methods: `ReloadConfigAsync`, `SetMembershipAsync`, `GetMembershipForGroupAsync`, `RescanBundlesAsync`, `GetBundleAsync`
- `TestAgentClient.GetSliceAsync`
- `PreparedBundles.WithScopeAsync(cluster, bundleId, version, scope, files?)` + `BundleScopeSpec` record
- `CapturedConfigUpdates` backed by polling `configUpdatesReceived` counter
- Failure-capture hook: copies `site-config.json` to artifacts directory on test failure
- Diagnostic bundle extended: `siteConfig`, per-agent `slice`, `configUpdatesReceived`
- `scripts/run-tests.ps1` updated for `-Phase 3` and `-Phase 1-3`
- `.github/workflows/phase3-tests.yml`: `windows-latest`, 15-minute timeout, stray-process-kill step, `run-tests.ps1 -Phase 1-3`, upload `.trx` always, `_artifacts/` on failure

**Important:** Create a `[Collection("Phase3")]` xUnit collection definition for `Phase3IntegrationTests` (same pattern as Phase 2).

---

### Task 9: Phase 3 Integration Tests (SYN-P3-009)

**Design Reference:** `doc/phase3_design.md` §1.3, §2.4, §2.5, §2.6, §2.9, §3.3, §4.3, §8, §11  
**Test Design Reference:** `doc/phase3_test_design.md` §6.1–§6.9, §7.1–§7.5  
**Task Detail:** `doc/TASK-DETAIL.md` #syn-p3-009-phase-3-integration-tests

Read `doc/phase3_test_design.md` §6 and §7 **completely** before writing tests. The test design gives exact test names, assertion patterns (with code), and specifies which assertions are negative (e.g., unaffected agent must NOT receive a ConfigUpdate — verified with `Task.Delay(1000)` + counter check).

All test methods must be `[Trait("Phase", "3")]` and in a `[Collection("Phase3")]` class.

**Required test groups** (see task detail for full list):
- Site config loading (7 tests including `ClusterStartupException` pattern)
- Slice push on register (4 tests)  
- Slice push on config reload (6 tests including negative assertion for unaffected agent)
- Identity resolution (5 tests)
- Group membership (6 tests)
- Auto-deploy on group join (5 tests)
- Fleet/Capability/Group scope (5 tests)
- `requiredForSession` flag (3 tests)
- Multi-logical-node (3 tests)
- `bundles.ensured` (4 tests)
- Restart resilience (2 tests)

**Minimum: 50 tests total. Each test must verify actual behavior, not just API response codes.**

For `ClusterStartupException` tests (invalid config causing master not to start), `TestCluster.StartAsync` should throw `ClusterStartupException` — implement this exception type in the test framework if it doesn't exist, and catch master startup failure in `MasterProcess.StartAsync` to throw it.

---

## 🧪 Testing Requirements

- All 85 previously passing tests (Phase 1 + Phase 2) must still pass after all changes
- `dotnet test --filter Phase=3` selects ≥50 new tests, all passing
- Run `dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug` (all phases together) — must pass
- At least 2 consecutive all-phases runs pass without any flaky tests

---

## ⚠️ Quality Standards

**❗ TEST QUALITY EXPECTATIONS**
- **NOT ACCEPTABLE:** Tests that only verify `response.StatusCode == 200`
- **NOT ACCEPTABLE:** Tests that only check a field is non-null
- **REQUIRED:** `Slice_DeliveredOnRegister_MatchesTopology` must assert `AgentId`, `SegmentId`, `LogicalNodeIds`, `Capabilities`, `DataSource.Kind`, `DataSource.Url` — all fields
- **REQUIRED:** ConfigUpdate tests must verify the `configUpdatesReceived` counter and `GetSliceAsync()` content — not just that `ModifyAndReloadAsync` returned HTTP 200
- **REQUIRED:** Identity resolution tests must verify the correct agent reaches `Active` AND the other agent remains untouched
- **REQUIRED:** Auto-deploy tests must use `EventuallyAsync` to observe the agent reaching `Active`, not just that `triggeredIntents` is non-empty

**❗ REPORT QUALITY EXPECTATIONS**
- **REQUIRED:** Document any design ambiguities encountered and how you resolved them
- **REQUIRED:** List any trade-offs in the slice computation or config diff algorithm
- **REQUIRED:** Note any edge cases discovered during implementation
- **REQUIRED:** Provide your suggested commit message

---

## 📊 Report Requirements

Create `.dev/syncer/reports/BATCH-05-REPORT.md` with:

**Q1:** What issues did you encounter during implementation? How did you resolve them?

**Q2:** What was the hardest part of Phase 3 to get right? What alternatives did you consider?

**Q3:** Are there any edge cases in the config diff / slice computation that could cause problems in later phases?

**Q4:** What design decisions did you make beyond the spec? Why?

**Q5:** Suggested commit message for BATCH-05.

---

## 🎯 Success Criteria

This batch is DONE when:
- [ ] **Task 0:** `StrayProcessKiller.KillAllDotnet()` removed from `TestCluster.StartAsync`, added to `GlobalSetup`, `[Collection("Phase2")]` added
- [ ] **Task 0 verified:** All 85 tests pass in at least 2 consecutive `dotnet test` runs (no filter)
- [ ] **SYN-P3-001:** `POST /api/config/reload` and `GET /api/config` work; invalid config returns HTTP 400; absent config starts master with empty topology
- [ ] **SYN-P3-002:** `RegisterResponse` contains slice; `ConfigUpdate` sent only to affected agents on reload; no-op reload sends zero updates
- [ ] **SYN-P3-003:** `GET /api/status` includes `logicalNodeIds`, `capabilities`, `segmentId`; `POST /api/membership` accepts `logicalNodeId`
- [ ] **SYN-P3-004:** All 5 target types work; Fleet excludes master/relay; Capability/Group with 0 matches returns HTTP 202 `intentCount: 0`
- [ ] **SYN-P3-005:** Group membership stored, queried, snapshotted; auto-deploy on group join works
- [ ] **SYN-P3-006:** `bundles.ensured[]` auto-registers on reload; shape mismatch warns, does not overwrite; `POST /api/bundles/rescan` works
- [ ] **SYN-P3-007:** Operator page shows segments, logical nodes, capabilities, groups, config version banner, `config-stale` class
- [ ] **SYN-P3-008:** Test framework extended; `TestCluster.StartAsync` writes `site-config.json`; `cluster.SiteConfig` (SiteConfigEditor) works
- [ ] **SYN-P3-009:** ≥50 Phase 3 integration tests, all passing
- [ ] **All tests pass:** `dotnet test test\SyncSystem.Tests.Integration\...` exits 0 (all phases combined, 2 consecutive runs)
- [ ] **Report submitted**

---

## 📚 Reference Materials

- **Task Details:** `doc/TASK-DETAIL.md` — SYN-P3-001 through SYN-P3-009
- **Phase 3 Design:** `doc/phase3_design.md` — all sections
- **Phase 3 Test Design:** `doc/phase3_test_design.md` — all sections including §7 assertion patterns with full code
- **BATCH-04 Review:** `.dev/syncer/reviews/BATCH-04-REVIEW.md`
- **Existing Master Code:** `src/SyncSystem.Master/`
- **Existing Agent Code:** `src/SyncSystem.Agent/`
- **Existing Test Framework:** `test/SyncSystem.Tests.Integration/Framework/`
