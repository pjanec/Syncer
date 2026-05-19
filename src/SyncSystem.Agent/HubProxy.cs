using Microsoft.AspNetCore.SignalR.Client;
using SyncSystem.Contracts;

namespace SyncSystem.Agent;

public interface IHubProxy
{
    Task ConnectAsync(CancellationToken ct);
    Task<RegisterResponse> RegisterAsync(RegisterRequest request, CancellationToken ct);
    Task ReportStatusAsync(StatusReport report, CancellationToken ct);
    Task AckCommandAsync(CommandAck ack, CancellationToken ct);
    event Func<Command, Task> OnCommand;
    event Func<SignalSafeWindowMessage, Task> OnSignalSafeWindow;
    event Func<SetFleetSyncModeMessage, Task> OnSetFleetSyncMode;
    event Func<string?, Task> Reconnected;
}

public sealed class IndefiniteRetryPolicy : IRetryPolicy
{
    private static readonly TimeSpan[] _delays = new[]
    {
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30),
    };

    public TimeSpan? NextRetryDelay(RetryContext retryContext)
    {
        var idx = Math.Min((int)retryContext.PreviousRetryCount, _delays.Length - 1);
        return _delays[idx];
    }
}

public sealed class HubProxy : IHubProxy, IAsyncDisposable
{
    private readonly HubConnection _connection;
    private readonly AgentSliceManager _sliceManager;
    private readonly ILogger<HubProxy> _log;

    public event Func<Command, Task>? OnCommand;
    public event Func<SignalSafeWindowMessage, Task>? OnSignalSafeWindow;
    public event Func<SetFleetSyncModeMessage, Task>? OnSetFleetSyncMode;
    public event Func<string?, Task>? Reconnected;

    public HubProxy(IConfiguration config, AgentSliceManager sliceManager, ILogger<HubProxy> log)
    {
        _sliceManager = sliceManager;
        _log = log;
        var masterUrl = config["MasterUrl"] ?? "http://localhost:5100";
        var hubUrl = $"{masterUrl.TrimEnd('/')}/hub/sync";

        _connection = new HubConnectionBuilder()
            .WithUrl(hubUrl)
            .WithAutomaticReconnect(new IndefiniteRetryPolicy())
            .Build();

        _connection.On<Command>("ReceiveCommand", async cmd =>
        {
            _log.LogInformation("Command received: {Action} {CommandId}", cmd.Action, cmd.CommandId);
            if (OnCommand is not null)
                await OnCommand(cmd);
        });

        _connection.On<ConfigUpdateMessage>("ConfigUpdate", async msg =>
        {
            _log.LogInformation("ConfigUpdate received, configVersion={V}", msg.ConfigVersion);
            await _sliceManager.ApplyAsync(msg.Slice, CancellationToken.None);
        });

        _connection.On<SignalSafeWindowMessage>("SignalSafeWindow", async msg =>
        {
            _log.LogInformation("SignalSafeWindow received: bundle={BundleId} open={Open}", msg.BundleId, msg.WindowOpen);
            if (OnSignalSafeWindow is not null)
                await OnSignalSafeWindow(msg);
        });

        // Phase 10: fleet sync mode broadcast from master
        _connection.On<SetFleetSyncModeMessage>("SetFleetSyncMode", async msg =>
        {
            _log.LogInformation("SetFleetSyncMode received: enabled={Enabled}", msg.Enabled);
            if (OnSetFleetSyncMode is not null)
                await OnSetFleetSyncMode(msg);
        });

        _connection.Reconnected += async connectionId =>
        {
            _log.LogInformation("Reconnected to master (connId={ConnId})", connectionId);
            if (Reconnected is not null)
                await Reconnected(connectionId);
        };

        _connection.Closed += ex =>
        {
            _log.LogWarning(ex, "Hub connection closed");
            return Task.CompletedTask;
        };
    }

    public async Task ConnectAsync(CancellationToken ct)
    {
        await _connection.StartAsync(ct);
        _log.LogInformation("Connected to master hub");
    }

    public async Task<RegisterResponse> RegisterAsync(RegisterRequest request, CancellationToken ct)
    {
        return await _connection.InvokeAsync<RegisterResponse>("Register", request, ct);
    }

    public async Task ReportStatusAsync(StatusReport report, CancellationToken ct)
    {
        await _connection.InvokeAsync("ReportStatus", report, ct);
    }

    public async Task AckCommandAsync(CommandAck ack, CancellationToken ct)
    {
        await _connection.InvokeAsync("AckCommand", ack, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
    }
}
