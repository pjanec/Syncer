namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// DTOs for fleet sync mode test framework support.
/// </summary>

public sealed record FleetSyncStateDto(
    bool Enabled,
    DateTimeOffset? EnabledAt,
    DateTimeOffset? ScheduledOffAt,
    string Source);

public sealed record FleetSyncSetResult(
    int StatusCode,
    string? ErrorCode,
    IReadOnlyList<string>? ActiveGroups,
    IReadOnlyList<string>? Agents);

public sealed record FleetSyncPreviewItemDto(
    string AgentId,
    string BundleId,
    string LatestVersion,
    string? CurrentVersion);

public sealed record FleetSyncTestStateDto(
    bool Enabled,
    DateTimeOffset? EnabledAt,
    DateTimeOffset? ScheduledOffAt,
    string Source);
