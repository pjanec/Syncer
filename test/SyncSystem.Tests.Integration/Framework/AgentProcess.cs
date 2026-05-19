using System.Diagnostics;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

public sealed class AgentProcess : IAsyncDisposable
{
    private Process?  _process;
    private readonly string _dllPath;
    private readonly int    _testApiPort;
    private readonly string _agentId;
    private readonly Dictionary<string, string> _envVars;
    private readonly ITestOutputHelper _output;

    public string AgentId     => _agentId;
    public string TestApiBase => $"http://127.0.0.1:{_testApiPort}";
    public string? LogFile    { get; private set; }

    // Phase 5: relay identity
    public bool    IsRelay          { get; }
    public string? DataPlaneBaseUrl => IsRelay ? TestApiBase : null;
    public int     DataPlanePort    => _testApiPort;

    private AgentProcess(string dllPath, int testApiPort, string agentId, Dictionary<string, string> envVars, ITestOutputHelper output, bool isRelay = false)
    {
        _dllPath     = dllPath;
        _testApiPort = testApiPort;
        _agentId     = agentId;
        _envVars     = envVars;
        _output      = output;
        IsRelay      = isRelay;
    }

    public static AgentProcess Create(string agentId, TestFsLayout fs, string masterUrl, int testApiPort, ITestOutputHelper output, Dictionary<string, string>? overrides = null)
    {
        var dataRoot    = fs.AgentDataRoot(agentId);
        var appDataRoot = fs.AgentAppDataRoot(agentId);
        var logsRoot    = fs.AgentLogsRoot(agentId);
        Directory.CreateDirectory(dataRoot);
        Directory.CreateDirectory(appDataRoot);
        Directory.CreateDirectory(logsRoot);

        var env = new Dictionary<string, string>
        {
            ["AgentId"]              = agentId,
            ["MasterUrl"]            = masterUrl,
            ["Paths__DataRoot"]      = dataRoot,
            ["Paths__AppDataRoot"]   = appDataRoot,
            ["Paths__LogsRoot"]      = logsRoot,
            ["Testing__Enabled"]     = "true",
            ["Testing__ListenPort"]  = testApiPort.ToString(),
            ["ASPNETCORE_URLS"]      = $"http://127.0.0.1:{testApiPort}",
        };
        if (overrides is not null)
            foreach (var (k, v) in overrides)
                env[k] = v;

        return new AgentProcess(FindAgentDll(), testApiPort, agentId, env, output);
    }

    /// <summary>
    /// Create a relay agent process. The relay listens on <paramref name="dataPlanePort"/>
    /// for both its test API and data-plane content endpoints.
    /// </summary>
    public static AgentProcess CreateRelay(string agentId, TestFsLayout fs, string masterUrl,
                                           int dataPlanePort, ITestOutputHelper output,
                                           Dictionary<string, string>? extraEnv = null)
    {
        var relayCacheRoot = fs.RelayAgentRoot(agentId);
        var logsRoot       = Path.Combine(relayCacheRoot, "logs");
        Directory.CreateDirectory(relayCacheRoot);
        Directory.CreateDirectory(logsRoot);

        var env = new Dictionary<string, string>
        {
            ["AgentId"]                    = agentId,
            ["MasterUrl"]                  = masterUrl,
            ["IsRelay"]                    = "true",
            ["DataPlaneUrl"]               = $"http://127.0.0.1:{dataPlanePort}",
            ["Paths__DataRoot"]            = relayCacheRoot,
            ["Paths__RelayCacheRoot"]      = relayCacheRoot,
            ["Paths__LogsRoot"]            = logsRoot,
            ["Testing__Enabled"]           = "true",
            ["Testing__ListenPort"]        = dataPlanePort.ToString(),
            ["ASPNETCORE_URLS"]            = $"http://127.0.0.1:{dataPlanePort}",
        };
        if (extraEnv is not null)
            foreach (var (k, v) in extraEnv)
                env[k] = v;

        return new AgentProcess(FindAgentDll(), dataPlanePort, agentId, env, output, isRelay: true);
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

        _process = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start agent {_agentId}");

        var firstLine = await Task.Run(() => _process.StandardOutput.ReadLine(), ct);
        if (firstLine?.StartsWith("LOG_FILE=") == true) LogFile = firstLine["LOG_FILE=".Length..];
        _output.WriteLine($"[{_agentId}] {firstLine}");

        _ = DrainAsync(_process.StandardOutput, $"[{_agentId}] ");
        _ = DrainAsync(_process.StandardError, $"[{_agentId} ERR] ");

        // Poll health
        using var http = new HttpClient();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var r = await http.GetAsync($"{TestApiBase}/api/test/health", ct);
                if (r.IsSuccessStatusCode) return;
            }
            catch { /* not ready */ }
            await Task.Delay(200, ct);
        }
        throw new InvalidOperationException($"Agent {_agentId} did not become healthy within timeout");
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_process is null || _process.HasExited) return;
        try
        {
            using var http = new HttpClient();
            await http.PostAsync($"{TestApiBase}/api/test/shutdown", new System.Net.Http.StringContent(""), ct);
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

    /// <summary>Returns the value of the env var used to start this process, or null if not set.</summary>
    public string? GetEnvVar(string key)
        => _envVars.TryGetValue(key, out var v) ? v : null;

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
    public static string FindAgentDll()
    {
        if (_cachedDllPath is not null && File.Exists(_cachedDllPath)) return _cachedDllPath;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (dir.GetFiles("SyncSystem.sln").Any())
            {
                var dll = Path.Combine(dir.FullName, "src", "SyncSystem.Agent", "bin", "Debug", "net8.0", "SyncSystem.Agent.dll");
                if (File.Exists(dll)) { _cachedDllPath = dll; return dll; }
                var exe = Path.Combine(dir.FullName, "src", "SyncSystem.Agent", "bin", "Debug", "net8.0", "SyncSystem.Agent.exe");
                if (File.Exists(exe)) { _cachedDllPath = exe; return exe; }
            }
            dir = dir.Parent;
        }
        throw new InvalidOperationException("Could not find SyncSystem.Agent binary");
    }
}
