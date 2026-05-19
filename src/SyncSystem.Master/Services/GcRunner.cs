using SyncSystem.Cache;
using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using Microsoft.AspNetCore.SignalR;

namespace SyncSystem.Master.Services;

/// <summary>
/// Orchestrates the full GC lifecycle: NAS → master cache → per-agent commands.
/// </summary>
public interface IGcRunner
{
    /// <summary>True while a GC run is in progress.</summary>
    bool IsRunning { get; }
    string? CurrentRunId { get; }

    /// <summary>Start a new GC run. If a run is already in progress, returns null (caller should return 409).</summary>
    Task<GcRun?> StartRunAsync(string? planId, GcScope scope, bool isScheduled, CancellationToken ct);

    /// <summary>Get the result of a completed run by ID.</summary>
    GcRun? GetRun(string runId);

    /// <summary>Get all run history, newest first.</summary>
    IReadOnlyList<GcRun> GetHistory(int maxCount = 50);
}

public sealed class GcRunner : IGcRunner
{
    private readonly IGcPlanBuilder _planBuilder;
    private readonly INasGcExecutor _nasGc;
    private readonly ICacheCoordinator _cache;
    private readonly IIntentRepository _intents;
    private readonly IFleetState _fleet;
    private readonly IHubContext<Hubs.SyncHub> _hubContext;
    private readonly IConfiguration _config;
    private readonly TimeProvider _time;
    private readonly ILogger<GcRunner> _log;
    private readonly SemaphoreSlim _runLock = new(1, 1);

    // In-memory store
    private volatile GcRun? _activeRun;
    private readonly System.Collections.Concurrent.ConcurrentQueue<GcRun> _history = new();
    private const int MaxHistoryCount = 100;

    public bool IsRunning => _activeRun?.State == GcRunState.Running;
    public string? CurrentRunId => _activeRun?.RunId;

    // Plan cache: planId → GcPlan (expires after 30 min)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GcPlan> _plans = new();

    public GcRunner(
        IGcPlanBuilder planBuilder,
        INasGcExecutor nasGc,
        ICacheCoordinator cache,
        IIntentRepository intents,
        IFleetState fleet,
        IHubContext<Hubs.SyncHub> hubContext,
        IConfiguration config,
        TimeProvider time,
        ILogger<GcRunner> log)
    {
        _planBuilder = planBuilder;
        _nasGc = nasGc;
        _cache = cache;
        _intents = intents;
        _fleet = fleet;
        _hubContext = hubContext;
        _config = config;
        _time = time;
        _log = log;
    }

    public async Task<GcRun?> StartRunAsync(string? planId, GcScope scope, bool isScheduled, CancellationToken ct)
    {
        if (!await _runLock.WaitAsync(0, ct))
            return null; // Another run in progress

        var run = new GcRun
        {
            PlanId = planId,
            Scope = scope,
            IsScheduled = isScheduled,
            State = GcRunState.Running,
            StartedAt = _time.GetUtcNow(),
        };
        _activeRun = run;

        // Fire-and-forget the actual execution
        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteRunAsync(run, planId, scope, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _log.LogError(ex, "GC run {RunId} failed", run.RunId);
                run.State = GcRunState.Failed;
                run.Error = ex.Message;
                run.CompletedAt = _time.GetUtcNow();
            }
            finally
            {
                _activeRun = null;
                EnqueueHistory(run);
                _runLock.Release();
            }
        }, CancellationToken.None);

        return run;
    }

    private async Task ExecuteRunAsync(GcRun run, string? planId, GcScope scope, CancellationToken ct)
    {
        var keepLastN = _config.GetValue<int>("Gc:Retention:NasKeepLastN", 5);
        var extraForSession = _config.GetValue<int>("Gc:Retention:NasExtraForRequiredForSession", 1);
        var trashRetentionHours = _config.GetValue<int>("Gc:TrashRetentionHours", 168);

        // Build or lookup existing plan
        GcPlan plan;
        if (planId is not null && _plans.TryGetValue(planId, out var cachedPlan))
        {
            // Validate not expired
            if (cachedPlan.ExpiresAt < _time.GetUtcNow())
            {
                _plans.TryRemove(planId, out _);
                run.State = GcRunState.Failed;
                run.Error = $"Plan '{planId}' has expired.";
                return;
            }
            plan = cachedPlan;
            _log.LogInformation("GC run {RunId}: using plan {PlanId}", run.RunId, planId);
        }
        else
        {
            plan = await _planBuilder.BuildPlanAsync(scope, ct);
            _log.LogInformation("GC run {RunId}: built new plan {PlanId}", run.RunId, plan.PlanId);
        }

        // Phase 1: NAS GC
        if (scope == GcScope.All || scope == GcScope.NasOnly)
        {
            _log.LogInformation("GC run {RunId}: executing NAS plan ({N} evictions)", run.RunId, plan.Nas.Evictions.Count);
            await _nasGc.ExecutePlanAsync(plan.Nas, trashRetentionHours, ct);
            run.NasVersionsEvicted = plan.Nas.Evictions.Count;
            run.TotalBytesReclaimed += plan.Nas.TotalBytesReclaimed;
        }

        // Phase 2: Master cache GC
        if (scope == GcScope.All || scope == GcScope.MasterCacheOnly)
        {
            int evicted = 0;
            foreach (var eviction in plan.MasterCache.Evictions)
            {
                try
                {
                    await _cache.EvictAsync(eviction.BundleId, eviction.Version, ct);
                    evicted++;
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "GC run {RunId}: failed to evict cache {BundleId}@{Version}", run.RunId, eviction.BundleId, eviction.Version);
                }
            }
            run.MasterCacheEntriesEvicted = evicted;
        }

        // Phase 3: Agent GC commands
        if (scope == GcScope.All || scope == GcScope.NodeLocalOnly)
        {
            var keepNodeLocal = _config.GetValue<int>("Gc:Retention:NodeLocalKeepLastN", 2);
            int commandsIssued = 0;

            foreach (var agentPlan in plan.Agents)
            {
                var connId = _fleet.GetConnectionId(agentPlan.AgentId);
                if (connId is null)
                {
                    _log.LogDebug("GC run {RunId}: agent {AgentId} offline, skipping", run.RunId, agentPlan.AgentId);
                    continue;
                }

                var commandId = $"{run.RunId}:gc:{agentPlan.AgentId}";
                var cmd = new Command(
                    CommandId: commandId,
                    Action: "RunGarbageCollection",
                    BundleId: keepNodeLocal.ToString(),  // repurposed: carry keepLastN
                    Version: null);

                // Create a GC intent for tracking
                var intent = new Intent
                {
                    IntentId = commandId,
                    AgentId = agentPlan.AgentId,
                    BundleId = "",
                    Version = "",
                    Kind = "Gc",
                    State = "Executing",
                    CreatedAt = _time.GetUtcNow(),
                    UpdatedAt = _time.GetUtcNow(),
                };

                try
                {
                    await _intents.CreateAsync(intent, ct);
                }
                catch { /* idempotent */ }

                try
                {
                    await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
                    commandsIssued++;
                    _log.LogDebug("GC run {RunId}: sent RunGarbageCollection to agent {AgentId}", run.RunId, agentPlan.AgentId);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "GC run {RunId}: failed to send command to agent {AgentId}", run.RunId, agentPlan.AgentId);
                }
            }

            run.AgentCommandsIssued = commandsIssued;
        }

        run.State = GcRunState.Complete;
        run.CompletedAt = _time.GetUtcNow();
        _log.LogInformation("GC run {RunId}: complete. NAS={Nas}, Cache={Cache}, AgentCmds={Agents}, Bytes={Bytes}",
            run.RunId, run.NasVersionsEvicted, run.MasterCacheEntriesEvicted, run.AgentCommandsIssued, run.TotalBytesReclaimed);
    }

    public GcRun? GetRun(string runId)
    {
        if (_activeRun?.RunId == runId) return _activeRun;
        return _history.FirstOrDefault(r => r.RunId == runId);
    }

    public IReadOnlyList<GcRun> GetHistory(int maxCount = 50)
    {
        var result = _history.Take(maxCount).ToList();
        if (_activeRun is { } active)
            result.Insert(0, active);
        return result;
    }

    public void RegisterPlan(GcPlan plan)
    {
        _plans[plan.PlanId] = plan;
        // Prune old plans
        foreach (var kv in _plans.Where(p => p.Value.ExpiresAt < _time.GetUtcNow()).ToList())
            _plans.TryRemove(kv.Key, out _);
    }

    private void EnqueueHistory(GcRun run)
    {
        _history.Enqueue(run);
        // Keep history bounded
        while (_history.Count > MaxHistoryCount && _history.TryDequeue(out _)) { }
    }
}
