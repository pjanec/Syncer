using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace SyncSystem.Master.Services;

/// <summary>
/// On startup: removes stale chunk-staging directories for sessions that have already
/// been completed or deleted, and sweeps the master-side trash folder.
/// </summary>
public sealed class RecordingStartupCleaner : IHostedService
{
    private readonly string _nasRoot;
    private readonly double _trashRetentionHours;
    private readonly bool _enabled;
    private readonly ILogger<RecordingStartupCleaner> _log;

    public RecordingStartupCleaner(IConfiguration cfg, ILogger<RecordingStartupCleaner> log)
    {
        _nasRoot            = cfg["Recordings:NasRoot"] ?? cfg["Nas:LocalPath"] ?? cfg["Nas:Root"] ?? "";
        _trashRetentionHours = cfg.GetValue<double>("Recordings:TrashRetentionHours", 168);
        _enabled            = cfg.GetValue<bool>("Recordings:StartupCleanupOnStaleStaging", true);
        _log = log;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_enabled || string.IsNullOrWhiteSpace(_nasRoot))
            return Task.CompletedTask;

        try { CleanStagingDirectories(); } catch (Exception ex) { _log.LogWarning(ex, "Recording startup cleaner failed"); }
        try { SweepTrash(); } catch (Exception ex) { _log.LogWarning(ex, "Recording trash sweep failed"); }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private void CleanStagingDirectories()
    {
        var stagingRoot = Path.Combine(_nasRoot, "Recordings", "_staging");
        if (!Directory.Exists(stagingRoot)) return;

        foreach (var sessionDir in Directory.GetDirectories(stagingRoot))
        {
            var sessionId = Path.GetFileName(sessionDir);
            var sessionJsonPath = Path.Combine(_nasRoot, "Recordings", sessionId, "_session.json");

            // If session JSON doesn't exist this is probably orphaned staging → clean up
            // If session JSON says Finalized or Deleted → clean up staging
            bool shouldClean = false;
            if (!File.Exists(sessionJsonPath))
            {
                shouldClean = true;
            }
            else
            {
                try
                {
                    var json = File.ReadAllText(sessionJsonPath);
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("status", out var statusProp))
                    {
                        var status = statusProp.GetString();
                        if (status is "Finalized" or "Deleted")
                            shouldClean = true;
                    }
                }
                catch { shouldClean = true; }
            }

            if (shouldClean)
            {
                try
                {
                    Directory.Delete(sessionDir, recursive: true);
                    _log.LogInformation("Removed stale staging directory {SessionId}", sessionId);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "Failed to remove stale staging dir {SessionDir}", sessionDir);
                }
            }
        }
    }

    private void SweepTrash()
    {
        var trashRoot = Path.Combine(_nasRoot, "Recordings", "_trash");
        if (!Directory.Exists(trashRoot)) return;

        var cutoff = DateTimeOffset.UtcNow.AddHours(-_trashRetentionHours);
        foreach (var entry in Directory.GetDirectories(trashRoot))
        {
            try
            {
                var created = Directory.GetCreationTimeUtc(entry);
                if (created < cutoff.UtcDateTime)
                {
                    Directory.Delete(entry, recursive: true);
                    _log.LogInformation("Swept trash entry {Entry}", Path.GetFileName(entry));
                }
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Failed to sweep trash entry {Entry}", entry);
            }
        }
    }
}
