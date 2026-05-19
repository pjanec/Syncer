namespace SyncSystem.Agent;

public sealed class RecordingGarbageCollector : BackgroundService
{
    private readonly AgentDb _db;
    private readonly IConfiguration _config;
    private readonly ILogger<RecordingGarbageCollector> _log;

    private static readonly TimeSpan GcInterval = TimeSpan.FromMinutes(30);

    public RecordingGarbageCollector(
        AgentDb db,
        IConfiguration config,
        ILogger<RecordingGarbageCollector> log)
    {
        _db     = db;
        _config = config;
        _log    = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!IsGcEnabled()) return;

        // Allow DB initialization (SyncAgentWorker.ExecuteAsync) to complete before first run
        try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunGcAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogError(ex, "Recording GC error"); }

            try { await Task.Delay(GcInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    public async Task RunGcAsync(CancellationToken ct)
    {
        await SweepTrashAsync(ct);
        await EvictLruUntilOkAsync(ct);
    }

    private async Task EvictLruUntilOkAsync(CancellationToken ct)
    {
        var maxCacheGb         = _config.GetValue<double>("Recordings:MaxCacheGB", 50.0);
        var watermarkPct       = _config.GetValue<double>("Recordings:WatermarkPercent", 90.0);
        var minAgeMinutes      = _config.GetValue<int>("Recordings:MinRecordingAgeMinutes", 30);
        var keepLastN          = _config.GetValue<int>("Recordings:KeepLastNSessions", 20);

        var cacheRoot = GetCacheRoot();
        var trashRoot = Path.Combine(cacheRoot, "_trash");
        Directory.CreateDirectory(trashRoot);

        var rows = await _db.GetAllExtractedRecordingsAsync(ct);
        if (rows.Count <= keepLastN) return;

        var targetMaxBytes = (long)(maxCacheGb * 1024 * 1024 * 1024 * (watermarkPct / 100.0));
        var totalBytes     = rows.Sum(r => r.SizeBytes);

        var minAge = TimeSpan.FromMinutes(minAgeMinutes);
        var now    = DateTimeOffset.UtcNow;

        // Evict oldest first, skip if active reads or too young, or within keepLastN
        var candidates = rows
            .OrderBy(r => r.LastAccessedAt)
            .Take(Math.Max(0, rows.Count - keepLastN))
            .ToList();

        foreach (var row in candidates)
        {
            if (totalBytes <= targetMaxBytes) break;
            if (row.ActiveReads > 0) continue;
            if ((now - row.LastAccessedAt) < minAge) continue;

            var trashDest = Path.Combine(trashRoot,
                $"{now:yyyyMMdd_HHmmss}_{row.SessionId}_{row.LogicalNodeId}");
            try
            {
                if (Directory.Exists(row.LocalPath))
                    Directory.Move(row.LocalPath, trashDest);
                await _db.DeleteExtractedRecordingAsync(row.SessionId, row.LogicalNodeId, ct);
                totalBytes -= row.SizeBytes;
                _log.LogInformation("GC evicted session={S} ln={L} size={B}",
                    row.SessionId, row.LogicalNodeId, row.SizeBytes);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "GC failed to evict session={S} ln={L}", row.SessionId, row.LogicalNodeId);
            }
        }
    }

    private async Task SweepTrashAsync(CancellationToken ct)
    {
        var trashRetentionHours = _config.GetValue<int>("Recordings:TrashRetentionHours", 24);
        var cacheRoot = GetCacheRoot();
        var trashRoot = Path.Combine(cacheRoot, "_trash");
        if (!Directory.Exists(trashRoot)) return;

        var cutoff = DateTimeOffset.UtcNow - TimeSpan.FromHours(trashRetentionHours);

        foreach (var dir in Directory.GetDirectories(trashRoot))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var created = Directory.GetCreationTimeUtc(dir);
                if (new DateTimeOffset(created, TimeSpan.Zero) < cutoff)
                {
                    Directory.Delete(dir, recursive: true);
                    _log.LogInformation("GC swept trash dir {Dir}", dir);
                }
            }
            catch (Exception ex) { _log.LogWarning(ex, "GC trash sweep error for {Dir}", dir); }
        }
        await Task.CompletedTask;
    }

    private bool IsGcEnabled() => _config.GetValue<bool>("Recordings:GcEnabled", true);

    private string GetCacheRoot()
    {
        var dataRoot = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        return _config["Recordings:CacheRoot"] is { Length: > 0 } cr
            ? cr : Path.Combine(dataRoot, "recordings");
    }
}
