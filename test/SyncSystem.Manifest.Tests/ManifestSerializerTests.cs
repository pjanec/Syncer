using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SyncSystem.Manifest;
using Xunit;

namespace SyncSystem.Manifest.Tests;

public sealed class ManifestSerializerTests
{
    // ── Helpers ───────────────────────────────────────────────────────────────

    private static BundleManifest BuildZipManifest() => new()
    {
        BundleId     = "TerrainTextures",
        Version      = "v1.0",
        DataCategory = DataCategory.RuntimeAsset,
        Container    = ContainerKind.Zip,
        PublishedAt  = new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero),
        GroupHash    = HashFormat.ComputeAndFormat("archive"u8.ToArray()),
        TotalBytes   = 1024,
        FileCount    = 2,
        Activation   = new ActivationDirective(ActivationMode.AtomicDirectorySwap),
        Archive      = new ArchiveInfo(
            "bundle.zip", 1024, HashFormat.ComputeAndFormat("archive"u8.ToArray())),
        Files        = new[]
        {
            new FileEntry("textures/rock.dds",  512, HashFormat.ComputeAndFormat("rock"u8.ToArray()), CompressionMode.Deflate),
            new FileEntry("textures/sand.dds",  512, HashFormat.ComputeAndFormat("sand"u8.ToArray()), CompressionMode.Store),
        },
    };

    private static BundleManifest BuildRawManifest()
    {
        var chunk0Hash = HashFormat.ComputeAndFormat("chunk0"u8.ToArray());
        var chunk1Hash = HashFormat.ComputeAndFormat("chunk1"u8.ToArray());
        var groupHash  = ManifestBuilder.ComputeMerkleRoot(new[]
        {
            HashFormat.HexToBytes(chunk0Hash),
            HashFormat.HexToBytes(chunk1Hash),
        });

        return new BundleManifest
        {
            BundleId     = "GiantDataset",
            Version      = "v2",
            DataCategory = DataCategory.ChunkedHugeFile,
            Container    = ContainerKind.None,
            PublishedAt  = new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero),
            GroupHash    = groupHash,
            TotalBytes   = 200_000,
            FileCount    = 1,
            Activation   = new ActivationDirective(ActivationMode.InPlace, "data/"),
            File         = new Manifest.FileInfo("dataset.bin", 200_000),
            Chunks       = new[]
            {
                new ChunkEntry(0,       0, 100_000, chunk0Hash),
                new ChunkEntry(1, 100_000, 100_000, chunk1Hash),
            },
        };
    }

    // ── Line endings & BOM ────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_ProducesLFLineEndings_NoCarriageReturn()
    {
        var bytes = ManifestSerializer.Serialize(BuildZipManifest());
        Assert.DoesNotContain((byte)'\r', bytes);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_HasNoBOM()
    {
        var bytes = ManifestSerializer.Serialize(BuildZipManifest());
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
            "Output must not start with UTF-8 BOM (EF BB BF)");
    }

    // ── Alphabetical property order ────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_ProducesAlphabeticalPropertyOrder()
    {
        var bytes  = ManifestSerializer.Serialize(BuildZipManifest());
        var doc    = JsonDocument.Parse(bytes);
        var keys   = doc.RootElement.EnumerateObject().Select(p => p.Name).ToList();
        var sorted = keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.Equal(sorted, keys);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_ProducesAlphabeticalPropertyOrder_NestedObjects()
    {
        var bytes   = ManifestSerializer.Serialize(BuildZipManifest());
        var doc     = JsonDocument.Parse(bytes);
        var archive = doc.RootElement.GetProperty("archive");
        var keys    = archive.EnumerateObject().Select(p => p.Name).ToList();
        var sorted  = keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.Equal(sorted, keys);
    }

    // ── Enum serialization ─────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_EnumsSerializedWithCorrectCasing()
    {
        var bytes = ManifestSerializer.Serialize(BuildZipManifest());
        var doc   = JsonDocument.Parse(bytes);

        Assert.Equal("RuntimeAsset", doc.RootElement.GetProperty("dataCategory").GetString());
        Assert.Equal("zip",          doc.RootElement.GetProperty("container").GetString());
        Assert.Equal("atomic-directory-swap",
            doc.RootElement.GetProperty("activation").GetProperty("mode").GetString());

        var firstFile = doc.RootElement.GetProperty("files")[0];
        Assert.Equal("deflate", firstFile.GetProperty("compressionMode").GetString());
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_InPlaceActivationMode_SerializedCorrectly()
    {
        var bytes = ManifestSerializer.Serialize(BuildRawManifest());
        var doc   = JsonDocument.Parse(bytes);
        Assert.Equal("in-place",
            doc.RootElement.GetProperty("activation").GetProperty("mode").GetString());
    }

    // ── Null omission ──────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_NullFieldsOmitted_ForZipVariant()
    {
        var bytes = ManifestSerializer.Serialize(BuildZipManifest());
        var doc   = JsonDocument.Parse(bytes);

        Assert.False(doc.RootElement.TryGetProperty("file",        out _), "'file' must be absent in zip variant");
        Assert.False(doc.RootElement.TryGetProperty("chunks",      out _), "'chunks' must be absent in zip variant");
        Assert.False(doc.RootElement.TryGetProperty("description", out _), "Optional null must be omitted");
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_NullFieldsOmitted_ForRawVariant()
    {
        var bytes = ManifestSerializer.Serialize(BuildRawManifest());
        var doc   = JsonDocument.Parse(bytes);

        Assert.False(doc.RootElement.TryGetProperty("archive", out _), "'archive' must be absent in raw variant");
        Assert.False(doc.RootElement.TryGetProperty("files",   out _), "'files' must be absent in raw variant");
    }

    // ── Round-trip ─────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void RoundTrip_ZipVariant_ProducesByteIdenticalOutput()
    {
        var manifest   = BuildZipManifest();
        var bytes1     = ManifestSerializer.Serialize(manifest);
        var deserialized = ManifestSerializer.Deserialize(bytes1);
        var bytes2     = ManifestSerializer.Serialize(deserialized);

        Assert.Equal(bytes1, bytes2);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void RoundTrip_RawVariant_ProducesByteIdenticalOutput()
    {
        var manifest     = BuildRawManifest();
        var bytes1       = ManifestSerializer.Serialize(manifest);
        var deserialized = ManifestSerializer.Deserialize(bytes1);
        var bytes2       = ManifestSerializer.Serialize(deserialized);

        Assert.Equal(bytes1, bytes2);
    }

    // ── groupHash semantics ────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_GroupHash_ForZipVariant_EqualsArchiveSha256()
    {
        var manifest = BuildZipManifest();
        var bytes    = ManifestSerializer.Serialize(manifest);
        var doc      = JsonDocument.Parse(bytes);

        var groupHash  = doc.RootElement.GetProperty("groupHash").GetString();
        var archiveSha = doc.RootElement.GetProperty("archive").GetProperty("sha256").GetString();
        Assert.Equal(archiveSha, groupHash);
    }

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_GroupHash_ForRawVariant_EqualsMerkleRoot()
    {
        var manifest = BuildRawManifest();
        var bytes    = ManifestSerializer.Serialize(manifest);
        var doc      = JsonDocument.Parse(bytes);

        var groupHash = doc.RootElement.GetProperty("groupHash").GetString()!;

        var chunks = doc.RootElement.GetProperty("chunks").EnumerateArray()
            .OrderBy(c => c.GetProperty("index").GetInt32())
            .Select(c => HashFormat.HexToBytes(c.GetProperty("sha256").GetString()!))
            .ToList();

        var expected = ManifestBuilder.ComputeMerkleRoot(chunks);
        Assert.Equal(expected, groupHash);
    }

    // ── Manifest version ───────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public void Serialize_ManifestVersion_IsAlways1()
    {
        var bytes = ManifestSerializer.Serialize(BuildZipManifest());
        var doc   = JsonDocument.Parse(bytes);
        Assert.Equal(1, doc.RootElement.GetProperty("manifestVersion").GetInt32());
    }
}
