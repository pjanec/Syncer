using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using System.Collections.Concurrent;

namespace SyncSystem.Master.Services;

public interface IBundleRegistry
{
    Task RegisterAsync(BundleDefinition def, CancellationToken ct);
    Task<BundleDefinition> GetAsync(string bundleId, CancellationToken ct);
    Task<IReadOnlyList<BundleDefinition>> ListAsync(CancellationToken ct);
    Task UpdateAsync(BundleDefinition def, CancellationToken ct);
    Task DeleteAsync(string bundleId, CancellationToken ct);
    Task<bool> ExistsAsync(string bundleId, CancellationToken ct);
    IReadOnlyList<BundleDefinition> ListAll();
}

public sealed class BundleRegistry : IBundleRegistry
{
    private readonly ConcurrentDictionary<string, BundleDefinition> _bundles = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISnapshotWriter _snapshot;

    public BundleRegistry(ISnapshotWriter snapshot) => _snapshot = snapshot;

    public Task RegisterAsync(BundleDefinition def, CancellationToken ct)
    {
        if (!_bundles.TryAdd(def.BundleId, def))
            throw new ConflictException($"Bundle '{def.BundleId}' already exists.");
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task<BundleDefinition> GetAsync(string bundleId, CancellationToken ct)
    {
        if (!_bundles.TryGetValue(bundleId, out var def))
            throw new NotFoundException($"Bundle '{bundleId}' not found.");
        return Task.FromResult(def);
    }

    public Task<IReadOnlyList<BundleDefinition>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<BundleDefinition>>(_bundles.Values.ToList());

    public Task UpdateAsync(BundleDefinition def, CancellationToken ct)
    {
        if (!_bundles.ContainsKey(def.BundleId))
            throw new NotFoundException($"Bundle '{def.BundleId}' not found.");
        _bundles[def.BundleId] = def;
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string bundleId, CancellationToken ct)
    {
        if (!_bundles.TryRemove(bundleId, out _))
            throw new NotFoundException($"Bundle '{bundleId}' not found.");
        _snapshot.MarkDirty();
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string bundleId, CancellationToken ct) =>
        Task.FromResult(_bundles.ContainsKey(bundleId));

    public IReadOnlyList<BundleDefinition> ListAll() => _bundles.Values.ToList();
}
