using System.Text.Json;
using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

public sealed class StartupRehydrationService : IHostedService
{
    private readonly ISnapshotWriter _snapshotWriter;
    private readonly IBundleRegistry _bundleRegistry;
    private readonly IPublishedVersionStore _versionStore;
    private readonly IIntentRepository _intentRepo;
    private readonly IOperatorMessageQueue _messages;
    private readonly IFleetState _fleet;
    private readonly ISessionRepository _sessionRepo;
    private readonly IDeploymentTransactionService _txService;
    private readonly IFleetSyncModeService _fleetSyncMode;
    private readonly IConfiguration _config;
    private readonly ILogger<StartupRehydrationService> _log;

    public StartupRehydrationService(
        ISnapshotWriter snapshotWriter,
        IBundleRegistry bundleRegistry,
        IPublishedVersionStore versionStore,
        IIntentRepository intentRepo,
        IOperatorMessageQueue messages,
        IFleetState fleet,
        ISessionRepository sessionRepo,
        IDeploymentTransactionService txService,
        IFleetSyncModeService fleetSyncMode,
        IConfiguration config,
        ILogger<StartupRehydrationService> log)
    {
        _snapshotWriter = snapshotWriter;
        _bundleRegistry = bundleRegistry;
        _versionStore = versionStore;
        _intentRepo = intentRepo;
        _messages = messages;
        _fleet = fleet;
        _sessionRepo = sessionRepo;
        _txService = txService;
        _fleetSyncMode = fleetSyncMode;
        _config = config;
        _log = log;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var snapshotPath = _config["Snapshot:Path"];
        if (string.IsNullOrWhiteSpace(snapshotPath) || !File.Exists(snapshotPath))
        {
            _log.LogWarning("No snapshot file found at {Path}. Starting with empty state.", snapshotPath);
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(snapshotPath, cancellationToken);
            var options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            };
            var doc = JsonSerializer.Deserialize<SnapshotDocument>(json, options);
            if (doc is null)
            {
                _log.LogWarning("Snapshot file is null or empty.");
                return;
            }

            if (doc.SchemaVersion < 1 || doc.SchemaVersion > 6)
            {
                _log.LogCritical("Unknown snapshot schema version {V}. Expected 1-6. Exiting.", doc.SchemaVersion);
                Environment.Exit(1);
                return;
            }

            // Hydrate bundles
            foreach (var b in doc.Bundles)
            {
                try
                {
                    await _bundleRegistry.RegisterAsync(new BundleDefinition
                    {
                        BundleId = b.BundleId,
                        DataCategory = b.DataCategory,
                        DefaultScope = b.DefaultScope,
                        ActivationMode = b.ActivationMode,
                        RetentionCount = b.RetentionCount,
                        StaleAfter = b.StaleAfter,
                        ChunkSizeBytes = b.ChunkSizeBytes,
                        ScopeSpec = b.ScopeSpec,
                        RequiredForSession = b.RequiredForSession,
                    }, cancellationToken);
                }
                catch (ConflictException) { /* skip duplicate */ }
            }

            // Hydrate intents
            foreach (var i in doc.Intents)
            {
                try
                {
                    var intent = new Intent
                    {
                        IntentId = i.IntentId,
                        AgentId = i.AgentId,
                        BundleId = i.BundleId,
                        Version = i.Version,
                        State = i.State,
                        StageCommandId = i.StageCommandId,
                        ActivateCommandId = i.ActivateCommandId,
                        VerifyCommandId = i.VerifyCommandId,
                        CreatedAt = i.CreatedAt,
                        UpdatedAt = i.UpdatedAt,
                        TargetType = i.TargetType,
                        SourceGroupId = i.SourceGroupId,
                        Kind = i.Kind ?? "Deploy",
                        TransactionId = i.TransactionId,
                        History = i.History.Select(h => new Models.HistoryEntry
                        {
                            At = h.At,
                            State = h.State,
                            Detail = h.Detail,
                        }).ToList(),
                    };
                    await _intentRepo.CreateAsync(intent, cancellationToken);
                }
                catch (ConflictException) { /* skip duplicate */ }
            }

            // Hydrate messages
            foreach (var m in doc.Messages)
            {
                await _messages.EnqueueAsync(new OperatorMessage
                {
                    MessageId = m.MessageId,
                    Severity = m.Severity,
                    Title = m.Title,
                    Detail = m.Detail,
                    CreatedAt = m.CreatedAt,
                    Dismissed = m.Dismissed,
                }, cancellationToken);
            }

            // Phase 3: Hydrate memberships (v1 → treat as empty, v2+ → hydrate)
            if (doc.SchemaVersion >= 2)
            {
                foreach (var ms in doc.Membership)
                {
                    _fleet.HydrateGroup(ms.AgentId, ms.GroupId);
                }
                _log.LogInformation("Hydrated {Count} group memberships from snapshot v{V}", doc.Membership.Count, doc.SchemaVersion);
            }

            // Phase 8: Hydrate sessions (v3+)
            if (doc.SchemaVersion >= 3)
            {
                var sessions = doc.Sessions.Select(s => new RecordingSession
                {
                    SessionId = s.SessionId,
                    Status = Enum.TryParse<SessionStatus>(s.Status, out var st) ? st : SessionStatus.Pending,
                    CreatedAt = s.CreatedAt,
                    UpdatedAt = s.UpdatedAt,
                    UploadIntents = s.UploadIntents.Select(u => new UploadIntentRecord
                    {
                        LogicalNodeId = u.LogicalNodeId,
                        IntentId = u.IntentId,
                        State = u.State,
                    }).ToList(),
                }).ToList();
                _sessionRepo.Preload(sessions);
                _log.LogInformation("Hydrated {Count} recording sessions from snapshot v3", sessions.Count);
            }

            // Phase 9: Hydrate transactions (v4+)
            if (doc.SchemaVersion >= 4)
            {
                foreach (var t in doc.Transactions)
                {
                    if (!Enum.TryParse<TransactionState>(t.State, out var txState)) continue;
                    // Skip terminal transactions — no need to reload them
                    if (txState is TransactionState.Complete or TransactionState.RolledBack or TransactionState.Cancelled)
                        continue;

                    var txRecord = new TxRecord
                    {
                        TransactionId = t.TransactionId,
                        BundleId = t.BundleId,
                        Version = t.Version,
                        Scope = t.Scope,
                        FailurePolicy = Enum.TryParse<FailurePolicy>(t.FailurePolicy, out var fp) ? fp : FailurePolicy.RollbackAll,
                        State = txState,
                        RequiredAgents = new HashSet<string>(t.RequiredAgents, StringComparer.OrdinalIgnoreCase),
                        SubIntentIds = t.SubIntentIds ?? new(),
                        CommitIntentIds = t.CommitIntentIds ?? new(),
                        CreatedAt = t.CreatedAt,
                        PreparedAt = t.PreparedAt,
                        CommittedAt = t.CommittedAt,
                        CompletedAt = t.CompletedAt,
                    };

                    foreach (var kv in t.AgentStates)
                    {
                        txRecord.AgentStates[kv.Key] = new AgentTxMutableState
                        {
                            AgentId = kv.Value.AgentId,
                            Stage = Enum.TryParse<AgentTxStage>(kv.Value.Stage, out var stage) ? stage : AgentTxStage.Pending,
                            PreviousVersion = kv.Value.PreviousVersion,
                            UpdatedAt = kv.Value.UpdatedAt,
                            Error = kv.Value.Error,
                        };
                    }

                    _txService.HydrateFromSnapshot(txRecord);
                }
                _log.LogInformation("Hydrated {Count} non-terminal transactions from snapshot v4", doc.Transactions.Count);
            }

            // Phase 10: Hydrate fleet sync mode (v5+)
            if (doc.SchemaVersion >= 5 && doc.FleetSyncMode is { Enabled: true } fsm)
            {
                var source = Enum.TryParse<SyncSystem.Contracts.FleetSyncEnableSource>(fsm.Source, out var s)
                    ? s : SyncSystem.Contracts.FleetSyncEnableSource.None;
                _fleetSyncMode.HydrateFromSnapshot(fsm.Enabled, fsm.EnabledAt, fsm.ScheduledOffAt, source);
                _log.LogInformation("Hydrated fleet sync mode from snapshot v5 (source={Source})", fsm.Source);
            }

            _log.LogInformation("Rehydrated state from snapshot at {Path} (schema v{V}, {BundleCount} bundles, {IntentCount} intents)",
                snapshotPath, doc.SchemaVersion, doc.Bundles.Count, doc.Intents.Count);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to rehydrate state from snapshot.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
