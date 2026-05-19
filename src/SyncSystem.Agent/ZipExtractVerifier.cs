using System.IO.Compression;
using System.Security.Cryptography;
using SyncSystem.Manifest;

namespace SyncSystem.Agent;

// ─── Result ───────────────────────────────────────────────────────────────────

public sealed record VerificationResult(
    bool    Success,
    string? Detail      = null,
    string? FailedFile  = null);

// ─── Interface ────────────────────────────────────────────────────────────────

public interface IZipExtractVerifier
{
    /// <summary>
    /// Extracts <paramref name="zipPath"/> into <paramref name="targetDir"/> while
    /// verifying the whole-archive and per-file SHA-256 against <paramref name="manifest"/>.
    /// </summary>
    Task<VerificationResult> ExtractAndVerifyAsync(
        string         zipPath,
        BundleManifest manifest,
        string         targetDir,
        IProgress<(long extracted, long total)>? progress,
        CancellationToken ct);
}

// ─── Implementation ───────────────────────────────────────────────────────────

public sealed class ZipExtractVerifier : IZipExtractVerifier
{
    private readonly ILogger<ZipExtractVerifier> _log;

    public ZipExtractVerifier(ILogger<ZipExtractVerifier> log) => _log = log;

    public async Task<VerificationResult> ExtractAndVerifyAsync(
        string         zipPath,
        BundleManifest manifest,
        string         targetDir,
        IProgress<(long extracted, long total)>? progress,
        CancellationToken ct)
    {
        // ── Step 1: verify whole-zip SHA-256 ──────────────────────────────────
        if (manifest.Archive is null)
            return new VerificationResult(false, "Manifest has no archive info");

        var archiveHash = await ComputeFileSha256Async(zipPath, ct);
        if (!string.Equals(archiveHash, manifest.Archive.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            return new VerificationResult(false,
                $"Archive SHA-256 mismatch: expected {manifest.Archive.Sha256}, got {archiveHash}");
        }

        // Build per-file hash lookup from manifest
        var fileHashes = (manifest.Files ?? Enumerable.Empty<FileEntry>())
            .ToDictionary(f => f.RelativePath, f => f.Hash, StringComparer.OrdinalIgnoreCase);

        // ── Step 2: extract and verify each entry ─────────────────────────────
        Directory.CreateDirectory(targetDir);

        long totalUncompressed = manifest.Files.Sum(f => f.Size);
        long extractedBytes    = 0;

        using var zip = ZipFile.OpenRead(zipPath);

        foreach (var entry in zip.Entries)
        {
            ct.ThrowIfCancellationRequested();

            // Skip directory entries
            if (string.IsNullOrEmpty(entry.Name)) continue;

            // Security: reject path traversal in zip entry names
            var relativePath = entry.FullName.Replace('\\', '/');
            if (relativePath.StartsWith('/') || relativePath.Contains("../"))
                return new VerificationResult(false, $"Zip entry has unsafe path: {entry.FullName}");

            var destPath = Path.Combine(targetDir, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

            // Stream-extract while hashing
            using var sha  = SHA256.Create();
            await using var entryStream = entry.Open();
            await using var destStream  = new FileStream(
                destPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

            using var cryptoStream = new CryptoStream(entryStream, sha, CryptoStreamMode.Read);

            var buffer = new byte[65536];
            int read;
            while ((read = await cryptoStream.ReadAsync(buffer, ct)) > 0)
            {
                await destStream.WriteAsync(buffer.AsMemory(0, read), ct);
                extractedBytes += read;
                progress?.Report((extractedBytes, totalUncompressed));
            }

            await destStream.FlushAsync(ct);

            // Final hash must flush the CryptoStream
            if (!cryptoStream.HasFlushedFinalBlock)
                await cryptoStream.FlushFinalBlockAsync(ct);

            var fileHash = HashFormat.Format(sha.Hash!);

            if (fileHashes.TryGetValue(relativePath, out var expectedHash))
            {
                if (!string.Equals(fileHash, expectedHash, StringComparison.OrdinalIgnoreCase))
                {
                    return new VerificationResult(false,
                        $"File hash mismatch for '{relativePath}': expected {expectedHash}, got {fileHash}",
                        relativePath);
                }
            }
            else
            {
                _log.LogWarning("Zip entry '{Entry}' not in manifest — extracted but not verified", relativePath);
            }
        }

        _log.LogInformation("Extraction verified: {ZipPath} → {TargetDir} ({Files} files)",
            zipPath, targetDir, zip.Entries.Count);

        return new VerificationResult(true);
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        using var sha  = SHA256.Create();
        const int buf  = 4 * 1024 * 1024;
        await using var f = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, buf, useAsync: true);
        var hash = await sha.ComputeHashAsync(f, ct);
        return HashFormat.Format(hash);
    }
}
