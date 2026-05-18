using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class NasVolumeCheckerTests
{
    [Fact]
    [Trait("Phase", "1")]
    public void CheckSameVolume_ReturnsNull_WhenBothPathsOnSameVolume()
    {
        // Use the current drive for both — guaranteed same volume in any CI environment.
        var root   = Path.GetPathRoot(Path.GetTempPath()) ?? "C:\\";
        var path1  = Path.Combine(root, "NAS", "bundles", "MyBundle");
        var path2  = Path.Combine(root, "NAS", "_draft", "MyBundle");

        Assert.Null(NasVolumeChecker.CheckSameVolume(path1, path2));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void CheckSameVolume_ReturnsError_WhenRootsDiffer()
    {
        var error = NasVolumeChecker.CheckSameVolume(@"C:\NAS\bundles", @"D:\NAS\_draft");
        Assert.NotNull(error);
        Assert.Contains("C:\\", error, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("D:\\", error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void CheckSameVolume_IsCaseInsensitiveForRootComparison()
    {
        // c:\ vs C:\ should be considered the same volume.
        var error = NasVolumeChecker.CheckSameVolume(@"c:\path1", @"C:\path2");
        Assert.Null(error);
    }
}
