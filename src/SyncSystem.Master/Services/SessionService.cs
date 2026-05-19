using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using SyncSystem.Master.Models;

namespace SyncSystem.Master.Services;

public interface ISessionRepository
{
    Task<RecordingSession?> GetAsync(string sessionId, CancellationToken ct = default);
    Task<List<RecordingSession>> ListAsync(CancellationToken ct = default);
    Task SaveAsync(RecordingSession session, CancellationToken ct = default);
    Task DeleteAsync(string sessionId, CancellationToken ct = default);
    void Preload(IEnumerable<RecordingSession> sessions);
}

public sealed class SessionRepository : ISessionRepository
{
    private readonly ConcurrentDictionary<string, RecordingSession> _cache = new();
    private readonly string _nasRoot;
    private readonly ILogger<SessionRepository> _log;
    private static readonly JsonSerializerOptions _json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public SessionRepository(IConfiguration cfg, ILogger<SessionRepository> log)
    {
        _nasRoot = cfg["Recordings:NasRoot"] ?? cfg["Nas:LocalPath"] ?? cfg["Nas:Root"] ?? "";
        _log = log;
    }

    public void Preload(IEnumerable<RecordingSession> sessions)
    {
        foreach (var s in sessions)
            _cache[s.SessionId] = s;
    }

    public async Task<RecordingSession?> GetAsync(string sessionId, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(sessionId, out var session))
            return session;

        // Lazy-load from NAS for sessions seeded out-of-band (e.g., in tests)
        if (!string.IsNullOrWhiteSpace(_nasRoot))
        {
            var filePath = Path.Combine(_nasRoot, "Recordings", sessionId, "_session.json");
            if (File.Exists(filePath))
            {
                try
                {
                    var json = await File.ReadAllTextAsync(filePath, ct);
                    var loaded = JsonSerializer.Deserialize<RecordingSession>(json, _json);
                    if (loaded is not null)
                    {
                        _cache[sessionId] = loaded;
                        return loaded;
                    }
                }
                catch (Exception ex) when (ex is JsonException or IOException)
                {
                    _log.LogWarning(ex, "Failed to lazy-load session {SessionId} from NAS", sessionId);
                }
            }
        }
        return null;
    }

    public Task<List<RecordingSession>> ListAsync(CancellationToken ct = default) =>
        Task.FromResult(_cache.Values.OrderByDescending(s => s.CreatedAt).ToList());

    public async Task SaveAsync(RecordingSession session, CancellationToken ct = default)
    {
        _cache[session.SessionId] = session;
        if (!string.IsNullOrWhiteSpace(_nasRoot))
        {
            var dir = Path.Combine(_nasRoot, "Recordings", session.SessionId);
            Directory.CreateDirectory(dir);
            var filePath = Path.Combine(dir, "_session.json");
            var tmpPath = filePath + ".tmp";
            await File.WriteAllTextAsync(tmpPath, JsonSerializer.Serialize(session, _json), ct);
            File.Move(tmpPath, filePath, overwrite: true);
        }
    }

    public Task DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        _cache.TryRemove(sessionId, out _);
        return Task.CompletedTask;
    }
}

public interface ISessionService
{
    Task<RecordingSession> GetOrCreateAsync(string sessionId, CancellationToken ct = default);
    Task<RecordingSession?> GetAsync(string sessionId, CancellationToken ct = default);
    Task<List<RecordingSession>> ListAsync(CancellationToken ct = default);
    Task DeleteAsync(string sessionId, CancellationToken ct = default);
    Task AddUploadIntentAsync(string sessionId, int logicalNodeId, string intentId, CancellationToken ct = default);
    Task RecordUploadCompleteAsync(string sessionId, int logicalNodeId, CancellationToken ct = default);
    Task<FinalizeResult> FinalizeAsync(string sessionId, bool force = false, IReadOnlyList<int>? expectedNodes = null, CancellationToken ct = default);
}

public sealed class SessionService : ISessionService
{
    private readonly ISessionRepository _repo;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private readonly ILogger<SessionService> _log;

    public SessionService(ISessionRepository repo, ILogger<SessionService> log)
    {
        _repo = repo;
        _log = log;
    }

    public async Task<RecordingSession> GetOrCreateAsync(string sessionId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var existing = await _repo.GetAsync(sessionId, ct);
            if (existing is not null) return existing;

            var session = new RecordingSession
            {
                SessionId = sessionId,
                Status = SessionStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };
            await _repo.SaveAsync(session, ct);
            return session;
        }
        finally { _lock.Release(); }
    }

    public Task<RecordingSession?> GetAsync(string sessionId, CancellationToken ct = default) =>
        _repo.GetAsync(sessionId, ct);

    public Task<List<RecordingSession>> ListAsync(CancellationToken ct = default) =>
        _repo.ListAsync(ct);

    public async Task DeleteAsync(string sessionId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var session = await _repo.GetAsync(sessionId, ct);
            if (session is null) return;
            session.Status = SessionStatus.Deleted;
            session.UpdatedAt = DateTimeOffset.UtcNow;
            await _repo.SaveAsync(session, ct);
        }
        finally { _lock.Release(); }
    }

    public async Task AddUploadIntentAsync(string sessionId, int logicalNodeId, string intentId, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var session = await _repo.GetAsync(sessionId, ct);
            if (session is null) return;
            if (!session.UploadIntents.Any(u => u.LogicalNodeId == logicalNodeId))
            {
                session.UploadIntents.Add(new UploadIntentRecord
                {
                    LogicalNodeId = logicalNodeId,
                    IntentId = intentId,
                    State = "Pending"
                });
                session.UpdatedAt = DateTimeOffset.UtcNow;
                await _repo.SaveAsync(session, ct);
            }
        }
        finally { _lock.Release(); }
    }

    public async Task RecordUploadCompleteAsync(string sessionId, int logicalNodeId, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(sessionId)) return;
        await _lock.WaitAsync(ct);
        try
        {
            var session = await _repo.GetAsync(sessionId, ct);
            if (session is null) return;
            var record = session.UploadIntents.FirstOrDefault(u => u.LogicalNodeId == logicalNodeId);
            if (record is not null && record.State != "Complete")
            {
                record.State = "Complete";
                session.UpdatedAt = DateTimeOffset.UtcNow;
                await _repo.SaveAsync(session, ct);
            }
        }
        finally { _lock.Release(); }
    }

    public async Task<FinalizeResult> FinalizeAsync(string sessionId, bool force = false,
        IReadOnlyList<int>? expectedNodes = null, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            var session = await _repo.GetAsync(sessionId, ct);
            if (session is null) return new FinalizeResult(NotFound: true);
            if (session.Status == SessionStatus.Deleted) return new FinalizeResult(NotFound: true);

            // Idempotent: already finalized
            if (session.Status is SessionStatus.Complete or SessionStatus.Partial)
                return new FinalizeResult(
                    Status: session.Status,
                    FinalizedAt: session.FinalizedAt,
                    MissingNodes: session.MissingNodes ?? []);

            // Determine expected set
            var expectedSet = expectedNodes?.ToHashSet()
                ?? session.ExpectedNodes?.ToHashSet()
                ?? session.UploadIntents.Select(u => u.LogicalNodeId).ToHashSet();

            var completedLns = session.UploadIntents
                .Where(u => u.State == "Complete")
                .Select(u => u.LogicalNodeId)
                .ToHashSet();

            var missing = expectedSet.Except(completedLns).OrderBy(x => x).ToList();
            var pendingIntents = session.UploadIntents
                .Where(u => u.State != "Complete" && expectedSet.Contains(u.LogicalNodeId))
                .Select(u => u.IntentId)
                .ToList();

            if (missing.Count > 0 && !force)
                return new FinalizeResult(Conflict: true, MissingNodes: missing, PendingIntents: pendingIntents);

            var status = missing.Count == 0 ? SessionStatus.Complete : SessionStatus.Partial;
            var finalizedAt = DateTimeOffset.UtcNow;

            session.Status = status;
            session.FinalizedAt = finalizedAt;
            session.UpdatedAt = finalizedAt;
            session.ParticipatingNodes = expectedSet.OrderBy(x => x).ToList();
            session.MissingNodes = missing;

            await _repo.SaveAsync(session, ct);

            return new FinalizeResult(Status: status, FinalizedAt: finalizedAt, MissingNodes: missing);
        }
        finally { _lock.Release(); }
    }
}

public sealed record FinalizeResult(
    bool NotFound = false,
    bool Conflict = false,
    SessionStatus Status = SessionStatus.Pending,
    DateTimeOffset? FinalizedAt = null,
    IReadOnlyList<int>? MissingNodes = null,
    IReadOnlyList<string>? PendingIntents = null);
