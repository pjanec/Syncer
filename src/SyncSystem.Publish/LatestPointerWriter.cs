using SyncSystem.Manifest;

namespace SyncSystem.Publish;

/// <summary>
/// Writes the <c>latest.json</c> pointer file at the bundle root, indicating the most recently
/// published version. The write uses a <c>.tmp</c>-rename pattern with <c>overwrite: true</c>
/// so successive publishes update the pointer atomically.
/// </summary>
public static class LatestPointerWriter
{
    /// <summary>
    /// Writes (or overwrites) <c>latest.json</c> in <paramref name="bundleDir"/>.
    /// </summary>
    /// <param name="bundleDir">Absolute path to the bundle's top-level directory.</param>
    /// <param name="bundleId">Bundle identifier.</param>
    /// <param name="version">Version string to record as <c>latest</c>.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task WriteAsync(
        string bundleDir,
        string bundleId,
        string version,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleDir);
        ArgumentException.ThrowIfNullOrWhiteSpace(bundleId);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);

        var pointer = new LatestPointer
        {
            BundleId  = bundleId,
            Latest    = version,
            UpdatedAt = DateTimeOffset.UtcNow.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss") + "Z"
        };

        var bytes = ManifestSerializer.SerializeObject(pointer);

        var dest = Path.Combine(bundleDir, "latest.json");
        var tmp  = dest + ".tmp";

        await File.WriteAllBytesAsync(tmp, bytes, ct).ConfigureAwait(false);

        // Rename with overwrite:true — update the pointer for each new publish.
        File.Move(tmp, dest, overwrite: true);
    }

    // ── Private model ──────────────────────────────────────────────────────────

    private sealed record LatestPointer
    {
        public required string BundleId  { get; init; }
        public required string Latest    { get; init; }
        public required string UpdatedAt { get; init; }
    }
}
