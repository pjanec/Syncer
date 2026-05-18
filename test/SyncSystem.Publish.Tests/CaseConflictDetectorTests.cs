using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class CaseConflictDetectorTests : IDisposable
{
    private readonly string _tempDir;

    public CaseConflictDetectorTests()
    {
        _tempDir = Path.Combine(
            Path.GetTempPath(), "SyncSystem.Tests", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void FindConflict_ReturnsExistingName_WhenCaseConflictExists()
    {
        // Create "mybundle" in the directory
        var existing = Path.Combine(_tempDir, "mybundle");
        Directory.CreateDirectory(existing);

        // Propose "MyBundle" (different case)
        var conflict = CaseConflictDetector.FindConflict(_tempDir, "MyBundle");

        Assert.Equal("mybundle", conflict);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void FindConflict_ReturnsNull_WhenNoConflict()
    {
        // Create "other-bundle"
        Directory.CreateDirectory(Path.Combine(_tempDir, "other-bundle"));

        // Propose "MyBundle" — no conflict
        var conflict = CaseConflictDetector.FindConflict(_tempDir, "MyBundle");

        Assert.Null(conflict);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void FindConflict_ReturnsNull_WhenExactMatchExists()
    {
        // Exact same name is not a conflict
        var dir = Path.Combine(_tempDir, "TerrainTextures");
        Directory.CreateDirectory(dir);

        var conflict = CaseConflictDetector.FindConflict(_tempDir, "TerrainTextures");

        Assert.Null(conflict);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void FindConflict_ReturnsNull_WhenParentDirDoesNotExist()
    {
        var nonExistent = Path.Combine(_tempDir, "does-not-exist");
        var conflict    = CaseConflictDetector.FindConflict(nonExistent, "anything");
        Assert.Null(conflict);
    }
}
