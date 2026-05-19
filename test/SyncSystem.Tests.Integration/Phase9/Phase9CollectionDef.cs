using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration.Phase9;

public sealed class Phase9Startup : IDisposable
{
    public Phase9Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase9")]
public sealed class Phase9CollectionDef : ICollectionFixture<Phase9Startup> { }
