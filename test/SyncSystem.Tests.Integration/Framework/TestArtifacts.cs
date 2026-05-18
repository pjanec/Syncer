namespace SyncSystem.Tests.Integration.Framework;

public static class TestArtifacts
{
    public static string ArtifactsRoot =>
        Path.Combine(TestFsLayout.GlobalTestRoot(), "_artifacts");

    public static void ClearAllOlderThan(TimeSpan age)
    {
        var dir = ArtifactsRoot;
        if (!Directory.Exists(dir)) return;

        var cutoff = DateTime.UtcNow - age;
        foreach (var entry in new DirectoryInfo(dir).GetFileSystemInfos())
        {
            try
            {
                if (entry.LastWriteTimeUtc < cutoff)
                {
                    if (entry is DirectoryInfo di) di.Delete(recursive: true);
                    else entry.Delete();
                }
            }
            catch { /* best-effort */ }
        }
    }
}
