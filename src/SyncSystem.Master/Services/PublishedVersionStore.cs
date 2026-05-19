using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Collections.Concurrent;

namespace SyncSystem.Master.Services;

public interface IPublishedVersionStore
{
    Task RecordVersionAsync(string bundleId, SyncSystem.Manifest.BundleManifest manifest, CancellationToken ct);
    Task<IReadOnlyList<PublishedVersion>> GetVersionsAsync(string bundleId, CancellationToken ct);
    Task<PublishedVersion?> GetVersionAsync(string bundleId, string version, CancellationToken ct);
    IReadOnlyList<PublishedVersion> GetAll();
}

public sealed class PublishedVersionStore : IPublishedVersionStore
{
    private readonly ConcurrentDictionary<string, List<PublishedVersion>> _versions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISnapshotWriter _snapshot;
    private readonly TimeProvider _time;
    private readonly object _lock = new();

    public PublishedVersionStore(ISnapshotWriter snapshot, TimeProvider time)
    {
        _snapshot = snapshot;
        _time = time;
    }

    public Task RecordVersionAsync(string bundleId, SyncSystem.Manifest.BundleManifest manifest, CancellationToken ct)
    {
        var list = _versions.GetOrAdd(bundleId, _ => new List<PublishedVersion>());
        lock (list)
        {
            var existing = list.FirstOrDefault(v => v.Version == manifest.Version);
            if (existing is not null)
            {
                // Idempotent if same content
                if (existing.GroupHash != manifest.GroupHash)
                    throw new ConflictException($"Version '{manifest.Version}' already exists with different content.");
                return Task.CompletedTask; // idempotent
            }

            list.Add(new PublishedVersion
            {
                BundleId = bundleId,
                Version = manifest.Version,
                PublishedAt = manifest.PublishedAt,
                GroupHash = manifest.GroupHash,
                ManifestPath = $"bundles/{bundleId}/versions/{manifest.Version}/manifest.json",
            });
        }
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<PublishedVersion>> GetVersionsAsync(string bundleId, CancellationToken ct)
    {
        if (_versions.TryGetValue(bundleId, out var list))
        {
            lock (list)
                return Task.FromResult<IReadOnlyList<PublishedVersion>>(list.ToList());
        }
        return Task.FromResult<IReadOnlyList<PublishedVersion>>(Array.Empty<PublishedVersion>());
    }

    public Task<PublishedVersion?> GetVersionAsync(string bundleId, string version, CancellationToken ct)
    {
        if (_versions.TryGetValue(bundleId, out var list))
        {
            lock (list)
            {
                var found = list.FirstOrDefault(v => v.Version == version);
                return Task.FromResult(found);
            }
        }
        return Task.FromResult<PublishedVersion?>(null);
    }

    public IReadOnlyList<PublishedVersion> GetAll()
    {
        var result = new List<PublishedVersion>();
        foreach (var list in _versions.Values)
        {
            lock (list)
                result.AddRange(list);
        }
        return result;
    }
}
