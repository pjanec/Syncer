using SyncSystem.Manifest;
using Xunit;

namespace SyncSystem.Manifest.Tests;

public sealed class ManifestValidatorTests
{
    // ── Helpers ───────────────────────────────────────────────────────────────

    private static BundleManifest BuildValidZipManifest()
    {
        var archiveHash = HashFormat.ComputeAndFormat("archive"u8.ToArray());
        var fileHash    = HashFormat.ComputeAndFormat("data"u8.ToArray());
        return new BundleManifest
        {
            BundleId     = "TestBundle",
            Version      = "v1.0",
            DataCategory = DataCategory.RuntimeAsset,
            Container    = ContainerKind.Zip,
            PublishedAt  = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            GroupHash    = archiveHash,
            TotalBytes   = 512,
            FileCount    = 1,
            Activation   = new ActivationDirective(ActivationMode.AtomicDirectorySwap),
            Archive      = new ArchiveInfo("bundle.zip", 512, archiveHash),
            Files        = [new FileEntry("data/file.bin", 512, fileHash, CompressionMode.Deflate)],
        };
    }

    private static BundleManifest BuildValidRawManifest()
    {
        var chunkHash = HashFormat.ComputeAndFormat("chunk"u8.ToArray());
        return new BundleManifest
        {
            BundleId     = "BigDataset",
            Version      = "v2",
            DataCategory = DataCategory.ChunkedHugeFile,
            Container    = ContainerKind.None,
            PublishedAt  = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero),
            GroupHash    = chunkHash,
            TotalBytes   = 1000,
            FileCount    = 1,
            Activation   = new ActivationDirective(ActivationMode.InPlace, "data/"),
            File         = new Manifest.FileInfo("dataset.bin", 1000),
            Chunks       = [new ChunkEntry(0, 0, 1000, chunkHash)],
        };
    }

    // ── Happy paths ───────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ValidZipManifest_ReturnsNoErrors()
    {
        var result = ManifestValidator.Validate(BuildValidZipManifest());
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ValidRawManifest_ReturnsNoErrors()
    {
        var result = ManifestValidator.Validate(BuildValidRawManifest());
        Assert.True(result.IsValid, string.Join("; ", result.Errors));
    }

    // ── manifestVersion ───────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ManifestVersion2_ReturnsError()
    {
        var m = BuildValidZipManifest() with { ManifestVersion = 2 };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("manifestVersion"));
    }

    // ── bundleId ──────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_BundleId_TooLong_ReturnsError()
    {
        var m = BuildValidZipManifest() with { BundleId = new string('A', 129) };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("bundleId"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_BundleId_WithSpace_ReturnsError()
    {
        var m = BuildValidZipManifest() with { BundleId = "My Bundle" };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("bundleId"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_BundleId_StartsWithDot_ReturnsError()
    {
        var m = BuildValidZipManifest() with { BundleId = ".hidden" };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("bundleId"));
    }

    public static TheoryData<string> ReservedNames => new()
    {
        "_draft", "_publishing", "_trash", "_session.json", "published.json",
        "manifest.json", "manifests", "versions", "latest.json", "recordings", "bundles"
    };

    [Theory]
    [MemberData(nameof(ReservedNames))]
    [Trait("Phase", "1")]
    public void Validate_BundleId_ReservedName_ReturnsError(string reserved)
    {
        var m = BuildValidZipManifest() with { BundleId = reserved };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
    }

    [Theory]
    [MemberData(nameof(ReservedNames))]
    [Trait("Phase", "1")]
    public void Validate_Version_ReservedName_ReturnsError(string reserved)
    {
        var m = BuildValidZipManifest() with { Version = reserved };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
    }

    // ── publishedAt ───────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_PublishedAt_WithNonUtcOffset_ReturnsError()
    {
        var m = BuildValidZipManifest() with
        {
            PublishedAt = new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.FromHours(1))
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("publishedAt"));
    }

    // ── groupHash ─────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_GroupHash_InvalidFormat_ReturnsError()
    {
        var m = BuildValidZipManifest() with { GroupHash = "not-a-valid-hash" };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("groupHash"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_GroupHash_MustEqualArchiveSha256_ReturnsError()
    {
        var differentHash = HashFormat.ComputeAndFormat("different"u8.ToArray());
        var m = BuildValidZipManifest() with { GroupHash = differentHash };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("groupHash") && e.Contains("archive.sha256"));
    }

    // ── Zip variant validations ───────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_MissingArchive_ReturnsError()
    {
        var m = BuildValidZipManifest() with { Archive = null };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("archive"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_EmptyFiles_ReturnsError()
    {
        var m = BuildValidZipManifest() with { Files = [], FileCount = 0 };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("files"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_HasFileField_ReturnsError()
    {
        var m = BuildValidZipManifest() with
        {
            File = new Manifest.FileInfo("data.bin", 512)
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("'file' field"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_FileCountMismatch_ReturnsError()
    {
        var m = BuildValidZipManifest() with { FileCount = 99 };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("fileCount"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_PathContainsDotDot_ReturnsError()
    {
        var validHash = HashFormat.ComputeAndFormat("f"u8.ToArray());
        var m = BuildValidZipManifest() with
        {
            Files = [new FileEntry("../escape/file.bin", 512, validHash, CompressionMode.Store)]
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("relativePath"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_PathWithLeadingSlash_ReturnsError()
    {
        var validHash = HashFormat.ComputeAndFormat("f"u8.ToArray());
        var m = BuildValidZipManifest() with
        {
            Files = [new FileEntry("/absolute/path.bin", 512, validHash, CompressionMode.Store)]
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("relativePath"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_DuplicatePaths_ReturnsError()
    {
        var validHash = HashFormat.ComputeAndFormat("f"u8.ToArray());
        var m = BuildValidZipManifest() with
        {
            FileCount = 2,
            Files =
            [
                new FileEntry("same/file.bin", 256, validHash, CompressionMode.Deflate),
                new FileEntry("same/file.bin", 256, validHash, CompressionMode.Deflate),
            ]
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Duplicate"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_ZipVariant_InvalidFileHash_ReturnsError()
    {
        var m = BuildValidZipManifest() with
        {
            Files = [new FileEntry("data/file.bin", 512, "bad-hash", CompressionMode.Deflate)]
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("hash") || e.Contains("Invalid hash"));
    }

    // ── Raw variant validations ───────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_RawVariant_MissingFile_ReturnsError()
    {
        var m = BuildValidRawManifest() with { File = null };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("'file' field"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_RawVariant_EmptyChunks_ReturnsError()
    {
        var m = BuildValidRawManifest() with { Chunks = [] };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("chunks"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_RawVariant_NonContiguousChunks_ReturnsError()
    {
        var chunkHash = HashFormat.ComputeAndFormat("c"u8.ToArray());
        // Chunk 1 has wrong offset (gap)
        var m = BuildValidRawManifest() with
        {
            TotalBytes = 2000,
            File       = new Manifest.FileInfo("dataset.bin", 2000),
            Chunks     =
            [
                new ChunkEntry(0,    0, 1000, chunkHash),
                new ChunkEntry(1, 1500, 500, chunkHash),  // Gap: expected offset 1000, got 1500
            ]
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("offset"));
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_RawVariant_FileCountNotOne_ReturnsError()
    {
        var m = BuildValidRawManifest() with { FileCount = 2 };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("fileCount") && e.Contains("1"));
    }

    // ── Cross-field rules ─────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_InPlace_WithZipContainer_ReturnsExactlyOneError()
    {
        var m = BuildValidZipManifest() with
        {
            Activation = new ActivationDirective(ActivationMode.InPlace)
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Single(result.Errors);
        Assert.Contains("in-place", result.Errors[0]);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Validate_InvalidChunkHash_ReturnsError()
    {
        var m = BuildValidRawManifest() with
        {
            Chunks = [new ChunkEntry(0, 0, 1000, "not-a-sha256")]
        };
        var result = ManifestValidator.Validate(m);
        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("sha256") && e.Contains("chunk"));
    }

    // ── ValidationResult helpers ──────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void ValidationResult_ThrowIfInvalid_ThrowsWhenInvalid()
    {
        var result = new ValidationResult(["error one", "error two"]);
        var ex = Assert.Throws<InvalidOperationException>(() => result.ThrowIfInvalid());
        Assert.Contains("error one", ex.Message);
        Assert.Contains("error two", ex.Message);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void ValidationResult_ThrowIfInvalid_DoesNotThrowWhenValid()
    {
        var result = new ValidationResult([]);
        result.ThrowIfInvalid(); // Must not throw
    }
}
