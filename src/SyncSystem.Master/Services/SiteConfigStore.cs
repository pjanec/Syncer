using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncSystem.Master.Services;

// ── Interfaces ─────────────────────────────────────────────────────────────────────────────────

public interface ISiteConfigStore
{
    SiteConfig Current { get; }
    event EventHandler<ConfigChangedEventArgs>? Changed;
    Task<ReloadResult> ReloadAsync(CancellationToken ct = default);
    AgentSlice ComputeSlice(string agentId);
}

// ── Events ─────────────────────────────────────────────────────────────────────────────────────

public sealed class ConfigChangedEventArgs : EventArgs
{
    public SiteConfigDiff Diff { get; }
    public ConfigChangedEventArgs(SiteConfigDiff diff) => Diff = diff;
}

// ── Result ─────────────────────────────────────────────────────────────────────────────────────

public sealed record ReloadResult(
    bool Success,
    string? ErrorMessage = null,
    IReadOnlyList<string>? Errors = null,
    DateTimeOffset ConfigVersion = default,
    SiteConfigDiff? Diff = null)
{
    public static ReloadResult Failure(string message) => new(false, ErrorMessage: message);
    public static ReloadResult Failure(IReadOnlyList<string> errors) => new(false, Errors: errors);
    public static ReloadResult NoFile() => new(true, ErrorMessage: "no-config-file");
}

// ── Diff ───────────────────────────────────────────────────────────────────────────────────────

public sealed class SiteConfigDiff
{
    public IReadOnlyList<string> AgentsWithChangedSlices { get; init; } = Array.Empty<string>();
    public string Summary { get; init; } = "";

    public static SiteConfigDiff Compute(SiteConfig? oldConfig, SiteConfig newConfig)
    {
        if (oldConfig is null)
        {
            var allAgents = newConfig.Topology.Agents.Select(a => a.AgentId).ToList();
            return new SiteConfigDiff
            {
                AgentsWithChangedSlices = allAgents,
                Summary = $"Initial load: {allAgents.Count} agents",
            };
        }

        var changed = new List<string>();
        var oldAgentIds = oldConfig.Topology.Agents.Select(a => a.AgentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var newAgentIds = newConfig.Topology.Agents.Select(a => a.AgentId).ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Agents added or removed
        changed.AddRange(newAgentIds.Except(oldAgentIds, StringComparer.OrdinalIgnoreCase));
        changed.AddRange(oldAgentIds.Except(newAgentIds, StringComparer.OrdinalIgnoreCase));

        // Agents with changed slice data (compare JSON-serialised slices)
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        foreach (var agentId in newAgentIds.Intersect(oldAgentIds, StringComparer.OrdinalIgnoreCase))
        {
            var oldSlice = ComputeSliceFrom(oldConfig, agentId);
            var newSlice = ComputeSliceFrom(newConfig, agentId);
            var oldJson = JsonSerializer.Serialize(oldSlice with { ConfigVersion = "" }, opts);
            var newJson = JsonSerializer.Serialize(newSlice with { ConfigVersion = "" }, opts);
            if (oldJson != newJson)
                changed.Add(agentId);
        }

        return new SiteConfigDiff
        {
            AgentsWithChangedSlices = changed.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Summary = $"{changed.Count} agents with changed slices",
        };
    }

    private static AgentSlice ComputeSliceFrom(SiteConfig cfg, string agentId)
    {
        var agent = cfg.Topology.Agents.FirstOrDefault(a => a.AgentId == agentId);
        if (agent is null) return AgentSlice.Empty(agentId);
        return new AgentSlice
        {
            AgentId        = agent.AgentId,
            SegmentId      = agent.SegmentId,
            IsRelay        = agent.IsRelay,
            IsMaster       = agent.IsMaster,
            Capabilities   = agent.Capabilities,
            LogicalNodeIds = agent.LogicalNodeIds,
            DataSource     = new DataSource("Master", cfg.Topology.Master.DataPlaneUrl),
            CategoryDefaults = cfg.CategoryDefaults,
            EnsuredBundles = cfg.Bundles.Ensured.Select(e => new EnsuredBundleHint(e.BundleId, e.DataCategory)).ToList(),
            AppSettings    = cfg.AppSettings,
        };
    }
}

// ── Store ──────────────────────────────────────────────────────────────────────────────────────

public sealed class SiteConfigStore : ISiteConfigStore
{
    private SiteConfig _current = SiteConfig.Empty;
    private readonly object _swapLock = new();
    private readonly string _configPath;
    private readonly IBundleRegistry _registry;
    private readonly IOperatorMessageQueue _messages;
    private readonly IFleetState _fleet;
    private IFleetSyncModeService? _fleetSyncMode; // late-bound to avoid circular DI
    private readonly ILogger<SiteConfigStore> _log;

    public SiteConfig Current => Volatile.Read(ref _current);
    public event EventHandler<ConfigChangedEventArgs>? Changed;

    public SiteConfigStore(
        IConfiguration config,
        IBundleRegistry registry,
        IOperatorMessageQueue messages,
        IFleetState fleet,
        ILogger<SiteConfigStore> log)
    {
        _configPath = config["SiteConfig:Path"] ?? "";
        _registry = registry;
        _messages = messages;
        _fleet    = fleet;
        _log = log;
    }

    // Called by Program.cs after DI is fully built to provide IFleetSyncModeService
    internal void SetFleetSyncModeService(IFleetSyncModeService fleetSyncMode) => _fleetSyncMode = fleetSyncMode;

    public async Task<ReloadResult> ReloadAsync(CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_configPath) || !File.Exists(_configPath))
        {
            _log.LogInformation("No site-config file at '{Path}'; running with empty topology", _configPath);
            return ReloadResult.NoFile();
        }

        byte[] bytes;
        try
        {
            bytes = await File.ReadAllBytesAsync(_configPath, ct);
        }
        catch (Exception ex)
        {
            return ReloadResult.Failure($"File read error: {ex.Message}");
        }

        SiteConfig newConfig;
        try
        {
            newConfig = SiteConfigSerializer.Deserialize(bytes);
        }
        catch (JsonException ex)
        {
            return ReloadResult.Failure($"JSON parse error: {ex.Message}");
        }
        catch (Exception ex)
        {
            return ReloadResult.Failure($"Deserialize error: {ex.Message}");
        }

        var validation = SiteConfigValidator.Validate(newConfig);
        if (!validation.IsValid)
            return ReloadResult.Failure(validation.Errors);

        // Apply ensured bundles BEFORE swap
        foreach (var entry in newConfig.Bundles.Ensured)
        {
            await ApplyEnsuredAsync(entry, ct);
        }

        SiteConfig old;
        DateTimeOffset version = DateTimeOffset.UtcNow;
        lock (_swapLock)
        {
            old = _current;
            _current = newConfig with { ConfigVersion = version, LoadedFrom = _configPath };
        }

        var diff = SiteConfigDiff.Compute(old == SiteConfig.Empty ? null : old, _current);
        Changed?.Invoke(this, new ConfigChangedEventArgs(diff));

        _log.LogInformation("Site config reloaded. {Summary}", diff.Summary);
        return new ReloadResult(true, ConfigVersion: version, Diff: diff);
    }

    public AgentSlice ComputeSlice(string agentId)
    {
        var cfg   = Current;
        var agent = cfg.Topology.Agents.FirstOrDefault(a => a.AgentId == agentId);
        if (agent is null)
            return AgentSlice.Empty(agentId, cfg.ConfigVersion.ToString("O"));

        var dataSource = ComputeDataSource(cfg, agent, _fleet);

        var fsmState = _fleetSyncMode?.Current;
        return new AgentSlice
        {
            AgentId        = agent.AgentId,
            SegmentId      = agent.SegmentId,
            IsRelay        = agent.IsRelay,
            IsMaster       = agent.IsMaster,
            DataPlaneUrl   = agent.IsRelay ? agent.DataPlaneUrl : null,
            Capabilities   = agent.Capabilities,
            LogicalNodeIds = agent.LogicalNodeIds,
            DataSource     = dataSource,
            CategoryDefaults = cfg.CategoryDefaults,
            EnsuredBundles = cfg.Bundles.Ensured
                .Select(e => new EnsuredBundleHint(e.BundleId, e.DataCategory))
                .ToList(),
            AppSettings    = cfg.AppSettings,
            ConfigVersion  = cfg.ConfigVersion.ToString("O"),
            FleetSyncMode  = fsmState?.Enabled ?? false,
            FleetSyncOffAt = fsmState?.ScheduledOffAt,
        };
    }

    private static DataSource ComputeDataSource(SiteConfig cfg, SiteConfigAgent agent, IFleetState? fleet)
    {
        var master = cfg.Topology.Master;

        // Case 1: agent is master — always pulls from master URL
        if (agent.IsMaster)
            return new DataSource("Master", master.DataPlaneUrl);

        // Case 2: agent is relay — relays always pull from master
        if (agent.IsRelay)
            return new DataSource("Master", master.DataPlaneUrl);

        // Find the agent's segment and its relay
        var segment = cfg.Topology.Segments.FirstOrDefault(
            s => s.SegmentId.Equals(agent.SegmentId, StringComparison.OrdinalIgnoreCase));

        if (segment?.RelayAgentId is not { Length: > 0 } relayId)
            return new DataSource("Master", master.DataPlaneUrl);

        // Case 3: segment's relay IS the master agent
        if (relayId.Equals(master.AgentId, StringComparison.OrdinalIgnoreCase))
            return new DataSource("Master", master.DataPlaneUrl);

        // Find the relay agent definition
        var relayAgent = cfg.Topology.Agents.FirstOrDefault(
            a => a.AgentId.Equals(relayId, StringComparison.OrdinalIgnoreCase));

        if (relayAgent is null || string.IsNullOrEmpty(relayAgent.DataPlaneUrl))
            return new DataSource("Master", master.DataPlaneUrl);

        // Case 4: relay is Online → route through relay
        if (fleet?.GetPresence(relayId) == "Online")
            return new DataSource("Relay", relayAgent.DataPlaneUrl, relayId);

        // Case 5: relay unreachable/offline → fall back to master
        return new DataSource("Master", master.DataPlaneUrl);
    }

    private async Task ApplyEnsuredAsync(BundleEnsuredEntry entry, CancellationToken ct)
    {
        bool exists;
        BundleDefinition? existing = null;
        try
        {
            existing = await _registry.GetAsync(entry.BundleId, ct);
            exists = true;
        }
        catch (NotFoundException)
        {
            exists = false;
        }

        if (!exists)
        {
            var def = new BundleDefinition
            {
                BundleId       = entry.BundleId,
                DataCategory   = entry.DataCategory,
                DefaultScope   = entry.DefaultScope.Type,
                ActivationMode = entry.ActivationMode,
                RetentionCount = entry.RetentionCount,
                ChunkSizeBytes = ParseChunkSize(entry.ChunkSize),
                ScopeSpec      = entry.DefaultScope,
            };
            await _registry.RegisterAsync(def, ct);
            await _messages.EnqueueAsync(OperatorMessage.Info(
                "Bundle auto-registered from site config",
                $"Bundle {entry.BundleId} auto-registered from ensured list."), ct);
        }
        else if (existing is not null && !BundleDefinitionComparer.ShapeEqual(existing, entry))
        {
            await _messages.EnqueueAsync(OperatorMessage.Warning(
                "Ensured bundle shape mismatch",
                $"Bundle {entry.BundleId} is in ensured list with a different shape than the registry. " +
                $"Resolve via PUT /api/bundles/{entry.BundleId} or align the config."), ct);
        }
    }

    private static int ParseChunkSize(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 67108864;
        raw = raw.Trim();
        if (raw.EndsWith("MB", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(raw[..^2], out var mb)) return mb * 1024 * 1024;
        if (raw.EndsWith("KB", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(raw[..^2], out var kb)) return kb * 1024;
        if (int.TryParse(raw, out var bytes)) return bytes;
        return 67108864;
    }
}

// ── Serializer ─────────────────────────────────────────────────────────────────────────────────

public static class SiteConfigSerializer
{
    private static readonly JsonSerializerOptions _opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static SiteConfig Deserialize(byte[] bytes)
    {
        var config = JsonSerializer.Deserialize<SiteConfig>(bytes, _opts);
        if (config is null) throw new JsonException("Deserialization returned null");
        return config;
    }

    public static byte[] Serialize(SiteConfig config)
        => JsonSerializer.SerializeToUtf8Bytes(config, _opts);
}

// ── Validator ──────────────────────────────────────────────────────────────────────────────────

public sealed record ValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static ValidationResult Ok() => new(true, Array.Empty<string>());
    public static ValidationResult Fail(IReadOnlyList<string> errors) => new(false, errors);
}

public static class SiteConfigValidator
{
    public static ValidationResult Validate(SiteConfig config)
    {
        var errors = new List<string>();

        if (config.SchemaVersion != 1)
            errors.Add($"Unsupported schemaVersion: {config.SchemaVersion}");

        var agentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in config.Topology.Agents)
        {
            if (string.IsNullOrWhiteSpace(agent.AgentId))
                errors.Add("Agent with empty agentId found");
            else if (!agentIds.Add(agent.AgentId))
                errors.Add($"Duplicate agentId: {agent.AgentId}");

            if (!string.IsNullOrWhiteSpace(agent.SegmentId))
            {
                var segmentExists = config.Topology.Segments.Any(s => s.SegmentId == agent.SegmentId);
                if (!segmentExists)
                    errors.Add($"Agent {agent.AgentId} references unknown segmentId: {agent.SegmentId}");
            }
        }

        var segmentIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var segment in config.Topology.Segments)
        {
            if (string.IsNullOrWhiteSpace(segment.SegmentId))
                errors.Add("Segment with empty segmentId found");
            else if (!segmentIds.Add(segment.SegmentId))
                errors.Add($"Duplicate segmentId: {segment.SegmentId}");
        }

        var bundleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in config.Bundles.Ensured)
        {
            if (string.IsNullOrWhiteSpace(entry.BundleId))
                errors.Add("Ensured bundle with empty bundleId found");
            else if (!bundleIds.Add(entry.BundleId))
                errors.Add($"Duplicate ensured bundleId: {entry.BundleId}");

            if (string.IsNullOrWhiteSpace(entry.DataCategory))
                errors.Add($"Ensured bundle {entry.BundleId} has empty dataCategory");

            if (entry.DefaultScope is not null)
            {
                var validTypes = new[] { "Fleet", "Group", "Capability", "Agent" };
                if (!validTypes.Contains(entry.DefaultScope.Type, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"Bundle {entry.BundleId} has invalid scope type: {entry.DefaultScope.Type}");
            }
        }

        var logicalNodeIds = new HashSet<int>();
        foreach (var agent in config.Topology.Agents)
        {
            foreach (var nodeId in agent.LogicalNodeIds)
            {
                if (!logicalNodeIds.Add(nodeId))
                    errors.Add($"Duplicate logicalNodeId {nodeId} found in agent topology");
            }
        }

        // Phase 5: relay validation
        var relayIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var agent in config.Topology.Agents)
        {
            if (!agent.IsRelay) continue;

            if (agent.IsMaster)
                errors.Add($"Agent {agent.AgentId} cannot be both isRelay and isMaster");

            if (string.IsNullOrWhiteSpace(agent.DataPlaneUrl))
                errors.Add($"Relay agent {agent.AgentId} must have a non-empty dataPlaneUrl");
            else if (!Uri.TryCreate(agent.DataPlaneUrl, UriKind.Absolute, out _))
                errors.Add($"Relay agent {agent.AgentId} dataPlaneUrl is not a valid absolute URL: {agent.DataPlaneUrl}");

            relayIds.Add(agent.AgentId);
        }

        foreach (var segment in config.Topology.Segments)
        {
            if (string.IsNullOrWhiteSpace(segment.RelayAgentId)) continue;

            var relayAgent = config.Topology.Agents.FirstOrDefault(
                a => a.AgentId.Equals(segment.RelayAgentId, StringComparison.OrdinalIgnoreCase));

            if (relayAgent is null)
                errors.Add($"Segment {segment.SegmentId} relayAgentId '{segment.RelayAgentId}' does not reference a known agent");
            else if (!relayAgent.IsRelay && !relayAgent.IsMaster)
                errors.Add($"Segment {segment.SegmentId} relayAgentId '{segment.RelayAgentId}' must reference an agent with isRelay=true or isMaster=true");
        }

        return errors.Count == 0 ? ValidationResult.Ok() : ValidationResult.Fail(errors);
    }
}

// ── Comparer ───────────────────────────────────────────────────────────────────────────────────

public static class BundleDefinitionComparer
{
    public static bool ShapeEqual(BundleDefinition existing, BundleEnsuredEntry entry)
    {
        return existing.BundleId.Equals(entry.BundleId, StringComparison.OrdinalIgnoreCase)
            && existing.DataCategory.Equals(entry.DataCategory, StringComparison.OrdinalIgnoreCase)
            && existing.ActivationMode.Equals(entry.ActivationMode, StringComparison.OrdinalIgnoreCase)
            && existing.RetentionCount == entry.RetentionCount;
    }
}
