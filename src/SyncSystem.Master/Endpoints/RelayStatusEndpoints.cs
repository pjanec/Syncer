using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class RelayStatusEndpoints
{
    public static void MapRelayStatusEndpoints(this WebApplication app) =>
        app.MapGet("/api/relays/status", GetRelaysStatus);

    private static IResult GetRelaysStatus(IRelayStatusRegistry registry)
    {
        var relays = registry.GetAll().Select(s => new
        {
            agentId        = s.AgentId,
            segmentId      = s.SegmentId,
            presenceState  = s.PresenceState,
            dataPlaneUrl   = s.DataPlaneUrl,
            cacheEntries   = s.CacheEntries.Select(e => new
            {
                bundleId          = e.BundleId,
                version           = e.Version,
                state             = e.State,
                bytesTotal        = e.BytesTotal,
                bytesPulled       = e.BytesPulled,
                upstreamReadCount = e.UpstreamReadCount,
                upstreamKind      = e.UpstreamKind,
            }),
            totalSizeBytes = s.TotalSizeBytes,
            lastPolledAt   = s.LastPolledAt,
            lastError      = s.LastError,
        });

        return Results.Ok(new { relays });
    }
}
