namespace SyncSystem.Tests.Integration.Framework;

public static class EventualAssertions
{
    public static async Task EventuallyAsync(
        Func<Task<bool>> condition,
        TimeSpan? timeout = null,
        TimeSpan? pollInterval = null,
        string? description = null,
        Func<Task<object?>>? onTimeoutCapture = null,
        CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        var poll = pollInterval ?? TimeSpan.FromMilliseconds(200);

        while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            bool result;
            try { result = await condition(); }
            catch { result = false; }

            if (result) return;
            await Task.Delay(poll, ct);
        }

        object? bundle = null;
        if (onTimeoutCapture is not null)
        {
            try { bundle = await onTimeoutCapture(); }
            catch { /* best-effort */ }
        }

        throw new TestTimeoutException(description ?? "Condition not met within timeout", bundle);
    }
}
