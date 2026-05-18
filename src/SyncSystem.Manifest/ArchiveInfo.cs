namespace SyncSystem.Manifest;

/// <summary>Metadata for the ZIP archive of a zip-variant bundle.</summary>
/// <param name="Name">Filename within the version directory (e.g. <c>bundle.zip</c>).</param>
/// <param name="Size">File size in bytes.</param>
/// <param name="Sha256">SHA-256 of the archive bytes; format <c>sha256:&lt;64 hex chars&gt;</c>.</param>
public sealed record ArchiveInfo(string Name, long Size, string Sha256);
