using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration.Phase10;

public sealed class Phase10Startup : IDisposable
{
    public Phase10Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase10")]
public sealed class Phase10CollectionDef : ICollectionFixture<Phase10Startup> { }
