using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class ConfigEndpoints
{
    public static void MapConfigEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/config/reload", async (
            ISiteConfigStore store,
            CancellationToken ct) =>
        {
            var result = await store.ReloadAsync(ct);
            if (!result.Success)
            {
                var allErrors = result.Errors ?? (result.ErrorMessage is not null
                    ? new[] { result.ErrorMessage }
                    : Array.Empty<string>());
                return Results.BadRequest(new { errors = allErrors });
            }
            return Results.Ok(new
            {
                success      = true,
                configVersion = result.ConfigVersion,
                diff = result.Diff is null ? null : new
                {
                    agentsWithChangedSlices = result.Diff.AgentsWithChangedSlices,
                    summary                = result.Diff.Summary,
                },
            });
        });

        app.MapGet("/api/config", (ISiteConfigStore store) =>
        {
            var cfg = store.Current;
            return Results.Ok(new
            {
                configVersion    = cfg.ConfigVersion,
                loadedFrom       = cfg.LoadedFrom,
                agentCount       = cfg.Topology.Agents.Count,
                segmentCount     = cfg.Topology.Segments.Count,
                ensuredBundleCount = cfg.Bundles.Ensured.Count,
                topology = new
                {
                    master   = cfg.Topology.Master,
                    segments = cfg.Topology.Segments,
                    agents   = cfg.Topology.Agents,
                },
            });
        });
    }
}
