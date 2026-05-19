using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

public sealed class MasterProcess : IAsyncDisposable
{
    private Process?  _process;
    private readonly string _dllPath;
    private readonly int    _httpPort;
    private readonly Dictionary<string, string> _envVars;
    private readonly ITestOutputHelper _output;

    public string BaseUrl  => $"http://127.0.0.1:{_httpPort}";
    public string? LogFile { get; private set; }

    private MasterProcess(string dllPath, int httpPort, Dictionary<string, string> envVars, ITestOutputHelper output)
    {
        _dllPath  = dllPath;
        _httpPort = httpPort;
        _envVars  = envVars;
        _output   = output;
    }

    public static MasterProcess Create(TestFsLayout fs, int httpPort, TestClusterTopology topo, ITestOutputHelper output, string? siteConfigPath = null)
    {
        var logsRoot    = Path.Combine(fs.LogsRoot, "master");
        var nasRoot     = fs.NasRoot;
        var snapshotDir = Path.Combine(fs.RunRoot, "master-snapshot");
        var snapshotPath = Path.Combine(snapshotDir, "master-state.json");
        var cacheRoot   = Path.Combine(fs.RunRoot, "master-cache");
        Directory.CreateDirectory(logsRoot);
        Directory.CreateDirectory(snapshotDir);

        var env = new Dictionary<string, string>
        {
            ["Nas__Root"]                 = nasRoot,
            ["Cache__Root"]               = cacheRoot,
            ["Snapshot__Path"]            = snapshotPath,
            ["Snapshot__IntervalSeconds"] = topo.SnapshotIntervalSeconds.ToString(),
            ["Paths__LogsRoot"]           = logsRoot,
            ["Testing__Enabled"]          = "true",
            ["ASPNETCORE_URLS"]           = $"http://127.0.0.1:{httpPort}",
            ["MasterBaseUrl"]             = $"http://127.0.0.1:{httpPort}",
            // Phase 8: recording NAS root (same as main NAS root for tests)
            ["Recordings__NasRoot"]       = nasRoot,
        };

        if (!string.IsNullOrEmpty(siteConfigPath))
            env["SiteConfig__Path"] = siteConfigPath;

        foreach (var (k, v) in topo.MasterConfigOverrides ?? new())
            env[k.Replace(":", "__")] = v;

        return new MasterProcess(FindMasterDll(), httpPort, env, output);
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

        _process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start master process");

        // Capture first stdout line for LOG_FILE
        var firstLine = await Task.Run(() => _process.StandardOutput.ReadLine(), ct);
        if (firstLine?.StartsWith("LOG_FILE=") == true)
            LogFile = firstLine["LOG_FILE=".Length..];
        _output.WriteLine($"[Master] {firstLine}");

        // Drain stdout/stderr asynchronously
        _ = DrainAsync(_process.StandardOutput, "[Master] ");
        _ = DrainAsync(_process.StandardError,  "[Master ERR] ");

        // Poll health endpoint
        using var http = new HttpClient();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await http.GetAsync($"{BaseUrl}/api/test/health", ct);
                if (r.IsSuccessStatusCode) return;
            }
            catch { /* not ready */ }
            await Task.Delay(200, ct);
        }
        throw new InvalidOperationException("Master did not become healthy within timeout");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_process is null || _process.HasExited) return;
        try
        {
            using var http = new HttpClient();
            await http.PostAsync($"{BaseUrl}/api/test/shutdown", new StringContent(""), ct);
        }
        catch { /* best-effort */ }

        var exited = await Task.Run(() => _process.WaitForExit(5000), ct);
        if (!exited) _process.Kill(entireProcessTree: true);
    }

    public async Task RestartAsync(CancellationToken ct)
    {
        await StopAsync(ct);
        await StartAsync(ct);
    }

    public void Kill() => _process?.Kill(entireProcessTree: true);

    /// <summary>Returns the OS PID; -1 if process not started.</summary>
    public int _GetPid() => _process?.Id ?? -1;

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
    public static string FindMasterDll()
    {
        if (_cachedDllPath is not null && File.Exists(_cachedDllPath)) return _cachedDllPath;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (dir.GetFiles("SyncSystem.sln").Any())
            {
                var dll = Path.Combine(dir.FullName, "src", "SyncSystem.Master", "bin", "Debug", "net8.0", "SyncSystem.Master.dll");
                if (File.Exists(dll)) { _cachedDllPath = dll; return dll; }
                var exe = Path.Combine(dir.FullName, "src", "SyncSystem.Master", "bin", "Debug", "net8.0", "SyncSystem.Master.exe");
                if (File.Exists(exe)) { _cachedDllPath = exe; return exe; }
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find SyncSystem.Master binary");
    }
}
