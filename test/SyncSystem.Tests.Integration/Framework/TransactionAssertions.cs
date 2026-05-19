namespace SyncSystem.Tests.Integration.Framework;

public static class TransactionAssertions
{
    private static readonly HashSet<string> TerminalStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Complete", "RolledBack", "Cancelled", "Failed"
    };

    /// <summary>
    /// Polls until the transaction reaches <paramref name="expectedState"/> or a terminal state.
    /// Throws <see cref="TimeoutException"/> if it does not reach the state within <paramref name="timeout"/>.
    /// </summary>
    public static async Task<TransactionDetail> WaitForTransactionStateAsync(
        string transactionId,
        string expectedState,
        TimeSpan? timeout,
        TestMasterClient client,
        CancellationToken ct = default)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout ?? TimeSpan.FromSeconds(60));
        TransactionDetail? last = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            last = await client.GetTransactionAsync(transactionId, ct);
            if (last is null)
            {
                await Task.Delay(500, ct);
                continue;
            }

            if (string.Equals(last.State, expectedState, StringComparison.OrdinalIgnoreCase))
                return last;

            // If we've hit a terminal state that isn't what we expected, fail fast
            if (TerminalStates.Contains(last.State))
                throw new InvalidOperationException(
                    $"Transaction {transactionId} reached terminal state '{last.State}' before expected '{expectedState}'");

            await Task.Delay(500, ct);
        }

        throw new TimeoutException(
            $"Transaction {transactionId} did not reach '{expectedState}' within timeout. Last state: {last?.State ?? "null"}");
    }
}
