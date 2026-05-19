using System.Text;
using System.Text.Json;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Generates a minimal site-config.json from a <see cref="TestClusterTopology"/> for use in Phase 3 tests.
/// </summary>
public static class SiteConfigBuilder
{
    public static string Render(TestClusterTopology topo, string? masterUrl = null,
                                IReadOnlyDictionary<string, int>? relayPorts = null)
    {
        var masterDataPlaneUrl = masterUrl ?? "";

        // Build relay agent entries (Phase 5)
        var relayEntries = topo.RelayDefs.Select(rd =>
        {
            var dataPlaneUrl = relayPorts is not null && relayPorts.TryGetValue(rd.AgentId, out var port)
                ? $"http://127.0.0.1:{port}" : "";
            return new
            {
                agentId      = rd.AgentId,
                hostname     = rd.AgentId.ToLowerInvariant(),
                segmentId    = rd.SegmentId,
                logicalNodeIds = Array.Empty<int>(),
                capabilities = Array.Empty<string>(),
                isMaster     = false,
                isRelay      = true,
                dataPlaneUrl,
            };
        }).Cast<object>().ToList();

        // Build work-agent entries
        var workEntries = topo.AgentIds.Select(id =>
        {
            var logicalNodes = topo.LogicalNodeAssignments.TryGetValue(id, out var lns) ? lns : Array.Empty<int>();
            var caps = topo.Capabilities.TryGetValue(id, out var c) ? c : Array.Empty<string>();
            var segId = topo.Segments.FirstOrDefault(s => s.AgentIds.Contains(id))?.SegmentId ?? "";

            return (object)new
            {
                agentId        = id,
                hostname       = id.ToLowerInvariant(),
                segmentId      = segId,
                logicalNodeIds = logicalNodes,
                capabilities   = caps,
                isMaster       = false,
                isRelay        = false,
                dataPlaneUrl   = "",
            };
        }).ToList();

        var agentEntries = relayEntries.Concat(workEntries).ToList();

        // Segment entries include relayAgentId when set
        var segmentEntries = topo.Segments.Select(s => s.RelayAgentId is not null
            ? (object)new { segmentId = s.SegmentId, relayAgentId = s.RelayAgentId }
            : new { segmentId = s.SegmentId, relayAgentId = (string?)null }
        ).ToList();

        var doc = new
        {
            schemaVersion = 1,
            topology = new
            {
                master   = new { agentId = "__master__", dataPlaneUrl = masterDataPlaneUrl },
                nas      = new { uncPath = "", localPath = "" },
                segments = segmentEntries,
                agents   = agentEntries,
            },
            bundles = new
            {
                ensured = Array.Empty<object>(),
            },
            operational = new
            {
                agentRetention = new { keepVersionCount = 3 },
                fleetSync = string.IsNullOrEmpty(topo.FleetSyncWindow) ? null : new
                {
                    window = topo.FleetSyncWindow,
                    pollIntervalSeconds = topo.FleetSyncPollIntervalSeconds,
                    maxConcurrentPerSegment = topo.MaxConcurrentPerSegment,
                    warmRelaysBeforeDispatch = topo.WarmRelaysBeforeDispatch,
                    stopAtWindowEnd = false,
                },
                gc = new
                {
                    enabled = topo.GcEnabled,
                    pollIntervalSeconds = topo.GcPollIntervalSeconds,
                    trashRetentionHours = topo.TrashRetentionHours,
                    stagingOrphanHours = topo.StagingOrphanHours,
                    deferOnFleetSync = topo.GcDeferOnFleetSync,
                    schedule = new { scheduledTime = topo.GcScheduledTime, scope = topo.GcScheduleScope },
                    retention = new
                    {
                        nasKeepLastN = topo.NasKeepLastN,
                        nasExtraForRequiredForSession = topo.NasExtraForRequiredForSession,
                        nodeLocalKeepLastN = topo.NodeLocalKeepLastN,
                        masterCacheMaxGB = topo.MasterCacheMaxGB,
                        masterCacheWatermarkPercent = topo.MasterCacheWatermarkPercent,
                        masterCacheMinAgeMinutes = topo.MasterCacheMinAgeMinutes,
                    },
                },
            },
        };

        return JsonSerializer.Serialize(doc, new JsonSerializerOptions { WriteIndented = true });
    }

    public static async Task WriteToFileAsync(TestClusterTopology topo, string path,
                                              string? nasRoot = null, string? masterUrl = null,
                                              IReadOnlyDictionary<string, int>? relayPorts = null)
    {
        var json = Render(topo, masterUrl, relayPorts);

        // Patch the NAS localPath if provided
        if (!string.IsNullOrEmpty(nasRoot))
        {
            var nasEscaped = nasRoot.Replace("\\", "\\\\");
            json = json.Replace("\"localPath\": \"\"", $"\"localPath\": \"{nasEscaped}\"");
        }

        await File.WriteAllTextAsync(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }
}
