using System.Net.Http.Headers;
using System.Security.Cryptography;
using SyncSystem.Manifest;

namespace SyncSystem.Agent;

// ─── Configuration ────────────────────────────────────────────────────────────

public sealed class ChunkedHugeFileOptions
{
    public int MaxParallelChunks { get; init; } = 4;
    public int MaxChunkAttempts  { get; init; } = 3;
    public int BufferSizeBytes   { get; init; } = 1024 * 1024;
}

// ─── Engine ───────────────────────────────────────────────────────────────────

public sealed class ChunkedHugeFileEngine : ITransferEngine
{
    private readonly HttpClient                  _http;
    private readonly ChunkedHugeFileOptions      _opts;
    private readonly IChunkStateRepository       _chunkRepo;
    private readonly ILogger<ChunkedHugeFileEngine> _log;

    // Pre-computed SHA-256 of 64 MiB of zero bytes.
    // Computed once with: SHA256.HashData(new byte[64*1024*1024])
    public const string ZeroChunk64MBSha256 = "sha256:3b6a07d0d404fab4e23b6d34bc6696a6a312dd92821332385e5af7c01c421351";

    public ChunkedHugeFileEngine(
        HttpClient http,
        ChunkedHugeFileOptions opts,
        IChunkStateRepository chunkRepo,
        ILogger<ChunkedHugeFileEngine> log)
    {
        _http      = http;
        _opts      = opts;
        _chunkRepo = chunkRepo;
        _log       = log;
    }

    /// <summary>
    /// Downloads a raw chunked bundle.
    /// <paramref name="job"/> must have <see cref="TransferJob.Manifest"/> set to a
    /// <see cref="BundleManifest"/> with <see cref="ContainerKind.None"/> and a populated
    /// <see cref="BundleManifest.Chunks"/> list.
    /// </summary>
    public async Task<TransferResult> DownloadAsync(
        TransferJob job,
        IProgress<TransferProgress> progress,
        CancellationToken ct)
    {
        var manifest = job.Manifest
            ?? throw new InvalidOperationException("ChunkedHugeFileEngine requires TransferJob.Manifest to be set.");

        var chunks = manifest.Chunks
            ?? throw new InvalidOperationException("Manifest has no chunk list.");

        var destPath = job.StagingPath;
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        // Pre-allocate the file (sparse) so writers can seek to any offset.
        PreAllocateFile(destPath, manifest.TotalBytes);

        // Determine which chunks are already verified (resume support).
        var verifiedSet = await _chunkRepo.GetVerifiedSetAsync(job.BundleId, job.Version, ct);

        var totalChunks     = chunks.Count;
        var completedChunks = verifiedSet.Count;
        long bytesPulled    = verifiedSet.Sum(i => (long)chunks[i].Size);

        progress.Report(new TransferProgress(bytesPulled, manifest.TotalBytes));

        // Build work queue of chunks that still need downloading.
        var pending = chunks
            .Where(c => !verifiedSet.Contains(c.Index))
            .ToList();

        // Parallel download with bounded concurrency.
        var sem = new SemaphoreSlim(_opts.MaxParallelChunks, _opts.MaxParallelChunks);
        var tasks = pending.Select(chunk => Task.Run(async () =>
        {
            await sem.WaitAsync(ct);
            try
            {
                await DownloadAndVerifyChunkAsync(job, chunk, destPath, ct);
                Interlocked.Add(ref bytesPulled, chunk.Size);
                var done = Interlocked.Increment(ref completedChunks);
                progress.Report(new TransferProgress(bytesPulled, manifest.TotalBytes));
                _log.LogDebug("Chunk {Index}/{Total} verified for {BundleId}@{Version}",
                    done, totalChunks, job.BundleId, job.Version);
            }
            finally { sem.Release(); }
        }, ct)).ToList();

        await Task.WhenAll(tasks);

        // Final Merkle-root verification.
        var allRows = await _chunkRepo.GetVerifiedSetAsync(job.BundleId, job.Version, ct);
        if (allRows.Count != totalChunks)
        {
            return new TransferResult(false, bytesPulled,
                $"Only {allRows.Count}/{totalChunks} chunks verified after download.");
        }

        var merkleRoot = ComputeMerkleRoot(chunks);
        if (!string.Equals(merkleRoot, manifest.GroupHash, StringComparison.OrdinalIgnoreCase))
        {
            _log.LogError("Merkle root mismatch for {BundleId}@{Version}: expected={Expected} actual={Actual}",
                job.BundleId, job.Version, manifest.GroupHash, merkleRoot);
            return new TransferResult(false, bytesPulled,
                $"Merkle root mismatch: expected={manifest.GroupHash} actual={merkleRoot}", Permanent: true);
        }

        _log.LogInformation("Chunked download complete for {BundleId}@{Version}: {Chunks} chunks, {Bytes} bytes",
            job.BundleId, job.Version, totalChunks, bytesPulled);

        return new TransferResult(true, bytesPulled);
    }

    // ─── Chunk download with retry ─────────────────────────────────────────────

    private async Task DownloadAndVerifyChunkAsync(
        TransferJob job, ChunkEntry chunk, string destPath, CancellationToken ct)
    {
        Exception? lastEx = null;
        for (int attempt = 1; attempt <= _opts.MaxChunkAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await TryDownloadAndVerifyAsync(job, chunk, destPath, ct);
                await _chunkRepo.MarkVerifiedAsync(job.BundleId, job.Version, chunk.Index, ct);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                lastEx = ex;
                _log.LogWarning(ex,
                    "Chunk {Index} attempt {Attempt}/{Max} failed for {BundleId}@{Version}: {Msg}",
                    chunk.Index, attempt, _opts.MaxChunkAttempts, job.BundleId, job.Version, ex.Message);

                await _chunkRepo.IncrementFailureAsync(
                    job.BundleId, job.Version, chunk.Index, (long)chunk.Size, ct);

                if (attempt < _opts.MaxChunkAttempts)
                    await Task.Delay(BackoffFor(attempt), ct);
            }
        }

        throw new IOException(
            $"Chunk {chunk.Index} failed after {_opts.MaxChunkAttempts} attempts: {lastEx?.Message}",
            lastEx);
    }

    private async Task TryDownloadAndVerifyAsync(
        TransferJob job, ChunkEntry chunk, string destPath, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, job.SourceUrl);
        req.Headers.Range = new RangeHeaderValue(chunk.Offset, chunk.Offset + chunk.Size - 1);

        using var response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);

        if (response.StatusCode != System.Net.HttpStatusCode.PartialContent)
            throw new IOException($"Expected HTTP 206 for chunk {chunk.Index}, got {(int)response.StatusCode}");

        await using var body   = await response.Content.ReadAsStreamAsync(ct);
        var hasher             = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buf                = new byte[_opts.BufferSizeBytes];
        long bytesRead         = 0;

        await using var fs = new FileStream(destPath,
            FileMode.Open, FileAccess.Write, FileShare.ReadWrite,
            bufferSize: _opts.BufferSizeBytes,
            FileOptions.Asynchronous);
        fs.Position = chunk.Offset;

        int read;
        while ((read = await body.ReadAsync(buf.AsMemory(), ct)) > 0)
        {
            hasher.AppendData(buf, 0, read);
            await fs.WriteAsync(buf.AsMemory(0, read), ct);
            bytesRead += read;
        }

        await fs.FlushAsync(ct);

        if (bytesRead != chunk.Size)
            throw new IOException(
                $"Chunk {chunk.Index}: expected {chunk.Size} bytes, received {bytesRead}.");

        var hashBytes = hasher.GetCurrentHash();
        var actualHash = "sha256:" + Convert.ToHexString(hashBytes).ToLowerInvariant();

        if (!string.Equals(actualHash, chunk.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Chunk {chunk.Index} hash mismatch: expected={chunk.Sha256} actual={actualHash}");
    }

    // ─── Merkle root ───────────────────────────────────────────────────────────

    private static string ComputeMerkleRoot(IReadOnlyList<ChunkEntry> chunks)
    {
        var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var c in chunks.OrderBy(x => x.Index))
        {
            var bytes = HashFormat.HexToBytes(c.Sha256);
            hasher.AppendData(bytes);
        }
        var root = hasher.GetCurrentHash();
        return "sha256:" + Convert.ToHexString(root).ToLowerInvariant();
    }

    // ─── Helpers ───────────────────────────────────────────────────────────────

    private static void PreAllocateFile(string path, long totalBytes)
    {
        if (File.Exists(path))
        {
            var fi = new System.IO.FileInfo(path);
            if (fi.Length == totalBytes) return;
        }

        using var fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write,
            FileShare.None, 4096, FileOptions.None);
        fs.SetLength(totalBytes);
    }

    private static TimeSpan BackoffFor(int attempt) => attempt switch
    {
        1 => TimeSpan.FromSeconds(5),
        2 => TimeSpan.FromSeconds(30),
        _ => TimeSpan.FromMinutes(2),
    };
}
