using SyncSystem.Cache;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class ContentEndpoints
{
    public static void MapContentEndpoints(this WebApplication app)
    {
        app.MapGet("/content/bundles/{bundleId}/{version}/{*path}", ServeContent);
    }

    private static async Task<IResult> ServeContent(
        string bundleId,
        string version,
        string path,
        ICacheCoordinator cache,
        CancellationToken ct)
    {
        // Security: reject path traversal
        if (path.Contains(".."))
            return Results.BadRequest("Invalid path");

        string cacheDir;
        try
        {
            cacheDir = await cache.EnsureCachedAsync(bundleId, version, ct);
        }
        catch (Exception)
        {
            // Fill failed after exhausting retries
            var result = Results.StatusCode(503);
            return new RetryAfterResult(503, 300);
        }

        var normalizedPath = path.Replace('/', Path.DirectorySeparatorChar);
        var filePath = Path.Combine(cacheDir, normalizedPath);

        if (!File.Exists(filePath))
            return Results.NotFound();

        // Build ETag from the manifest sha256 if manifest.json is present
        string? eTag = null;
        var manifestPath = Path.Combine(cacheDir, "manifest.json");
        if (File.Exists(manifestPath))
        {
            try
            {
                var manifest = SyncSystem.Manifest.ManifestSerializer.Deserialize(
                    await File.ReadAllBytesAsync(manifestPath, ct));
                if (manifest.Archive?.Sha256 is { } sha256)
                    eTag = sha256;
            }
            catch { /* ignore — serve without ETag */ }
        }

        if (eTag is not null)
            return Results.File(filePath, "application/octet-stream",
                entityTag: new($"\"{eTag}\"", false), enableRangeProcessing: true);

        return Results.File(filePath, "application/octet-stream", enableRangeProcessing: true);
    }

    // ── Minimal IResult wrapper to emit Retry-After header ───────────────────

    private sealed class RetryAfterResult : IResult
    {
        private readonly int _statusCode;
        private readonly int _retryAfterSeconds;

        public RetryAfterResult(int statusCode, int retryAfterSeconds)
        {
            _statusCode        = statusCode;
            _retryAfterSeconds = retryAfterSeconds;
        }

        public Task ExecuteAsync(HttpContext httpContext)
        {
            httpContext.Response.StatusCode = _statusCode;
            httpContext.Response.Headers["Retry-After"] = _retryAfterSeconds.ToString();
            return Task.CompletedTask;
        }
    }
}
