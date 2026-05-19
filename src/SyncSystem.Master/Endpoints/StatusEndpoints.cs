using SyncSystem.Contracts;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class StatusEndpoints
{
    public static void MapStatusEndpoints(this WebApplication app)
    {
        app.MapGet("/api/status", GetFleetStatus);
        app.MapGet("/api/status/{agentId}", GetAgentStatus);
    }

    private static IResult GetFleetStatus(IFleetState fleet)
    {
        return Results.Ok(fleet.GetFleetSnapshot());
    }

    private static IResult GetAgentStatus(string agentId, IFleetState fleet, IIdentityResolver resolver)
    {
        var agent = fleet.GetAgent(agentId);
        if (agent is null) return Results.NotFound();
        var logicalNodes = resolver.GetLogicalNodes(agentId);
        return Results.Ok(agent with
        {
            LogicalNodeIds = logicalNodes.Count > 0 ? logicalNodes : null,
        });
    }
}
