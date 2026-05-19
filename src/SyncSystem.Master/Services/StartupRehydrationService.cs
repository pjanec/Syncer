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

            if (doc.SchemaVersion < 1 || doc.SchemaVersion > 3)
            {
                _log.LogCritical("Unknown snapshot schema version {V}. Expected 1-3. Exiting.", doc.SchemaVersion);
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
                        CreatedAt = i.CreatedAt,
                        UpdatedAt = i.UpdatedAt,
                        TargetType = i.TargetType,
                        SourceGroupId = i.SourceGroupId,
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
