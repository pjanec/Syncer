using System.Collections.Concurrent;
using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

// ── Enums ─────────────────────────────────────────────────────────────────────────────────────

public enum TransactionState
{
    Preparing, ReadyToCommit, Committing, Complete,
    PrepareFailed, AwaitingOperator, CommitFailed, RollingBack, RolledBack, Cancelled
}

public enum FailurePolicy { RollbackAll, OperatorIntervention }

public enum AgentTxStage { Pending, Preparing, Ready, Activating, Active, Failed, RolledBack }

// ── Public DTOs ───────────────────────────────────────────────────────────────────────────────

public sealed record AgentTxState(
    string AgentId,
    AgentTxStage Stage,
    string? PreviousVersion,
    DateTimeOffset UpdatedAt,
    string? Error = null);

public sealed record TxTraceEntry(DateTimeOffset At, string Kind, string? AgentId = null, string? Detail = null);

public sealed record DeploymentTransaction(
    string TransactionId,
    string BundleId,
    string Version,
    string Scope,
    FailurePolicy FailurePolicy,
    TransactionState State,
    IReadOnlySet<string> RequiredAgents,
    IReadOnlyDictionary<string, AgentTxState> AgentStates,
    IReadOnlyList<string> SubIntentIds,
    IReadOnlyList<string> CommitIntentIds,
    DateTimeOffset CreatedAt,
    DateTimeOffset? PreparedAt,
    DateTimeOffset? CommittedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<TxTraceEntry> Trace);

// ── Interface ─────────────────────────────────────────────────────────────────────────────────

public interface IDeploymentTransactionService
{
    Task<DeploymentTransaction> CreateAsync(
        string bundleId, string version, string scope, FailurePolicy failurePolicy,
        IReadOnlySet<string> requiredAgents, IReadOnlyList<Intent> subIntents,
        CancellationToken ct);

    Task ObserveAgentStateAsync(
        string bundleId, string version, string agentId, string bundleState,
        CancellationToken ct);

    Task<DeploymentTransaction?> GetAsync(string transactionId, CancellationToken ct);
    Task<IReadOnlyList<DeploymentTransaction>> ListAsync(CancellationToken ct);
    Task<IReadOnlyList<DeploymentTransaction>> ListByBundleAsync(string bundleId, CancellationToken ct);

    Task CancelAsync(string transactionId, bool rollback, CancellationToken ct);
    Task ForceCommitAsync(string transactionId, CancellationToken ct);
    Task RollbackAsync(string transactionId, CancellationToken ct);

    /// <summary>Returns true if there is an active transaction covering this agent+bundle+version.</summary>
    bool IsUnderTransaction(string agentId, string bundleId, string version);

    // Snapshot persistence support
    IReadOnlyList<TxRecord> GetAllForSnapshot();
    void HydrateFromSnapshot(TxRecord tx);
}

// ── Internal mutable record for snapshot ─────────────────────────────────────────────────────

public sealed class TxRecord
{
    public string TransactionId { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Scope { get; set; } = "";
    public FailurePolicy FailurePolicy { get; set; }
    public TransactionState State { get; set; } = TransactionState.Preparing;
    public HashSet<string> RequiredAgents { get; set; } = new();
    public Dictionary<string, AgentTxMutableState> AgentStates { get; set; } = new();
    public List<string> SubIntentIds { get; set; } = new();
    public List<string> CommitIntentIds { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PreparedAt { get; set; }
    public DateTimeOffset? CommittedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public List<TxTraceEntry> Trace { get; set; } = new();
}

public sealed class AgentTxMutableState
{
    public string AgentId { get; set; } = "";
    public AgentTxStage Stage { get; set; } = AgentTxStage.Pending;
    public string? PreviousVersion { get; set; }
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? Error { get; set; }
}

// ── Implementation ────────────────────────────────────────────────────────────────────────────

public sealed class DeploymentTransactionService : IDeploymentTransactionService
{
    private readonly ConcurrentDictionary<string, TxRecord> _transactions = new();
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly IIntentDispatcher _dispatcher;
    private readonly IIntentRepository _intentRepo;
    private readonly IOperatorMessageQueue _messages;
    private readonly IFleetState _fleet;
    private readonly TimeProvider _time;
    private readonly ILogger<DeploymentTransactionService> _log;

    public DeploymentTransactionService(
        IIntentDispatcher dispatcher,
        IIntentRepository intentRepo,
        IOperatorMessageQueue messages,
        IFleetState fleet,
        TimeProvider time,
        ILogger<DeploymentTransactionService> log)
    {
        _dispatcher = dispatcher;
        _intentRepo = intentRepo;
        _messages = messages;
        _fleet = fleet;
        _time = time;
        _log = log;
    }

    public async Task<DeploymentTransaction> CreateAsync(
        string bundleId, string version, string scope, FailurePolicy failurePolicy,
        IReadOnlySet<string> requiredAgents, IReadOnlyList<Intent> subIntents,
        CancellationToken ct)
    {
        // Check for conflicting active transaction on same bundle+scope
        var conflict = _transactions.Values.FirstOrDefault(t =>
            t.BundleId == bundleId && t.Scope == scope && !IsTerminal(t.State));
        if (conflict is not null)
            throw new ConflictException($"Active transaction {conflict.TransactionId} already exists for bundle {bundleId} scope {scope}.");

        var txId = "txn-" + Guid.NewGuid().ToString("N")[..16];
        var now = _time.GetUtcNow();
        var tx = new TxRecord
        {
            TransactionId = txId,
            BundleId = bundleId,
            Version = version,
            Scope = scope,
            FailurePolicy = failurePolicy,
            State = TransactionState.Preparing,
            RequiredAgents = new HashSet<string>(requiredAgents),
            CreatedAt = now,
            SubIntentIds = subIntents.Select(i => i.IntentId).ToList(),
        };
        tx.Trace.Add(new TxTraceEntry(now, "Created", Detail: $"agents={string.Join(",", requiredAgents)}"));

        // Init agent states as Preparing; capture current active version for each agent (for rollback)
        foreach (var agentId in requiredAgents)
        {
            string? previousVersion = null;
            var agentInfo = _fleet.GetAgent(agentId);
            if (agentInfo?.Bundles.TryGetValue(bundleId, out var currentBundle) == true &&
                currentBundle?.State == "Active")
            {
                previousVersion = currentBundle.Version;
            }

            tx.AgentStates[agentId] = new AgentTxMutableState
            {
                AgentId = agentId,
                Stage = AgentTxStage.Preparing,
                PreviousVersion = previousVersion,
                UpdatedAt = now,
            };
        }

        _transactions[txId] = tx;
        _log.LogInformation("Transaction {TxId} created for {BundleId}@{Version} scope={Scope} agents=[{Agents}]",
            txId, bundleId, version, scope, string.Join(",", requiredAgents));

        return ToPublic(tx);
    }

    public async Task ObserveAgentStateAsync(
        string bundleId, string version, string agentId, string bundleState,
        CancellationToken ct)
    {
        var newStage = MapBundleState(bundleState, version, agentId);

        await _lock.WaitAsync(ct);
        try
        {
            var tx = _transactions.Values.FirstOrDefault(t =>
                t.BundleId == bundleId &&
                t.Version == version &&
                t.RequiredAgents.Contains(agentId) &&
                !IsTerminal(t.State));

            if (tx is null) return;

            var now = _time.GetUtcNow();
            if (!tx.AgentStates.TryGetValue(agentId, out var agentRec))
            {
                agentRec = new AgentTxMutableState { AgentId = agentId };
                tx.AgentStates[agentId] = agentRec;
            }

            var prevStage = agentRec.Stage;
            agentRec.Stage = newStage;
            agentRec.UpdatedAt = now;

            if (bundleState.EndsWith("Failed") || bundleState == "TransferFailed" || bundleState == "VerificationFailed" || bundleState == "ActivationFailed")
                agentRec.Error = bundleState;

            tx.Trace.Add(new TxTraceEntry(now, "AgentStateChange", agentId, $"{prevStage}→{newStage} (bundleState={bundleState})"));

            _log.LogInformation("Tx {TxId}: agent {AgentId} stage {Prev}→{New}", tx.TransactionId, agentId, prevStage, newStage);

            await EvaluateTransitionAsync(tx, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public Task<DeploymentTransaction?> GetAsync(string transactionId, CancellationToken ct)
    {
        _transactions.TryGetValue(transactionId, out var tx);
        return Task.FromResult(tx is null ? null : (DeploymentTransaction?)ToPublic(tx));
    }

    public Task<IReadOnlyList<DeploymentTransaction>> ListAsync(CancellationToken ct)
    {
        IReadOnlyList<DeploymentTransaction> list = _transactions.Values.Select(ToPublic).ToList();
        return Task.FromResult(list);
    }

    public Task<IReadOnlyList<DeploymentTransaction>> ListByBundleAsync(string bundleId, CancellationToken ct)
    {
        IReadOnlyList<DeploymentTransaction> list = _transactions.Values
            .Where(t => t.BundleId == bundleId)
            .Select(ToPublic)
            .ToList();
        return Task.FromResult(list);
    }

    public bool IsUnderTransaction(string agentId, string bundleId, string version)
    {
        return _transactions.Values.Any(t =>
            t.BundleId == bundleId &&
            t.Version == version &&
            t.RequiredAgents.Contains(agentId) &&
            !IsTerminal(t.State));
    }

    public async Task CancelAsync(string transactionId, bool rollback, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_transactions.TryGetValue(transactionId, out var tx))
                throw new NotFoundException($"Transaction {transactionId} not found.");

            if (IsTerminal(tx.State))
                throw new ConflictException($"Transaction {transactionId} is in terminal state '{tx.State}'.");

            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "CancelRequested", Detail: $"rollback={rollback}"));

            if (rollback)
                await BeginRollbackAsync(tx, ct);
            else
                tx.State = TransactionState.Cancelled;

            _log.LogInformation("Transaction {TxId} cancelled (rollback={Rollback})", transactionId, rollback);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ForceCommitAsync(string transactionId, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_transactions.TryGetValue(transactionId, out var tx))
                throw new NotFoundException($"Transaction {transactionId} not found.");

            if (tx.State != TransactionState.AwaitingOperator)
                throw new ConflictException($"ForceCommit only valid in AwaitingOperator state. Current: {tx.State}.");

            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "ForceCommit"));
            await BeginCommitAsync(tx, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task RollbackAsync(string transactionId, CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!_transactions.TryGetValue(transactionId, out var tx))
                throw new NotFoundException($"Transaction {transactionId} not found.");

            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "RollbackRequested"));
            await BeginRollbackAsync(tx, ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public IReadOnlyList<TxRecord> GetAllForSnapshot() =>
        _transactions.Values.Where(t => !IsTerminal(t.State)).ToList();

    public void HydrateFromSnapshot(TxRecord tx)
    {
        _transactions[tx.TransactionId] = tx;
    }

    // ── Private helpers ────────────────────────────────────────────────────────────────────────

    private async Task EvaluateTransitionAsync(TxRecord tx, CancellationToken ct)
    {
        // Called within _lock

        if (tx.State == TransactionState.Preparing)
        {
            var anyFailed = tx.RequiredAgents.Any(a =>
                tx.AgentStates.TryGetValue(a, out var s) && s.Stage == AgentTxStage.Failed);

            var allReady = tx.RequiredAgents.All(a =>
                tx.AgentStates.TryGetValue(a, out var s) && s.Stage == AgentTxStage.Ready);

            if (anyFailed)
            {
                await HandlePrepareFailureAsync(tx, ct);
            }
            else if (allReady)
            {
                tx.PreparedAt = _time.GetUtcNow();
                tx.State = TransactionState.ReadyToCommit;
                tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "AllReady"));
                _log.LogInformation("Transaction {TxId}: all agents ready, committing", tx.TransactionId);
                await BeginCommitAsync(tx, ct);
            }
        }
        else if (tx.State == TransactionState.Committing)
        {
            var anyFailed = tx.RequiredAgents.Any(a =>
                tx.AgentStates.TryGetValue(a, out var s) && s.Stage == AgentTxStage.Failed);

            var allActive = tx.RequiredAgents.All(a =>
                tx.AgentStates.TryGetValue(a, out var s) && s.Stage == AgentTxStage.Active);

            if (allActive)
            {
                tx.State = TransactionState.Complete;
                tx.CompletedAt = _time.GetUtcNow();
                tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "Complete"));
                _log.LogInformation("Transaction {TxId}: complete, all agents active", tx.TransactionId);
            }
            else if (anyFailed)
            {
                await HandleCommitFailureAsync(tx, ct);
            }
        }
        else if (tx.State == TransactionState.RollingBack)
        {
            var allRolledBack = tx.RequiredAgents.All(a =>
                tx.AgentStates.TryGetValue(a, out var s) &&
                (s.Stage == AgentTxStage.RolledBack || s.Stage == AgentTxStage.Pending || s.Stage == AgentTxStage.Preparing));

            if (allRolledBack)
            {
                tx.State = TransactionState.RolledBack;
                tx.CompletedAt = _time.GetUtcNow();
                tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "RolledBack"));
                _log.LogInformation("Transaction {TxId}: rolled back", tx.TransactionId);
            }
        }
    }

    private async Task HandlePrepareFailureAsync(TxRecord tx, CancellationToken ct)
    {
        _log.LogWarning("Transaction {TxId}: prepare failure, policy={Policy}", tx.TransactionId, tx.FailurePolicy);

        if (tx.FailurePolicy == FailurePolicy.RollbackAll)
        {
            tx.State = TransactionState.PrepareFailed;
            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "PrepareFailed"));
            await BeginRollbackAsync(tx, ct);
        }
        else
        {
            tx.State = TransactionState.AwaitingOperator;
            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "AwaitingOperator", Detail: "prepare failure"));
            await _messages.EnqueueAsync(new OperatorMessage
            {
                MessageId = Guid.NewGuid().ToString(),
                Severity = "error",
                Title = $"Transaction {tx.TransactionId} awaiting operator",
                Detail = $"Prepare failure for bundle {tx.BundleId}@{tx.Version}. Use force-commit or cancel.",
                CreatedAt = _time.GetUtcNow(),
            }, ct);
        }
    }

    private async Task HandleCommitFailureAsync(TxRecord tx, CancellationToken ct)
    {
        _log.LogWarning("Transaction {TxId}: commit failure, policy={Policy}", tx.TransactionId, tx.FailurePolicy);

        if (tx.FailurePolicy == FailurePolicy.RollbackAll)
        {
            tx.State = TransactionState.CommitFailed;
            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "CommitFailed"));
            await BeginRollbackAsync(tx, ct);
        }
        else
        {
            tx.State = TransactionState.AwaitingOperator;
            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "AwaitingOperator", Detail: "commit failure"));
            await _messages.EnqueueAsync(new OperatorMessage
            {
                MessageId = Guid.NewGuid().ToString(),
                Severity = "error",
                Title = $"Transaction {tx.TransactionId} awaiting operator (commit failure)",
                Detail = $"Commit failure for bundle {tx.BundleId}@{tx.Version}. Use force-commit or cancel.",
                CreatedAt = _time.GetUtcNow(),
            }, ct);
        }
    }

    private async Task BeginCommitAsync(TxRecord tx, CancellationToken ct)
    {
        tx.State = TransactionState.Committing;
        tx.CommittedAt = _time.GetUtcNow();
        tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "BeginCommit"));

        // Dispatch Activate to all required agents
        foreach (var agentId in tx.RequiredAgents)
        {
            var intent = await FindSubIntentAsync(tx, agentId, ct);
            if (intent is null)
            {
                _log.LogWarning("Tx {TxId}: no intent found for agent {AgentId}", tx.TransactionId, agentId);
                continue;
            }

            // Only dispatch to agents that are still in Ready state
            if (tx.AgentStates.TryGetValue(agentId, out var agentState) &&
                agentState.Stage != AgentTxStage.Ready)
            {
                _log.LogInformation("Tx {TxId}: skipping Activate for {AgentId} in stage {Stage}",
                    tx.TransactionId, agentId, agentState.Stage);
                continue;
            }

            await _dispatcher.DispatchActivateAsync(intent, ct);
            tx.CommitIntentIds.Add(intent.IntentId);
        }
    }

    private async Task BeginRollbackAsync(TxRecord tx, CancellationToken ct)
    {
        tx.State = TransactionState.RollingBack;
        tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "BeginRollback"));

        bool anyNeedRollback = false;

        foreach (var agentId in tx.RequiredAgents)
        {
            if (!tx.AgentStates.TryGetValue(agentId, out var agentState)) continue;

            // Only active agents need actual rollback command; others just mark as rolled back
            if (agentState.Stage == AgentTxStage.Active)
            {
                var intent = await FindSubIntentAsync(tx, agentId, ct);
                if (intent is not null && agentState.PreviousVersion is not null)
                {
                    await _dispatcher.DispatchRollbackAsync(intent, agentState.PreviousVersion, ct);
                    anyNeedRollback = true;
                }
                else
                {
                    // No previous version to roll back to, just mark as rolled back
                    agentState.Stage = AgentTxStage.RolledBack;
                    agentState.UpdatedAt = _time.GetUtcNow();
                }
            }
            else
            {
                // For Pending/Preparing/Ready/Failed agents, no activation happened; just mark as rolled back
                agentState.Stage = AgentTxStage.RolledBack;
                agentState.UpdatedAt = _time.GetUtcNow();
            }
        }

        // If no agents needed actual rollback commands, transition directly to RolledBack
        if (!anyNeedRollback)
        {
            tx.State = TransactionState.RolledBack;
            tx.CompletedAt = _time.GetUtcNow();
            tx.Trace.Add(new TxTraceEntry(_time.GetUtcNow(), "RolledBack", Detail: "no agents to roll back"));
            _log.LogInformation("Transaction {TxId}: rolled back (no active agents)", tx.TransactionId);
        }
    }

    private async Task<Intent?> FindSubIntentAsync(TxRecord tx, string agentId, CancellationToken ct)
    {
        foreach (var intentId in tx.SubIntentIds)
        {
            try
            {
                var intent = await _intentRepo.GetAsync(intentId, ct);
                if (intent.AgentId == agentId) return intent;
            }
            catch { /* intent not found */ }
        }
        return null;
    }

    private static AgentTxStage MapBundleState(string bundleState, string txVersion, string agentId)
    {
        return bundleState switch
        {
            "Queued" or "Transferring" or "Transferred" or "Verifying" or "Staged" or "Staging" or "Executing" => AgentTxStage.Preparing,
            "ReadyToActivate" or "StagedOnAgent" => AgentTxStage.Ready,
            "Activating" or "AwaitingSafeWindow" => AgentTxStage.Activating,
            "Active" => AgentTxStage.Active,
            "TransferFailed" or "VerificationFailed" or "ActivationFailed" or "Failed" => AgentTxStage.Failed,
            "RolledBack" => AgentTxStage.RolledBack,
            _ => AgentTxStage.Preparing,
        };
    }

    private static bool IsTerminal(TransactionState state) =>
        state is TransactionState.Complete or TransactionState.RolledBack or TransactionState.Cancelled;

    private static DeploymentTransaction ToPublic(TxRecord tx) => new(
        TransactionId: tx.TransactionId,
        BundleId: tx.BundleId,
        Version: tx.Version,
        Scope: tx.Scope,
        FailurePolicy: tx.FailurePolicy,
        State: tx.State,
        RequiredAgents: tx.RequiredAgents,
        AgentStates: tx.AgentStates.ToDictionary(
            kv => kv.Key,
            kv => new AgentTxState(kv.Value.AgentId, kv.Value.Stage, kv.Value.PreviousVersion, kv.Value.UpdatedAt, kv.Value.Error)),
        SubIntentIds: tx.SubIntentIds,
        CommitIntentIds: tx.CommitIntentIds,
        CreatedAt: tx.CreatedAt,
        PreparedAt: tx.PreparedAt,
        CommittedAt: tx.CommittedAt,
        CompletedAt: tx.CompletedAt,
        Trace: tx.Trace);
}
