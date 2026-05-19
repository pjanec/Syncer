using SyncSystem.Contracts;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Generates deterministic test recording data.
/// IMPORTANT: Uses new Random(seed) (NOT Random.Shared) for determinism.
/// </summary>
public static class RecordingDataGenerator
{
    /// <summary>
    /// Generate a set of deterministic files in the given directory.
    /// Returns the list of DeclaredFileMeta for use in DeclareRecording calls.
    /// </summary>
    public static List<DeclaredFileMeta> GenerateFiles(string directory, int seed = 42, int fileCount = 5, int fileSizeBytes = 4096)
    {
        Directory.CreateDirectory(directory);
        var rng = new Random(seed);
        var metas = new List<DeclaredFileMeta>();

        for (int i = 0; i < fileCount; i++)
        {
            var relativePath = $"capture_{i:D3}.bin";
            var fullPath = Path.Combine(directory, relativePath);
            var bytes = DeterministicBytes(seed + i, fileSizeBytes);
            File.WriteAllBytes(fullPath, bytes);
            metas.Add(new DeclaredFileMeta(relativePath, bytes.Length));
        }

        return metas;
    }

    /// <summary>
    /// Generate a small in-memory "recording" directory with deterministic content,
    /// returning the files metadata. Files are written to the given directory.
    /// </summary>
    public static List<DeclaredFileMeta> GenerateSmallRecording(string directory, int seed = 1)
        => GenerateFiles(directory, seed: seed, fileCount: 3, fileSizeBytes: 1024);

    /// <summary>
    /// Generate deterministic bytes of given length using a seeded Random.
    /// IMPORTANT: Must use new Random(seed), NOT Random.Shared.
    /// </summary>
    public static byte[] DeterministicBytes(int seed, int length)
    {
        var rng = new Random(seed);
        var buf = new byte[length];
        rng.NextBytes(buf);
        return buf;
    }

    /// <summary>
    /// Create a zip archive from the given source directory and return the zip bytes.
    /// </summary>
    public static byte[] ZipDirectory(string sourceDirectory)
    {
        using var ms = new System.IO.MemoryStream();
        System.IO.Compression.ZipFile.CreateFromDirectory(sourceDirectory, ms);
        return ms.ToArray();
    }
}
