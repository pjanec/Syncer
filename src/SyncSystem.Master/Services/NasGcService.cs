using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

/// <summary>
/// Executes NAS-tier garbage collection: evicts excess versions and orphans.
/// </summary>
public interface INasGcExecutor
{
    /// <summary>
    /// Builds the NAS GC plan for all bundles (dry-run, no mutations).
    /// Safety floor: any version referenced by a non-terminal intent is protected.
    /// </summary>
    Task<NasGcPlan> BuildPlanAsync(int keepLastN, int extraForRequiredForSession, CancellationToken ct);

    /// <summary>Executes an already-built NAS plan.</summary>
    Task<NasGcPlan> ExecutePlanAsync(NasGcPlan plan, int trashRetentionHours, CancellationToken ct);

    /// <summary>Scans NAS _staging and _fill directories for orphaned staging entries.</summary>
    Task<int> SweepStagingOrphansAsync(int olderThanHours, CancellationToken ct);
}

public sealed class NasGcService : INasGcExecutor
{
    private readonly INasReader _nas;
    private readonly IBundleRegistry _bundles;
    private readonly IIntentRepository _intents;
    private readonly IFleetState _fleet;
    private readonly IPublishedVersionStore _versions;
    private readonly ILogger<NasGcService> _log;

    public NasGcService(
        INasReader nas,
        IBundleRegistry bundles,
        IIntentRepository intents,
        IFleetState fleet,
        IPublishedVersionStore versions,
        ILogger<NasGcService> log)
    {
        _nas = nas;
        _bundles = bundles;
        _intents = intents;
        _fleet = fleet;
        _versions = versions;
        _log = log;
    }

    public async Task<NasGcPlan> BuildPlanAsync(int keepLastN, int extraForRequiredForSession, CancellationToken ct)
    {
        var plan = new NasGcPlan();

        // Build safety floor: all versions referenced by non-terminal intents
        var allIntents = _intents.GetAll();
        var terminalStates = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Complete", "Failed", "Cancelled", "Rollback" };
        var protectedVersions = new HashSet<(string BundleId, string Version)>(
            allIntents
                .Where(i => !terminalStates.Contains(i.State) && !string.IsNullOrEmpty(i.BundleId) && !string.IsNullOrEmpty(i.Version))
                .Select(i => (i.BundleId, i.Version)));

        // Also protect all active versions reported by fleet agents
        var snapshot = _fleet.GetFleetSnapshot();
        foreach (var agent in snapshot.Agents)
        {
            foreach (var (bundleId, bs) in agent.Bundles)
            {
                if (bs.State == "Active" && bs.Version is not null)
                    protectedVersions.Add((bundleId, bs.Version));
            }
        }

        var bundleDefs = await _bundles.ListAsync(ct);

        foreach (var def in bundleDefs)
        {
            ct.ThrowIfCancellationRequested();
            var versionsOnDisk = _nas.ListVersionsOnDisk(def.BundleId);
            if (versionsOnDisk.Count == 0) continue;

            // Determine keep count: bump by extra if RequiredForSession
            var keep = keepLastN + (def.RequiredForSession ? extraForRequiredForSession : 0);
            keep = Math.Max(1, keep);

            // Get published version order (newest first)
            var published = await _versions.GetVersionsAsync(def.BundleId, ct);
            var orderedPublished = published
                .OrderByDescending(v => v.PublishedAt)
                .Select(v => v.Version)
                .ToList();

            // Versions on disk that are NOT in publish order are orphans (no manifest)
            var publishedSet = new HashSet<string>(orderedPublished, StringComparer.OrdinalIgnoreCase);
            var versionsOnDiskSet = new HashSet<string>(versionsOnDisk, StringComparer.OrdinalIgnoreCase);

            // Identify versions to evict: all published-and-on-disk beyond keepLastN
            var toEvict = orderedPublished
                .Skip(keep)
                .Where(v => versionsOnDiskSet.Contains(v))
                .ToList();

            // Also identify orphans: on disk but not in publish list
            var orphans = versionsOnDisk
                .Where(v => !publishedSet.Contains(v))
                .ToList();

            foreach (var ver in toEvict)
            {
                if (protectedVersions.Contains((def.BundleId, ver)))
                {
                    _log.LogDebug("NAS GC: skipping protected version {BundleId}@{Version}", def.BundleId, ver);
                    continue;
                }

                var size = _nas.ComputeVersionSize(def.BundleId, ver);
                plan.Evictions.Add(new NasVersionEvict
                {
                    BundleId = def.BundleId,
                    Version = ver,
                    SizeBytes = size,
                    Reason = "excess_versions",
                });
                plan.TotalBytesReclaimed += size;
            }

            foreach (var orphan in orphans)
            {
                if (protectedVersions.Contains((def.BundleId, orphan))) continue;
                var size = _nas.ComputeVersionSize(def.BundleId, orphan);
                plan.OrphanEvictions.Add(new NasOrphanEvict
                {
                    Path = Path.Combine(_nas.NasRoot, "bundles", def.BundleId, "versions", orphan),
                    SizeBytes = size,
                    Reason = "orphan_not_published",
                });
                plan.TotalBytesReclaimed += size;
            }
        }

        return plan;
    }

    public async Task<NasGcPlan> ExecutePlanAsync(NasGcPlan plan, int trashRetentionHours, CancellationToken ct)
    {
        var nasRoot = _nas.NasRoot;
        var trashDir = Path.Combine(nasRoot, "bundles", "_trash");

        foreach (var evict in plan.Evictions)
        {
            ct.ThrowIfCancellationRequested();
            var versDir = Path.Combine(nasRoot, "bundles", evict.BundleId, "versions", evict.Version);
            if (!Directory.Exists(versDir))
            {
                _log.LogDebug("NAS GC: version dir not found (already gone?): {Path}", versDir);
                continue;
            }
            try
            {
                Directory.CreateDirectory(trashDir);
                var ts = DateTimeOffset.UtcNow.Ticks;
                var trashPath = Path.Combine(trashDir, $"{ts}-{evict.BundleId}-{evict.Version}");
                Directory.Move(versDir, trashPath);
                _log.LogInformation("NAS GC: evicted {BundleId}@{Version} → {Trash}", evict.BundleId, evict.Version, trashPath);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "NAS GC: failed to evict {BundleId}@{Version}", evict.BundleId, evict.Version);
            }
        }

        foreach (var orphan in plan.OrphanEvictions)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(orphan.Path))
            {
                _log.LogDebug("NAS GC orphan: path not found (already gone?): {Path}", orphan.Path);
                continue;
            }
            try
            {
                Directory.CreateDirectory(trashDir);
                var ts = DateTimeOffset.UtcNow.Ticks;
                var trashPath = Path.Combine(trashDir, $"{ts}-orphan-{Path.GetFileName(orphan.Path)}");
                Directory.Move(orphan.Path, trashPath);
                _log.LogInformation("NAS GC: moved orphan {Path} → {Trash}", orphan.Path, trashPath);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "NAS GC: failed to move orphan {Path}", orphan.Path);
            }
        }

        // Also purge old NAS trash entries older than trashRetentionHours
        await PurgeOldNasTrashAsync(trashDir, trashRetentionHours, ct);

        return plan;
    }

    public Task<int> SweepStagingOrphansAsync(int olderThanHours, CancellationToken ct)
    {
        var nasRoot = _nas.NasRoot;
        var stagingDir = Path.Combine(nasRoot, "recordings", "_staging");
        var fillDir    = Path.Combine(nasRoot, "bundles", "_fill");

        int removed = 0;
        var cutoff = DateTimeOffset.UtcNow.AddHours(-olderThanHours);

        foreach (var dir in new[] { stagingDir, fillDir })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var sub in Directory.GetDirectories(dir))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var di = new DirectoryInfo(sub);
                    if (di.LastWriteTimeUtc < cutoff.UtcDateTime)
                    {
                        Directory.Delete(sub, recursive: true);
                        _log.LogInformation("NAS GC: removed staging orphan {Path}", sub);
                        removed++;
                    }
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "NAS GC: failed to sweep staging orphan {Path}", sub);
                }
            }
        }

        return Task.FromResult(removed);
    }

    private Task PurgeOldNasTrashAsync(string trashDir, int retentionHours, CancellationToken ct)
    {
        if (!Directory.Exists(trashDir)) return Task.CompletedTask;
        var cutoff = DateTimeOffset.UtcNow.AddHours(-retentionHours).Ticks;

        foreach (var entry in Directory.GetDirectories(trashDir))
        {
            ct.ThrowIfCancellationRequested();
            var name = Path.GetFileName(entry);
            var dashIdx = name.IndexOf('-');
            if (dashIdx > 0 && long.TryParse(name[..dashIdx], out var ticks) && ticks < cutoff)
            {
                try
                {
                    Directory.Delete(entry, recursive: true);
                    _log.LogInformation("NAS GC trash purge: removed {Entry}", entry);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "NAS GC trash purge: failed {Entry}", entry);
                }
            }
        }

        return Task.CompletedTask;
    }
}
