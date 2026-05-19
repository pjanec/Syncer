using SyncSystem.Agent;
using SyncSystem.Contracts;
using Xunit;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Creates sparse raw bundles on the NAS and registers them with the master for Phase 7 tests.
/// </summary>
public static class SparseBundleFactory
{
    public const long ChunkSize64MB  = 64L * 1024 * 1024;

    /// <summary>
    /// Creates a sparse raw bundle (1 GB = 16 × 64 MB chunks) and registers it.
    /// </summary>
    public static Task<PreparedBundle> SparseRaw1GBAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
        => CreateSparseRawAsync(cluster, bundleId, version,
            totalSizeBytes: 1L * 1024 * 1024 * 1024,
            chunkSizeBytes: ChunkSize64MB,
            scope: scope,
            ct: ct);

    /// <summary>
    /// Creates a sparse raw bundle (10 GB = 160 × 64 MB chunks) and registers it.
    /// </summary>
    public static Task<PreparedBundle> SparseRaw10GBAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
        => CreateSparseRawAsync(cluster, bundleId, version,
            totalSizeBytes: 10L * 1024 * 1024 * 1024,
            chunkSizeBytes: ChunkSize64MB,
            scope: scope,
            ct: ct);

    /// <summary>
    /// Creates a sparse raw bundle (100 GB = 1600 × 64 MB chunks) and registers it.
    /// Heavy — only run explicitly.
    /// </summary>
    public static Task<PreparedBundle> SparseRaw100GBAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
        => CreateSparseRawAsync(cluster, bundleId, version,
            totalSizeBytes: 100L * 1024 * 1024 * 1024,
            chunkSizeBytes: ChunkSize64MB,
            scope: scope,
            ct: ct);

    // ── Core factory ──────────────────────────────────────────────────────────

    public static async Task<PreparedBundle> CreateSparseRawAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        long totalSizeBytes,
        long chunkSizeBytes = ChunkSize64MB,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
    {
        // ── 1. Create sparse file in a temporary SOURCE directory ──────────────
        //    Do NOT pre-create the NAS version dir — the publisher must do that
        //    by renaming the draft; if the dir exists, it falls into the "concurrent
        //    publish" path and returns exit 4.
        var sourceDir = Path.Combine(cluster.Fs.SourceRoot, "sparse", bundleId, version);
        Directory.CreateDirectory(sourceDir);

        var fileName = $"{bundleId}-{version}.bin";
        var filePath = Path.Combine(sourceDir, fileName);

        await SparseFile.CreateAsync(filePath, totalSizeBytes, ct);

        // ── 2. Publish via CLI (container=none, raw chunked) ─────────────────
        var pubResult = await PublishCli.RunAsync(new PublishRequest(
            SourceDir:      sourceDir,
            BundleId:       bundleId,
            Version:        version,
            Container:      "none",
            ChunkSizeBytes: (int)Math.Min(chunkSizeBytes, int.MaxValue),
            NasRoot:        cluster.Fs.NasRoot), ct);

        Assert.True(pubResult.Success,
            $"syncpub (sparse-raw) failed (exit {pubResult.ExitCode}):\n{pubResult.Stderr}\n{pubResult.Stdout}");

        // ── 3. Register bundle + version on master ────────────────────────────
        var nasVersionDir = Path.Combine(
            cluster.Fs.NasRoot, "bundles", bundleId, "versions", version);

        var scopeType  = scope?.Type ?? "Fleet";
        var bundleResp = await cluster.MasterClient.RegisterBundleAsync(
            bundleId, defaultScope: scopeType, scopeSpec: scope);
        Assert.True((int)bundleResp.StatusCode is 200 or 201 or 409,
            $"RegisterBundle returned {bundleResp.StatusCode}");

        var versionResp = await cluster.MasterClient.RegisterVersionAsync(bundleId, version);
        Assert.True((int)versionResp.StatusCode is 200 or 201 or 204,
            $"RegisterVersion returned {versionResp.StatusCode}");

        var manifest = BundleManifestReader.ReadManifest(nasVersionDir);

        return new PreparedBundle(bundleId, version, manifest.GroupHash, nasVersionDir, nasVersionDir);
    }
}
