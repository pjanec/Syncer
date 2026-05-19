using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using SyncSystem.Contracts;
using SyncSystem.Master.Hubs;

namespace SyncSystem.Master.Services;

public interface ISafeWindowCoordinator
{
    /// <summary>
    /// Called by the FakeApp (or operator) to update the safe-window flag for a logical node.
    /// Returns a list of results describing whether signals were sent to agents.
    /// </summary>
    Task<IReadOnlyList<SafeWindowResult>> SetWindowAsync(int logicalNodeId, string bundleId, bool windowOpen, CancellationToken ct);

    /// <summary>
    /// Called from SyncHub.Register/ReportStatus when an agent reports it is AwaitingSafeWindow.
    /// Re-evaluates the AND and sends the signal if all nodes are open.
    /// </summary>
    Task NotifyAwaitingAsync(string agentId, string bundleId, CancellationToken ct);

    /// <summary>
    /// Called when an agent's bundle leaves AwaitingSafeWindow (completes activation or cancels).
    /// Removes the agent from the awaiting registry.
    /// </summary>
    void NotifyNotAwaiting(string agentId, string bundleId);

    /// <summary>Returns a snapshot of current coordinator state for status endpoints.</summary>
    SafeWindowSnapshot GetSnapshot();
}

public sealed record SafeWindowResult(
    string AgentId,
    bool AgentSwapEligible,
    string? AgentSwapEligibleReason,
    bool SignalSent);

public sealed class SafeWindowSnapshot
{
    public IReadOnlyList<(int LogicalNodeId, string BundleId, bool Open)> WindowFlags { get; init; } = [];
    public IReadOnlyList<(string AgentId, string BundleId)> AgentsAwaiting { get; init; } = [];
}

public sealed class SafeWindowCoordinator : ISafeWindowCoordinator
{
    // (logicalNodeId, bundleId) → windowOpen
    private readonly ConcurrentDictionary<(int, string), bool> _windowFlags = new();

    // (agentId, bundleId) → true (set when agent is in AwaitingSafeWindow state)
    private readonly ConcurrentDictionary<(string, string), bool> _agentAwaiting = new();

    private readonly IIdentityResolver _identity;
    private readonly IHubContext<SyncHub> _hubContext;
    private readonly IFleetState _fleet;
    private readonly ILogger<SafeWindowCoordinator> _log;

    public SafeWindowCoordinator(
        IIdentityResolver identity,
        IHubContext<SyncHub> hubContext,
        IFleetState fleet,
        ILogger<SafeWindowCoordinator> log)
    {
        _identity  = identity;
        _hubContext = hubContext;
        _fleet     = fleet;
        _log       = log;
    }

    public async Task<IReadOnlyList<SafeWindowResult>> SetWindowAsync(
        int logicalNodeId, string bundleId, bool windowOpen, CancellationToken ct)
    {
        _windowFlags[(logicalNodeId, bundleId)] = windowOpen;
        _log.LogInformation("SafeWindow set: logicalNodeId={NodeId} bundle={BundleId} open={Open}",
            logicalNodeId, bundleId, windowOpen);

        // Resolve which agent owns this logical node and check whether to signal
        var agentId = _identity.ResolveAgentId(logicalNodeId);
        if (agentId is null)
        {
            _log.LogWarning("SetWindow: no agent found for logicalNodeId={NodeId}", logicalNodeId);
            return [];
        }

        var results = new List<SafeWindowResult>();
        var andResult = ComputeAnd(agentId, bundleId);
        var isAwaiting = _agentAwaiting.ContainsKey((agentId, bundleId));

        if (andResult && isAwaiting)
        {
            var sent = await SendSignalAsync(agentId, bundleId, open: true, ct);
            results.Add(new SafeWindowResult(agentId, true, null, sent));
        }
        else if (!andResult && isAwaiting)
        {
            results.Add(new SafeWindowResult(agentId, false,
                $"Not all logical nodes have window open for bundle '{bundleId}'", false));
        }
        else
        {
            results.Add(new SafeWindowResult(agentId, andResult,
                isAwaiting ? null : "Agent is not awaiting safe window", false));
        }

        return results;
    }

    public async Task NotifyAwaitingAsync(string agentId, string bundleId, CancellationToken ct)
    {
        _agentAwaiting[(agentId, bundleId)] = true;
        _log.LogInformation("NotifyAwaiting: agent={AgentId} bundle={BundleId}", agentId, bundleId);

        // Evaluate AND immediately — perhaps the window is already open
        var andResult = ComputeAnd(agentId, bundleId);
        if (andResult)
        {
            await SendSignalAsync(agentId, bundleId, open: true, ct);
        }
    }

    public void NotifyNotAwaiting(string agentId, string bundleId)
    {
        _agentAwaiting.TryRemove((agentId, bundleId), out _);
        _log.LogDebug("NotifyNotAwaiting: agent={AgentId} bundle={BundleId}", agentId, bundleId);
    }

    public SafeWindowSnapshot GetSnapshot()
    {
        var flags = _windowFlags
            .Select(kvp => (kvp.Key.Item1, kvp.Key.Item2, kvp.Value))
            .ToList();
        var awaiting = _agentAwaiting.Keys
            .Select(k => (k.Item1, k.Item2))
            .ToList();
        return new SafeWindowSnapshot { WindowFlags = flags, AgentsAwaiting = awaiting };
    }

    // ── Private ───────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Computes the AND of all window flags for every logical node assigned to the agent
    /// for the given bundle. Vacuous AND (no logical nodes) returns true.
    /// </summary>
    private bool ComputeAnd(string agentId, string bundleId)
    {
        var nodes = _identity.GetLogicalNodes(agentId);
        if (nodes.Count == 0) return true;  // vacuous AND

        foreach (var nodeId in nodes)
        {
            if (!_windowFlags.TryGetValue((nodeId, bundleId), out var open) || !open)
                return false;
        }
        return true;
    }

    private async Task<bool> SendSignalAsync(string agentId, string bundleId, bool open, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(agentId);
        if (connId is null)
        {
            _log.LogWarning("SendSignal: agent {AgentId} is offline, cannot send SignalSafeWindow", agentId);
            return false;
        }

        try
        {
            var msg = new SignalSafeWindowMessage(bundleId, open);
            await _hubContext.Clients.Client(connId).SendAsync("SignalSafeWindow", msg, ct);
            _log.LogInformation("SignalSafeWindow sent: agent={AgentId} bundle={BundleId} open={Open}",
                agentId, bundleId, open);
            return true;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to send SignalSafeWindow to agent {AgentId}", agentId);
            return false;
        }
    }
}
