using SyncSystem.Master.Models;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class VerifyEndpoints
{
    public static void MapVerifyEndpoints(this WebApplication app)
    {
        app.MapPost("/api/verify", PostVerify);
    }

    private static async Task<IResult> PostVerify(
        VerifyRequest req,
        IFleetState fleet,
        IIntentRepository intentRepo,
        IIntentDispatcher dispatcher,
        ISnapshotWriter snapshot,
        TimeProvider time,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.AgentId) || string.IsNullOrWhiteSpace(req.BundleId))
            return Results.Problem("agentId and bundleId are required.", statusCode: 400);

        var agent = fleet.GetAgent(req.AgentId);
        if (agent is null)
            return Results.NotFound(new { error = $"Agent '{req.AgentId}' not found." });

        if (agent.Presence != "Online")
            return Results.Conflict(new { error = $"Agent '{req.AgentId}' is not Online (presence={agent.Presence})." });

        if (!agent.Bundles.TryGetValue(req.BundleId, out var bundleState))
            return Results.NotFound(new { error = $"Bundle '{req.BundleId}' not found on agent '{req.AgentId}'." });

        if (bundleState.State != "Active")
            return Results.Conflict(new { error = $"Bundle '{req.BundleId}' is not Active on agent '{req.AgentId}' (state={bundleState.State})." });

        var version = bundleState.Version;
        if (string.IsNullOrWhiteSpace(version))
            return Results.Conflict(new { error = $"Bundle '{req.BundleId}' has no active version." });

        var intentId = Guid.NewGuid().ToString();
        var now = time.GetUtcNow();
        var intent = new Intent
        {
            IntentId  = intentId,
            AgentId   = req.AgentId,
            BundleId  = req.BundleId,
            Version   = version,
            State     = "Pending",
            CreatedAt = now,
            UpdatedAt = now,
        };
        intent.History.Add(new HistoryEntry { At = now, State = "Pending" });

        await intentRepo.CreateAsync(intent, ct);
        await dispatcher.DispatchVerifyAsync(intent, ct);
        snapshot.MarkDirty();

        return Results.Accepted(value: new { intentId });
    }
}

public sealed record VerifyRequest(string AgentId, string BundleId);
