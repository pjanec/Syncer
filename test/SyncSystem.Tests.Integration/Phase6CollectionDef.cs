using SyncSystem.Tests.Integration.Framework;
using Xunit;

namespace SyncSystem.Tests.Integration;

/// <summary>Collection-level fixture: kills stray processes once before any Phase6 test runs.</summary>
public sealed class Phase6Startup : IDisposable
{
    public Phase6Startup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() { }
}

[CollectionDefinition("Phase6")]
public sealed class Phase6CollectionDef : ICollectionFixture<Phase6Startup> { }
