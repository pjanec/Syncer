# Phase 8 Detailed Design
## Recordings Upload, Session Lifecycle, Replay

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–7 Designs*
*Targets `Phase 8` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 8 Adds

Recordings are the only flow in the system that travels *upward* — from nodes through the master to the NAS. The shape mirrors the downward flow's principles (master is the only SMB client; everything else is HTTP) but inverted: agents PUT chunks to the master, master assembles and writes to NAS, NAS stores the zip canonical.

Deliverables:

1. **Per-node upload** — app declares files; agent stages a temporary local zip; agent chunk-uploads to the master.
2. **Master receive and persist** — master accepts chunked PUTs, stages on NAS, assembles, atomically moves to final location.
3. **Within-file chunked upload with resume** — 64 MB chunks, per-chunk SHA-256, resume from last successful chunk on either agent or master restart.
4. **Session lifecycle on master** — auto-created on first `POST /api/recordings`; tracks per-node upload status; finalized via `POST /api/sessions/{id}/finalize`, which writes the `_session.json` marker on NAS.
5. **Session listing and deletion** — `GET /api/sessions`, `GET /api/sessions/{id}`, `DELETE /api/sessions/{id}`. Deletion broadcasts `EvictSession` to all agents.
6. **Replay flow** — `POST /api/recordings/replay` instructs an agent to fetch a session's zip from the master and extract it locally.
7. **Node-local LRU GC** of extracted recordings — disk-watermark-driven eviction of older sessions on the agent.

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Two-phase commit, coordinated activation | Phase 9 |
| Fleet sync window scheduler | Phase 10 |
| Master pull-cache GC, NAS GC, dry-run API | Phase 11 |
| Relay-mediated uploads (node → relay → master) | Not planned — uploads go node → master directly |
| Auto-retry of stale `RecordingUpload` intents | Operator-driven retry only |

Per the architecture: **uploads do not use relays.** Each node uploads directly to the master, accepting that an inter-segment link carries each contribution once per uploading node. The aggregation savings that relays provide for downloads (one inter-segment crossing per bundle) don't apply to recordings, because each node's contribution is unique.

If CAL pressure on the master from concurrent uploads becomes a concern, the operator throttles via the existing `Cache.MaxConcurrentFills` semantics (Phase 4) — same pattern, different direction.

### 1.3 Definition of Done

After Phase 8 an operator can:

- See the simulation app finalize a session on 10 nodes; all 10 agents upload their zipped recordings to the master; master writes all 10 zips to the NAS under `/NAS/Recordings/{sessionId}/`
- Watch the upload progress per node in the operator UI
- Kill the master mid-upload; verify agents pause, retry, resume from last-completed chunk after master recovery
- Kill an agent mid-zip-creation; verify the agent restarts the zip from scratch on next attempt (acceptable — zipping is fast)
- Kill an agent mid-upload; verify it resumes from the last successful chunk after restart
- Call `POST /api/sessions/{sessionId}/finalize` with all nodes complete → see `_session.json` appear on NAS with `status: "complete"`
- Call finalize with one node still pending → see 409 with the missing-node list
- Call finalize with `?force=true` and one node missing → see `status: "partial"` and the missing node listed
- Call `DELETE /api/sessions/{sessionId}` → see NAS folder removed, all agents evict their extracted copies
- Call `POST /api/recordings/replay` for a session on a node that doesn't have it extracted → see the agent download from master, extract, and become ready for the app to read
- Fill a node's local recordings disk past the watermark → see LRU eviction free space without touching the canonical NAS copies

---

## 2. End-to-End Flow

### 2.1 Upload Sequence

```
  App (LN 42)         Master                       Agent SIM-03                  NAS

  POST /api/recordings
    { sessionId: 5b2f, LN: 42, files: [...] }
  ─────────────────>
                      Create RecordingUpload intent
                      Get-or-create session 5b2f
                      Add 42 to expectedNodes
                      Persist snapshot
                      ReceiveCommand(UploadRecording, sid=5b2f, LN=42, files) ─>
  202 Accepted { intentId }
  <─────────────────                                Read manifest of declared files
                                                    Validate paths exist
                                                    Create temp local zip
                                                      C:/.../staging/upload-5b2f-42.zip
                                                    Compress all files + sidecars
                                                    State: Preparing → Uploading
                                                    Compute chunk count
                                                    ReportStatus(Uploading, pct=0)
                                                    <───────────────

                                                    For each chunk N:
                                                      PUT /content/recordings/5b2f/42/chunks/N
                                                        Header: X-Chunk-SHA256: ...
                                                        Body: 64 MB
                                                    ─────────────────────────────>
                                                                                  Validate chunk hash
                                                                                  Write to _staging/5b2f/42/chunks/N
                                                                                  204 No Content
                                                                                  <───────────────
                                                    ReportStatus(Uploading, pct=N/total)
                                                    <───────────────

                                                    After last chunk:
                                                    POST /content/recordings/5b2f/42/complete
                                                      { totalChunks, totalBytes, finalSHA256 }
                                                    ─────────────────────────────>
                                                                                  Assemble chunks → temp zip
                                                                                  Verify totalSize, finalSHA256
                                                                                  Move _staging/5b2f/42/chunks → /NAS/Recordings/5b2f/42.zip
                                                                                  (atomic Directory.Move or File.Move)
                                                                                  Delete _staging/5b2f/42/
                                                                                  Mark intent Complete
                                                                                  200 OK { nasPath }
                                                                                  <───────────────
                                                    Delete local temp zip
                                                    AckCommand(intentId, Complete)
                                                    <───────────────
                                                    Master updates session: completedNodes += [42]
                                                    Persist snapshot
```

### 2.2 Finalize Sequence

```
  App                Master                                      NAS

  POST /api/sessions/5b2f/finalize
  ─────────────────>
                     Check session 5b2f exists
                     Check all expected nodes are Complete
                       (or partial=true if ?force=true)
                     Write _session.json (status: complete, ...)
                     ─────────────────────────────────────────────>
                                                                  /NAS/Recordings/5b2f/_session.json
                                                                  <───────────────
                     Mark session Finalized in snapshot
  200 OK { status: complete, ... }
  <─────────────────
```

### 2.3 Replay Sequence

```
  App / Operator     Master                          Agent SIM-03               NAS

  POST /api/recordings/replay
    { sessionId: 5b2f, logicalNodeIds: [42] }
  ─────────────────>
                     For each LN, resolve to agent
                     Create RecordingDownload intent per (session, LN)
                     ReceiveCommand(DownloadRecording, sid=5b2f, LN=42) ─>
  202 Accepted
  <─────────────────                                Check local recordings/5b2f/42/ — not present
                                                    State: Downloading
                                                    GET http://master.local:8080/content/recordings/5b2f/42.zip
                                                    ─────────────────────────────>
                                                                                  master streams from NAS
                                                                                  <───────────────
                                                    Receive zip stream, write to staging
                                                    Extract zip to recordings/5b2f/42/
                                                    Delete staged zip
                                                    Update ExtractedRecording table
                                                    ReportStatus(Active for session)
                                                    AckCommand(intentId, Complete)
                                                    <───────────────
                                                                                  App reads from
                                                                                  C:/.../recordings/5b2f/42/...
```

---

## 3. Upload Protocol

### 3.1 Two Stages

Stage A — local zip creation on the agent (single-shot, restart-from-scratch on failure):

```
agent receives UploadRecording(sessionId, logicalNodeId, files: [{path, size}, ...])
agent validates each path exists and matches declared size; if any missing, ack NotApplicable
agent creates temp zip at {DataRoot}/staging/upload-{sessionId}-{logicalNodeId}.zip
for each file:
  add to zip with Deflate Optimal (10× compression on raw recording data is typical)
agent records temp zip size, computes its SHA-256 (for finalize verification)
agent writes RecordingUploadJob row with State = Uploading
```

Stage B — chunked upload with resume (multi-shot, per-chunk granularity):

```
agent computes chunk count = ceil(zipSize / 64 MB)
for chunk N from NextChunkIndex to totalChunks-1:
  read 64 MB (or remainder) from temp zip at offset N * 64 MB
  compute chunk SHA-256
  PUT /content/recordings/{sessionId}/{logicalNodeId}/chunks/{N}
    Header: X-Chunk-SHA256: sha256:...
    Body: chunk bytes
  on 204: NextChunkIndex = N+1; persist; report progress
  on 4xx/5xx: retry with backoff (3 attempts: 5s, 30s, 2min)
  on persistent failure: state = Failed, ack to master
after all chunks:
  POST /content/recordings/{sessionId}/{logicalNodeId}/complete
    Body: { totalChunks, totalBytes, finalSHA256 }
on 200: state = Complete, delete temp zip, AckCommand(Complete)
```

### 3.2 Chunk Size

Fixed at 64 MB (same as ChunkedHugeFile bundle chunks). For a 5 GB compressed contribution that's 80 chunks; for a 50 GB contribution it's 800 chunks. Last chunk is smaller as needed.

The chunk size is constant per upload — the upload doesn't carry a manifest the way download bundles do. The master infers chunk boundaries from total bytes received and the final `totalBytes` claim from the agent.

### 3.3 PUT Endpoint Contract

```
PUT /content/recordings/{sessionId}/{logicalNodeId}/chunks/{N}

Headers:
  Content-Type:    application/octet-stream
  Content-Length:  {chunk size in bytes}
  X-Chunk-SHA256:  sha256:{hex hash of body}    [REQUIRED]

Body: raw chunk bytes

Responses:
  204 No Content    — chunk accepted and persisted
  400 Bad Request   — missing/malformed X-Chunk-SHA256 header
  404 Not Found     — no RecordingUpload intent exists for (sessionId, logicalNodeId)
  409 Conflict      — chunk hash mismatch (body details expected vs received)
  416 Range Not Satisfiable — chunk index outside expected range
  500/503           — master IO failure; transient
```

Master receives chunk, validates header hash against body content, writes to `_staging/{sessionId}/{logicalNodeId}/chunks/{N}` (atomic-rename through `.tmp`). On success, responds 204.

Agent treats 204 as commit and increments `NextChunkIndex` in SQLite.

### 3.4 Complete Endpoint Contract

```
POST /content/recordings/{sessionId}/{logicalNodeId}/complete

Headers:
  Content-Type:  application/json

Body:
  {
    "totalChunks": 192,
    "totalBytes":  12884901888,
    "finalSHA256": "sha256:..."
  }

Responses:
  200 OK             — accepted; body has { nasPath, completedAt }
  404 Not Found      — no upload intent for (sessionId, logicalNodeId)
  409 Conflict       — chunk count mismatch (some chunks missing) OR finalSHA256 mismatch after assembly
  500                — NAS write failure; transient
```

On the master, complete handler:

1. Verify all chunks 0..totalChunks-1 exist in `_staging/{sessionId}/{logicalNodeId}/chunks/`
2. Verify total bytes match
3. Assemble: open output stream, copy each chunk file in order; running SHA-256
4. Verify final SHA-256 matches `finalSHA256`
5. Atomic move: `_staging/{sessionId}/{logicalNodeId}/chunks/_assembled.zip` → `/NAS/Recordings/{sessionId}/{logicalNodeId}.zip`
6. Delete `_staging/{sessionId}/{logicalNodeId}/` recursively
7. Update session state: `completedNodes += logicalNodeId`
8. Persist snapshot

On any verification failure: respond 409, do not move into final location. Agent re-attempts via complete (chunks are still present; agent may also re-upload specific chunks if it suspects which one is wrong).

### 3.5 Resume Semantics

**Agent restart mid-upload:**

```
agent restarts
agent.db: RecordingUploadJob has State=Uploading, NextChunkIndex=47, TempZipPath=...
agent's StateMachineRunner finds this job, continues from chunk 47
master's _staging has chunks 0..46 already
PUT chunk 47 → 204; continue 48, 49, ...
on completion, POST .../complete → 200
```

**Master restart mid-upload:**

```
master restarts
master snapshot has RecordingUpload intent in Executing state
agents reconnect via Register; receive replayed UploadRecording command
agents check their RecordingUploadJob — already Uploading with NextChunkIndex=47
agents resume chunk uploads from 47
master's _staging directory still has chunks 0..46 from before restart
PUT chunk 47 → 204; continue
```

The master's _staging directory is the source of truth for "which chunks have been received." If the agent and master state disagree (e.g. agent thinks chunk 50 was sent but master shows only chunk 49), the agent's next PUT for chunk 50 just succeeds again — idempotent.

**Master restart between chunk and complete:**

```
agent has sent all 100 chunks; about to POST .../complete
master restarts
agent's POST fails (connection refused)
agent retries; once master is up, agent's POST succeeds; master sees all chunks in _staging
master assembles and writes to NAS as normal
```

### 3.6 What If the Agent Detects Local Source Files Changed?

If a file's content or size differs from what was declared at `POST /api/recordings` time, the upload would produce a zip different from what the master thinks it's getting. Phase 8 takes a conservative approach:

- At zip-creation time, agent records each input file's SHA-256 (cheap, files are local).
- If a file's hash differs from a previous attempt's recorded hash (recovery case), agent restarts the zip from scratch (Stage A) — the temp zip from the previous attempt is invalid.
- The protocol does **not** transmit per-file hashes to the master. The master only sees the assembled zip and validates `finalSHA256`.

The simulation app is expected to declare a recording only when it's *done* writing. If the app continues writing after `POST /api/recordings`, that's a contract violation.

---

## 4. Session Lifecycle on Master

### 4.1 Session State

```csharp
public sealed record RecordingSession(
    Guid SessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinalizedAt,
    SessionStatus Status,                       // Pending | Complete | Partial
    IReadOnlySet<int> ExpectedNodes,            // declared at finalize, or grown via POST /api/recordings
    IReadOnlySet<int> CompletedNodes,
    IReadOnlySet<int> MissingNodes,             // empty until finalize
    IReadOnlyList<UploadIntentRecord> UploadIntents);

public enum SessionStatus { Pending, Complete, Partial }

public sealed record UploadIntentRecord(
    Guid IntentId,
    int LogicalNodeId,
    string AgentId,
    UploadIntentState State,                    // Pending | Executing | Complete | Failed
    long BytesUploaded,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public enum UploadIntentState { Pending, Executing, Complete, Failed }
```

### 4.2 Auto-Creation on First POST

```
POST /api/recordings { sessionId: 5b2f, logicalNodeId: 42, files: [...] }
  master.SessionRepository.GetOrCreate(5b2f):
    if missing: create RecordingSession { Status=Pending, ExpectedNodes=[42] }
    else: ExpectedNodes += 42
  create RecordingUpload intent for agent SIM-03
  dispatch ReceiveCommand
  snapshot
  respond 202 { intentId }
```

Sessions exist in master state as soon as the first `POST /api/recordings` arrives for them. Subsequent `POST`s for the same `sessionId` join the same session.

### 4.3 Finalize

```
POST /api/sessions/5b2f/finalize [body: { expectedNodes: [...] }] [?force=true]

master.SessionService.FinalizeAsync(5b2f, body, force):
  session = repository.Get(5b2f)
  if not exists: 404

  if body.expectedNodes is supplied:
    session.ExpectedNodes = body.expectedNodes   // authoritative override

  missing = session.ExpectedNodes - session.CompletedNodes
  if missing is empty:
    status = Complete
  elif force:
    status = Partial
  else:
    return 409 { missingNodes, pendingIntents }

  write /NAS/Recordings/5b2f/_session.json:
    { sessionId, finalizedAt, participatingNodes: ExpectedNodes, status, missingNodes }
  atomic via .tmp + rename

  session.FinalizedAt = now
  session.Status = status
  session.MissingNodes = missing
  snapshot

  return 200 { status, finalizedAt, sessionMarker, missingNodes }
```

The `_session.json` is the authoritative on-NAS record. Without it, a session is "in progress" from the NAS's perspective even if the master state has finalized it. (This matters if master state is lost — the NAS itself is the recovery source.)

### 4.4 Intent Persistence

`RecordingUpload` and `RecordingDownload` intents are persisted in master snapshot alongside `Deploy`, `Activate`, etc. (Phase 2 intents). They survive master restart. On agent reconnect (Register), pending intents replay the same way bundle commands do.

### 4.5 Session State After Master Restart

```
master restarts
load snapshot → sessions[] hydrated
agents reconnect via Register
  agent's payload includes uploadProgress for in-flight uploads (added to RegisterRequest in Phase 8)
master rebuilds session.CompletedNodes by:
  1. Walking persisted UploadIntents — those marked Complete
  2. Querying NAS — for each /NAS/Recordings/{sessionId}/{LN}.zip that exists, mark LN as completed
master pushes ReceiveCommand replays for any Executing UploadIntents
```

`RegisterRequest` gets a new field:

```csharp
public sealed record RegisterRequest(
    string AgentId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<InstalledVersion> CurrentVersions,
    IReadOnlyList<RecordingProgress> ActiveRecordingUploads);    // new in Phase 8

public sealed record RecordingProgress(
    Guid SessionId,
    int LogicalNodeId,
    int NextChunkIndex,
    long TotalBytesSoFar);
```

Master uses these to confirm/correct its view of upload state.

---

## 5. NAS Layout

### 5.1 Final Layout

```
/NAS/Recordings/
  {sessionId}/                            session folder, finalized when _session.json present
    _session.json
    {logicalNodeId}.zip                   one per per-node contribution
    {logicalNodeId}.zip
    ...
  _staging/                               work in progress, never read for serving
    {sessionId}/
      {logicalNodeId}/
        chunks/
          0
          1
          47.tmp                          .tmp suffix during write, atomic rename to filename
          47
        _assembled.zip                    intermediate during complete; never serves to anyone
  _trash/                                 evicted sessions retained briefly
    {timestamp}-{sessionId}/
```

### 5.2 Atomic Operations

| Operation | Mechanism |
|---|---|
| Write chunk N to `_staging/{sid}/{ln}/chunks/N` | `File.WriteAllBytes(.tmp)` then `File.Move(.tmp, N)` |
| Assemble chunks into `_assembled.zip` | Stream-copy each chunk file in order into `_assembled.zip.tmp`; then `File.Move` to `_assembled.zip` |
| Move assembled into final location | `File.Move(_assembled.zip, /NAS/Recordings/{sid}/{ln}.zip)` |
| Write `_session.json` | `File.WriteAllBytes(.tmp)` then `File.Move(.tmp, _session.json)` |
| Delete session | `Directory.Move(/NAS/Recordings/{sid}, /NAS/Recordings/_trash/{ts}-{sid})` |

All atomicity guarantees require `_staging/`, `_trash/`, and the session folders to live on the same volume — same constraint as the master pull cache (Phase 4 §2.7).

### 5.3 Startup Cleanup on Master

```
master startup:
  delete contents of /NAS/Recordings/_staging/{sid}/{ln}/ for any (sid, ln) where:
    - no corresponding UploadIntent in snapshot (intent was Cancelled or expired)
    - corresponding UploadIntent is in Complete state (data already moved to final location)
  for each (sid, ln) in _staging with Executing intent in snapshot:
    leave intact; agent will resume
  delete contents of /NAS/Recordings/_trash/{*} older than TrashRetentionHours (default 168 = 7 days)
```

Note: recording staging cleanup is more conservative than cache staging because recordings are user data, not regenerable. We never delete user data without an explicit operator action; the only cleanup is for staging that has no living intent.

---

## 6. Agent State and Behaviour

### 6.1 SQLite Schema Additions

```sql
CREATE TABLE RecordingUploadJob (
    SessionId        TEXT    NOT NULL,
    LogicalNodeId    INTEGER NOT NULL,
    IntentId         TEXT    NOT NULL,
    State            TEXT    NOT NULL,             -- Preparing | Uploading | Complete | Failed
    TempZipPath      TEXT,
    SourceFilesJson  TEXT    NOT NULL,             -- JSON: [{path,size,sha256?}]
    TotalChunks      INTEGER,
    TotalBytes       INTEGER,
    NextChunkIndex   INTEGER NOT NULL DEFAULT 0,
    FailureCount     INTEGER NOT NULL DEFAULT 0,
    StartedAt        TEXT,
    UpdatedAt        TEXT    NOT NULL,
    PRIMARY KEY (SessionId, LogicalNodeId)
);

CREATE TABLE ExtractedRecording (
    SessionId       TEXT    NOT NULL,
    LogicalNodeId   INTEGER NOT NULL,
    LocalPath       TEXT    NOT NULL,              -- absolute path to recordings/{sid}/{ln}/
    ExtractedAt     TEXT    NOT NULL,
    LastAccessedAt  TEXT    NOT NULL,
    SizeBytes       INTEGER NOT NULL,
    PRIMARY KEY (SessionId, LogicalNodeId)
);

CREATE INDEX IX_RecordingUploadJob_State ON RecordingUploadJob(State);
CREATE INDEX IX_ExtractedRecording_LastAccessed ON ExtractedRecording(LastAccessedAt);
```

### 6.2 New Local Directories

```
{DataRoot}/
  recordings/
    {sessionId}/
      {logicalNodeId}/
        {extracted files}
        {sidecars}
  staging/
    uploads/
      upload-{sessionId}-{logicalNodeId}.zip       transient temp zip during upload
    downloads/
      download-{sessionId}-{logicalNodeId}.zip     transient during replay download
```

### 6.3 Upload State Machine

```
        ┌──────────┐
        │ Preparing│ ← UploadRecording command received; zipping
        └────┬─────┘
             │ zip complete
             ▼
        ┌──────────┐
        │ Uploading│ ← chunks being PUT to master
        └────┬───┬─┘
   complete  │   │ persistent failure
             │   │
             ▼   ▼
        ┌─────────┐ ┌─────────┐
        │ Complete│ │ Failed  │
        └─────────┘ └─────────┘
```

Transitions:

| From | To | Trigger |
|---|---|---|
| (none) | `Preparing` | `ReceiveCommand(UploadRecording)` arrived; row inserted |
| `Preparing` | `Uploading` | Temp zip created successfully |
| `Preparing` | `Failed` | Source files missing or inaccessible (NotApplicable to master) |
| `Uploading` | `Complete` | All chunks PUT, complete endpoint returned 200 |
| `Uploading` | `Failed` | Chunk failed beyond retry limit |
| `Failed` | (manual operator retry creates new intent) | Operator-initiated |

The `Failed` state is terminal in Phase 8. Phase 11 may introduce automatic retry policies; for now, the operator inspects the message queue and decides whether to retry (`POST /api/intents/{id}/retry`).

### 6.4 Download State Machine (Replay)

Simpler:

```
Preparing → Downloading → Extracting → Complete
                     |              |
                     v              v
                   Failed          Failed
```

Transitions for replay are short-lived and don't merit a SQLite state — they're transient and re-attempted as a unit if interrupted.

### 6.5 Restart Behaviour

```
agent restart with RecordingUploadJob rows:
  state = Preparing: temp zip might be partial → delete temp zip, restart preparing
  state = Uploading: temp zip exists → resume from NextChunkIndex
  state = Complete:  nothing to do
  state = Failed:    nothing to do (operator must retry)

ExtractedRecording rows:
  validate localPath still exists; if missing, delete row (will be re-downloaded on demand)
```

---

## 7. Replay Flow

### 7.1 Trigger

Either the app or an operator initiates replay via REST:

```
POST /api/recordings/replay

Body:
  {
    "sessionId":      "5b2f...",
    "logicalNodeIds": [42, 43, 44]
  }

Response:
  202 Accepted
  {
    "intents": [
      { "intentId": "...", "agentId": "SIM-03", "logicalNodeId": 42, "state": "Pending" },
      ...
    ]
  }
```

The master creates one `RecordingDownload` intent per (session, logical-node) pair. Each intent targets the agent that hosts the logical node.

### 7.2 Agent Behaviour

```
agent receives ReceiveCommand(DownloadRecording, sessionId, logicalNodeId)

  if recordings/{sessionId}/{logicalNodeId}/ exists (per ExtractedRecording row):
    update LastAccessedAt
    ack Complete immediately

  else:
    create staging/downloads/download-{sid}-{ln}.zip
    GET http://master.local:8080/content/recordings/{sid}/{ln}.zip
      stream to staging path
    extract zip to recordings/{sid}/{ln}/
    insert ExtractedRecording row
    delete staged zip
    ack Complete
```

### 7.3 Master Serves the Zip

```
GET /content/recordings/{sessionId}/{logicalNodeId}.zip

  nasPath = /NAS/Recordings/{sessionId}/{logicalNodeId}.zip
  if not exists: 404
  return Results.File(nasPath, "application/zip", enableRangeProcessing: true)
```

The master streams directly from the NAS — **no pull cache for recordings**. Rationale: recordings are usually accessed once for replay, the access pattern doesn't favour caching, and adding a cache layer for archive data costs disk without saving real work.

For the master-co-located-with-NAS common case, the read is local FS — fast. For the COTS NAS case, it's a single SMB stream per agent download — fine, one CAL slot at a time.

### 7.4 Concurrent Replays of Same Session

Multiple agents downloading the same session: each gets its own HTTP stream from the master. Master's underlying file read is shared (`FileShare.Read`); OS file cache helps. No coalescing needed at this scale.

---

## 8. Listing and Deletion

### 8.1 List Sessions

```
GET /api/sessions
  ?status=complete|pending|partial
  &since=2026-05-01
  &until=2026-05-31
  &cursor=...
  &limit=50
```

Returns sessions from master state with summary:

```json
{
  "items": [
    {
      "sessionId":          "5b2f...",
      "status":             "complete",
      "createdAt":          "2026-05-17T10:30:00Z",
      "finalizedAt":        "2026-05-17T10:45:00Z",
      "participatingNodes": [42, 43, 44],
      "missingNodes":       [],
      "totalBytes":         42949672960
    }
  ],
  "nextCursor": null
}
```

`totalBytes` is the sum of all `{logicalNodeId}.zip` sizes for the session. Master computes by querying NAS on demand (cheap — just file size, no read).

### 8.2 Session Detail

`GET /api/sessions/{sessionId}` — already defined in API spec §8.2. Returns full per-node upload state.

### 8.3 Delete Session

```
DELETE /api/sessions/{sessionId}

master.SessionService.DeleteAsync(sessionId):
  session = repository.Get(sessionId)
  if not exists: 404
  if any upload intent in Executing/Pending state: 409 "cancel uploads first"

  move /NAS/Recordings/{sessionId} → /NAS/Recordings/_trash/{ts}-{sessionId}
  remove session from master state, snapshot

  for each agent in fleet:
    create EvictSession intent (small, fast; broadcasts to all agents)
    dispatch ReceiveCommand(EvictSession, sessionId)

  return 204
```

### 8.4 Agent Handles EvictSession

```
agent receives ReceiveCommand(EvictSession, sessionId):
  if ExtractedRecording row exists for sessionId:
    delete recordings/{sessionId}/ recursively (all logical nodes for this session)
    delete ExtractedRecording rows for this session
  ack Complete
```

Idempotent: if the agent doesn't have the session, the command is a no-op.

### 8.5 Operator Recovery

The `_trash/` retention (default 7 days) gives an operator a window to recover an accidentally-deleted session. Manual `Move-Item` from `_trash/` back to `/NAS/Recordings/` restores the data. The master will pick it up on next session-listing read (master doesn't cache the listing — queries NAS on demand for the list view).

---

## 9. Node-Local GC of Extracted Recordings

### 9.1 Policy

Configurable per category in site config (added in Phase 3):

```json
"categoryDefaults": {
  "Recording": {
    "chunkSize":         "64MB",
    "compressionLevel":  "Optimal"
  }
},
"operational": {
  "diskWatermarkPercent": 10,
  "agentRetention": {
    "recordings": { "keepLastNSessions": 5 }
  }
}
```

Agent eviction logic:

```
on a periodic schedule (every 30 minutes) AND after every successful extraction:
  freePercent = computeDiskFreePercent({DataRoot})
  if freePercent < diskWatermarkPercent OR ExtractedRecording.Count > keepLastNSessions:
    evictLruUntilOk()
```

`evictLruUntilOk`:

```
candidates = ExtractedRecording rows
  ordered by LastAccessedAt ASC
  excluding any session currently being uploaded or actively read by app (best-effort)

for each candidate:
  if (free% >= watermark AND count <= keepLastN): break
  delete recordings/{sessionId}/{logicalNodeId}/ recursively
  delete ExtractedRecording row
  log eviction
```

### 9.2 "Actively Read by App" Detection

The agent has no reliable way to know whether the app is currently reading a session's files. Two pragmatic options:

**Option A (simpler):** ignore — evict regardless. The app must tolerate file disappearance during a session. Most replay use cases load files into memory upfront and don't keep them open continuously.

**Option B:** introduce a "pin" mechanism — app calls `POST /api/recordings/pin?logicalNodeId=42&sessionId=5b2f` to mark a session as in-use. Agent skips pinned sessions during eviction. Pin auto-expires after configurable timeout (e.g. 1 hour without refresh).

Phase 8 implements **Option A**. If a use case appears requiring B, it can be added later. The pin endpoint is small and additive.

### 9.3 No NAS-Side GC

`/NAS/Recordings/` is kept indefinitely. Operator-triggered deletion only. The `_trash/` retention sweeps trashed sessions older than 7 days.

---

## 10. SignalR Hub Additions

### 10.1 New Command Actions

```csharp
public enum CommandAction
{
    Stage,           // bundles, Phase 2+
    Activate,        // bundles, Phase 2+
    Cancel,          // intents, Phase 2+
    Verify,          // bundles, Phase 4+
    CacheWarm,       // relay warming, Phase 5+
    UploadRecording, // new in Phase 8
    DownloadRecording, // new in Phase 8 (replay)
    EvictSession     // new in Phase 8 (session delete broadcast)
}
```

### 10.2 Command Payloads

For `UploadRecording`:
```json
{
  "commandId":   "...",
  "action":      "UploadRecording",
  "sessionId":   "5b2f...",
  "logicalNodeId": 42,
  "files": [
    { "path": "C:/AppData/Recordings/5b2f/node42/main.dat",     "size": 12884901888 },
    { "path": "C:/AppData/Recordings/5b2f/node42/main.sidecar", "size":         2048 }
  ]
}
```

For `DownloadRecording`:
```json
{
  "commandId":     "...",
  "action":        "DownloadRecording",
  "sessionId":     "5b2f...",
  "logicalNodeId": 42
}
```

For `EvictSession`:
```json
{
  "commandId":   "...",
  "action":      "EvictSession",
  "sessionId":   "5b2f..."
}
```

`Command` DTO extended with optional `SessionId`, `LogicalNodeId`, and `Files[]` fields.

### 10.3 Register Payload Extension

Already noted in §4.5:

```csharp
public sealed record RegisterRequest(
    string AgentId,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<InstalledVersion> CurrentVersions,
    IReadOnlyList<RecordingProgress> ActiveRecordingUploads);
```

Master uses `ActiveRecordingUploads` to reconcile in-flight upload state after restart.

---

## 11. REST and Data Plane Endpoints

### 11.1 Phase 8 Endpoints

Already documented in API spec §7 and §8 and §14. Phase 8 implements them:

| Method | Path | Phase 8 behaviour |
|---|---|---|
| POST | `/api/recordings` | Create upload intent, dispatch to agent |
| POST | `/api/sessions/{sessionId}/finalize` | Verify completeness, write `_session.json`, return status |
| POST | `/api/recordings/replay` | Create download intents, dispatch to agents |
| GET | `/api/sessions` | List from master state, augmented by NAS file-size queries |
| GET | `/api/sessions/{sessionId}` | Detail from master state |
| DELETE | `/api/sessions/{sessionId}` | Move to trash, broadcast EvictSession |
| PUT | `/content/recordings/{sid}/{ln}/chunks/{N}` | Validate, write to staging |
| POST | `/content/recordings/{sid}/{ln}/complete` | Assemble, verify, move to final |
| GET | `/content/recordings/{sid}/{ln}.zip` | Stream from NAS (replay download) |

### 11.2 Endpoints Not Yet Implemented

| Method | Path | Phase |
|---|---|---|
| POST | `/api/recordings/pin` (if Option B from §9.2 is adopted) | Phase 8 optional |
| POST | `/api/sessions/{sessionId}/recover` (rebuild master state from NAS) | Operator-driven, not a phase deliverable |

---

## 12. Code Sketches

### 12.1 Agent: Upload Pipeline

```csharp
public sealed class RecordingUploader
{
    private readonly IRecordingUploadRepository _repo;
    private readonly HttpClient _http;
    private readonly IAgentSliceManager _slice;
    private readonly IHubProxy _hub;
    private readonly ILogger<RecordingUploader> _log;
    private readonly UploaderOptions _opts;

    public async Task<UploadResult> UploadAsync(Command cmd, CancellationToken ct)
    {
        var sessionId = Guid.Parse(cmd.SessionId!);
        var ln = cmd.LogicalNodeId!.Value;
        var files = cmd.Files!;

        // Persist intent on agent side
        var job = await _repo.GetOrCreateAsync(sessionId, ln, cmd.CommandId, files, ct);

        if (job.State == UploadState.Complete) return UploadResult.AlreadyComplete;

        // Stage A: zip
        if (job.State == UploadState.Preparing)
        {
            try
            {
                var tempPath = await CreateTempZipAsync(sessionId, ln, files, ct);
                var (totalBytes, finalHash) = await ComputeZipMetricsAsync(tempPath, ct);
                var totalChunks = (int)((totalBytes + _opts.ChunkSize - 1) / _opts.ChunkSize);

                await _repo.MarkUploadingAsync(sessionId, ln, tempPath, totalChunks, totalBytes, ct);
                job = await _repo.GetAsync(sessionId, ln, ct);

                await _hub.ReportStatusAsync(/* state Uploading */);
            }
            catch (FileNotFoundException ex)
            {
                await _repo.MarkFailedAsync(sessionId, ln, ex.Message, ct);
                return UploadResult.SourceMissing(ex.Message);
            }
        }

        // Stage B: chunked PUT
        var baseUrl = _slice.Current.DataSource.Url;     // points to master
        var chunkUrlBase = $"{baseUrl}/content/recordings/{sessionId}/{ln}";

        await using var stream = File.OpenRead(job.TempZipPath!);
        for (int i = job.NextChunkIndex; i < job.TotalChunks; i++)
        {
            ct.ThrowIfCancellationRequested();
            stream.Seek((long)i * _opts.ChunkSize, SeekOrigin.Begin);

            var thisChunkSize = (int)Math.Min(_opts.ChunkSize, job.TotalBytes - stream.Position);
            var buffer = new byte[thisChunkSize];
            await stream.ReadExactlyAsync(buffer, ct);

            var hash = HashFormat.Format(SHA256.HashData(buffer));
            var success = await PutChunkAsync($"{chunkUrlBase}/chunks/{i}", buffer, hash, ct);

            if (!success)
            {
                await _repo.IncrementFailureAsync(sessionId, ln, ct);
                return UploadResult.ChunkFailed(i);
            }

            await _repo.SetNextChunkIndexAsync(sessionId, ln, i + 1, ct);
            await _hub.ReportStatusAsync(/* state Uploading, pct */);
        }

        // Complete
        var complete = new { totalChunks = job.TotalChunks, totalBytes = job.TotalBytes, finalSHA256 = job.FinalHash };
        var resp = await _http.PostAsJsonAsync($"{chunkUrlBase}/complete", complete, ct);
        if (!resp.IsSuccessStatusCode)
            return UploadResult.CompleteFailed((int)resp.StatusCode);

        await _repo.MarkCompleteAsync(sessionId, ln, ct);
        File.Delete(job.TempZipPath!);
        return UploadResult.Success;
    }

    private async Task<bool> PutChunkAsync(string url, byte[] data, string hash, CancellationToken ct)
    {
        for (int attempt = 1; attempt <= _opts.MaxChunkAttempts; attempt++)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, url);
                req.Headers.Add("X-Chunk-SHA256", hash);
                req.Content = new ByteArrayContent(data);
                req.Content.Headers.ContentType = new("application/octet-stream");
                using var resp = await _http.SendAsync(req, ct);
                if (resp.IsSuccessStatusCode) return true;
                if (resp.StatusCode == HttpStatusCode.Conflict)
                {
                    _log.LogWarning("Chunk hash mismatch reported by master");
                    return false;   // master says our data is bad; don't retry blindly
                }
                _log.LogWarning("PUT chunk {Url} attempt {N}: {Code}", url, attempt, resp.StatusCode);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.LogWarning(ex, "PUT chunk {Url} attempt {N} exception", url, attempt);
            }
            if (attempt < _opts.MaxChunkAttempts) await Task.Delay(BackoffFor(attempt), ct);
        }
        return false;
    }

    // CreateTempZipAsync, ComputeZipMetricsAsync omitted for brevity.
}
```

### 12.2 Master: Chunk Receive Endpoint

```csharp
app.MapPut("/content/recordings/{sessionId:guid}/{logicalNodeId:int}/chunks/{n:int}",
    async (Guid sessionId, int logicalNodeId, int n, HttpContext ctx,
           ISessionRepository sessions, INasPaths nasPaths,
           IIntentRepository intents) =>
{
    var declaredHash = ctx.Request.Headers["X-Chunk-SHA256"].ToString();
    if (string.IsNullOrEmpty(declaredHash))
        return Results.BadRequest(Problem("Missing X-Chunk-SHA256 header"));

    var session = sessions.Get(sessionId);
    if (session is null) return Results.NotFound(Problem($"No session {sessionId}"));

    var intent = intents.GetActiveUploadIntent(sessionId, logicalNodeId);
    if (intent is null) return Results.NotFound(Problem("No active upload intent"));

    var stagingDir = nasPaths.RecordingStagingChunks(sessionId, logicalNodeId);
    Directory.CreateDirectory(stagingDir);

    // Stream to temp, compute hash, atomic rename
    var tmpPath = Path.Combine(stagingDir, $"{n}.tmp");
    var finalPath = Path.Combine(stagingDir, n.ToString());

    using var sha = SHA256.Create();
    await using (var ms = new MemoryStream())   // capture body to memory for both write and hash
    {
        await ctx.Request.Body.CopyToAsync(ms);
        var bytes = ms.ToArray();
        var actualHash = HashFormat.Format(sha.ComputeHash(bytes));
        if (actualHash != declaredHash)
            return Results.Conflict(Problem($"Hash mismatch: declared {declaredHash}, actual {actualHash}"));

        await File.WriteAllBytesAsync(tmpPath, bytes);
    }
    File.Move(tmpPath, finalPath, overwrite: true);

    intents.UpdateBytesUploaded(intent.IntentId, bytesAddedToThisChunk: /* count */);

    return Results.NoContent();
});
```

For very large chunks (64 MB), buffering in `MemoryStream` is fine but a streaming hash computation (read from body, simultaneously write to file and update hash) is more memory-efficient. Use whichever fits your master's memory budget.

### 12.3 Master: Complete Endpoint

```csharp
app.MapPost("/content/recordings/{sessionId:guid}/{logicalNodeId:int}/complete",
    async (Guid sessionId, int logicalNodeId, CompleteRequest body,
           ISessionRepository sessions, INasPaths nasPaths,
           IIntentRepository intents) =>
{
    var stagingDir = nasPaths.RecordingStagingChunks(sessionId, logicalNodeId);

    // Verify chunk count
    var chunkFiles = Directory.GetFiles(stagingDir).Where(f => int.TryParse(Path.GetFileName(f), out _))
        .OrderBy(f => int.Parse(Path.GetFileName(f)))
        .ToList();
    if (chunkFiles.Count != body.TotalChunks)
        return Results.Conflict(Problem($"Chunk count {chunkFiles.Count} != declared {body.TotalChunks}"));

    // Assemble
    var assemblePath = Path.Combine(stagingDir, "_assembled.zip.tmp");
    using var sha = SHA256.Create();
    long totalBytes = 0;
    await using (var dst = File.Create(assemblePath))
    {
        var buf = new byte[1 << 20];
        foreach (var chunkPath in chunkFiles)
        {
            await using var src = File.OpenRead(chunkPath);
            int read;
            while ((read = await src.ReadAsync(buf)) > 0)
            {
                sha.TransformBlock(buf, 0, read, null, 0);
                await dst.WriteAsync(buf.AsMemory(0, read));
                totalBytes += read;
            }
        }
    }
    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
    var finalHash = HashFormat.Format(sha.Hash!);

    if (totalBytes != body.TotalBytes)
        return Results.Conflict(Problem($"Total bytes {totalBytes} != declared {body.TotalBytes}"));
    if (finalHash != body.FinalSHA256)
        return Results.Conflict(Problem($"Final SHA-256 mismatch"));

    // Rename to assembled, then move to final
    var assembledPath = Path.Combine(stagingDir, "_assembled.zip");
    File.Move(assemblePath, assembledPath);

    var finalPath = nasPaths.RecordingFinal(sessionId, logicalNodeId);
    Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
    File.Move(assembledPath, finalPath);

    // Cleanup
    Directory.Delete(stagingDir, recursive: true);

    // Update intent and session
    intents.MarkComplete(/* intentId */);
    sessions.AddCompletedNode(sessionId, logicalNodeId);

    return Results.Ok(new CompleteResponse(/* sessionId, logicalNodeId, intentId, nasPath, completedAt */));
});
```

### 12.4 Master: Session Finalize

```csharp
public async Task<FinalizeResult> FinalizeAsync(Guid sessionId, FinalizeRequest req, bool force, CancellationToken ct)
{
    using var _ = await _sessionLock.LockAsync(sessionId, ct);

    var session = await _repo.GetAsync(sessionId, ct)
        ?? throw new NotFoundException();

    var expected = req.ExpectedNodes ?? session.ExpectedNodes;
    var missing = expected.Except(session.CompletedNodes).ToList();

    if (missing.Count > 0 && !force)
        throw new ConflictException("Some nodes still pending", new { missingNodes = missing });

    var status = missing.Count == 0 ? SessionStatus.Complete : SessionStatus.Partial;

    var marker = new SessionMarker(
        sessionId, DateTimeOffset.UtcNow, expected.ToList(), status, missing);

    var markerPath = _nasPaths.SessionMarkerFile(sessionId);
    var bytes = JsonSerializer.SerializeToUtf8Bytes(marker, _options);
    var tmp = markerPath + ".tmp";
    await File.WriteAllBytesAsync(tmp, bytes, ct);
    File.Move(tmp, markerPath, overwrite: false);

    await _repo.UpdateAsync(sessionId, s => s with {
        Status = status,
        FinalizedAt = DateTimeOffset.UtcNow,
        ExpectedNodes = expected,
        MissingNodes = missing.ToHashSet()
    }, ct);

    _snapshot.MarkDirty();

    return new FinalizeResult(status, DateTimeOffset.UtcNow, markerPath, missing);
}
```

---

## 13. Acceptance Tests

### 13.1 Upload Happy Path

| Test | Pass condition |
|---|---|
| Single node, single 100 MB recording file | All chunks PUT, complete returns 200, NAS has `/Recordings/{sid}/{ln}.zip` |
| Single node, multi-file (e.g. 5 files totalling 5 GB) | Temp zip created with all 5 files; uploaded as single zip; NAS has one zip |
| 10 nodes, same session, parallel uploads | All 10 zips on NAS; session.completedNodes has all 10 |
| 50 GB recording on slow inter-segment link | Completes (slowly); all chunks verified; integrity good |
| Compression ratio | Compressed zip is roughly 1/10 of raw recording size |

### 13.2 Upload Resume

| Test | Pass condition |
|---|---|
| Agent killed mid-upload at chunk 40/100 | After restart, agent resumes from chunk 40; master's staging has chunks 0..39 |
| Master killed mid-upload | Agent retries; after master recovery, resume succeeds |
| Network drop mid-chunk PUT | Retry policy kicks in; chunk eventually succeeds |
| Persistent chunk hash mismatch (test rig sends bad bytes) | After max attempts, intent marked Failed; operator message |

### 13.3 Finalize

| Test | Pass condition |
|---|---|
| Finalize all expected nodes complete | 200, status: complete, `_session.json` on NAS |
| Finalize with one node missing, no force | 409 with missingNodes list |
| Finalize with one node missing, ?force=true | 200, status: partial, `_session.json` with status: partial |
| Finalize with explicit expectedNodes (incl. nodes that never posted) | Missing list includes those nodes; partial status if force |
| Finalize already-finalized session | Idempotent; returns same status |

### 13.4 Listing and Detail

| Test | Pass condition |
|---|---|
| GET /api/sessions empty fleet | Empty items |
| GET /api/sessions with pagination | Correct cursors and counts |
| GET /api/sessions filter by status | Only matching status returned |
| GET /api/sessions/{id} for unknown | 404 |
| GET /api/sessions/{id} for in-progress | Shows pendingNodes and completedNodes |

### 13.5 Delete

| Test | Pass condition |
|---|---|
| Delete session not currently in use | Trash folder has the moved session; all agents with extracted copies evict |
| Delete session with active upload | 409 (cancel uploads first) |
| Delete session, then attempt download | 404 (NAS no longer has it) |
| Trash retention | Trash folder cleaned up after retention period |

### 13.6 Replay

| Test | Pass condition |
|---|---|
| Replay on node with no local copy | Agent downloads zip, extracts, ExtractedRecording row inserted |
| Replay on node with stale local copy (rare race) | Phase 8 assumes immutable session content once finalized; idempotent |
| Replay during concurrent EvictSession | Race-safe: either eviction completes first (re-download), or extraction completes (then eviction removes it) |

### 13.7 Node-Local GC

| Test | Pass condition |
|---|---|
| Disk drops below watermark with N sessions extracted | LRU eviction reduces extracted sessions below watermark |
| keepLastNSessions exceeded | Eviction down to N most recent |
| Eviction of sessions actively being uploaded | Skipped (active uploads protected); old extracted sessions evicted preferentially |

---

## 14. Implementation Sequence

1. **DTOs**: `Command` extension with `SessionId`, `LogicalNodeId`, `Files[]`. `RecordingProgress`. Tests for serialization.
2. **Master `SessionRepository`** with in-memory state and snapshot integration.
3. **`POST /api/recordings`** endpoint. Creates session and upload intent. Tests at HTTP level.
4. **Agent SQLite migration**: add `RecordingUploadJob`, `ExtractedRecording` tables.
5. **Agent `RecordingUploader`** core, sequential single-chunk upload only. Tests with stub master.
6. **Multi-chunk upload** with progress reporting and retries. Tests with simulated transient failures.
7. **Master `PUT /content/recordings/.../chunks/{N}`** endpoint with hash validation. HTTP-level tests.
8. **Master `POST /content/recordings/.../complete`** endpoint with assembly and atomic move. Tests for hash verification.
9. **Agent resume on restart** from `RecordingUploadJob` rows. Integration test killing agent mid-upload.
10. **Master resume of in-flight uploads after restart**. Integration test.
11. **`POST /api/sessions/{id}/finalize`** with `?force` and `expectedNodes`. Tests for all three response outcomes.
12. **`GET /api/sessions`** and `GET /api/sessions/{id}`. Tests with pagination and filters.
13. **`DELETE /api/sessions/{id}`** with NAS move-to-trash and `EvictSession` broadcast.
14. **Agent `EvictSession` handler** and `ExtractedRecording` row deletion.
15. **`POST /api/recordings/replay`** dispatching `DownloadRecording` commands.
16. **Master `GET /content/recordings/{sid}/{ln}.zip`** serving directly from NAS.
17. **Agent replay download** + extract + `ExtractedRecording` insertion.
18. **Node-local recording GC** — LRU eviction with watermark and keepLastN policy.
19. **Operator UI additions**: sessions panel showing list, status, per-node upload progress.
20. **End-to-end acceptance tests** (§13).

After step 20, Phase 8 is complete.

---

## 15. Open Questions for Implementation

A few decisions:

- **Streaming hash on master chunk PUT** (§12.2): I sketched a memory-buffered version for clarity. For 64 MB chunks, that's 64 MB allocated per concurrent PUT. With 10 concurrent uploads, 640 MB. Streaming via a `CryptoStream` pipeline avoids the allocation. Tell me if you'd prefer the streaming variant up front, or accept the memory cost for clarity. My default: streaming for production, but the memory variant is fine for the first cut.

- **"Pin" mechanism for actively-used extracted sessions** (§9.2 Option B): I've chosen Option A (evict regardless). If your app holds files open for replay and would fail on file disappearance, Option B (pin endpoint) needs to land. Confirm preference.

- **Replay download bandwidth**: I noted replay downloads happen directly from master (no relay aggregation). For session deletion broadcasts, `EvictSession` fans out to every agent. With 200 agents, that's 200 commands per delete — trivially cheap. No throttling needed. Confirm.

- **`_trash` retention default of 7 days**: longer for cautious operators (30 days). Phase 11 GC can sweep with more sophistication. Tell me if you'd prefer a different default.

- **`expectedNodes` on finalize**: I've supported both implicit (union of POSTed nodes) and explicit (operator-supplied). If the explicit path turns out unused in practice, the implementation can simplify. Keep both, or implicit only?

- **Per-file SHA-256 of source recordings during zip creation**: I record per-file hashes to detect inter-attempt file changes (§3.6). If the app's contract ("don't modify recordings after declaring") is reliable, this guard is unnecessary. Optional — defaults on, adds a small pre-zip cost. Tell me if you'd want it off.

- **Recording stream-zip vs file-then-upload**: Phase 8 uses file-then-upload (two-stage). Stream-zipping (compress while uploading) eliminates the temp disk but loses resume granularity for the zip part. Keep two-stage. Confirm.

These are minor; flag preferences and the build can proceed.
