using SyncSystem.Master.Models;
using System.Threading.Channels;

namespace SyncSystem.Master.Services;

/// <summary>
/// Per-segment bounded concurrency queue for fleet sync dispatch.
/// Intents are queued here and processed by the IntentDispatcher
/// with per-segment semaphore limiting.
/// </summary>
public sealed class SegmentDispatchQueue : IDisposable
{
    private readonly Channel<(Intent Intent, string Segment)> _channel;
    private readonly Dictionary<string, SemaphoreSlim> _perSegment = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _semLock = new();

    private readonly Func<bool> _isFleetSyncActive;
    private readonly IIntentDispatcher _dispatcher;
    private readonly ILogger<SegmentDispatchQueue> _log;

    private int _maxConcurrent = 5;

    public SegmentDispatchQueue(
        Func<bool> isFleetSyncActive,
        IIntentDispatcher dispatcher,
        ILogger<SegmentDispatchQueue> log)
    {
        _isFleetSyncActive = isFleetSyncActive;
        _dispatcher = dispatcher;
        _log = log;
        _channel = Channel.CreateUnbounded<(Intent, string)>(new UnboundedChannelOptions
        {
            SingleReader = false,
            SingleWriter = false,
        });
    }

    public void Configure(int maxConcurrentPerSegment)
    {
        _maxConcurrent = maxConcurrentPerSegment;
    }

    public async Task EnqueueAsync(Intent intent, string segment, CancellationToken ct)
    {
        await _channel.Writer.WriteAsync((intent, segment), ct);
    }

    /// <summary>Run the dispatch loop. Call as a fire-and-forget task.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var (intent, segment) in _channel.Reader.ReadAllAsync(ct))
        {
            // Skip dispatch if fleet sync mode is no longer active, but keep the loop running
            if (!_isFleetSyncActive())
            {
                _log.LogInformation("SegmentDispatchQueue: fleet sync mode disabled; skipping intent {IntentId}", intent.IntentId);
                continue;
            }

            var sem = GetOrCreateSemaphore(segment);

            // Fire-and-forget per-intent dispatch (bounded by semaphore)
            _ = Task.Run(async () =>
            {
                await sem.WaitAsync(ct);
                try
                {
                if (!_isFleetSyncActive()) return;
                    await _dispatcher.DispatchStageAsync(intent, ct);
                }
                catch (Exception ex)
                {
                    _log.LogWarning(ex, "SegmentDispatchQueue: dispatch failed for intent {IntentId}", intent.IntentId);
                }
                finally
                {
                    sem.Release();
                }
            }, ct);
        }
    }

    private SemaphoreSlim GetOrCreateSemaphore(string segment)
    {
        lock (_semLock)
        {
            if (!_perSegment.TryGetValue(segment, out var sem))
            {
                sem = new SemaphoreSlim(_maxConcurrent, _maxConcurrent);
                _perSegment[segment] = sem;
            }
            return sem;
        }
    }

    public void Dispose()
    {
        _channel.Writer.TryComplete();
        lock (_semLock)
        {
            foreach (var sem in _perSegment.Values) sem.Dispose();
        }
    }
}

/// <summary>Hosted service that starts the SegmentDispatchQueue processing loop.</summary>
public sealed class SegmentDispatchQueueRunner : BackgroundService
{
    private readonly SegmentDispatchQueue _queue;

    public SegmentDispatchQueueRunner(SegmentDispatchQueue queue) => _queue = queue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await _queue.RunAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }
}
