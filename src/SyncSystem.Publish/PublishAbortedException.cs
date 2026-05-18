namespace SyncSystem.Publish;

/// <summary>
/// Thrown by <see cref="FailureInjection.ThrowIfRequested"/> when a deliberate test failure is requested.
/// This exception is only reachable in <c>TESTING_ENABLED</c> builds.
/// </summary>
public sealed class PublishAbortedException : Exception
{
    /// <summary>Initialises a new instance with the given <paramref name="message"/>.</summary>
    public PublishAbortedException(string message) : base(message) { }
}
