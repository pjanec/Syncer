using System.Security.Cryptography;

namespace SyncSystem.Manifest;

/// <summary>
/// Builds <see cref="BundleManifest"/> instances from pre-computed inputs.
/// Handles <c>groupHash</c> computation for both zip and raw variants.
/// </summary>
public static class ManifestBuilder
{
    /// <summary>
    /// Computes the Merkle-style group hash for a raw-variant bundle:
    /// <c>SHA256( concat( chunks[0].sha256_bytes || chunks[1].sha256_bytes || … ) )</c>
    /// where chunks are provided in ascending index order.
    /// </summary>
    /// <param name="chunkHashes">
    /// Sequence of raw 32-byte SHA-256 digests, one per chunk, in chunk-index order.
    /// </param>
    public static string ComputeMerkleRoot(IEnumerable<byte[]> chunkHashes)
    {
        ArgumentNullException.ThrowIfNull(chunkHashes);

        using var sha = SHA256.Create();
        foreach (var hashBytes in chunkHashes)
        {
            sha.TransformBlock(hashBytes, 0, hashBytes.Length, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return HashFormat.Format(sha.Hash!);
    }

    /// <summary>
    /// Builds a <see cref="BundleManifest"/> for a zip-variant bundle.
    /// Reads the archive at <paramref name="archivePath"/> to compute its SHA-256.
    /// </summary>
    /// <param name="bundleId">Stable bundle identifier.</param>
    /// <param name="version">Version string.</param>
    /// <param name="category">Logical data category.</param>
    /// <param name="archivePath">Absolute path to the ZIP archive file.</param>
    /// <param name="files">Per-file metadata entries (already computed by caller).</param>
    /// <param name="activation">Activation directive.</param>
    /// <param name="description">Optional description.</param>
    /// <param name="customTags">Optional publisher metadata.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A fully-populated <see cref="BundleManifest"/> with <c>groupHash == archive.sha256</c>.</returns>
    public static async Task<BundleManifest> BuildZipAsync(
        string bundleId,
        string version,
        DataCategory category,
        string archivePath,
        IReadOnlyList<FileEntry> files,
        ActivationDirective activation,
        string? description = null,
        IReadOnlyDictionary<string, string>? customTags = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentNullException.ThrowIfNull(files);
        ArgumentNullException.ThrowIfNull(activation);

        var archiveInfo = await ComputeArchiveInfoAsync(archivePath, ct).ConfigureAwait(false);

        return new BundleManifest
        {
            BundleId     = bundleId,
            Version      = version,
            DataCategory = category,
            Container    = ContainerKind.Zip,
            PublishedAt  = DateTimeOffset.UtcNow,
            GroupHash    = archiveInfo.Sha256,   // groupHash == archive.sha256 for zip variant
            TotalBytes   = archiveInfo.Size,
            FileCount    = files.Count,
            Activation   = activation,
            Description  = description,
            CustomTags   = customTags,
            Archive      = archiveInfo,
            Files        = files
        };
    }

    /// <summary>
    /// Builds a <see cref="BundleManifest"/> for a raw-variant (<see cref="ContainerKind.None"/>) bundle
    /// from pre-computed file metadata and chunk entries.
    /// The <c>groupHash</c> is the Merkle root over the chunk hashes (see <see cref="ComputeMerkleRoot"/>).
    /// </summary>
    /// <param name="bundleId">Stable bundle identifier.</param>
    /// <param name="version">Version string.</param>
    /// <param name="fileName">Filename within the version directory.</param>
    /// <param name="fileSize">Total file size in bytes.</param>
    /// <param name="chunks">Per-chunk metadata (pre-computed by caller).</param>
    /// <param name="activation">Activation directive.</param>
    /// <param name="description">Optional description.</param>
    /// <param name="customTags">Optional publisher metadata.</param>
    /// <param name="ct">Cancellation token (reserved; not used in this overload).</param>
    /// <returns>A fully-populated <see cref="BundleManifest"/> with Merkle-root <c>groupHash</c>.</returns>
    public static Task<BundleManifest> BuildRawAsync(
        string bundleId,
        string version,
        string fileName,
        long fileSize,
        IReadOnlyList<ChunkEntry> chunks,
        ActivationDirective activation,
        string? description = null,
        IReadOnlyDictionary<string, string>? customTags = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(chunks);
        ArgumentNullException.ThrowIfNull(activation);

        // Sort by index to ensure deterministic Merkle root regardless of caller order.
        var sortedChunks = chunks.OrderBy(c => c.Index).ToList();
        var chunkHashBytes = sortedChunks.Select(c => HashFormat.HexToBytes(c.Sha256));
        var groupHash = ComputeMerkleRoot(chunkHashBytes);

        var manifest = new BundleManifest
        {
            BundleId     = bundleId,
            Version      = version,
            DataCategory = DataCategory.ChunkedHugeFile,
            Container    = ContainerKind.None,
            PublishedAt  = DateTimeOffset.UtcNow,
            GroupHash    = groupHash,
            TotalBytes   = fileSize,
            FileCount    = 1,
            Activation   = activation,
            Description  = description,
            CustomTags   = customTags,
            File         = new FileInfo(fileName, fileSize),
            Chunks       = chunks
        };

        return Task.FromResult(manifest);
    }

    // ── Private helpers ────────────────────────────────────────────────────────

    private static async Task<ArchiveInfo> ComputeArchiveInfoAsync(
        string archivePath, CancellationToken ct)
    {
        await using var stream = new FileStream(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var hashBytes = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        var sha256 = HashFormat.Format(hashBytes);

        var fi = new System.IO.FileInfo(archivePath);
        return new ArchiveInfo(fi.Name, fi.Length, sha256);
    }
}
