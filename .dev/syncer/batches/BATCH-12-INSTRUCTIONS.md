# BATCH-12 Instructions — Phase 8: Recordings Upload, Session Lifecycle, Replay

**Batch:** BATCH-12  
**Phase:** 8  
**Tasks:** SYN-P8-001 through SYN-P8-011  
**Developer Agent:** Claude Sonnet 4.6

---

## Prime Directive

Read the design docs first. This batch's authoritative specification is:
- `doc/phase8_design.md` — full system design
- `doc/phase8_test_design.md` — test specification with code examples
- `doc/TASK-DETAIL.md` §SYN-P8-001 through SYN-P8-011 — per-task success conditions

Skill guide: `.github/skills/developer/SKILL.md`

---

## Overview

Phase 8 introduces the first **upward** data flow: agent → master → NAS. All previous phases moved bytes downward. Phase 8 delivers:

1. Agent zips declared files (Stage A) and chunk-uploads to master (Stage B)
2. Master receives chunks, assembles, atomically moves zip to NAS
3. Session lifecycle: auto-create → per-LN upload → finalize with `_session.json`
4. Session listing and deletion with `EvictSession` broadcast
5. Replay: master streams zip from NAS back to agent for extraction
6. Node-local LRU GC of extracted recordings

**Critical constraint**: Uploads go **directly** node → master. Never through relay. Relays serve the download direction only.

---

## Existing Codebase — Key Files to Study First

```
src/SyncSystem.Agent/
  StateMachineRunner.cs          # dispatch table, add UploadRecording/DownloadRecording/EvictSession handlers
  AgentDb.cs                     # add RecordingUploadJob + ExtractedRecording tables
  Program.cs                     # DI registrations
  ChunkedHugeFileEngine.cs       # pattern reference for chunked transfer
  ChunkStateRepository.cs        # pattern reference for SQLite per-chunk repo

src/SyncSystem.Master/
  Services/
    SafeWindowCoordinator.cs     # pattern for services
  Endpoints/
    SafeWindowEndpoints.cs       # pattern for endpoint files
  Hubs/SyncHub.cs               # hub Register handler, command dispatch
  appsettings.json               # add Recordings section

src/SyncSystem.Contracts/
  Contracts.cs                   # add new command/message records

test/SyncSystem.Tests.Integration/
  Framework/
    FakeAppHandle.cs             # add DeclareRecordingAsync etc.
    TestMasterClient.cs          # add recording endpoints
    TestCluster.cs               # recording layout wiring
    TestFsLayout.cs              # add RecordingsLayout
    PreparedBundles.cs           # add PreparedSessions helpers
    SparseBundleFactory.cs       # reference for ZeroBytes/sparse patterns
  Phase6/Phase6IntegrationTests.cs   # reference for cooperative topology tests
  Phase7/Phase7IntegrationTests.cs   # reference for chunked transfer tests
```

---

## Implementation Guide

### SYN-P8-001: Agent Zip Staging (Stage A)

**New file: `src/SyncSystem.Agent/RecordingUploadRepository.cs`**
- `RecordingUploadJob` record: `SessionId`, `LogicalNodeId`, `IntentId`, `State`, `TempZipPath`, `SourceFilesJson`, `TotalChunks`, `TotalBytes`, `NextChunkIndex`, `FailureCount`, `StartedAt`, `UpdatedAt`
- Interface + implementation with `GetOrCreateAsync`, `MarkUploadingAsync`, `MarkCompleteAsync`, `MarkFailedAsync`, `GetAsync`, `SetNextChunkIndexAsync`, `IncrementFailureAsync`, `FindPreparingJobsAsync`, `FindUploadingJobsAsync`

**Modify `src/SyncSystem.Agent/AgentDb.cs`**:
```sql
CREATE TABLE IF NOT EXISTS RecordingUploadJob (
    SessionId        TEXT    NOT NULL,
    LogicalNodeId    INTEGER NOT NULL,
    IntentId         TEXT    NOT NULL,
    State            TEXT    NOT NULL,
    TempZipPath      TEXT,
    SourceFilesJson  TEXT    NOT NULL DEFAULT '[]',
    TotalChunks      INTEGER,
    TotalBytes       INTEGER,
    NextChunkIndex   INTEGER NOT NULL DEFAULT 0,
    FailureCount     INTEGER NOT NULL DEFAULT 0,
    StartedAt        TEXT,
    UpdatedAt        TEXT    NOT NULL,
    PRIMARY KEY (SessionId, LogicalNodeId)
);
CREATE INDEX IF NOT EXISTS IX_RecordingUploadJob_State ON RecordingUploadJob(State);
```

**New file: `src/SyncSystem.Agent/RecordingUploader.cs`**
- `StageZipAsync(Command cmd, ct)`: validate declared files exist and match size; create `{DataRoot}/staging/uploads/upload-{sid}-{ln}.zip` using `ZipArchive` with `CompressionLevel.Optimal`; record per-file SHA-256 in `SourceFilesJson`; compute zip size and SHA-256; call `_repo.MarkUploadingAsync`
- `UploadAsync(RecordingUploadJob job, ct)`: Stage B — see SYN-P8-002 below

**New file: `src/SyncSystem.Agent/RecordingCommandHandler.cs`**
- `HandleUploadRecordingAsync(Command cmd, ct)`: entry point; calls `StageZipAsync` then `UploadAsync`; dispatched from `StateMachineRunner` on `CommandAction.UploadRecording`

**Modify `src/SyncSystem.Contracts/Contracts.cs`**:
```csharp
public enum CommandAction { Stage, Activate, Cancel, Verify, CacheWarm, UploadRecording, DownloadRecording, EvictSession }
// Extend Command record with optional fields:
//   string? SessionId
//   int? LogicalNodeId
//   IReadOnlyList<DeclaredFileMeta>? Files
public sealed record DeclaredFileMeta(string RelativePath, long Size);
```

### SYN-P8-002: Chunked Recording Upload (Stage B)

Add to `RecordingUploader.UploadAsync`:
- Sequential chunk loop from `job.NextChunkIndex` to `job.TotalChunks - 1`
- Per-chunk: `FileStream.Seek(chunkIndex * 64MB)`, read up to 64MB, compute SHA-256, `PUT /content/recordings/{sid}/{ln}/chunks/{chunkIndex}` with header `X-Chunk-SHA256: sha256:{hex}`
- On 204: `_repo.SetNextChunkIndexAsync(index + 1)`, report progress `(N+1)/total * 100%`
- On 409 (hash mismatch): do NOT retry — mark job Failed immediately
- On other 4xx/5xx: retry up to 3 times with delays [5s, 30s, 120s]; if exhausted → mark Failed
- After all chunks: `POST /content/recordings/{sid}/{ln}/complete` with `{ totalChunks, totalBytes, finalSHA256 }`
- On 200: `_repo.MarkCompleteAsync`, delete temp zip, `AckCommandAsync(intentId, Complete)`
- On 409: mark Failed

**`UploaderOptions`** (resolved from `agent.json`):
```csharp
ChunkSizeBytes = 67_108_864;
MaxChunkAttempts = 3;
RetryDelaysSeconds = [5, 30, 120];
```

Upload URL: resolve from **master** `DataSource.Url` directly — never relay. Use agent's configured master URL (same as bundle content download base but for `/content/recordings/...` path).

### SYN-P8-003: Master Recording Receive and NAS Staging

**New file: `src/SyncSystem.Master/Endpoints/RecordingContentEndpoints.cs`**

`PUT /content/recordings/{sessionId:guid}/{logicalNodeId:int}/chunks/{n:int}`:
- Extract `X-Chunk-SHA256` header; 400 if missing/malformed
- Verify session + active intent exists; 404 if not
- Stream body to `{NasRoot}/Recordings/_staging/{sid}/{ln}/chunks/{n}.tmp` 
- Compute SHA-256 of received body; compare to declared header; 409 on mismatch (delete .tmp)
- `File.Move(.tmp, {n})` (atomic)
- Update `intent.BytesUploaded`
- Return 204

`POST /content/recordings/{sessionId:guid}/{logicalNodeId:int}/complete`:
- Body: `{ totalChunks, totalBytes, finalSHA256 }`
- Enumerate `chunks/` dir; count integer-named files; verify count == `totalChunks`; 409 if mismatch
- Stream-copy chunks 0..N in order to `_assembled.zip.tmp`; running SHA-256; count bytes
- Verify `totalBytes` (409 if mismatch); verify `finalSHA256` (409 if mismatch)
- `File.Move(_assembled.zip.tmp, _assembled.zip)`
- `File.Move(_assembled.zip, /NAS/Recordings/{sid}/{ln}.zip)` (creates session dir if needed)
- Delete `_staging/{sid}/{ln}/` recursively
- Update `session.CompletedNodes += ln`; snapshot
- Return 200 `{ nasPath, completedAt }`

`GET /content/recordings/{sessionId}/{logicalNodeId}.zip`:
- `nasPath = /NAS/Recordings/{sid}/{ln}.zip`
- 404 if not exists
- `Results.File(nasPath, "application/zip", enableRangeProcessing: true)`

**New file: `src/SyncSystem.Master/Services/RecordingStartupCleaner.cs`**  
`IHostedService.StartAsync`: 
- Delete `_staging/{sid}/{ln}/` for any (sid, ln) with no living Executing intent in snapshot
- Delete `_staging/{sid}/{ln}/` for any (sid, ln) where intent is in Complete state
- Delete `_trash/` entries older than `TrashRetentionHours` (default 168 h)

**Master `appsettings.json` Recordings section**:
```json
"Recordings": {
  "NasRoot": "{NasRoot}/Recordings",
  "ChunkSizeBytes": 67108864,
  "MaxConcurrentUploads": 64,
  "StartupCleanupOnStaleStaging": true,
  "TrashRetentionHours": 168
}
```

### SYN-P8-004: Session Lifecycle on Master

**New file: `src/SyncSystem.Master/Services/SessionService.cs`**

`RecordingSession` record:
```csharp
public sealed record RecordingSession(
    Guid SessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinalizedAt,
    SessionStatus Status,
    IReadOnlySet<int> ExpectedNodes,
    IReadOnlySet<int> CompletedNodes,
    IReadOnlySet<int> MissingNodes,
    IReadOnlyList<UploadIntentRecord> UploadIntents);

public enum SessionStatus { Pending, Complete, Partial }
```

`SessionRepository`:
- `GetOrCreate(sessionId)`: creates `Pending` session if absent; adds LN to `ExpectedNodes` on each call; persists snapshot
- `MarkNodeComplete(sessionId, logicalNodeId)`: updates `CompletedNodes`; snapshot
- `Get(sessionId)`, `GetAll()`, `Delete(sessionId)`, `ReconcileCompletedNodesFromNasAsync(ct)` (on startup)

**New file: `src/SyncSystem.Master/Endpoints/RecordingsEndpoints.cs`**

`POST /api/recordings`:
- Body: `{ sessionId, logicalNodeId, files[] }`
- Validate LN exists in site config; 400 if unknown
- `sessionRepo.GetOrCreate(sessionId, logicalNodeId)` 
- Create `RecordingUpload` intent
- Dispatch `ReceiveCommand(UploadRecording, ...)` via SignalR
- Snapshot; return 202 `{ intentId }`

`POST /api/sessions/{sessionId}/finalize`:
- Body (optional): `{ expectedNodes: [42, 43] }`
- Query: `?force=true`
- `SessionService.FinalizeAsync(sessionId, body, force)`:
  - 404 if session not found
  - If body.expectedNodes supplied → override `session.ExpectedNodes`
  - `missing = ExpectedNodes − CompletedNodes`
  - If empty → `status = Complete`
  - Else if force → `status = Partial`
  - Else → 409 `{ missingNodes, pendingIntents }`
  - Write `_session.json` via `.tmp`-then-rename:
    ```json
    { "sessionId": "...", "finalizedAt": "...", "participatingNodes": [...], "status": "Complete|Partial", "missingNodes": [...] }
    ```
  - Update session; snapshot
  - Return 200 `{ status, finalizedAt, missingNodes }`

**Snapshot serialization**: extend with `sessions[]` and `recordingUploadIntents[]` arrays (alongside existing `deployIntents[]`). Schema version bump to 4. On load of v3 snapshot, hydrate `sessions` as empty list.

**Startup reconciliation** in `IHostedService.StartAsync`:
```csharp
await sessionRepo.ReconcileCompletedNodesFromNasAsync(ct);
// For each session in snapshot, scan /NAS/Recordings/{sid}/ for {ln}.zip and add to CompletedNodes
```

### SYN-P8-005: Session Listing and Deletion

Add to `RecordingsEndpoints.cs`:

`GET /api/sessions`:
- Query params: `status`, `since`, `until`, `cursor`, `limit`
- Read from `SessionRepository`; apply filters; compute `totalBytes` (sum NAS `{ln}.zip` sizes on demand)
- Return `{ items[], nextCursor }`

`GET /api/sessions/{sessionId}`:
- 404 if not found
- Return `SessionDetail` with per-LN upload intent records

`DELETE /api/sessions/{sessionId}`:
- 404 if not found
- 409 if any `RecordingUpload` intent is `Pending` or `Executing`
- `Directory.Move(/NAS/Recordings/{sid}, /NAS/Recordings/_trash/{timestamp}-{sid})`
- Remove session from `SessionRepository`; snapshot
- For each agent: create `EvictSession` intent; `ReceiveCommand(EvictSession, sessionId)`
- Return 204

**`CommandAction.EvictSession`** in Contracts.cs (already listed in SYN-P8-001)

**Agent-side `RecordingEvictionHandler.HandleEvictSessionAsync`**:
- Query `ExtractedRecording` rows for sessionId
- If any: delete `{DataRoot}/recordings/{sessionId}/` recursively; delete rows
- Ack Complete (idempotent no-op if no rows)

### SYN-P8-006: Replay Flow

**Master endpoint** `POST /api/recordings/replay`:
- Body: `{ sessionId, logicalNodeIds: [42, 43] }`
- 404 if session not found in state or NAS
- For each LN: resolve hosting agent from site config; create `RecordingDownload` intent (kind = `"RecordingDownload"`, distinct from `"Deploy"`); dispatch `ReceiveCommand(DownloadRecording, sessionId, logicalNodeId)`
- Return 202 `{ intents: [{ intentId, agentId, logicalNodeId, state }] }`

**Agent-side `RecordingDownloadHandler.HandleDownloadRecordingAsync`**:
- Query `ExtractedRecording` table for (sid, ln)
- If found: `UPDATE LastAccessedAt`, ack Complete immediately
- Else:
  - `GET /content/recordings/{sid}/{ln}.zip` → stream to `staging/downloads/download-{sid}-{ln}.zip`
  - Extract zip to `recordings/{sid}/{ln}/` using `ZipArchive`
  - Insert `ExtractedRecording` row: `{ SessionId, LogicalNodeId, LocalPath, ExtractedAt = now, LastAccessedAt = now, SizeBytes }`
  - Delete staged zip
  - Ack Complete

**`ExtractedRecording` SQLite table** (in AgentDb.cs):
```sql
CREATE TABLE IF NOT EXISTS ExtractedRecording (
    SessionId       TEXT    NOT NULL,
    LogicalNodeId   INTEGER NOT NULL,
    LocalPath       TEXT    NOT NULL,
    ExtractedAt     TEXT    NOT NULL,
    LastAccessedAt  TEXT    NOT NULL,
    SizeBytes       INTEGER NOT NULL,
    ActiveReads     INTEGER NOT NULL DEFAULT 0,
    PRIMARY KEY (SessionId, LogicalNodeId)
);
CREATE INDEX IF NOT EXISTS IX_ExtractedRecording_LastAccessed ON ExtractedRecording(LastAccessedAt);
```

### SYN-P8-007: Node-Local LRU GC

**New file: `src/SyncSystem.Agent/RecordingGarbageCollector.cs`**

`BackgroundService` (periodic timer, 30 min default; also triggered after each successful extraction):

```csharp
GcPolicy:
  MaxCacheGB          (e.g., 50 in prod; 0.005 in tests)
  WatermarkPercent    (default 90)
  MinRecordingAgeMinutes (default 30; 0 in tests for immediate eligibility)
  TrashRetentionHours (default 24; 0.0167 = 1 min in tests)
  KeepLastNSessions   (default 20)
  GcEnabled           (true)
```

`EvictLruUntilOkAsync(ct)`:
1. `freePercent = 100 * DriveInfo.AvailableFreeSpace / DriveInfo.TotalSize`
2. `count = ExtractedRecording.Count()`
3. If `freePercent >= WatermarkPercent && count <= KeepLastNSessions`: return early
4. Query rows `ORDER BY LastAccessedAt ASC`; skip `ActiveReads > 0` or age < `MinRecordingAgeMinutes`
5. For each: `Directory.Move({DataRoot}/recordings/{sid}/{ln}/, {DataRoot}/recordings/_trash/{ts}-{sid}-{ln}/)`, delete DB row, log
6. Break when both conditions satisfied

`RecordingTrashSweeper`: deletes `_trash/` subdirs older than `TrashRetentionHours` (also runs periodically)

**`EvictSession` bypasses GC guards**: operator delete is unconditional — removes regardless of `ActiveReads` and `MinRecordingAge`.

### SYN-P8-008: Upload Resume Across Restarts

**Modify `StateMachineRunner`** startup:
```csharp
// RecoverRecordingJobsAsync called in SyncAgentWorker.StartAsync
foreach (var job in await _uploadRepo.FindPreparingJobsAsync(ct)):
    if (job.TempZipPath exists) delete it;
    RestartZipStaging(job, ct);

foreach (var job in await _uploadRepo.FindUploadingJobsAsync(ct)):
    ResumeUploadFromChunk(job, job.NextChunkIndex, ct);
```

**Modify `RegisterRequest` in Contracts.cs**:
```csharp
public sealed record RegisterRequest(
    string AgentId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<InstalledVersion> CurrentVersions,
    IReadOnlyList<RecordingProgress> ActiveRecordingUploads);  // new

public sealed record RecordingProgress(
    Guid SessionId, int LogicalNodeId, int NextChunkIndex, long TotalBytesSoFar);
```

**Modify `SyncHub.Register`** to read `ActiveRecordingUploads`, correct `BytesUploaded` discrepancies, and replay any Executing intents whose agent just reconnected.

**`RecordingUploader.UploadAsync`** opens `FileStream` at `offset = NextChunkIndex * chunkSizeBytes` — re-entrant from any index.

### SYN-P8-009: Test Framework Phase 8 Additions

**Study existing patterns in:**
- `Framework/FakeAppHandle.cs` — existing methods
- `Framework/TestMasterClient.cs` — existing HTTP wrappers  
- `Framework/SparseBundleFactory.cs` — PreparedBundles pattern
- `Framework/ChunkAssertions.cs` — assertion helper pattern
- `Framework/TestFsLayout.cs` — path helper pattern

**New files to create:**

`Framework/RecordingsLayout.cs`:
```csharp
public sealed class RecordingsLayout
{
    public string NasRecordingsRoot { get; }
    public string NasSessionDir(string sessionId);
    public string NasSessionMarker(string sessionId);
    public string NasNodeZip(string sessionId, int logicalNodeId);
    public string NasStagingChunksDir(string sessionId, int ln);
    public string NasStagingChunkFile(string sid, int ln, int n);
    public string NasTrashRoot { get; }
    public string AgentRecordingsRoot(string agentId);
    public string AgentExtractedRecordingDir(string agentId, string sid, int ln);
    public string AgentUploadStagingZip(string agentId, string sid, int ln);
}
```
Wire into `TestFsLayout` as `cluster.Fs.Recordings`.

`Framework/RecordingDataGenerator.cs`:
```csharp
public static class RecordingDataGenerator
{
    public static byte[] DeterministicBytes(long size, int seed); // use seeded PRNG, NOT Random.Shared
    public static byte[] ZeroBytes(long size);
    public static byte[] PatternBytes(long size, byte[] pattern);
}
```
`DeterministicBytes` must produce **identical bytes** every call with the same seed. Use `System.Random(seed)` and fill a buffer.

`Framework/PreparedSessions.cs`:
```csharp
public sealed record PreparedSessionNode(int LogicalNodeId, string RelativePath, byte[] Content);
public sealed record PreparedSession(string SessionId, string Status,
    IReadOnlyDictionary<int, PreparedSessionNode> NodesByLn);

public static class PreparedSessions
{
    // Writes per-LN zips and _session.json directly to /NAS/Recordings/{newGuid}/
    public static Task<PreparedSession> SeedSessionOnNasAsync(
        TestCluster cluster,
        IReadOnlyList<PreparedSessionNode> nodes,
        CancellationToken ct = default);
}
```

`Framework/RecordingDtos.cs` — all DTOs from phase8_test_design.md §4.1 and §4.2:
`DeclareRecordingResponse`, `DeclareRecordingRequest`, `DeclaredFileMeta`, `UploadCompletion`, `RecordingUploadProgress`, `FinalizeSessionRequest`, `FinalizeResult`, `SessionSummary`, `SessionDetail`, `UploadIntentSummary`, `ReplayRequest`, `ReplayResponse`, `ReplayIntent`

**Extend `FakeAppHandle.cs`**:
```csharp
public Task<DeclareRecordingResponse> DeclareRecordingAsync(
    string sessionId, IReadOnlyList<DeclaredFile> files, CancellationToken ct = default);

public Task<UploadCompletion> WaitForUploadCompleteAsync(
    string sessionId, TimeSpan? timeout = null, CancellationToken ct = default);

public Task<IReadOnlyList<RecordingUploadProgress>> GetUploadProgressAsync(CancellationToken ct = default);
```
`DeclareRecordingAsync`: writes `file.Content` to `{fakeApp.DataRoot}/{file.RelativePath}` on disk, then calls `POST /api/recordings { sessionId, logicalNodeId, files[] }` on master.

**Extend `TestMasterClient.cs`**:
```csharp
Task<DeclareRecordingResponse> DeclareRecordingAsync(DeclareRecordingRequest, ct);
Task<FinalizeResult> FinalizeSessionAsync(string sessionId, FinalizeSessionRequest? = null, bool force = false, ct);
Task<IReadOnlyList<SessionSummary>> GetSessionsAsync(string? statusFilter = null, ct);
Task<SessionDetail> GetSessionAsync(string sessionId, ct);
Task<HttpResponseMessage> DeleteSessionAsync(string sessionId, ct);
Task<ReplayResponse> ReplaySessionAsync(ReplayRequest, ct);
```

**Extend `TestAgentClient.cs`**:
```csharp
Task<RecordingJobState?> GetRecordingJobStateAsync(string sessionId, int logicalNodeId, ct);
Task<IReadOnlyList<ExtractedRecordingEntry>> GetExtractedRecordingsAsync(ct);
```

These require new agent test endpoints (see below).

**New agent test endpoints** in `TestEndpoints.cs`:
- `GET /api/test/recording/job?sessionId=&logicalNodeId=` → returns `RecordingUploadJob` row as JSON
- `GET /api/test/recording/extracted` → returns all `ExtractedRecording` rows as JSON
- `POST /api/test/recording/activeReads?sessionId=&logicalNodeId=&delta=1|-1` → increments/decrements `ActiveReads` (for GC pin test)

**Agent `agent.json` additions**:
```json
"Recordings": {
  "CacheRoot":              "",
  "MaxCacheGB":             50,
  "WatermarkPercent":       90,
  "MinRecordingAgeMinutes": 30,
  "TrashRetentionHours":    24,
  "GcEnabled":              true,
  "KeepLastNSessions":      20,
  "StagingRoot":            ""
}
```

For test clusters: `MaxCacheGB = 0.005`, `WatermarkPercent = 90`, `MinRecordingAgeMinutes = 0`, `TrashRetentionHours = 0.0167` (1 min), `KeepLastNSessions = 5`.

### SYN-P8-010: Phase 8 Integration Tests

Create `test/SyncSystem.Tests.Integration/Phase8/Phase8IntegrationTests.cs` and `Phase8CollectionDef.cs`.

Each test class annotated `[Collection("Phase8")]` and `[Trait("Phase", "8")]`.

**Required tests** (one `[Fact]` per row from phase8_test_design.md §6.1–§6.10):

```csharp
// Happy path
[Fact] Recording_SingleLn_1MB_LifecycleComplete
[Fact] Recording_SingleLn_70MB_TwoChunks
[Fact] Recording_SingleLn_MultipleFiles_ZipContainsAllPaths
[Fact] Recording_MultiLn_ConcurrentUpload_BothAssembledIndependently

// Upload mechanics
[Fact] Recording_Declare_UnknownLn_Returns400
[Fact] Recording_Declare_Idempotent_NoNewIntent
[Fact] Recording_SourceFileMissing_JobFails
// Note: "source file size changes" scenario can be tested by writing file at different size
// before staging begins; assert upload eventually completes with current content

// Resume across agent restart
[Fact] Recording_AgentRestart_MidUpload_ResumesFromNextChunk
[Fact] Recording_AgentRestart_DuringPreparing_RestartsZip

// Resume across master restart
[Fact] Recording_MasterRestart_MidUpload_ResumesFromStaging
[Fact] Recording_MasterRestart_BetweenLastChunkAndComplete
[Fact] Recording_MasterRestart_SnapshotPreservesCompletedNodes

// Finalize
[Fact] Recording_Finalize_AllComplete_WritesSessionJson
[Fact] Recording_Finalize_MissingLn_Returns409_NoSessionJson
[Fact] Recording_Finalize_Force_WritesPartialSessionJson
[Fact] Recording_Finalize_ExpectedNodesOverride
[Fact] Recording_Finalize_UnknownSession_Returns404

// Session listing
[Fact] Recording_GetSessions_ReturnsAllStatuses
[Fact] Recording_GetSession_Detail_ShowsPerLnIntents

// Replay
[Fact] Recording_Replay_SingleLn_ContentMatchesByteForByte
[Fact] Recording_Replay_MultiLn_AllIntentsComplete
[Fact] Recording_Replay_Idempotent_NoRedownload
[Fact] Recording_Replay_IntentKind_IsRecordingDownload
[Fact] Recording_Replay_PartialSession_MissingLnFails

// Delete + EvictSession
[Fact] Recording_Delete_NasMovedToTrash_EvictBroadcast
[Fact] Recording_Delete_InFlightUpload_Returns409
[Fact] Recording_Delete_AgentWithoutSession_EvictIsNoop

// Node-local GC
[Fact] RecordingGC_OverWatermark_EvictsLRU
[Fact] RecordingGC_ActiveReads_ProtectsEntry
[Fact] RecordingGC_EvictSession_IgnoresActiveReads
```

**Replay byte-equality assertion** (critical):
```csharp
var original = RecordingDataGenerator.DeterministicBytes(1_000_000, seed: 42);
// ... declare, upload, finalize, replay ...
var extracted = File.ReadAllBytes(cluster.Fs.Recordings.AgentExtractedRecordingDir("SIM-01", sid, 42) + "/recording.bin");
Assert.Equal(original, extracted);
```

**Multi-LN concurrency**: start both uploads simultaneously; do NOT `await` sequentially:
```csharp
var t1 = fakeApp1.DeclareRecordingAsync(sid, files1, ct);
var t2 = fakeApp2.DeclareRecordingAsync(sid, files2, ct);
await Task.WhenAll(t1, t2);
```

**Restart tests**: Use `_cluster.RestartAgentAsync(agentId)` or `_cluster.RestartMasterAsync()` patterns from Phase 6 tests.

**GC test**: configure test cluster with `MaxCacheGB=0.005` (5 MB limit), `KeepLastNSessions=3`. Replay 6 × 1 MB sessions. Assert after GC trigger: `TotalSizeBytes < 4_500_000` and count ≤ 3.

### SYN-P8-011: Operator UI Sessions Panel

**Modify `src/SyncSystem.Master/wwwroot/index.html`**:
- Add a Sessions panel `<section id="sessions-panel">` below the fleet table
- Only visible when `sessions.length > 0`

**Modify `src/SyncSystem.Master/wwwroot/app.js`** (or equivalent JS):
- Poll `GET /api/sessions` every 5 s
- Render each session: `sessionId`, `createdAt`, status badge, `{completedNodes}/{totalNodes}`, per-node progress bars
- Finalize button → `POST /api/sessions/{id}/finalize`; on 409 show error toast with missing nodes
- Delete button → confirm prompt → `DELETE /api/sessions/{id}` → remove row on 204

---

## Build and Test Commands

```powershell
cd d:\Work\Syncer

# Build
dotnet build SyncSystem.sln -c Debug

# Phase 8 tests only (regular suite — excludes [Trait("Heavy","true")])
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=8" --logger "console;verbosity=normal"

# Regression — Phases 4-7 still pass
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4|Phase=5|Phase=6|Phase=7" --no-build
```

**DO NOT run `[Trait("Heavy","true")]` tests** — they use 1 GB+ bundles/recordings.

---

## Topology Guide

Phase 8 uses existing topologies:

- `CooperativeSingleLogicalNode()` — 1 master + 1 agent hosting LN 42 + 1 FakeApp(42). Use for single-LN upload, finalize, replay, GC tests.
- `CooperativeMultiLogicalNode()` — 1 master + 2 agents + 4 fake-apps. Use for multi-LN concurrent upload, delete+evict broadcast.
- For simple lifecycle tests without FakeApp coordination, can use `MasterPlusNAgents(1)` and call `TestMasterClient.DeclareRecordingAsync` directly (still needs real agent for upload).

Agent config overrides for recording GC tests:
```csharp
var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
topo.AgentConfig["SIM-A1"]["Recordings:MaxCacheGB"] = "0.005";
topo.AgentConfig["SIM-A1"]["Recordings:WatermarkPercent"] = "90";
topo.AgentConfig["SIM-A1"]["Recordings:MinRecordingAgeMinutes"] = "0";
topo.AgentConfig["SIM-A1"]["Recordings:TrashRetentionHours"] = "0.0167";
topo.AgentConfig["SIM-A1"]["Recordings:KeepLastNSessions"] = "3";
```

---

## Key Design Constraints

1. **Uploads never use relay** — agent always PUTs directly to master. Verify by checking relay request counters are 0 during upload tests.

2. **`_session.json` is truth** — without it, NAS folder is "in progress." Tests must verify it is written (and not written) appropriately.

3. **409 on chunk hash mismatch is NOT retried** — agent marks job Failed immediately on 409 from chunk PUT. Tests must inject specific failures (503, Drop) for retry tests; use 409 only for "intentional corruption" failure tests.

4. **`PUT /content/recordings/{sid}/{ln}/chunks/{n}` is idempotent** — re-PUT of same index overwrites with `.tmp`-then-rename. No conflict if agent re-sends.

5. **`RecordingDownload` intent kind** — stored and returned as `"RecordingDownload"` (not `"Deploy"`). Test `Recording_Replay_IntentKind_IsRecordingDownload` asserts this explicitly.

6. **`EvictSession` bypasses `ActiveReads` guard** — operator-driven eviction is unconditional. Regular GC respects `ActiveReads > 0` skip.

---

## Output

When done, write a batch report to `d:\Work\Syncer\.dev\syncer\reports\BATCH-12-REPORT.md` including:
- Files created/modified
- Build result
- Test results (Phase 4–7 regression + Phase 8 pass counts)
- Bugs found and fixed during implementation
- Any known gaps or deferred items

Update `doc/TASK-TRACKER.md` — mark SYN-P8-001 through SYN-P8-011 all `[x]`.
