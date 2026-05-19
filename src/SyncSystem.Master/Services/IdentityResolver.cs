using SyncSystem.Contracts;

namespace SyncSystem.Master.Services;

// ── Interfaces ─────────────────────────────────────────────────────────────────────────────────

public interface IIdentityResolver
{
    string? ResolveAgentId(int logicalNodeId);
    IReadOnlyList<int> GetLogicalNodes(string agentId);
    AgentResolutionResult ResolveTarget(TargetSpec target);
}

// ── Resolution result (discriminated union) ────────────────────────────────────────────────────

public sealed class AgentResolutionResult
{
    public bool IsSuccess   { get; private init; }
    public bool IsNotFound  { get; private init; }
    public bool IsBadRequest { get; private init; }
    public bool IsEmptySet  { get; private init; }
    public IReadOnlyList<string> AgentIds { get; private init; } = Array.Empty<string>();
    public string? ErrorMessage { get; private init; }

    public static AgentResolutionResult Success(IEnumerable<string> agentIds) =>
        new() { IsSuccess = true, AgentIds = agentIds.Distinct(StringComparer.OrdinalIgnoreCase).ToList() };
    public static AgentResolutionResult EmptySet() =>
        new() { IsSuccess = true, IsEmptySet = true, AgentIds = Array.Empty<string>() };
    public static AgentResolutionResult NotFound(string message) =>
        new() { IsNotFound = true, ErrorMessage = message };
    public static AgentResolutionResult BadRequest(string message) =>
        new() { IsBadRequest = true, ErrorMessage = message };
}

// ── Resolver ───────────────────────────────────────────────────────────────────────────────────

public sealed class IdentityResolver : IIdentityResolver
{
    private readonly ISiteConfigStore _config;
    private readonly IFleetState _fleet;

    public IdentityResolver(ISiteConfigStore config, IFleetState fleet)
    {
        _config = config;
        _fleet = fleet;
    }

    public string? ResolveAgentId(int logicalNodeId)
    {
        var cfg = _config.Current;
        foreach (var agent in cfg.Topology.Agents)
            if (agent.LogicalNodeIds.Contains(logicalNodeId))
                return agent.AgentId;
        return null;
    }

    public IReadOnlyList<int> GetLogicalNodes(string agentId)
    {
        var cfg = _config.Current;
        var agent = cfg.Topology.Agents.FirstOrDefault(a =>
            a.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase));
        return (IReadOnlyList<int>?)agent?.LogicalNodeIds ?? Array.Empty<int>();
    }

    public AgentResolutionResult ResolveTarget(TargetSpec target)
    {
        var cfg = _config.Current;

        return target.Type?.ToLowerInvariant() switch
        {
            "fleet" =>
                AgentResolutionResult.Success(cfg.Topology.Agents
                    .Where(a => !a.IsMaster && !a.IsRelay)
                    .Select(a => a.AgentId)),

            "agent" =>
                ResolveAgents(target.AgentIds ?? Array.Empty<string>(), cfg),

            "logicalnode" =>
                ResolveLogicalNodes((IReadOnlyList<int>?)target.LogicalNodeIds ?? Array.Empty<int>(), cfg),

            "group" =>
                string.IsNullOrWhiteSpace(target.GroupId)
                    ? AgentResolutionResult.BadRequest("groupId required for Group target type")
                    : ResolveGroup(target.GroupId),

            "capability" =>
                string.IsNullOrWhiteSpace(target.CapabilityFilter)
                    ? AgentResolutionResult.BadRequest("capabilityFilter required for Capability target type")
                    : AgentResolutionResult.Success(cfg.Topology.Agents
                        .Where(a => a.Capabilities.Contains(target.CapabilityFilter, StringComparer.OrdinalIgnoreCase))
                        .Select(a => a.AgentId)),

            _ => AgentResolutionResult.BadRequest($"Unknown target type: {target.Type}")
        };
    }

    private AgentResolutionResult ResolveAgents(IEnumerable<string> agentIds, SiteConfig cfg)
    {
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        var configuredIds = cfg.Topology.Agents.Select(a => a.AgentId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var id in agentIds)
        {
            // Accept if in config topology or currently online (config may not be loaded)
            if (configuredIds.Contains(id) || _fleet.GetAgent(id) is not null)
                resolved.Add(id);
            else
                missing.Add(id);
        }

        return missing.Count > 0
            ? AgentResolutionResult.NotFound($"Unknown agentIds: {string.Join(", ", missing)}")
            : AgentResolutionResult.Success(resolved);
    }

    private AgentResolutionResult ResolveLogicalNodes(IEnumerable<int> nodeIds, SiteConfig cfg)
    {
        var resolved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var missing = new List<int>();

        foreach (var id in nodeIds)
        {
            var agentId = ResolveAgentId(id);
            if (agentId is null)
                missing.Add(id);
            else
                resolved.Add(agentId);
        }

        return missing.Count > 0
            ? AgentResolutionResult.NotFound($"Unknown logicalNodeIds: {string.Join(", ", missing)}")
            : AgentResolutionResult.Success(resolved);
    }

    private AgentResolutionResult ResolveGroup(string groupId)
    {
        var agents = _fleet.GetAgentsInGroup(groupId);
        return agents.Count == 0
            ? AgentResolutionResult.EmptySet()
            : AgentResolutionResult.Success(agents);
    }
}
