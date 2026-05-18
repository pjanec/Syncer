using System.Security.Cryptography;
using SyncSystem.Manifest;

namespace SyncSystem.Publish;

/// <summary>
/// Writes the publish-gate file (<c>published.json</c>) that marks a version as published.
/// The write is conditional-atomic: uses a <c>.tmp</c> write followed by a rename with
/// <c>overwrite: false</c> so a second publish attempt raises <see cref="IOException"/>.
/// </summary>
public static class GateWriter
{
    /// <summary>
    /// Writes <c>published.json</c> into <paramref name="versionDir"/>.
    /// </summary>
    /// <param name="versionDir">Absolute path to the version directory that contains <c>manifest.json</c>.</param>
    /// <param name="bundleId">Bundle identifier.</param>
    /// <param name="version">Version string.</param>
    /// <param name="publishedBy">Identity of the publishing agent (see <see cref="PublishedByBuilder"/>).</param>
    /// <param name="publishUuid">Unique identifier for this publish attempt.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <exception cref="IOException">
    /// Thrown when <c>published.json</c> already exists (duplicate publish attempt).
    /// </exception>
    public static async Task WriteAsync(
        string versionDir,
        string bundleId,
        string version,
        string publishedBy,
        Guid publishUuid,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(versionDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(publishedBy);

        // Compute SHA-256 of the manifest.json in this version directory.
        var manifestPath = Path.Combine(versionDir, "manifest.json");
        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
        var manifestSha256 = HashFormat.Format(SHA256.HashData(manifestBytes));

        var gate = new PublishedGate
        {
            BundleId       = bundleId,
            Version        = version,
            PublishedAt    = DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss") + "Z",
            PublishedBy    = publishedBy,
            PublishUuid    = publishUuid.ToString("D"),
            ManifestSha256 = manifestSha256
        };

        var bytes = ManifestSerializer.SerializeObject(gate);

        var dest = Path.Combine(versionDir, "published.json");
        var tmp  = dest + ".tmp";

        await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);

        // Rename with overwrite:false — throws IOException if published.json already exists.
        File.Move(tmp, dest, overwrite: false);
    }

    // ── Private model ──────────────────────────────────────────────────────────

    private sealed record PublishedGate
    {
        public required string BundleId       { get; init; }
        public required string ManifestSha256 { get; init; }
        public required string PublishedAt    { get; init; }
        public required string PublishedBy    { get; init; }
        public required string PublishUuid    { get; init; }
        public required string Version        { get; init; }
    }
}
