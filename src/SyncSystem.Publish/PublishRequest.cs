using SyncSystem.Manifest;

namespace SyncSystem.Publish;

/// <summary>
/// Describes a single publish operation to be executed by <see cref="Publisher"/>.
/// </summary>
public sealed record PublishRequest
{
    /// <summary>Bundle identifier (must satisfy <c>ManifestValidator</c> rules).</summary>
    public required string BundleId { get; init; }

    /// <summary>Version string (must satisfy <c>ManifestValidator</c> rules).</summary>
    public required string Version { get; init; }

    /// <summary>Absolute path to the local directory containing the bundle payload.</summary>
    public required string SourceDir { get; init; }

    /// <summary>Absolute path to the root of the NAS share.</summary>
    public required string NasRoot { get; init; }

    /// <summary>Data category; determines default container, activation mode, and compression.</summary>
    public DataCategory Category { get; init; } = DataCategory.RuntimeAsset;

    /// <summary>Container kind. Defaults to Zip for non-chunked payloads.</summary>
    public ContainerKind? Container { get; init; }   // null = infer from Category

    /// <summary>Activation mode. Defaults to AtomicDirectorySwap.</summary>
    public ActivationMode ActivationMode { get; init; } = ActivationMode.AtomicDirectorySwap;

    /// <summary>Relative path under agent app-data root for activation. Null = use default.</summary>
    public string? TargetPath { get; init; }

    /// <summary>When true, bundle is required for session launch.</summary>
    public bool RequiredForSession { get; init; }

    /// <summary>Maximum degree of parallelism for hashing. Defaults to 4.</summary>
    public int Parallel { get; init; } = 4;

    /// <summary>When <see langword="true"/>, skip writing <c>latest.json</c>.</summary>
    public bool NoLatest { get; init; }

    /// <summary>Chunk size in bytes for <see cref="DataCategory.ChunkedHugeFile"/> payloads. Default 64 MiB.</summary>
    public long ChunkSize { get; init; } = 67_108_864L;

    /// <summary>
    /// Optional deliberate failure injection point for testing.
    /// The publish pipeline will throw <see cref="PublishAbortedException"/> when it reaches this point.
    /// Only active in <c>TESTING_ENABLED</c> builds; ignored in Release.
    /// </summary>
    public PublishFailurePoint? FailAfter { get; init; }
}
