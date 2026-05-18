namespace SyncSystem.Publish;

/// <summary>
/// Enforces reserved-name rules for <c>bundleId</c> and <c>version</c> values.
/// Reserved names are defined in <c>doc/phase1_design.md §3.5</c>.
/// </summary>
public static class ReservedNames
{
    /// <summary>
    /// Complete set of reserved path-component names.
    /// Comparison is case-sensitive (ordinal) because the manifest treats names as case-sensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        "_draft",
        "_publishing",
        "_trash",
        "_session.json",
        "published.json",
        "manifest.json",
        "manifests",
        "versions",
        "latest.json",
        "recordings",
        "bundles"
    };

    /// <summary>
    /// Returns an error message if <paramref name="name"/> is reserved, or <see langword="null"/> if it is safe to use.
    /// </summary>
    /// <param name="name">The <c>bundleId</c> or <c>version</c> candidate string.</param>
    /// <returns>
    /// A non-null error string when <paramref name="name"/> is in <see cref="All"/>;
    /// <see langword="null"/> when the name is acceptable.
    /// </returns>
    public static string? Enforce(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return All.Contains(name)
            ? $"'{name}' is a reserved name and cannot be used as a bundleId or version."
            : null;
    }
}
