using System.Net.Http.Json;
using System.Text.Json;
using SyncSystem.Contracts;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>HTTP client for the agent's test endpoints.</summary>
public sealed class TestAgentClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _agentId;

    public string AgentId  => _agentId;
    public string BaseUrl  { get; }

    public TestAgentClient(string agentId, string testApiBase)
    {
        _agentId = agentId;
        BaseUrl  = testApiBase;
        _http    = new HttpClient { BaseAddress = new Uri(testApiBase) };
    }

    public async Task<bool> HealthAsync(CancellationToken ct = default)
    {
        try
        {
            var r = await _http.GetAsync("/api/test/health", ct);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    public async Task<AgentStateDump?> GetAgentStateAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/state/agent", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<AgentStateDump>(ct);
    }

    public async Task<JsonElement?> GetAgentStateJsonAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/state/agent", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<AgentSlice?> GetSliceAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/state/agent/slice", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<AgentSlice>(ct);
    }

    public async Task<BundleStateSummary?> GetBundleStateAsync(string bundleId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/test/bundles/{bundleId}/state", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<BundleStateSummary>(ct);
    }

    public Task<AgentStateDump?> GetStateAsync(CancellationToken ct = default)
        => GetAgentStateAsync(ct);

    public async Task<HttpResponseMessage> ShutdownAsync(CancellationToken ct = default)
        => await _http.PostAsync("/api/test/shutdown", new StringContent(""), ct);

    /// <summary>Retrieves relay cache state from /api/cache/status (relay agents only).</summary>
    public async Task<CacheStateDump?> GetCacheStateAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/cache/status", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<CacheStateDump>(
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct);
    }

    /// <summary>Injects a network failure rule into the agent's test endpoint (relay agents only).</summary>
    public async Task<NetworkFailureRule> InjectNetworkFailureAsync(
        NetworkFailureRule rule, CancellationToken ct = default)
    {
        var dto = new
        {
            ruleId             = rule.RuleId,
            pathPattern        = rule.PathPattern,
            action             = rule.Action.ToString(),
            afterBytes         = rule.AfterBytes,
            delayMs            = rule.DelayMs,
            status             = rule.Status,
            matchCount         = rule.MatchCount,
            rangeHeaderPattern = rule.RangeHeaderPattern,
        };
        var r = await _http.PostAsJsonAsync("/api/test/inject/network-failure", dto, ct);
        r.EnsureSuccessStatusCode();
        var responseJson = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
        var ruleId = responseJson.TryGetProperty("ruleId", out var ruleIdProp)
            ? Guid.Parse(ruleIdProp.GetString()!)
            : rule.RuleId;
        return rule with { RuleId = ruleId };
    }

    /// <summary>Returns all chunk-state rows for a specific bundle/version from the agent state endpoint.</summary>
    public async Task<ChunkStateDump?> GetChunkStateAsync(
        string bundleId, string version, CancellationToken ct = default)
    {
        var stateJson = await GetAgentStateJsonAsync(ct);
        if (stateJson is null) return null;

        if (!stateJson.Value.TryGetProperty("chunkStates", out var allChunks)) return null;

        var matching = allChunks.EnumerateArray()
            .Where(e =>
                e.TryGetProperty("bundleId",  out var b) && b.GetString() == bundleId &&
                e.TryGetProperty("version",   out var v) && v.GetString() == version)
            .ToList();

        var entries = matching.Select(e => new ChunkStateEntry(
            Index:         e.TryGetProperty("chunkIndex",     out var i) ? i.GetInt32()  : 0,
            Verified:      e.TryGetProperty("verified",       out var vf) && vf.GetBoolean(),
            FailureCount:  e.TryGetProperty("failureCount",   out var fc) ? fc.GetInt32() : 0,
            BytesAttempted:e.TryGetProperty("bytesAttempted", out var ba) ? ba.GetInt64() : 0L,
            LastAttemptAt: e.TryGetProperty("lastAttemptAt",  out var la) && la.ValueKind != JsonValueKind.Null
                ? la.GetString() : null
        )).ToList();

        return new ChunkStateDump(
            BundleId:     bundleId,
            Version:      version,
            TotalChunks:  entries.Count,
            VerifiedCount:entries.Count(x => x.Verified),
            Chunks:       entries);
    }

    // ── Phase 8: recording test endpoints ───────────────────────────────────────────────────────

    private static readonly JsonSerializerOptions _jsonOpts =
        new() { PropertyNameCaseInsensitive = true };

    public async Task<RecordingJobDto?> GetRecordingJobStateAsync(
        string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync(
            $"/api/test/recording/job?sessionId={Uri.EscapeDataString(sessionId)}&logicalNodeId={logicalNodeId}", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<RecordingJobDto>(_jsonOpts, ct);
    }

    public async Task<List<ExtractedRecordingDto>> GetExtractedRecordingsAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/recording/extracted", ct);
        r.EnsureSuccessStatusCode();
        return (await r.Content.ReadFromJsonAsync<List<ExtractedRecordingDto>>(_jsonOpts, ct)) ?? new();
    }

    public async Task ModifyActiveReadsAsync(string sessionId, int logicalNodeId, int delta, CancellationToken ct = default)
    {
        var r = await _http.PostAsync(
            $"/api/test/recording/activeReads?sessionId={Uri.EscapeDataString(sessionId)}&logicalNodeId={logicalNodeId}&delta={delta}",
            new StringContent(""), ct);
        r.EnsureSuccessStatusCode();
    }

    public async Task TriggerGcAsync(CancellationToken ct = default)
    {
        var r = await _http.PostAsync("/api/test/recording/gc", new StringContent(""), ct);
        r.EnsureSuccessStatusCode();
    }

    // Phase 10: time control
    public async Task<bool> SetTimeAsync(DateTimeOffset time, string drift = "Frozen", CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync("/api/test/time/set", new { time, drift }, ct);
        return r.IsSuccessStatusCode;
    }

    public void Dispose() => _http.Dispose();
}
