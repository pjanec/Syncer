using SyncSystem.Tests.Integration.Framework;

namespace SyncSystem.Tests.Integration;

/// <summary>
/// Assembly-level fixture. Test classes reference this via IAssemblyFixture&lt;GlobalSetup&gt;.
/// </summary>
public sealed class GlobalSetup : IDisposable
{
    public GlobalSetup()
    {
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}
