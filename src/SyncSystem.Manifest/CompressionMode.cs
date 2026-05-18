namespace SyncSystem.Manifest;

/// <summary>Per-file compression mode inside a ZIP bundle.</summary>
public enum CompressionMode
{
    /// <summary>File is stored without compression (method 0).</summary>
    Store,

    /// <summary>File is compressed with DEFLATE (method 8).</summary>
    Deflate
}
