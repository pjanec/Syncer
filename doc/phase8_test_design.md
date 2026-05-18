# Phase 8 Test Design
## Recordings — Per-LN Upload, Session Finalize, Replay, Local GC

*Companion to Test Framework Architecture, Phases 1–8 System Designs, Phase 1–7 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 8 Tests Cover

Phase 8 is the framework's first encounter with **upward** data flow. Every prior phase moved bytes from NAS down to agents via the cascade. Phase 8 reverses the direction: each work agent zips its node's recording locally, then chunk-uploads the zip to the master, which assembles it on NAS as `/NAS/Recordings/{sessionId}/{logicalNodeId}.zip`. A session is a set of per-LN contributions; the session folder is "finalized" when `_session.json` is written. There is no pseudo-bundle and no synthetic bundle manifest — recordings are stored as plain per-LN zips that the master streams back from NAS on replay.

Phase 8 also introduces the second LRU GC surface in the system — the **agent's local cache of extracted recordings** under `{DataRoot}/recordings/`. Phase 5's relay cache GC was at the cascade middle; Phase 11 will turn on the master cache's GC; Phase 8 adds the leaf: extracted recordings on each work agent, evicted by watermark / LRU / `ActiveReads` protection just like the relay cache, but keyed on `(sessionId, logicalNodeId)` rather than `(bundleId, version)`.

Phase 8 test deliverables:

1. **Recording-driver methods on `FakeAppHandle`** — `DeclareRecordingAsync(sessionId, files[])` and `WaitForUploadCompleteAsync(sessionId)` that exercise the production `POST /api/recordings` data-plane flow without requiring the test to compose chunks by hand. The chunked PUT path is exercised through the production agent, not invoked directly by the test.
2. **`TestMasterClient` recording endpoints** — wrap `POST /api/recordings`, `POST /api/sessions/{id}/finalize` (with `?force=true`), `GET /api/sessions[?status=...]`, `GET /api/sessions/{id}`, `DELETE /api/sessions/{id}`, and `POST /api/recordings/replay`.
3. **Recording NAS layout assertions** — `RecordingsLayout` helpers asserting on `_staging/`, per-LN zips, `_session.json`, and `_trash/`.
4. **Diagnostic-bundle `recordings` section** — sessions (Pending/Complete/Partial), per-LN upload intents with chunk progress, per-agent extracted-recording cache state.
5. **Phase 8 test cases** — full per-LN upload flow, resume across agent restart, resume across master restart, finalize with all complete, finalize-with-missing (409 vs `?force=true` → Partial), replay via `RecordingDownload` intent, delete + EvictSession broadcast, node-local recording GC.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Two-phase commit / coordinated activation | Phase 9 (group-coordinated replay is Phase 9; Phase 8 replay is per-LN) |
| Fleet sync mode | Phase 10 |
| Recordings retention/cleanup on NAS (long-term retention policies) | Phase 11 — explicitly: GC does NOT touch recordings (Phase 11 §5.3); operator-driven via `DELETE /api/sessions/{id}` only |
| Cross-segment replay performance | Tests verify functional correctness; perf is operator-tuned |
| Streaming replay during session | Not planned — recordings replay only after the session zip is on NAS |
| Relay-mediated uploads | **Not planned.** Uploads go node → master directly; relays serve only the download direction (system design §1.2) |

### 1.3 Definition of "Tests Pass"

After Phase 8 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-8` and:

- Exit code 0
- All Phase 1–8 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 18 minutes on a developer laptop (regular suite, excluding Heavy)
- End-to-end per-LN upload test (declare → zip → chunked upload → assemble on NAS → finalize) completes in under 15 s for 1 MB contributions
- Replay-and-extract test verifies content correctness byte-for-byte end-to-end

---

## 2. What's Under Test

### 2.1 Per-LN Upload Lifecycle

```
fake-app (LN 42):
  declareRecording(sessionId, files: [{path, size}, ...])
    → master.POST /api/recordings
        {sessionId, logicalNodeId: 42, files: [...]}
        master: get-or-create session 5b2f
                add 42 to ExpectedNodes
                create RecordingUpload intent
                dispatch ReceiveCommand(UploadRecording, sid, ln, files) to agent
        ← 202 Accepted { intentId }

agent SIM-03 (hosts LN 42):
  on ReceiveCommand(UploadRecording):
    state = Preparing
    validate each file path exists and size matches
    create staging/uploads/upload-{sid}-42.zip with all files compressed
    record temp zip size + SHA-256
    state = Uploading

  for chunk N in 0..totalChunks-1:
    PUT /content/recordings/{sid}/42/chunks/{N}
      Headers: X-Chunk-SHA256: sha256:...
      Body: 64 MB (or remainder)
    on 204: NextChunkIndex += 1; persist to RecordingUploadJob

  after last chunk:
    POST /content/recordings/{sid}/42/complete
      {totalChunks, totalBytes, finalSHA256}
    on 200: state = Complete
            AckCommand(intentId, Complete) to master
            delete temp zip

  master:
    on chunk PUT: validate hash, write to _staging/{sid}/42/chunks/{N}
                  via .tmp + atomic rename
    on complete: verify all chunks present, totalBytes match, assemble running SHA-256
                 if good: atomic move into /NAS/Recordings/{sid}/42.zip
                 update session.CompletedNodes += 42
                 snapshot
```

Each upload has a state machine on the agent (system design §6.3):

```
Preparing → Uploading → Complete (terminal happy)
       ↘            ↘
        Failed       Failed (terminal; manual operator retry only)
```

`Failed` is terminal in Phase 8 — operator inspects the message queue and calls `POST /api/intents/{id}/retry` to retry. Phase 11 may add auto-retry; Phase 8 does not.

### 2.2 Session Lifecycle on Master

```csharp
public sealed record RecordingSession(
    Guid SessionId,
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinalizedAt,
    SessionStatus Status,                       // Pending | Complete | Partial
    IReadOnlySet<int> ExpectedNodes,            // grown by POST /api/recordings, finalize body authoritative
    IReadOnlySet<int> CompletedNodes,
    IReadOnlySet<int> MissingNodes,
    IReadOnlyList<UploadIntentRecord> UploadIntents);

public enum SessionStatus { Pending, Complete, Partial }
```

A session is auto-created on first `POST /api/recordings`. The status is `Pending` until finalize. The older test design's `Normal`/`Forced` `finalizationMode` field maps to `Complete`/`Partial` `SessionStatus` on `_session.json` — same semantics, different (and canonical) name.

Sessions survive master restart: `RecordingUpload` intents are persisted in master snapshot alongside `Deploy` and `Activate` intents (system design §4.4). Per-LN upload state on agents survives agent restart via `RecordingUploadJob` SQLite rows.

### 2.3 NAS Layout

```
/NAS/Recordings/
  {sessionId}/                      session folder, "finalized" once _session.json present
    _session.json                   sessionId, finalizedAt, participatingNodes, status, missingNodes
    {logicalNodeId}.zip             one per per-node contribution
    {logicalNodeId}.zip
    ...
  _staging/                         work in progress; never read for serving
    {sessionId}/
      {logicalNodeId}/
        chunks/
          0
          1
          47.tmp                    .tmp during write; atomic rename
          47
        _assembled.zip              intermediate during complete; never serves to anyone
  _trash/                           evicted sessions retained briefly
    {timestamp}-{sessionId}/
```

`_session.json` shape (system design §4.3):

```json
{
  "sessionId":          "5b2f...",
  "finalizedAt":        "2026-05-18T10:15:00Z",
  "participatingNodes": [42, 43, 44],
  "status":             "Complete",
  "missingNodes":       []
}
```

For `status: "Partial"`, `missingNodes` lists the LNs whose upload was incomplete at finalize-with-force.

Tests use `cluster.Fs.Recordings` helpers (§4.3) for path assertions rather than hard-coding paths.

### 2.4 Finalize Semantics

```
POST /api/sessions/{sessionId}/finalize
Body: { "expectedNodes": [42, 43, 44] }    // optional; overrides session's accumulated set
Query: ?force=true                          // optional

returns:
  200 { status: "Complete" | "Partial", finalizedAt, missingNodes: [...] }
  404 — session not found
  409 — !force AND some expectedNodes have not completed; body lists missingNodes and pendingIntents
```

Three observable behaviours tests exercise:

- **All expected LNs complete → 200, `status: "Complete"`, `_session.json` written, `missingNodes: []`.**
- **Some LNs still uploading + no `?force=true` → 409, body lists `missingNodes` and `pendingIntents`; no `_session.json` yet; session can be retried later.**
- **Some LNs still uploading + `?force=true` → 200, `status: "Partial"`, `_session.json` lists the missing LNs; existing LN zips on NAS are unchanged; the partial session is delete-able and replay-able for the LNs that succeeded.**

The `expectedNodes` override in the body is authoritative when present — tests verify a session created via `POST /api/recordings` from LNs 42 and 43 can be finalized with `expectedNodes: [42]` returning 200 Complete (43 isn't expected anymore).

### 2.5 Replay

```
POST /api/recordings/replay
Body: { "sessionId": "5b2f...", "logicalNodeIds": [42, 43] }

returns:
  202 Accepted {
    "intents": [
      { "intentId": "...", "agentId": "SIM-03", "logicalNodeId": 42, "state": "Pending" },
      { "intentId": "...", "agentId": "SIM-04", "logicalNodeId": 43, "state": "Pending" }
    ]
  }
```

Replay creates one `RecordingDownload` intent per (sessionId, logicalNodeId) pair. Each intent targets the agent currently hosting the logical node. The agent:

1. Checks if `recordings/{sessionId}/{logicalNodeId}/` already exists locally (per `ExtractedRecording` SQLite row). If yes → bump `LastAccessedAt`, ack Complete immediately.
2. Otherwise: `GET http://master.local:8080/content/recordings/{sid}/{ln}.zip` → stream to staging → extract to `recordings/{sid}/{ln}/` → insert `ExtractedRecording` row → delete staged zip → ack Complete.

Master serves the zip directly from NAS (no pull cache for recordings — system design §7.3). Tests verify the agent ends up with the extracted bytes matching the original input files byte-for-byte.

`RecordingDownload` is a **distinct intent kind** from `Deploy`. The older test design's "replay is a Deploy intent" model was wrong — the system design intentionally separates these because recordings don't go through the bundle activation machinery (no version, no junction repointing, no Active state on the agent's bundle table). Tests assert on `intent.Kind == "RecordingDownload"`.

### 2.6 Delete and Eviction

```
DELETE /api/sessions/{sessionId}

master:
  if any RecordingUpload intent for sid is Pending/Executing: 409
  else:
    Directory.Move(/NAS/Recordings/{sid}, /NAS/Recordings/_trash/{ts}-{sid})
    remove session from master state; snapshot
    for each agent: create EvictSession intent
    return 204
```

Agents handle `EvictSession`:

```
on ReceiveCommand(EvictSession, sessionId):
  if any ExtractedRecording rows for sessionId:
    delete recordings/{sessionId}/ recursively (all LNs)
    delete ExtractedRecording rows for this session
  ack Complete (idempotent — no-op if not present)
```

Tests verify the broadcast reaches all agents and each evicts only what it has; agents without the session ack Complete as a no-op.

### 2.7 Node-Local Recording GC

Each agent maintains a local cache of extracted recordings under `{DataRoot}/recordings/{sessionId}/{logicalNodeId}/`. Same GC contract as Phase 5's relay cache, but keyed on `(sessionId, logicalNodeId)`:

```
{agent.DataRoot}/recordings/
  {sessionId}/
    {logicalNodeId}/                  extracted files + sidecars
  _trash/                             evicted items retained briefly
```

When disk usage exceeds `Recordings.WatermarkPercent`:

- Eligible for eviction: `ActiveReads == 0`, age (since `LastAccessedAt`) ≥ `MinRecordingAgeMinutes`
- LRU order by `LastAccessedAt`
- Move to `_trash/{ts}-{sessionId}-{logicalNodeId}/`
- Trash cleared after `TrashRetentionHours`

ActiveReads protection: the agent's content-serving layer increments `ActiveReads` while an app is reading files from `recordings/{sid}/{ln}/`; eviction skips entries with `ActiveReads > 0`. Same mechanism as the relay cache (Phase 5).

The canonical zip on NAS is never touched by node-local GC — eviction just removes the agent's extracted copy; a subsequent replay re-downloads.

---

## 3. Topology

### 3.1 Reused Topology Shapes

Phase 8 reuses Phase 5/6 shapes. The new dimension is the fake-app's recording activity, not the cluster shape.

| Topology | Used by |
|---|---|
| `CooperativeSingleLogicalNode` (1 master + 1 agent + 1 fake-app) | Basic per-LN upload, finalize-Complete |
| `CooperativeMultiLogicalNode` (1 master + 2 agents × 2 LNs + 4 fake-apps) | Multi-LN concurrent upload, finalize-with-missing, replay across agents |
| `MasterPlusAgents(N)` with fake-apps per agent | Recording GC tests (multiple replays into one agent) |

### 3.2 Agent Recording-Cache Config

Agent `agent.json` gains a `Recordings` section:

```json
{
  ...
  "Recordings": {
    "CacheRoot":             "C:/.../data/recordings",
    "MaxCacheGB":            0.05,            // 50 MB in tests; production default 50 GB
    "WatermarkPercent":      90,
    "MinRecordingAgeMinutes": 0,              // immediate eligibility (tests)
    "TrashRetentionHours":   0.0167,          // 1 minute (tests)
    "GcEnabled":             true,
    "StagingRoot":           "C:/.../data/staging"   // shared with bundle staging
  }
}
```

Production defaults are realistic (50 GB, 30 min, 24 h); tests use aggressive values matching Phase 5's relay-cache convention.

### 3.3 Master Recording-Staging Config

```json
{
  ...
  "Recordings": {
    "NasRoot":                  "{NasRoot}/Recordings",
    "ChunkSizeBytes":           67108864,            // 64 MB; matches ChunkedHugeFile bundles
    "MaxConcurrentUploads":     64,
    "StartupCleanupOnStaleStaging": true             // see system design §5.3
  }
}
```

Startup cleanup on master: any `_staging/{sid}/{ln}/` directory whose corresponding `RecordingUpload` intent is no longer in master state is deleted on startup. Tests exercise this when a master crash leaves staging behind but the intent was never persisted (rare race; covered as edge case).

---

## 4. Framework Pieces Introduced in Phase 8

### 4.1 Recording Driver on `FakeAppHandle`

```csharp
public sealed class FakeAppHandle
{
    // ... existing methods ...

    // Phase 8 additions

    // Declares files for this LN to be recorded into the session. Creates the source files
    // (via the framework's test-fs layer) and calls POST /api/recordings on the master.
    // Returns the intentId so the test can wait on it. File content comes from the caller.
    public Task<DeclareRecordingResponse> DeclareRecordingAsync(
        string sessionId,
        IReadOnlyList<DeclaredFile> files,
        CancellationToken ct = default);

    // Blocks until the agent's RecordingUploadJob for this (sid, ln) reaches Complete or
    // Failed. Returns the final state plus the NAS path on success.
    public Task<UploadCompletion> WaitForUploadCompleteAsync(
        string sessionId,
        TimeSpan? timeout = null,
        CancellationToken ct = default);

    // Read-only snapshot of in-flight uploads from this fake-app's hosting agent.
    public Task<IReadOnlyList<RecordingUploadProgress>> GetUploadProgressAsync(
        CancellationToken ct = default);
}

public sealed record DeclaredFile(
    string RelativePath,    // path under fake-app's data root that the upload will zip
    byte[] Content);        // content the framework writes before calling /api/recordings

public sealed record DeclareRecordingResponse(
    Guid IntentId,
    string SessionId,
    int LogicalNodeId);

public sealed record UploadCompletion(
    string State,           // "Complete" | "Failed"
    string? NasPath,        // null if Failed; "/NAS/Recordings/{sid}/{ln}.zip" if Complete
    long? TotalBytes,
    string? FailureReason);

public sealed record RecordingUploadProgress(
    string SessionId,
    int LogicalNodeId,
    string State,
    int NextChunkIndex,
    int TotalChunks,
    long TotalBytes);
```

The fake-app translates `DeclareRecordingAsync` into:

1. Writing the declared files to disk under its data root (so the agent's zip step finds real files matching the declared sizes).
2. `POST /api/recordings { sessionId, logicalNodeId, files: [...] }` to the master.

The production data-plane path (agent zips, chunk-PUTs to master, master assembles on NAS) executes through the real production code — tests do not synthesize chunks themselves. This keeps `FakeAppHandle` thin and exercises the actual upload protocol end-to-end.

### 4.2 `TestMasterClient` Recording Endpoints

```csharp
public sealed class TestMasterClient
{
    // ... existing methods ...

    // Phase 8 additions

    public Task<DeclareRecordingResponse> DeclareRecordingAsync(
        DeclareRecordingRequest request, CancellationToken ct = default);

    public Task<FinalizeResult> FinalizeSessionAsync(
        string sessionId,
        FinalizeSessionRequest? request = null,
        bool force = false,
        CancellationToken ct = default);

    public Task<IReadOnlyList<SessionSummary>> GetSessionsAsync(
        SessionStatusFilter? statusFilter = null,
        DateTimeOffset? since = null,
        DateTimeOffset? until = null,
        CancellationToken ct = default);

    public Task<SessionDetail> GetSessionAsync(
        string sessionId, CancellationToken ct = default);

    public Task DeleteSessionAsync(
        string sessionId, CancellationToken ct = default);

    public Task<ReplayResponse> ReplaySessionAsync(
        ReplayRequest request, CancellationToken ct = default);
}

public sealed record DeclareRecordingRequest(
    string SessionId,
    int LogicalNodeId,
    IReadOnlyList<DeclaredFileMeta> Files);

public sealed record DeclaredFileMeta(string RelativePath, long Size);

public sealed record FinalizeSessionRequest(IReadOnlyList<int>? ExpectedNodes);

public sealed record FinalizeResult(
    string Status,                         // "Complete" | "Partial"
    DateTimeOffset FinalizedAt,
    IReadOnlyList<int> MissingNodes);

public sealed record SessionSummary(
    string SessionId,
    string Status,                         // "Pending" | "Complete" | "Partial"
    DateTimeOffset CreatedAt,
    DateTimeOffset? FinalizedAt,
    IReadOnlyList<int> ParticipatingNodes,
    IReadOnlyList<int> MissingNodes,
    long TotalBytes);

public sealed record SessionDetail(
    SessionSummary Summary,
    IReadOnlyList<UploadIntentSummary> UploadIntents);

public sealed record UploadIntentSummary(
    Guid IntentId,
    int LogicalNodeId,
    string AgentId,
    string State,                          // "Pending" | "Executing" | "Complete" | "Failed"
    long BytesUploaded);

public sealed record ReplayRequest(
    string SessionId,
    IReadOnlyList<int> LogicalNodeIds);

public sealed record ReplayResponse(IReadOnlyList<ReplayIntent> Intents);

public sealed record ReplayIntent(
    Guid IntentId,
    string AgentId,
    int LogicalNodeId,
    string State);
```

Tests that don't want to orchestrate a fake-app per LN can call `DeclareRecordingAsync` on the master client directly — but they still need a real agent to host the LN, since the agent is what actually zips and uploads. The fake-app path is the common case; the direct path is for tests that exercise master-side gate or listing behaviour without driving real upload payload.

### 4.3 Recording Layout Helpers

```csharp
public sealed class RecordingsLayout
{
    public RecordingsLayout(TestFsLayout fs);

    // NAS-side
    public string NasRecordingsRoot { get; }                              // /NAS/Recordings/
    public string NasSessionDir(string sessionId);                        // /NAS/Recordings/{sid}/
    public string NasSessionMarker(string sessionId);                     // /NAS/Recordings/{sid}/_session.json
    public string NasNodeZip(string sessionId, int logicalNodeId);        // /NAS/Recordings/{sid}/{ln}.zip
    public string NasStagingChunksDir(string sessionId, int ln);          // /NAS/Recordings/_staging/{sid}/{ln}/chunks/
    public string NasStagingChunkFile(string sid, int ln, int n);         // .../chunks/{N}
    public string NasTrashRoot { get; }                                   // /NAS/Recordings/_trash/

    // Agent-side
    public string AgentRecordingsRoot(string agentId);                    // {DataRoot}/recordings/
    public string AgentExtractedRecordingDir(string agentId, string sid, int ln);
    public string AgentUploadStagingZip(string agentId, string sid, int ln);
}
```

Available via `cluster.Fs.Recordings`. Tests use these for filesystem assertions after upload, finalize, replay, and eviction.

### 4.4 Diagnostic-Bundle Recordings Section

```json
{
  ...
  "recordings": {
    "sessions": [
      {
        "sessionId":          "5b2f...",
        "status":             "Pending",
        "createdAt":          "2026-05-18T10:00:00Z",
        "finalizedAt":        null,
        "expectedNodes":      [42, 43, 44],
        "completedNodes":     [42, 43],
        "missingNodes":       []
      }
    ],
    "uploadIntents": [
      {
        "intentId":           "...",
        "sessionId":          "5b2f...",
        "logicalNodeId":      44,
        "agentId":            "SIM-04",
        "state":              "Executing",
        "nextChunkIndex":     47,
        "totalChunks":        80,
        "bytesUploaded":      3145728000,
        "tempZipPath":        "C:/.../staging/uploads/upload-5b2f-44.zip"
      }
    ],
    "agentRecordingCaches": [
      {
        "agentId": "SIM-01",
        "extracted": [
          { "sessionId": "...", "logicalNodeId": 42, "sizeBytes": 12345,
            "activeReads": 0, "lastAccessedAt": "..." }
        ],
        "totalSizeBytes": 12345
      }
    ]
  }
}
```

For tests that fail during recording flow, this section gives an AI agent the complete master-side view (sessions and their per-LN upload state) and agent-side view (extracted recordings per agent). Combined with the standard `intents[]` section (where `RecordingUpload` and `RecordingDownload` intents appear), the failure picture is complete.

### 4.5 Synthetic Recording Data

Recordings tests need deterministic data to assert content matches after upload + replay. The framework provides:

```csharp
public static class RecordingDataGenerator
{
    public static byte[] DeterministicBytes(long size, int seed);
    public static byte[] ZeroBytes(long size);                    // for sparse-friendly tests
    public static byte[] PatternBytes(long size, byte[] pattern);
}
```

Most tests use `DeterministicBytes(size, seed: 12345)` — repeatable, content-distinguishable across LNs. The replay-then-verify assertion is `Assert.Equal(originalContent, File.ReadAllBytes(extractedPath))`.

For tests that exercise the chunked upload path with large sizes (200+ MB so multiple 64 MB chunks are involved), `ZeroBytes` combined with Phase 7's sparse-file mechanism keeps wall-clock low. The chunk SHA-256s of all-zero chunks are pre-computable so the framework can assert per-chunk hashes cheaply.

### 4.6 Failure-Capture: Recording Staging and Per-LN Zips

When a test fails, the failure-capture hook copies (sparse-aware, per Phase 7 §8.3):

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  site-config.json
  master-cache/
  master-recordings-staging/             ← new in Phase 8: /NAS/Recordings/_staging/...
    {sessionId}/
      {logicalNodeId}/
        chunks/
          0
          1
          ...
  master-recordings-nas/                 ← new in Phase 8: /NAS/Recordings/{sid}/
    {sessionId}/
      _session.json (if present)
      {ln}.zip
  machines/...                           ← agents' staging/ and recordings/ included
```

For tests failing on "session didn't finalize" the staging directory shows which chunks made it; for tests failing on "replay content didn't match" the on-NAS zip and the agent's extracted directory are both preserved.

---

## 5. Test Fixtures

### 5.1 Recording Size Fixtures

| Fixture | Per-LN Size | Used by |
|---|---|---|
| `Recording_1MB`  | 1 MB deterministic bytes per LN | Default for lifecycle, finalize, replay tests; under one chunk |
| `Recording_70MB` | 70 MB deterministic bytes per LN | Exercises the 64 MB chunk boundary (two chunks) |
| `Recording_1GB`  | 1 GB sparse zeros per LN | Heavy-tagged: chunked upload at production-realistic scale |

The 1 MB / 70 MB fixtures use real bytes (deterministic from a seed) so content-verification assertions are meaningful. The 1 GB fixture uses sparse zeros — the framework's chunked-upload path emits compressed zeros efficiently, and the assertion is byte-equality (with the sparse-write helper avoiding a 1 GB temp file on the test machine).

### 5.2 Replay Source Fixtures

For replay tests, the framework provides a helper to seed a finalized session directly on NAS without going through the full per-LN upload lifecycle:

```csharp
public static class PreparedSessions
{
    // Writes per-LN zips and _session.json directly to /NAS/Recordings/{sid}/.
    // Returns the session ID plus the content for later assert-equality.
    public static Task<PreparedSession> SeedSessionOnNasAsync(
        TestCluster cluster,
        IReadOnlyList<PreparedSessionNode> nodes,
        CancellationToken ct = default);
}

public sealed record PreparedSessionNode(
    int LogicalNodeId,
    string RelativePath,
    byte[] Content);

public sealed record PreparedSession(
    string SessionId,
    string Status,                                     // always "Complete" for seeded sessions
    IReadOnlyDictionary<int, PreparedSessionNode> NodesByLn);
```

This bypasses the upload path and writes the canonical session structure directly to NAS — useful for replay tests, delete tests, and listing tests that don't need to exercise the upload protocol twice.

### 5.3 Reused Topologies

Phase 8 doesn't introduce new topology templates. Existing `CooperativeSingleLogicalNode` and `CooperativeMultiLogicalNode` are sufficient.

---

## 6. Test Scenarios

### 6.1 Per-LN Upload Happy Path

| Scenario | Topology | Assertion |
|---|---|---|
| Single LN, single 1 MB file | `CooperativeSingleLogicalNode` | `/NAS/Recordings/{sid}/42.zip` exists; size > 0; agent's `RecordingUploadJob` state = Complete; `bytesUploaded == totalBytes` |
| Single LN, single 70 MB file | Same | Zip on NAS; agent uploaded in exactly 2 chunks (verified via diagnostic bundle's `uploadIntents[].totalChunks`) |
| Single LN, multiple small files | Same; declared files: `a.bin (10KB)`, `b.bin (20KB)`, `nested/c.bin (5KB)` | Zip on NAS; extracting it yields three files at correct paths with correct content |
| Multiple LNs into one session, all complete | `CooperativeMultiLogicalNode`; LN 42 and LN 44 each declare 1 MB | Two zips on NAS; session.CompletedNodes = {42, 44} |

### 6.2 Upload Mechanics

| Scenario | Assertion |
|---|---|
| Declare with unknown logical node ID | 400 from `/api/recordings`; no session created |
| Declare twice for same (session, LN) | Second declaration: agent sees existing job; no new intent (idempotent re-declare per system design §3.5) |
| Source file missing on agent at zip time | Agent transitions Preparing → Failed; `RecordingUpload` intent state = Failed; session has no contribution from that LN |
| Source file size changes between declare and zip | Agent restarts zip from scratch (per system design §3.6); upload completes with current file content |
| Chunk hash mismatch on PUT (injected via fault) | Master returns 409 from PUT; agent retries chunk; chunk eventually persists; upload completes |
| Final SHA-256 mismatch in complete request | Master returns 409 from complete; agent may re-PUT chunks; upload eventually succeeds OR fails persistently |

### 6.3 Resume Across Agent Restart

| Scenario | Setup | Assertion |
|---|---|---|
| Agent restart mid-upload | Inject `Cache.UpstreamReadDelayMs` to slow per-chunk writes; restart agent after 5 chunks confirmed | `RecordingUploadJob` rows hydrate from SQLite; agent resumes from `NextChunkIndex`; master's `_staging/` already has 0..4; upload completes |
| Agent restart during Preparing (zip step) | Kill agent while temp zip is partial | On restart, agent deletes partial temp zip; restarts Preparing; eventually reaches Complete |
| Agent restart after Complete | Kill agent after AckCommand sent | On restart, no action — job already Complete |

### 6.4 Resume Across Master Restart

| Scenario | Setup | Assertion |
|---|---|---|
| Master restart mid-upload | Restart master after agent has PUT 5 chunks of an 8-chunk upload | After agent reconnects, agent receives replayed `UploadRecording` command; agent's job is still Uploading with `NextChunkIndex=5`; PUTs resume from chunk 5; master's `_staging/` retained chunks 0..4; complete succeeds |
| Master restart between last chunk and complete | Restart master in between final chunk PUT and POST .../complete | Agent retries complete; master sees all chunks in `_staging`; assembles and writes zip to final location; session.CompletedNodes += LN |
| Master snapshot+restart with session in Pending | Two LNs declared, one Complete, one mid-upload; restart master | Snapshot rehydrates session; CompletedNodes preserved; in-flight upload resumes |
| Master crash with `_staging/{sid}/{ln}/` orphaned (intent never persisted) | Inject pre-snapshot crash; force-rebuild master | Master startup cleanup deletes orphan `_staging/{sid}/{ln}/` per system design §5.3 |

### 6.5 Finalize

| Scenario | Setup | Assertion |
|---|---|---|
| Finalize after all LNs Complete | LN 42 + 43 both completed | 200, `status: "Complete"`, `_session.json` written with `participatingNodes: [42, 43]`, `missingNodes: []`; SessionStatus = Complete |
| Finalize with one LN still uploading, no `?force` | LN 42 Complete, LN 43 mid-upload | 409, body lists `missingNodes: [43]` and `pendingIntents: [...]`; no `_session.json` |
| Finalize with `?force=true` and one LN missing | Same as above | 200, `status: "Partial"`, `_session.json` written with `status: "Partial"` and `missingNodes: [43]`; existing LN 42 zip is on NAS unchanged |
| Finalize with `expectedNodes` body override | Session has LN 42 + 43; pass `expectedNodes: [42]` in finalize body | 200, `status: "Complete"`, `participatingNodes: [42]`, `missingNodes: []` (43 isn't expected anymore) |
| Finalize unknown sessionId | — | 404 |
| Re-finalize an already-Complete session | — | Implementation choice: 409 or idempotent 200; tests verify whichever the production code does and document the choice in §11 |

### 6.6 Listing and Filtering

| Scenario | Assertion |
|---|---|
| `GET /api/sessions` lists all sessions | Includes Pending, Complete, Partial |
| `GET /api/sessions?status=complete` | Only Complete entries |
| `GET /api/sessions?status=pending` | Only Pending entries |
| `GET /api/sessions/{sid}` for a Complete session | Returns SessionDetail with per-LN upload intent records, all in Complete state |
| `GET /api/sessions/{sid}` for unknown id | 404 |
| `totalBytes` in summary | Equals sum of per-LN zip sizes on NAS |

### 6.7 Replay

| Scenario | Topology | Assertion |
|---|---|---|
| Replay one LN to its hosting agent | `CooperativeSingleLogicalNode`; session seeded via `PreparedSessions` | `RecordingDownload` intent created; agent downloads zip from master; extracts to `recordings/{sid}/{ln}/`; content matches byte-for-byte |
| Replay all LNs of a session | `CooperativeMultiLogicalNode`; seed session with LN 42 + 43 | Two `RecordingDownload` intents (one per LN); both reach Complete; both extracted directories contain expected content |
| Replay when target already has extracted copy | Run replay; replay again | Second replay: agent updates `LastAccessedAt`, acks Complete immediately; no re-download (verify zero new chunks read from master) |
| Replay unknown sessionId | — | 404 |
| Replay specific LN not in session | Session has LN 42; replay `[43]` | 400 or per-LN failure intent — whichever the production behaviour is |
| Replay a Partial session | Session finalized with `status: "Partial"`, missing LN 43; replay `[42, 43]` | LN 42 succeeds; LN 43's intent fails with "zip not present on NAS" |
| Replay state-machine kind | — | `intent.Kind == "RecordingDownload"` (NOT `"Deploy"`) |

### 6.8 Delete and Eviction Broadcast

| Scenario | Setup | Assertion |
|---|---|---|
| Delete finalized session, no agents have extracted copies | Seed session; delete | Session folder moved to `_trash/{ts}-{sid}`; `EvictSession` intents created for every agent; agents ack Complete as no-ops |
| Delete with agents having extracted copies | Seed session; replay to both agents; delete | NAS folder → trash; all agents' `recordings/{sid}/` directories removed; `ExtractedRecording` rows for sid cleared; agents ack Complete |
| Delete with in-flight upload | LN 43 mid-upload; attempt delete | 409 from delete; session unchanged; upload continues |
| Trash retention | After delete, `_trash/{ts}-{sid}` present; wait `TrashRetentionHours` | Trash entry cleaned up (Phase 11 actually owns the long-term clean-up, but Phase 8 tests verify the timestamp-prefixed move into trash) |

### 6.9 Node-Local Recording GC

| Scenario | Setup | Assertion |
|---|---|---|
| Fill agent's recording cache past watermark | Seed 10× 5 MB sessions; replay each to one agent with `Recordings.MaxCacheGB=0.025` (25 MB) | Cache stays under watermark; oldest sessions moved to agent's `_trash/`; newest preserved as `Cached` |
| ActiveReads protection | Hold `ActiveReads > 0` on one extracted recording via the test-only knob; replay enough sessions to trigger eviction | The protected entry is preserved; eviction picks the next LRU |
| MinRecordingAgeMinutes respected | Non-zero `MinRecordingAgeMinutes`; replay many sessions in quick succession | Recently-extracted ones skipped in first eviction round; older ones evicted first |
| EvictSession + GC interaction | Agent has session in cache; operator deletes session on master | `EvictSession` removes the extracted copy regardless of `ActiveReads` or `MinRecordingAge`; deletion is operator-driven, not GC-driven |
| Trash retention on agent | After eviction, `_trash/` populated; wait `TrashRetentionHours` | Trash cleared |

### 6.10 Diagnostic Visibility

| Scenario | Assertion |
|---|---|
| In-progress session visible | `diagnostic.recordings.sessions[]` shows status: Pending with completed/expected nodes |
| Per-LN upload intent visible with chunk progress | `diagnostic.recordings.uploadIntents[]` shows `nextChunkIndex`, `totalChunks`, `bytesUploaded` |
| Finalized session visible | After finalize, status shows Complete or Partial |
| Agent extracted-recording cache visible | After replay, `agentRecordingCaches[]` shows per-LN extracted entries |

---

## 7. Assertion Patterns

### 7.1 Per-LN Upload Lifecycle and Content Verification

```csharp
[Fact]
[Trait("Phase", "8")]
public async Task Recording_PerLnUpload_LifecycleToReplay()
{
    var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var sessionId = Guid.NewGuid().ToString();
    var content42 = RecordingDataGenerator.DeterministicBytes(size: 1_000_000, seed: 42);
    var content44 = RecordingDataGenerator.DeterministicBytes(size: 1_000_000, seed: 44);

    // Both fake-apps declare their LN's contribution
    await cluster.FakeApp(42).DeclareRecordingAsync(sessionId,
        new[] { new DeclaredFile("recording.bin", content42) });
    await cluster.FakeApp(44).DeclareRecordingAsync(sessionId,
        new[] { new DeclaredFile("recording.bin", content44) });

    // Wait for both per-LN uploads to complete
    var complete42 = await cluster.FakeApp(42).WaitForUploadCompleteAsync(sessionId,
        timeout: TimeSpan.FromSeconds(30));
    var complete44 = await cluster.FakeApp(44).WaitForUploadCompleteAsync(sessionId,
        timeout: TimeSpan.FromSeconds(30));

    Assert.Equal("Complete", complete42.State);
    Assert.Equal("Complete", complete44.State);

    // Per-LN zips exist on NAS
    FsAssertions.FileExists(cluster.Fs.Recordings.NasNodeZip(sessionId, 42));
    FsAssertions.FileExists(cluster.Fs.Recordings.NasNodeZip(sessionId, 44));

    // Session is still Pending (not finalized)
    var detail = await cluster.MasterClient.GetSessionAsync(sessionId);
    Assert.Equal("Pending", detail.Summary.Status);
    Assert.Equal(new[] { 42, 44 }.OrderBy(x => x),
                 detail.Summary.ParticipatingNodes.OrderBy(x => x));

    // Finalize with both LNs complete
    var finalize = await cluster.MasterClient.FinalizeSessionAsync(sessionId);
    Assert.Equal("Complete", finalize.Status);
    Assert.Empty(finalize.MissingNodes);

    // _session.json on NAS
    var sessionJsonPath = cluster.Fs.Recordings.NasSessionMarker(sessionId);
    FsAssertions.FileExists(sessionJsonPath);
    var sessionJson = JsonDocument.Parse(await File.ReadAllTextAsync(sessionJsonPath));
    Assert.Equal("Complete", sessionJson.RootElement.GetProperty("status").GetString());

    // Replay both LNs back to their hosting agents (round-trip)
    var replay = await cluster.MasterClient.ReplaySessionAsync(
        new ReplayRequest(sessionId, new[] { 42, 44 }));

    foreach (var intent in replay.Intents)
    {
        Assert.Equal("RecordingDownload",
            (await cluster.MasterClient.GetIntentAsync(intent.IntentId)).Kind);
    }

    await cluster.EventuallyAsync(async () =>
    {
        foreach (var intent in replay.Intents)
        {
            var i = await cluster.MasterClient.GetIntentAsync(intent.IntentId);
            if (i.State != "Complete") return false;
        }
        return true;
    },
    timeout: TimeSpan.FromSeconds(30),
    description: "all RecordingDownload intents reach Complete");

    // Content match: read extracted recording on each agent, compare byte-for-byte
    var hostOf42 = cluster.AgentHostingLn(42).AgentId;
    var hostOf44 = cluster.AgentHostingLn(44).AgentId;

    var extracted42 = Path.Combine(
        cluster.Fs.Recordings.AgentExtractedRecordingDir(hostOf42, sessionId, 42),
        "recording.bin");
    var extracted44 = Path.Combine(
        cluster.Fs.Recordings.AgentExtractedRecordingDir(hostOf44, sessionId, 44),
        "recording.bin");

    Assert.Equal(content42, await File.ReadAllBytesAsync(extracted42));
    Assert.Equal(content44, await File.ReadAllBytesAsync(extracted44));
}
```

### 7.2 Finalize-With-Missing — 409 vs `?force=true` → Partial

```csharp
[Fact]
[Trait("Phase", "8")]
public async Task Recording_FinalizeWithMissing_Returns409OrPartialWithForce()
{
    var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var sessionId = Guid.NewGuid().ToString();
    var content = RecordingDataGenerator.DeterministicBytes(1_000_000, seed: 1);

    // Inject chunk-write delay on master for LN 44 so its upload stays in-flight
    await cluster.MasterClient.SetTestKnobAsync("Cache.UpstreamReadDelayMs", "5000");

    // Declare both
    await cluster.FakeApp(42).DeclareRecordingAsync(sessionId,
        new[] { new DeclaredFile("recording.bin", content) });
    await cluster.FakeApp(44).DeclareRecordingAsync(sessionId,
        new[] { new DeclaredFile("recording.bin", content) });

    // Wait only for LN 42 to complete
    await cluster.FakeApp(42).WaitForUploadCompleteAsync(sessionId);

    // Attempt finalize without force — should 409 with missingNodes=[44]
    var ex = await Assert.ThrowsAsync<HttpRequestException>(async () =>
    {
        await cluster.MasterClient.FinalizeSessionAsync(sessionId);
    });
    Assert.Contains("409", ex.Message);

    // _session.json should not yet exist
    FsAssertions.FileDoesNotExist(cluster.Fs.Recordings.NasSessionMarker(sessionId));

    // Finalize with force — should produce Partial
    var forced = await cluster.MasterClient.FinalizeSessionAsync(sessionId, force: true);
    Assert.Equal("Partial", forced.Status);
    Assert.Contains(44, forced.MissingNodes);

    var sessionJson = JsonDocument.Parse(
        await File.ReadAllTextAsync(cluster.Fs.Recordings.NasSessionMarker(sessionId)));
    Assert.Equal("Partial", sessionJson.RootElement.GetProperty("status").GetString());
    Assert.Contains(44,
        sessionJson.RootElement.GetProperty("missingNodes").EnumerateArray().Select(e => e.GetInt32()));

    // LN 42's zip is on NAS; LN 44's zip is NOT
    FsAssertions.FileExists(cluster.Fs.Recordings.NasNodeZip(sessionId, 42));
    FsAssertions.FileDoesNotExist(cluster.Fs.Recordings.NasNodeZip(sessionId, 44));
}
```

The test maps the older test design's `Normal`/`Forced` `finalizationMode` to the canonical `Complete`/`Partial` `status`. The earlier "force-finalize preserves partial accumulated bytes from a single LN" semantics doesn't exist in the system design — there's no master-side append buffer to preserve. Force-finalize at the session level means "produce a session marker that omits LNs which never completed their per-LN upload."

### 7.3 Master Restart Mid-Upload — Resume

```csharp
[Fact]
[Trait("Phase", "8")]
public async Task Recording_MasterRestartMidUpload_ResumesFromLastChunk()
{
    var topo = TestClusterTopologyBuilder.CooperativeSingleLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var sessionId = Guid.NewGuid().ToString();
    // 70 MB content forces a 2-chunk upload at the 64 MB chunk size
    var content = RecordingDataGenerator.DeterministicBytes(70_000_000, seed: 7);

    // Slow chunk writes so we have time to kill the master
    await cluster.MasterClient.SetTestKnobAsync("Cache.UpstreamReadDelayMs", "2000");

    await cluster.FakeApp(42).DeclareRecordingAsync(sessionId,
        new[] { new DeclaredFile("recording.bin", content) });

    // Wait until first chunk is committed
    await cluster.EventuallyAsync(async () =>
    {
        var progress = await cluster.FakeApp(42).GetUploadProgressAsync();
        return progress.Any(p => p.SessionId == sessionId && p.NextChunkIndex >= 1);
    },
    timeout: TimeSpan.FromSeconds(20),
    description: "agent committed chunk 0");

    // Hard-kill master mid-upload
    cluster.Master.Kill();
    await cluster.Master.StartAsync(CancellationToken.None);

    // Drop the delay so the resume completes promptly
    await cluster.MasterClient.SetTestKnobAsync("Cache.UpstreamReadDelayMs", "0");

    // Upload should resume; eventually complete
    var completion = await cluster.FakeApp(42).WaitForUploadCompleteAsync(sessionId,
        timeout: TimeSpan.FromSeconds(60));

    Assert.Equal("Complete", completion.State);
    Assert.Equal(70_000_000, completion.TotalBytes);

    // Zip on NAS, byte-equal extracted content after replay
    FsAssertions.FileExists(cluster.Fs.Recordings.NasNodeZip(sessionId, 42));

    await cluster.MasterClient.FinalizeSessionAsync(sessionId);

    var replay = await cluster.MasterClient.ReplaySessionAsync(
        new ReplayRequest(sessionId, new[] { 42 }));
    await cluster.EventuallyAsync(async () =>
        (await cluster.MasterClient.GetIntentAsync(replay.Intents[0].IntentId)).State == "Complete",
        timeout: TimeSpan.FromSeconds(60),
        description: "replay completes");

    var extracted = Path.Combine(
        cluster.Fs.Recordings.AgentExtractedRecordingDir("SIM-01", sessionId, 42),
        "recording.bin");
    Assert.Equal(content, await File.ReadAllBytesAsync(extracted));
}
```

The test verifies the system design's resume contract (§3.5): chunks already in master `_staging/` survive master restart and the agent resumes from `NextChunkIndex`. This is observably different from the older test design's "master crash loses the session" model — that contract applied to a master-side append buffer that doesn't exist in this design. Per-chunk staging on NAS is durable.

### 7.4 Concurrent Multi-LN Upload

```csharp
[Fact]
[Trait("Phase", "8")]
public async Task Recording_ConcurrentMultiLn_AllLnsAssembledIndependently()
{
    var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var sessionId = Guid.NewGuid().ToString();
    var content42 = RecordingDataGenerator.DeterministicBytes(500_000, seed: 42);
    var content44 = RecordingDataGenerator.DeterministicBytes(500_000, seed: 44);

    // Declare in parallel
    await Task.WhenAll(
        cluster.FakeApp(42).DeclareRecordingAsync(sessionId,
            new[] { new DeclaredFile("recording.bin", content42) }),
        cluster.FakeApp(44).DeclareRecordingAsync(sessionId,
            new[] { new DeclaredFile("recording.bin", content44) }));

    // Wait for both in parallel
    await Task.WhenAll(
        cluster.FakeApp(42).WaitForUploadCompleteAsync(sessionId,
            timeout: TimeSpan.FromSeconds(30)),
        cluster.FakeApp(44).WaitForUploadCompleteAsync(sessionId,
            timeout: TimeSpan.FromSeconds(30)));

    // Both zips on NAS with distinct content
    var zip42 = cluster.Fs.Recordings.NasNodeZip(sessionId, 42);
    var zip44 = cluster.Fs.Recordings.NasNodeZip(sessionId, 44);
    FsAssertions.FileExists(zip42);
    FsAssertions.FileExists(zip44);

    // Extract each zip in-memory and verify content (no cross-contamination)
    var extracted42 = await ZipTestHelper.ExtractEntryAsync(zip42, "recording.bin");
    var extracted44 = await ZipTestHelper.ExtractEntryAsync(zip44, "recording.bin");
    Assert.Equal(content42, extracted42);
    Assert.Equal(content44, extracted44);

    Assert.NotEqual(extracted42, extracted44);

    // Session details show both LNs as Complete
    var detail = await cluster.MasterClient.GetSessionAsync(sessionId);
    Assert.All(detail.UploadIntents, intent => Assert.Equal("Complete", intent.State));
}
```

### 7.5 Node-Local Recording GC

```csharp
[Fact]
[Trait("Phase", "8")]
public async Task RecordingGC_OverWatermark_EvictsLRU()
{
    var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode()
        .WithAgentConfig("SIM-02", c =>
        {
            c.Recordings.MaxCacheGB             = 0.005;     // 5 MB
            c.Recordings.WatermarkPercent       = 80;
            c.Recordings.MinRecordingAgeMinutes = 0;
            c.Recordings.TrashRetentionHours    = 0.0167;    // 1 min
        });
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Seed 10 sessions on NAS directly (bypassing live upload for speed)
    var sessions = new List<PreparedSession>();
    for (int i = 0; i < 10; i++)
    {
        sessions.Add(await PreparedSessions.SeedSessionOnNasAsync(cluster, new[]
        {
            new PreparedSessionNode(LogicalNodeId: 44, RelativePath: "recording.bin",
                Content: RecordingDataGenerator.DeterministicBytes(1_000_000, seed: i))
        }));
    }

    // Replay each in sequence to SIM-02 (hosts LN 44) → triggers GC after the first few
    foreach (var s in sessions)
    {
        var replay = await cluster.MasterClient.ReplaySessionAsync(
            new ReplayRequest(s.SessionId, new[] { 44 }));
        await cluster.EventuallyAsync(async () =>
            (await cluster.MasterClient.GetIntentAsync(replay.Intents[0].IntentId)).State == "Complete",
            description: $"replay {s.SessionId[..8]} reaches Complete");
    }

    // Agent's recording cache should be at/under watermark
    var agentState = await cluster.AgentClient("SIM-02").GetStateAsync();
    var cacheTotal = agentState.RecordingsCacheState.TotalSizeBytes;
    Assert.True(cacheTotal < 5_000_000 * 0.9,
        $"cache size {cacheTotal} over watermark");
    Assert.True(agentState.RecordingsCacheState.Extracted.Count <= 5,
        $"expected ≤5 cached recordings after eviction, saw {agentState.RecordingsCacheState.Extracted.Count}");

    // Most recent should still be cached; oldest gone
    var newest = sessions[^1];
    Assert.Contains(agentState.RecordingsCacheState.Extracted,
        e => e.SessionId == newest.SessionId && e.LogicalNodeId == 44);
    var oldest = sessions[0];
    Assert.DoesNotContain(agentState.RecordingsCacheState.Extracted,
        e => e.SessionId == oldest.SessionId && e.LogicalNodeId == 44);
}
```

### 7.6 Delete and EvictSession Broadcast

```csharp
[Fact]
[Trait("Phase", "8")]
public async Task Recording_DeleteSession_BroadcastsEvictAndRemovesNasCopy()
{
    var topo = TestClusterTopologyBuilder.CooperativeMultiLogicalNode();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    // Seed and replay to both agents
    var session = await PreparedSessions.SeedSessionOnNasAsync(cluster, new[]
    {
        new PreparedSessionNode(42, "recording.bin",
            RecordingDataGenerator.DeterministicBytes(500_000, seed: 1)),
        new PreparedSessionNode(44, "recording.bin",
            RecordingDataGenerator.DeterministicBytes(500_000, seed: 2)),
    });

    var replay = await cluster.MasterClient.ReplaySessionAsync(
        new ReplayRequest(session.SessionId, new[] { 42, 44 }));
    await cluster.EventuallyAsync(async () =>
    {
        foreach (var i in replay.Intents)
            if ((await cluster.MasterClient.GetIntentAsync(i.IntentId)).State != "Complete")
                return false;
        return true;
    },
    timeout: TimeSpan.FromSeconds(30),
    description: "replays complete");

    // Verify extracted directories exist on both agents
    var host42 = cluster.AgentHostingLn(42).AgentId;
    var host44 = cluster.AgentHostingLn(44).AgentId;
    FsAssertions.DirectoryExists(cluster.Fs.Recordings.AgentExtractedRecordingDir(host42, session.SessionId, 42));
    FsAssertions.DirectoryExists(cluster.Fs.Recordings.AgentExtractedRecordingDir(host44, session.SessionId, 44));

    // Delete the session
    await cluster.MasterClient.DeleteSessionAsync(session.SessionId);

    // NAS folder moved to trash
    FsAssertions.DirectoryDoesNotExist(cluster.Fs.Recordings.NasSessionDir(session.SessionId));
    Assert.NotEmpty(Directory.GetDirectories(cluster.Fs.Recordings.NasTrashRoot)
        .Where(d => Path.GetFileName(d).Contains(session.SessionId)));

    // Eventually both agents process EvictSession and clear their extracted copies
    await cluster.EventuallyAsync(async () =>
    {
        return !Directory.Exists(cluster.Fs.Recordings.AgentExtractedRecordingDir(host42, session.SessionId, 42))
            && !Directory.Exists(cluster.Fs.Recordings.AgentExtractedRecordingDir(host44, session.SessionId, 44));
    },
    timeout: TimeSpan.FromSeconds(15),
    description: "EvictSession reaches all agents and they remove their extracted copies");
}
```

---

## 8. Logging and Diagnostics

### 8.1 Recording Activity in Diagnostic Bundle

Per §4.4, the diagnostic bundle's `recordings` section gives an AI agent inspecting a failed Phase 8 test the full picture: session-level state, per-LN upload intents with chunk progress, and per-agent extracted-recording caches. Combined with the standard `intents[]` section (`RecordingUpload` and `RecordingDownload` intents appear there with state transitions) and the `chunkStates` view from Phase 7 (large recordings transfer in chunks that show up here on the upload side), the failure picture is complete.

### 8.2 Per-Upload and Per-Replay Traces

The master logs (Phase 8 trace events, all structured JSON):

- Session created: `{ sessionId, firstLogicalNodeId, createdAt }`
- Per-LN upload declared: `{ intentId, sessionId, logicalNodeId, declaredFiles[], declaredTotalSize }`
- Per-chunk PUT received: `{ sessionId, logicalNodeId, chunkIndex, chunkBytes, chunkHash }` (Debug level — high volume)
- Complete received: `{ sessionId, logicalNodeId, totalChunks, totalBytes, finalSHA256, nasPath, durationMs }`
- Finalize triggered: `{ sessionId, status: "Complete"|"Partial", missingNodes }`
- Replay requested: `{ sessionId, logicalNodeIds[], createdIntents[] }`
- Session deleted: `{ sessionId, evictTargets: [...agentIds] }`

The agent logs:

- Upload command received: `{ intentId, sessionId, logicalNodeId, declaredFiles[] }`
- Zip preparation complete: `{ sessionId, logicalNodeId, tempZipPath, tempZipBytes, totalChunks }`
- Chunk PUT: `{ chunkIndex, chunkBytes, durationMs, response }` (Debug)
- Complete posted: `{ sessionId, logicalNodeId, durationMs }`
- Download command received (replay): `{ intentId, sessionId, logicalNodeId }`
- Extracted: `{ sessionId, logicalNodeId, localPath, bytesExtracted }`
- EvictSession processed: `{ sessionId, removedLns[] }`

### 8.3 Failure-Capture: Recording Staging and NAS Snapshot

Per §4.6, master's `/NAS/Recordings/_staging/` directory and the in-progress `/NAS/Recordings/{sid}/` per-LN zips are copied (sparse-aware, per Phase 7 §8.3) on failure. For a test that fails on "session never finalized," inspecting the staging directory shows which chunks were in flight; for tests failing on "replay produced wrong bytes," the canonical zip on NAS and the agent's extracted directory are both preserved for diff.

### 8.4 Recording Cache State Per Agent

Agent's `/api/test/state/agent` gains a `recordingsCacheState` field (parallel to Phase 5's relay cache state on relays). For tests that fail on "eviction took the wrong recording" or "EvictSession didn't reach this agent," inspecting per-agent state shows the per-(sessionId, logicalNodeId) entries with state, size, ActiveReads, and LastAccessedAt.

---

## 9. CI/CD Integration

### 9.1 Phase 8 Workflow

```yaml
# .github/workflows/phase8-tests.yml
name: Phase 8 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase8:
    runs-on: windows-latest
    timeout-minutes: 30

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

      - name: Run Phase 1-8 tests (excluding Heavy)
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-8

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase8-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase8-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Heavy Workflow

The nightly heavy job (introduced in Phase 5 / extended in Phase 7) extends to Phase 8 — the 1 GB sparse per-LN upload test is included. It exercises 16 chunks per LN at the 64 MB chunk size.

### 9.3 Resource Bounds

Phase 8's largest standard topology is `CooperativeMultiLogicalNode` at 7 processes — same as Phase 6. Recording-data sizes are kept modest (≤ 70 MB per LN) for the standard suite to exercise the chunk-boundary case; Heavy tests use sparse 1 GB per LN.

### 9.4 Local Developer Usage

```pwsh
.\scripts\run-tests.ps1 -Phase 8                  # only Phase 8, exclude Heavy
.\scripts\run-tests.ps1 -Phase 8 -IncludeHeavy    # include 1 GB sparse upload
.\scripts\run-tests.ps1 -Phase 1-8                # full regression
```

Timeout budgets: Phase 8 standard ~3 minutes, Phase 1-8 combined ~18 minutes.

---

## 10. Implementation Sequence

1. **DTOs**: `DeclareRecordingRequest/Response`, `FinalizeSessionRequest`, `FinalizeResult`, `SessionSummary`, `SessionDetail`, `UploadIntentSummary`, `ReplayRequest/Response`, `ReplayIntent`, `RecordingUploadProgress`, `UploadCompletion`. Round-trip serialization tests.

2. **`RecordingsLayout` helpers** — paths for `_staging/`, per-LN zips, `_session.json`, `_trash/`, agent extracted dirs. Unit tests.

3. **`RecordingDataGenerator`** — deterministic byte generation, sparse zeros, pattern. Unit tests on seed reproducibility.

4. **`TestMasterClient` recording endpoints** — wrap `POST /api/recordings`, finalize, sessions GET/DELETE, replay. Tests against a running master.

5. **`FakeAppHandle` recording methods** — `DeclareRecordingAsync`, `WaitForUploadCompleteAsync`, `GetUploadProgressAsync`. Tests.

6. **`PreparedSessions.SeedSessionOnNasAsync`** — direct-NAS session seeding (per-LN zips + `_session.json`), bypassing live upload. Test that seeded sessions are replay-able.

7. **Master-side production endpoints**: `POST /api/recordings`, `PUT /content/recordings/{sid}/{ln}/chunks/{N}`, `POST /content/recordings/{sid}/{ln}/complete`, `POST /api/sessions/{id}/finalize`, `GET /api/sessions[?status=...]`, `GET /api/sessions/{id}`, `DELETE /api/sessions/{id}`, `POST /api/recordings/replay`. Wired to internal services. HTTP tests via TestMasterClient.

8. **First end-to-end Phase 8 test**: §7.1 multi-LN lifecycle. Validates declare → zip → chunked upload → assemble on NAS → finalize → replay → byte-for-byte content match.

9. **Finalize variants test** (§7.2 / §6.5): 409 without force; Partial with force; expectedNodes override.

10. **Chunked upload at boundary**: 70 MB per-LN upload exercises 2-chunk path. Verify per-chunk SHA-256 validation, complete endpoint's finalSHA256 check.

11. **Resume across agent restart** (§6.3): kill agent mid-upload, observe `RecordingUploadJob` hydration and chunk-index resume.

12. **Resume across master restart** (§7.3 / §6.4): kill master mid-upload, observe agent's reconnect-and-resume; verify chunks in `_staging/` survived.

13. **Master startup cleanup** (§6.4 last row): orphan `_staging/` directory deleted on master startup when no corresponding intent exists.

14. **Concurrent multi-LN upload** test (§7.4).

15. **Replay tests** (§6.7): per-LN replay; replay-when-already-extracted; replay of Partial session; `intent.Kind == "RecordingDownload"`.

16. **Delete + EvictSession** test (§7.6).

17. **Cross-segment replay** — session on NAS, replay target in a different segment. Verifies the master directly streams from NAS to a remote agent.

18. **Node-local recording GC** (§7.5) — watermark eviction, ActiveReads protection, MinRecordingAge respect, trash retention.

19. **Heavy: 1 GB sparse per-LN upload** test — uses `RecordingDataGenerator.ZeroBytes` plus framework's sparse-write helper.

20. **Diagnostic-bundle `recordings` section** populated. Tests.

21. **Failure-capture extensions** — sparse-aware copy of `_staging/`, per-LN zips on NAS, agent extracted dirs. Tests with deliberate failure.

22. **Phase 8 workflow YAML** committed; heavy job updated.

After step 22, Phase 8 testing is complete.

---

## 11. Locked Decisions

**The session is a per-LN file collection on NAS**, not a single recording bundle. Each LN that participates writes exactly one zip into `/NAS/Recordings/{sessionId}/{logicalNodeId}.zip`. `_session.json` is the session-level marker indicating the session is finalized. No pseudo-bundle, no synthetic `recording-{sessionId}` ID, no bundle-shaped manifest. This matches Phase 8 system design §5.1.

**`POST /api/recordings` is the declaration endpoint; chunked PUTs are the data plane.** The fake-app does NOT push raw bytes to the master via an append endpoint. The fake-app declares the files it wants recorded (paths and sizes); the production agent then zips them locally and chunk-uploads to the master via `PUT /content/recordings/{sid}/{ln}/chunks/{N}` + `POST .../complete`. Tests drive this through `FakeAppHandle.DeclareRecordingAsync` and observe the production path executing end-to-end.

**Upload is resumable across both agent and master restart.** Agent's `RecordingUploadJob` row holds `NextChunkIndex`; master's `_staging/{sid}/{ln}/chunks/` is the source of truth for "what's been received." Resume works because chunks are idempotent: re-PUTting an already-received chunk returns 204. Tests verify this for both restart directions (§7.3 and §6.3/§6.4). The older "master crash loses session" model was specific to a master-side append buffer that doesn't exist in this design.

**Session status is `Complete` or `Partial`, persisted in `_session.json`.** This replaces the older `Normal` / `Forced` `finalizationMode` terminology. Same semantics — a Partial session is the one created by `?force=true` while some LNs were still pending — but the canonical field name is `status` and the canonical values are `Complete` and `Partial`. `Pending` exists only as in-memory state on the master before finalize; `_session.json` is never written with `Pending`.

**Replay is a `RecordingDownload` intent, NOT a `Deploy` intent.** Recordings don't go through the bundle activation machinery (no version, no junction repointing, no Active state on the agent's bundle table). Per-LN download into `recordings/{sessionId}/{logicalNodeId}/` is a separate flow with its own short-lived state machine. Tests assert on `intent.Kind == "RecordingDownload"`.

**Master streams replays directly from NAS — no pull cache for recordings.** Per system design §7.3, the master's pull cache (Phase 4) does not cache recordings. Tests verify that repeated replays of the same session result in repeated NAS reads on the master side; the CAL invariant for bundles does not apply to recordings.

**Deletion is the only mechanism that removes recordings from NAS.** Phase 11 GC explicitly does not touch recordings (Phase 11 §5.3). Tests verify `DELETE /api/sessions/{id}` is the path; trash retention (7 days production, ~1 minute in tests) gives an operator a recovery window via manual move from `_trash/`.

**`EvictSession` is broadcast to all agents on delete.** Agents that have the session extracted remove `recordings/{sid}/` and the corresponding `ExtractedRecording` rows; agents without the session ack Complete as a no-op. Idempotent. Tests verify the broadcast reaches every agent regardless of whether they held the session.

**Per-fake-app drives recordings via its logical node identity.** The fake-app process's `logicalNodeId` is baked into every recording declaration — tests don't need to plumb it explicitly. `FakeAppHandle.DeclareRecordingAsync(sessionId, files)` uses the fake-app's known LN.

**Direct master-client path is also available.** `TestMasterClient.DeclareRecordingAsync` accepts an explicit `(sessionId, logicalNodeId)` pair — useful for tests that exercise listing, finalize-gate, or delete behaviour without driving real upload payload.

**Agent recording cache is parallel to relay cache in shape, but keyed differently.** Same GC mechanism (watermark, LRU, ActiveReads protection, MinAge, trash retention). Keyed on `(sessionId, logicalNodeId)` rather than `(bundleId, version)`. Same observability via test state endpoints. Tests reuse the Phase 5 GC test pattern with recording-specific assertions.

**Recording sizes in standard tests are 1–70 MB per LN.** Real bytes via `RecordingDataGenerator.DeterministicBytes` so content verification is meaningful. The 70 MB size exercises the 64 MB chunk boundary (two chunks per LN). The 1 GB sparse Heavy test exercises the chunked upload pathway at production scale (16 chunks).

**Failure-capture is sparse-aware** — directly inherits Phase 7's mechanism (§8.3). Failure artifacts stay compact even when the test exercised gigabyte-scale per-LN uploads.

**Replay state assertions use the `RecordingDownload` intent**, not bundle state. A replay's progress on a target agent is queried via `GetIntentAsync(intentId)` and verified by checking `recordings/{sessionId}/{logicalNodeId}/` for extracted files. No `GetBundleStateAsync` lookup for recordings — they aren't bundles.
