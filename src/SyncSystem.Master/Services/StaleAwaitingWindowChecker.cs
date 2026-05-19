using SyncSystem.Master.Services;

namespace SyncSystem.Master.Services;

/// <summary>
/// Background service that periodically scans for intents stuck in AwaitingSafeWindow
/// and emits operator-level warnings so the team knows a window signal is overdue.
/// </summary>
public sealed class StaleAwaitingWindowChecker : BackgroundService
{
    private const int StaleThresholdMinutes = 5;

    private readonly IIntentRepository _intentRepo;
    private readonly IConfiguration _config;
    private readonly ILogger<StaleAwaitingWindowChecker> _log;

    // De-duplicates warnings: intentId → last-warned time
    private readonly Dictionary<string, DateTimeOffset> _lastWarnedAt = new(StringComparer.OrdinalIgnoreCase);

    public StaleAwaitingWindowChecker(
        IIntentRepository intentRepo,
        IConfiguration config,
        ILogger<StaleAwaitingWindowChecker> log)
    {
        _intentRepo = intentRepo;
        _config = config;
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var intervalSeconds = _config.GetValue<int>("SafeWindow:StaleCheckIntervalSeconds", 60);
        var interval = TimeSpan.FromSeconds(Math.Max(1, intervalSeconds));

        _log.LogInformation("StaleAwaitingWindowChecker started (interval={Interval}s, threshold={Threshold}min)",
            intervalSeconds, StaleThresholdMinutes);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(interval, stoppingToken);
                await CheckAsync(stoppingToken);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Error in StaleAwaitingWindowChecker");
            }
        }
    }

    private async Task CheckAsync(CancellationToken ct)
    {
        var intents = await _intentRepo.ListAsync(state: "AwaitingSafeWindow", ct: ct);
        var now = DateTimeOffset.UtcNow;
        var staleThreshold = TimeSpan.FromMinutes(StaleThresholdMinutes);

        foreach (var intent in intents)
        {
            var age = now - intent.UpdatedAt;
            if (age < staleThreshold) continue;

            // De-duplicate: warn at most once per 5-minute cycle per intent
            if (_lastWarnedAt.TryGetValue(intent.IntentId, out var lastWarned)
                && (now - lastWarned) < staleThreshold)
                continue;

            _lastWarnedAt[intent.IntentId] = now;

            _log.LogWarning(
                "STALE_AWAIT_WINDOW: intent={IntentId} agent={AgentId} bundle={BundleId} version={Version} " +
                "awaiting for {Minutes:F1} minutes — safe-window signal may be missing",
                intent.IntentId, intent.AgentId, intent.BundleId, intent.Version, age.TotalMinutes);
        }

        // Purge entries for intents that are no longer in AwaitingSafeWindow
        var currentIds = intents.Select(i => i.IntentId).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var stale = _lastWarnedAt.Keys.Where(id => !currentIds.Contains(id)).ToList();
        foreach (var id in stale)
            _lastWarnedAt.Remove(id);
    }
}
