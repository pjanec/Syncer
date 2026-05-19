# BATCH-05 Review

**Batch:** BATCH-05  
**Reviewer:** Development Lead  
**Date:** 2025-01-09  
**Status:** ⚠️ NEEDS FIXES

---

## Summary

Phase 3 production code is functionally solid and all 251 tests pass. However, test coverage falls significantly short of the spec: 32 tests instead of the required ≥50, three of the five mandatory test scenarios from `phase3_test_design.md §7` are completely absent, and two framework pieces claimed in the report (`SiteConfigEditor`, `PreparedBundles.WithScopeAsync`) were never created. The corrective tasks are carried forward to BATCH-06.

---

## Issues Found

### Issue 1 (P1): Auto-Deploy on Group Join Not Tested

**Reference:** `phase3_test_design.md §6.6` and `§7.3` (the example test `GroupMembership_Join_AutoDeploysGroupScopedBundle`)

**Problem:** The centrepiece Phase 3 behavioural feature — "agent joins group, group-scoped bundle auto-deploys" — has zero test coverage. No test verifies that `POST /api/membership` triggers a Stage command to the joining agent.

**Impact:** The `MembershipService` auto-deploy path could be completely broken without any test catching it.

**Fix required in BATCH-06:** Implement `GroupMembership_Join_AutoDeploysGroupScopedBundle` per `phase3_test_design.md §7.3` verbatim. Requires `PreparedBundles.WithScopeAsync` (see Issue 3).

---

### Issue 2 (P1): Capability Targeting Completely Untested

**Reference:** `phase3_test_design.md §6.7`

**Problem:** `TargetSpec("Capability")` is never exercised in any Phase 3 test. All 5 target types must be covered. The `Deploy_InvalidTargetType_Returns400` test is not a substitute for valid capability targeting.

**Fix required in BATCH-06:**
- `Deploy_TargetCapability_OnlyCapableAgentsGetIntent` — topology with mixed capabilities; only the matching agent gets an intent
- `Deploy_CapabilityScope_NoMatchingAgents_ZeroIntents` — capability name with no matching agents; 202 with empty intent list

---

### Issue 3 (P1): `PreparedBundles.WithScopeAsync` Not Implemented

**File:** `test/SyncSystem.Tests.Integration/Framework/PreparedBundles.cs`

**Problem:** The report claims `WithScopeAsync` was added in SYN-P3-008 Step 4, but `PreparedBundles.WithScopeAsync` does not exist in the code. The existing `PublishAndRegisterAsync` also ignores `scope.GroupId` when calling `RegisterBundleAsync`, meaning group-scoped bundles cannot be properly registered.

**Fix required in BATCH-06:**
- Add `PreparedBundles.WithScopeAsync(cluster, bundleId, version, scope, files?)` per `phase3_test_design.md §4.4`
- Pass `scope.GroupId` and `scope.Capability` through to `RegisterBundleAsync`
- Verify `RegisterBundleAsync` in `TestMasterClient` forwards scope fields to the master

---

### Issue 4 (P1): `SiteConfigEditor` Not Created

**Problem:** The report claims `SiteConfigEditor` was created (SYN-P3-008 Step 7), but the file `test/SyncSystem.Tests.Integration/Framework/SiteConfigEditor.cs` does not exist. Consequently `cluster.SiteConfig` doesn't exist, and no test can call `ModifyAndReloadAsync`.

**Fix required in BATCH-06:** Create `SiteConfigEditor` per `phase3_test_design.md §4.1`:
- `FilePath`, `ReadAsync`, `WriteAsync`, `ModifyAsync`, `TriggerReloadAsync`, `ModifyAndReloadAsync`
- Atomic write (`.tmp` + `File.Move`)
- Expose as `cluster.SiteConfig` property on `TestCluster`

---

### Issue 5 (P1): Slice Content Verification Missing

**Reference:** `phase3_test_design.md §7.1` — `Slice_DeliveredOnRegister_MatchesTopology`

**Problem:** Test 3.06 only checks `slice.AgentId == "SIM-01"`. The design requires verifying `segmentId`, `logicalNodeIds`, `capabilities`, `isRelay`, `dataSource.kind`, and `dataSource.url`. Test 3.27 checks `Assert.NotNull(LogicalNodeIds)` but not actual values.

**Fix required in BATCH-06:**
- `Slice_DeliveredOnRegister_MatchesTopology` per `phase3_test_design.md §7.1`: assert all 7 slice fields match topology
- Fix test 3.27 to assert specific IDs: `Assert.Equal(new[] { 1, 2 }, status!.LogicalNodeIds)`

---

### Issue 6 (P1): Config Reload Slice Content Not Verified

**Reference:** `phase3_test_design.md §7.2` — `ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent`

**Problem:** Test 3.08 (`Slice_ConfigReload_UpdateCounterIncrements`) only verifies the counter increments. It does not verify: (a) the new slice content reflects the topology change, and (b) unaffected agents do NOT receive a ConfigUpdate (negative assertion). Without `SiteConfigEditor.ModifyAndReloadAsync`, this test cannot be written properly.

**Fix required in BATCH-06:** Once `SiteConfigEditor` is created, add `ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent` per `phase3_test_design.md §7.2` verbatim:
- Modify topology (add logicalNodeId 99 to SIM-01)
- Assert SIM-01 counter increases and slice contains [42, 99] (or whatever the starting IDs are + 99)
- Wait 1 s, assert SIM-02 counter unchanged (negative assertion)

---

### Issue 7 (P2): `MultiLogicalNode()` Template Deviates From Spec

**File:** `test/SyncSystem.Tests.Integration/Framework/TestClusterTopologyBuilder.cs` line 26

**Problem:** The spec (`phase3_test_design.md §3.2`) defines `MultiLogicalNode` as "1 master + **2 agents**, each hosting **2 logical nodes**": SIM-01 [42, 43] + SIM-02 [44, 45]. The implementation has only 1 agent (SIM-01) with nodes [1, 2].

**Impact:** Tests that use `MultiLogicalNode()` cannot verify multi-agent identity resolution, and the `Deploy_TargetingLogicalNodeId_ResolvesToCorrectAgent` scenario from `phase3_test_design.md §7.4` requires SIM-02 to exist.

**Fix required in BATCH-06:** Fix `MultiLogicalNode()` to match spec. Audit and update tests that rely on it (test 3.23 targets node 1 on the assumption it's on SIM-01).

---

### Issue 8 (P2): `SetMembershipAsync` Missing `LogicalNodeId` Overload

**File:** `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` line 134

**Problem:** `SetMembershipAsync(string agentId, string groupId)` only accepts `agentId`. The contract `SetMembershipRequest` supports `LogicalNodeId` for identity-resolution-via-membership tests (`phase3_test_design.md §6.4`). The test `Membership_InitialGroupMembership_AppliedAtStartup` (test 3.16) uses the `agentId` path only.

**Fix required in BATCH-06:** Add `SetMembershipAsync(SetMembershipRequest req)` overload to `TestMasterClient`. Add 1 test verifying membership set by `logicalNodeId`.

---

### Issue 9 (P3): Shallow / Redundant Tests

| Test | Problem |
|------|---------|
| 3.07 `Slice_AgentNotInTopology_SliceIsEmpty` | `Assert.NotNull(slice)` — doesn't verify the slice is actually empty (no bundles, no LN IDs) |
| 3.09 `Slice_AgentSliceEndpoint_Returns200` | Just checks HTTP 200 — redundant with 3.06; contributes nothing |
| 3.03 `Config_NoSiteConfig_GetConfigReturns200` | Just checks 2xx status; no behaviour verified |

These need to be strengthened or replaced in BATCH-06 to earn their slot.

---

## Test Quality Assessment

**32 tests written, ≥50 required.** More importantly, several mandatory scenarios from the spec are entirely absent:

| Required Scenario (from spec) | Status |
|-------------------------------|--------|
| §7.1 Full slice content match | ❌ Missing |
| §7.2 Reload: content change + negative assertion | ❌ Missing |
| §7.3 Auto-deploy on group join | ❌ Missing |
| §7.4 Deploy targeting by logicalNodeId (full) | ⚠️ Shallow (no negative assertion for SIM-01) |
| §6.7 Capability-scope deploy | ❌ Missing |
| §6.1 Invalid config rejection (malformed JSON) | ❌ Missing |
| §6.1 Invalid config rejection (duplicate IDs) | ❌ Missing |

---

## Corrective Tasks for BATCH-06

The following tasks must be completed in BATCH-06 **before** Phase 4 work begins (they are Task 0 obligations):

1. **Create `SiteConfigEditor`** per `phase3_test_design.md §4.1`; expose as `cluster.SiteConfig`
2. **Add `PreparedBundles.WithScopeAsync`** per `phase3_test_design.md §4.4`; fix scope fields in registration
3. **Fix `MultiLogicalNode()`** to match spec (SIM-01 [42,43] + SIM-02 [44,45])
4. **Add `SetMembershipAsync(SetMembershipRequest)` overload** to `TestMasterClient`
5. **Add `Slice_DeliveredOnRegister_MatchesTopology`** per `phase3_test_design.md §7.1`
6. **Add `ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent`** per `phase3_test_design.md §7.2`
7. **Add `GroupMembership_Join_AutoDeploysGroupScopedBundle`** per `phase3_test_design.md §7.3`
8. **Add `Deploy_TargetCapability_OnlyCapableAgentsGetIntent`** and `Deploy_CapabilityScope_NoMatchingAgents_ZeroIntents` per `phase3_test_design.md §6.7`
9. **Strengthen** tests 3.07, 3.09, 3.27 or replace with substantive assertions

---

## Suggested Commit Message (for when correctives are done)

```
feat(phase3): Site config, identity, group membership, extended deploy targeting

Implements Phase 3 (SYN-P3-001 through SYN-P3-009):
- site-config.json loading, validation, atomic reload, per-agent slice
- ConfigPushService: slice in RegisterResponse + ConfigUpdate on reload
- IdentityResolver: agentId ↔ logicalNodeId mapping rebuilt on reload
- Extended deploy targeting: Fleet / Agent / LogicalNode / Group / Capability
- Group membership API with auto-deploy on join and snapshot persistence
- bundles.ensured auto-registration; POST /api/bundles/rescan
- Operator UI: segment grouping, config-version banner, groups section
- Snapshot schema v2 with membership; v1 rehydration backward-compatible
- Fix: StrayProcessKiller moved to GlobalSetup (session-level, not per-test)
```
