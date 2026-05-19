using Microsoft.AspNetCore.SignalR;
using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Hubs;

public sealed class SyncHub : Hub
{
    private readonly IFleetState _fleet;
    private readonly IIntentRepository _intentRepo;
    private readonly ISnapshotWriter _snapshot;
    private readonly IOperatorMessageQueue _messages;
    private readonly IIntentDispatcher _dispatcher;
    private readonly ISiteConfigStore _config;
    private readonly ISafeWindowCoordinator _coordinator;
    private readonly ISessionService _sessionService;
    private readonly TimeProvider _time;
    private readonly ILogger<SyncHub> _log;

    public SyncHub(
        IFleetState fleet,
        IIntentRepository intentRepo,
        ISnapshotWriter snapshot,
        IOperatorMessageQueue messages,
        IIntentDispatcher dispatcher,
        ISiteConfigStore config,
        ISafeWindowCoordinator coordinator,
        ISessionService sessionService,
        TimeProvider time,
        ILogger<SyncHub> log)
    {
        _fleet = fleet;
        _intentRepo = intentRepo;
        _snapshot = snapshot;
        _messages = messages;
        _dispatcher = dispatcher;
        _config = config;
        _coordinator = coordinator;
        _sessionService = sessionService;
        _time = time;
        _log = log;
    }

    public async Task<RegisterResponse> Register(RegisterRequest req)
    {
        var agentId = req.AgentId;
        var connId = Context.ConnectionId;

        _log.LogInformation("Agent {AgentId} registering (connection {ConnId})", agentId, connId);
        _fleet.RegisterAgent(agentId, connId, req.Capabilities, req.CurrentVersions);

        var pending = await _intentRepo.GetPendingForAgentAsync(agentId);
        var replayed = new List<Command>();
        foreach (var intent in pending)
        {
            // Re-dispatch based on current intent state
            if (intent.State is "StagedOnAgent" or "Activating")
                await _dispatcher.DispatchActivateAsync(intent, Context.ConnectionAborted);
            else if (intent.State == "AwaitingSafeWindow")
            {
                // Re-prime coordinator so it knows this agent is still waiting
                await _coordinator.NotifyAwaitingAsync(agentId, intent.BundleId, Context.ConnectionAborted);
            }
            else if (intent.Kind is "RecordingUpload" or "RecordingDownload" or "EvictSession"
                     && intent.State is "Pending" or "Executing")
            {
                // Re-dispatch recording intents that are in-flight
                if (intent.Kind == "RecordingUpload")
                    await _dispatcher.DispatchRecordingUploadAsync(intent, Context.ConnectionAborted);
                else if (intent.Kind == "RecordingDownload")
                    await _dispatcher.DispatchRecordingDownloadAsync(intent, Context.ConnectionAborted);
                else if (intent.Kind == "EvictSession")
                    await _dispatcher.DispatchEvictSessionAsync(intent, Context.ConnectionAborted);
            }
            else
                await _dispatcher.DispatchStageAsync(intent, Context.ConnectionAborted);
        }

        // Also prime coordinator for any AwaitingSafeWindow bundles reported in CurrentVersions
        if (req.CurrentVersions is not null)
        {
            foreach (var entry in req.CurrentVersions)
            {
                if (entry.State == "AwaitingSafeWindow")
                    await _coordinator.NotifyAwaitingAsync(agentId, entry.BundleId, Context.ConnectionAborted);
            }
        }

        _snapshot.MarkDirty();

        var slice = _config.ComputeSlice(agentId);
        return new RegisterResponse(agentId, _time.GetUtcNow(), replayed, slice);
    }

    public async Task ReportStatus(StatusReport report)
    {
        var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId is null) return;

        _fleet.UpdateBundleStatus(agentId, report);

        // If agent reports ReadyToActivate → dispatch Activate
        if (report.State == "ReadyToActivate")
        {
            // Find an intent in StagedOnAgent state for this agent/bundle
            var intents = await _intentRepo.ListAsync(agentId: agentId, bundleId: report.BundleId);
            var stagingIntent = intents.FirstOrDefault(i => i.State == "StagedOnAgent");
            if (stagingIntent is not null)
            {
                _log.LogInformation("Dispatching Activate for intent {IntentId}", stagingIntent.IntentId);
                await _dispatcher.DispatchActivateAsync(stagingIntent, Context.ConnectionAborted);
            }
        }

        // If agent reports AwaitingSafeWindow → notify coordinator so it can evaluate AND
        if (report.State == "AwaitingSafeWindow" && !string.IsNullOrWhiteSpace(report.BundleId))
        {
            // Update intent state to AwaitingSafeWindow
            var intents = await _intentRepo.ListAsync(agentId: agentId, bundleId: report.BundleId);
            var activatingIntent = intents.FirstOrDefault(i => i.State is "Activating" or "StagedOnAgent");
            if (activatingIntent is not null)
                await _intentRepo.UpdateStateAsync(activatingIntent.IntentId, "AwaitingSafeWindow");

            await _coordinator.NotifyAwaitingAsync(agentId, report.BundleId, Context.ConnectionAborted);
        }

        // If agent leaves AwaitingSafeWindow (Active or ActivationFailed), clean up coordinator
        if (report.State is "Active" or "ActivationFailed" && !string.IsNullOrWhiteSpace(report.BundleId))
        {
            _coordinator.NotifyNotAwaiting(agentId, report.BundleId);
        }
    }

    public async Task AckCommand(CommandAck ack)
    {
        _log.LogInformation("AckCommand: {CommandId} Result={Result}", ack.CommandId, ack.Result);

        // Find the intent by command ID
        var intent = await _intentRepo.FindByCommandIdAsync(ack.CommandId);
        if (intent is null)
        {
            _log.LogWarning("AckCommand: unknown command {CommandId}", ack.CommandId);
            return;
        }

        switch (ack.Result)
        {
            case "Received":
                // Stage received
                if (intent.State == "Staging")
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Executing");
                break;

            case "Complete":
                // CacheWarm intents: relay warmed its cache → mark Complete
                if (intent.Kind == "CacheWarm" && ack.CommandId == intent.StageCommandId)
                {
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Complete");
                    _log.LogInformation("CacheWarm intent {IntentId} complete for relay {AgentId}",
                        intent.IntentId, intent.AgentId);
                    break;
                }

                // Phase 8: recording upload/download/evict complete
                if (intent.Kind is "RecordingUpload" or "RecordingDownload" or "EvictSession")
                {
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Complete");
                    _log.LogInformation("{Kind} intent {IntentId} complete", intent.Kind, intent.IntentId);
                    if (intent.Kind == "RecordingUpload" && intent.SessionId is not null)
                        await _sessionService.RecordUploadCompleteAsync(intent.SessionId, intent.LogicalNodeId ?? 0);
                    break;
                }

                if (ack.CommandId == intent.StageCommandId
                    && intent.State is "Staging" or "Executing")
                {
                    // Stage complete → dispatch Activate
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "StagedOnAgent");
                    _log.LogInformation("Stage complete for intent {IntentId}, dispatching Activate", intent.IntentId);
                    await _dispatcher.DispatchActivateAsync(intent, Context.ConnectionAborted);
                }
                else if (ack.CommandId == intent.ActivateCommandId
                         && intent.State is "Activating" or "StagedOnAgent" or "AwaitingSafeWindow")
                {
                    // Activate complete → intent done
                    // (AwaitingSafeWindow: activation completed after safe-window signal)
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Complete");
                    _log.LogInformation("Intent {IntentId} complete", intent.IntentId);
                }
                else if (ack.CommandId == intent.VerifyCommandId)
                {
                    // Verify complete → Succeeded
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Succeeded");
                    _log.LogInformation("Verify intent {IntentId} succeeded", intent.IntentId);
                }
                break;

            case "Failed":
                if (ack.CommandId == intent.VerifyCommandId)
                {
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "VerificationFailed", ack.ErrorDetail);
                    _log.LogWarning("Verify intent {IntentId} failed: {Detail}", intent.IntentId, ack.ErrorDetail);
                }
                else
                {
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Failed", ack.ErrorDetail);
                    await _messages.EnqueueAsync(new OperatorMessage
                    {
                        MessageId = Guid.NewGuid().ToString(),
                        Severity = "error",
                        Title = "Transfer failed",
                        Detail = ack.ErrorDetail ?? "No detail",
                        CreatedAt = _time.GetUtcNow(),
                    });
                }
                break;

            case "NotApplicable":
                // Activation not applicable (bundle not ready) — mark complete
                if (ack.CommandId == intent.ActivateCommandId)
                    await _intentRepo.UpdateStateAsync(intent.IntentId, "Complete");
                break;
        }
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
        if (agentId is not null)
        {
            _log.LogInformation("Agent {AgentId} disconnected", agentId);
            _fleet.MarkUnreachable(agentId);
        }
        return base.OnDisconnectedAsync(exception);
    }
}
