using Serilog;
using SyncSystem.Cache;
using SyncSystem.Master;
using SyncSystem.Master.Endpoints;
using SyncSystem.Master.Hubs;
using SyncSystem.Master.Services;

// ── Logging bootstrap ──────────────────────────────────────────────────────────────────────────
var tempConfig = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

var logsRoot = tempConfig["Paths:LogsRoot"] ?? Path.Combine(AppContext.BaseDirectory, "logs");
Directory.CreateDirectory(logsRoot);
var logPath = Path.Combine(logsRoot, "master-.log");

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
    Log.Information("Master starting up");

    var builder = WebApplication.CreateBuilder(args);
    builder.Configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
    builder.Configuration.AddCommandLine(args);

    // Use Serilog
    builder.Host.UseSerilog();

    // Validate configuration
    StartupValidator.ValidateConfiguration(builder.Configuration);

    // ── Services ────────────────────────────────────────────────────────────────────────────────
    builder.Services.AddSingleton(TimeProvider.System);
    builder.Services.AddSingleton<ISnapshotWriter, SnapshotWriter>();
    builder.Services.AddSingleton<IBundleRegistry, BundleRegistry>();
    builder.Services.AddSingleton<IPublishedVersionStore, PublishedVersionStore>();
    builder.Services.AddSingleton<IIntentRepository, IntentRepository>();
    builder.Services.AddSingleton<IOperatorMessageQueue, OperatorMessageQueue>();
    builder.Services.AddSingleton<IFleetState, FleetState>();
    builder.Services.AddSingleton<IIntentDispatcher, IntentDispatcher>();
    // Phase 3
    builder.Services.AddSingleton<ISiteConfigStore, SiteConfigStore>();
    builder.Services.AddSingleton<IIdentityResolver, IdentityResolver>();
    builder.Services.AddSingleton<MembershipService>();

    // Phase 4: cache infrastructure
    var cacheOpts = builder.Configuration.GetSection("Cache").Get<CacheOptions>() ?? new CacheOptions();
    builder.Services.AddSingleton(cacheOpts);
    builder.Services.AddSingleton<INasReader, NasReader>();
    builder.Services.AddSingleton<IBundleSource, NasBundleSource>();
    builder.Services.AddSingleton<ICacheCoordinator, CacheCoordinator>();

    // Phase 5: relay status aggregation
    builder.Services.AddHttpClient();
    builder.Services.AddSingleton<IRelayStatusRegistry, RelayStatusRegistry>();
    builder.Services.AddHostedService<RelayStatusPoller>();

    // Phase 6: cooperative safe-window activation
    builder.Services.AddSingleton<ISafeWindowCoordinator, SafeWindowCoordinator>();
    builder.Services.AddHostedService<StaleAwaitingWindowChecker>();

    // Phase 8: recording session services
    builder.Services.AddSingleton<ISessionRepository, SessionRepository>();
    builder.Services.AddSingleton<ISessionService, SessionService>();
    builder.Services.AddHostedService<RecordingStartupCleaner>();

    // Phase 9: coordinated deployment
    builder.Services.AddSingleton<IDeploymentTransactionService, DeploymentTransactionService>();
    builder.Services.AddSingleton<ISessionReadinessService, SessionReadinessService>();

#if TESTING_ENABLED
    builder.Services.AddSingleton<NetworkFailureStore>();
#endif

    builder.Services.AddSignalR();

    // Configure JSON to serialize enums as strings
    builder.Services.Configure<Microsoft.AspNetCore.Http.Json.JsonOptions>(o =>
        o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

    builder.Services.AddHostedService<StartupRehydrationService>();
    builder.Services.AddHostedService<StateSnapshotService>();
    builder.Services.AddHostedService<ConfigPushService>();

    // Enable directory browsing and static files for content
    builder.Services.AddDirectoryBrowser();

    var app = builder.Build();

    // Phase 3: Load site config at startup (after DI is built)
    var siteConfigStore = app.Services.GetRequiredService<ISiteConfigStore>();
    var siteConfigPath = app.Configuration["SiteConfig:Path"];
    if (!string.IsNullOrWhiteSpace(siteConfigPath) && File.Exists(siteConfigPath))
    {
        var reloadResult = await siteConfigStore.ReloadAsync();
        if (!reloadResult.Success)
        {
            var errs = reloadResult.Errors ?? (reloadResult.ErrorMessage is not null ? new[] { reloadResult.ErrorMessage } : Array.Empty<string>());
            Log.Fatal("Site config validation failed: {Errors}", string.Join("; ", errs));
            return 1;
        }
    }

    // Phase 4: initialize cache coordinator (scans disk)
    app.Services.GetRequiredService<ICacheCoordinator>().Initialize();

    // ── Middleware ──────────────────────────────────────────────────────────────────────────────
#if TESTING_ENABLED
    app.UseMiddleware<NetworkFailureMiddleware>();
#endif
    app.UseStaticFiles();
    app.UseRouting();

    // ── SignalR ─────────────────────────────────────────────────────────────────────────────────
    app.MapHub<SyncHub>("/hub/sync");

    // ── REST endpoints ──────────────────────────────────────────────────────────────────────────
    app.MapBundleEndpoints();
    app.MapIntentEndpoints();
    app.MapStatusEndpoints();
    app.MapMessageEndpoints();
    app.MapContentEndpoints();
    app.MapCacheEndpoints();
    app.MapConfigEndpoints();
    app.MapMembershipEndpoints();
    app.MapVerifyEndpoints();
    app.MapRelayStatusEndpoints();
    app.MapSafeWindowEndpoints();
    app.MapRecordingContentEndpoints();
    app.MapRecordingsEndpoints();
    app.MapTransactionEndpoints();

#if TESTING_ENABLED
    app.MapTestEndpoints();
#endif

    app.MapFallbackToFile("index.html");

    await app.RunAsync();
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Log.Fatal(ex, "Master terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;
