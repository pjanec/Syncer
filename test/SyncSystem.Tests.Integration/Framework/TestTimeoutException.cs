namespace SyncSystem.Tests.Integration.Framework;

public sealed class TestTimeoutException : Exception
{
    public object? DiagnosticBundle { get; }

    public TestTimeoutException(string message, object? diagnosticBundle = null)
        : base(message)
    {
        DiagnosticBundle = diagnosticBundle;
    }
}
