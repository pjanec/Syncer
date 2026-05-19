using System.Net.Http.Json;
using SyncSystem.Contracts;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// HTTP client wrapper for scripting a running FakeApp process in integration tests.
/// </summary>
public sealed class FakeAppHandle
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly int _logicalNodeId;
    private readonly string _dataRoot;

    public int LogicalNodeId => _logicalNodeId;

    /// <summary>The agent's configured DataRoot path (for writing recording files).</summary>
    public string DataRoot => _dataRoot;

    public FakeAppHandle(string baseUrl, int logicalNodeId, string dataRoot = "")
    {
        _baseUrl       = baseUrl.TrimEnd('/');
        _logicalNodeId = logicalNodeId;
        _dataRoot      = dataRoot;
        _http          = new HttpClient { BaseAddress = new Uri(_baseUrl) };
    }

    /// <summary>Sets the window policy for a bundle.</summary>
    public async Task SetPolicyAsync(string bundleId, string policy, CancellationToken ct = default)
    {
        var resp = await _http.PutAsJsonAsync($"/api/fakeapp/policy/{bundleId}", new { Policy = policy }, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Removes the window policy for a bundle (reverts to Manual).</summary>
    public async Task RemovePolicyAsync(string bundleId, CancellationToken ct = default)
    {
        var resp = await _http.DeleteAsync($"/api/fakeapp/policy/{bundleId}", ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Manually triggers a safe-window signal for a bundle.</summary>
    public async Task SendWindowAsync(string bundleId, bool windowOpen, CancellationToken ct = default)
    {
        var resp = await _http.PostAsJsonAsync($"/api/fakeapp/window/{bundleId}", new { WindowOpen = windowOpen }, ct);
        resp.EnsureSuccessStatusCode();
    }

    /// <summary>Gets the current state of the FakeApp.</summary>
    public async Task<FakeAppStateDto?> GetStateAsync(CancellationToken ct = default)
        => await _http.GetFromJsonAsync<FakeAppStateDto>("/api/fakeapp/state", ct);

    /// <summary>Shuts down the FakeApp gracefully.</summary>
    public async Task ShutdownAsync(CancellationToken ct = default)
    {
        try
        {
            await _http.PostAsync("/api/fakeapp/shutdown", new StringContent(""), ct);
        }
        catch { /* best-effort */ }
    }

    // ── Phase 8: recording helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Path to the recording files directory for the given session/logicalNode inside the agent's data root.
    /// This is where the agent reads files from when creating the upload zip.
    /// </summary>
    public string RecordingDirectory(string sessionId, int logicalNodeId)
        => Path.Combine(_dataRoot, "recordings", sessionId, logicalNodeId.ToString());

    /// <summary>
    /// Generate test recording files in the agent's data root and return their metadata.
    /// </summary>
    public Task<List<DeclaredFileMeta>> DeclareRecordingAsync(
        string sessionId, int logicalNodeId, int seed = 42, CancellationToken ct = default)
    {
        var dir = RecordingDirectory(sessionId, logicalNodeId);
        var files = RecordingDataGenerator.GenerateSmallRecording(dir, seed);
        return Task.FromResult(files);
    }

    /// <summary>
    /// Build declared file metadata without writing files to disk. Used for declaring to master
    /// when the agent will generate files independently, or for testing the declare API shape.
    /// </summary>
    public List<DeclaredFileMeta> BuildDeclaredFiles(int seed = 42, int fileCount = 3, int fileSizeBytes = 1024)
    {
        // Build metadata without writing files
        var files = new List<DeclaredFileMeta>();
        for (int i = 0; i < fileCount; i++)
            files.Add(new DeclaredFileMeta($"file-{seed}-{i}.bin", fileSizeBytes));
        return files;
    }

    /// <summary>
    /// Wait until the agent's recording upload job reaches the specified state.
    /// Returns the final job state.
    /// </summary>
    public async Task<RecordingJobDto?> WaitForUploadCompleteAsync(
        TestAgentClient agentClient,
        string sessionId,
        int logicalNodeId,
        string targetState = "Complete",
        int timeoutMs = 30_000,
        CancellationToken ct = default)
    {
        RecordingJobDto? result = null;
        await EventualAssertions.EventuallyAsync(async () =>
        {
            var job = await agentClient.GetRecordingJobStateAsync(sessionId, logicalNodeId, ct);
            if (job?.State == targetState) { result = job; return true; }
            return false;
        }, timeout: TimeSpan.FromMilliseconds(timeoutMs), pollInterval: TimeSpan.FromMilliseconds(500), ct: ct);
        return result;
    }

    /// <summary>
    /// Get the current upload job state for this session/node.
    /// </summary>
    public Task<RecordingJobDto?> GetUploadProgressAsync(
        TestAgentClient agentClient, string sessionId, int logicalNodeId, CancellationToken ct = default)
        => agentClient.GetRecordingJobStateAsync(sessionId, logicalNodeId, ct);

    public void Dispose() => _http.Dispose();
}

// ── DTOs ─────────────────────────────────────────────────────────────────────────────────────

public sealed class FakeAppStateDto
{
    public int LogicalNodeId { get; set; }
    public string MasterUrl  { get; set; } = "";
    public List<BundlePolicyDto> Policies { get; set; } = [];
}

public sealed class BundlePolicyDto
{
    public string BundleId { get; set; } = "";
    public string Policy   { get; set; } = "";
}
