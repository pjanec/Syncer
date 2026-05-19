#if TESTING_ENABLED
using Microsoft.Extensions.DependencyInjection;
using SyncSystem.Contracts;
using SyncSystem.Agent;

namespace SyncSystem.Agent;

public static class TestEndpoints
{
    public static void MapTestEndpoints(this WebApplication app)
    {
        app.MapGet("/api/test/health", () => Results.Ok(new { status = "healthy" }));

        app.MapPost("/api/test/shutdown", (IHostApplicationLifetime lifetime) =>
        {
            lifetime.StopApplication();
            return Results.Ok();
        });

        app.MapGet("/api/test/state/agent", GetAgentState);

        app.MapGet("/api/test/state/agent/slice", GetAgentSlice);

        app.MapGet("/api/test/bundles/{bundleId}/state", GetBundleState);

        // Phase 8: recording test endpoints
        app.MapGet("/api/test/recording/job", async (string sessionId, int logicalNodeId, AgentDb db, CancellationToken ct) =>
        {
            var job = await db.GetRecordingJobAsync(sessionId, logicalNodeId, ct);
            return job is null ? Results.NotFound() : Results.Ok(job);
        });

        app.MapGet("/api/test/recording/extracted", async (AgentDb db, CancellationToken ct) =>
            Results.Ok(await db.GetAllExtractedRecordingsAsync(ct)));

        app.MapPost("/api/test/recording/activeReads", async (string sessionId, int logicalNodeId, int delta, AgentDb db, CancellationToken ct) =>
        {
            await db.ModifyActiveReadsAsync(sessionId, logicalNodeId, delta, ct);
            return Results.Ok();
        });

        // Phase 8: trigger GC immediately for testing
        app.MapPost("/api/test/recording/gc", async (HttpContext ctx, CancellationToken ct) =>
        {
            var gc = ctx.RequestServices.GetServices<IHostedService>()
                .OfType<RecordingGarbageCollector>().FirstOrDefault();
            if (gc is null) return Results.Problem("GC service not found");
            await gc.RunGcAsync(ct);
            return Results.Ok();
        });

        // Phase 10: time control
        app.MapPost("/api/test/time/set", (TimeSetRequest req, TimeProvider timeProvider) =>
        {
            if (timeProvider is not TestTimeProvider ttp)
                return Results.BadRequest(new { error = "TimeProvider is not a TestTimeProvider" });
            var advancing = req.Drift?.Equals("Advancing", StringComparison.OrdinalIgnoreCase) == true;
            ttp.Set(req.Time, advancing);
            return Results.Ok(new { time = ttp.GetUtcNow(), drift = advancing ? "Advancing" : "Frozen" });
        });

        app.MapGet("/api/test/time", (TimeProvider timeProvider) =>
            Results.Ok(new { time = timeProvider.GetUtcNow(), isTestTimeProvider = timeProvider is TestTimeProvider }));
    }

    private static async Task<IResult> GetAgentState(AgentDb db, AgentSliceManager sliceManager, IChunkStateRepository chunkRepo, IConfiguration config, CancellationToken ct)
    {
        var agentId = config["AgentId"] ?? "unknown";
        var bundleStates = await db.GetAllBundleStatesAsync(ct);
        var installedVersions = await db.GetAllInstalledVersionsAsync(ct);
        var pendingIntents = await db.GetAllPendingIntentsAsync(ct);
        var transferJobs  = await db.ListTransferJobsAsync(ct);
        var chunkStateRows = await chunkRepo.GetAllAsync(ct);

        var pendingCommands = pendingIntents
            .Where(p => p.State is not "Complete" and not "Failed" and not "Cancelled")
            .Select(p => new PendingCommandSummary(p.CommandId, p.Kind, p.BundleId, p.Version, p.State, p.ReceivedAt))
            .ToList();

        var transfers = transferJobs
            .Select(t => new TransferDetail(t.BundleId, t.Version, t.DestPath, t.BytesTotal, t.BytesDone, 0, null, null))
            .ToList();

        var chunkStates = chunkStateRows.Select(r => new
        {
            bundleId       = r.BundleId,
            version        = r.Version,
            chunkIndex     = r.ChunkIndex,
            verified       = r.Verified,
            failureCount   = r.FailureCount,
            bytesAttempted = r.BytesAttempted,
            lastAttemptAt  = r.LastAttemptAt,
        }).ToList();

        return Results.Ok(new
        {
            agentId,
            bundleStates = bundleStates.Select(b => new BundleStateSummary(b.State, b.ActiveVersion, null)).ToList(),
            installedVersions = installedVersions.Select(v => new InstalledVersionSummary(v.BundleId, v.Version, v.InstalledAt, v.GroupHash, v.LocalPath)).ToList(),
            pendingCommands,
            transfers,
            chunkStates,
            // Phase 3 extensions
            slice = sliceManager.Current,
            configUpdatesReceived = sliceManager.UpdatesReceived,
            lastConfigUpdateAt = sliceManager.LastUpdatedAt,
        });
    }

    private static IResult GetAgentSlice(AgentSliceManager sliceManager) =>
        Results.Ok(sliceManager.Current);

    private static async Task<IResult> GetBundleState(string bundleId, AgentDb db, CancellationToken ct)
    {
        var state = await db.GetBundleStateAsync(bundleId, ct);
        if (state is null) return Results.NotFound();
        return Results.Ok(new
        {
            bundleId = state.BundleId,
            state = state.State,
            version = state.ActiveVersion,
            activeVersion = state.ActiveVersion,
            stagedVersion = state.StagedVersion,
            updatedAt = state.UpdatedAt,
        });
    }

    private sealed record TimeSetRequest(DateTimeOffset Time, string? Drift);
}
#endif
