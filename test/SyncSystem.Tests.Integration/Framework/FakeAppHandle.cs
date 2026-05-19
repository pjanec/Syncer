using System.Net.Http.Json;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// HTTP client wrapper for scripting a running FakeApp process in integration tests.
/// </summary>
public sealed class FakeAppHandle
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly int _logicalNodeId;

    public int LogicalNodeId => _logicalNodeId;

    public FakeAppHandle(string baseUrl, int logicalNodeId)
    {
        _baseUrl       = baseUrl.TrimEnd('/');
        _logicalNodeId = logicalNodeId;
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
