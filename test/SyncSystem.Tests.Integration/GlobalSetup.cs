using SyncSystem.Tests.Integration.Framework;

namespace SyncSystem.Tests.Integration;

/// <summary>
/// Assembly-level fixture — kills stray processes and clears old test artifacts.
/// Registered via IAssemblyFixture&lt;GlobalSetup&gt; on test classes; created once per assembly.
/// </summary>
public sealed class GlobalSetup : IDisposable
{
    public GlobalSetup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}
