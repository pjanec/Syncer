using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration;

/// <summary>Collection-level fixture: kills stray processes once before any Phase7 test runs.</summary>
public sealed class Phase7Startup : IDisposable
{
    public Phase7Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase7")]
public sealed class Phase7CollectionDef : ICollectionFixture<Phase7Startup> { }
