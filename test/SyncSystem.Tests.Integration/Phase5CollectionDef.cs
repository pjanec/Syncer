using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration;

/// <summary>Collection-level fixture: kills stray processes once before any Phase5 test runs.</summary>
public sealed class Phase5Startup : IDisposable
{
    public Phase5Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase5")]
public sealed class Phase5CollectionDef : ICollectionFixture<Phase5Startup> { }
