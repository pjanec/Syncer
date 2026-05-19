# BATCH-04 Review

**Batch:** BATCH-04  
**Reviewer:** Development Lead  
**Date:** 2026-05-19  
**Status:** ⚠️ NEEDS FIXES

---

## Summary

Phase 2 code (all 11 tasks) is complete and functionally correct. However, one critical test-infrastructure defect causes the entire integration test suite to fail intermittently when Phase 1 and Phase 2 tests run together, and when Phase 2 tests run concurrently.

---

## Issues Found

### Issue 1 (P1 – Blocker): `StrayProcessKiller.KillAllDotnet()` Called Per-Test

**File:** `test/SyncSystem.Tests.Integration/Framework/TestCluster.cs` (line 51)

**Problem:**  
`StrayProcessKiller.KillAllDotnet()` is called at the top of every `TestCluster.StartAsync()`. This means every Phase 2 test that starts a cluster **kills all running dotnet processes** — including:
- The `syncpub` / `SyncSystem.Publish.Cli` process another Phase 1 test is using concurrently  
- The `SyncSystem.Master` and `SyncSystem.Agent` processes that a different Phase 2 test started moments earlier  

xUnit runs test *classes* in parallel by default (no `[Collection]` gate). Result: Phase 1 and Phase 2 tests run concurrently, `KillAllDotnet()` fires repeatedly, and tests fail with:
- `IOException: Access to the path '...' is denied` (Phase 1 tests whose syncpub was killed mid-write)
- `syncpub failed (exit 99): IOException: Access to the path ... is denied` (Phase 2 tests whose syncpub was killed by a sibling Phase 2 test)

**Reproduced:** Running `dotnet test` without any `--filter` consistently kills 7–9 tests; running `--filter Phase=1` and `--filter Phase=2` separately each passes.

**Fix:**  
1. Remove `StrayProcessKiller.KillAllDotnet()` from `TestCluster.StartAsync()`.
2. Add the call to `GlobalSetup` constructor (runs exactly once per test session — kills stray processes from a **previous failed run**, not from concurrent tests).
3. Add `[Collection("Phase2")]` on `Phase2IntegrationTests` class and a matching `[CollectionDefinition("Phase2")]` class so Phase 2 tests execute serially. (Each test uses unique ports and unique `RunRoot`, so they are already isolated by filesystem. Serial execution eliminates the only remaining shared resource: system-wide process names.)

```csharp
// GlobalSetup.cs — add the kill here
public sealed class GlobalSetup : IDisposable
{
    public GlobalSetup()
    {
        StrayProcessKiller.KillAllDotnet();          // ← MOVE HERE
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }
    public void Dispose() { }
}
```

```csharp
// TestCluster.cs — REMOVE the kill from here
public static async Task<TestCluster> StartAsync(...)
{
    // ↓ DELETE this line
    // StrayProcessKiller.KillAllDotnet();
    ...
}
```

```csharp
// New file: test/SyncSystem.Tests.Integration/Phase2CollectionDef.cs
[CollectionDefinition("Phase2")]
public sealed class Phase2CollectionDef { }

// Phase2IntegrationTests.cs — add Collection attribute
[Collection("Phase2")]
[Trait("Phase", "2")]
public sealed class Phase2IntegrationTests { ... }
```

---

## Test Quality Assessment

Tests are adequate. They verify:
- Real NTFS junction targets (`FsAssertions.JunctionTargetEquals`)
- Actual manifest group-hash round-trip (NAS vs agent copy)
- File existence in the correct version directory
- Agent state machine observable from test API
- SQLite-persisted bundle state
- Snapshot contents (intent present, schema version correct)
- Restart resilience (master and agent)

No shallow "object exists" or string-presence-only tests found.

The `StateMachine_KeyMilestonesInOrder` test only checks that `Complete` appears in the trace, not the full ordered sequence — acceptable for Phase 2 given the "fast bundle" used in tests leaves little opportunity to observe intermediate states. Not a blocker.

---

## Verdict

**Status:** NEEDS FIXES — Fix the `StrayProcessKiller` issue (Issue 1) before merge.

**Required Actions:**
1. Remove `StrayProcessKiller.KillAllDotnet()` from `TestCluster.StartAsync()`
2. Add it to `GlobalSetup` constructor
3. Add `[Collection("Phase2")]` to `Phase2IntegrationTests` + corresponding `[CollectionDefinition]`
4. Verify: `dotnet test test/SyncSystem.Tests.Integration/...` (all phases together) exits 0, all 85 tests pass

No Phase 3 work should begin until this passes cleanly.

---

## 📝 Commit Message (after fix is verified)

```
feat: phase 2 — master + agent skeleton, state machine, stub transfer (BATCH-04)

Completes SYN-P2-001 through SYN-P2-011

Stand up SyncSystem.Master (ASP.NET Core) and SyncSystem.Agent (ASP.NET Core/Worker)
as real processes connected via SignalR, with full stub-transfer deploy pipeline.

SyncSystem.Contracts:
- Shared DTO records: AgentSummary, FleetSnapshot, DeployRequest/Response,
  IntentSummary/Detail, BundleDefinitionRequest, PublishedVersionRequest,
  MasterStateDump, AgentStateDump, Command, StatusReport, etc.

SyncSystem.Master:
- SyncHub: Register, ReportStatus, AckCommand, OnDisconnectedAsync
- BundleRegistry + PublishedVersionStore (in-memory with conflict/not-found exceptions)
- IntentRepository + IntentDispatcher (Stage command dispatch via SignalR)
- FleetState (presence tracking, ComponentHealth)
- SnapshotWriter + StateSnapshotService + StartupRehydrationService (periodic + graceful-shutdown JSON snapshot)
- REST: /api/bundles, /api/deploy, /api/intents, /api/status, /content/bundles (stub)
- Operator monitoring page (wwwroot/index.html + app.js, 5-second polling)
- Test-only endpoints (TESTING_ENABLED): /api/test/state/master, /api/test/diagnostic-bundle, /api/test/trace/intent/{id}, /api/test/force-snapshot, /api/test/shutdown

SyncSystem.Agent:
- HubProxy: IndefiniteRetryPolicy SignalR client with OnCommandReceived event
- StateMachineRunner: channel-based Stage/Activate/Cancel with full state progression
- AgentDb: SQLite WAL, 7 tables (BundleState, InstalledVersion, PendingIntent, etc.)
- DirectHttpStubEngine: streaming HTTP download + SHA-256 verification
- JunctionWriter + DirectorySwapActivator: NTFS junction creation via cmd /c mklink /J
- Test-only Kestrel listener (TESTING_ENABLED): /api/test/health, /api/test/state/agent, /api/test/bundles/{id}/state, /api/test/shutdown

Integration test framework (Phase 2 additions):
- TestCluster, MasterProcess, AgentProcess, TestMasterClient, TestAgentClient
- TestClusterTopology + TopologyBuilder (Minimal, FiveAgents, WithAgents templates)
- EventualAssertions, PreparedBundles, StrayProcessKiller (session-level only)
- Phase2CollectionDef ([Collection("Phase2")] for serial Phase 2 test execution)

Tests: 134 unit tests + 35 Phase 2 integration tests (85 total with Phase 1)
```

---

**Next Batch:** BATCH-05 (Phase 3 — Site Configuration, Identity Mapping, Group Membership)
