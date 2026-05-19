#if TESTING_ENABLED
using SyncSystem.Cache;
using SyncSystem.Contracts;
using SyncSystem.Master.Hubs;
using SyncSystem.Master.Models;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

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

        app.MapGet("/api/test/state/master", GetMasterState);

        app.MapGet("/api/test/diagnostic-bundle", GetDiagnosticBundle);

        app.MapGet("/api/test/trace/intent/{intentId}", GetIntentTrace);

        app.MapPost("/api/test/force-snapshot", ForceSnapshot);

        // Phase 4: cache state
        app.MapGet("/api/test/state/cache", GetCacheState);

        // Phase 4: network failure injection
        app.MapPost("/api/test/inject/network-failure",   InjectNetworkFailure);
        app.MapDelete("/api/test/inject/network-failure", ClearNetworkFailures);
        app.MapGet("/api/test/inject/network-failure",    ListNetworkFailures);
        app.MapPost("/api/test/inject/network-recovery/{ruleId}", RemoveNetworkFailureRule);
    }

    private static async Task<IResult> GetMasterState(
        IFleetState fleet,
        IBundleRegistry bundleRegistry,
        IIntentRepository intentRepo,
        IOperatorMessageQueue messages,
        TimeProvider time,
        CancellationToken ct)
    {
        var fleetSnapshot = fleet.GetFleetSnapshot();
        var bundles = await bundleRegistry.ListAsync(ct);
        var intents = await intentRepo.ListAsync(ct: ct);
        var msgs = await messages.GetAllAsync(ct);
        var now = time.GetUtcNow();

        var dump = new MasterStateDump(
            fleetSnapshot,
            intents.Select(i => new IntentDetail(i.IntentId, i.AgentId, i.BundleId, i.Version, i.State,
                i.CreatedAt, i.UpdatedAt,
                i.History.Select(h => new Contracts.HistoryEntry(h.At, h.State, h.Detail)).ToList())).ToList(),
            bundles.Select(b => new BundleSummary(b.BundleId, b.DataCategory, b.ActivationMode, b.RetentionCount)).ToList(),
            msgs.Select(m => new OperatorMessageSummary(m.MessageId, m.Severity, m.Title, m.Detail, m.CreatedAt)).ToList()
        );
        return Results.Ok(dump);
    }

    private static async Task<IResult> GetDiagnosticBundle(
        IFleetState fleet,
        IBundleRegistry bundleRegistry,
        IIntentRepository intentRepo,
        IOperatorMessageQueue messages,
        TimeProvider time,
        CancellationToken ct)
    {
        var fleetSnapshot = fleet.GetFleetSnapshot();
        var intents = await intentRepo.ListAsync(ct: ct);
        var msgs = await messages.GetAllAsync(ct);
        var bundles = await bundleRegistry.ListAsync(ct);
        var now = time.GetUtcNow();

        var masterDump = new MasterStateDump(
            fleetSnapshot,
            intents.Select(i => new IntentDetail(i.IntentId, i.AgentId, i.BundleId, i.Version, i.State,
                i.CreatedAt, i.UpdatedAt,
                i.History.Select(h => new Contracts.HistoryEntry(h.At, h.State, h.Detail)).ToList())).ToList(),
            bundles.Select(b => new BundleSummary(b.BundleId, b.DataCategory, b.ActivationMode, b.RetentionCount)).ToList(),
            msgs.Select(m => new OperatorMessageSummary(m.MessageId, m.Severity, m.Title, m.Detail, m.CreatedAt)).ToList()
        );

        var intentTraces = intents.Select(i =>
        {
            var age = (now - i.CreatedAt).TotalSeconds;
            var traces = i.History.Select(h => new TraceEntry(h.At, "StateChange", null, h.State, i.AgentId, h.Detail)).ToList();
            return new IntentWithTrace(i.IntentId, "Deploy", i.State, age, traces);
        }).ToList();

        var health = fleet.GetComponentHealth(time);
        var bundle = new DiagnosticBundle(
            now, masterDump,
            Array.Empty<AgentStateDump>(),
            intentTraces,
            Array.Empty<object>(),
            null,
            msgs.Where(m => m.Severity is "warning" or "error")
                .Select(m => new OperatorMessageSummary(m.MessageId, m.Severity, m.Title, m.Detail, m.CreatedAt)).ToList(),
            health);
        return Results.Ok(bundle);
    }

    private static async Task<IResult> GetIntentTrace(
        string intentId,
        IIntentRepository intentRepo,
        TimeProvider time,
        CancellationToken ct)
    {
        // Try exact match first, then search for per-agent variant: {intentId}-{agentId}
        Intent? intent = null;
        try { intent = await intentRepo.GetAsync(intentId, ct); }
        catch (NotFoundException) { }

        if (intent is null)
        {
            var prefix = intentId + "-";
            var all = await intentRepo.ListAsync(ct: ct);
            intent = all.FirstOrDefault(i => i.IntentId.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        if (intent is null) return Results.NotFound();

        var now = time.GetUtcNow();
        var age = (now - intent.CreatedAt).TotalSeconds;
        var traces = intent.History.Select(h => new TraceEntry(h.At, "StateChange", null, h.State, intent.AgentId, h.Detail)).ToList();
        return Results.Ok(new IntentWithTrace(intent.IntentId, "Deploy", intent.State, age, traces));
    }

    private static async Task<IResult> ForceSnapshot(
        ISnapshotWriter snapshot,
        CancellationToken ct)
    {
        snapshot.MarkDirty();
        await snapshot.FlushAsync(ct);
        return Results.Ok(new { flushed = true });
    }

    // ── Phase 4: Cache state ──────────────────────────────────────────────────

    private static IResult GetCacheState(ICacheCoordinator cache, IConfiguration config)
    {
        var cacheRoot = config["Cache:Root"] ?? "";
        long diskFreeGb  = 0;
        long diskTotalGb = 0;

        try
        {
            var info  = new DriveInfo(Path.GetPathRoot(cacheRoot) ?? cacheRoot);
            diskFreeGb  = info.AvailableFreeSpace / (1024L * 1024 * 1024);
            diskTotalGb = info.TotalSize          / (1024L * 1024 * 1024);
        }
        catch { /* drive info not available in test dirs */ }

        return Results.Ok(new
        {
            cacheRoot,
            diskFreeGb,
            diskTotalGb,
            entries = cache.ListEntries().Select(e => new
            {
                bundleId         = e.BundleId,
                version          = e.Version,
                state            = e.State.ToString(),
                bytesTotal       = e.BytesTotal,
                bytesPulled      = e.BytesPulled,
                startedAt        = e.StartedAt,
                completedAt      = e.CompletedAt,
                failedAttempts   = e.FailedAttempts,
                upstreamReadCount = e.UpstreamReadCount,
                upstreamKind     = e.UpstreamKind,
                activeReads      = 0,
                filledFromNas    = e.CompletedAt,
            }),
        });
    }

    // ── Phase 4: Network failure injection ───────────────────────────────────

    private static IResult InjectNetworkFailure(
        NetworkFailureRuleDto dto,
        NetworkFailureStore store)
    {
        var rule = new NetworkFailureRule(
            RuleId:             Guid.NewGuid(),
            PathPattern:        dto.PathPattern,
            Action:             Enum.Parse<NetworkFailureAction>(dto.Action, ignoreCase: true),
            AfterBytes:         dto.AfterBytes,
            DelayMs:            dto.DelayMs,
            Status:             dto.Status,
            MatchCount:         dto.MatchCount,
            RangeHeaderPattern: dto.RangeHeaderPattern);

        var ruleId = store.AddRule(rule);
        return Results.Ok(new { ruleId });
    }

    private static IResult ClearNetworkFailures(NetworkFailureStore store)
    {
        store.ClearAllRules();
        return Results.Ok(new { cleared = true });
    }

    private static IResult ListNetworkFailures(NetworkFailureStore store)
    {
        var rules = store.ListRules().Select(r => new
        {
            ruleId             = r.RuleId,
            pathPattern        = r.PathPattern,
            action             = r.Action.ToString(),
            afterBytes         = r.AfterBytes,
            delayMs            = r.DelayMs,
            status             = r.Status,
            matchCount         = r.MatchCount,
            rangeHeaderPattern = r.RangeHeaderPattern,
        });
        return Results.Ok(rules);
    }

    private static IResult RemoveNetworkFailureRule(Guid ruleId, NetworkFailureStore store)
    {
        store.RemoveRule(ruleId);
        return Results.Ok(new { removed = true });
    }

    private sealed record NetworkFailureRuleDto(
        string PathPattern,
        string Action,
        long?  AfterBytes          = null,
        int?   DelayMs             = null,
        int?   Status              = null,
        int?   MatchCount          = null,
        string? RangeHeaderPattern = null);
}
#endif
