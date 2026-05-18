namespace SyncSystem.Manifest;

/// <summary>Classifies the logical purpose of a bundle's data.</summary>
public enum DataCategory
{
    /// <summary>Game/engine runtime assets (textures, meshes, audio, etc.).</summary>
    RuntimeAsset,

    /// <summary>Configuration files consumed by applications at runtime.</summary>
    Config,

    /// <summary>Large read-only datasets (databases, map tiles, etc.).</summary>
    Dataset,

    /// <summary>A single huge file delivered in variable-size chunks.</summary>
    ChunkedHugeFile
}
