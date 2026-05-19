using Serilog;
using SyncSystem.FakeApp;

// ── Logging bootstrap ──────────────────────────────────────────────────────────────────────────
var tempConfig = new ConfigurationBuilder()
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables()
    .AddCommandLine(args)
    .Build();

var logsRoot = tempConfig["Paths:LogsRoot"] ?? Path.Combine(AppContext.BaseDirectory, "logs");
Directory.CreateDirectory(logsRoot);
var logPath = Path.Combine(logsRoot, "fakeapp-.log");

// LOG_FILE must be the very first stdout line (required by test framework)
Console.WriteLine($"LOG_FILE={Path.GetFullPath(logPath)}");
Console.Out.Flush();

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
    Log.Information("FakeApp starting up");

    var builder = WebApplication.CreateBuilder(args);
    builder.Configuration.AddJsonFile("appsettings.json", optional: true, reloadOnChange: false);
    builder.Configuration.AddEnvironmentVariables();
    builder.Configuration.AddCommandLine(args);

    builder.Host.UseSerilog();

    builder.Services.AddHttpClient();
    builder.Services.AddSingleton<WindowPolicyStore>();
    builder.Services.AddHostedService<PollingService>();

    var apiPort = builder.Configuration.GetValue<int>("ApiPort", 0);
    if (apiPort > 0)
        builder.WebHost.UseUrls($"http://localhost:{apiPort}");

    var app = builder.Build();

    // ── Scripting API endpoints ─────────────────────────────────────────────────────────────────

    // Set policy for a bundle
    app.MapPut("/api/fakeapp/policy/{bundleId}", (string bundleId, SetPolicyRequest req, WindowPolicyStore store) =>
    {
        if (!Enum.TryParse<WindowPolicy>(req.Policy, ignoreCase: true, out var policy))
            return Results.BadRequest(new { error = $"Unknown policy: {req.Policy}" });
        store.SetPolicy(bundleId, policy);
        return Results.Ok(new { bundleId, policy = policy.ToString() });
    });

    // Remove policy for a bundle
    app.MapDelete("/api/fakeapp/policy/{bundleId}", (string bundleId, WindowPolicyStore store) =>
    {
        store.RemovePolicy(bundleId);
        return Results.Ok(new { bundleId, removed = true });
    });

    // Manually send window signal for a bundle (delegates to PollingService-style logic)
    app.MapPost("/api/fakeapp/window/{bundleId}", async (
        string bundleId,
        SendWindowRequest req,
        WindowPolicyStore store,
        IConfiguration config,
        IHttpClientFactory httpFactory,
        ILogger<Program> logger,
        CancellationToken ct) =>
    {
        var masterUrl = config["MasterUrl"] ?? "http://localhost:5000";
        var logicalNodeId = config.GetValue<int>("LogicalNodeId", 0);
        var client = httpFactory.CreateClient();
        var payload = new { LogicalNodeId = logicalNodeId, BundleId = bundleId, WindowOpen = req.WindowOpen };
        var resp = await client.PostAsJsonAsync($"{masterUrl}/api/safe-window", payload, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        if (resp.IsSuccessStatusCode)
            return Results.Ok(new { sent = true, bundleId, windowOpen = req.WindowOpen });
        else
        {
            logger.LogWarning("Failed to send window signal: {Status} {Body}", resp.StatusCode, body);
            return Results.Problem($"Master returned {resp.StatusCode}: {body}", statusCode: 500);
        }
    });

    // Get current state
    app.MapGet("/api/fakeapp/state", (WindowPolicyStore store, IConfiguration config) =>
    {
        var logicalNodeId = config.GetValue<int>("LogicalNodeId", 0);
        var masterUrl     = config["MasterUrl"] ?? "";
        return Results.Ok(new FakeAppStateResponse(
            logicalNodeId,
            masterUrl,
            store.GetAll().Select(kvp => new BundlePolicyEntry(kvp.Key, kvp.Value.ToString())).ToList()));
    });

    // Graceful shutdown
    app.MapPost("/api/fakeapp/shutdown", (IHostApplicationLifetime lifetime) =>
    {
        lifetime.StopApplication();
        return Results.Ok(new { stopped = true });
    });

    await app.RunAsync();
}
catch (Exception ex) when (ex is not OperationCanceledException)
{
    Log.Fatal(ex, "FakeApp terminated unexpectedly");
    return 1;
}
finally
{
    Log.CloseAndFlush();
}

return 0;

// ── DTOs ──────────────────────────────────────────────────────────────────────────────────────
record SetPolicyRequest(string Policy);
record SendWindowRequest(bool WindowOpen);
record BundlePolicyEntry(string BundleId, string Policy);
record FakeAppStateResponse(int LogicalNodeId, string MasterUrl, IReadOnlyList<BundlePolicyEntry> Policies);
