using System.Net.Http.Json;
using System.Text.Json;
using SyncSystem.Contracts;

namespace SyncSystem.Master.Services;

/// <summary>
/// Background service that periodically polls each online relay's /api/cache/status endpoint
/// and stores the results in <see cref="IRelayStatusRegistry"/>.
/// </summary>
public sealed class RelayStatusPoller : BackgroundService
{
    private readonly IRelayStatusRegistry  _registry;
    private readonly IFleetState           _fleet;
    private readonly ISiteConfigStore      _siteConfig;
    private readonly IConfiguration        _config;
    private readonly HttpClient            _http;
    private readonly ILogger<RelayStatusPoller> _log;

    public RelayStatusPoller(
        IRelayStatusRegistry       registry,
        IFleetState                fleet,
        ISiteConfigStore           siteConfig,
        IConfiguration             config,
        IHttpClientFactory         httpClientFactory,
        ILogger<RelayStatusPoller> log)
    {
        _registry   = registry;
        _fleet      = fleet;
        _siteConfig = siteConfig;
        _config     = config;
        _http       = httpClientFactory.CreateClient("relay-poller");
        _log        = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSec = _config.GetValue<int>("Relay:StatusPollIntervalSeconds", 30);
        var interval    = TimeSpan.FromSeconds(Math.Max(1, intervalSec));

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await PollAllRelaysAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Error during relay status poll cycle");
            }

            try
            {
                await Task.Delay(interval, stoppingToken);
            }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollAllRelaysAsync(CancellationToken ct)
    {
        var cfg = _siteConfig.Current;

        var relayAgents = cfg.Topology.Agents
            .Where(a => a.IsRelay && !string.IsNullOrEmpty(a.DataPlaneUrl))
            .ToList();

        foreach (var relay in relayAgents)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await PollRelayAsync(relay, cfg, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.LogWarning(ex, "Failed to poll relay {RelayId}", relay.AgentId);
                _registry.Store(new RelayStatusSnapshot(
                    AgentId:       relay.AgentId,
                    SegmentId:     GetSegmentId(relay, cfg),
                    PresenceState: _fleet.GetPresence(relay.AgentId),
                    DataPlaneUrl:  relay.DataPlaneUrl ?? "",
                    CacheEntries:  Array.Empty<RelayCacheEntrySnapshot>(),
                    TotalSizeBytes: 0,
                    LastPolledAt:  DateTimeOffset.UtcNow,
                    LastError:     ex.Message));
            }
        }
    }

    private async Task PollRelayAsync(SiteConfigAgent relay, SiteConfig cfg, CancellationToken ct)
    {
        var presence = _fleet.GetPresence(relay.AgentId);
        if (presence != "Online")
        {
            _registry.Store(new RelayStatusSnapshot(
                AgentId:       relay.AgentId,
                SegmentId:     GetSegmentId(relay, cfg),
                PresenceState: presence,
                DataPlaneUrl:  relay.DataPlaneUrl ?? "",
                CacheEntries:  Array.Empty<RelayCacheEntrySnapshot>(),
                TotalSizeBytes: 0,
                LastPolledAt:  DateTimeOffset.UtcNow,
                LastError:     null));
            return;
        }

        var url = $"{relay.DataPlaneUrl!.TrimEnd('/')}/api/cache/status";
        using var response = await _http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();

        var json        = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        var entries     = new List<RelayCacheEntrySnapshot>();
        long totalBytes = 0;

        if (json.TryGetProperty("entries", out var entriesEl))
        {
            foreach (var e in entriesEl.EnumerateArray())
            {
                var bundleId = GetStrProp(e, "bundleId");
                var version  = GetStrProp(e, "version");
                var state    = GetStrProp(e, "state");

                long? bytesTotal = null;
                if (e.TryGetProperty("bytesTotal", out var bt) && bt.ValueKind == JsonValueKind.Number)
                    bytesTotal = bt.GetInt64();

                long bytesPulled = 0;
                if (e.TryGetProperty("bytesPulled", out var bp) && bp.ValueKind == JsonValueKind.Number)
                    bytesPulled = bp.GetInt64();

                int upstreamReadCount = 0;
                if (e.TryGetProperty("upstreamReadCount", out var urc) && urc.ValueKind == JsonValueKind.Number)
                    upstreamReadCount = urc.GetInt32();

                var upstreamKind = GetStrProp(e, "upstreamKind");

                entries.Add(new RelayCacheEntrySnapshot(
                    bundleId, version, state, bytesTotal, bytesPulled, upstreamReadCount, upstreamKind));

                if (state == "Cached" && bytesTotal.HasValue)
                    totalBytes += bytesTotal.Value;
            }
        }

        _registry.Store(new RelayStatusSnapshot(
            AgentId:       relay.AgentId,
            SegmentId:     GetSegmentId(relay, cfg),
            PresenceState: presence,
            DataPlaneUrl:  relay.DataPlaneUrl ?? "",
            CacheEntries:  entries,
            TotalSizeBytes: totalBytes,
            LastPolledAt:  DateTimeOffset.UtcNow,
            LastError:     null));

        _log.LogDebug("Polled relay {RelayId}: {Count} entries, {Bytes:N0} bytes total",
            relay.AgentId, entries.Count, totalBytes);
    }

    private static string GetStrProp(JsonElement el, string name)
        => el.TryGetProperty(name, out var p) ? p.GetString() ?? "" : "";

    private static string GetSegmentId(SiteConfigAgent relay, SiteConfig cfg)
    {
        var segment = cfg.Topology.Segments.FirstOrDefault(s =>
            string.Equals(s.RelayAgentId, relay.AgentId, StringComparison.OrdinalIgnoreCase));
        return segment?.SegmentId ?? relay.SegmentId;
    }
}
