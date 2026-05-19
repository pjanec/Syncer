using System.Text.Json;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Polls GET /api/gc/runs/{runId} until the run reaches a terminal state (Complete, Failed)
/// or the timeout expires.
/// </summary>
public static class GcRunObserver
{
    /// <summary>
    /// Polls until the GC run with <paramref name="runId"/> is terminal.
    /// Returns the final run JSON element, or throws on timeout.
    /// </summary>
    public static async Task<JsonElement> WaitForCompletionAsync(
        TestMasterClient master,
        string runId,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTimeOffset.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var run = await master.GetGcRunAsync(runId, ct);
            if (run.HasValue)
            {
                var state = run.Value.TryGetProperty("state", out var sp) ? sp.GetString() : null;
                if (state is "Complete" or "Failed" or "ConflictDeferred")
                    return run.Value;
            }
            await Task.Delay(200, ct);
        }
        throw new TimeoutException($"GC run {runId} did not reach terminal state within {timeout}");
    }

    /// <summary>
    /// Runs GC and waits for it to complete. Returns the final run JSON.
    /// </summary>
    public static async Task<JsonElement> RunAndWaitAsync(
        TestMasterClient master,
        string? planId = null,
        string scope = "All",
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var (statusCode, body) = await master.RunGcAsync(planId, scope, ct);
        if (statusCode == 409)
            throw new InvalidOperationException("GC is already running (409 Conflict)");
        if (statusCode != 202 || !body.HasValue)
            throw new InvalidOperationException($"RunGc returned unexpected status {statusCode}");

        var runId = body.Value.TryGetProperty("runId", out var rp) ? rp.GetString()
            : throw new InvalidOperationException("RunGc response missing runId");

        return await WaitForCompletionAsync(master, runId!, timeout ?? TimeSpan.FromSeconds(30), ct);
    }
}
