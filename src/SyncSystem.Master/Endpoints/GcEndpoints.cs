using SyncSystem.Master.Models;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class GcEndpoints
{
    public static void MapGcEndpoints(this WebApplication app)
    {
        app.MapPost("/api/gc/preview", PreviewGc);
        app.MapPost("/api/gc/run", RunGc);
        app.MapGet("/api/gc/status", GetGcStatus);
        app.MapGet("/api/gc/history", GetGcHistory);
        app.MapGet("/api/gc/runs/{runId}", GetGcRun);
    }

    /// <summary>POST /api/gc/preview?scope=All — returns a GcPlan (dry-run, no mutations)</summary>
    private static async Task<IResult> PreviewGc(
        string? scope,
        IGcPlanBuilder planBuilder,
        IGcRunner runner,
        CancellationToken ct)
    {
        var gcScope = ParseScope(scope);
        var plan = await planBuilder.BuildPlanAsync(gcScope, ct);

        // Register plan with the runner so it can be referenced in a subsequent run
        if (runner is GcRunner gcRunner)
            gcRunner.RegisterPlan(plan);

        return Results.Ok(MapPlan(plan));
    }

    /// <summary>POST /api/gc/run — body: { planId?, scope? }</summary>
    private static async Task<IResult> RunGc(
        RunGcRequest? req,
        IGcRunner runner,
        CancellationToken ct)
    {
        var scope = ParseScope(req?.Scope);
        var run = await runner.StartRunAsync(req?.PlanId, scope, isScheduled: false, ct);

        if (run is null)
            return Results.Problem("A GC run is already in progress.", statusCode: 409);

        return Results.Accepted($"/api/gc/runs/{run.RunId}", MapRun(run));
    }

    /// <summary>GET /api/gc/status</summary>
    private static IResult GetGcStatus(IGcRunner runner)
    {
        return Results.Ok(new
        {
            isRunning = runner.IsRunning,
            currentRunId = runner.CurrentRunId,
        });
    }

    /// <summary>GET /api/gc/history</summary>
    private static IResult GetGcHistory(IGcRunner runner, int? maxCount)
    {
        var history = runner.GetHistory(maxCount ?? 50);
        return Results.Ok(new { items = history.Select(MapRun).ToList() });
    }

    /// <summary>GET /api/gc/runs/{runId}</summary>
    private static IResult GetGcRun(string runId, IGcRunner runner)
    {
        var run = runner.GetRun(runId);
        if (run is null) return Results.NotFound();
        return Results.Ok(MapRun(run));
    }

    // ── Mapping ────────────────────────────────────────────────────────────────

    private static object MapPlan(GcPlan plan) => new
    {
        planId = plan.PlanId,
        createdAt = plan.CreatedAt,
        expiresAt = plan.ExpiresAt,
        scope = plan.Scope.ToString(),
        totalEvictions = plan.TotalEvictions,
        totalBytesReclaimed = plan.TotalBytesReclaimed,
        nas = new
        {
            evictions = plan.Nas.Evictions.Select(e => new { e.BundleId, e.Version, e.SizeBytes, e.Reason }).ToList(),
            orphanEvictions = plan.Nas.OrphanEvictions.Select(o => new { o.Path, o.SizeBytes, o.Reason }).ToList(),
            totalBytesReclaimed = plan.Nas.TotalBytesReclaimed,
        },
        masterCache = new
        {
            evictions = plan.MasterCache.Evictions.Select(e => new { e.BundleId, e.Version, e.SizeBytes, e.HasActiveReads, e.Reason }).ToList(),
            skipped = plan.MasterCache.Skipped.Select(e => new { e.BundleId, e.Version, e.HasActiveReads }).ToList(),
            totalBytesReclaimed = plan.MasterCache.TotalBytesReclaimed,
        },
        agents = plan.Agents.Select(a => new
        {
            a.AgentId,
            versionEvictions = a.VersionEvictions.Select(v => new { v.BundleId, v.Version, v.Reason }).ToList(),
        }).ToList(),
    };

    private static object MapRun(GcRun run) => new
    {
        runId = run.RunId,
        planId = run.PlanId,
        scope = run.Scope.ToString(),
        state = run.State.ToString(),
        startedAt = run.StartedAt,
        completedAt = run.CompletedAt,
        isScheduled = run.IsScheduled,
        error = run.Error,
        nasVersionsEvicted = run.NasVersionsEvicted,
        masterCacheEntriesEvicted = run.MasterCacheEntriesEvicted,
        agentCommandsIssued = run.AgentCommandsIssued,
        stagingOrphansRemoved = run.StagingOrphansRemoved,
        totalBytesReclaimed = run.TotalBytesReclaimed,
    };

    private static GcScope ParseScope(string? scope) => scope?.ToUpperInvariant() switch
    {
        "NAS" or "NASONLY" => GcScope.NasOnly,
        "MASTERCACHE" or "MASTERCACHEONLY" => GcScope.MasterCacheOnly,
        "NODELOCAL" or "NODELOCALONLY" => GcScope.NodeLocalOnly,
        _ => GcScope.All,
    };
}

/// <summary>Request body for POST /api/gc/run</summary>
public sealed class RunGcRequest
{
    public string? PlanId { get; set; }
    public string? Scope { get; set; }
}
