using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using SyncSystem.Manifest;

namespace SyncSystem.Cache;

// ── IBundleSource ─────────────────────────────────────────────────────────────

public interface IBundleSource
{
    string UpstreamKind { get; }
    Task CopyManifestAsync(string bundleId, string version, string dstPath, CancellationToken ct);
    Task CopyArchiveAsync(string bundleId, string version, string archiveName, string dstPath,
                          IProgress<long>? progress, CancellationToken ct);
    Task CopyRawAsync(string bundleId, string version, string fileName, string dstPath,
                      IProgress<long>? progress, CancellationToken ct);
}

// ── Cache Options ─────────────────────────────────────────────────────────────

public sealed class CacheOptions
{
    public string Root                { get; init; } = Path.Combine("C:", "ProgramData", "SyncSystem", "cache");
    public int    MaxConcurrentFills  { get; init; } = 4;
    public int    FillBufferSizeBytes { get; init; } = 4 * 1024 * 1024;
    public int    MaxFillRetries      { get; init; } = 3;
    public int    TrashRetentionHours { get; init; } = 24;
    /// <summary>Phase 5 name for test-only upstream read delay.</summary>
    public int    UpstreamReadDelayMs { get; set; } = 0;
    /// <summary>Phase 4 legacy alias for <see cref="UpstreamReadDelayMs"/>.</summary>
    public int    NasReadDelayMs      { get; set; } = 0;
    // Phase 5 GC
    /// <summary>Maximum cache size in GB. 0 = unlimited.</summary>
    public double MaxCacheGB           { get; init; } = 0;
    /// <summary>Eviction starts when cache exceeds MaxCacheGB * WatermarkPercent / 100.</summary>
    public int    WatermarkPercent     { get; init; } = 90;
    /// <summary>Entries younger than this (in minutes) are protected from LRU eviction.</summary>
    public int    MinCacheAgeMinutes   { get; init; } = 30;
    /// <summary>How often the trash sweep + GC check runs (seconds).</summary>
    public int    TrashSweepIntervalSeconds { get; init; } = 60;
    /// <summary>Enable GC. Default true in Phase 11+; master cache GC is now on by default.</summary>
    public bool   GcEnabled            { get; init; } = true;
}

// ── Cache Entry ───────────────────────────────────────────────────────────────

public enum CacheFillState { NotCached, Filling, Cached, Failed }

public sealed record CacheEntry(
    string          BundleId,
    string          Version,
    CacheFillState  State,
    long?           BytesTotal,
    long            BytesPulled,
    DateTimeOffset? StartedAt,
    DateTimeOffset? CompletedAt,
    int             FailedAttempts,
    int             UpstreamReadCount,
    string          UpstreamKind,
    int             ActiveReads    = 0,
    DateTimeOffset? LastAccessedAt = null);

// ── Interface ─────────────────────────────────────────────────────────────────

public interface ICacheCoordinator
{
    void Initialize();
    Task<string> EnsureCachedAsync(string bundleId, string version, CancellationToken ct);
    CacheEntry? Get(string bundleId, string version);
    IReadOnlyList<CacheEntry> ListEntries();
    Task EvictAsync(string bundleId, string version, CancellationToken ct);
    void BeginRead(string bundleId, string version);
    void EndRead(string bundleId, string version);
    Task EvictIfOversizedAsync(CancellationToken ct);
}

// ── Internal Handle ───────────────────────────────────────────────────────────

internal sealed class CacheEntryHandle
{
    public string          BundleId          { get; }
    public string          Version           { get; }
    public CacheFillState  State             { get; set; } = CacheFillState.NotCached;
    public Task<string>?   FillTask          { get; set; }
    public long?           BytesTotal        { get; set; }
    public long            BytesPulled       { get; set; }
    public DateTimeOffset? StartedAt         { get; set; }
    public DateTimeOffset? CompletedAt       { get; set; }
    public string?         CachedDirectory   { get; set; }
    public int             FailedAttempts    { get; set; }
    public int             UpstreamReadCount { get; set; }
    public string          UpstreamKind      { get; set; } = "";
    public SemaphoreSlim   Lock              { get; } = new(1, 1);
    // Phase 5 GC tracking — use a backing field for Interlocked operations
    internal int _activeReads;
    public int             ActiveReads
    {
        get => _activeReads;
        set => _activeReads = value;
    }
    public DateTimeOffset? LastAccessedAt    { get; set; }

    public CacheEntryHandle(string bundleId, string version)
    {
        BundleId = bundleId;
        Version  = version;
    }

    public CacheEntry ToSnapshot() => new(
        BundleId, Version, State, BytesTotal, BytesPulled, StartedAt, CompletedAt, FailedAttempts,
        UpstreamReadCount, UpstreamKind, ActiveReads, LastAccessedAt);
}

// Sidecar model (both .upstream-reads.json and legacy .nas-reads.json)
file sealed class UpstreamReadsSidecar
{
    [JsonPropertyName("upstreamKind")]
    public string UpstreamKind { get; init; } = "Nas";

    [JsonPropertyName("upstreamReadCount")]
    public int UpstreamReadCount { get; init; }
}

// ── CacheCoordinator ──────────────────────────────────────────────────────────

public sealed class CacheCoordinator : ICacheCoordinator
{
    private readonly IBundleSource _source;
    private readonly CacheOptions  _opts;
    private readonly TimeProvider  _time;
    private readonly SemaphoreSlim _fillSlots;
    private readonly ConcurrentDictionary<(string, string), CacheEntryHandle> _entries = new();
    private readonly ILogger<CacheCoordinator> _log;

    private static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.Zero,
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(30),
        TimeSpan.FromMinutes(5),
    ];

    private static readonly JsonSerializerOptions _sidecarJsonOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false,
    };

    public CacheCoordinator(
        IBundleSource source,
        CacheOptions  opts,
        TimeProvider  time,
        ILogger<CacheCoordinator> log)
    {
        _source    = source;
        _opts      = opts;
        _time      = time;
        _log       = log;
        _fillSlots = new SemaphoreSlim(
            Math.Max(1, opts.MaxConcurrentFills),
            Math.Max(1, opts.MaxConcurrentFills));
    }

    public void Initialize()
    {
        var cacheRoot  = _opts.Root;
        var bundlesDir = Path.Combine(cacheRoot, "bundles");
        var fillDir    = Path.Combine(cacheRoot, "_fill");
        var trashDir   = Path.Combine(cacheRoot, "_trash");

        Directory.CreateDirectory(cacheRoot);

        if (Directory.Exists(bundlesDir))
        {
            foreach (var bundleDir in Directory.GetDirectories(bundlesDir))
            {
                var bundleId = Path.GetFileName(bundleDir);
                foreach (var versionDir in Directory.GetDirectories(bundleDir))
                {
                    var version = Path.GetFileName(versionDir);
                    var handle  = GetOrCreateHandle(bundleId, version);
                    handle.State           = CacheFillState.Cached;
                    handle.CachedDirectory = versionDir;

                    // Try new sidecar first, then legacy
                    var newSidecar    = Path.Combine(versionDir, ".upstream-reads.json");
                    var legacySidecar = Path.Combine(versionDir, ".nas-reads.json");
                    var sidecarPath   = File.Exists(newSidecar) ? newSidecar
                                      : File.Exists(legacySidecar) ? legacySidecar : null;

                    if (sidecarPath is not null)
                    {
                        try
                        {
                            var txt = File.ReadAllText(sidecarPath);
                            var sc  = JsonSerializer.Deserialize<UpstreamReadsSidecar>(txt, _sidecarJsonOpts);
                            handle.UpstreamReadCount = sc?.UpstreamReadCount ?? 1;
                            handle.UpstreamKind      = sc?.UpstreamKind ?? "Nas";
                        }
                        catch { handle.UpstreamReadCount = 1; handle.UpstreamKind = "Nas"; }
                    }

                    _log.LogInformation("Cache restored: {BundleId}@{Version}", bundleId, version);
                }
            }
        }

        if (Directory.Exists(fillDir))
        {
            try
            {
                Directory.Delete(fillDir, recursive: true);
                _log.LogInformation("Cache: cleaned up _fill directory");
            }
            catch (Exception ex) { _log.LogWarning(ex, "Cache: failed to clean _fill"); }
        }

        if (Directory.Exists(trashDir))
        {
            var cutoff = _time.GetUtcNow().AddHours(-_opts.TrashRetentionHours);
            foreach (var entry in Directory.GetDirectories(trashDir))
            {
                var name    = Path.GetFileName(entry);
                var dashIdx = name.IndexOf('-');
                if (dashIdx > 0 && long.TryParse(name[..dashIdx], out var ticks))
                {
                    var createdAt = new DateTimeOffset(ticks, TimeSpan.Zero);
                    if (createdAt < cutoff)
                    {
                        try { Directory.Delete(entry, recursive: true); }
                        catch { /* best effort */ }
                    }
                }
            }
        }
    }

    public async Task<string> EnsureCachedAsync(string bundleId, string version, CancellationToken ct)
    {
        var handle = GetOrCreateHandle(bundleId, version);

        await handle.Lock.WaitAsync(ct);
        Task<string> taskToAwait;
        try
        {
            if (handle.State == CacheFillState.Cached)
                return handle.CachedDirectory!;

            if (handle.State == CacheFillState.Filling)
            {
                taskToAwait = handle.FillTask!;
            }
            else
            {
                handle.State       = CacheFillState.Filling;
                handle.StartedAt   = _time.GetUtcNow();
                handle.BytesPulled = 0;
                var tcs         = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                handle.FillTask = tcs.Task;
                taskToAwait     = tcs.Task;

                _ = Task.Run(() => ExecuteFillAsync(handle, tcs, CancellationToken.None));
            }
        }
        finally
        {
            handle.Lock.Release();
        }

        return await taskToAwait;
    }

    public CacheEntry? Get(string bundleId, string version)
    {
        if (_entries.TryGetValue((bundleId, version), out var h))
            return h.ToSnapshot();
        return null;
    }

    public IReadOnlyList<CacheEntry> ListEntries() =>
        _entries.Values.Select(h => h.ToSnapshot()).ToList();

    public async Task EvictAsync(string bundleId, string version, CancellationToken ct)
    {
        var handle = GetOrCreateHandle(bundleId, version);

        await handle.Lock.WaitAsync(ct);
        try
        {
            if (handle.State != CacheFillState.Cached) return;

            var bundleDir = Path.Combine(_opts.Root, "bundles", bundleId, version);
            if (Directory.Exists(bundleDir))
            {
                var trashDir  = Path.Combine(_opts.Root, "_trash");
                Directory.CreateDirectory(trashDir);
                var ts        = _time.GetUtcNow().Ticks;
                var trashPath = Path.Combine(trashDir, $"{ts}-{bundleId}-{version}");
                Directory.Move(bundleDir, trashPath);
                _log.LogInformation("Cache evicted {BundleId}@{Version} → {TrashPath}", bundleId, version, trashPath);
            }

            handle.State           = CacheFillState.NotCached;
            handle.CachedDirectory = null;
            handle.FillTask        = null;
        }
        finally
        {
            handle.Lock.Release();
        }
    }

    private CacheEntryHandle GetOrCreateHandle(string bundleId, string version)
        => _entries.GetOrAdd((bundleId, version), _ => new CacheEntryHandle(bundleId, version));

    // ── Phase 5: ActiveReads tracking ────────────────────────────────────────

    public void BeginRead(string bundleId, string version)
    {
        if (_entries.TryGetValue((bundleId, version), out var h))
        {
            Interlocked.Increment(ref h._activeReads);
            h.LastAccessedAt = _time.GetUtcNow();
        }
    }

    public void EndRead(string bundleId, string version)
    {
        if (_entries.TryGetValue((bundleId, version), out var h))
            Interlocked.Decrement(ref h._activeReads);
    }

    // ── Phase 5: Disk-Watermark LRU GC ───────────────────────────────────────

    public async Task EvictIfOversizedAsync(CancellationToken ct)
    {
        if (!_opts.GcEnabled || _opts.MaxCacheGB <= 0) return;

        var maxBytes     = (long)(_opts.MaxCacheGB * 1024 * 1024 * 1024);
        var watermark    = (long)(maxBytes * _opts.WatermarkPercent / 100.0);
        var minAge       = TimeSpan.FromMinutes(_opts.MinCacheAgeMinutes);
        var now          = _time.GetUtcNow();

        var cached = _entries.Values
            .Where(h => h.State == CacheFillState.Cached && h.CachedDirectory is not null)
            .OrderBy(h => h.LastAccessedAt ?? h.CompletedAt ?? DateTimeOffset.MinValue)
            .ToList();

        long totalBytes = 0;
        foreach (var h in cached)
        {
            totalBytes += ComputeDirectorySizeBytes(h.CachedDirectory!);
        }

        if (totalBytes <= watermark) return;

        _log.LogInformation("Cache GC: {TotalMb:F1} MB > watermark {WatermarkMb:F1} MB — evicting LRU entries",
            totalBytes / 1048576.0, watermark / 1048576.0);

        foreach (var h in cached)
        {
            ct.ThrowIfCancellationRequested();
            if (totalBytes <= watermark) break;
            if (h.ActiveReads > 0) continue;

            var accessed = h.LastAccessedAt ?? h.CompletedAt;
            if (accessed.HasValue && now - accessed.Value < minAge) continue;

            var entryBytes = ComputeDirectorySizeBytes(h.CachedDirectory!);
            await EvictAsync(h.BundleId, h.Version, ct);
            totalBytes -= entryBytes;
        }
    }

    private static long ComputeDirectorySizeBytes(string dir)
    {
        if (!Directory.Exists(dir)) return 0;
        try
        {
            return new DirectoryInfo(dir)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
        }
        catch { return 0; }
    }

    private async Task ExecuteFillAsync(
        CacheEntryHandle handle,
        TaskCompletionSource<string> tcs,
        CancellationToken ct)
    {
        await _fillSlots.WaitAsync(ct);
        var fillDir  = Path.Combine(_opts.Root, "_fill",   handle.BundleId, handle.Version);
        var finalDir = Path.Combine(_opts.Root, "bundles", handle.BundleId, handle.Version);

        try
        {
#if TESTING_ENABLED
            var delayMs = _opts.UpstreamReadDelayMs > 0 ? _opts.UpstreamReadDelayMs : _opts.NasReadDelayMs;
            if (delayMs > 0)
                await Task.Delay(delayMs, ct);
#endif

            if (Directory.Exists(fillDir)) Directory.Delete(fillDir, recursive: true);
            Directory.CreateDirectory(fillDir);

            // Copy manifest.json
            var fillManifest = Path.Combine(fillDir, "manifest.json");
            await _source.CopyManifestAsync(handle.BundleId, handle.Version, fillManifest, ct);

            // Parse manifest
            var manifest = ManifestSerializer.Deserialize(await File.ReadAllBytesAsync(fillManifest, ct));

            // Copy payload
            if (manifest.Container == ContainerKind.Zip)
            {
                var archiveName = manifest.Archive!.Name;
                var fillArchive = Path.Combine(fillDir, archiveName);

                handle.BytesTotal = manifest.Archive.Size;

                await _source.CopyArchiveAsync(handle.BundleId, handle.Version, archiveName, fillArchive,
                    new Progress<long>(pulled => handle.BytesPulled = pulled), ct);

                var actualHash = await ComputeFileSha256Async(fillArchive, ct);
                if (!string.Equals(actualHash, manifest.Archive.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(
                        $"Upstream zip hash mismatch {handle.BundleId}@{handle.Version}: " +
                        $"expected {manifest.Archive.Sha256}, got {actualHash}");
            }
            else
            {
                var rawName = manifest.File!.Name;
                var fillRaw = Path.Combine(fillDir, rawName);

                handle.BytesTotal = manifest.File.Size;

                await _source.CopyRawAsync(handle.BundleId, handle.Version, rawName, fillRaw,
                    new Progress<long>(pulled => handle.BytesPulled = pulled), ct);
            }

            // Write .upstream-reads.json sidecar
            var sidecar = new UpstreamReadsSidecar
            {
                UpstreamKind      = _source.UpstreamKind,
                UpstreamReadCount = 1,
            };
            await File.WriteAllTextAsync(
                Path.Combine(fillDir, ".upstream-reads.json"),
                JsonSerializer.Serialize(sidecar, _sidecarJsonOpts), ct);

            // Atomic rename _fill/{...}/ → bundles/{...}/
            Directory.CreateDirectory(Path.GetDirectoryName(finalDir)!);
            if (Directory.Exists(finalDir)) Directory.Delete(finalDir, recursive: true);
            Directory.Move(fillDir, finalDir);

            await handle.Lock.WaitAsync(CancellationToken.None);
            try
            {
                handle.UpstreamReadCount = 1;
                handle.UpstreamKind      = _source.UpstreamKind;
                handle.State             = CacheFillState.Cached;
                handle.CachedDirectory   = finalDir;
                handle.CompletedAt       = _time.GetUtcNow();
            }
            finally { handle.Lock.Release(); }

            _log.LogInformation("Cache fill complete: {BundleId}@{Version}", handle.BundleId, handle.Version);
            tcs.TrySetResult(finalDir);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Cache fill failed: {BundleId}@{Version}", handle.BundleId, handle.Version);

            try { if (Directory.Exists(fillDir)) Directory.Delete(fillDir, recursive: true); }
            catch { /* best effort */ }

            await handle.Lock.WaitAsync(CancellationToken.None);
            int attempt;
            try
            {
                handle.FailedAttempts++;
                handle.State    = CacheFillState.Failed;
                handle.FillTask = null;
                attempt         = handle.FailedAttempts;
            }
            finally { handle.Lock.Release(); }

            if (attempt < _opts.MaxFillRetries)
            {
                var delay = attempt < RetryDelays.Length ? RetryDelays[attempt] : RetryDelays[^1];
                _log.LogInformation("Cache: retry #{N} for {BundleId}@{Version} in {Delay}",
                    attempt + 1, handle.BundleId, handle.Version, delay);
                _ = Task.Run(async () =>
                {
                    await Task.Delay(delay, CancellationToken.None);
                    await ResetToNotCachedIfFailedAsync(handle);
                });
            }

            tcs.TrySetException(ex);
        }
        finally
        {
            _fillSlots.Release();
        }
    }

    private async Task ResetToNotCachedIfFailedAsync(CacheEntryHandle handle)
    {
        await handle.Lock.WaitAsync(CancellationToken.None);
        try
        {
            if (handle.State == CacheFillState.Failed)
                handle.State = CacheFillState.NotCached;
        }
        finally { handle.Lock.Release(); }
    }

    internal static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        using var sha     = SHA256.Create();
        const int bufSz   = 4 * 1024 * 1024;
        await using var f = new FileStream(filePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, bufSz, useAsync: true);
        var hash = await sha.ComputeHashAsync(f, ct);
        return HashFormat.Format(hash);
    }
}
