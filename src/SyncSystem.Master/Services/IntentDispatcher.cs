using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using Microsoft.AspNetCore.SignalR;

namespace SyncSystem.Master.Services;

public interface IIntentDispatcher
{
    Task DispatchStageAsync(Intent intent, CancellationToken ct);
    Task DispatchActivateAsync(Intent intent, CancellationToken ct);
    Task DispatchVerifyAsync(Intent intent, CancellationToken ct);
    Task DispatchCacheWarmAsync(Intent intent, CancellationToken ct);
    Task DispatchCancelAsync(Intent intent, CancellationToken ct);
    // Phase 8: recording dispatches
    Task DispatchRecordingUploadAsync(Intent intent, CancellationToken ct);
    Task DispatchRecordingDownloadAsync(Intent intent, CancellationToken ct);
    Task DispatchEvictSessionAsync(Intent intent, CancellationToken ct);
    // Phase 9: rollback
    Task DispatchRollbackAsync(Intent intent, string previousVersion, CancellationToken ct);
}

public sealed class IntentDispatcher : IIntentDispatcher
{
    private readonly IFleetState _fleet;
    private readonly IIntentRepository _intentRepo;
    private readonly IHubContext<Hubs.SyncHub> _hubContext;
    private readonly IConfiguration _config;

    public IntentDispatcher(
        IFleetState fleet,
        IIntentRepository intentRepo,
        IHubContext<Hubs.SyncHub> hubContext,
        IConfiguration config)
    {
        _fleet = fleet;
        _intentRepo = intentRepo;
        _hubContext = hubContext;
        _config = config;
    }

    public async Task DispatchStageAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null)
        {
            // Agent offline — stays Pending until reconnect
            return;
        }

        var stageCommandId = intent.IntentId + ":stage";
        intent.StageCommandId = stageCommandId;

        var masterBaseUrl = _config["MasterBaseUrl"] ?? "http://localhost:5000";
        _ = masterBaseUrl; // unused after Phase 5 removal of SourceUrl
        var cmd = new Command(stageCommandId, "Stage", intent.BundleId, intent.Version);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Staging", ct: ct);
    }

    public async Task DispatchActivateAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return;

        var activateCommandId = intent.IntentId + ":activate";
        intent.ActivateCommandId = activateCommandId;

        var cmd = new Command(activateCommandId, "Activate", intent.BundleId, intent.Version);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Activating", ct: ct);
    }

    public async Task DispatchVerifyAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return;

        var verifyCommandId = intent.IntentId + ":verify";
        intent.VerifyCommandId = verifyCommandId;

        var cmd = new Command(verifyCommandId, "Verify", intent.BundleId, intent.Version);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Verifying", ct: ct);
    }

    public async Task DispatchCacheWarmAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null)
        {
            // Relay offline — intent stays "Queued" until relay reconnects (best-effort warm)
            return;
        }

        var commandId = intent.IntentId + ":warm";
        intent.StageCommandId = commandId;

        var cmd = new Command(commandId, "CacheWarm", intent.BundleId, intent.Version);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Dispatched", ct: ct);
    }

    public async Task DispatchCancelAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return; // agent offline; bundle state will be cleaned on reconnect

        // Use the activate commandId so the agent can match the PendingActivate row
        var cancelCommandId = intent.ActivateCommandId ?? (intent.IntentId + ":activate");
        var cmd = new Command(cancelCommandId, "Cancel", intent.BundleId, intent.Version);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
    }

    public async Task DispatchRecordingUploadAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return; // agent offline; stays Pending until reconnect

        var commandId = intent.IntentId + ":upload";
        intent.StageCommandId = commandId;

        var cmd = new Command(commandId, "UploadRecording", null, null,
            intent.SessionId, intent.LogicalNodeId, intent.DeclaredFiles);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Executing", ct: ct);
    }

    public async Task DispatchRecordingDownloadAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return;

        var commandId = intent.IntentId + ":download";
        intent.StageCommandId = commandId;

        var cmd = new Command(commandId, "DownloadRecording", null, null,
            intent.SessionId, intent.LogicalNodeId, null);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Executing", ct: ct);
    }

    public async Task DispatchEvictSessionAsync(Intent intent, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return;

        var commandId = intent.IntentId + ":evict";
        intent.StageCommandId = commandId;

        var cmd = new Command(commandId, "EvictSession", null, null,
            intent.SessionId, null, null);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
        await _intentRepo.UpdateStateAsync(intent.IntentId, "Executing", ct: ct);
    }

    public async Task DispatchRollbackAsync(Intent intent, string previousVersion, CancellationToken ct)
    {
        var connId = _fleet.GetConnectionId(intent.AgentId);
        if (connId is null) return; // agent offline; will process on reconnect

        var rollbackCommandId = intent.IntentId + ":rollback";
        var cmd = new Command(rollbackCommandId, "Rollback", intent.BundleId, previousVersion);
        await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
    }
}
