using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration.Phase11;

public sealed class Phase11Startup : IDisposable
{
    public Phase11Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase11")]
public sealed class Phase11CollectionDef : ICollectionFixture<Phase11Startup> { }
