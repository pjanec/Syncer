namespace SyncSystem.Manifest;

/// <summary>
/// Metadata for the raw data file of a raw-variant (<see cref="ContainerKind.None"/>) bundle.
/// </summary>
/// <param name="Name">Filename within the version directory, e.g. <c>dataset.bin</c>.</param>
/// <param name="Size">File size in bytes.</param>
public sealed record FileInfo(string Name, long Size);
