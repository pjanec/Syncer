using SyncSystem.Tests.Integration.Framework;

namespace SyncSystem.Tests.Integration.Fixtures;

/// <summary>Shared fixture helper methods for creating pre-populated publish workspaces.</summary>
public static class BundleFixtures
{
    /// <summary>Creates a workspace and publishes a simple 3-file bundle.</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult Result)> SimplePublishAsync(
        string bundleId = "Fixture.SimpleBundle", string version = "v1.0")
    {
        var ws     = await Phase1Workspace.CreateAsync();
        var source = BundleFactory.CreateSimpleSource(ws.Fs, "simple");
        var result = await ws.RunPublishAsync(new PublishRequest(source, bundleId, version));
        return (ws, result);
    }

    /// <summary>Creates a workspace and publishes a nested-directory bundle.</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult Result)> NestedPublishAsync(
        string bundleId = "Fixture.NestedBundle", string version = "v1.0")
    {
        var ws     = await Phase1Workspace.CreateAsync();
        var source = BundleFactory.CreateNestedSource(ws.Fs, "nested");
        var result = await ws.RunPublishAsync(new PublishRequest(source, bundleId, version));
        return (ws, result);
    }

    /// <summary>Creates a workspace and publishes two versions of the same bundle.</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult V1, PublishResult V2)>
        TwoVersionPublishAsync(string bundleId = "Fixture.TwoVersionBundle")
    {
        var ws      = await Phase1Workspace.CreateAsync();
        var source1 = BundleFactory.CreateSimpleSource(ws.Fs, "src_v1");
        var source2 = BundleFactory.CreateSimpleSource(ws.Fs, "src_v2");
        var v1      = await ws.RunPublishAsync(new PublishRequest(source1, bundleId, "v1.0"));
        var v2      = await ws.RunPublishAsync(new PublishRequest(source2, bundleId, "v2.0"));
        return (ws, v1, v2);
    }

    /// <summary>Creates two workspaces with different content at the same version - for conflict test.</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult First, PublishResult Second)>
        ConflictPublishAsync(string bundleId = "Fixture.ConflictBundle", string version = "v1.0")
    {
        var ws      = await Phase1Workspace.CreateAsync();
        var source1 = BundleFactory.CreateSimpleSource(ws.Fs, "src1");
        var source2 = BundleFactory.CreateSimpleSource(ws.Fs, "src2"); // different content
        var first   = await ws.RunPublishAsync(new PublishRequest(source1, bundleId, version));
        var second  = await ws.RunPublishAsync(new PublishRequest(source2, bundleId, version));
        return (ws, first, second);
    }

    /// <summary>Creates workspace and publishes same content twice (idempotent).</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult First, PublishResult Second)>
        IdempotentPublishAsync(string bundleId = "Fixture.IdempBundle", string version = "v1.0")
    {
        var ws     = await Phase1Workspace.CreateAsync();
        var source = BundleFactory.CreateSimpleSource(ws.Fs, "idem");
        var first  = await ws.RunPublishAsync(new PublishRequest(source, bundleId, version));
        var second = await ws.RunPublishAsync(new PublishRequest(source, bundleId, version));
        return (ws, first, second);
    }

    /// <summary>Publishes via binary source.</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult Result)> BinaryPublishAsync(
        string bundleId = "Fixture.BinaryBundle", string version = "v1.0")
    {
        var ws     = await Phase1Workspace.CreateAsync();
        var source = BundleFactory.CreateBinarySource(ws.Fs, "bin");
        var result = await ws.RunPublishAsync(new PublishRequest(source, bundleId, version));
        return (ws, result);
    }

    /// <summary>Publishes with a custom activation mode.</summary>
    public static async Task<(Phase1Workspace Ws, PublishResult Result)> CustomActivationAsync(
        string bundleId          = "Fixture.ActivationBundle",
        string version           = "v1.0",
        string activationMode    = "patch-in-place",
        string targetPath        = "MyGame/Content")
    {
        var ws     = await Phase1Workspace.CreateAsync();
        var source = BundleFactory.CreateSimpleSource(ws.Fs, "act");
        var result = await ws.RunPublishAsync(new PublishRequest(
            source, bundleId, version,
            ActivationMode: activationMode,
            TargetPath:     targetPath));
        return (ws, result);
    }
}
