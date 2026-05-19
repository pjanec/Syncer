using System.Net.Http.Json;

namespace SyncSystem.FakeApp;

/// <summary>
/// Background service that polls the master for pending AwaitingSafeWindow activations
/// and sends the window signal according to the configured policy.
/// </summary>
public sealed class PollingService : BackgroundService
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly WindowPolicyStore _policyStore;
    private readonly IConfiguration _config;
    private readonly ILogger<PollingService> _log;

    public PollingService(
        IHttpClientFactory httpFactory,
        WindowPolicyStore policyStore,
        IConfiguration config,
        ILogger<PollingService> log)
    {
        _httpFactory = httpFactory;
        _policyStore = policyStore;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var masterUrl       = _config["MasterUrl"] ?? "http://localhost:5000";
        var logicalNodeId   = _config.GetValue<int>("LogicalNodeId", 0);
        var intervalMs      = _config.GetValue<int>("PollingIntervalMs", 1000);
        var interval        = TimeSpan.FromMilliseconds(Math.Max(100, intervalMs));

        _log.LogInformation(
            "PollingService started: masterUrl={Master} logicalNodeId={NodeId} interval={Ms}ms",
            masterUrl, logicalNodeId, intervalMs);

        var client = _httpFactory.CreateClient();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAsync(client, masterUrl, logicalNodeId, stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "Polling error (will retry)");
            }

            try { await Task.Delay(interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollAsync(
        HttpClient client,
        string masterUrl,
        int logicalNodeId,
        CancellationToken ct)
    {
        var url = $"{masterUrl}/api/safe-window/pending?logicalNodeId={logicalNodeId}";
        var resp = await client.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return;

        var pending = await resp.Content.ReadFromJsonAsync<PendingResponse>(ct);
        if (pending?.Pending is null || pending.Pending.Count == 0) return;

        foreach (var item in pending.Pending)
        {
            var policy = _policyStore.GetPolicy(item.BundleId);
            _log.LogDebug("Pending bundle={BundleId} policy={Policy}", item.BundleId, policy);

            if (policy == WindowPolicy.AlwaysOpen || policy == WindowPolicy.Heartbeat)
            {
                await SendWindowAsync(client, masterUrl, logicalNodeId, item.BundleId, open: true, ct);
                // Heartbeat intentionally keeps re-asserting on every poll — do NOT revert to Manual
            }
        }
    }

    private async Task SendWindowAsync(
        HttpClient client,
        string masterUrl,
        int logicalNodeId,
        string bundleId,
        bool open,
        CancellationToken ct)
    {
        try
        {
            var payload = new { LogicalNodeId = logicalNodeId, BundleId = bundleId, WindowOpen = open };
            var resp = await client.PostAsJsonAsync($"{masterUrl}/api/safe-window", payload, ct);
            if (resp.IsSuccessStatusCode)
                _log.LogInformation("Window signal sent: bundle={BundleId} open={Open}", bundleId, open);
            else
                _log.LogWarning("Window signal failed: {Status}", resp.StatusCode);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to send window signal for bundle={BundleId}", bundleId);
        }
    }

    // ── Response DTO ────────────────────────────────────────────────────────────────────────────
    private sealed class PendingResponse
    {
        public int LogicalNodeId { get; set; }
        public string? AgentId { get; set; }
        public List<PendingItem>? Pending { get; set; }
    }

    private sealed class PendingItem
    {
        public string BundleId { get; set; } = "";
        public string Version { get; set; } = "";
        public string IntentId { get; set; } = "";
    }
}
