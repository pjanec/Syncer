using System.Text.Json;
using SyncSystem.Publish;
using Xunit;

namespace SyncSystem.Publish.Tests;

public sealed class LatestPointerWriterTests : IDisposable
{
    private readonly string _tempDir;

    public LatestPointerWriterTests()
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
    public async Task WriteAsync_CreatesLatestJson_WithCorrectFields()
    {
        var bundleDir = Path.Combine(_tempDir, "MyBundle");
        Directory.CreateDirectory(bundleDir);

        await LatestPointerWriter.WriteAsync(bundleDir, "MyBundle", "v1.0");

        var latestPath = Path.Combine(bundleDir, "latest.json");
        Assert.True(File.Exists(latestPath));

        var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(latestPath));
        Assert.Equal("MyBundle", doc.RootElement.GetProperty("bundleId").GetString());
        Assert.Equal("v1.0",     doc.RootElement.GetProperty("latest").GetString());
        Assert.True(doc.RootElement.TryGetProperty("updatedAt", out _));
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task WriteAsync_UpdatesVersion_WhenCalledTwice()
    {
        var bundleDir = Path.Combine(_tempDir, "BundleTwo");
        Directory.CreateDirectory(bundleDir);

        await LatestPointerWriter.WriteAsync(bundleDir, "BundleTwo", "v1");
        await LatestPointerWriter.WriteAsync(bundleDir, "BundleTwo", "v2");

        var doc = JsonDocument.Parse(
            await File.ReadAllBytesAsync(Path.Combine(bundleDir, "latest.json")));
        Assert.Equal("v2", doc.RootElement.GetProperty("latest").GetString());
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task WriteAsync_ProducesLFLineEndings_NoCarriageReturn()
    {
        var bundleDir = Path.Combine(_tempDir, "BundleLF");
        Directory.CreateDirectory(bundleDir);
        await LatestPointerWriter.WriteAsync(bundleDir, "BundleLF", "v1");

        var bytes = await File.ReadAllBytesAsync(Path.Combine(bundleDir, "latest.json"));
        Assert.DoesNotContain((byte)'\r', bytes);
    }
}
