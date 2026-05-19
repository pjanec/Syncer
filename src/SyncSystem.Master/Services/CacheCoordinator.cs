using SyncSystem.Cache;
using SyncSystem.Manifest;

namespace SyncSystem.Master.Services;

// ─── NAS Reader ───────────────────────────────────────────────────────────────

public interface INasReader
{
    string ManifestPath(string bundleId, string version);
    string ArchivePath(string bundleId, string version, string name);
    string RawFilePath(string bundleId, string version, string name);
    Task CopyAsync(string sourcePath, string destPath, IProgress<long>? progress, CancellationToken ct);
    // Phase 11: GC helpers
    IReadOnlyList<string> ListVersionsOnDisk(string bundleId);
    long ComputeVersionSize(string bundleId, string version);
    string NasRoot { get; }
}

public sealed class NasReader : INasReader
{
    private readonly string _nasRoot;
    private readonly int    _bufferSize;

    public string NasRoot => _nasRoot;

    public NasReader(IConfiguration config)
    {
        _nasRoot = config["Nas:LocalPath"]
                   ?? config["Nas:UncPath"]
                   ?? config["Nas:Root"]
                   ?? "";
        _bufferSize = config.GetValue<int>("Cache:FillBufferSizeBytes", 4 * 1024 * 1024);
    }

    public string ManifestPath(string bundleId, string version) =>
        Path.Combine(_nasRoot, "bundles", bundleId, "versions", version, "manifest.json");

    public string ArchivePath(string bundleId, string version, string name) =>
        Path.Combine(_nasRoot, "bundles", bundleId, "versions", version, name);

    public string RawFilePath(string bundleId, string version, string name) =>
        Path.Combine(_nasRoot, "bundles", bundleId, "versions", version, name);

    public IReadOnlyList<string> ListVersionsOnDisk(string bundleId)
    {
        var versionsDir = Path.Combine(_nasRoot, "bundles", bundleId, "versions");
        if (!Directory.Exists(versionsDir)) return Array.Empty<string>();
        return Directory.GetDirectories(versionsDir)
            .Select(d => Path.GetFileName(d)!)
            .Where(n => !string.IsNullOrEmpty(n))
            .ToList();
    }

    public long ComputeVersionSize(string bundleId, string version)
    {
        var dir = Path.Combine(_nasRoot, "bundles", bundleId, "versions", version);
        if (!Directory.Exists(dir)) return 0;
        try
        {
            return new DirectoryInfo(dir)
                .EnumerateFiles("*", SearchOption.AllDirectories)
                .Sum(f => f.Length);
        }
        catch { return 0; }
    }

    public async Task CopyAsync(string sourcePath, string destPath, IProgress<long>? progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        await using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read,
            FileShare.Read, _bufferSize, useAsync: true);
        await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write,
            FileShare.None, _bufferSize, useAsync: true);

        var buffer = new byte[_bufferSize];
        long copied = 0;
        int read;

        while ((read = await src.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
            progress?.Report(copied);
        }

        await dst.FlushAsync(ct);
    }
}

// ─── NasBundleSource ─────────────────────────────────────────────────────────

/// <summary>IBundleSource implementation that reads from a NAS/local path via INasReader.</summary>
public sealed class NasBundleSource : IBundleSource
{
    private readonly INasReader _nas;

    public string UpstreamKind => "Nas";

    public NasBundleSource(INasReader nas) => _nas = nas;

    public async Task CopyManifestAsync(string bundleId, string version, string dstPath, CancellationToken ct)
    {
        var src = _nas.ManifestPath(bundleId, version);
        await _nas.CopyAsync(src, dstPath, null, ct);
    }

    public async Task CopyArchiveAsync(string bundleId, string version, string archiveName, string dstPath,
                                       IProgress<long>? progress, CancellationToken ct)
    {
        var src = _nas.ArchivePath(bundleId, version, archiveName);
        await _nas.CopyAsync(src, dstPath, progress, ct);
    }

    public async Task CopyRawAsync(string bundleId, string version, string fileName, string dstPath,
                                   IProgress<long>? progress, CancellationToken ct)
    {
        var src = _nas.RawFilePath(bundleId, version, fileName);
        await _nas.CopyAsync(src, dstPath, progress, ct);
    }
}
