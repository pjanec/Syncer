using SyncSystem.Contracts;
using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

public sealed class MembershipService
{
    private readonly IFleetState _fleet;
    private readonly IIdentityResolver _resolver;
    private readonly IBundleRegistry _registry;
    private readonly IPublishedVersionStore _versions;
    private readonly IIntentRepository _intents;
    private readonly IIntentDispatcher _dispatcher;
    private readonly ISnapshotWriter _snapshot;
    private readonly IFleetSyncModeService _fleetSyncMode;
    private readonly ILogger<MembershipService> _log;

    public MembershipService(
        IFleetState fleet,
        IIdentityResolver resolver,
        IBundleRegistry registry,
        IPublishedVersionStore versions,
        IIntentRepository intents,
        IIntentDispatcher dispatcher,
        ISnapshotWriter snapshot,
        IFleetSyncModeService fleetSyncMode,
        ILogger<MembershipService> log)
    {
        _fleet      = fleet;
        _resolver   = resolver;
        _registry   = registry;
        _versions   = versions;
        _intents    = intents;
        _dispatcher = dispatcher;
        _snapshot   = snapshot;
        _fleetSyncMode = fleetSyncMode;
        _log        = log;
    }

    public async Task<SetMembershipResponse> SetMembershipAsync(SetMembershipRequest req, CancellationToken ct)
    {
        // Phase 10: guard against setting membership during fleet sync mode
        if (req.GroupId is not null && _fleetSyncMode.Current.Enabled)
        {
            throw new ConflictException(
                "FleetSyncMode is active; group memberships are disabled",
                new { scheduledOffAt = _fleetSyncMode.Current.ScheduledOffAt });
        }

        // Resolve agentId
        string? agentId = req.AgentId;
        if (string.IsNullOrWhiteSpace(agentId) && req.LogicalNodeId.HasValue)
            agentId = _resolver.ResolveAgentId(req.LogicalNodeId.Value);

        if (string.IsNullOrWhiteSpace(agentId))
            throw new NotFoundException("Unknown agent or logical node");

        using var _ = await _fleet.LockAgentAsync(agentId, ct);

        var previousGroupId = _fleet.GetCurrentGroup(agentId);

        // Conflict check: already in a DIFFERENT group
        if (req.GroupId is not null
            && previousGroupId is not null
            && !previousGroupId.Equals(req.GroupId, StringComparison.OrdinalIgnoreCase))
        {
            throw new ConflictException(
                $"Agent {agentId} is already in group {previousGroupId}. " +
                "Clear membership first (set groupId to null) before assigning to a new group.");
        }

        _fleet.SetCurrentGroup(agentId, req.GroupId);
        _log.LogInformation("Agent {AgentId} membership set to group {GroupId}", agentId, req.GroupId ?? "(none)");

        // Auto-deploy Group-scoped bundles for newly joined group
        var triggeredIntentIds = new List<string>();
        if (req.GroupId is not null)
        {
            var allBundles = _registry.ListAll();
            foreach (var bundle in allBundles)
            {
                if (!IsGroupScopedFor(bundle, req.GroupId))
                    continue;

                var bundleVersions = await _versions.GetVersionsAsync(bundle.BundleId, ct);
                if (bundleVersions.Count == 0) continue;

                var latestVersion = bundleVersions.MaxBy(v => v.PublishedAt)?.Version;
                if (latestVersion is null) continue;

                var intent = new Intent
                {
                    IntentId     = Guid.NewGuid().ToString(),
                    AgentId      = agentId,
                    BundleId     = bundle.BundleId,
                    Version      = latestVersion,
                    State        = "Pending",
                    CreatedAt    = DateTimeOffset.UtcNow,
                    UpdatedAt    = DateTimeOffset.UtcNow,
                    TargetType   = "Group",
                    SourceGroupId = req.GroupId,
                };
                intent.History.Add(new Models.HistoryEntry { At = intent.CreatedAt, State = "Pending", Detail = "Auto-triggered by group membership" });
                await _intents.CreateAsync(intent, ct);
                triggeredIntentIds.Add(intent.IntentId);
                _log.LogInformation("Auto-triggered intent {IntentId} for bundle {BundleId} on agent {AgentId} (group {GroupId})",
                    intent.IntentId, bundle.BundleId, agentId, req.GroupId);

                // Dispatch immediately (mirrors the Deploy endpoint behaviour)
                await _dispatcher.DispatchStageAsync(intent, ct);
            }
        }

        _snapshot.MarkDirty();

        return new SetMembershipResponse(agentId, previousGroupId, req.GroupId, triggeredIntentIds);
    }

    private static bool IsGroupScopedFor(BundleDefinition bundle, string groupId)
    {
        if (bundle.ScopeSpec is not null)
        {
            return bundle.ScopeSpec.Type.Equals("Group", StringComparison.OrdinalIgnoreCase)
                && (bundle.ScopeSpec.GroupId is null
                    || bundle.ScopeSpec.GroupId.Equals(groupId, StringComparison.OrdinalIgnoreCase));
        }
        return bundle.DefaultScope.Equals("Group", StringComparison.OrdinalIgnoreCase);
    }
}
