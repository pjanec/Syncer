namespace SyncSystem.Master.Services;

public sealed class ConflictException : Exception
{
    public ConflictException(string message) : base(message) { }
}

public sealed class NotFoundException : Exception
{
    public NotFoundException(string message) : base(message) { }
}
