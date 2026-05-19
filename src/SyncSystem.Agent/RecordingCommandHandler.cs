using SyncSystem.Contracts;
using System.IO.Compression;

namespace SyncSystem.Agent;

public sealed class RecordingCommandHandler
{
    private readonly IRecordingUploadRepository _uploadRepo;
    private readonly RecordingUploader _uploader;
    private readonly AgentDb _db;
    private readonly AgentSliceManager _sliceManager;
    private readonly IHubProxy _hub;
    private readonly IConfiguration _config;
    private readonly ILogger<RecordingCommandHandler> _log;

    public RecordingCommandHandler(
        IRecordingUploadRepository uploadRepo,
        RecordingUploader uploader,
        AgentDb db,
        AgentSliceManager sliceManager,
        IHubProxy hub,
        IConfiguration config,
        ILogger<RecordingCommandHandler> log)
    {
        _uploadRepo    = uploadRepo;
        _uploader      = uploader;
        _db            = db;
        _sliceManager  = sliceManager;
        _hub           = hub;
        _config        = config;
        _log           = log;
    }

    public async Task HandleUploadRecordingAsync(Command cmd, CancellationToken ct)
    {
        var sessionId     = cmd.SessionId ?? throw new InvalidOperationException("SessionId missing");
        var logicalNodeId = cmd.LogicalNodeId ?? throw new InvalidOperationException("LogicalNodeId missing");

        _log.LogInformation("UploadRecording: session={S} ln={L}", sessionId, logicalNodeId);
        await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Received", null), ct);

        try
        {
            var job = await _uploader.StageZipAsync(cmd, ct);
            await _uploader.UploadAsync(job, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError(ex, "UploadRecording failed for session={S} ln={L}", sessionId, logicalNodeId);
            await _uploadRepo.UpdateStateAsync(sessionId, logicalNodeId, "Failed", ct);
            await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Failed", ex.Message), ct);
        }
    }

    public async Task HandleDownloadRecordingAsync(Command cmd, CancellationToken ct)
    {
        var sessionId     = cmd.SessionId ?? throw new InvalidOperationException("SessionId missing");
        var logicalNodeId = cmd.LogicalNodeId ?? throw new InvalidOperationException("LogicalNodeId missing");

        _log.LogInformation("DownloadRecording: session={S} ln={L}", sessionId, logicalNodeId);
        await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Received", null), ct);

        var cacheRoot = GetCacheRoot();
        var extractDir = Path.Combine(cacheRoot, sessionId, logicalNodeId.ToString());

        // Check if already extracted
        var existing = await _db.GetExtractedRecordingAsync(sessionId, logicalNodeId, ct);
        if (existing is not null && Directory.Exists(existing.LocalPath))
        {
            await _db.TouchExtractedRecordingAsync(sessionId, logicalNodeId, ct);
            _log.LogInformation("Recording already extracted at {Path}", existing.LocalPath);
            await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Complete", null), ct);
            return;
        }

        // Download zip from master
        var masterUrl = _sliceManager.Current.DataSource.Url.TrimEnd('/');
        var zipUrl    = $"{masterUrl}/content/recordings/{sessionId}/{logicalNodeId}.zip";

        var dataRoot    = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        var stagingRoot = _config["Recordings:StagingRoot"] is { Length: > 0 } sr
            ? sr : Path.Combine(dataRoot, "staging", "uploads");
        Directory.CreateDirectory(stagingRoot);

        var downloadPath = Path.Combine(stagingRoot, $"download-{sessionId}-{logicalNodeId}.zip");

        try
        {
            using var http = new HttpClient();
            _log.LogInformation("Downloading recording zip from {Url}", zipUrl);

            using var response = await http.GetAsync(zipUrl, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "NotApplicable",
                    "Recording not found on master"), ct);
                return;
            }
            response.EnsureSuccessStatusCode();

            await using (var fileStream = new FileStream(downloadPath, FileMode.Create))
            await using (var responseStream = await response.Content.ReadAsStreamAsync(ct))
                await responseStream.CopyToAsync(fileStream, ct);

            // Extract zip
            Directory.CreateDirectory(extractDir);
            ZipFile.ExtractToDirectory(downloadPath, extractDir, overwriteFiles: true);
            File.Delete(downloadPath);

            // Compute size
            var extractedSize = ComputeDirectorySize(extractDir);
            await _db.GetOrCreateExtractedRecordingAsync(sessionId, logicalNodeId, extractDir, extractedSize, ct);

            await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Complete", null), ct);
            _log.LogInformation("DownloadRecording complete: session={S} ln={L}", sessionId, logicalNodeId);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _log.LogError(ex, "DownloadRecording failed for session={S} ln={L}", sessionId, logicalNodeId);
            try { if (File.Exists(downloadPath)) File.Delete(downloadPath); } catch { }
            await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Failed", ex.Message), ct);
        }
    }

    public async Task HandleEvictSessionAsync(Command cmd, CancellationToken ct)
    {
        var sessionId = cmd.SessionId ?? throw new InvalidOperationException("SessionId missing");

        _log.LogInformation("EvictSession: session={S}", sessionId);
        await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Received", null), ct);

        var cacheRoot = GetCacheRoot();
        var sessionDir = Path.Combine(cacheRoot, sessionId);

        // Get all extracted recordings for this session
        var allExtracted = await _db.GetAllExtractedRecordingsAsync(ct);
        var sessionItems = allExtracted.Where(r => r.SessionId == sessionId).ToList();

        foreach (var item in sessionItems)
        {
            try
            {
                if (Directory.Exists(item.LocalPath))
                    Directory.Delete(item.LocalPath, recursive: true);
                await _db.DeleteExtractedRecordingAsync(item.SessionId, item.LogicalNodeId, ct);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to evict session={S} ln={L}", item.SessionId, item.LogicalNodeId);
            }
        }

        // Remove empty session directory
        try
        {
            if (Directory.Exists(sessionDir) && !Directory.EnumerateFileSystemEntries(sessionDir).Any())
                Directory.Delete(sessionDir);
        }
        catch { }

        await _hub.AckCommandAsync(new CommandAck(cmd.CommandId, "Complete", null), ct);
    }

    /// <summary>Recover Uploading jobs on agent startup by resuming from where they left off.</summary>
    public async Task RecoverRecordingJobsAsync(CancellationToken ct)
    {
        var inProgress = await _uploadRepo.GetJobsInStateAsync("Uploading", ct);
        _log.LogInformation("Recovering {N} in-progress recording upload jobs", inProgress.Count);

        foreach (var job in inProgress)
        {
            _ = Task.Run(async () =>
            {
                try { await _uploader.UploadAsync(job, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.LogError(ex, "Recovery upload failed for session={S} ln={L}",
                        job.SessionId, job.LogicalNodeId);
                }
            }, ct);
        }
    }

    private string GetCacheRoot()
    {
        var dataRoot  = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        return _config["Recordings:CacheRoot"] is { Length: > 0 } cr
            ? cr : Path.Combine(dataRoot, "recordings");
    }

    private static long ComputeDirectorySize(string dirPath)
    {
        if (!Directory.Exists(dirPath)) return 0;
        return Directory.EnumerateFiles(dirPath, "*", SearchOption.AllDirectories)
            .Sum(f => { try { return new FileInfo(f).Length; } catch { return 0L; } });
    }
}
