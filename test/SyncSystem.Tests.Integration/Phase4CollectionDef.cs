using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration;

/// <summary>Collection-level fixture: kills stray processes once before any Phase4 test runs.</summary>
public sealed class Phase4Startup : IDisposable
{
    public Phase4Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase4")]
public sealed class Phase4CollectionDef : ICollectionFixture<Phase4Startup> { }
