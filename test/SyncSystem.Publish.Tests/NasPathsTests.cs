using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class NasPathsTests
{
    [Fact]
    [Trait("Phase", "1")]
    public void BundlesRoot_ReturnsBundlesSubdirectory()
    {
        Assert.Equal(
            Path.Combine(@"D:\NAS", "bundles"),
            NasPaths.BundlesRoot(@"D:\NAS"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void VersionDir_ReturnsBundlesVersionsVersion()
    {
        var expected = Path.Combine(@"D:\NAS", "bundles", "MyBundle", "versions", "v1");
        Assert.Equal(expected, NasPaths.VersionDir(@"D:\NAS", "MyBundle", "v1"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void ManifestPath_EndsWithManifestJson()
    {
        var path = NasPaths.ManifestPath(@"D:\NAS", "MyBundle", "v1");
        Assert.EndsWith("manifest.json", path, StringComparison.Ordinal);
        Assert.Contains(Path.Combine("versions", "v1"), path, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void LatestJsonPath_EndsWithLatestJson_InBundleDir()
    {
        var path = NasPaths.LatestJsonPath(@"D:\NAS", "MyBundle");
        Assert.EndsWith("latest.json", path, StringComparison.Ordinal);
        Assert.Contains("MyBundle",   path, StringComparison.Ordinal);
        // Must NOT be inside a 'versions' subdirectory
        Assert.DoesNotContain("versions", path, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void DraftVersionDir_ContainsVersionAndUuid()
    {
        var uuid = Guid.NewGuid();
        var path = NasPaths.DraftVersionDir(@"D:\NAS", "MyBundle", "v1", uuid);

        Assert.Contains("_draft",    path, StringComparison.Ordinal);
        Assert.Contains("MyBundle",  path, StringComparison.Ordinal);
        Assert.Contains($"v1-{uuid:N}", path, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void VersionDir_WorksWithUncRoot()
    {
        var result = NasPaths.VersionDir(@"\\server\share", "Foo", "v1");
        Assert.Equal(Path.Combine(@"\\server\share", "bundles", "Foo", "versions", "v1"), result);
    }
}
