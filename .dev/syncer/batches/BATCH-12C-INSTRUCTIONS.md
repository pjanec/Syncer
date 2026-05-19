# BATCH-12C Corrective Instructions — Phase 8 Fixes

**Batch:** BATCH-12C  
**Type:** Corrective (addresses BATCH-12 CHANGES_REQUIRED review)  
**Review:** `.dev/syncer/reviews/BATCH-12-REVIEW.md`

---

## Summary of Required Fixes

BATCH-12 delivered a working but **incomplete** Phase 8. Three production code issues must be fixed, and ~15 missing tests must be added.

**Read the review first:** `d:\Work\Syncer\.dev\syncer\reviews\BATCH-12-REVIEW.md`

---

## Fix 1: `SessionStatus` Enum — Match Design Spec

**File: `src/SyncSystem.Master/Models/Models.cs`**

Change:
```csharp
public enum SessionStatus { Active, Finalized, Deleted }
```

To:
```csharp
public enum SessionStatus { Pending, Complete, Partial, Deleted }
```

- `Pending` = session created, uploads in progress (was `Active`)
- `Complete` = all expected nodes uploaded; finalized normally (was `Finalized`)
- `Partial` = finalized with `?force=true` and some nodes missing (new)
- `Deleted` = session deleted by operator (keep as-is — useful tracking state)

Update `SessionService.cs`: initialize new sessions as `Pending`; set to `Complete` on normal finalize, `Partial` on forced finalize.

---

## Fix 2: Finalize Endpoint — Body, `?force`, `_session.json`, Correct Response

### 2a: Accept request body and `?force` query param

**File: `src/SyncSystem.Master/Endpoints/RecordingsEndpoints.cs`**

The finalize endpoint currently has no body and no query param. Change it to:

```csharp
app.MapPost("/api/sessions/{sessionId}/finalize", async (
    string sessionId,
    [FromQuery] bool force = false,
    [FromBody] FinalizeSessionBody? body = null,
    ISessionService sessionService,
    CancellationToken ct) =>
{
    var result = await sessionService.FinalizeAsync(sessionId, force, body?.ExpectedNodes, ct);
    return result switch
    {
        { NotFound: true }    => Results.NotFound(),
        { Conflict: true, MissingNodes: var m, PendingIntents: var p }
                              => Results.Conflict(new { missingNodes = m, pendingIntents = p }),
        _                     => Results.Ok(new {
                                    status       = result.Status.ToString(),
                                    finalizedAt  = result.FinalizedAt,
                                    missingNodes = result.MissingNodes
                                 })
    };
});

public sealed record FinalizeSessionBody(IReadOnlyList<int>? ExpectedNodes = null);
```

### 2b: Update `ISessionService.FinalizeAsync`

**File: `src/SyncSystem.Master/Services/SessionService.cs`**

Change signature:
```csharp
Task<FinalizeResult> FinalizeAsync(string sessionId, bool force, IReadOnlyList<int>? expectedNodes, CancellationToken ct);
```

Return type:
```csharp
public sealed record FinalizeResult(
    bool NotFound = false,
    bool Conflict = false,
    SessionStatus Status = SessionStatus.Pending,
    DateTimeOffset? FinalizedAt = null,
    IReadOnlyList<int>? MissingNodes = null,
    IReadOnlyList<string>? PendingIntents = null);
```

Logic:
```csharp
public async Task<FinalizeResult> FinalizeAsync(string sessionId, bool force, IReadOnlyList<int>? expectedNodes, CancellationToken ct)
{
    await _lock.WaitAsync(ct);
    try
    {
        var session = await _repo.GetAsync(sessionId, ct);
        if (session is null) return new FinalizeResult(NotFound: true);
        if (session.Status == SessionStatus.Deleted) return new FinalizeResult(NotFound: true);
        if (session.Status is SessionStatus.Complete or SessionStatus.Partial)
            return new FinalizeResult(Status: session.Status, FinalizedAt: session.UpdatedAt,
                MissingNodes: [], PendingIntents: []); // idempotent

        // Optional expectedNodes override
        var expectedSet = expectedNodes?.ToHashSet()
            ?? session.ExpectedNodes?.ToHashSet()
            ?? session.UploadIntents.Select(u => u.LogicalNodeId).ToHashSet();

        var completedLns = session.UploadIntents
            .Where(u => u.State == "Complete")
            .Select(u => u.LogicalNodeId)
            .ToHashSet();

        var missing = expectedSet.Except(completedLns).ToList();
        var pendingIntents = session.UploadIntents
            .Where(u => u.State != "Complete" && expectedSet.Contains(u.LogicalNodeId))
            .Select(u => u.IntentId.ToString())
            .ToList();

        if (missing.Count > 0 && !force)
            return new FinalizeResult(Conflict: true, MissingNodes: missing, PendingIntents: pendingIntents);

        var status = missing.Count == 0 ? SessionStatus.Complete : SessionStatus.Partial;
        var finalizedAt = DateTimeOffset.UtcNow;

        // Write _session.json to NAS
        await WriteSessionJsonAsync(session.SessionId, expectedSet.ToList(), missing, status, finalizedAt, ct);

        session.Status = status;
        session.UpdatedAt = finalizedAt;
        await _repo.SaveAsync(session, ct);

        return new FinalizeResult(Status: status, FinalizedAt: finalizedAt, MissingNodes: missing);
    }
    finally { _lock.Release(); }
}
```

### 2c: Write `_session.json` to NAS

Add `WriteSessionJsonAsync` to `SessionService`:

```csharp
private async Task WriteSessionJsonAsync(
    Guid sessionId,
    IReadOnlyList<int> participatingNodes,
    IReadOnlyList<int> missingNodes,
    SessionStatus status,
    DateTimeOffset finalizedAt,
    CancellationToken ct)
{
    var sessionDir = Path.Combine(_recordingsNasRoot, sessionId.ToString());
    Directory.CreateDirectory(sessionDir);

    var json = JsonSerializer.Serialize(new
    {
        sessionId        = sessionId.ToString(),
        finalizedAt      = finalizedAt.ToString("O"),
        participatingNodes,
        status           = status.ToString(),
        missingNodes
    }, new JsonSerializerOptions { WriteIndented = true });

    var tmpPath  = Path.Combine(sessionDir, "_session.json.tmp");
    var finalPath = Path.Combine(sessionDir, "_session.json");
    await File.WriteAllTextAsync(tmpPath, json, ct);
    File.Move(tmpPath, finalPath, overwrite: true);
}
```

Add `_recordingsNasRoot` path from config injection (same `Recordings:NasRoot` used by the content endpoints).

### 2d: Update `TestMasterClient.FinalizeSessionAsync`

**File: `test/SyncSystem.Tests.Integration/Framework/TestMasterClient.cs`**

Update to send the body and query param:

```csharp
public async Task<FinalizeResult> FinalizeSessionAsync(
    string sessionId,
    FinalizeSessionRequest? request = null,
    bool force = false,
    CancellationToken ct = default)
{
    var url = $"/api/sessions/{sessionId}/finalize" + (force ? "?force=true" : "");
    var body = request is not null ? JsonContent.Create(request) : new StringContent("{}", Encoding.UTF8, "application/json");
    var resp = await _http.PostAsync(url, body, ct);
    resp.EnsureSuccessStatusCode();
    return (await resp.Content.ReadFromJsonAsync<FinalizeResult>(ct))!;
}
```

Update `FinalizeResult` DTO in `RecordingDtos.cs` to match:
```csharp
public sealed record FinalizeResult(
    string Status,
    DateTimeOffset FinalizedAt,
    IReadOnlyList<int> MissingNodes);
```

---

## Fix 3: Update Existing Tests for Corrected Status

**File: `test/SyncSystem.Tests.Integration/Phase8/Phase8IntegrationTests.cs`**

- P8T003 (`FinalizeFails_WhenUploadPending`): replace `try/catch` with proper 409 assertion:
  ```csharp
  // BEFORE (bad): try { await Master.FinalizeSessionAsync(sid); } catch { }
  // AFTER:
  var resp = await _http.PostAsync($"/api/sessions/{sessionId}/finalize", null, ct);
  Assert.Equal(409, (int)resp.StatusCode);
  ```
  *Or use `TestMasterClient.FinalizeSessionRawAsync(sessionId)` that returns `HttpResponseMessage`.*

- P8T004 (`FinalizeSucceeds`): change `Assert.Equal("Finalized", ...)` → `Assert.Equal("Complete", ...)`
- P8T012 (`MultiNodeFinalize`): same → `"Complete"`

---

## Missing Tests to Add

Add all of the following to `Phase8IntegrationTests.cs`. Keep `[Trait("Phase", "8")]` on each.

### Finalize edge cases

```csharp
[Fact(Timeout = 30_000)]
public async Task Recording_Finalize_Returns409_WithMissingNodesList()
{
    // Declare but don't wait for upload; call finalize immediately.
    // Assert response is 409; response body contains missingNodes list.
    // Use TestMasterClient raw HTTP to get the status code.
}

[Fact(Timeout = 15_000)]
public async Task Recording_Finalize_UnknownSession_Returns404()
{
    // FinalizeSessionAsync on unknown GUID → assert 404 HttpResponseMessage
}

[Fact(Timeout = 90_000)]
public async Task Recording_Finalize_Force_WritesPartialSessionJson()
{
    // MultiNodeTopo: declare for LN 1 and LN 2.
    // Wait for LN 1 upload to complete; LN 2 still pending.
    // Call FinalizeSessionAsync(sessionId, force: true)
    // Assert response status == "Partial" and missingNodes contains LN 2
    // Assert _session.json exists on NAS
    // Assert File.ReadAllText(_session.json) contains "Partial" and the missing LN
}

[Fact(Timeout = 90_000)]
public async Task Recording_Finalize_ExpectedNodesOverride()
{
    // MultiNodeTopo: declare for LN 1 and LN 2; wait for both to complete.
    // FinalizeSessionAsync with expectedNodes = [1] only.
    // Assert response status == "Complete", missingNodes empty.
    // Assert _session.json participatingNodes = [1]
}

[Fact(Timeout = 60_000)]
public async Task Recording_SessionJson_WrittenOnNasAfterFinalize()
{
    // Single-node: upload completes; finalize.
    // Assert _session.json file exists at cluster.Fs.Recordings.SessionJsonPath(sessionId)
    // Parse JSON; assert status == "Complete" and sessionId matches
}
```

### Session status filter

```csharp
[Fact(Timeout = 90_000)]
public async Task Recording_GetSessions_FilterByStatus()
{
    // Create 1 Pending session (upload not complete), 1 Complete session (finalized).
    // GET /api/sessions?status=pending → only Pending entry
    // GET /api/sessions?status=complete → only Complete entry
}
```

### Content verification (SYN-P8-006)

```csharp
[Fact(Timeout = 60_000)]
public async Task Recording_Replay_SingleLn_ContentMatchesByteForByte()
{
    // Single-node: declare 1 file with RecordingDataGenerator.DeterministicBytes(1_000_000, seed: 42)
    // Upload completes; finalize; replay.
    // Wait for agent to have extracted recording.
    // Read extracted file from AgentExtractedRecordingDir path.
    // Assert content == DeterministicBytes(1_000_000, seed: 42) byte-for-byte.
}

[Fact(Timeout = 90_000)]
public async Task Recording_Replay_Idempotent_NoRedownload()
{
    // Upload + finalize + replay (first time).
    // Wait for extraction.
    // Record master request count for /content/recordings/* before second replay.
    // Replay again.
    // Assert agent updates LastAccessedAt but makes no new request to master.
    // (Can verify by checking master access log or by confirming extracted time == first time)
}

[Fact(Timeout = 60_000)]
public async Task Recording_Replay_IntentKind_IsRecordingDownload()
{
    // Upload + finalize.
    // ReplaySessionAsync; get the returned intent.
    // GET /api/intents/{intentId} — assert Kind == "RecordingDownload" (NOT "Deploy")
}
```

### Error paths

```csharp
[Fact(Timeout = 30_000)]
public async Task Recording_Declare_UnknownLn_Returns400()
{
    // POST /api/recordings with logicalNodeId = 999 (not in site config)
    // Assert 400 response
    // Assert no session created in master state
}

[Fact(Timeout = 30_000)]
public async Task Recording_Delete_InFlightUpload_Returns409()
{
    // Declare and do NOT wait for upload to complete (declare files on disk but delay upload somehow
    //   — use network failure injection to slow it, or just attempt delete immediately after declare)
    // DELETE /api/sessions/{sid} while upload is Executing or Pending
    // Assert 409 response
    // Assert session still exists in master state
}
```

### Restart / resume tests (SYN-P8-008)

```csharp
[Fact(Timeout = 120_000)]
public async Task Recording_AgentRestart_MidUpload_ResumesFromNextChunk()
{
    // Upload a ~1 MB file (1 chunk for simple test).
    // After upload STARTS (agent is in Uploading state per DB), restart the agent.
    // Wait for upload to complete after restart.
    // Assert zip exists on NAS; job state = Complete.
    // (The key assertion is that the upload completes without error after restart)
}

[Fact(Timeout = 120_000)]
public async Task Recording_MasterRestart_MidUpload_ResumesFromStaging()
{
    // Use a 70 MB file so there are 2 chunks.
    // After first chunk is accepted by master (chunk 0 in _staging), restart master.
    // Wait for upload to complete after master restarts.
    // Assert zip exists on NAS.
    // Assert master _staging/{sid}/{ln}/chunks/ no longer exists (was cleaned up after complete).
}
```

### GC tests (SYN-P8-007)

```csharp
[Fact(Timeout = 120_000)]
public async Task RecordingGC_OverWatermark_EvictsLRU()
{
    // Configure agent with MaxCacheGB=0.005 (5 MB), WatermarkPercent=80, KeepLastNSessions=3
    // Use PreparedSessions.SeedSessionOnNasAsync for 6 sessions × 1 MB each (fast, no upload)
    // Replay all 6 sessions to same agent.
    // Wait for GC to run (trigger GC check via agent test endpoint or wait for periodic run).
    // Assert extracted recording count <= KeepLastNSessions (3)
    // Assert total cache size < 5_000_000 * 0.8
    // Assert newest session (by LastAccessedAt) still in cache
    // Assert oldest session not in cache (moved to _trash/)
}

[Fact(Timeout = 60_000)]
public async Task RecordingGC_ActiveReads_ProtectsEntry()
{
    // Seed 4 sessions; replay all to agent with KeepLastNSessions=2.
    // Pin ActiveReads=1 on the OLDEST session via agentClient.ModifyActiveReadsAsync.
    // Trigger GC.
    // Assert: oldest session still present (ActiveReads=1 protected it)
    // Assert: second-oldest session was evicted instead
}

[Fact(Timeout = 60_000)]
public async Task RecordingGC_EvictSession_IgnoresActiveReads()
{
    // Seed 1 session; replay to agent.
    // Pin ActiveReads=1 on that session via agentClient.ModifyActiveReadsAsync.
    // Finalize and DELETE session (operator eviction).
    // Assert: agent's extracted recording evicted despite ActiveReads=1
}
```

---

## Helper needed: `PreparedSessions.SeedSessionOnNasAsync`

This helper is mentioned in the design but may not be implemented. If missing, implement it:

```csharp
public static async Task<PreparedSession> SeedSessionOnNasAsync(
    TestCluster cluster,
    IReadOnlyList<PreparedSessionNode> nodes,
    CancellationToken ct = default)
{
    var sessionId = Guid.NewGuid().ToString();
    var sessionDir = Path.Combine(cluster.NasRoot, "Recordings", sessionId);
    Directory.CreateDirectory(sessionDir);

    foreach (var node in nodes)
    {
        var zipPath = Path.Combine(sessionDir, $"{node.LogicalNodeId}.zip");
        using var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create);
        var entry = zip.CreateEntry(node.RelativePath, CompressionLevel.Fastest);
        using var stream = entry.Open();
        await stream.WriteAsync(node.Content, ct);
    }

    // Write _session.json
    var json = JsonSerializer.Serialize(new {
        sessionId,
        finalizedAt = DateTimeOffset.UtcNow.ToString("O"),
        participatingNodes = nodes.Select(n => n.LogicalNodeId).ToArray(),
        status = "Complete",
        missingNodes = Array.Empty<int>()
    }, new JsonSerializerOptions { WriteIndented = true });
    await File.WriteAllTextAsync(Path.Combine(sessionDir, "_session.json"), json, ct);

    return new PreparedSession(sessionId, "Complete",
        nodes.ToDictionary(n => n.LogicalNodeId, n => n));
}
```

Also need `RecordingsLayout.SessionJsonPath`:
```csharp
public string SessionJsonPath(string sessionId) =>
    Path.Combine(NasRecordingsRoot, sessionId, "_session.json");
```

---

## Additional: `FinalizeSessionAsync` raw response for error tests

Add to `TestMasterClient`:
```csharp
public Task<HttpResponseMessage> FinalizeSessionRawAsync(
    string sessionId, bool force = false, FinalizeSessionRequest? body = null, CancellationToken ct = default)
{
    var url = $"/api/sessions/{sessionId}/finalize" + (force ? "?force=true" : "");
    var content = body is not null
        ? JsonContent.Create(body)
        : new StringContent("{}", Encoding.UTF8, "application/json");
    return _http.PostAsync(url, content, ct);
}
```

---

## Build and Test Commands

```powershell
cd d:\Work\Syncer
dotnet build SyncSystem.sln -c Debug
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=8" --logger "console;verbosity=normal"
dotnet test test\SyncSystem.Tests.Integration\SyncSystem.Tests.Integration.csproj -c Debug --filter "Phase=4|Phase=5|Phase=6|Phase=7" --no-build
```

**DO NOT run `[Trait("Heavy","true")]` tests.**

Target: **≥ 28 Phase 8 tests** passing (15 existing + ~13 new).

---

## Output

Write report to `d:\Work\Syncer\.dev\syncer\reports\BATCH-12C-REPORT.md`.  
Do NOT update TASK-TRACKER.md (tasks already marked complete from BATCH-12).
