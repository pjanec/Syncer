namespace SyncSystem.Manifest;

/// <summary>Metadata for a single file entry inside a ZIP bundle.</summary>
/// <param name="RelativePath">Path within the zip (forward slashes, no <c>..</c>).</param>
/// <param name="Size">Uncompressed file size in bytes.</param>
/// <param name="Hash">SHA-256 of the uncompressed content; format <c>sha256:&lt;64 hex chars&gt;</c>.</param>
/// <param name="CompressionMode">How the entry is stored inside the zip.</param>
public sealed record FileEntry(
    string RelativePath,
    long Size,
    string Hash,
    CompressionMode CompressionMode);
