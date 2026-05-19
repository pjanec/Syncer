using System.IO.Compression;
using System.Text.Json;
using SyncSystem.Contracts;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Pre-baked session setups for Phase 8 tests. 
/// Similar to PreparedBundles but for recording sessions.
/// </summary>
public sealed class PreparedSession
{
    public string SessionId { get; init; } = "";
    public int LogicalNodeId { get; init; }
    public string AgentDataDirectory { get; init; } = "";
    public List<DeclaredFileMeta> Files { get; init; } = new();
    public string? DeclareIntentId { get; init; }

    /// <summary>Expected zip size (sum of all file sizes + zip overhead allowance).</summary>
    public long ExpectedZipApproxBytes => Files.Sum(f => f.Size) + 1024;
}

/// <summary>Represents a single logical-node entry when seeding sessions directly on NAS.</summary>
public sealed record PreparedSessionNode(int LogicalNodeId, string RelativePath, byte[] Content);

public static class PreparedSessions
{
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Prepare a standard single-node recording: generate files in agent's data root
    /// and declare the recording upload via FakeApp.
    /// </summary>
    public static async Task<PreparedSession> PrepareUploadAsync(
        FakeAppHandle fakeApp,
        string sessionId,
        int logicalNodeId,
        TestMasterClient masterClient,
        int seed = 42,
        CancellationToken ct = default)
    {
        var files = await fakeApp.DeclareRecordingAsync(sessionId, logicalNodeId, seed, ct);
        var response = await masterClient.DeclareRecordingAsync(sessionId, logicalNodeId, files, ct);

        return new PreparedSession
        {
            SessionId = sessionId,
            LogicalNodeId = logicalNodeId,
            AgentDataDirectory = fakeApp.RecordingDirectory(sessionId, logicalNodeId),
            Files = files,
            DeclareIntentId = response.IntentId,
        };
    }

    /// <summary>
    /// Seed a recording session directly on NAS (bypass API). Writes zip files and a
    /// <c>_session.json</c> into the recordings directory so agents can replay it.
    /// </summary>
    public static async Task<string> SeedSessionOnNasAsync(
        TestCluster cluster,
        IReadOnlyList<PreparedSessionNode> nodes,
        CancellationToken ct = default)
    {
        var sessionId = Guid.NewGuid().ToString("N")[..12];
        var layout    = cluster.Fs.Recordings;
        var sessionDir = Path.Combine(layout.Root, sessionId);
        Directory.CreateDirectory(sessionDir);

        foreach (var node in nodes)
        {
            var zipPath = Path.Combine(sessionDir, $"{node.LogicalNodeId}.zip");
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            {
                var entry = zip.CreateEntry(node.RelativePath);
                await using var es = entry.Open();
                await es.WriteAsync(node.Content, ct);
            }
            await File.WriteAllBytesAsync(zipPath, ms.ToArray(), ct);
        }

        var participatingNodes = nodes.Select(n => n.LogicalNodeId).OrderBy(x => x).ToList();
        var sessionJson = new
        {
            sessionId,
            status        = "Complete",
            finalizedAt   = DateTimeOffset.UtcNow,
            participatingNodes,
            missingNodes  = Array.Empty<int>(),
        };

        var jsonPath = layout.SessionJsonPath(sessionId);
        var tmp = jsonPath + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(sessionJson, _json), ct);
        File.Move(tmp, jsonPath, overwrite: true);

        return sessionId;
    }
}
