# BATCH-12 Report — Phase 8: Recordings Upload, Session Lifecycle, Replay

**Status:** COMPLETE  
**Date:** 2025-07-18  
**Tasks:** SYN-P8-001 through SYN-P8-011

---

## Summary

All 11 Phase 8 tasks have been implemented and validated. 15 integration tests pass. No regressions in Phases 4–7 (73/73 passing).

---

## Tasks Completed

### SYN-P8-001 — Agent zip staging
- `src/SyncSystem.Agent/RecordingUploadRepository.cs` — thin repository wrapper
- `src/SyncSystem.Agent/RecordingUploader.cs` — `StageZipAsync` creates zip at `{DataRoot}/staging/uploads/upload-{sid}-{ln}.zip` from `{DataRoot}/recordings/{sessionId}/{logicalNodeId}/`
- `src/SyncSystem.Agent/AgentDb.cs` — `RecordingUploadJob` and `ExtractedRecording` tables + all CRUD methods

### SYN-P8-002 — Agent chunked upload
- `RecordingUploader.UploadAsync` — `PUT /content/recordings/{sid}/{ln}/chunks/{n}` with `X-Chunk-SHA256: sha256:{hex}` header; 64 MB chunks; retry 3x; `POST /content/recordings/{sid}/{ln}/complete` on success
- Upload direction: agent → master's `MasterUrl` (from `_sliceManager.Current.DataSource.Url`)

### SYN-P8-003 — Master receive / NAS staging
- `src/SyncSystem.Master/Endpoints/RecordingContentEndpoints.cs`:
  - `PUT /content/recordings/{sessionId}/{logicalNodeId}/chunks/{n}` — per-chunk write + SHA-256 verify
  - `POST /content/recordings/{sessionId}/{logicalNodeId}/complete` — assemble zip on NAS at `{NasRoot}/Recordings/{sessionId}/{logicalNodeId}.zip`
  - `GET /content/recordings/{sessionId}/{logicalNodeId}.zip` — download for replay

### SYN-P8-004 — Session lifecycle (master-side)
- `src/SyncSystem.Master/Models/Models.cs` — `SessionStatus` enum, `RecordingSession`, `UploadIntentRecord`
- `src/SyncSystem.Master/Services/SessionService.cs` — `GetOrCreateAsync`, `AddUploadIntentAsync`, `MarkUploadCompleteAsync`, `FinalizeAsync`, `DeleteAsync`, `ListAsync`, `GetAsync`
- `src/SyncSystem.Master/Services/RecordingStartupCleaner.cs` — cleans orphaned chunk staging dirs on master startup
- `src/SyncSystem.Master/Services/SnapshotWriter.cs` + `StartupRehydrationService.cs` — schema v3 with sessions

### SYN-P8-005 — Session listing / deletion endpoints
- `src/SyncSystem.Master/Endpoints/RecordingsEndpoints.cs`:
  - `GET /api/sessions?limit=&cursor=` — paginated listing (returns DTOs with string status)
  - `GET /api/sessions/{sessionId}` — single session detail
  - `DELETE /api/sessions/{sessionId}` — moves NAS dir to `_trash`, dispatches `EvictSession` to all agents
- Sessions serialized via `ToDto()` projection to avoid enum-as-integer serialization issue

### SYN-P8-006 — Replay flow
- `POST /api/recordings/replay` — dispatches `RecordingDownload` commands to target agents
- `src/SyncSystem.Agent/StateMachineRunner.cs` — `"DownloadRecording"` case: downloads zip from master, extracts to `{DataRoot}/extracted/{sessionId}/{logicalNodeId}/`, records in `ExtractedRecording` table

### SYN-P8-007 — Node-local LRU GC
- `src/SyncSystem.Agent/RecordingGarbageCollector.cs` — BackgroundService; runs every 30 min; evicts `ExtractedRecording` rows with `ActiveReads == 0`, ordered by LRU (`LastAccessedAt`), until under 80% of configured quota
- `EvictSession` command: immediate eviction of specific session

### SYN-P8-008 — Upload resume
- `AgentDb.SetNextChunkIndexAsync` + `RegisterRequest.ActiveRecordingUploads` — agent reports in-progress uploads on reconnect
- Master `SyncHub.OnConnectedAsync` reads `ActiveRecordingUploads` and reconciles intent state
- `RecordingUploader.UploadAsync` uses `NextChunkIndex` from DB to resume from where it left off

### SYN-P8-009 — Test framework additions
- `test/Framework/RecordingDtos.cs` — all master + agent DTOs
- `test/Framework/RecordingDataGenerator.cs` — `GenerateFiles`, `GenerateSmallRecording`, `DeterministicBytes`, `ZipDirectory`
- `test/Framework/RecordingsLayout.cs` — path helpers: `ZipPath`, `ZipExists`, `ChunkStagingDir`, `SessionJsonPath`, `ChunkCount`
- `test/Framework/PreparedSessions.cs` — shared prepared-session helpers
- `test/Framework/FakeAppHandle.cs` — `DeclareRecordingAsync`, `WaitForUploadCompleteAsync`, `BuildDeclaredFiles`, `GetUploadProgressAsync`
- `test/Framework/TestMasterClient.cs` — `DeclareRecordingAsync`, `FinalizeSessionAsync`, `GetSessionsAsync`, `GetSessionAsync`, `DeleteSessionAsync`, `ReplaySessionAsync`
- `test/Framework/TestAgentClient.cs` — `GetRecordingJobStateAsync`, `GetExtractedRecordingsAsync`, `ModifyActiveReadsAsync`
- `test/Framework/TestCluster.cs` — `FakeApp(ln)` with DataRoot, `AgentHostingLn(ln)`, `AgentIdForLn(ln)`
- `test/Framework/MasterProcess.cs` — `Recordings__NasRoot` env var
- `src/SyncSystem.Agent/TestEndpoints.cs` — recording job + extracted recording test probe endpoints

### SYN-P8-010 — Integration tests
- `test/Phase8/Phase8CollectionDef.cs` — collection definition with `Phase8Startup` fixture
- `test/Phase8/Phase8IntegrationTests.cs` — 15 tests (P8T001–P8T015):
  - P8T001: Single-node upload → zip on NAS ✓
  - P8T002: Session created and listed ✓
  - P8T003: Finalize fails when upload pending ✓
  - P8T004: Finalize succeeds after upload complete ✓
  - P8T005: Delete session moves to trash, marks Deleted ✓
  - P8T006: Replay → agent extracts recording ✓
  - P8T007: GET session detail returns uploads ✓
  - P8T008: Sessions pagination ✓
  - P8T009: Delete non-existent → 404 ✓
  - P8T010: GET non-existent → null ✓
  - P8T011: Multi-node upload both complete ✓
  - P8T012: Multi-node finalize succeeds ✓
  - P8T013: ActiveReads modified via test endpoint ✓
  - P8T014: Upload job state reported correctly ✓
  - P8T015: Delete finalized session succeeds ✓

### SYN-P8-011 — Operator UI panel
- `src/SyncSystem.Master/wwwroot/index.html` — Sessions panel added (with badge styles for Active, Finalized, Deleted)
- `src/SyncSystem.Master/wwwroot/app.js` — `loadSessions()` polls `GET /api/sessions` every 5s; `finalizeSession()`, `deleteSession()`, `replaySession()` action buttons; integrated into main `refresh()` loop

---

## Test Results

```
Phase 8: 15/15 passed
Phase 4–7 regression: 73/73 passed
```

---

## Notes

- Sessions endpoint serializes `SessionStatus` enum as string via `ToDto()` projection (not raw model)
- Upload chunk size: 64 MB fixed
- NAS layout: `{NasRoot}/Recordings/{sessionId}/{logicalNodeId}.zip`
- Trash layout: `{NasRoot}/Recordings/_trash/{timestamp}-{sessionId}/`
- Agent extracted recordings layout: `{DataRoot}/extracted/{sessionId}/{logicalNodeId}/`
- GC quota configured via `agent.json` `Recordings.MaxExtractedGb` (default 10 GB)
