using System.IO.Compression;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging.Abstractions;
using SyncSystem.Agent;
using SyncSystem.Manifest;
using Xunit;
using IoFileInfo = System.IO.FileInfo;

namespace SyncSystem.Tests.Integration.Phase4;

/// <summary>
/// Unit-level tests for Phase 4 components that do not require a running cluster:
/// ZipExtractVerifier, DirectHttpEngine byte-range response handling, and NetworkFailureMiddleware.
/// </summary>
[Trait("Phase", "4")]
public sealed class Phase4UnitTests : IDisposable
{
    private readonly string _tmpRoot;

    public Phase4UnitTests()
    {
        _tmpRoot = Path.Combine(Path.GetTempPath(), "SyncP4Unit_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmpRoot);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpRoot, recursive: true); } catch { }
    }

    // ── ZipExtractVerifier ────────────────────────────────────────────────────

    [Fact(DisplayName = "ZipExtractVerifier: extracts files and verifies per-file SHA-256")]
    public async Task ZipExtractVerifier_HappyPath_ExtractsAndVerifies()
    {
        // Arrange: create source files and build a zip + manifest
        var (zipPath, manifest) = await CreateZipWithManifestAsync(new Dictionary<string, byte[]>
        {
            ["a.txt"] = "Hello World"u8.ToArray(),
            ["b.txt"] = "Phase 4 Test"u8.ToArray(),
        });

        var targetDir = Path.Combine(_tmpRoot, "extracted");
        var verifier  = new ZipExtractVerifier(NullLogger<ZipExtractVerifier>.Instance);

        // Act
        var result = await verifier.ExtractAndVerifyAsync(zipPath, manifest, targetDir, null, default);

        // Assert
        Assert.True(result.Success, result.Detail);
        Assert.True(File.Exists(Path.Combine(targetDir, "a.txt")));
        Assert.True(File.Exists(Path.Combine(targetDir, "b.txt")));
        Assert.Equal("Hello World", await File.ReadAllTextAsync(Path.Combine(targetDir, "a.txt")));
    }

    [Fact(DisplayName = "ZipExtractVerifier: rejects zip when archive SHA-256 is wrong")]
    public async Task ZipExtractVerifier_CorruptArchive_Fails()
    {
        var (zipPath, manifest) = await CreateZipWithManifestAsync(new Dictionary<string, byte[]>
        {
            ["data.bin"] = new byte[] { 1, 2, 3 },
        });

        // Corrupt the archive sha256 in manifest
        var corruptArchive = new ArchiveInfo("bundle.zip", manifest.Archive!.Size, "sha256:" + new string('0', 64));
        var corruptManifest = manifest with { Archive = corruptArchive };

        var verifier  = new ZipExtractVerifier(NullLogger<ZipExtractVerifier>.Instance);
        var targetDir = Path.Combine(_tmpRoot, "extracted_corrupt");

        var result = await verifier.ExtractAndVerifyAsync(zipPath, corruptManifest, targetDir, null, default);

        Assert.False(result.Success);
        Assert.Contains("mismatch", result.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(DisplayName = "ZipExtractVerifier: rejects file when per-file SHA-256 is wrong")]
    public async Task ZipExtractVerifier_CorruptFileHash_Fails()
    {
        var (zipPath, manifest) = await CreateZipWithManifestAsync(new Dictionary<string, byte[]>
        {
            ["payload.bin"] = new byte[] { 10, 20, 30 },
        });

        // Tamper per-file hash
        var tamperedFile = manifest.Files![0] with { Hash = "sha256:" + new string('1', 64) };
        var tamperedManifest = manifest with { Files = [tamperedFile] };

        var verifier  = new ZipExtractVerifier(NullLogger<ZipExtractVerifier>.Instance);
        var targetDir = Path.Combine(_tmpRoot, "extracted_tampered");

        var result = await verifier.ExtractAndVerifyAsync(zipPath, tamperedManifest, targetDir, null, default);

        Assert.False(result.Success);
        Assert.NotNull(result.FailedFile);
    }

    // ── DirectHttpEngine ─────────────────────────────────────────────────────

    [Fact(DisplayName = "DirectHttpEngine: returns 404 → permanent failure")]
    public async Task DirectHttpEngine_404_ReturnsPermanentFailure()
    {
        var handler = new MockHttpMessageHandler(r =>
            new HttpResponseMessage(System.Net.HttpStatusCode.NotFound));

        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://test/") };
        var engine = new DirectHttpEngine(
            httpClient,
            new DirectHttpOptions(),
            NullLogger<DirectHttpEngine>.Instance);

        var job    = new TransferJob("cmd1", "b1", "v1", "http://test/missing.zip",
            Path.Combine(_tmpRoot, "missing.zip"));
        var result = await engine.DownloadAsync(job, new Progress<TransferProgress>(), default);

        Assert.False(result.Success);
        Assert.True(result.Permanent);
        Assert.Contains("404", result.ErrorDetail);
    }

    [Fact(DisplayName = "DirectHttpEngine: successful 200 download writes file")]
    public async Task DirectHttpEngine_200_WritesFile()
    {
        var content = new byte[1024];
        new Random(1).NextBytes(content);

        var handler = new MockHttpMessageHandler(r =>
        {
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK);
            response.Content = new ByteArrayContent(content);
            return response;
        });

        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://test/") };
        var engine     = new DirectHttpEngine(
            httpClient,
            new DirectHttpOptions(),
            NullLogger<DirectHttpEngine>.Instance);

        var destPath = Path.Combine(_tmpRoot, "bundle.zip");
        var job      = new TransferJob("cmd2", "b1", "v1", "http://test/bundle.zip", destPath);
        var result   = await engine.DownloadAsync(job, new Progress<TransferProgress>(), default);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.Equal(1024, result.BytesPulled);
        Assert.True(File.Exists(destPath));
        Assert.Equal(1024, new IoFileInfo(destPath).Length);
    }

    [Fact(DisplayName = "DirectHttpEngine: resumes via Range header on 206")]
    public async Task DirectHttpEngine_206_AppendsToExistingFile()
    {
        var firstHalf  = new byte[512];
        var secondHalf = new byte[512];
        new Random(2).NextBytes(firstHalf);
        new Random(3).NextBytes(secondHalf);

        // Pre-write first half to staging
        var stagingPath = Path.Combine(_tmpRoot, "resume.zip");
        await File.WriteAllBytesAsync(stagingPath, firstHalf);

        string? capturedRangeHeader = null;
        var handler = new MockHttpMessageHandler(r =>
        {
            capturedRangeHeader = r.Headers.Range?.ToString();
            var response = new HttpResponseMessage(System.Net.HttpStatusCode.PartialContent);
            response.Content = new ByteArrayContent(secondHalf);
            return response;
        });

        var httpClient = new HttpClient(handler) { BaseAddress = new Uri("http://test/") };
        var engine     = new DirectHttpEngine(
            httpClient,
            new DirectHttpOptions(),
            NullLogger<DirectHttpEngine>.Instance);

        // BytesDownloaded == firstHalf.Length == file size → resume
        var job    = new TransferJob("cmd3", "b1", "v1", "http://test/bundle.zip",
            stagingPath, BytesDownloaded: firstHalf.Length);
        var result = await engine.DownloadAsync(job, new Progress<TransferProgress>(), default);

        Assert.True(result.Success, result.ErrorDetail);
        Assert.NotNull(capturedRangeHeader);
        Assert.Contains("512", capturedRangeHeader);
        Assert.Equal(1024, new IoFileInfo(stagingPath).Length);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private async Task<(string ZipPath, BundleManifest Manifest)> CreateZipWithManifestAsync(
        IReadOnlyDictionary<string, byte[]> sourceFiles)
    {
        var zipPath = Path.Combine(_tmpRoot, Guid.NewGuid().ToString("N") + ".zip");

        // Write zip
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            foreach (var (name, content) in sourceFiles)
            {
                var entry = archive.CreateEntry(name);
                await using var s = entry.Open();
                await s.WriteAsync(content);
            }
        }

        // Compute archive SHA-256
        var archiveHash = await ComputeFileSha256Async(zipPath);
        var archiveSize = new IoFileInfo(zipPath).Length;

        // Build manifest file entries
        var fileEntries = new List<FileEntry>();
        foreach (var (name, content) in sourceFiles)
        {
            var hash = HashFormat.Format(SHA256.HashData(content));
            fileEntries.Add(new FileEntry(
                RelativePath:    name,
                Size:            content.Length,
                Hash:            hash,
                CompressionMode: SyncSystem.Manifest.CompressionMode.Deflate));
        }

        long totalBytes = sourceFiles.Values.Sum(b => (long)b.Length);
        var manifest = new BundleManifest
        {
            BundleId     = "test-bundle",
            Version      = "v1",
            DataCategory = DataCategory.RuntimeAsset,
            Container    = ContainerKind.Zip,
            PublishedAt  = DateTimeOffset.UtcNow,
            GroupHash    = archiveHash,
            TotalBytes   = archiveSize,
            FileCount    = sourceFiles.Count,
            Activation   = new ActivationDirective(ActivationMode.AtomicDirectorySwap),
            Archive      = new ArchiveInfo("bundle.zip", archiveSize, archiveHash),
            Files        = fileEntries,
        };

        return (zipPath, manifest);
    }

    private static async Task<string> ComputeFileSha256Async(string filePath)
    {
        using var sha = SHA256.Create();
        await using var f = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, 65536, useAsync: true);
        return HashFormat.Format(await sha.ComputeHashAsync(f));
    }
}

// ── Mock HTTP handler ─────────────────────────────────────────────────────────

file sealed class MockHttpMessageHandler : HttpMessageHandler
{
    private readonly Func<HttpRequestMessage, HttpResponseMessage> _factory;

    public MockHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> factory)
        => _factory = factory;

    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
        => Task.FromResult(_factory(request));
}
