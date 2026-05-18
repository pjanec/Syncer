namespace SyncSystem.Publish;

/// <summary>
/// Computes all canonical NAS paths used by the publish pipeline.
/// All methods use <see cref="Path.Combine"/> — never string concatenation with <c>/</c>.
/// </summary>
public static class NasPaths
{
    // ── Top-level directories ──────────────────────────────────────────────────

    /// <summary>Path to the root bundles directory: <c>{nasRoot}/bundles</c></summary>
    public static string BundlesRoot(string nasRoot) =>
        Path.Combine(nasRoot, "bundles");

    /// <summary>Path to the draft staging directory: <c>{nasRoot}/_draft</c></summary>
    public static string DraftDir(string nasRoot) =>
        Path.Combine(nasRoot, "_draft");

    /// <summary>Path to the trash directory: <c>{nasRoot}/_trash</c></summary>
    public static string TrashDir(string nasRoot) =>
        Path.Combine(nasRoot, "_trash");

    // ── Per-bundle directories ─────────────────────────────────────────────────

    /// <summary>Path to a bundle's top-level directory: <c>{nasRoot}/bundles/{bundleId}</c></summary>
    public static string BundleDir(string nasRoot, string bundleId) =>
        Path.Combine(BundlesRoot(nasRoot), bundleId);

    /// <summary>Path to the <c>latest.json</c> pointer: <c>{nasRoot}/bundles/{bundleId}/latest.json</c></summary>
    public static string LatestJsonPath(string nasRoot, string bundleId) =>
        Path.Combine(BundleDir(nasRoot, bundleId), "latest.json");

    // ── Per-version directories ────────────────────────────────────────────────

    /// <summary>
    /// Path to a version's directory:
    /// <c>{nasRoot}/bundles/{bundleId}/versions/{version}</c>
    /// </summary>
    public static string VersionDir(string nasRoot, string bundleId, string version) =>
        Path.Combine(BundleDir(nasRoot, bundleId), "versions", version);

    /// <summary>Path to a version's manifest file.</summary>
    public static string ManifestPath(string nasRoot, string bundleId, string version) =>
        Path.Combine(VersionDir(nasRoot, bundleId, version), "manifest.json");

    /// <summary>Path to a version's publish-gate file.</summary>
    public static string PublishedJsonPath(string nasRoot, string bundleId, string version) =>
        Path.Combine(VersionDir(nasRoot, bundleId, version), "published.json");

    // ── Draft staging ──────────────────────────────────────────────────────────

    /// <summary>
    /// Path for a per-publish-attempt draft directory:
    /// <c>{nasRoot}/_draft/{bundleId}/{version}-{publishUuid}</c>
    /// </summary>
    public static string DraftVersionDir(
        string nasRoot, string bundleId, string version, Guid publishUuid) =>
        Path.Combine(DraftDir(nasRoot), bundleId, $"{version}-{publishUuid:N}");
}
