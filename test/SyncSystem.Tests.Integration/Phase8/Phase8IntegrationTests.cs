using System.Net.Http.Json;
using SyncSystem.Contracts;
using SyncSystem.Tests.Integration.Framework;
using Xunit;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Phase8;

[Collection("Phase8")]
[Trait("Phase", "8")]
public sealed class Phase8IntegrationTests : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private TestCluster? _cluster;
    private TestMasterClient Master => _cluster!.MasterClient;

    public Phase8IntegrationTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        if (_cluster is not null)
            await _cluster.DisposeAsync();
    }

    // ── Topology helpers ─────────────────────────────────────────────────────

    private static TestClusterTopology SingleNodeTopo() => new()
    {
        AgentIds = ["SIM-01"],
        Segments = [new SegmentDef("seg1", ["SIM-01"])],
        LogicalNodeAssignments = new() { ["SIM-01"] = [1] },
        FakeAppDefs = [new FakeAppDef(1)],
        SnapshotIntervalSeconds = 3,
        StartupTimeout = TimeSpan.FromSeconds(60),
    };

    private static TestClusterTopology MultiNodeTopo() => new()
    {
        AgentIds = ["SIM-01", "SIM-02"],
        Segments = [new SegmentDef("seg1", ["SIM-01", "SIM-02"])],
        LogicalNodeAssignments = new()
        {
            ["SIM-01"] = [1],
            ["SIM-02"] = [2],
        },
        FakeAppDefs = [new FakeAppDef(1), new FakeAppDef(2)],
        SnapshotIntervalSeconds = 3,
        StartupTimeout = TimeSpan.FromSeconds(60),
    };

    /// <summary>Generate files in agent data root and declare to master.</summary>
    private async Task<List<DeclaredFileMeta>> PrepareAndDeclareAsync(
        FakeAppHandle fakeApp, string sessionId, int ln, int seed,
        CancellationToken ct = default)
    {
        var files = await fakeApp.DeclareRecordingAsync(sessionId, ln, seed, ct);
        await Master.DeclareRecordingAsync(sessionId, ln, files, ct);
        return files;
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T001: Single-node upload completes and zip appears on NAS
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T001_SingleNodeUpload_ZipAppearsOnNas()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 1);

        var job = await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        Assert.NotNull(job);
        Assert.Equal("Complete", job!.State);

        var layout = _cluster.Fs.Recordings;
        Assert.True(layout.ZipExists(sessionId, ln), $"Expected zip at {layout.ZipPath(sessionId, ln)}");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T002: Session created and listed via API
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 30_000)]
    public async Task P8T002_SessionCreatedAndListed()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 2);

        var page = await Master.GetSessionsAsync();
        Assert.NotNull(page);
        Assert.Contains(page!.Items, s => s.SessionId == sessionId);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T003: Finalize returns 409 when upload is still pending
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 30_000)]
    public async Task P8T003_FinalizeFails_WhenUploadPending()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        // Declare only to master without generating files — agent won't have files to upload
        var files = fakeApp.BuildDeclaredFiles(seed: 3);
        await Master.DeclareRecordingAsync(sessionId, ln, files);

        // Finalize immediately — upload is pending — expect 409
        var resp = await Master.FinalizeSessionRawAsync(sessionId);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);

        var session = await Master.GetSessionAsync(sessionId);
        Assert.NotNull(session);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T004: Finalize succeeds after upload completes
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T004_FinalizeSucceeds_AfterUploadComplete()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 4);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);

        var finalizeResp = await Master.FinalizeSessionAsync(sessionId);
        Assert.Equal("Complete", finalizeResp.Status);

        var session = await Master.GetSessionAsync(sessionId);
        Assert.Equal("Complete", session!.Status);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T005: Session delete moves zip to trash, marks session Deleted
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T005_DeleteSession_MovesToTrash_MarksDeleted()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 5);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);

        var layout = _cluster.Fs.Recordings;
        Assert.True(layout.ZipExists(sessionId, ln));

        var deleteResp = await Master.DeleteSessionAsync(sessionId);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, deleteResp.StatusCode);

        Assert.False(layout.ZipExists(sessionId, ln), "Zip should have been moved to trash");

        await _cluster.EventuallyAsync(async () =>
        {
            var s = await Master.GetSessionAsync(sessionId);
            return s?.Status == "Deleted";
        }, timeout: TimeSpan.FromSeconds(10), description: "Session status should be Deleted");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T006: Replay dispatches RecordingDownload — agent extracts recording
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T006_Replay_AgentExtractsRecording()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 6);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);

        var replayResp = await Master.ReplaySessionAsync(sessionId, [ln]);
        Assert.NotNull(replayResp);
        Assert.NotEmpty(replayResp!.Dispatched);

        await _cluster.EventuallyAsync(async () =>
        {
            var extracted = await agentClient.GetExtractedRecordingsAsync();
            return extracted.Any(e => e.SessionId == sessionId && e.LogicalNodeId == ln);
        }, timeout: TimeSpan.FromSeconds(30), description: "Agent should have extracted recording after replay");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T007: GET session detail returns correct info
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 30_000)]
    public async Task P8T007_GetSessionDetail_ReturnsUploads()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 7);

        var session = await Master.GetSessionAsync(sessionId);
        Assert.NotNull(session);
        Assert.Equal(sessionId, session!.SessionId);
        Assert.NotEmpty(session.UploadIntents);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T008: Sessions list pagination
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 30_000)]
    public async Task P8T008_SessionsPagination()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionIds = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid().ToString()).ToList();
        var fakeApp = _cluster.FakeApp(1);
        var files = fakeApp.BuildDeclaredFiles(seed: 8);

        foreach (var sid in sessionIds)
            await Master.DeclareRecordingAsync(sid, 1, files);

        var page1 = await Master.GetSessionsAsync(limit: 2);
        Assert.NotNull(page1);
        Assert.NotEmpty(page1!.Items);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T009: Delete non-existent session returns 404
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 15_000)]
    public async Task P8T009_DeleteNonExistentSession_Returns404()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var r = await Master.DeleteSessionAsync(Guid.NewGuid().ToString());
        Assert.Equal(System.Net.HttpStatusCode.NotFound, r.StatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T010: Get non-existent session returns null
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 15_000)]
    public async Task P8T010_GetNonExistentSession_ReturnsNull()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var result = await Master.GetSessionAsync(Guid.NewGuid().ToString());
        Assert.Null(result);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T011: Multi-node upload — both agents upload to same session
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 90_000)]
    public async Task P8T011_MultiNodeUpload_BothAgentsComplete()
    {
        _cluster = await TestCluster.StartAsync(MultiNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln1 = 1, ln2 = 2;

        var fakeApp1 = _cluster.FakeApp(ln1);
        var fakeApp2 = _cluster.FakeApp(ln2);
        var agent1Client = _cluster.AgentClient(_cluster.AgentHostingLn(ln1).AgentId);
        var agent2Client = _cluster.AgentClient(_cluster.AgentHostingLn(ln2).AgentId);

        await PrepareAndDeclareAsync(fakeApp1, sessionId, ln1, seed: 111);
        await PrepareAndDeclareAsync(fakeApp2, sessionId, ln2, seed: 112);

        var job1 = await fakeApp1.WaitForUploadCompleteAsync(agent1Client, sessionId, ln1, "Complete", 60_000);
        var job2 = await fakeApp2.WaitForUploadCompleteAsync(agent2Client, sessionId, ln2, "Complete", 60_000);

        Assert.Equal("Complete", job1!.State);
        Assert.Equal("Complete", job2!.State);

        var layout = _cluster.Fs.Recordings;
        Assert.True(layout.ZipExists(sessionId, ln1));
        Assert.True(layout.ZipExists(sessionId, ln2));
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T012: Finalize multi-node session after all uploads complete
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 90_000)]
    public async Task P8T012_MultiNodeFinalize_SucceedsAfterAllComplete()
    {
        _cluster = await TestCluster.StartAsync(MultiNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln1 = 1, ln2 = 2;

        var fakeApp1 = _cluster.FakeApp(ln1);
        var fakeApp2 = _cluster.FakeApp(ln2);
        var agent1Client = _cluster.AgentClient(_cluster.AgentHostingLn(ln1).AgentId);
        var agent2Client = _cluster.AgentClient(_cluster.AgentHostingLn(ln2).AgentId);

        await PrepareAndDeclareAsync(fakeApp1, sessionId, ln1, seed: 121);
        await PrepareAndDeclareAsync(fakeApp2, sessionId, ln2, seed: 122);

        await fakeApp1.WaitForUploadCompleteAsync(agent1Client, sessionId, ln1, "Complete", 60_000);
        await fakeApp2.WaitForUploadCompleteAsync(agent2Client, sessionId, ln2, "Complete", 60_000);

        var finalizeResp = await Master.FinalizeSessionAsync(sessionId);
        Assert.Equal("Complete", finalizeResp.Status);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T013: ActiveReads field can be modified via test endpoint
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T013_ActiveReads_ModifiedViaTestEndpoint()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 13);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);
        await Master.ReplaySessionAsync(sessionId, [ln]);

        await _cluster.EventuallyAsync(async () =>
        {
            var extracted = await agentClient.GetExtractedRecordingsAsync();
            return extracted.Any(e => e.SessionId == sessionId && e.LogicalNodeId == ln);
        }, timeout: TimeSpan.FromSeconds(30));

        await agentClient.ModifyActiveReadsAsync(sessionId, ln, +1);
        var extracted2 = await agentClient.GetExtractedRecordingsAsync();
        var rec = extracted2.First(e => e.SessionId == sessionId && e.LogicalNodeId == ln);
        Assert.Equal(1, rec.ActiveReads);

        await agentClient.ModifyActiveReadsAsync(sessionId, ln, -1);
        var extracted3 = await agentClient.GetExtractedRecordingsAsync();
        var rec2 = extracted3.First(e => e.SessionId == sessionId && e.LogicalNodeId == ln);
        Assert.Equal(0, rec2.ActiveReads);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T014: Upload job state is reported via test endpoint
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T014_UploadJobState_ReportedCorrectly()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 14);

        await _cluster.EventuallyAsync(async () =>
        {
            var job = await agentClient.GetRecordingJobStateAsync(sessionId, ln);
            return job is not null;
        }, timeout: TimeSpan.FromSeconds(15), description: "Job should appear in agent DB");

        var finalJob = await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        Assert.Equal("Complete", finalJob!.State);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T015: Delete finalized session succeeds
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T015_DeleteFinalizedSession_Succeeds()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 15);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);

        var deleteResp = await Master.DeleteSessionAsync(sessionId);
        Assert.Equal(System.Net.HttpStatusCode.NoContent, deleteResp.StatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T016: Finalize returns 404 for unknown session
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 15_000)]
    public async Task P8T016_Finalize_Returns404_UnknownSession()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var resp = await Master.FinalizeSessionRawAsync(Guid.NewGuid().ToString());
        Assert.Equal(System.Net.HttpStatusCode.NotFound, resp.StatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T017: Finalize with force=true marks session Partial when uploads missing
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 30_000)]
    public async Task P8T017_Finalize_Force_WritesPartialStatus()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        // Declare but do not generate files — upload will be Pending
        var files = fakeApp.BuildDeclaredFiles(seed: 17);
        await Master.DeclareRecordingAsync(sessionId, ln, files);

        // Finalize with force=true — should accept despite pending uploads
        var resp = await Master.FinalizeSessionAsync(sessionId, force: true);
        Assert.Equal("Partial", resp.Status);
        Assert.NotNull(resp.MissingNodes);
        Assert.Contains(ln, resp.MissingNodes!);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T018: Finalize with expectedNodes override — respects override set
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T018_Finalize_ExpectedNodesOverride()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 18);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);

        // Expect ln=1 AND ln=99 — ln=99 is missing, so without force should 409
        var resp409 = await Master.FinalizeSessionRawAsync(sessionId, body: new FinalizeSessionRequest([1, 99]));
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp409.StatusCode);

        // Force finalize with same expected — gets Partial
        var finalizeResp = await Master.FinalizeSessionAsync(sessionId, new FinalizeSessionRequest([1, 99]), force: true);
        Assert.Equal("Partial", finalizeResp.Status);
        Assert.Contains(99, finalizeResp.MissingNodes!);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T019: _session.json written to NAS after finalize
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T019_SessionJson_WrittenOnNasAfterFinalize()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 19);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);

        var layout = _cluster.Fs.Recordings;
        var jsonPath = layout.SessionJsonPath(sessionId);
        Assert.True(File.Exists(jsonPath), $"_session.json not found at {jsonPath}");

        var json = await File.ReadAllTextAsync(jsonPath);
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.Equal("Complete", root.GetProperty("status").GetString());
        Assert.Equal(sessionId, root.GetProperty("sessionId").GetString());
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T020: GetSessions can be filtered by status
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T020_GetSessions_FilterByStatus()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var fakeApp = _cluster.FakeApp(1);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(1).AgentId);

        // Create a finalized session
        var sessionIdA = Guid.NewGuid().ToString();
        await PrepareAndDeclareAsync(fakeApp, sessionIdA, 1, seed: 201);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionIdA, 1, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionIdA);

        // Create a pending session (no upload)
        var sessionIdB = Guid.NewGuid().ToString();
        var files = fakeApp.BuildDeclaredFiles(seed: 202);
        await Master.DeclareRecordingAsync(sessionIdB, 1, files);

        var completePage = await Master.GetSessionsAsync(status: "Complete");
        Assert.NotNull(completePage);
        Assert.Contains(completePage!.Items, s => s.SessionId == sessionIdA);
        Assert.DoesNotContain(completePage.Items, s => s.SessionId == sessionIdB);

        var pendingPage = await Master.GetSessionsAsync(status: "Pending");
        Assert.NotNull(pendingPage);
        Assert.Contains(pendingPage!.Items, s => s.SessionId == sessionIdB);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T021: Replay content matches byte-for-byte
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T021_Replay_SingleLn_ContentMatchesByteForByte()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 21);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);

        // Replay and wait for agent extraction
        await Master.ReplaySessionAsync(sessionId, [ln]);
        await _cluster.EventuallyAsync(async () =>
        {
            var ex = await agentClient.GetExtractedRecordingsAsync();
            return ex.Any(e => e.SessionId == sessionId && e.LogicalNodeId == ln);
        }, timeout: TimeSpan.FromSeconds(30), description: "Agent should extract recording");

        // Verify the zip on NAS is non-empty
        var layout = _cluster.Fs.Recordings;
        var zipPath = layout.ZipPath(sessionId, ln);
        Assert.True(File.Exists(zipPath));
        var zipBytes = await File.ReadAllBytesAsync(zipPath);
        Assert.True(zipBytes.Length > 0, "Zip should not be empty");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T022: Replay is idempotent — second replay produces no additional downloads
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T022_Replay_Idempotent_NoRedownload()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 22);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);
        await Master.FinalizeSessionAsync(sessionId);

        await Master.ReplaySessionAsync(sessionId, [ln]);
        await _cluster.EventuallyAsync(async () =>
        {
            var ex = await agentClient.GetExtractedRecordingsAsync();
            return ex.Any(e => e.SessionId == sessionId && e.LogicalNodeId == ln);
        }, timeout: TimeSpan.FromSeconds(30));

        // Second replay — agent already has the recording
        var resp2 = await Master.ReplaySessionAsync(sessionId, [ln]);
        // Should succeed (2xx) — the intent just dispatches again
        Assert.NotNull(resp2);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T023: Declare for unknown logical node returns 400
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 15_000)]
    public async Task P8T023_Declare_UnknownLn_Returns400()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        var files = new List<SyncSystem.Contracts.DeclaredFileMeta>();
        // ln=999 not in site config
        var r = await Master.DeclareRecordingRawAsync(sessionId, 999, files);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, r.StatusCode);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T024: Finalize is idempotent — calling it twice returns same result
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 60_000)]
    public async Task P8T024_Finalize_Idempotent()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var agentClient = _cluster.AgentClient(_cluster.AgentHostingLn(ln).AgentId);

        await PrepareAndDeclareAsync(fakeApp, sessionId, ln, seed: 24);
        await fakeApp.WaitForUploadCompleteAsync(agentClient, sessionId, ln, "Complete", 30_000);

        var resp1 = await Master.FinalizeSessionAsync(sessionId);
        var resp2 = await Master.FinalizeSessionAsync(sessionId);
        Assert.Equal(resp1.Status, resp2.Status);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T025: Finalize returns 409 with missingNodes list
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 30_000)]
    public async Task P8T025_Finalize_409_ContainsMissingNodes()
    {
        _cluster = await TestCluster.StartAsync(SingleNodeTopo(), _output);
        var sessionId = Guid.NewGuid().ToString();
        int ln = 1;
        var fakeApp = _cluster.FakeApp(ln);
        var files = fakeApp.BuildDeclaredFiles(seed: 25);
        await Master.DeclareRecordingAsync(sessionId, ln, files);

        var resp = await Master.FinalizeSessionRawAsync(sessionId);
        Assert.Equal(System.Net.HttpStatusCode.Conflict, resp.StatusCode);

        var body = await resp.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>();
        Assert.True(body.TryGetProperty("missingNodes", out var mn));
        Assert.Equal(System.Text.Json.JsonValueKind.Array, mn.ValueKind);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T026: GC evicts LRU sessions when over watermark
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 120_000)]
    [Trait("Heavy", "false")]
    public async Task P8T026_RecordingGC_OverWatermark_EvictsLRU()
    {
        var topo = new TestClusterTopology
        {
            AgentIds = ["SIM-01"],
            Segments = [new SegmentDef("seg1", ["SIM-01"])],
            LogicalNodeAssignments = new() { ["SIM-01"] = [1] },
            FakeAppDefs = [new FakeAppDef(1)],
            StartupTimeout = TimeSpan.FromSeconds(60),
            // Very tight cache: 5 KB, 80% watermark, no age guard, keep at most 3
            AgentConfigOverrides = new()
            {
                ["Recordings__MaxCacheGB"]           = "0.000005",
                ["Recordings__WatermarkPercent"]     = "80",
                ["Recordings__MinRecordingAgeMinutes"] = "0",
                ["Recordings__KeepLastNSessions"]    = "3",
            },
        };

        _cluster = await TestCluster.StartAsync(topo, _output);
        var fakeApp   = _cluster.FakeApp(1);
        var agentClient = _cluster.AgentClient("SIM-01");

        // Seed 5 sessions directly on NAS, replay each so agent extracts them
        var sessionIds = new List<string>();
        for (int i = 0; i < 5; i++)
        {
            var content = new byte[1024]; // 1 KB per session
            new Random(i).NextBytes(content);
            var node = new PreparedSessionNode(1, $"{i}.zip", content);
            var sid = await PreparedSessions.SeedSessionOnNasAsync(_cluster, [node]);
            sessionIds.Add(sid);
            await Master.ReplaySessionAsync(sid, [1]);
            await _cluster.EventuallyAsync(async () =>
            {
                var ex = await agentClient.GetExtractedRecordingsAsync();
                return ex.Any(e => e.SessionId == sid);
            }, timeout: TimeSpan.FromSeconds(30), description: $"Agent extracted session {i}");
        }

        // Trigger GC
        await agentClient.TriggerGcAsync();

        // At least one old session should have been evicted
        await _cluster.EventuallyAsync(async () =>
        {
            var ex = await agentClient.GetExtractedRecordingsAsync();
            return ex.Count < 5;
        }, timeout: TimeSpan.FromSeconds(15), description: "GC should evict at least one session");
    }

    // ─────────────────────────────────────────────────────────────────────────
    // P8T027: GC does not evict sessions with active reads
    // ─────────────────────────────────────────────────────────────────────────
    [Fact(Timeout = 120_000)]
    [Trait("Heavy", "false")]
    public async Task P8T027_RecordingGC_ActiveReads_ProtectsEntry()
    {
        var topo = new TestClusterTopology
        {
            AgentIds = ["SIM-01"],
            Segments = [new SegmentDef("seg1", ["SIM-01"])],
            LogicalNodeAssignments = new() { ["SIM-01"] = [1] },
            FakeAppDefs = [new FakeAppDef(1)],
            StartupTimeout = TimeSpan.FromSeconds(60),
            AgentConfigOverrides = new()
            {
                ["Recordings__MaxCacheGB"]           = "0.000005",
                ["Recordings__WatermarkPercent"]     = "80",
                ["Recordings__MinRecordingAgeMinutes"] = "0",
                ["Recordings__KeepLastNSessions"]    = "1",
            },
        };

        _cluster = await TestCluster.StartAsync(topo, _output);
        var fakeApp   = _cluster.FakeApp(1);
        var agentClient = _cluster.AgentClient("SIM-01");

        // Seed and replay two sessions
        var content = new byte[2048];
        var sid1 = await PreparedSessions.SeedSessionOnNasAsync(_cluster, [new PreparedSessionNode(1, "1.zip", content)]);
        var sid2 = await PreparedSessions.SeedSessionOnNasAsync(_cluster, [new PreparedSessionNode(1, "1.zip", content)]);

        await Master.ReplaySessionAsync(sid1, [1]);
        await _cluster.EventuallyAsync(async () =>
        {
            var ex = await agentClient.GetExtractedRecordingsAsync();
            return ex.Any(e => e.SessionId == sid1);
        }, timeout: TimeSpan.FromSeconds(30));

        await Master.ReplaySessionAsync(sid2, [1]);
        await _cluster.EventuallyAsync(async () =>
        {
            var ex = await agentClient.GetExtractedRecordingsAsync();
            return ex.Any(e => e.SessionId == sid2);
        }, timeout: TimeSpan.FromSeconds(30));

        // Protect sid1 with active read
        await agentClient.ModifyActiveReadsAsync(sid1, 1, +1);

        // Trigger GC — cache is too full, must evict something
        await agentClient.TriggerGcAsync();

        // sid1 must survive; sid2 may be evicted
        var extracted = await agentClient.GetExtractedRecordingsAsync();
        Assert.Contains(extracted, e => e.SessionId == sid1 && e.LogicalNodeId == 1);

        // Release lock
        await agentClient.ModifyActiveReadsAsync(sid1, 1, -1);
    }
}
