namespace SyncSystem.Master.Services;

public sealed record GroupReadinessResult(
    string GroupId,
    bool ReadyToStart,
    int MemberCount,
    int ReadyCount,
    IReadOnlyList<MissingBundleInfo> MissingBundles);

public sealed record MissingBundleInfo(string BundleId, string RequiredVersion, string AgentId, string CurrentState);

public interface ISessionReadinessService
{
    Task<GroupReadinessResult> ComputeReadinessAsync(string groupId, CancellationToken ct);
}

public sealed class SessionReadinessService : ISessionReadinessService
{
    private readonly IFleetState _fleet;
    private readonly IBundleRegistry _bundles;
    private readonly IPublishedVersionStore _versions;

    public SessionReadinessService(IFleetState fleet, IBundleRegistry bundles, IPublishedVersionStore versions)
    {
        _fleet = fleet;
        _bundles = bundles;
        _versions = versions;
    }

    public async Task<GroupReadinessResult> ComputeReadinessAsync(string groupId, CancellationToken ct)
    {
        var members = _fleet.GetAgentsInGroup(groupId);

        if (members.Count == 0)
            return new GroupReadinessResult(groupId, ReadyToStart: true, MemberCount: 0, ReadyCount: 0, MissingBundles: []);

        // Find all bundles that are scoped to this group and required for session
        var allBundles = _bundles.ListAll();
        var requiredBundles = allBundles.Where(b =>
            b.ScopeSpec is { Type: "Group", RequiredForSession: true } &&
            b.ScopeSpec.GroupId?.Equals(groupId, StringComparison.OrdinalIgnoreCase) == true)
            .ToList();

        if (requiredBundles.Count == 0)
            return new GroupReadinessResult(groupId, ReadyToStart: true, MemberCount: members.Count, ReadyCount: members.Count, MissingBundles: []);

        var missing = new List<MissingBundleInfo>();

        foreach (var bundle in requiredBundles)
        {
            var publishedVersions = await _versions.GetVersionsAsync(bundle.BundleId, ct);
            if (publishedVersions.Count == 0) continue;

            // Latest = last published (sorted ascending by PublishedAt)
            var latestVersion = publishedVersions
                .OrderBy(v => v.PublishedAt)
                .Last()
                .Version;

            foreach (var agentId in members)
            {
                var agentSummary = _fleet.GetAgent(agentId);
                if (agentSummary is null)
                {
                    missing.Add(new MissingBundleInfo(bundle.BundleId, latestVersion, agentId, "Offline"));
                    continue;
                }

                if (!agentSummary.Bundles.TryGetValue(bundle.BundleId, out var bundleState) ||
                    bundleState.State != "Active" ||
                    !string.Equals(bundleState.Version, latestVersion, StringComparison.OrdinalIgnoreCase))
                {
                    var currentState = bundleState?.State ?? "NotInstalled";
                    missing.Add(new MissingBundleInfo(bundle.BundleId, latestVersion, agentId, currentState));
                }
            }
        }

        var readyAgentIds = members.Where(agentId =>
            !missing.Any(m => m.AgentId == agentId)).ToList();

        return new GroupReadinessResult(
            GroupId: groupId,
            ReadyToStart: missing.Count == 0,
            MemberCount: members.Count,
            ReadyCount: readyAgentIds.Count,
            MissingBundles: missing);
    }
}
