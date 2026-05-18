namespace SyncSystem.Tests.Integration.Framework;

public static class StrayProcessKiller
{
    private static readonly string[] TargetNames =
        ["dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp",
         "SyncSystem.Publish.Cli"];

    public static void KillAllDotnet()
    {
        var currentPid = Environment.ProcessId;
        foreach (var name in TargetNames)
        {
            try
            {
                foreach (var proc in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    if (proc.Id == currentPid) continue;
                    try { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); }
                    catch { /* best-effort */ }
                    finally { proc.Dispose(); }
                }
            }
            catch { /* best-effort */ }
        }
    }
}
