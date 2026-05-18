using System.Security.Cryptography;
using System.Text.Json;
using SyncSystem.Manifest;
using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class GateWriterTests : IDisposable
{
    private readonly string _tempDir;

    public GateWriterTests()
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

    private async Task WriteManifestJsonAsync(string versionDir, string content = "{}")
    {
        Directory.CreateDirectory(versionDir);
        await File.WriteAllTextAsync(Path.Combine(versionDir, "manifest.json"), content);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task WriteAsync_CreatesPublishedJson_WithCorrectFields()
    {
        var versionDir   = Path.Combine(_tempDir, "v1");
        var publishUuid  = Guid.NewGuid();
        await WriteManifestJsonAsync(versionDir);

        await GateWriter.WriteAsync(versionDir, "MyBundle", "v1", "testpublisher@host", publishUuid);

        var publishedPath = Path.Combine(versionDir, "published.json");
        Assert.True(File.Exists(publishedPath));

        var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(publishedPath));
        Assert.Equal("MyBundle",              doc.RootElement.GetProperty("bundleId").GetString());
        Assert.Equal("v1",                    doc.RootElement.GetProperty("version").GetString());
        Assert.Equal("testpublisher@host",    doc.RootElement.GetProperty("publishedBy").GetString());
        Assert.Equal(publishUuid.ToString("D"), doc.RootElement.GetProperty("publishUuid").GetString());
        Assert.True(doc.RootElement.TryGetProperty("publishedAt",    out _));
        Assert.True(doc.RootElement.TryGetProperty("manifestSha256", out _));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task WriteAsync_ManifestSha256_MatchesActualManifestContent()
    {
        var versionDir  = Path.Combine(_tempDir, "v2");
        var manifestContent = "{ \"hello\": \"world\" }";
        await WriteManifestJsonAsync(versionDir, manifestContent);

        await GateWriter.WriteAsync(versionDir, "BundleX", "v2", "ci@runner", Guid.NewGuid());

        var publishedPath = Path.Combine(versionDir, "published.json");
        var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(publishedPath));
        var reportedSha = doc.RootElement.GetProperty("manifestSha256").GetString()!;

        var actualBytes  = await File.ReadAllBytesAsync(Path.Combine(versionDir, "manifest.json"));
        var expectedSha  = HashFormat.Format(SHA256.HashData(actualBytes));

        Assert.Equal(expectedSha, reportedSha);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task WriteAsync_ThrowsIOException_WhenPublishedJsonAlreadyExists()
    {
        var versionDir = Path.Combine(_tempDir, "v3");
        await WriteManifestJsonAsync(versionDir);

        // First publish succeeds
        await GateWriter.WriteAsync(versionDir, "BundleY", "v3", "pub@host", Guid.NewGuid());

        // Second publish on the same version must fail
        await Assert.ThrowsAsync<IOException>(() =>
            GateWriter.WriteAsync(versionDir, "BundleY", "v3", "pub@host", Guid.NewGuid()));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task WriteAsync_ProducesLFLineEndings_NoCarriageReturn()
    {
        var versionDir = Path.Combine(_tempDir, "v4");
        await WriteManifestJsonAsync(versionDir);
        await GateWriter.WriteAsync(versionDir, "BundleZ", "v4", "pub@host", Guid.NewGuid());

        var bytes = await File.ReadAllBytesAsync(Path.Combine(versionDir, "published.json"));
        Assert.DoesNotContain((byte)'\r', bytes);
    }
}
