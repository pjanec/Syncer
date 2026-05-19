using System.Collections.Concurrent;

namespace SyncSystem.FakeApp;

/// <summary>
/// How the FakeApp should behave when a pending activation is detected for a bundle.
/// </summary>
public enum WindowPolicy
{
    /// <summary>Do not automatically send any window signal; wait for explicit POST.</summary>
    Manual,
    /// <summary>Immediately signal window open as soon as a pending activation is detected.</summary>
    AlwaysOpen,
    /// <summary>Never signal window open (simulate a stuck FakeApp).</summary>
    AlwaysClosed,
    /// <summary>Signal open on the first poll, then close again (heartbeat pattern).</summary>
    Heartbeat,
}

/// <summary>
/// Thread-safe store for per-bundle window policies.
/// </summary>
public sealed class WindowPolicyStore
{
    private readonly ConcurrentDictionary<string, WindowPolicy> _policies =
        new(StringComparer.OrdinalIgnoreCase);

    public void SetPolicy(string bundleId, WindowPolicy policy) =>
        _policies[bundleId] = policy;

    public void RemovePolicy(string bundleId) =>
        _policies.TryRemove(bundleId, out _);

    public WindowPolicy GetPolicy(string bundleId) =>
        _policies.TryGetValue(bundleId, out var p) ? p : WindowPolicy.Manual;

    public IReadOnlyDictionary<string, WindowPolicy> GetAll() => _policies;
}
