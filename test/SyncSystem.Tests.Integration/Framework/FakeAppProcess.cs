using System.Diagnostics;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Manages the lifecycle of a SyncSystem.FakeApp process in integration tests.
/// </summary>
public sealed class FakeAppProcess : IAsyncDisposable
{
    private Process? _process;
    private readonly string _dllPath;
    private readonly int _apiPort;
    private readonly int _logicalNodeId;
    private readonly Dictionary<string, string> _envVars;
    private readonly ITestOutputHelper _output;

    public int LogicalNodeId => _logicalNodeId;
    public string ApiBase    => $"http://127.0.0.1:{_apiPort}";
    public string? LogFile   { get; private set; }

    private FakeAppProcess(string dllPath, int apiPort, int logicalNodeId, Dictionary<string, string> envVars, ITestOutputHelper output)
    {
        _dllPath       = dllPath;
        _apiPort       = apiPort;
        _logicalNodeId = logicalNodeId;
        _envVars       = envVars;
        _output        = output;
    }

    public static FakeAppProcess Create(int logicalNodeId, string masterUrl, int apiPort, TestFsLayout fs, ITestOutputHelper output)
    {
        var logsRoot = fs.FakeAppLogsRoot(logicalNodeId);
        Directory.CreateDirectory(logsRoot);

        var env = new Dictionary<string, string>
        {
            ["LogicalNodeId"]       = logicalNodeId.ToString(),
            ["MasterUrl"]           = masterUrl,
            ["ApiPort"]             = apiPort.ToString(),
            ["PollingIntervalMs"]   = "200",
            ["Paths__LogsRoot"]     = logsRoot,
            ["ASPNETCORE_URLS"]     = $"http://127.0.0.1:{apiPort}",
        };

        return new FakeAppProcess(FindFakeAppDll(), apiPort, logicalNodeId, env, output);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{_dllPath}\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        foreach (var (k, v) in _envVars) psi.Environment[k] = v;

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start FakeApp node={_logicalNodeId}");

        var firstLine = await Task.Run(() => _process.StandardOutput.ReadLine(), ct);
        if (firstLine?.StartsWith("LOG_FILE=") == true) LogFile = firstLine["LOG_FILE=".Length..];
        _output.WriteLine($"[FakeApp-{_logicalNodeId}] {firstLine}");

        _ = DrainAsync(_process.StandardOutput, $"[FakeApp-{_logicalNodeId}] ");
        _ = DrainAsync(_process.StandardError,  $"[FakeApp-{_logicalNodeId} ERR] ");

        // Poll state endpoint until healthy
        using var http = new HttpClient();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await http.GetAsync($"{ApiBase}/api/fakeapp/state", ct);
                if (r.IsSuccessStatusCode) return;
            }
            catch { /* not ready yet */ }
            await Task.Delay(200, ct);
        }
        throw new InvalidOperationException($"FakeApp (logicalNodeId={_logicalNodeId}) did not become healthy within 30s");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_process is null || _process.HasExited) return;
        try
        {
            using var http = new HttpClient();
            await http.PostAsync($"{ApiBase}/api/fakeapp/shutdown",
                new System.Net.Http.StringContent(""), ct);
        }
        catch { /* best-effort */ }

        var exited = await Task.Run(() => _process.WaitForExit(5000), ct);
        if (!exited) _process.Kill(entireProcessTree: true);
    }

    public void Kill() => _process?.Kill(entireProcessTree: true);

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _process?.Dispose();
    }

    private async Task DrainAsync(System.IO.StreamReader reader, string prefix)
    {
        string? line;
        while ((line = await reader.ReadLineAsync()) is not null)
            _output.WriteLine(prefix + line);
    }

    private static string? _cachedDllPath;
    public static string FindFakeAppDll()
    {
        if (_cachedDllPath is not null && File.Exists(_cachedDllPath)) return _cachedDllPath;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (dir.GetFiles("SyncSystem.sln").Any())
            {
                var dll = Path.Combine(dir.FullName, "src", "SyncSystem.FakeApp", "bin", "Debug", "net8.0", "SyncSystem.FakeApp.dll");
                if (File.Exists(dll)) { _cachedDllPath = dll; return dll; }
                var exe = Path.Combine(dir.FullName, "src", "SyncSystem.FakeApp", "bin", "Debug", "net8.0", "SyncSystem.FakeApp.exe");
                if (File.Exists(exe)) { _cachedDllPath = exe; return exe; }
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find SyncSystem.FakeApp binary. Build the solution first.");
    }
}
