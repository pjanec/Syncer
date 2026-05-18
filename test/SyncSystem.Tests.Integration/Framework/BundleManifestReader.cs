using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncSystem.Tests.Integration.Framework;

// ── Manifest value types (test-side, no production dependency) ────────────────────────────────

public sealed record TestManifest(
    [property: JsonPropertyName("bundleId")]     string BundleId,
    [property: JsonPropertyName("version")]      string Version,
    [property: JsonPropertyName("dataCategory")] string DataCategory,
    [property: JsonPropertyName("container")]    string Container,
    [property: JsonPropertyName("publishedAt")]  DateTimeOffset PublishedAt,
    [property: JsonPropertyName("groupHash")]    string GroupHash,
    [property: JsonPropertyName("totalBytes")]   long TotalBytes,
    [property: JsonPropertyName("fileCount")]    int FileCount,
    [property: JsonPropertyName("activation")]   TestActivation? Activation,
    [property: JsonPropertyName("archive")]      TestArchiveInfo? Archive,
    [property: JsonPropertyName("files")]        TestFileEntry[]? Files,
    [property: JsonPropertyName("file")]         TestSingleFile? File,
    [property: JsonPropertyName("chunks")]       TestChunkEntry[]? Chunks);

public sealed record TestActivation(
    [property: JsonPropertyName("mode")]       string Mode,
    [property: JsonPropertyName("targetPath")] string? TargetPath);

public sealed record TestArchiveInfo(
    [property: JsonPropertyName("name")]   string FileName,
    [property: JsonPropertyName("size")]   long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record TestFileEntry(
    [property: JsonPropertyName("relativePath")]    string RelativePath,
    [property: JsonPropertyName("size")]            long Size,
    [property: JsonPropertyName("hash")]            string Sha256,
    [property: JsonPropertyName("compressionMode")] string CompressionMode);

public sealed record TestSingleFile(
    [property: JsonPropertyName("name")] string FileName,
    [property: JsonPropertyName("size")] long Size);

public sealed record TestChunkEntry(
    [property: JsonPropertyName("index")]  int Index,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("size")]   int Length,
    [property: JsonPropertyName("sha256")] string Sha256);

// ── Reader ───────────────────────────────────────────────────────────────────────────────────

public static class BundleManifestReader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public static TestManifest ReadManifest(string versionDir)
    {
        var path = Path.Combine(versionDir, "manifest.json");
        if (!System.IO.File.Exists(path))
            throw new FileNotFoundException($"manifest.json not found in {versionDir}");

        var bytes = System.IO.File.ReadAllBytes(path);
        return JsonSerializer.Deserialize<TestManifest>(bytes, Options)
            ?? throw new InvalidOperationException("manifest.json deserialized to null");
    }

    public static TestManifest ReadManifestFromNas(string nasRoot, string bundleId, string version)
    {
        var versionDir = Path.Combine(nasRoot, "bundles", bundleId, "versions", version);
        return ReadManifest(versionDir);
    }
}
