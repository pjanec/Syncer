using SyncSystem.Cache;

namespace SyncSystem.Agent;

/// <summary>
/// Background service that manages the relay data-plane lifecycle.
/// Watches for slice changes and logs relay state transitions.
/// When <c>IsRelay=true</c> in configuration the actual endpoint registration
/// and Kestrel binding are handled at startup in Program.cs; this service
/// provides runtime coordination (e.g. updating the upstream source URL).
/// </summary>
public sealed class RelayDataPlaneHost : BackgroundService
{
    private readonly AgentSliceManager _sliceManager;
    private readonly ICacheCoordinator _cache;
    private readonly IConfiguration    _config;
    private readonly ILogger<RelayDataPlaneHost> _log;

    public RelayDataPlaneHost(
        AgentSliceManager   sliceManager,
        ICacheCoordinator   cache,
        IConfiguration      config,
        ILogger<RelayDataPlaneHost> log)
    {
        _sliceManager = sliceManager;
        _cache        = cache;
        _config       = config;
        _log          = log;
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var dataPlaneUrl = _config["DataPlaneUrl"] ?? "";
        _log.LogInformation("RelayDataPlaneHost started (DataPlaneUrl={Url})", dataPlaneUrl);

        // Initialize relay cache from disk
        _cache.Initialize();
        _log.LogInformation("Relay cache initialized, entries={Count}", _cache.ListEntries().Count);

        // Subscribe to slice changes so we can log relay data-source transitions
        _sliceManager.SliceChanged += OnSliceChanged;

        stoppingToken.Register(() =>
        {
            _sliceManager.SliceChanged -= OnSliceChanged;
            _log.LogInformation("RelayDataPlaneHost stopping");
        });

        return Task.CompletedTask;
    }

    private void OnSliceChanged(SyncSystem.Contracts.AgentSlice slice)
    {
        _log.LogInformation(
            "Relay slice updated: DataSource={Kind} Url={Url}",
            slice.DataSource.Kind,
            slice.DataSource.Url);
    }
}
