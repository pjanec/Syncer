namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Helper for navigating the NAS recordings file system layout.
/// Root = {NasRoot}/Recordings/
/// </summary>
public sealed class RecordingsLayout
{
    private readonly string _recordingsRoot;

    public RecordingsLayout(string nasRoot)
    {
        _recordingsRoot = Path.Combine(nasRoot, "Recordings");
    }

    public string Root => _recordingsRoot;

    /// <summary>Path to the session JSON metadata file.</summary>
    public string SessionJsonPath(string sessionId)
        => Path.Combine(_recordingsRoot, sessionId, "_session.json");

    /// <summary>Path to the assembled zip for a logical node.</summary>
    public string ZipPath(string sessionId, int logicalNodeId)
        => Path.Combine(_recordingsRoot, sessionId, $"{logicalNodeId}.zip");

    /// <summary>Chunk staging directory for a specific node.</summary>
    public string ChunkStagingDir(string sessionId, int logicalNodeId)
        => Path.Combine(_recordingsRoot, "_staging", sessionId, logicalNodeId.ToString(), "chunks");

    /// <summary>Trash root for deleted sessions.</summary>
    public string TrashRoot => Path.Combine(_recordingsRoot, "_trash");

    /// <summary>True if the final zip exists on NAS.</summary>
    public bool ZipExists(string sessionId, int logicalNodeId)
        => File.Exists(ZipPath(sessionId, logicalNodeId));

    /// <summary>True if the session JSON exists on NAS.</summary>
    public bool SessionExists(string sessionId)
        => File.Exists(SessionJsonPath(sessionId));

    /// <summary>Count files in a chunk staging directory.</summary>
    public int ChunkCount(string sessionId, int logicalNodeId)
    {
        var dir = ChunkStagingDir(sessionId, logicalNodeId);
        if (!Directory.Exists(dir)) return 0;
        return Directory.GetFiles(dir).Length;
    }
}
