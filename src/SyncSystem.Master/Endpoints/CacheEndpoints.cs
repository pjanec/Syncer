using SyncSystem.Cache;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class CacheEndpoints
{
    public static void MapCacheEndpoints(this WebApplication app)
    {
        app.MapGet("/api/cache/status", GetCacheStatus);
        app.MapPost("/api/cache/evict", EvictCacheEntry);
    }

    private static IResult GetCacheStatus(ICacheCoordinator cache, IConfiguration config)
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
        catch { /* drive info not available */ }

        var entries = cache.ListEntries().Select(e => new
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
        });

        return Results.Ok(new
        {
            cacheRoot,
            diskFreeGb,
            diskTotalGb,
            entries,
        });
    }

    private static async Task<IResult> EvictCacheEntry(
        EvictRequest req,
        ICacheCoordinator cache,
        CancellationToken ct)
    {
        var entry = cache.Get(req.BundleId, req.Version);
        if (entry is null) return Results.NotFound();

        if (entry.State == CacheFillState.Filling)
            return Results.Conflict(new { message = "Entry is currently being filled; cannot evict." });

        await cache.EvictAsync(req.BundleId, req.Version, ct);
        return Results.Ok(new { evicted = true });
    }

    private sealed record EvictRequest(string BundleId, string Version);
}
