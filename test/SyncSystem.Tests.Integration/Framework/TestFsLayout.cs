namespace SyncSystem.Tests.Integration.Framework;

public sealed class TestFsLayout
{
    public string TestRoot     { get; }
    public string RunId        { get; }
    public string RunRoot      { get; }
    public string NasRoot      { get; }
    public string SourceRoot   { get; }
    public string MachinesRoot { get; }
    public string LogsRoot     { get; }
    public string ArtifactsRoot { get; }

    private TestFsLayout(string testRoot, string runId)
    {
        TestRoot      = testRoot;
        RunId         = runId;
        RunRoot       = Path.Combine(testRoot, runId);
        NasRoot       = Path.Combine(RunRoot, "nas");
        SourceRoot    = Path.Combine(RunRoot, "publish-source");
        MachinesRoot  = Path.Combine(RunRoot, "machines");
        LogsRoot      = Path.Combine(RunRoot, "logs");
        ArtifactsRoot = Path.Combine(testRoot, "_artifacts");
    }

    public string AgentDataRoot(string agentId)    => Path.Combine(MachinesRoot, agentId, "data");
    public string AgentLogsRoot(string agentId)    => Path.Combine(MachinesRoot, agentId, "logs");
    public string AgentAppDataRoot(string agentId) => Path.Combine(MachinesRoot, agentId, "app-data");
    /// <summary>Root of the relay agent's cache directory (Phase 5+).</summary>
    public string RelayAgentRoot(string agentId)   => Path.Combine(MachinesRoot, agentId, "relay-cache");
    /// <summary>Logs root for a FakeApp process (Phase 6+).</summary>
    public string FakeAppLogsRoot(int logicalNodeId) => Path.Combine(LogsRoot, $"fakeapp-{logicalNodeId}");

    // ── Phase 4 agent path helpers ─────────────────────────────────────────────

    /// <summary>Path of the extracted directory for an agent's installed version.</summary>
    public string AgentExtractedDir(string agentId, string bundleId, string version)
        => Path.Combine(AgentDataRoot(agentId), "versions", bundleId, version, "extracted");

    /// <summary>Path of the active junction for a bundle on an agent.</summary>
    public string AgentActiveJunction(string agentId, string bundleId)
        => Path.Combine(AgentDataRoot(agentId), "active", bundleId);

    /// <summary>Path to the manifest.json for a bundle version on the NAS.</summary>
    public string NasManifestPath(string bundleId, string version)
        => Path.Combine(NasRoot, "bundles", bundleId, "versions", version, "manifest.json");

    /// <summary>Path to a named raw file for a bundle version on the NAS.</summary>
    public static string NasRawFilePath(string nasRoot, string bundleId, string version, string fileName)
        => Path.Combine(nasRoot, "bundles", bundleId, "versions", version, fileName);

    // ── Phase 11 GC path helpers ───────────────────────────────────────────────

    /// <summary>Directory containing all on-NAS versions for a bundle.</summary>
    public string NasVersionsDir(string bundleId)
        => Path.Combine(NasRoot, "bundles", bundleId, "versions");

    /// <summary>A specific on-NAS version directory for a bundle.</summary>
    public string NasVersionDir(string bundleId, string version)
        => Path.Combine(NasVersionsDir(bundleId), version);

    /// <summary>NAS trash directory where evicted versions are moved.</summary>
    public string NasTrashDir()
        => Path.Combine(NasRoot, "bundles", "_trash");

    /// <summary>Agent-local versions directory for a bundle.</summary>
    public string AgentVersionsDir(string agentId, string bundleId)
        => Path.Combine(AgentDataRoot(agentId), "versions", bundleId);

    public static string GlobalTestRoot() =>
        Environment.GetEnvironmentVariable("SYNC_TEST_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "SyncSystem.Tests");

    public static TestFsLayout Create(string globalTestRoot)
    {
        var runId = Guid.NewGuid().ToString("N")[..8];
        return new TestFsLayout(globalTestRoot, runId);
    }

    /// <summary>Phase 8 recording layout rooted at NasRoot/Recordings.</summary>
    public RecordingsLayout Recordings => new(NasRoot);

    public void CreateAll()
    {
        Directory.CreateDirectory(NasRoot);
        Directory.CreateDirectory(SourceRoot);
        Directory.CreateDirectory(MachinesRoot);
        Directory.CreateDirectory(LogsRoot);
        Directory.CreateDirectory(ArtifactsRoot);
    }

    public async Task DeleteAsync()
    {
        try
        {
            if (Directory.Exists(RunRoot))
                await Task.Run(() => Directory.Delete(RunRoot, recursive: true));
        }
        catch { /* best-effort */ }
    }
}
