using System.Threading.Channels;
using SyncSystem.Cache;
using SyncSystem.Contracts;
using SyncSystem.Manifest;

namespace SyncSystem.Agent;

public sealed class StateMachineRunner : BackgroundService
{
    private readonly Channel<Command> _channel;
    private readonly IHubProxy _hub;
    private readonly AgentDb _db;
    private readonly ITransferEngine _transfer;
    private readonly ChunkedHugeFileEngine _chunkedEngine;
    private readonly IZipExtractVerifier _verifier;
    private readonly IActivator _activator;
    private readonly AgentSliceManager _sliceManager;
    private readonly IConfiguration _config;
    private readonly TimeProvider _time;
    private readonly ILogger<StateMachineRunner> _log;
    private readonly ICacheCoordinator? _relayCache;
    private readonly RecordingCommandHandler? _recordingHandler;
    private readonly AgentBundleGcService? _bundleGcService;

    public ChannelWriter<Command> CommandWriter => _channel.Writer;

    private const int MaxStageRetries = 3;

    public StateMachineRunner(
        IHubProxy hub,
        AgentDb db,
        ITransferEngine transfer,
        ChunkedHugeFileEngine chunkedEngine,
        IZipExtractVerifier verifier,
        IActivator activator,
        AgentSliceManager sliceManager,
        IConfiguration config,
        TimeProvider time,
        ILogger<StateMachineRunner> log,
        ICacheCoordinator? relayCache = null,
        RecordingCommandHandler? recordingHandler = null,
        AgentBundleGcService? bundleGcService = null)
    {
        _hub              = hub;
        _recordingHandler = recordingHandler;
        _bundleGcService  = bundleGcService;
        _db            = db;
        _transfer      = transfer;
        _chunkedEngine = chunkedEngine;
        _verifier      = verifier;
        _activator     = activator;
        _sliceManager  = sliceManager;
        _config        = config;
        _time          = time;
        _log           = log;
        _relayCache    = relayCache;

        _channel = Channel.CreateUnbounded<Command>(new UnboundedChannelOptions
        {
            SingleReader = true,
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("StateMachineRunner started");

        await foreach (var cmd in _channel.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                switch (cmd.Action)
                {
                    case "Stage":
                        await HandleStageAsync(cmd, stoppingToken);
                        break;
                    case "Activate":
                        await HandleActivateAsync(cmd, stoppingToken);
                        break;
                    case "Cancel":
                        await HandleCancelAsync(cmd, stoppingToken);
                        break;
                    case "Verify":
                        await HandleVerifyAsync(cmd, stoppingToken);
                        break;
                    case "Rollback":
                        await HandleRollbackAsync(cmd, stoppingToken);
                        break;
                    case "CacheWarm":
                        await HandleCacheWarmAsync(cmd, stoppingToken);
                        break;
                    case "UploadRecording":
                        if (_recordingHandler is not null)
                            await _recordingHandler.HandleUploadRecordingAsync(cmd, stoppingToken);
                        else _log.LogWarning("RecordingCommandHandler not registered");
                        break;
                    case "DownloadRecording":
                        if (_recordingHandler is not null)
                            await _recordingHandler.HandleDownloadRecordingAsync(cmd, stoppingToken);
                        else _log.LogWarning("RecordingCommandHandler not registered");
                        break;
                    case "EvictSession":
                        if (_recordingHandler is not null)
                            await _recordingHandler.HandleEvictSessionAsync(cmd, stoppingToken);
                        else _log.LogWarning("RecordingCommandHandler not registered");
                        break;
                    case "RunGarbageCollection":
                        if (_bundleGcService is not null)
                            await HandleRunGarbageCollectionAsync(cmd, stoppingToken);
                        else _log.LogWarning("AgentBundleGcService not registered, ignoring RunGarbageCollection");
                        break;
                    default:
                        _log.LogWarning("Unknown command action: {Action}", cmd.Action);
                        break;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _log.LogError(ex, "Unhandled error in state machine for command {CommandId}", cmd.CommandId);
                await SafeAckAsync(cmd.CommandId, "Failed", ex.Message, stoppingToken);
            }
        }

        _log.LogInformation("StateMachineRunner stopped");
    }

    private async Task HandleStageAsync(Command cmd, CancellationToken ct)
    {
        _log.LogInformation("Handling Stage: {CommandId} bundle={BundleId} ver={Version}", cmd.CommandId, cmd.BundleId ?? "", cmd.Version ?? "");

        if (string.IsNullOrWhiteSpace(cmd.BundleId) || string.IsNullOrWhiteSpace(cmd.Version))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", "Missing BundleId or Version", ct);
            return;
        }

        var bundleId = cmd.BundleId!;
        var version  = cmd.Version!;

        // Persist intent
        await _db.UpsertPendingIntentAsync(new PendingIntentRow
        {
            CommandId  = cmd.CommandId,
            Kind       = "Stage",
            BundleId   = bundleId,
            Version    = version,
            SourceUrl  = "",   // URL is resolved dynamically from slice; not stored
            State      = "Received",
            ReceivedAt = _time.GetUtcNow(),
            UpdatedAt  = _time.GetUtcNow(),
        }, ct);

        await SafeAckAsync(cmd.CommandId, "Received", null, ct);

        // Update bundle state: Staging
        await _db.UpsertBundleStateAsync(new BundleStateRow
        {
            BundleId      = bundleId,
            State         = "Staging",
            StagedVersion = version,
            UpdatedAt     = _time.GetUtcNow(),
        }, ct);

        var dataRoot = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;

        // versionDir and manifest path are always the same regardless of container type.
        var versionDir          = Path.Combine(dataRoot, "versions", bundleId, version);
        var versionManifestPath = Path.Combine(versionDir, "manifest.json");

        // Retry loop
        Exception? lastEx = null;
        for (int attempt = 1; attempt <= MaxStageRetries; attempt++)
        {
            // Re-read the current upstream URL at the start of each attempt (relay may have changed)
            var baseUrl     = _sliceManager.Current.DataSource.Url;
            var manifestUrl = $"{baseUrl}/content/bundles/{bundleId}/{version}/manifest.json";

            try
            {
                _log.LogInformation("Stage attempt {Attempt}/{Max} for {BundleId}@{Version} from {Url}",
                    attempt, MaxStageRetries, bundleId, version, baseUrl);

                // Step 1: fetch manifest
                var manifestBytes = await FetchManifestAsync(manifestUrl, ct);
                var manifest      = ManifestSerializer.Deserialize(manifestBytes);

                // Write manifest for reference
                Directory.CreateDirectory(versionDir);
                await File.WriteAllBytesAsync(versionManifestPath, manifestBytes, ct);

                // Step 2: select engine + download
                var engine     = SelectEngine(manifest);
                var isRawChunk = manifest.Container == ContainerKind.None && manifest.Chunks?.Count > 0;

                string stagingPath;
                string sourceUrl;
                if (isRawChunk)
                {
                    var fileName = manifest.File?.Name
                        ?? throw new InvalidOperationException("Raw manifest missing File.Name");
                    stagingPath = Path.Combine(dataRoot, "staging", bundleId, version, fileName);
                    sourceUrl   = $"{baseUrl}/content/bundles/{bundleId}/{version}/{fileName}";
                }
                else
                {
                    stagingPath = Path.Combine(dataRoot, "staging", bundleId, version, "bundle.zip");
                    sourceUrl   = $"{baseUrl}/content/bundles/{bundleId}/{version}/bundle.zip";
                }

                var jobRow = await _db.GetOrCreateTransferJobAsync(
                    cmd.CommandId, bundleId, version, sourceUrl, stagingPath, ct);

                var job = new TransferJob(
                    CommandId:       cmd.CommandId,
                    BundleId:        bundleId,
                    Version:         version,
                    SourceUrl:       sourceUrl,
                    StagingPath:     stagingPath,
                    BytesDownloaded: jobRow.BytesDone,
                    Manifest:        isRawChunk ? manifest : null);

                var transferResult = await engine.DownloadAsync(
                    job,
                    new Progress<TransferProgress>(p =>
                    {
                        _ = _db.UpdateTransferJobProgressAsync(cmd.CommandId, p.BytesPulled, p.BytesTotal, "Active", CancellationToken.None);
                    }),
                    ct);

                if (!transferResult.Success)
                {
                    var msg = transferResult.ErrorDetail ?? "Transfer failed";
                    if (transferResult.Permanent)
                        throw new InvalidOperationException($"Permanent transfer error: {msg}");
                    throw new IOException($"Transient transfer error: {msg}");
                }

                await _db.UpdateTransferJobProgressAsync(
                    cmd.CommandId, transferResult.BytesPulled, transferResult.BytesPulled, "Complete", ct);

                if (isRawChunk)
                {
                    // Raw bundles: no extraction — move the file directly to versions dir.
                    var destFilePath = Path.Combine(versionDir, manifest.File!.Name);
                    if (File.Exists(destFilePath)) File.Delete(destFilePath);
                    File.Move(stagingPath, destFilePath);
                }
                else
                {
                    // Zip bundles: extract and verify, then move archive.
                    var extractedDir = Path.Combine(versionDir, "extracted");
                    if (Directory.Exists(extractedDir)) Directory.Delete(extractedDir, recursive: true);

                    var verifyResult = await _verifier.ExtractAndVerifyAsync(
                        stagingPath,
                        manifest,
                        extractedDir,
                        new Progress<(long extracted, long total)>(p =>
                            _log.LogDebug("Extracting: {Done}/{Total}", p.extracted, p.total)),
                        ct);

                    if (!verifyResult.Success)
                        throw new InvalidDataException($"Verification failed: {verifyResult.Detail}");

                    var destZipPath = Path.Combine(versionDir, "bundle.zip");
                    if (File.Exists(destZipPath)) File.Delete(destZipPath);
                    File.Move(stagingPath, destZipPath);
                }

                lastEx = null;
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) when (ex is InvalidOperationException)
            {
                // Permanent error — no retry
                lastEx = ex;
                _log.LogError(ex, "Permanent stage failure for {BundleId}@{Version}", bundleId, version);
                break;
            }
            catch (Exception ex)
            {
                lastEx = ex;
                _log.LogWarning(ex, "Stage attempt {Attempt} failed for {BundleId}@{Version}",
                    attempt, bundleId, version);
                if (attempt < MaxStageRetries)
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 2), ct);
            }
        }

        if (lastEx is not null)
        {
            await _db.UpdatePendingIntentStateAsync(cmd.CommandId, "Failed", ct);
            await _db.UpsertBundleStateAsync(new BundleStateRow
            {
                BundleId  = bundleId,
                State     = "StageFailed",
                UpdatedAt = _time.GetUtcNow(),
            }, ct);
            await SafeAckAsync(cmd.CommandId, "Failed", lastEx.Message, ct);
            return;
        }

        // Record installed version
        await _db.UpsertInstalledVersionAsync(new InstalledVersionRow
        {
            BundleId    = bundleId,
            Version     = version,
            GroupHash   = "",
            LocalPath   = versionDir,
            InstalledAt = _time.GetUtcNow(),
        }, ct);

        await _db.UpsertBundleStateAsync(new BundleStateRow
        {
            BundleId      = bundleId,
            State         = "ReadyToActivate",
            StagedVersion = version,
            UpdatedAt     = _time.GetUtcNow(),
        }, ct);

        await _db.UpdatePendingIntentStateAsync(cmd.CommandId, "Complete", ct);

        // Report ReadyToActivate
        await SafeReportAsync(bundleId, version, "ReadyToActivate", 100, ct);
        await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
    }

    private async Task HandleActivateAsync(Command cmd, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(cmd.BundleId) || string.IsNullOrWhiteSpace(cmd.Version))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", "Missing BundleId or Version", ct);
            return;
        }

        var bundleIdA = cmd.BundleId!;
        var versionA  = cmd.Version!;
        _log.LogInformation("Handling Activate: {CommandId} bundle={BundleId} ver={Version}", cmd.CommandId, bundleIdA, versionA);

        // Read manifest to detect cooperative mode
        var dataRoot          = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        var versionManifestPath = Path.Combine(dataRoot, "versions", bundleIdA, versionA, "manifest.json");
        ActivationMode activationMode = ActivationMode.AtomicDirectorySwap;
        if (File.Exists(versionManifestPath))
        {
            try
            {
                var bytes = await File.ReadAllBytesAsync(versionManifestPath, ct);
                var manifest = ManifestSerializer.Deserialize(bytes);
                activationMode = manifest.Activation.Mode;
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "Could not read manifest for {BundleId}@{Version}; using default activation mode", bundleIdA, versionA);
            }
        }

        if (activationMode == ActivationMode.CooperativeHotSwap)
        {
            // Cooperative mode: park the bundle in AwaitingSafeWindow and wait for a signal
            _log.LogInformation("Cooperative mode: entering AwaitingSafeWindow for {BundleId}@{Version}", bundleIdA, versionA);

            await _db.RecordPendingActivateAsync(bundleIdA, versionA, cmd.CommandId, ct);

            await _db.UpsertBundleStateAsync(new BundleStateRow
            {
                BundleId      = bundleIdA,
                State         = "AwaitingSafeWindow",
                StagedVersion = versionA,
                UpdatedAt     = _time.GetUtcNow(),
            }, ct);

            await SafeAckAsync(cmd.CommandId, "Received", null, ct);

            // Report state to master so it can update intent state
            await SafeReportAsync(bundleIdA, versionA, "AwaitingSafeWindow", null, ct);
            return;
        }

        // Non-cooperative: immediate activation
        await ExecuteActivationAsync(cmd.CommandId, bundleIdA, versionA, dataRoot, ct);
    }

    /// <summary>Called by SyncAgentWorker when a SignalSafeWindow message arrives and windowOpen==true.</summary>
    public async Task SignalSafeWindowAsync(string bundleId, bool windowOpen, CancellationToken ct)
    {
        if (!windowOpen)
        {
            _log.LogInformation("SafeWindow closed for {BundleId} — staying in AwaitingSafeWindow", bundleId);
            return;
        }

        _log.LogInformation("SafeWindow opened for {BundleId} — beginning cooperative activation", bundleId);

        var pendingActivate = await _db.GetPendingActivateAsync(bundleId, ct);
        if (pendingActivate is null)
        {
            _log.LogWarning("SafeWindow signal for {BundleId} but no PendingActivate record found", bundleId);
            return;
        }

        var dataRoot = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        await ExecuteActivationAsync(pendingActivate.CommandId, bundleId, pendingActivate.Version, dataRoot, ct);
        await _db.DeletePendingActivateAsync(bundleId, ct);
    }

    private async Task ExecuteActivationAsync(string commandId, string bundleIdA, string versionA, string dataRoot, CancellationToken ct)
    {
        var versionDir   = Path.Combine(dataRoot, "versions", bundleIdA, versionA);
        var extractedDir = Path.Combine(versionDir, "extracted");
        var junctionPath = Path.Combine(dataRoot, "active", bundleIdA);

        // For raw bundles (no extracted/ dir), use the version directory itself.
        string activationSourceDir;
        if (Directory.Exists(extractedDir))
        {
            activationSourceDir = extractedDir;
        }
        else if (Directory.Exists(versionDir))
        {
            activationSourceDir = versionDir;
        }
        else
        {
            await SafeAckAsync(commandId, "Failed",
                $"Neither extracted/ nor version dir found for {bundleIdA}@{versionA}", ct);
            return;
        }

        // Ensure junction parent exists
        Directory.CreateDirectory(Path.GetDirectoryName(junctionPath)!);

        try
        {
            await _activator.ActivateAsync(bundleIdA, versionA, activationSourceDir, junctionPath, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Activation failed for {BundleId}@{Version}", bundleIdA, versionA);
            await _db.UpsertBundleStateAsync(new BundleStateRow
            {
                BundleId  = bundleIdA,
                State     = "ActivationFailed",
                UpdatedAt = _time.GetUtcNow(),
            }, ct);
            await SafeAckAsync(commandId, "Failed", ex.Message, ct);
            return;
        }

        // Ack Complete to master FIRST (InvokeAsync waits for server to process).
        // This ensures master records "Complete" before the local DB is updated to "Active",
        // so any test that sees agent DB=="Active" is guaranteed master is already "Complete".
        await SafeAckAsync(commandId, "Complete", null, ct);

        await _db.UpsertBundleStateAsync(new BundleStateRow
        {
            BundleId      = bundleIdA,
            State         = "Active",
            ActiveVersion = versionA,
            StagedVersion = null,
            UpdatedAt     = _time.GetUtcNow(),
        }, ct);

        await SafeReportAsync(bundleIdA, versionA, "Active", null, ct);
    }

    private async Task HandleRollbackAsync(Command cmd, CancellationToken ct)
    {
        _log.LogInformation("Handling Rollback: {CommandId} bundle={BundleId} targetVersion={Version}", cmd.CommandId, cmd.BundleId ?? "", cmd.Version ?? "");

        if (string.IsNullOrWhiteSpace(cmd.BundleId) || string.IsNullOrWhiteSpace(cmd.Version))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", "Missing BundleId or Version", ct);
            return;
        }

        var bundleId        = cmd.BundleId!;
        var targetVersion   = cmd.Version!;
        var dataRoot        = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;

        var currentState = await _db.GetBundleStateAsync(bundleId, ct);

        // If already on target version, no-op
        if (currentState?.ActiveVersion == targetVersion)
        {
            _log.LogInformation("Rollback no-op: bundle {BundleId} already active on {Version}", bundleId, targetVersion);
            await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
            return;
        }

        // Re-activate the target (previous) version via the same activation path
        await ExecuteActivationAsync(cmd.CommandId, bundleId, targetVersion, dataRoot, ct);
    }

    private async Task HandleCancelAsync(Command cmd, CancellationToken ct)
    {
        _log.LogInformation("Handling Cancel: {CommandId}", cmd.CommandId);

        // If the bundle is in AwaitingSafeWindow for this command, revert to ReadyToActivate
        // so the agent is back in a stable state if the cancel was triggered by the safe-window
        // coordinator deciding not to proceed.
        if (!string.IsNullOrWhiteSpace(cmd.BundleId))
        {
            var bundleState = await _db.GetBundleStateAsync(cmd.BundleId!, ct);
            if (bundleState?.State == "AwaitingSafeWindow")
            {
                var pending = await _db.GetPendingActivateAsync(cmd.BundleId!, ct);
                if (pending?.CommandId == cmd.CommandId)
                {
                    await _db.DeletePendingActivateAsync(cmd.BundleId!, ct);
                    await _db.UpsertBundleStateAsync(new BundleStateRow
                    {
                        BundleId      = cmd.BundleId!,
                        State         = "ReadyToActivate",
                        StagedVersion = bundleState.StagedVersion,
                        UpdatedAt     = _time.GetUtcNow(),
                    }, ct);
                }
            }
        }

        await _db.UpdatePendingIntentStateAsync(cmd.CommandId, "Cancelled", ct);
        await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
    }

    private async Task HandleVerifyAsync(Command cmd, CancellationToken ct)
    {
        _log.LogInformation("Handling Verify: {CommandId} bundle={BundleId}", cmd.CommandId, cmd.BundleId ?? "");

        var bundleId = cmd.BundleId;
        if (string.IsNullOrWhiteSpace(bundleId))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", "Missing BundleId", ct);
            return;
        }

        await SafeAckAsync(cmd.CommandId, "Received", null, ct);

        var dataRoot = _config["Paths:DataRoot"] ?? AppContext.BaseDirectory;

        // Resolve active version from DB
        var bundleState = await _db.GetBundleStateAsync(bundleId, ct);
        var version = bundleState?.ActiveVersion;
        if (string.IsNullOrWhiteSpace(version))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", $"No active version for bundle '{bundleId}'", ct);
            return;
        }

        var versionDir     = Path.Combine(dataRoot, "versions", bundleId, version);
        var extractedDir   = Path.Combine(versionDir, "extracted");
        var manifestPath   = Path.Combine(versionDir, "manifest.json");

        if (!File.Exists(manifestPath))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", $"manifest.json not found: {manifestPath}", ct);
            return;
        }

        try
        {
            var manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct);
            var manifest      = ManifestSerializer.Deserialize(manifestBytes);

            // Raw bundles: only check file size (chunk-level verification was already done during transfer).
            if (manifest.Container == ContainerKind.None && manifest.File is not null)
            {
                var rawFilePath = Path.Combine(versionDir, manifest.File.Name);
                if (!File.Exists(rawFilePath))
                {
                    await SafeAckAsync(cmd.CommandId, "Failed", $"Raw file not found: {rawFilePath}", ct);
                    return;
                }
                var fi = new System.IO.FileInfo(rawFilePath);
                if (fi.Length != manifest.File.Size)
                {
                    await SafeAckAsync(cmd.CommandId, "Failed",
                        $"File size mismatch: expected={manifest.File.Size} actual={fi.Length}", ct);
                    return;
                }
                await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
                return;
            }

            // Zip bundles: re-hash each extracted file.
            if (!Directory.Exists(extractedDir))
            {
                await SafeAckAsync(cmd.CommandId, "Failed", $"Extracted directory not found: {extractedDir}", ct);
                return;
            }

            foreach (var fe in manifest.Files)
            {
                var filePath = Path.Combine(extractedDir, fe.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(filePath))
                {
                    await SafeAckAsync(cmd.CommandId, "Failed", $"File missing: {fe.RelativePath}", ct);
                    return;
                }

                var fileBytes  = await File.ReadAllBytesAsync(filePath, ct);
                var actualHash = System.Security.Cryptography.SHA256.HashData(fileBytes);
                var actualHex  = Convert.ToHexString(actualHash).ToLowerInvariant();

                var expectedHex = fe.Hash.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                    ? fe.Hash[7..].ToLowerInvariant()
                    : fe.Hash.ToLowerInvariant();

                if (!string.Equals(actualHex, expectedHex, StringComparison.OrdinalIgnoreCase))
                {
                    await SafeAckAsync(cmd.CommandId, "Failed",
                        $"Hash mismatch for '{fe.RelativePath}': expected={expectedHex}, actual={actualHex}", ct);
                    return;
                }
            }

            await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Verify failed for {BundleId}@{Version}", bundleId, version);
            await SafeAckAsync(cmd.CommandId, "Failed", ex.Message, ct);
        }
    }

    private async Task<byte[]> FetchManifestAsync(string manifestUrl, CancellationToken ct)
    {
        using var http = new System.Net.Http.HttpClient();
        var response = await http.GetAsync(manifestUrl, ct);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(ct);
    }

    /// <summary>Selects the appropriate transfer engine based on the bundle manifest.</summary>
    private ITransferEngine SelectEngine(BundleManifest manifest) =>
        manifest.Container == ContainerKind.None && manifest.Chunks?.Count > 0
            ? _chunkedEngine
            : _transfer;

    private async Task SafeAckAsync(string commandId, string result, string? errorDetail, CancellationToken ct)
    {
        try { await _hub.AckCommandAsync(new CommandAck(commandId, result, errorDetail), ct); }
        catch (Exception ex) { _log.LogWarning(ex, "Failed to ack command {CommandId}", commandId); }
    }

    private async Task HandleRunGarbageCollectionAsync(Command cmd, CancellationToken ct)
    {
        _log.LogInformation("Handling RunGarbageCollection: {CommandId}", cmd.CommandId);
        try
        {
            await _bundleGcService!.RunGcAsync(ct);
            await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.LogError(ex, "RunGarbageCollection failed");
            await SafeAckAsync(cmd.CommandId, "Failed", ex.Message, ct);
        }
    }

    private async Task HandleCacheWarmAsync(Command cmd, CancellationToken ct)
    {
        _log.LogInformation("Handling CacheWarm: {CommandId} bundle={BundleId} ver={Version}",
            cmd.CommandId, cmd.BundleId ?? "", cmd.Version ?? "");

        if (_relayCache is null)
        {
            _log.LogWarning("CacheWarm received but no relay cache configured");
            await SafeAckAsync(cmd.CommandId, "Failed", "No relay cache", ct);
            return;
        }

        if (string.IsNullOrWhiteSpace(cmd.BundleId) || string.IsNullOrWhiteSpace(cmd.Version))
        {
            await SafeAckAsync(cmd.CommandId, "Failed", "Missing BundleId or Version", ct);
            return;
        }

        try
        {
            await _relayCache.EnsureCachedAsync(cmd.BundleId!, cmd.Version!, ct);
            await SafeAckAsync(cmd.CommandId, "Complete", null, ct);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "CacheWarm failed for {BundleId}@{Version}", cmd.BundleId, cmd.Version);
            await SafeAckAsync(cmd.CommandId, "Failed", ex.Message, ct);
        }
    }

    private async Task SafeReportAsync(string bundleId, string version, string state, int? progressPct, CancellationToken ct)
    {
        try { await _hub.ReportStatusAsync(new StatusReport(bundleId, state, version, progressPct, null), ct); }
        catch (Exception ex) { _log.LogWarning(ex, "Failed to report status for {BundleId}", bundleId); }
    }
}
