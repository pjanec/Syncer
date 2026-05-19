using Xunit;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>Assertion helpers for chunk-state verification in Phase 7 tests.</summary>
public static class ChunkAssertions
{
    /// <summary>Polls until all chunks for bundleId/version are verified or the timeout elapses.</summary>
    public static async Task AssertAllVerifiedAsync(
        TestAgentClient agent,
        string bundleId,
        string version,
        int expectedChunkCount,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(120));
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var dump = await agent.GetChunkStateAsync(bundleId, version, ct);
            if (dump is not null && dump.AllVerified && dump.TotalChunks == expectedChunkCount)
                return;
            await Task.Delay(500, ct);
        }
        var final = await agent.GetChunkStateAsync(bundleId, version, ct);
        Assert.Fail(
            $"Not all chunks verified for {bundleId}@{version}. " +
            $"Expected {expectedChunkCount}, got verified={final?.VerifiedCount}/{final?.TotalChunks}");
    }

    /// <summary>Asserts that exactly <paramref name="expectedCount"/> chunks are verified.</summary>
    public static async Task AssertVerifiedCountAsync(
        TestAgentClient agent,
        string bundleId,
        string version,
        int expectedCount,
        CancellationToken ct = default)
    {
        var dump = await agent.GetChunkStateAsync(bundleId, version, ct);
        Assert.NotNull(dump);
        Assert.Equal(expectedCount, dump!.VerifiedCount);
    }

    /// <summary>
    /// Asserts that at least <paramref name="minFailures"/> total chunk-attempt failures were recorded.
    /// </summary>
    public static async Task AssertChunkAttemptsAsync(
        TestAgentClient agent,
        string bundleId,
        string version,
        int minFailures,
        CancellationToken ct = default)
    {
        var dump = await agent.GetChunkStateAsync(bundleId, version, ct);
        Assert.NotNull(dump);
        Assert.True(dump!.FailedAttempts >= minFailures,
            $"Expected ≥{minFailures} failed attempts, got {dump.FailedAttempts}");
    }
}
