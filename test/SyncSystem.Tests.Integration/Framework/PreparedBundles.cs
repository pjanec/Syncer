using System.Net.Http.Json;
using System.Text;
using SyncSystem.Contracts;
using Xunit;

namespace SyncSystem.Tests.Integration.Framework;

public sealed record PreparedBundle(
    string BundleId,
    string Version,
    string GroupHash,
    string SourceDir,
    string NasVersionDir,
    IReadOnlyDictionary<string, byte[]>? Files = null);

public static class PreparedBundles
{
    public static async Task<PreparedBundle> ThreeJsonFilesAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null)
    {
        var srcName = $"prep_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "config.json"), "{\"key\":\"value1\"}");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "data.json"),   "{\"items\":[1,2,3]}");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "meta.json"),   $"{{\"version\":\"{version}\"}}");

        return await PublishAndRegisterAsync(cluster, bundleId, version, srcDir, scope);
    }

    public static async Task<PreparedBundle> SingleSmallFileAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null)
    {
        var srcName = $"prep_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "payload.txt"), $"version={version}");

        return await PublishAndRegisterAsync(cluster, bundleId, version, srcDir, scope);
    }

    private static async Task<PreparedBundle> PublishAndRegisterAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        string srcDir,
        BundleScopeSpec? scope = null)
    {
        var pubResult = await PublishCli.RunAsync(new PublishRequest(
            SourceDir: srcDir,
            BundleId:  bundleId,
            Version:   version,
            NasRoot:   cluster.Fs.NasRoot));

        Assert.True(pubResult.Success,
            $"syncpub failed (exit {{pubResult.ExitCode}}):\n{{pubResult.Stderr}}\n{{pubResult.Stdout}}");

        var nasVersionDir = Path.Combine(cluster.Fs.NasRoot, "bundles", bundleId, "versions", version);
        var manifest      = BundleManifestReader.ReadManifest(nasVersionDir);

        var scopeType  = scope?.Type ?? "Fleet";
        var bundleResp = await cluster.MasterClient.RegisterBundleAsync(bundleId, defaultScope: scopeType, scopeSpec: scope);
        // 200 or 409 (already exists) are both fine
        Assert.True((int)bundleResp.StatusCode is 200 or 201 or 409,
            $"RegisterBundle returned {{bundleResp.StatusCode}}");

        var versionResp = await cluster.MasterClient.RegisterVersionAsync(bundleId, version);
        Assert.True((int)versionResp.StatusCode is 200 or 201 or 204,
            $"RegisterVersion returned {{versionResp.StatusCode}}");

        return new PreparedBundle(bundleId, version, manifest.GroupHash, srcDir, nasVersionDir);
    }

    public static async Task<PreparedBundle> WithScopeAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec scope,
        IReadOnlyDictionary<string, byte[]>? files = null)
    {
        var srcName = $"prep_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);
        if (files is not null)
        {
            foreach (var (name, content) in files)
                await File.WriteAllBytesAsync(Path.Combine(srcDir, name), content);
        }
        else
        {
            await File.WriteAllTextAsync(Path.Combine(srcDir, "payload.txt"), $"version={version}");
        }
        return await PublishAndRegisterAsync(cluster, bundleId, version, srcDir, scope);
    }

    // -- Phase 4 helpers --

    /// <summary>~500 KB bundle: 5 files of ~100 KB each.</summary>
    public static async Task<PreparedBundle> MediumZipAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null)
    {
        var srcName = $"prep_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);

        var rng      = new Random(42);
        var filesDict = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < 5; i++)
        {
            var name    = $"file_{i:D2}.bin";
            var content = new byte[100 * 1024];
            rng.NextBytes(content);
            await File.WriteAllBytesAsync(Path.Combine(srcDir, name), content);
            filesDict[name] = content;
        }

        var bundle = await PublishAndRegisterAsync(cluster, bundleId, version, srcDir, scope);
        return bundle with { Files = filesDict };
    }

    /// <summary>~1 MB bundle: single binary file.</summary>
    public static async Task<PreparedBundle> OneMegabyteZipAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null)
    {
        var srcName = $"prep_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);

        var content  = new byte[1024 * 1024];
        new Random(99).NextBytes(content);
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "payload.bin"), content);

        var bundle   = await PublishAndRegisterAsync(cluster, bundleId, version, srcDir, scope);
        return bundle with { Files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase) { ["payload.bin"] = content } };
    }

    // -- Phase 6 helpers --

    /// <summary>
    /// Publishes and registers a bundle with activation mode "cooperative-hot-swap".
    /// Used in Phase 6 integration tests.
    /// </summary>
    public static async Task<PreparedBundle> CooperativeAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null)
    {
        var srcName = $"prep_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);
        await File.WriteAllTextAsync(Path.Combine(srcDir, "payload.txt"), $"cooperative-version={version}");

        var pubResult = await PublishCli.RunAsync(new PublishRequest(
            SourceDir:      srcDir,
            BundleId:       bundleId,
            Version:        version,
            ActivationMode: "cooperative-hot-swap",
            NasRoot:        cluster.Fs.NasRoot));

        Assert.True(pubResult.Success,
            $"syncpub (cooperative) failed (exit {{pubResult.ExitCode}}):\n{{pubResult.Stderr}}\n{{pubResult.Stdout}}");

        var nasVersionDir = Path.Combine(cluster.Fs.NasRoot, "bundles", bundleId, "versions", version);
        var manifest      = BundleManifestReader.ReadManifest(nasVersionDir);

        var scopeType  = scope?.Type ?? "Fleet";
        var bundleResp = await cluster.MasterClient.RegisterBundleAsync(bundleId, defaultScope: scopeType, scopeSpec: scope, activationMode: "cooperative-hot-swap");
        Assert.True((int)bundleResp.StatusCode is 200 or 201 or 409,
            $"RegisterBundle returned {{bundleResp.StatusCode}}");

        var versionResp = await cluster.MasterClient.RegisterVersionAsync(bundleId, version);
        Assert.True((int)versionResp.StatusCode is 200 or 201 or 204,
            $"RegisterVersion returned {{versionResp.StatusCode}}");

        return new PreparedBundle(bundleId, version, manifest.GroupHash, srcDir, nasVersionDir);
    }

    // -- Phase 7 helpers --

    /// <summary>Sparse raw bundle: 1 GB = 16 x 64 MB zero-filled chunks.</summary>
    public static Task<PreparedBundle> SparseRaw1GBAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
        => SparseBundleFactory.SparseRaw1GBAsync(cluster, bundleId, version, scope, ct);

    /// <summary>Sparse raw bundle: 10 GB = 160 x 64 MB zero-filled chunks.</summary>
    public static Task<PreparedBundle> SparseRaw10GBAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
        => SparseBundleFactory.SparseRaw10GBAsync(cluster, bundleId, version, scope, ct);

    /// <summary>Sparse raw bundle: 100 GB = 1600 x 64 MB zero-filled chunks. Heavy - explicit only.</summary>
    public static Task<PreparedBundle> SparseRaw100GBAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        BundleScopeSpec? scope = null,
        CancellationToken ct = default)
        => SparseBundleFactory.SparseRaw100GBAsync(cluster, bundleId, version, scope, ct);

    // ── Phase 9 helpers ────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Creates and publishes a Group-scoped bundle with <c>requiredForSession: true</c>.
    /// If <paramref name="files"/> is null, a single payload.txt file is created.
    /// </summary>
    public static async Task<PreparedBundle> RequiredForSessionAsync(
        TestCluster cluster,
        string bundleId,
        string version,
        string groupId,
        IReadOnlyList<(string Name, string Content)>? files = null,
        CancellationToken ct = default)
    {
        var srcName = $"rfs_{bundleId}_{version}_{Guid.NewGuid():N}"[..40];
        var srcDir  = Path.Combine(cluster.Fs.SourceRoot, srcName);
        Directory.CreateDirectory(srcDir);

        if (files is null || files.Count == 0)
        {
            await File.WriteAllTextAsync(Path.Combine(srcDir, "payload.txt"), $"required-session-version={version}", ct);
        }
        else
        {
            foreach (var (name, content) in files)
                await File.WriteAllTextAsync(Path.Combine(srcDir, name), content, ct);
        }

        var pubResult = await PublishCli.RunAsync(new PublishRequest(
            SourceDir:      srcDir,
            BundleId:       bundleId,
            Version:        version,
            ActivationMode: "atomic-directory-swap",
            NasRoot:        cluster.Fs.NasRoot));

        Assert.True(pubResult.Success,
            $"syncpub (requiredForSession) failed (exit {pubResult.ExitCode}):\n{pubResult.Stderr}\n{pubResult.Stdout}");

        var nasVersionDir = Path.Combine(cluster.Fs.NasRoot, "bundles", bundleId, "versions", version);
        var manifest      = BundleManifestReader.ReadManifest(nasVersionDir);

        var scopeSpec = new SyncSystem.Contracts.BundleScopeSpec("Group", groupId, null, true);

        var bundleResp = await cluster.MasterClient.RegisterBundleAsync(bundleId, defaultScope: "Group", scopeSpec: scopeSpec);
        Assert.True((int)bundleResp.StatusCode is 200 or 201 or 409,
            $"RegisterBundle (requiredForSession) returned {bundleResp.StatusCode}");

        var versionResp = await cluster.MasterClient.RegisterVersionAsync(bundleId, version);
        Assert.True((int)versionResp.StatusCode is 200 or 201 or 204,
            $"RegisterVersion (requiredForSession) returned {versionResp.StatusCode}");

        return new PreparedBundle(bundleId, version, manifest.GroupHash, srcDir, nasVersionDir);
    }
}