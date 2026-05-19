using SyncSystem.Contracts;

namespace SyncSystem.Agent;

public sealed class SyncAgentWorker : BackgroundService
{
    private readonly IHubProxy _hub;
    private readonly StateMachineRunner _stateMachine;
    private readonly AgentDb _db;
    private readonly AgentSliceManager _sliceManager;
    private readonly IConfiguration _config;
    private readonly ILogger<SyncAgentWorker> _log;
    private readonly IRecordingUploadRepository? _recordingRepo;
    private readonly RecordingCommandHandler? _recordingHandler;

    public SyncAgentWorker(
        IHubProxy hub,
        StateMachineRunner stateMachine,
        AgentDb db,
        AgentSliceManager sliceManager,
        IConfiguration config,
        ILogger<SyncAgentWorker> log,
        IRecordingUploadRepository? recordingRepo = null,
        RecordingCommandHandler? recordingHandler = null)
    {
        _hub              = hub;
        _stateMachine     = stateMachine;
        _db               = db;
        _sliceManager     = sliceManager;
        _config           = config;
        _log              = log;
        _recordingRepo    = recordingRepo;
        _recordingHandler = recordingHandler;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Initialize DB
        await _db.InitializeAsync(stoppingToken);

        // Load cached slice (may be empty on first boot)
        _sliceManager.LoadFromCache();

        // Wire hub command handler
        _hub.OnCommand += async cmd =>
        {
            _log.LogInformation("Enqueuing command {Action} {CommandId}", cmd.Action, cmd.CommandId);
            await _stateMachine.CommandWriter.WriteAsync(cmd, stoppingToken);
        };

        // Wire safe-window signal handler
        _hub.OnSignalSafeWindow += async msg =>
        {
            _log.LogInformation("SafeWindow signal: bundle={BundleId} open={Open}", msg.BundleId, msg.WindowOpen);
            await _stateMachine.SignalSafeWindowAsync(msg.BundleId, msg.WindowOpen, stoppingToken);
        };

        // Phase 10: fleet sync mode
        _hub.OnSetFleetSyncMode += async msg =>
        {
            _log.LogInformation("FleetSyncMode: enabled={Enabled} scheduledOffAt={OffAt}", msg.Enabled, msg.ScheduledOffAt);
            await _sliceManager.ApplyFleetSyncModeAsync(msg, stoppingToken);
            await Task.CompletedTask;
        };

        // Build registration request once
        var agentId = _config["AgentId"] ?? "unknown";
        var capabilities = _config.GetSection("Capabilities").Get<List<string>>() ?? new List<string>();

        async Task RegisterAsync(CancellationToken ct)
        {
            try
            {
                var installedVersions = await GetInstalledVersionsAsync(ct);
                var activeUploads = _recordingRepo is not null
                    ? await _recordingRepo.GetActiveProgressAsync(ct)
                    : null;
                var request = new RegisterRequest(agentId, capabilities, installedVersions, activeUploads);
                var response = await _hub.RegisterAsync(request, ct);
                _log.LogInformation("Registered with master. AgentId={AgentId}", response.AssignedAgentId);

                // Apply slice received during registration
                if (response.Slice is not null && !string.IsNullOrEmpty(response.Slice.ConfigVersion))
                {
                    await _sliceManager.ApplyAsync(response.Slice, ct);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                _log.LogError(ex, "Registration failed");
            }
        }

        // Re-register whenever SignalR reconnects (master restart scenario)
        _hub.Reconnected += _ => RegisterAsync(stoppingToken);

        // Recover in-progress recording uploads
        if (_recordingHandler is not null)
            await _recordingHandler.RecoverRecordingJobsAsync(stoppingToken);

        // Connect with retry
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _hub.ConnectAsync(stoppingToken);
                break;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Failed to connect to master hub, retrying in 5s...");
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }

        // Initial registration
        await RegisterAsync(stoppingToken);

        // Wait until stopped
        await stoppingToken.WhenCancelled();
    }

    private async Task<IReadOnlyList<InstalledVersionInfo>> GetInstalledVersionsAsync(CancellationToken ct)
    {
        var all = await _db.GetAllInstalledVersionsAsync(ct);
        var result = all.Select(v => new InstalledVersionInfo(v.BundleId, v.Version, v.GroupHash, v.InstalledAt, "Active")).ToList();

        // Also include bundles that are currently awaiting a safe-window signal
        // so the master can replay coordinator NotifyAwaiting for them on reconnect.
        var bundleStates = await _db.GetAllBundleStatesAsync(ct);
        var awaitingBundles = bundleStates.Where(s => s.State == "AwaitingSafeWindow").ToList();
        foreach (var bs in awaitingBundles)
        {
            if (bs.StagedVersion is null) continue;
            // Avoid duplicating if the bundle is already in result (unlikely but safe)
            if (result.Any(r => r.BundleId == bs.BundleId && r.Version == bs.StagedVersion)) continue;
            result.Add(new InstalledVersionInfo(bs.BundleId, bs.StagedVersion, "", DateTimeOffset.MinValue, "AwaitingSafeWindow"));
        }

        return result;
    }
}

// Extension to wait for cancellation token
file static class CancellationTokenExtensions
{
    public static Task WhenCancelled(this CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>();
        ct.Register(() => tcs.TrySetResult(true));
        return tcs.Task;
    }
}
