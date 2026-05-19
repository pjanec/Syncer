using Xunit;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Assertion helpers for the NAS trash directory.
/// Trash entry names follow the pattern: {ticks}-{bundleId}-{version}/
/// </summary>
public static class NasTrashAssertions
{
    /// <summary>Asserts that the NAS trash directory has exactly <paramref name="expectedCount"/> entries.</summary>
    public static void AssertTrashCount(TestCluster cluster, int expectedCount, string? because = null)
    {
        var trashDir = cluster.Fs.NasTrashDir();
        var actual = Directory.Exists(trashDir)
            ? Directory.GetDirectories(trashDir).Length
            : 0;
        Assert.True(actual == expectedCount,
            $"Expected {expectedCount} trash entries but found {actual}" +
            (because is not null ? $" ({because})" : "") +
            $"\nTrash dir: {trashDir}");
    }

    /// <summary>
    /// Asserts that the trash contains an entry for the given bundle/version.
    /// Uses suffix matching on "{bundleId}-{version}" since ticks prefix varies.
    /// </summary>
    public static void AssertTrashContains(TestCluster cluster, string bundleId, string version)
    {
        var trashDir = cluster.Fs.NasTrashDir();
        Assert.True(Directory.Exists(trashDir), $"Trash directory does not exist: {trashDir}");

        var suffix = $"-{bundleId}-{version}";
        var entries = Directory.GetDirectories(trashDir);
        var found = entries.Any(d => Path.GetFileName(d)!.EndsWith(suffix, StringComparison.OrdinalIgnoreCase));
        Assert.True(found,
            $"Expected trash entry for {bundleId}@{version} but not found.\n" +
            $"Entries: {string.Join(", ", entries.Select(Path.GetFileName))}");
    }

    /// <summary>Returns all trash entries as directory names (without full path).</summary>
    public static IReadOnlyList<string> GetTrashEntries(TestCluster cluster)
    {
        var trashDir = cluster.Fs.NasTrashDir();
        if (!Directory.Exists(trashDir)) return Array.Empty<string>();
        return Directory.GetDirectories(trashDir)
            .Select(d => Path.GetFileName(d)!)
            .OrderBy(n => n)
            .ToList();
    }
}
