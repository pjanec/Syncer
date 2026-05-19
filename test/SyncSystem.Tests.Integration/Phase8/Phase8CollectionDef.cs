using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration.Phase8;

public sealed class Phase8Startup : IDisposable
{
    public Phase8Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase8")]
public sealed class Phase8CollectionDef : ICollectionFixture<Phase8Startup> { }
