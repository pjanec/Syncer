using Serilog;
using SyncSystem.Agent;
using SyncSystem.Cache;

// ── Logging bootstrap ──────────────────────────────────────────────────────────────────────────
var configBuilder = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("agent.json", optional: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args);

var tempConfig = configBuilder.Build();

var logsRoot = tempConfig["Paths:LogsRoot"];
if (string.IsNullOrWhiteSpace(logsRoot))
    logsRoot = Path.Combine(AppContext.BaseDirectory, "logs");

Directory.CreateDirectory(logsRoot);
var logPath = Path.Combine(logsRoot, "agent-.log");

// LOG_FILE must be the very first stdout line (required by test framework)
Console.WriteLine($"LOG_FILE={Path.GetFullPath(logPath)}");

Log.Logger = new LoggerConfiguration()
    .ReadFrom.Configuration(tempConfig)
    .Enrich.FromLogContext()
    .WriteTo.Console()
    .WriteTo.File(
        new Serilog.Formatting.Compact.CompactJsonFormatter(),
        logPath,
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7)
    .CreateLogger();

try
{
    Log.Information("Agent starting up, AgentId={AgentId}", tempConfig["AgentId"] ?? "unknown");

    var isRelay        = tempConfig.GetValue<bool>("IsRelay");
    var testingEnabled = tempConfig.GetValue<bool>("Testing:Enabled");
    var listenPort     = tempConfig.GetValue<int>("Testing:ListenPort", 0);

    // Relays must not have a NAS root configured
    if (isRelay)
    {
        var nasRoot = tempConfig["Paths:NasRoot"] ?? tempConfig["Nas:LocalPath"] ?? tempConfig["Nas:Root"] ?? "";
        if (!string.IsNullOrWhiteSpace(nasRoot))
            throw new InvalidOperationException(
                $"Relay agent cannot have Paths:NasRoot configured (value='{nasRoot}'). Remove the NAS root from the relay configuration.");
    }

    WebApplicationBuilder builder;

    if (testingEnabled && listenPort > 0)
    {
        // Start as a minimal web host with Kestrel for test endpoints
        builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel(opts =>
        {
            opts.ListenLocalhost(listenPort);
        });
    }
    else
    {
        builder = WebApplication.CreateBuilder(args);
        // No HTTP listener in normal mode
        builder.WebHost.ConfigureKestrel(opts =>
        {
            opts.ListenAnyIP(0); // bind to random port to avoid port conflict
        });
    }

    builder.Configuration
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("agent.json", optional: true, reloadOnChange: false)
        .AddEnvironmentVariables()
        .AddCommandLine(args);

    builder.Host.UseSerilog();

    // ── Services ──────────────────────────────────────────────────────────────────────────────
#if TESTING_ENABLED
    if (testingEnabled)
    {
        var testTimeProvider = new TestTimeProvider();
        builder.Services.AddSingleton(testTimeProvider);
        builder.Services.AddSingleton<TimeProvider>(testTimeProvider);
    }
    else
    {
        builder.Services.AddSingleton(TimeProvider.System);
    }
#else
    builder.Services.AddSingleton(TimeProvider.System);
#endif
    builder.Services.AddSingleton<AgentDb>();
    builder.Services.AddSingleton<JunctionWriter>();
    builder.Services.AddSingleton<DirectorySwapActivator>();
    builder.Services.AddSingleton<IActivator>(sp => sp.GetRequiredService<DirectorySwapActivator>());
    builder.Services.AddSingleton(new DirectHttpOptions());
    builder.Services.AddHttpClient<DirectHttpEngine>()
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout           = TimeSpan.FromSeconds(30),
        });
    builder.Services.AddSingleton<ITransferEngine>(sp => sp.GetRequiredService<DirectHttpEngine>());
    builder.Services.AddSingleton<IZipExtractVerifier, ZipExtractVerifier>();
    builder.Services.AddSingleton<IChunkStateRepository, ChunkStateRepository>();
    builder.Services.AddSingleton(sp =>
    {
        var section = sp.GetRequiredService<IConfiguration>().GetSection("ChunkedHugeFile");
        return section.Get<ChunkedHugeFileOptions>() ?? new ChunkedHugeFileOptions();
    });
    builder.Services.AddHttpClient<ChunkedHugeFileEngine>()
        .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectTimeout           = TimeSpan.FromSeconds(30),
        });
    builder.Services.AddSingleton<AgentSliceManager>();
    builder.Services.AddSingleton<IHubProxy, HubProxy>();
    builder.Services.AddSingleton<StateMachineRunner>();
    builder.Services.AddHostedService<StateMachineRunner>(sp => sp.GetRequiredService<StateMachineRunner>());

    // Phase 8: recording upload services (work agents only)
    if (!isRelay)
    {
        builder.Services.AddSingleton<IRecordingUploadRepository, RecordingUploadRepository>();
        builder.Services.AddSingleton<RecordingUploader>();
        builder.Services.AddSingleton<RecordingCommandHandler>();
        builder.Services.AddHostedService<RecordingGarbageCollector>();
        // Phase 11: agent-local bundle GC
        builder.Services.AddSingleton<AgentBundleGcService>();
        builder.Services.AddHostedService<AgentBundleGcService>(sp => sp.GetRequiredService<AgentBundleGcService>());
    }

    builder.Services.AddHostedService<SyncAgentWorker>();

    // Phase 5: relay-specific services
    if (isRelay)
    {
        // HTTP client factory for MasterBundleSource
        builder.Services.AddHttpClient("upstream")
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                ConnectTimeout           = TimeSpan.FromSeconds(30),
            });

        // Relay cache coordinator (backed by MasterBundleSource instead of NAS)
        builder.Services.AddSingleton<IBundleSource, MasterBundleSource>();
        var relayCacheRoot = builder.Configuration["Paths:RelayCacheRoot"]
                           ?? Path.Combine(AppContext.BaseDirectory, "relay-cache");
        var relayCacheSection = builder.Configuration.GetSection("Cache").Get<CacheOptions>() ?? new CacheOptions();
        var relayCacheOpts = new CacheOptions
        {
            Root                = relayCacheRoot,
            MaxConcurrentFills  = relayCacheSection.MaxConcurrentFills,
            FillBufferSizeBytes = relayCacheSection.FillBufferSizeBytes,
            MaxFillRetries      = relayCacheSection.MaxFillRetries,
            TrashRetentionHours = relayCacheSection.TrashRetentionHours,
            UpstreamReadDelayMs = relayCacheSection.UpstreamReadDelayMs,
            NasReadDelayMs      = relayCacheSection.NasReadDelayMs,
            // GC settings — relay enables GC; allow override via env/config
            MaxCacheGB          = relayCacheSection.MaxCacheGB,
            WatermarkPercent    = relayCacheSection.WatermarkPercent > 0 ? relayCacheSection.WatermarkPercent : 90,
            MinCacheAgeMinutes  = relayCacheSection.MinCacheAgeMinutes > 0 ? relayCacheSection.MinCacheAgeMinutes : 30,
            TrashSweepIntervalSeconds = relayCacheSection.TrashSweepIntervalSeconds > 0 ? relayCacheSection.TrashSweepIntervalSeconds : 60,
            GcEnabled           = relayCacheSection.GcEnabled,
        };
        builder.Services.AddSingleton(relayCacheOpts);
        builder.Services.AddSingleton<ICacheCoordinator, CacheCoordinator>();
        builder.Services.AddHostedService<RelayDataPlaneHost>();
        builder.Services.AddHostedService<TrashCleanupService>();
    }

    var app = builder.Build();

#if TESTING_ENABLED
    if (testingEnabled)
    {
        app.MapTestEndpoints();
    }

    if (isRelay && testingEnabled)
    {
        // Relay serves its cached content and cache status
        app.MapRelayContentEndpoints();
        app.MapRelayCacheStatusEndpoint();
    }
#endif

    await app.RunAsync();
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Log.Fatal(ex, "Agent terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;
