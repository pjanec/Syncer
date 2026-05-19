using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class SafeWindowEndpoints
{
    public static void MapSafeWindowEndpoints(this WebApplication app)
    {
        app.MapPost("/api/safe-window", SetWindow);
        app.MapGet("/api/safe-window/pending", GetPending);
        app.MapGet("/api/safe-window/status", GetStatus);
    }

    private static async Task<IResult> SetWindow(
        SafeWindowRequest req,
        ISafeWindowCoordinator coordinator,
        IIdentityResolver resolver,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.BundleId))
            return Results.Problem("BundleId is required.", statusCode: 400);

        var agentId = resolver.ResolveAgentId(req.LogicalNodeId);
        if (agentId is null)
            return Results.NotFound(new { error = $"No agent found for logicalNodeId={req.LogicalNodeId}" });

        var results = await coordinator.SetWindowAsync(req.LogicalNodeId, req.BundleId, req.WindowOpen, ct);

        return Results.Ok(new SafeWindowResponse(
            req.LogicalNodeId,
            req.BundleId,
            req.WindowOpen,
            results.Select(r => new SafeWindowAgentResult(r.AgentId, r.AgentSwapEligible, r.AgentSwapEligibleReason, r.SignalSent)).ToList()));
    }

    private static IResult GetPending(
        int logicalNodeId,
        IIntentRepository intentRepo,
        IIdentityResolver resolver,
        ISafeWindowCoordinator coordinator)
    {
        var agentId = resolver.ResolveAgentId(logicalNodeId);
        if (agentId is null)
            return Results.NotFound(new { error = $"No agent found for logicalNodeId={logicalNodeId}" });

        var snapshot = coordinator.GetSnapshot();
        var awaitingBundles = snapshot.AgentsAwaiting
            .Where(a => a.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase))
            .Select(a => a.BundleId)
            .ToList();

        var allIntents = intentRepo.GetAll();
        var pending = allIntents
            .Where(i => i.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase)
                     && i.State == "AwaitingSafeWindow")
            .Select(i => new PendingActivationDetail(i.BundleId, i.Version ?? "", i.IntentId, i.UpdatedAt))
            .ToList();

        return Results.Ok(new SafeWindowPendingResponse(logicalNodeId, agentId, pending));
    }

    private static IResult GetStatus(ISafeWindowCoordinator coordinator)
    {
        var snapshot = coordinator.GetSnapshot();

        var flags = snapshot.WindowFlags
            .Select(f => new WindowFlagEntry(f.LogicalNodeId, f.BundleId, f.Open))
            .ToList();

        var awaiting = snapshot.AgentsAwaiting
            .GroupBy(a => a.AgentId)
            .Select(g => new AgentAwaitingEntry(g.Key, g.Select(x => x.BundleId).ToList()))
            .ToList();

        return Results.Ok(new SafeWindowStatusDump(flags, awaiting));
    }
}

// ── Request/Response DTOs ─────────────────────────────────────────────────────────────────────

public sealed record SafeWindowRequest(int LogicalNodeId, string BundleId, bool WindowOpen);

public sealed record SafeWindowAgentResult(
    string AgentId,
    bool AgentSwapEligible,
    string? AgentSwapEligibleReason,
    bool SignalSent);

public sealed record SafeWindowResponse(
    int LogicalNodeId,
    string BundleId,
    bool WindowOpen,
    IReadOnlyList<SafeWindowAgentResult> Results);

public sealed record PendingActivationDetail(
    string BundleId,
    string Version,
    string IntentId,
    DateTimeOffset UpdatedAt);

public sealed record SafeWindowPendingResponse(
    int LogicalNodeId,
    string AgentId,
    IReadOnlyList<PendingActivationDetail> Pending);

public sealed record WindowFlagEntry(int LogicalNodeId, string BundleId, bool Open);

public sealed record AgentAwaitingEntry(string AgentId, IReadOnlyList<string> BundleIds);

public sealed record SafeWindowStatusDump(
    IReadOnlyList<WindowFlagEntry> WindowFlags,
    IReadOnlyList<AgentAwaitingEntry> AgentsAwaiting);
