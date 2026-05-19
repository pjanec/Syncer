# BATCH-12 Review

**Batch:** BATCH-12  
**Phase:** 8 — Recordings Upload, Session Lifecycle, Replay  
**Reviewer:** Dev Lead  
**Date:** 2025-07-20  
**Decision:** CHANGES_REQUIRED

---

## Test Run Results (Independent Verification)

```
Phase 8: 15/15 ✅
Phase 4–7 regression: 73/73 ✅
```

Tests pass, but **15 tests is far below the 30+ required by the design spec**. Quality issue, not a quantity complaint — the missing tests cover critical scenarios.

---

## Critical Issues Found

### Issue 1 — `SessionStatus` enum deviates from design spec (BLOCKING)

**Design spec** (`phase8_design.md §4.1`):
```csharp
public enum SessionStatus { Pending, Complete, Partial }
```

**Implementation** (`Models/Models.cs`):
```csharp
public enum SessionStatus { Active, Finalized, Deleted }
```

Consequences:
- `FinalizeAsync` marks session `Finalized` (not `Complete` or `Partial`) 
- Finalize endpoint returns `{ status: "Finalized" }` (not `{ status: "Complete", finalizedAt, missingNodes }`)
- `Partial` status for `?force=true` case is entirely missing
- `_session.json` written to NAS uses wrong status fields (or is not written at all — see Issue 2)
- P8T004 and P8T012 assert `status == "Finalized"` which will always be wrong after the fix

### Issue 2 — `_session.json` is NOT written to NAS on finalize (BLOCKING)

The design requires:
```
POST /api/sessions/{sid}/finalize
  → write /NAS/Recordings/{sid}/_session.json:
      { sessionId, finalizedAt, participatingNodes, status, missingNodes }
      via .tmp + atomic rename
```

The current `FinalizeAsync` only marks the in-memory session as `Finalized`. No `_session.json` file is written. This breaks:
- Definition of done (§1.3): "_session.json marker on NAS"
- Tests that assert `_session.json` existence
- Finalize semantics (without `_session.json`, a session is "in progress" from the NAS perspective)

### Issue 3 — `?force=true` and `expectedNodes` override not implemented (BLOCKING)

`POST /api/sessions/{sid}/finalize` endpoint has no body and no query parameter. The spec requires:
```
Body: { "expectedNodes": [42, 43] }    // optional; overrides session's accumulated set
Query: ?force=true                       // optional

Returns:
  200 { status: "Complete"|"Partial", finalizedAt, missingNodes }
  409 — !force AND some expectedNodes not complete
```

Currently: finalize returns 200 `{ status: "Finalized" }` with no `finalizedAt` or `missingNodes`. Returns 409 implicitly when any upload is pending — but doesn't surface `missingNodes` list in the response body.

---

## Test Coverage Gaps (BLOCKING)

### Missing restart/resume tests (SYN-P8-008)

This is Phase 8's most distinctive feature. Not a single restart test was written.

Required missing:
- `Recording_AgentRestart_MidUpload_ResumesFromNextChunk`
- `Recording_AgentRestart_DuringPreparing_RestartsZip`
- `Recording_MasterRestart_MidUpload_ResumesFromStaging`
- `Recording_MasterRestart_BetweenLastChunkAndComplete`

### Missing GC tests (SYN-P8-007)

GC code was implemented but zero GC tests were written.

Required missing:
- `RecordingGC_OverWatermark_EvictsLRU`
- `RecordingGC_ActiveReads_ProtectsEntry`
- `RecordingGC_EvictSession_IgnoresActiveReads`

### Missing content verification (SYN-P8-006)

P8T006 asserts `extracted.Any(...)` — verifies a row exists in the DB but **does not verify the extracted file content matches the original**. The design requires byte-for-byte content equality assertion.

Required missing:
- `Recording_Replay_SingleLn_ContentMatchesByteForByte`
- `Recording_Replay_Idempotent_NoRedownload` (second replay doesn't re-download)
- `Recording_Replay_IntentKind_IsRecordingDownload` (verify kind ≠ "Deploy")

### Missing finalize edge cases

- `Recording_Finalize_Returns409_WithMissingNodesList` — proper 409 assertion with `missingNodes` body
- `Recording_Finalize_Force_WritesPartialSessionJson`
- `Recording_Finalize_ExpectedNodesOverride`
- `Recording_Finalize_UnknownSession_Returns404`

### Missing error path tests

- `Recording_Declare_UnknownLn_Returns400`
- `Recording_SourceFileMissing_JobFails`
- `Recording_Delete_InFlightUpload_Returns409`

---

## Existing Test Quality Issues

**P8T003** (`FinalizeFails_WhenUploadPending`): uses `try/catch` around finalize with no assertion in the catch block. This test always passes regardless of server behavior — it doesn't verify the 409.

**P8T004/P8T012** (`FinalizeSucceeds`): assert `status == "Finalized"` — will need updating to `"Complete"` after the enum fix.

---

## Decision

**CHANGES_REQUIRED** — corrective batch BATCH-12C needed with:

1. Fix `SessionStatus` enum: `Pending, Complete, Partial` (keep `Deleted` for delete tracking)
2. Implement `?force=true` and `expectedNodes` body override in finalize endpoint
3. Write `_session.json` to NAS on finalize (`.tmp` + atomic rename)
4. Fix finalize response: `{ status: "Complete"|"Partial", finalizedAt, missingNodes }`
5. Add all missing tests (restart/resume, GC, content verification, error paths)
6. Fix P8T003 to properly assert 409 response code
7. Update P8T004/P8T012 status assertions to match corrected enum
