namespace SyncSystem.Master.Services;

public sealed class ConflictException : Exception
{
    public object? Detail { get; }
    public ConflictException(string message) : base(message) { }
    public ConflictException(string message, object detail) : base(message) => Detail = detail;
}

public sealed class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message) { }
}
