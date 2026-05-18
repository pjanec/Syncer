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

    public static string GlobalTestRoot() =>
        Environment.GetEnvironmentVariable("SYNC_TEST_ROOT")
            ?? Path.Combine(Path.GetTempPath(), "SyncSystem.Tests");

    public static TestFsLayout Create(string globalTestRoot)
    {
        var runId = Guid.NewGuid().ToString("N")[..8];
        return new TestFsLayout(globalTestRoot, runId);
    }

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
