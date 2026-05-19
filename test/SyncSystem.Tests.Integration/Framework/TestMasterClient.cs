using System.Net.Http.Json;
using System.Text.Json;
using SyncSystem.Contracts;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>HTTP client for the master's production and test endpoints.</summary>
public sealed class TestMasterClient : IDisposable
{
    private readonly HttpClient _http;
    public string BaseUrl { get; }

    public TestMasterClient(string baseUrl)
    {
        BaseUrl = baseUrl;
        _http = new HttpClient { BaseAddress = new Uri(baseUrl) };
    }

    // ── Health ────────────────────────────────────────────────────────────────────────────────

    public async Task<bool> HealthAsync(CancellationToken ct = default)
    {
        try
        {
            var r = await _http.GetAsync("/api/test/health", ct);
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    // ── Fleet Status ──────────────────────────────────────────────────────────────────────────

    public async Task<FleetSnapshot?> GetStatusAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/status", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<FleetSnapshot>(ct);
    }

    public async Task<AgentSummary?> GetAgentStatusAsync(string agentId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/status/{agentId}", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<AgentSummary>(ct);
    }

    // ── Bundles ───────────────────────────────────────────────────────────────────────────────

    public Task<HttpResponseMessage> RegisterBundleAsync(string bundleId, string dataCategory = "RuntimeAsset", string defaultScope = "Fleet", BundleScopeSpec? scopeSpec = null, CancellationToken ct = default)
    {
        var req = new BundleDefinitionRequest(bundleId, dataCategory, defaultScope, ScopeSpec: scopeSpec);
        return _http.PostAsJsonAsync("/api/bundles", req, ct);
    }

    public async Task<HttpResponseMessage> RegisterVersionAsync(string bundleId, string version, string manifestPath = "", CancellationToken ct = default)
    {
        // manifestPath relative to NAS root
        var req = new PublishedVersionRequest(version, manifestPath.Length > 0 ? manifestPath : $"bundles/{bundleId}/versions/{version}/manifest.json");
        return await _http.PostAsJsonAsync($"/api/bundles/{bundleId}/versions", req, ct);
    }

    // ── Deploy ────────────────────────────────────────────────────────────────────────────────

    public async Task<(int StatusCode, DeployResponse? Body)> DeployAsync(DeployRequest req, CancellationToken ct = default)
    {
        var r = await _http.PostAsJsonAsync("/api/deploy", req, ct);
        DeployResponse? body = null;
        if (r.IsSuccessStatusCode)
            body = await r.Content.ReadFromJsonAsync<DeployResponse>(ct);
        return ((int)r.StatusCode, body);
    }

    // ── Intents ───────────────────────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<IntentSummary>> GetIntentsAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/intents", ct);
        r.EnsureSuccessStatusCode();
        var obj = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return obj.GetProperty("items").Deserialize<List<IntentSummary>>(opts) ?? [];
    }

    public async Task<IntentDetail?> GetIntentAsync(string intentId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/intents/{intentId}", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<IntentDetail>(ct);
    }

    // ── Test API ──────────────────────────────────────────────────────────────────────────────

    public async Task<MasterStateDump?> GetMasterStateAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/state/master", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<MasterStateDump>(ct);
    }

    public async Task<DiagnosticBundle?> GetDiagnosticBundleAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/diagnostic-bundle", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<DiagnosticBundle>(ct);
    }

    public async Task<IntentWithTrace?> GetIntentTraceAsync(string intentId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/test/trace/intent/{intentId}", ct);
        if (r.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        r.EnsureSuccessStatusCode();
        return await r.Content.ReadFromJsonAsync<IntentWithTrace>(ct);
    }

    public async Task<HttpResponseMessage> ForceSnapshotAsync(CancellationToken ct = default)
        => await _http.PostAsync("/api/test/force-snapshot", new StringContent(""), ct);

    // ── Phase 3: Config ───────────────────────────────────────────────────────────────────────

    public async Task<HttpResponseMessage> ReloadConfigAsync(CancellationToken ct = default)
        => await _http.PostAsync("/api/config/reload", new StringContent(""), ct);

    public async Task<JsonElement?> GetConfigAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/config", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    // ── Phase 3: Membership ───────────────────────────────────────────────────────────────────

    public Task<HttpResponseMessage> SetMembershipAsync(string agentId, string groupId, CancellationToken ct = default)
        => SetMembershipAsync(new SyncSystem.Contracts.SetMembershipRequest(agentId, null, groupId), ct);

    public Task<HttpResponseMessage> SetMembershipAsync(SyncSystem.Contracts.SetMembershipRequest req, CancellationToken ct = default)
        => _http.PostAsJsonAsync("/api/membership", req, ct);

    public async Task<JsonElement?> GetMembershipsAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/membership/agents", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<JsonElement?> GetGroupsAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/groups", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<JsonElement?> GetMembershipForGroupAsync(string groupId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/groups/{Uri.EscapeDataString(groupId)}", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    // ── Phase 3: Bundles ──────────────────────────────────────────────────────────────────────

    public async Task<JsonElement?> GetBundleAsync(string bundleId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/bundles/{Uri.EscapeDataString(bundleId)}", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    public async Task<HttpResponseMessage> RescanBundlesAsync(CancellationToken ct = default)
        => await _http.PostAsync("/api/bundles/rescan", new StringContent(""), ct);

    // ── Phase 4: Cache state ──────────────────────────────────────────────────────────────────

    public async Task<CacheStateDump?> GetCacheStateAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/state/cache", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<CacheStateDump>(
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct);
    }

    // ── Phase 7: cache eviction ──────────────────────────────────────────────────────────────────

    public async Task<HttpResponseMessage> EvictCacheAsync(
        string bundleId, string version, CancellationToken ct = default)
        => await _http.PostAsJsonAsync("/api/cache/evict", new { bundleId, version }, ct);

    // ── Phase 4: Network failure injection ────────────────────────────────────────────────────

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
        // Return rule with server-assigned ruleId
        var responseJson = await r.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>(ct);
        var ruleId = responseJson.TryGetProperty("ruleId", out var ruleIdProp)
            ? Guid.Parse(ruleIdProp.GetString()!)
            : rule.RuleId;
        return rule with { RuleId = ruleId };
    }

    public async Task RemoveNetworkFailureAsync(Guid ruleId, CancellationToken ct = default)
    {
        var r = await _http.PostAsync(
            $"/api/test/inject/network-recovery/{ruleId}", new StringContent(""), ct);
        r.EnsureSuccessStatusCode();
    }

    public async Task ClearAllNetworkFailuresAsync(CancellationToken ct = default)
    {
        var r = await _http.DeleteAsync("/api/test/inject/network-failure", ct);
        r.EnsureSuccessStatusCode();
    }

    public async Task<IReadOnlyList<NetworkFailureRule>> ListNetworkFailuresAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/test/inject/network-failure", ct);
        if (!r.IsSuccessStatusCode) return [];
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        opts.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
        return await r.Content.ReadFromJsonAsync<List<NetworkFailureRule>>(opts, ct) ?? [];
    }

    public async Task<HttpResponseMessage> RetryIntentAsync(string intentId, CancellationToken ct = default)
        => await _http.PostAsync($"/api/intents/{intentId}/retry", new StringContent(""), ct);

    public async Task<HttpResponseMessage> CancelIntentAsync(string intentId, CancellationToken ct = default)
        => await _http.DeleteAsync($"/api/intents/{Uri.EscapeDataString(intentId)}", ct);

    public async Task<HttpResponseMessage> PostVerifyAsync(
        string agentId, string bundleId, CancellationToken ct = default)
    {
        var body = new { agentId, bundleId };
        return await _http.PostAsJsonAsync("/api/verify", body, ct);
    }

    public async Task ForceCacheRescanAsync(CancellationToken ct = default)
        => await _http.PostAsync("/api/cache/rescan", new StringContent(""), ct);

    // ── Phase 5: Relay status ─────────────────────────────────────────────────────────────────

    public async Task<RelayStatusDump?> GetRelaysStatusAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/relays/status", ct);
        if (!r.IsSuccessStatusCode) return null;
        return await r.Content.ReadFromJsonAsync<RelayStatusDump>(
            new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }, ct);
    }

    // ── Phase 5: CacheWarm intents ────────────────────────────────────────────────────────────

    public async Task<IReadOnlyList<IntentSummary>> GetCacheWarmIntentsAsync(
        string? agentId = null, CancellationToken ct = default)
    {
        var url = agentId is not null
            ? $"/api/intents?agentId={Uri.EscapeDataString(agentId)}"
            : "/api/intents";
        var r = await _http.GetAsync(url, ct);
        r.EnsureSuccessStatusCode();
        var obj  = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var all  = obj.GetProperty("items").Deserialize<List<IntentSummary>>(opts) ?? [];
        return all.Where(i => i.Kind == "CacheWarm").ToList();
    }

    // ── Phase 6: Safe-window ──────────────────────────────────────────────────────────────────

    public async Task<SafeWindowResponseDto?> PostSafeWindowAsync(
        int logicalNodeId, string bundleId, bool windowOpen, CancellationToken ct = default)
    {
        var req = new { LogicalNodeId = logicalNodeId, BundleId = bundleId, WindowOpen = windowOpen };
        var r = await _http.PostAsJsonAsync("/api/safe-window", req, ct);
        if (!r.IsSuccessStatusCode) return null;
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return await r.Content.ReadFromJsonAsync<SafeWindowResponseDto>(opts, ct);
    }

    public async Task<SafeWindowPendingDto?> GetPendingForLogicalNodeAsync(
        int logicalNodeId, CancellationToken ct = default)
    {
        var r = await _http.GetAsync($"/api/safe-window/pending?logicalNodeId={logicalNodeId}", ct);
        if (!r.IsSuccessStatusCode) return null;
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return await r.Content.ReadFromJsonAsync<SafeWindowPendingDto>(opts, ct);
    }

    public async Task<SafeWindowStatusDto?> GetSafeWindowStatusAsync(CancellationToken ct = default)
    {
        var r = await _http.GetAsync("/api/safe-window/status", ct);
        if (!r.IsSuccessStatusCode) return null;
        var opts = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        return await r.Content.ReadFromJsonAsync<SafeWindowStatusDto>(opts, ct);
    }

    public void Dispose() => _http.Dispose();
}
