using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Collections.Concurrent;

namespace SyncSystem.Master.Services;

public interface IOperatorMessageQueue
{
    Task EnqueueAsync(OperatorMessage message, CancellationToken ct = default);
    Task<IReadOnlyList<OperatorMessage>> GetAllAsync(CancellationToken ct = default);
    Task<bool> DismissAsync(string messageId, CancellationToken ct = default);
    IReadOnlyList<OperatorMessage> GetAll();
    IReadOnlyList<OperatorMessageSummary> GetRecent(int count);
}

public sealed class OperatorMessageQueue : IOperatorMessageQueue
{
    private readonly ConcurrentDictionary<string, OperatorMessage> _messages = new();
    private readonly ISnapshotWriter _snapshot;

    public OperatorMessageQueue(ISnapshotWriter snapshot) => _snapshot = snapshot;

    public Task EnqueueAsync(OperatorMessage message, CancellationToken ct = default)
    {
        _messages.TryAdd(message.MessageId, message);
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<OperatorMessage>> GetAllAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<OperatorMessage>>(_messages.Values.Where(m => !m.Dismissed).ToList());

    public Task<bool> DismissAsync(string messageId, CancellationToken ct = default)
    {
        if (_messages.TryGetValue(messageId, out var msg))
        {
            msg.Dismissed = true;
            _snapshot.MarkDirty();
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public IReadOnlyList<OperatorMessage> GetAll() => _messages.Values.ToList();

    public IReadOnlyList<OperatorMessageSummary> GetRecent(int count) =>
        _messages.Values
            .OrderByDescending(m => m.CreatedAt)
            .Take(count)
            .Select(m => new OperatorMessageSummary(m.MessageId, m.Severity, m.Title, m.Detail, m.CreatedAt))
            .ToList();
}
