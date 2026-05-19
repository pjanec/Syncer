using SyncSystem.Contracts;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace SyncSystem.Agent;

public sealed class RecordingUploader
{
    private const int ChunkSize = 64 * 1024 * 1024; // 64 MB
    private const int MaxRetries = 3;

    private readonly IRecordingUploadRepository _repo;
    private readonly AgentSliceManager _sliceManager;
    private readonly IHubProxy _hub;
    private readonly IConfiguration _config;
    private readonly ILogger<RecordingUploader> _log;

    public RecordingUploader(
        IRecordingUploadRepository repo,
        AgentSliceManager sliceManager,
        IHubProxy hub,
        IConfiguration config,
        ILogger<RecordingUploader> log)
    {
        _repo         = repo;
        _sliceManager = sliceManager;
        _hub          = hub;
        _config       = config;
        _log          = log;
    }

    /// <summary>
    /// Stage a zip file from the declared files and prepare the upload job.
    /// Returns the job row ready for UploadAsync.
    /// </summary>
    public async Task<RecordingUploadJobRow> StageZipAsync(
        Command cmd, CancellationToken ct)
    {
        var sessionId     = cmd.SessionId ?? throw new InvalidOperationException("SessionId missing");
        var logicalNodeId = cmd.LogicalNodeId ?? throw new InvalidOperationException("LogicalNodeId missing");
        var files         = cmd.Files ?? Array.Empty<DeclaredFileMeta>();

        var dataRoot    = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        var stagingRoot = _config["Recordings:StagingRoot"] is { Length: > 0 } sr
            ? sr
            : Path.Combine(dataRoot, "staging", "uploads");
        Directory.CreateDirectory(stagingRoot);

        var zipName    = $"upload-{sessionId}-{logicalNodeId}.zip";
        var zipPath    = Path.Combine(stagingRoot, zipName);
        var zipTmpPath = zipPath + ".tmp";

        // Get/create the job row
        var job = await _repo.GetOrCreateJobAsync(sessionId, logicalNodeId, cmd.CommandId, files, ct);

        // If already staged (resuming) skip re-zipping
        if (job.TempZipPath is not null && File.Exists(job.TempZipPath) && job.State == "Uploading")
        {
            _log.LogInformation("Resuming existing zip for session={S} ln={L}", sessionId, logicalNodeId);
            return job;
        }

        _log.LogInformation("Staging zip for session={S} ln={L}, files={N}", sessionId, logicalNodeId, files.Count);

        // Build zip from source files
        try
        {
            if (File.Exists(zipTmpPath)) File.Delete(zipTmpPath);

            using (var zipStream = new FileStream(zipTmpPath, FileMode.Create, FileAccess.Write))
            using (var archive = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                foreach (var fileMeta in files)
                {
                    var sourcePath = Path.Combine(dataRoot, fileMeta.RelativePath);
                    if (!File.Exists(sourcePath))
                    {
                        _log.LogWarning("Source file not found: {Path}", sourcePath);
                        continue;
                    }
                    var entry = archive.CreateEntry(fileMeta.RelativePath, CompressionLevel.Fastest);
                    using var entryStream = entry.Open();
                    using var fileStream  = File.OpenRead(sourcePath);
                    await fileStream.CopyToAsync(entryStream, ct);
                }
            }
            File.Move(zipTmpPath, zipPath, overwrite: true);

            var zipInfo     = new FileInfo(zipPath);
            var totalBytes  = zipInfo.Length;
            var totalChunks = (int)Math.Ceiling((double)totalBytes / ChunkSize);

            await _repo.SetTempZipAsync(sessionId, logicalNodeId, zipPath, totalChunks, totalBytes, ct);
            job = await _repo.GetJobAsync(sessionId, logicalNodeId, ct) ?? job;
        }
        catch
        {
            if (File.Exists(zipTmpPath)) try { File.Delete(zipTmpPath); } catch { }
            await _repo.UpdateStateAsync(sessionId, logicalNodeId, "Failed", ct);
            throw;
        }

        return job;
    }

    /// <summary>
    /// Upload all chunks of the staged zip to the master, then confirm completion.
    /// </summary>
    public async Task UploadAsync(RecordingUploadJobRow job, CancellationToken ct)
    {
        var sessionId     = job.SessionId;
        var logicalNodeId = job.LogicalNodeId;
        var zipPath       = job.TempZipPath ?? throw new InvalidOperationException("TempZipPath is null");
        var totalChunks   = job.TotalChunks ?? throw new InvalidOperationException("TotalChunks is null");
        var totalBytes    = job.TotalBytes  ?? throw new InvalidOperationException("TotalBytes is null");

        var masterUrl = _sliceManager.Current.DataSource.Url.TrimEnd('/');
        if (string.IsNullOrEmpty(masterUrl))
            throw new InvalidOperationException("Master URL not available in slice");

        _log.LogInformation("Uploading session={S} ln={L}, chunks={C}, bytes={B}",
            sessionId, logicalNodeId, totalChunks, totalBytes);

        using var http = new HttpClient { BaseAddress = new Uri(masterUrl) };

        var buffer = new byte[ChunkSize];

        using var zipFile = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read);

        for (int chunkIndex = job.NextChunkIndex; chunkIndex < totalChunks; chunkIndex++)
        {
            ct.ThrowIfCancellationRequested();

            zipFile.Seek((long)chunkIndex * ChunkSize, SeekOrigin.Begin);
            var bytesRead = await ReadExactAsync(zipFile, buffer, 0, ChunkSize, ct);
            var chunkData = buffer.AsMemory(0, bytesRead);

            var sha256Hex = ComputeSha256Hex(chunkData.Span);

            bool chunkOk = false;
            int attempt  = 0;
            while (attempt < MaxRetries && !chunkOk)
            {
                ct.ThrowIfCancellationRequested();
                if (attempt > 0)
                {
                    var delay = attempt == 1 ? TimeSpan.FromSeconds(5) :
                                attempt == 2 ? TimeSpan.FromSeconds(30) :
                                               TimeSpan.FromSeconds(120);
                    await Task.Delay(delay, ct);
                }

                attempt++;
                try
                {
                    var url     = $"/content/recordings/{sessionId}/{logicalNodeId}/chunks/{chunkIndex}";
                    var content = new ByteArrayContent(chunkData.ToArray());
                    content.Headers.TryAddWithoutValidation("X-Chunk-SHA256", $"sha256:{sha256Hex}");

                    var response = await http.PutAsync(url, content, ct);

                    if (response.StatusCode == System.Net.HttpStatusCode.NoContent ||
                        (int)response.StatusCode == 204)
                    {
                        chunkOk = true;
                    }
                    else if (response.StatusCode == System.Net.HttpStatusCode.Conflict)
                    {
                        _log.LogWarning("Chunk {I} got 409 Conflict; marking job Failed", chunkIndex);
                        await _repo.UpdateStateAsync(sessionId, logicalNodeId, "Failed", ct);
                        await _hub.AckCommandAsync(new CommandAck(job.IntentId, "Failed",
                            $"Chunk {chunkIndex} conflict"), ct);
                        return;
                    }
                    else
                    {
                        _log.LogWarning("Chunk {I} attempt {A}: HTTP {Status}", chunkIndex, attempt,
                            (int)response.StatusCode);
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.LogWarning(ex, "Chunk {I} attempt {A} failed", chunkIndex, attempt);
                }
            }

            if (!chunkOk)
            {
                await _repo.IncrementFailureAsync(sessionId, logicalNodeId, ct);
                await _repo.UpdateStateAsync(sessionId, logicalNodeId, "Failed", ct);
                await _hub.AckCommandAsync(new CommandAck(job.IntentId, "Failed",
                    $"Chunk {chunkIndex} exceeded max retries"), ct);
                return;
            }

            await _repo.SetNextChunkIndexAsync(sessionId, logicalNodeId, chunkIndex + 1, ct);
        }

        // All chunks uploaded — send complete
        try
        {
            var completeUrl = $"/content/recordings/{sessionId}/{logicalNodeId}/complete";
            var completeResponse = await http.PostAsync(completeUrl, new StringContent(""), ct);
            completeResponse.EnsureSuccessStatusCode();

            await _repo.UpdateStateAsync(sessionId, logicalNodeId, "Complete", ct);

            // Clean up zip file
            try { File.Delete(zipPath); } catch { }

            await _hub.AckCommandAsync(new CommandAck(job.IntentId, "Complete", null), ct);
            _log.LogInformation("Upload complete for session={S} ln={L}", sessionId, logicalNodeId);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to confirm upload completion for session={S} ln={L}", sessionId, logicalNodeId);
            await _repo.UpdateStateAsync(sessionId, logicalNodeId, "Failed", ct);
            await _hub.AckCommandAsync(new CommandAck(job.IntentId, "Failed", ex.Message), ct);
        }
    }

    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < count)
        {
            int read = await stream.ReadAsync(buffer, offset + totalRead, count - totalRead, ct);
            if (read == 0) break;
            totalRead += read;
        }
        return totalRead;
    }

    private static string ComputeSha256Hex(ReadOnlySpan<byte> data)
    {
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(data, hash);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}
