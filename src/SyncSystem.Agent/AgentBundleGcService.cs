namespace SyncSystem.Agent;

/// <summary>
/// Continuous background service that keeps agent-local bundle versions pruned.
/// LRU eviction: keeps the active version plus the N newest, deletes older installed versions.
/// Runs periodically and also on demand (triggered by RunGarbageCollection command).
/// </summary>
public sealed class AgentBundleGcService : BackgroundService
{
    private readonly AgentDb _db;
    private readonly IConfiguration _config;
    private readonly ILogger<AgentBundleGcService> _log;
    private readonly SemaphoreSlim _gcLock = new(1, 1);

    public AgentBundleGcService(AgentDb db, IConfiguration config, ILogger<AgentBundleGcService> log)
    {
        _db = db;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Wait a moment for the agent to fully start up
        await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);

        var pollIntervalSeconds = _config.GetValue<int>("AgentGc:PollIntervalSeconds", 300);
        if (pollIntervalSeconds <= 0) pollIntervalSeconds = 300;

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(pollIntervalSeconds));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            await RunGcAsync(stoppingToken);
        }
    }

    /// <summary>
    /// Runs one GC cycle. Safe to call concurrently — uses a semaphore to serialize runs.
    /// </summary>
    public async Task RunGcAsync(CancellationToken ct)
    {
        if (!await _gcLock.WaitAsync(0, ct))
        {
            _log.LogDebug("AgentBundleGc: another GC cycle is already running, skipping");
            return;
        }
        try
        {
            await RunGcCoreAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "AgentBundleGc: error during GC cycle");
        }
        finally
        {
            _gcLock.Release();
        }
    }

    private async Task RunGcCoreAsync(CancellationToken ct)
    {
        var keepLastN = _config.GetValue<int>("AgentGc:KeepLastN", 2);
        if (keepLastN < 1) keepLastN = 1;

        var dataRoot = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;

        // Get all bundle states to know the active version per bundle
        var allStates = await _db.GetAllBundleStatesAsync(ct);
        var activeVersionByBundle = allStates
            .Where(s => s.ActiveVersion is not null)
            .ToDictionary(s => s.BundleId, s => s.ActiveVersion!, StringComparer.OrdinalIgnoreCase);

        // Get all installed versions, grouped by bundle
        var allInstalled = await _db.GetAllInstalledVersionsAsync(ct);
        var byBundle = allInstalled
            .GroupBy(v => v.BundleId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.InstalledAt).ToList());

        foreach (var (bundleId, versions) in byBundle)
        {
            ct.ThrowIfCancellationRequested();
            var activeVersion = activeVersionByBundle.GetValueOrDefault(bundleId);

            // Keep: active version (always) + the N newest installed versions
            var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (activeVersion is not null) keep.Add(activeVersion);
            foreach (var v in versions.Take(keepLastN)) keep.Add(v.Version);

            // Evict the rest
            foreach (var installed in versions)
            {
                if (keep.Contains(installed.Version)) continue;
                ct.ThrowIfCancellationRequested();

                _log.LogInformation("AgentBundleGc: evicting {BundleId}@{Version}", bundleId, installed.Version);
                await EvictVersionAsync(bundleId, installed.Version, dataRoot, ct);
            }
        }
    }

    private async Task EvictVersionAsync(string bundleId, string version, string dataRoot, CancellationToken ct)
    {
        // Delete the on-disk directory first
        var versionDir = Path.Combine(dataRoot, "versions", bundleId, version);
        if (Directory.Exists(versionDir))
        {
            try
            {
                Directory.Delete(versionDir, recursive: true);
                _log.LogDebug("AgentBundleGc: deleted directory {Dir}", versionDir);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "AgentBundleGc: failed to delete directory {Dir}", versionDir);
                return; // Don't clean DB if directory deletion failed
            }
        }

        // Remove DB records
        await _db.DeleteInstalledVersionAsync(bundleId, version, ct);
        var chunkRowsDeleted = await _db.DeleteChunkStateRowsAsync(bundleId, version, ct);
        _log.LogInformation("AgentBundleGc: cleaned {BundleId}@{Version} ({Chunks} chunk rows removed)", bundleId, version, chunkRowsDeleted);
    }
}
