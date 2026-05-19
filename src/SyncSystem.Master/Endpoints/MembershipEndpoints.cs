using SyncSystem.Contracts;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class MembershipEndpoints
{
    public static void MapMembershipEndpoints(this IEndpointRouteBuilder app)
    {
        // POST /api/membership — set/clear agent group membership
        app.MapPost("/api/membership", async (
            SetMembershipRequest req,
            MembershipService service,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.AgentId) && req.LogicalNodeId is null)
                return Results.BadRequest(new { error = "agentId or logicalNodeId required" });

            try
            {
                var response = await service.SetMembershipAsync(req, ct);
                return Results.Ok(response);
            }
            catch (NotFoundException ex)
            {
                return Results.NotFound(new { error = ex.Message });
            }
            catch (ConflictException ex)
            {
                return ex.Detail is not null
                    ? Results.Conflict(new { error = ex.Message, data = ex.Detail })
                    : Results.Conflict(new { error = ex.Message });
            }
        });

        // GET /api/membership/agents — list all agents with their current group
        app.MapGet("/api/membership/agents", (IFleetState fleet) =>
        {
            var memberships = fleet.GetAllMemberships();
            return Results.Ok(new
            {
                agents = memberships.Select(m => new { agentId = m.AgentId, groupId = m.GroupId }).ToList(),
            });
        });

        // GET /api/groups — list all active groups and their members
        app.MapGet("/api/groups", (IFleetState fleet) =>
        {
            var all = fleet.GetAllMemberships();
            var groups = all
                .Where(m => !string.IsNullOrWhiteSpace(m.GroupId))
                .GroupBy(m => m.GroupId!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new GroupEntry(
                    g.Key,
                    g.Select(m => new GroupMemberEntry(m.AgentId, Array.Empty<int>())).ToList()))
                .ToList();
            return Results.Ok(new GroupsResponse(groups));
        });

        // GET /api/groups/{groupId} — members of a specific group
        app.MapGet("/api/groups/{groupId}", (string groupId, IFleetState fleet) =>
        {
            var agents = fleet.GetAgentsInGroup(groupId);
            if (agents.Count == 0)
                return Results.NotFound(new { error = $"Group '{groupId}' not found or has no members" });
            return Results.Ok(new MembershipQueryResponse(groupId, agents));
        });
    }
}
