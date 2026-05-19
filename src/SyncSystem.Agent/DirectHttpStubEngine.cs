using SyncSystem.Manifest;

namespace SyncSystem.Agent;

// ─── Transfer types ───────────────────────────────────────────────────────────

/// <summary>A single file-download job.</summary>
public sealed record TransferJob(
    string          CommandId,
    string          BundleId,
    string          Version,
    string          SourceUrl,
    string          StagingPath,
    long            BytesDownloaded = 0L,
    BundleManifest? Manifest        = null);

/// <summary>Outcome of a <see cref="ITransferEngine.DownloadAsync"/> call.</summary>
public sealed record TransferResult(
    bool   Success,
    long   BytesPulled,
    string? ErrorDetail = null,
    bool   Permanent   = false);

/// <summary>Per-chunk progress for a transfer.</summary>
public sealed record TransferProgress(long BytesPulled, long? BytesTotal);

/// <summary>Configuration for <see cref="DirectHttpEngine"/>.</summary>
public sealed class DirectHttpOptions
{
    public int  BufferSizeBytes              { get; init; } = 1024 * 1024;
    public int  ProgressIntervalMs           { get; init; } = 500;
    public int  ConnectTimeoutMs             { get; init; } = 30_000;
    public int  PooledConnectionLifetimeMinutes { get; init; } = 5;
}

// ─── Interface ────────────────────────────────────────────────────────────────

public interface ITransferEngine
{
    Task<TransferResult> DownloadAsync(
        TransferJob job,
        IProgress<TransferProgress> progress,
        CancellationToken ct);
}

// ─── DirectHttpEngine ─────────────────────────────────────────────────────────

public sealed class DirectHttpEngine : ITransferEngine
{
    private readonly HttpClient        _http;
    private readonly DirectHttpOptions _opts;
    private readonly ILogger<DirectHttpEngine> _log;

    public DirectHttpEngine(HttpClient http, DirectHttpOptions opts, ILogger<DirectHttpEngine> log)
    {
        _http = http;
        _opts = opts;
        _log  = log;
    }

    public async Task<TransferResult> DownloadAsync(
        TransferJob job,
        IProgress<TransferProgress> progress,
        CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(job.StagingPath)!);

            long offset = 0;
            if (File.Exists(job.StagingPath))
            {
                var fi = new System.IO.FileInfo(job.StagingPath);
                if (job.BytesDownloaded > 0 && fi.Length == job.BytesDownloaded)
                    offset = fi.Length;
            }

            using var request = new HttpRequestMessage(HttpMethod.Get, job.SourceUrl);
            if (offset > 0)
                request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(offset, null);

            using var response = await _http.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct);

            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return new TransferResult(false, 0, "404 Not Found", Permanent: true);

            if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
            {
                _log.LogWarning("416 Range Not Satisfiable for {Url}; deleting staging", job.SourceUrl);
                try { File.Delete(job.StagingPath); } catch { }
                return new TransferResult(false, 0, "416 Range Not Satisfiable");
            }

            if ((int)response.StatusCode == 503)
            {
                var retryAfter = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(30);
                return new TransferResult(false, 0, $"503 Service Unavailable (retry after {retryAfter.TotalSeconds}s)");
            }

            response.EnsureSuccessStatusCode();

            var isPartial  = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
            var fileMode   = (isPartial && offset > 0) ? FileMode.Append : FileMode.Create;
            var totalBytes = response.Content.Headers.ContentLength;
            var bufferSize = _opts.BufferSizeBytes;

            await using var dst = new FileStream(
                job.StagingPath, fileMode, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
            await using var src = await response.Content.ReadAsStreamAsync(ct);

            var buffer    = new byte[bufferSize];
            long pulled   = isPartial ? offset : 0L;
            var lastReport = DateTimeOffset.UtcNow;

            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                pulled += read;

                var now = DateTimeOffset.UtcNow;
                if ((now - lastReport).TotalMilliseconds >= _opts.ProgressIntervalMs)
                {
                    long? grandTotal = totalBytes.HasValue ? offset + totalBytes.Value : null;
                    progress.Report(new TransferProgress(pulled, grandTotal));
                    lastReport = now;
                }
            }

            await dst.FlushAsync(ct);
            progress.Report(new TransferProgress(pulled, pulled));

            _log.LogInformation("Downloaded {Url} => {Path} ({Bytes} bytes)", job.SourceUrl, job.StagingPath, pulled);
            return new TransferResult(true, pulled);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Transfer failed for {Url}", job.SourceUrl);
            return new TransferResult(false, 0, ex.Message);
        }
    }
}
