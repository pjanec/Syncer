using SyncSystem.Contracts;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class FleetSyncEndpoints
{
    public static IEndpointRouteBuilder MapFleetSyncEndpoints(this IEndpointRouteBuilder app)
    {
        // GET /api/fleet-sync-mode  — return current state
        app.MapGet("/api/fleet-sync-mode", (IFleetSyncModeService svc) =>
        {
            var s = svc.Current;
            return Results.Ok(new
            {
                enabled = s.Enabled,
                enabledAt = s.EnabledAt,
                scheduledOffAt = s.ScheduledOffAt,
                source = s.Source.ToString(),
            });
        });

        // POST /api/fleet-sync-mode  — enable or disable
        app.MapPost("/api/fleet-sync-mode", async (
            EnableFleetSyncRequest req,
            IFleetSyncModeService svc,
            CancellationToken ct) =>
        {
            if (req.Enabled)
            {
                var result = await svc.TryEnableAsync(null, null, FleetSyncEnableSource.Operator, ct);
                return result.Status switch
                {
                    TryEnableStatus.Enabled or TryEnableStatus.AlreadyEnabled =>
                        Results.Ok(new
                        {
                            enabled = svc.Current.Enabled,
                            enabledAt = svc.Current.EnabledAt,
                            source = svc.Current.Source.ToString(),
                        }),
                    TryEnableStatus.Blocked =>
                        Results.Conflict(new
                        {
                            error = "ActiveGroupsPresent",
                            activeGroups = result.BlockedByGroups ?? Array.Empty<string>(),
                            agents = result.BlockedByAgents ?? Array.Empty<string>(),
                        }),
                    _ => Results.Problem("Unexpected result"),
                };
            }
            else
            {
                await svc.DisableAsync(stopAtWindowEnd: false, ct);
                return Results.Ok(new { enabled = false });
            }
        });

        // GET /api/fleet-sync-mode/preview  — preview what dispatcher would do
        app.MapGet("/api/fleet-sync-mode/preview", async (IFleetSyncDispatcher dispatcher, CancellationToken ct) =>
        {
            var items = await dispatcher.PreviewAsync(ct);
            return Results.Ok(items);
        });

        return app;
    }
}

public sealed record EnableFleetSyncRequest(bool Enabled);
