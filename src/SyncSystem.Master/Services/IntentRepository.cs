using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Collections.Concurrent;

namespace SyncSystem.Master.Services;

public interface IIntentRepository
{
    Task CreateAsync(Intent intent, CancellationToken ct);
    Task<Intent> GetAsync(string intentId, CancellationToken ct);
    Task<IReadOnlyList<Intent>> ListAsync(string? state = null, string? agentId = null, string? bundleId = null, CancellationToken ct = default);
    Task UpdateStateAsync(string intentId, string newState, string? detail = null, CancellationToken ct = default);
    Task<IReadOnlyList<Intent>> GetPendingForAgentAsync(string agentId, CancellationToken ct = default);
    IReadOnlyList<Intent> GetAll();
    Task<Intent?> FindByCommandIdAsync(string commandId, CancellationToken ct = default);
    // Phase 11: GC in-flight check
    Task<IReadOnlyList<Intent>> GetInFlightGcAsync(CancellationToken ct = default);
}

public sealed class IntentRepository : IIntentRepository
{
    private readonly ConcurrentDictionary<string, Intent> _intents = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISnapshotWriter _snapshot;
    private readonly TimeProvider _time;

    public IntentRepository(ISnapshotWriter snapshot, TimeProvider time)
    {
        _snapshot = snapshot;
        _time = time;
    }

    public Task CreateAsync(Intent intent, CancellationToken ct)
    {
        if (!_intents.TryAdd(intent.IntentId, intent))
            throw new ConflictException($"Intent '{intent.IntentId}' already exists.");
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task<Intent> GetAsync(string intentId, CancellationToken ct)
    {
        if (!_intents.TryGetValue(intentId, out var intent))
            throw new NotFoundException($"Intent '{intentId}' not found.");
        return Task.FromResult(intent);
    }

    public Task<IReadOnlyList<Intent>> ListAsync(string? state = null, string? agentId = null, string? bundleId = null, CancellationToken ct = default)
    {
        var result = _intents.Values.AsEnumerable();
        if (state is not null) result = result.Where(i => i.State.Equals(state, StringComparison.OrdinalIgnoreCase));
        if (agentId is not null) result = result.Where(i => i.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase));
        if (bundleId is not null) result = result.Where(i => i.BundleId.Equals(bundleId, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<Intent>>(result.ToList());
    }

    public Task UpdateStateAsync(string intentId, string newState, string? detail = null, CancellationToken ct = default)
    {
        if (!_intents.TryGetValue(intentId, out var intent))
            return Task.CompletedTask; // best-effort

        var from = intent.State;
        intent.State = newState;
        intent.UpdatedAt = _time.GetUtcNow();
        intent.History.Add(new SyncSystem.Master.Models.HistoryEntry { At = intent.UpdatedAt, State = newState, Detail = detail });
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Intent>> GetPendingForAgentAsync(string agentId, CancellationToken ct = default)
    {
        var result = _intents.Values
            .Where(i => i.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase)
                     && (i.State == "Pending" || i.State == "Executing" || i.State == "Staging" || i.State == "StagedOnAgent" || i.State == "Activating" || i.State == "AwaitingSafeWindow"))
            .ToList();
        return Task.FromResult<IReadOnlyList<Intent>>(result);
    }

    public IReadOnlyList<Intent> GetAll() => _intents.Values.ToList();

    public Task<Intent?> FindByCommandIdAsync(string commandId, CancellationToken ct = default)
    {
        var intent = _intents.Values.FirstOrDefault(i =>
            i.StageCommandId == commandId || i.ActivateCommandId == commandId ||
            i.VerifyCommandId == commandId || i.IntentId == commandId);
        return Task.FromResult(intent);
    }

    public Task<IReadOnlyList<Intent>> GetInFlightGcAsync(CancellationToken ct = default)
    {
        var terminal = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            { "Complete", "Failed", "Cancelled", "Rollback" };
        var result = _intents.Values
            .Where(i => i.Kind == "Gc" && !terminal.Contains(i.State))
            .ToList();
        return Task.FromResult<IReadOnlyList<Intent>>(result);
    }
}
