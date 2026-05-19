using SyncSystem.Contracts;
using System.Text.Json;

namespace SyncSystem.Agent;

public interface IRecordingUploadRepository
{
    Task<RecordingUploadJobRow> GetOrCreateJobAsync(
        string sessionId, int logicalNodeId, string intentId,
        IReadOnlyList<DeclaredFileMeta> files, CancellationToken ct = default);

    Task<RecordingUploadJobRow?> GetJobAsync(string sessionId, int logicalNodeId, CancellationToken ct = default);

    Task UpdateStateAsync(string sessionId, int logicalNodeId, string state, CancellationToken ct = default);

    Task SetTempZipAsync(string sessionId, int logicalNodeId, string path, int totalChunks, long totalBytes, CancellationToken ct = default);

    Task SetNextChunkIndexAsync(string sessionId, int logicalNodeId, int nextIndex, CancellationToken ct = default);

    Task IncrementFailureAsync(string sessionId, int logicalNodeId, CancellationToken ct = default);

    Task<IReadOnlyList<RecordingUploadJobRow>> GetJobsInStateAsync(string state, CancellationToken ct = default);

    Task<IReadOnlyList<RecordingProgress>> GetActiveProgressAsync(CancellationToken ct = default);
}

public sealed class RecordingUploadRepository : IRecordingUploadRepository
{
    private readonly AgentDb _db;

    public RecordingUploadRepository(AgentDb db) => _db = db;

    public Task<RecordingUploadJobRow> GetOrCreateJobAsync(
        string sessionId, int logicalNodeId, string intentId,
        IReadOnlyList<DeclaredFileMeta> files, CancellationToken ct = default)
    {
        var filesJson = JsonSerializer.Serialize(files);
        return _db.GetOrCreateRecordingJobAsync(sessionId, logicalNodeId, intentId, filesJson, ct);
    }

    public Task<RecordingUploadJobRow?> GetJobAsync(string sessionId, int logicalNodeId, CancellationToken ct = default)
        => _db.GetRecordingJobAsync(sessionId, logicalNodeId, ct);

    public Task UpdateStateAsync(string sessionId, int logicalNodeId, string state, CancellationToken ct = default)
        => _db.UpdateRecordingJobStateAsync(sessionId, logicalNodeId, state, ct);

    public Task SetTempZipAsync(string sessionId, int logicalNodeId, string path, int totalChunks, long totalBytes, CancellationToken ct = default)
        => _db.SetRecordingJobTempZipAsync(sessionId, logicalNodeId, path, totalChunks, totalBytes, ct);

    public Task SetNextChunkIndexAsync(string sessionId, int logicalNodeId, int nextIndex, CancellationToken ct = default)
        => _db.SetNextChunkIndexAsync(sessionId, logicalNodeId, nextIndex, ct);

    public Task IncrementFailureAsync(string sessionId, int logicalNodeId, CancellationToken ct = default)
        => _db.IncrementJobFailureAsync(sessionId, logicalNodeId, ct);

    public Task<IReadOnlyList<RecordingUploadJobRow>> GetJobsInStateAsync(string state, CancellationToken ct = default)
        => _db.GetAllRecordingJobsInStateAsync(state, ct);

    public Task<IReadOnlyList<RecordingProgress>> GetActiveProgressAsync(CancellationToken ct = default)
        => _db.GetActiveRecordingProgressAsync(ct);
}
