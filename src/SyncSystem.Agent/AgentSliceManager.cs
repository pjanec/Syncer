using System.Text.Json;
using SyncSystem.Contracts;

namespace SyncSystem.Agent;

public sealed class AgentSliceManager
{
    private AgentSlice _current;
    private readonly string _cachePath;
    private readonly ILogger<AgentSliceManager> _log;
    private int _updatesReceived;
    private DateTimeOffset? _lastUpdatedAt;

    public AgentSlice Current => Volatile.Read(ref _current);
    public int UpdatesReceived => _updatesReceived;
    public DateTimeOffset? LastUpdatedAt => _lastUpdatedAt;

    /// <summary>Fired after <see cref="ApplyAsync"/> updates <see cref="Current"/>.</summary>
    public event Action<AgentSlice>? SliceChanged;

    public AgentSliceManager(IConfiguration config, ILogger<AgentSliceManager> log)
    {
        _log = log;
        var dataRoot = config["Paths:DataRoot"] ?? AppContext.BaseDirectory;
        _cachePath = Path.Combine(dataRoot, "agent-config-cache.json");
        _current = AgentSlice.Empty(config["AgentId"] ?? "");
    }

    public AgentSlice LoadFromCache()
    {
        if (!File.Exists(_cachePath)) return _current;
        try
        {
            var bytes = File.ReadAllBytes(_cachePath);
            var loaded = JsonSerializer.Deserialize<AgentSlice>(bytes);
            if (loaded is not null)
            {
                _current = loaded;
                _log.LogInformation("Loaded slice from cache, configVersion={V}", _current.ConfigVersion);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to load slice cache; starting with empty");
        }
        return _current;
    }

    public async Task ApplyAsync(AgentSlice slice, CancellationToken ct)
    {
        Volatile.Write(ref _current, slice);
        Interlocked.Increment(ref _updatesReceived);
        _lastUpdatedAt = DateTimeOffset.UtcNow;

        var tmp = _cachePath + ".tmp";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(slice);
        await File.WriteAllBytesAsync(tmp, bytes, ct);
        File.Move(tmp, _cachePath, overwrite: true);

        _log.LogInformation("Applied new slice configVersion={V}", slice.ConfigVersion);

        SliceChanged?.Invoke(slice);
    }

    // Phase 10: apply fleet sync mode update received via SignalR
    public Task ApplyFleetSyncModeAsync(SetFleetSyncModeMessage msg, CancellationToken ct)
    {
        var updated = _current with
        {
            FleetSyncMode  = msg.Enabled,
            FleetSyncOffAt = msg.ScheduledOffAt,
        };
        Volatile.Write(ref _current, updated);
        _log.LogInformation("FleetSyncMode updated: enabled={Enabled} offAt={OffAt}", msg.Enabled, msg.ScheduledOffAt);
        SliceChanged?.Invoke(updated);
        return Task.CompletedTask;
    }
}
