namespace SyncSystem.Master.Services;

public sealed class StateSnapshotService : BackgroundService
{
    private readonly ISnapshotWriter _writer;
    private readonly TimeProvider _time;
    private readonly int _intervalSeconds;
    private readonly ILogger<StateSnapshotService> _log;
    private DateTimeOffset _lastFlush = DateTimeOffset.MinValue;

    public StateSnapshotService(
        ISnapshotWriter writer,
        TimeProvider time,
        IConfiguration config,
        ILogger<StateSnapshotService> log)
    {
        _writer = writer;
        _time = time;
        _intervalSeconds = config.GetValue<int>("Snapshot:IntervalSeconds", 60);
        _log = log;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);

                var now = _time.GetUtcNow();
                var age = _writer.DirtyAt.HasValue ? (now - _writer.DirtyAt.Value) : TimeSpan.Zero;

                if (_writer.IsDirty && age > TimeSpan.FromSeconds(1))
                {
                    await _writer.FlushAsync(stoppingToken);
                    _lastFlush = now;
                }
                else if (!_writer.IsDirty && _lastFlush != DateTimeOffset.MinValue
                         && (now - _lastFlush) > TimeSpan.FromSeconds(_intervalSeconds))
                {
                    await _writer.FlushAsync(stoppingToken);
                    _lastFlush = now;
                }
                else if (_lastFlush == DateTimeOffset.MinValue)
                {
                    // Initial flush on startup
                    await _writer.FlushAsync(stoppingToken);
                    _lastFlush = now;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { _log.LogError(ex, "Error in snapshot service"); }
        }

        // Final flush on stopping
        try { await _writer.FlushAsync(CancellationToken.None); }
        catch (Exception ex) { _log.LogError(ex, "Error writing final snapshot"); }
    }
}
