namespace SyncSystem.Manifest;

/// <summary>Metadata for a single chunk of a raw-variant (ChunkedHugeFile) bundle.</summary>
/// <param name="Index">Zero-based chunk index.</param>
/// <param name="Offset">Byte offset within the file where this chunk starts.</param>
/// <param name="Size">Chunk size in bytes (last chunk may be smaller).</param>
/// <param name="Sha256">SHA-256 of the chunk bytes; format <c>sha256:&lt;64 hex chars&gt;</c>.</param>
public sealed record ChunkEntry(int Index, long Offset, int Size, string Sha256);
