using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Text;
using System.Text.Json;

namespace SyncSystem.Master.Services;

public interface ISnapshotWriter
{
    void MarkDirty();
    DateTimeOffset? DirtyAt { get; }
    bool IsDirty { get; }
    Task FlushAsync(CancellationToken ct);
}

public sealed class SnapshotWriter : ISnapshotWriter
{
    private volatile bool _dirty;
    private DateTimeOffset? _dirtyAt;
    private readonly string _snapshotPath;
    private readonly IServiceProvider _sp;
    private readonly TimeProvider _time;
    private readonly ILogger<SnapshotWriter> _log;
    private readonly object _lock = new();

    // Resolved lazily to break circular DI dependencies
    private IBundleRegistry BundleRegistry => _sp.GetRequiredService<IBundleRegistry>();
    private IPublishedVersionStore VersionStore => _sp.GetRequiredService<IPublishedVersionStore>();
    private IIntentRepository IntentRepo => _sp.GetRequiredService<IIntentRepository>();
    private IOperatorMessageQueue Messages => _sp.GetRequiredService<IOperatorMessageQueue>();
    private IFleetState Fleet => _sp.GetRequiredService<IFleetState>();
    private ISessionRepository SessionRepo => _sp.GetRequiredService<ISessionRepository>();
    private IDeploymentTransactionService TxService => _sp.GetRequiredService<IDeploymentTransactionService>();
    private IFleetSyncModeService FleetSyncMode => _sp.GetRequiredService<IFleetSyncModeService>();

    public SnapshotWriter(
        IConfiguration config,
        IServiceProvider sp,
        TimeProvider time,
        ILogger<SnapshotWriter> log)
    {
        _snapshotPath = config["Snapshot:Path"] ?? "";
        _sp = sp;
        _time = time;
        _log = log;
    }

    public void MarkDirty()
    {
        lock (_lock)
        {
            if (!_dirty) _dirtyAt = _time.GetUtcNow();
            _dirty = true;
        }
    }

    public DateTimeOffset? DirtyAt => _dirtyAt;
    public bool IsDirty => _dirty;

    public async Task FlushAsync(CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(_snapshotPath)) return;

        try
        {
            var dir = Path.GetDirectoryName(_snapshotPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var state = BuildSnapshot();
            var options = new JsonSerializerOptions
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            };
            var json = JsonSerializer.Serialize(state, options);
            var tmp = _snapshotPath + ".tmp";
            await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, ct);
            File.Move(tmp, _snapshotPath, overwrite: true);

            lock (_lock)
            {
                _dirty = false;
                _dirtyAt = null;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to write snapshot to {Path}", _snapshotPath);
        }
    }

    private SnapshotDocument BuildSnapshot()
    {
        var fsm = FleetSyncMode.Current;
        return new SnapshotDocument
        {
            SchemaVersion = 6,
            SnapshotAt = _time.GetUtcNow(),
            Bundles = BundleRegistry.ListAll().Select(b => new BundleSnapshot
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
            }).ToList(),
            PublishedVersions = VersionStore.GetAll().Select(v => new VersionSnapshot
            {
                BundleId = v.BundleId,
                Version = v.Version,
                PublishedAt = v.PublishedAt,
                GroupHash = v.GroupHash,
                ManifestPath = v.ManifestPath,
            }).ToList(),
            Intents = IntentRepo.GetAll().Select(i => new IntentSnapshot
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
                Kind = i.Kind,
                TransactionId = i.TransactionId,
                History = i.History.Select(h => new HistorySnapshot
                {
                    At = h.At,
                    State = h.State,
                    Detail = h.Detail,
                }).ToList(),
            }).ToList(),
            Messages = Messages.GetAll().Select(m => new MessageSnapshot
            {
                MessageId = m.MessageId,
                Severity = m.Severity,
                Title = m.Title,
                Detail = m.Detail,
                CreatedAt = m.CreatedAt,
                Dismissed = m.Dismissed,
            }).ToList(),
            Membership = Fleet.GetAllMemberships()
                .Where(m => m.GroupId is not null)
                .Select(m => new MembershipSnapshot { AgentId = m.AgentId, GroupId = m.GroupId! })
                .ToList(),
            Sessions = SessionRepo.ListAsync().GetAwaiter().GetResult().Select(s => new SessionSnapshot
            {
                SessionId = s.SessionId,
                Status = s.Status.ToString(),
                CreatedAt = s.CreatedAt,
                UpdatedAt = s.UpdatedAt,
                UploadIntents = s.UploadIntents.Select(u => new UploadIntentSnapshot
                {
                    LogicalNodeId = u.LogicalNodeId,
                    IntentId = u.IntentId,
                    State = u.State,
                }).ToList(),
            }).ToList(),
            Transactions = TxService.GetAllForSnapshot().Select(t => new TransactionSnapshot
            {
                TransactionId = t.TransactionId,
                BundleId = t.BundleId,
                Version = t.Version,
                Scope = t.Scope,
                FailurePolicy = t.FailurePolicy.ToString(),
                State = t.State.ToString(),
                RequiredAgents = t.RequiredAgents.ToList(),
                SubIntentIds = t.SubIntentIds,
                CommitIntentIds = t.CommitIntentIds,
                CreatedAt = t.CreatedAt,
                PreparedAt = t.PreparedAt,
                CommittedAt = t.CommittedAt,
                CompletedAt = t.CompletedAt,
                AgentStates = t.AgentStates.ToDictionary(
                    kv => kv.Key,
                    kv => new AgentTxStateSnapshot
                    {
                        AgentId = kv.Value.AgentId,
                        Stage = kv.Value.Stage.ToString(),
                        PreviousVersion = kv.Value.PreviousVersion,
                        UpdatedAt = kv.Value.UpdatedAt,
                        Error = kv.Value.Error,
                    }),
            }).ToList(),
            // Phase 10: fleet sync mode
            FleetSyncMode = fsm.Enabled ? new FleetSyncModeSnapshot
            {
                Enabled = true,
                EnabledAt = fsm.EnabledAt,
                ScheduledOffAt = fsm.ScheduledOffAt,
                Source = fsm.Source.ToString(),
            } : null,
        };
    }
}

public sealed class SnapshotDocument
{
    public int SchemaVersion { get; set; } = 6;
    public DateTimeOffset SnapshotAt { get; set; }
    public List<BundleSnapshot> Bundles { get; set; } = new();
    public List<VersionSnapshot> PublishedVersions { get; set; } = new();
    public List<IntentSnapshot> Intents { get; set; } = new();
    public List<MessageSnapshot> Messages { get; set; } = new();
    // Phase 3
    public List<MembershipSnapshot> Membership { get; set; } = new();
    // Phase 8
    public List<SessionSnapshot> Sessions { get; set; } = new();
    // Phase 9
    public List<TransactionSnapshot> Transactions { get; set; } = new();
    // Phase 10
    public FleetSyncModeSnapshot? FleetSyncMode { get; set; }
    // Phase 11
    public DateTimeOffset? GcLastScheduledRun { get; set; }
}

// Phase 10
public sealed class FleetSyncModeSnapshot
{
    public bool Enabled { get; set; }
    public DateTimeOffset? EnabledAt { get; set; }
    public DateTimeOffset? ScheduledOffAt { get; set; }
    public string Source { get; set; } = "None";
}

public sealed class BundleSnapshot
{
    public string BundleId { get; set; } = "";
    public string DataCategory { get; set; } = "";
    public string DefaultScope { get; set; } = "";
    public string ActivationMode { get; set; } = "";
    public int RetentionCount { get; set; }
    public string StaleAfter { get; set; } = "";
    public int ChunkSizeBytes { get; set; }
    public SyncSystem.Contracts.BundleScopeSpec? ScopeSpec { get; set; }
    public bool RequiredForSession { get; set; } = false;
}

public sealed class VersionSnapshot
{
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTimeOffset PublishedAt { get; set; }
    public string GroupHash { get; set; } = "";
    public string ManifestPath { get; set; } = "";
}

public sealed class IntentSnapshot
{
    public string IntentId { get; set; } = "";
    public string AgentId { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string State { get; set; } = "";
    public string? StageCommandId { get; set; }
    public string? ActivateCommandId { get; set; }
    public string? VerifyCommandId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? TargetType { get; set; }
    public string? SourceGroupId { get; set; }
    public string Kind { get; set; } = "Deploy";
    public string? TransactionId { get; set; }
    public List<HistorySnapshot> History { get; set; } = new();
}

public sealed class HistorySnapshot
{
    public DateTimeOffset At { get; set; }
    public string State { get; set; } = "";
    public string? Detail { get; set; }
}

public sealed class MessageSnapshot
{
    public string MessageId { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Title { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public bool Dismissed { get; set; }
}

public sealed class MembershipSnapshot
{
    public string AgentId { get; set; } = "";
    public string GroupId { get; set; } = "";
}

public sealed class SessionSnapshot
{
    public string SessionId { get; set; } = "";
    public string Status { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<UploadIntentSnapshot> UploadIntents { get; set; } = new();
}

public sealed class UploadIntentSnapshot
{
    public int LogicalNodeId { get; set; }
    public string IntentId { get; set; } = "";
    public string State { get; set; } = "";
}

// Phase 9 snapshot classes
public sealed class TransactionSnapshot
{
    public string TransactionId { get; set; } = "";
    public string BundleId { get; set; } = "";
    public string Version { get; set; } = "";
    public string Scope { get; set; } = "";
    public string FailurePolicy { get; set; } = "RollbackAll";
    public string State { get; set; } = "Preparing";
    public List<string> RequiredAgents { get; set; } = new();
    public Dictionary<string, AgentTxStateSnapshot> AgentStates { get; set; } = new();
    public List<string> SubIntentIds { get; set; } = new();
    public List<string> CommitIntentIds { get; set; } = new();
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? PreparedAt { get; set; }
    public DateTimeOffset? CommittedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
}

public sealed class AgentTxStateSnapshot
{
    public string AgentId { get; set; } = "";
    public string Stage { get; set; } = "Pending";
    public string? PreviousVersion { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? Error { get; set; }
}
