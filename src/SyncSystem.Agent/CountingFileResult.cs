using SyncSystem.Cache;

namespace SyncSystem.Agent;

/// <summary>
/// Serves a physical file while tracking the active concurrent read count
/// on the corresponding cache entry so the GC can protect in-use files from eviction.
/// </summary>
public sealed class CountingFileResult : IResult
{
    private readonly string              _bundleId;
    private readonly string              _version;
    private readonly string              _fullPath;
    private readonly string              _contentType;
    private readonly ICacheCoordinator   _coordinator;

    public CountingFileResult(
        string             bundleId,
        string             version,
        string             fullPath,
        string             contentType,
        ICacheCoordinator  coordinator)
    {
        _bundleId    = bundleId;
        _version     = version;
        _fullPath    = fullPath;
        _contentType = contentType;
        _coordinator = coordinator;
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        _coordinator.BeginRead(_bundleId, _version);
        try
        {
            await Results.File(_fullPath, _contentType, enableRangeProcessing: true)
                         .ExecuteAsync(httpContext);
        }
        finally
        {
            _coordinator.EndRead(_bundleId, _version);
        }
    }
}
