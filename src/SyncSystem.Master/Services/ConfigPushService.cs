using Microsoft.AspNetCore.SignalR;
using SyncSystem.Contracts;
using SyncSystem.Master.Hubs;

namespace SyncSystem.Master.Services;

public sealed class ConfigPushService : BackgroundService
{
    private readonly ISiteConfigStore _config;
    private readonly IHubContext<SyncHub> _hub;
    private readonly IFleetState _fleet;
    private readonly ILogger<ConfigPushService> _log;
    // Per-segment coalesce cancellation tokens (2-second window)
    private readonly Dictionary<string, CancellationTokenSource> _coalesceCtsBySegment = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _coalesceLock = new();

    public ConfigPushService(
        ISiteConfigStore config,
        IHubContext<SyncHub> hub,
        IFleetState fleet,
        ILogger<ConfigPushService> log)
    {
        _config = config;
        _hub    = hub;
        _fleet  = fleet;
        _log    = log;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _config.Changed += async (_, args) =>
        {
            var connectedAgents = _fleet.GetAllMemberships()
                .Select(m => m.AgentId)
                .Where(id => _fleet.GetConnectionId(id) is not null);

            var toPush = connectedAgents
                .Union(args.Diff.AgentsWithChangedSlices, StringComparer.OrdinalIgnoreCase);

            foreach (var agentId in toPush)
            {
                var connId = _fleet.GetConnectionId(agentId);
                if (connId is null) continue;

                var slice   = _config.ComputeSlice(agentId);
                var message = new ConfigUpdateMessage(slice, _config.Current.ConfigVersion.ToString("O"));

                try
                {
                    await _hub.Clients.Client(connId)
                        .SendAsync("ConfigUpdate", message, stoppingToken);
                    _log.LogInformation("Pushed ConfigUpdate to agent {AgentId} (configVersion={V})",
                        agentId, slice.ConfigVersion);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to push ConfigUpdate to agent {AgentId}", agentId);
                }
            }
        };

        // Phase 5: subscribe to presence changes to re-push slices when relays come online/offline
        _fleet.PresenceChanged += (_, args) => ScheduleSegmentRepush(args.AgentId, stoppingToken);

        return Task.CompletedTask;
    }

    /// <summary>
    /// When a relay's presence changes, schedule a re-push for all agents in the relay's segment
    /// after a 2-second coalescing window to avoid a thundering herd.
    /// </summary>
    private void ScheduleSegmentRepush(string relayAgentId, CancellationToken stoppingToken)
    {
        var cfg      = _config.Current;
        var relayDef = cfg.Topology.Agents.FirstOrDefault(
            a => a.AgentId.Equals(relayAgentId, StringComparison.OrdinalIgnoreCase));

        // Only react to relay agents
        if (relayDef is null || !relayDef.IsRelay) return;

        var segmentId = cfg.Topology.Segments
            .FirstOrDefault(s => string.Equals(s.RelayAgentId, relayAgentId, StringComparison.OrdinalIgnoreCase))
            ?.SegmentId;

        if (segmentId is null) return;

        _log.LogInformation("Relay {RelayId} presence changed — scheduling segment {SegmentId} slice repush",
            relayAgentId, segmentId);

        CancellationTokenSource newCts;
        lock (_coalesceLock)
        {
            if (_coalesceCtsBySegment.TryGetValue(segmentId, out var existingCts))
                existingCts.Cancel();

            newCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            _coalesceCtsBySegment[segmentId] = newCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), newCts.Token);
                await RepushSegmentAsync(segmentId, newCts.Token);
            }
            catch (OperationCanceledException) { /* superseded by a newer event */ }
        }, newCts.Token);
    }

    private async Task RepushSegmentAsync(string segmentId, CancellationToken ct)
    {
        var cfg          = _config.Current;
        var segmentAgents = cfg.Topology.Agents
            .Where(a => string.Equals(a.SegmentId, segmentId, StringComparison.OrdinalIgnoreCase)
                     && !a.IsRelay && !a.IsMaster)
            .Select(a => a.AgentId);

        foreach (var agentId in segmentAgents)
        {
            var connId = _fleet.GetConnectionId(agentId);
            if (connId is null) continue;

            var slice   = _config.ComputeSlice(agentId);
            var message = new ConfigUpdateMessage(slice, cfg.ConfigVersion.ToString("O"));

            try
            {
                await _hub.Clients.Client(connId)
                    .SendAsync("ConfigUpdate", message, ct);
                _log.LogInformation(
                    "Repushed ConfigUpdate to segment {SegmentId} agent {AgentId} (source={Kind})",
                    segmentId, agentId, slice.DataSource.Kind);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to repush ConfigUpdate to agent {AgentId}", agentId);
            }
        }
    }
}
