namespace SyncSystem.Manifest;

/// <summary>
/// The complete bundle manifest — the single source of truth describing a bundle version.
/// </summary>
/// <remarks>
/// Zip-variant fields (<see cref="Archive"/>, <see cref="Files"/>) are non-null only when
/// <see cref="Container"/> == <see cref="ContainerKind.Zip"/>.
/// Raw-variant fields (<see cref="File"/>, <see cref="Chunks"/>) are non-null only when
/// <see cref="Container"/> == <see cref="ContainerKind.None"/>.
/// </remarks>
public sealed record BundleManifest
{
    /// <summary>Schema version. Currently <c>1</c>; increment on breaking changes.</summary>
    public int ManifestVersion { get; init; } = 1;

    /// <summary>Stable identifier for the bundle (ASCII, 1–128 chars).</summary>
    public required string BundleId { get; init; }

    /// <summary>Version string (filename-safe, 1–128 chars).</summary>
    public required string Version { get; init; }

    /// <summary>Logical purpose of the bundle data.</summary>
    public required DataCategory DataCategory { get; init; }

    /// <summary>How the data is packaged on the NAS.</summary>
    public required ContainerKind Container { get; init; }

    /// <summary>UTC timestamp when the bundle was published.</summary>
    public required DateTimeOffset PublishedAt { get; init; }

    /// <summary>
    /// Single representative hash for fast equality checks.
    /// Equals <see cref="ArchiveInfo.Sha256"/> for zip variant;
    /// equals Merkle root of chunk hashes for raw variant.
    /// </summary>
    public required string GroupHash { get; init; }

    /// <summary>Total on-disk byte size on the NAS.</summary>
    public required long TotalBytes { get; init; }

    /// <summary>Logical file count (entries inside zip, or 1 for raw).</summary>
    public required int FileCount { get; init; }

    /// <summary>Activation directive for agents.</summary>
    public required ActivationDirective Activation { get; init; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; init; }

    /// <summary>Optional opaque key-value publisher metadata.</summary>
    public IReadOnlyDictionary<string, string>? CustomTags { get; init; }

    // ── Zip variant ────────────────────────────────────────────────────────────

    /// <summary>ZIP archive metadata. Non-null for zip-variant bundles.</summary>
    public ArchiveInfo? Archive { get; init; }

    /// <summary>Per-file metadata for files inside the ZIP. Non-null for zip-variant bundles.</summary>
    public IReadOnlyList<FileEntry>? Files { get; init; }

    // ── Raw variant ────────────────────────────────────────────────────────────

    /// <summary>Raw data file metadata. Non-null for raw-variant bundles.</summary>
    public FileInfo? File { get; init; }

    /// <summary>Per-chunk metadata (chunk-index order). Non-null for raw-variant bundles.</summary>
    public IReadOnlyList<ChunkEntry>? Chunks { get; init; }
}
