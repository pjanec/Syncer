using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class DraftStagerTests : IDisposable
{
    private readonly string _tempDir;

    public DraftStagerTests()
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
    public async Task CreateDraftDirAsync_CreatesDirectoryAndParents()
    {
        var draftDir = Path.Combine(_tempDir, "draft", "MyBundle", "v1-abc");
        await DraftStager.CreateDraftDirAsync(draftDir);
        Assert.True(Directory.Exists(draftDir));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task CommitAsync_MovesDirectoryToTargetPath()
    {
        var draftDir  = Path.Combine(_tempDir, "draft-commit");
        var targetDir = Path.Combine(_tempDir, "committed");
        Directory.CreateDirectory(draftDir);
        File.WriteAllText(Path.Combine(draftDir, "manifest.json"), "{}");

        await DraftStager.CommitAsync(draftDir, targetDir);

        Assert.False(Directory.Exists(draftDir),   "Draft dir must be gone after commit");
        Assert.True (Directory.Exists(targetDir),  "Target dir must exist after commit");
        Assert.True (File.Exists(Path.Combine(targetDir, "manifest.json")));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task CommitAsync_ThrowsIOException_WhenTargetAlreadyExists()
    {
        var draftDir  = Path.Combine(_tempDir, "draft-dup");
        var targetDir = Path.Combine(_tempDir, "target-dup");
        Directory.CreateDirectory(draftDir);
        Directory.CreateDirectory(targetDir);

        await Assert.ThrowsAsync<IOException>(() => DraftStager.CommitAsync(draftDir, targetDir));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task CleanupDraftAsync_DeletesExistingDirectory()
    {
        var draftDir = Path.Combine(_tempDir, "draft-cleanup");
        Directory.CreateDirectory(draftDir);
        File.WriteAllText(Path.Combine(draftDir, "partial.tmp"), "data");

        await DraftStager.CleanupDraftAsync(draftDir);

        Assert.False(Directory.Exists(draftDir));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task CleanupDraftAsync_IsNoOp_WhenDirectoryDoesNotExist()
    {
        var nonExistent = Path.Combine(_tempDir, "never-created");
        // Should not throw
        await DraftStager.CleanupDraftAsync(nonExistent);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task CommitAsync_ThrowsInvalidOperationException_WhenPathsOnDifferentVolumes()
    {
        // Paths with different drive roots trigger the volume guard before any filesystem access.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => DraftStager.CommitAsync(@"C:\fake-source\draft", @"D:\fake-target\versions\v1"));
    }
}
