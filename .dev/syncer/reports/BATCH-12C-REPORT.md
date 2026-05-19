# BATCH-12C Report — Phase 8 Corrective Batch

**Batch**: BATCH-12C  
**Phase**: 8 (Recording Session Lifecycle)  
**Status**: ✅ Complete — All tests passing  
**Date**: 2025-07-25

---

## Summary

BATCH-12C was a corrective batch targeting failures in the Phase 8 integration test suite. The batch started with 10/27 tests passing and resolved all failures through four targeted fixes, ending with 27/27 tests passing and no regression in Phases 4–7.

---

## Test Results

| Phase | Before | After |
|-------|--------|-------|
| Phase 8 | 10/27 ❌ | 27/27 ✅ |
| Phase 4 (regression) | — | 73/73 ✅ |
| Phase 5 (regression) | — | 73/73 ✅ |
| Phase 6 (regression) | — | 73/73 ✅ |
| Phase 7 (regression) | — | 73/73 ✅ |

---

## Root Causes & Fixes

### Fix 1 — Finalize endpoint returning HTTP 400 (17 tests affected)

**Root Cause**: In ASP.NET Core Minimal API, a `[FromQuery] bool force` parameter without a default value combined with an optional `[FromBody]` parameter caused the framework to reject requests with HTTP 400 when no body was sent.

**Fix**: Rewrote the `POST /api/sessions/{sessionId}/finalize` endpoint in `RecordingsEndpoints.cs` to use the `HttpRequest` parameter directly, reading `force` from `request.Query` and body from `request.ReadFromJsonAsync`.

**File**: `src/SyncSystem.Master/Endpoints/RecordingsEndpoints.cs`

---

### Fix 2 — Replay returns 404 for NAS-seeded sessions (2 tests affected)

**Root Cause**: `SessionRepository.GetAsync` only checked the in-memory cache. Sessions seeded directly to NAS (via `SeedSessionOnNasAsync` in tests) were never placed in the cache, causing replay requests to return 404.

**Fix**: Added a NAS lazy-load fallback in `SessionRepository.GetAsync` — when the session is not found in cache, it attempts to load `_session.json` from the NAS recordings directory.

**File**: `src/SyncSystem.Master/Services/SessionService.cs`

---

### Fix 3 — Agent fails to extract replayed recording (2 tests affected)

**Root Cause**: `PreparedSessions.SeedSessionOnNasAsync` wrote raw random bytes as `{logicalNodeId}.zip`. When the agent downloaded this "zip" and called `ZipFile.ExtractToDirectory`, it threw an `InvalidDataException` because the bytes were not a valid zip archive.

**Fix**: Changed `SeedSessionOnNasAsync` to use `ZipArchive` (from `System.IO.Compression`) to wrap the node's content bytes inside a real zip entry, producing a valid zip archive on disk.

**File**: `test/SyncSystem.Tests.Integration/Framework/PreparedSessions.cs`

---

### Fix 4 — GC trigger endpoint returning HTTP 415 (2 tests affected)

**Root Cause**: The `/api/test/recording/gc` Minimal API endpoint declared `RecordingGarbageCollector` as a parameter. Because `AddHostedService<RecordingGarbageCollector>()` only registers the service as `IHostedService` (not by concrete type), ASP.NET Core could not find it in the DI container and fell back to treating it as a request body parameter. With no body sent, the framework returned HTTP 415 Unsupported Media Type.

**Fix**: Changed the endpoint to use `HttpContext ctx` (always available as a special Minimal API parameter) and resolve the GC via `ctx.RequestServices.GetServices<IHostedService>().OfType<RecordingGarbageCollector>()`.

**File**: `src/SyncSystem.Agent/TestEndpoints.cs`

---

## Complete File Change List

### Production Code

| File | Change |
|------|--------|
| `src/SyncSystem.Master/Models/Models.cs` | `SessionStatus` enum: `Pending, Complete, Partial, Deleted`; `RecordingSession` extended with `FinalizedAt`, `ExpectedNodes`, `ParticipatingNodes`, `MissingNodes`, `UploadIntents` |
| `src/SyncSystem.Master/Services/SessionService.cs` | `FinalizeResult` record; `ISessionService` interface update; `Pending` initial status; new `FinalizeAsync` logic; `JsonStringEnumConverter`; NAS lazy-load fallback in `GetAsync` |
| `src/SyncSystem.Master/Services/StartupRehydrationService.cs` | Fallback session status changed from `Active` to `Pending` |
| `src/SyncSystem.Master/Endpoints/RecordingsEndpoints.cs` | Finalize endpoint rewritten to use `HttpRequest`; GET sessions status filter; `FinalizeSessionBody` record |
| `src/SyncSystem.Agent/TestEndpoints.cs` | GC trigger endpoint added; DI binding fixed to use `HttpContext.RequestServices`; added `using Microsoft.Extensions.DependencyInjection` |

### Test Infrastructure

| File | Change |
|------|--------|
| `test/SyncSystem.Tests.Integration/Framework/RecordingDtos.cs` | `FinalizeResult` and `FinalizeSessionRequest` DTOs added |
| `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs` | `FinalizeSessionAsync`, `FinalizeSessionRawAsync`, `GetSessionsAsync`, `DeclareRecordingRawAsync` |
| `test/SyncSystem.Tests.Integration/Framework/TestAgentClient.cs` | `TriggerGcAsync` |
| `test/SyncSystem.Tests.Integration/Framework/TestClusterTopology.cs` | `AgentConfigOverrides` property |
| `test/SyncSystem.Tests.Integration/Framework/AgentProcess.cs` | Applies `AgentConfigOverrides` dict |
| `test/SyncSystem.Tests.Integration/Framework/TestCluster.cs` | Passes `topo.AgentConfigOverrides` to `AgentProcess.Create` |
| `test/SyncSystem.Tests.Integration/Framework/PreparedSessions.cs` | `SeedSessionOnNasAsync` fixed: creates valid zip archives; added `using System.IO.Compression` |
| `test/SyncSystem.Tests.Integration/Phase8/Phase8IntegrationTests.cs` | P8T003/P8T004/P8T012 fixed; P8T016–P8T027 added (12 new tests); total 27 tests |

---

## Known Issues (Pre-existing, Not Introduced by This Batch)

**Agent GC startup race condition**: `RecordingGarbageCollector.ExecuteAsync` runs before `AgentDb` is fully initialized at startup, causing:
```
System.InvalidOperationException: ExecuteReader can only be called when the connection is open.
```
This is a background log error only — it does not affect test outcomes because:
1. The DB initializes quickly, and subsequent GC runs succeed
2. The test-triggered GC call (`TriggerGcAsync`) happens well after startup
3. All 27 Phase 8 tests pass despite this warning being logged

This issue predates BATCH-12C and is tracked in the technical debt tracker.
