#if TESTING_ENABLED
using SyncSystem.Cache;

namespace SyncSystem.Agent;

/// <summary>
/// HTTP endpoints served by relay agents: content delivery and cache status.
/// These are registered only when IsRelay=true and Testing:Enabled=true.
/// </summary>
public static class RelayEndpoints
{
    public static void MapRelayContentEndpoints(this WebApplication app)
    {
        app.MapGet("/content/bundles/{bundleId}/{version}/{*filePath}", ServeRelayContent);
    }

    public static void MapRelayCacheStatusEndpoint(this WebApplication app)
    {
        app.MapGet("/api/cache/status", GetRelayCacheStatus);
    }

    private static async Task<IResult> ServeRelayContent(
        string bundleId,
        string version,
        string filePath,
        ICacheCoordinator cache,
        CancellationToken ct)
    {
        string cachedDir;
        try
        {
            cachedDir = await cache.EnsureCachedAsync(bundleId, version, ct);
        }
        catch (Exception ex)
        {
            return Results.Problem($"Relay cache fill failed: {ex.Message}", statusCode: 502);
        }

        var fullPath = Path.Combine(cachedDir, filePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(fullPath))
            return Results.NotFound();

        var mimeType = filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? "application/json"
            : "application/octet-stream";

        return new CountingFileResult(bundleId, version, fullPath, mimeType, cache);
    }

    private static IResult GetRelayCacheStatus(ICacheCoordinator cache)
    {
        return Results.Ok(new
        {
            entries = cache.ListEntries().Select(e => new
            {
                bundleId          = e.BundleId,
                version           = e.Version,
                state             = e.State.ToString(),
                bytesTotal        = e.BytesTotal,
                bytesPulled       = e.BytesPulled,
                startedAt         = e.StartedAt,
                completedAt       = e.CompletedAt,
                failedAttempts    = e.FailedAttempts,
                upstreamReadCount = e.UpstreamReadCount,
                upstreamKind      = e.UpstreamKind,
                filledFromNas     = e.CompletedAt,
            }),
        });
    }
}
#endif
