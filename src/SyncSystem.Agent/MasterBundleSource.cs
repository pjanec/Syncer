using SyncSystem.Cache;

namespace SyncSystem.Agent;

/// <summary>
/// IBundleSource that fetches bundle content from master (or relay) via HTTP.
/// The upstream base URL is resolved from the agent's current slice on each call,
/// so it automatically picks up relay promotions/demotions.
/// </summary>
public sealed class MasterBundleSource : IBundleSource
{
    private readonly IHttpClientFactory _httpFactory;
    private readonly AgentSliceManager  _sliceManager;
    private readonly string             _fallbackBaseUrl;
    private readonly ILogger<MasterBundleSource> _log;

    public string UpstreamKind => "Master";

    public MasterBundleSource(
        IHttpClientFactory   httpFactory,
        AgentSliceManager    sliceManager,
        IConfiguration       config,
        ILogger<MasterBundleSource> log)
    {
        _httpFactory     = httpFactory;
        _sliceManager    = sliceManager;
        _fallbackBaseUrl = (config["MasterUrl"] ?? "").TrimEnd('/');
        _log             = log;
    }

    private string BaseUrl
    {
        get
        {
            var url = _sliceManager.Current.DataSource.Url;
            return !string.IsNullOrEmpty(url) ? url.TrimEnd('/') : _fallbackBaseUrl;
        }
    }

    public async Task CopyManifestAsync(string bundleId, string version, string dstPath, CancellationToken ct)
    {
        var url = $"{BaseUrl}/content/bundles/{bundleId}/{version}/manifest.json";
        _log.LogDebug("MasterBundleSource: fetching manifest {Url}", url);
        using var http     = _httpFactory.CreateClient("upstream");
        var response       = await http.GetAsync(url, ct);
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);
        await File.WriteAllBytesAsync(dstPath, bytes, ct);
    }

    public async Task CopyArchiveAsync(string bundleId, string version, string archiveName, string dstPath,
                                       IProgress<long>? progress, CancellationToken ct)
    {
        var url = $"{BaseUrl}/content/bundles/{bundleId}/{version}/{archiveName}";
        await DownloadWithResumeAsync(url, dstPath, progress, ct);
    }

    public async Task CopyRawAsync(string bundleId, string version, string fileName, string dstPath,
                                   IProgress<long>? progress, CancellationToken ct)
    {
        var url = $"{BaseUrl}/content/bundles/{bundleId}/{version}/{fileName}";
        await DownloadWithResumeAsync(url, dstPath, progress, ct);
    }

    private async Task DownloadWithResumeAsync(string url, string dstPath,
                                               IProgress<long>? progress, CancellationToken ct)
    {
        const int bufferSize = 256 * 1024;
        Directory.CreateDirectory(Path.GetDirectoryName(dstPath)!);

        long startOffset = 0;
        if (File.Exists(dstPath))
            startOffset = new FileInfo(dstPath).Length;

        using var http = _httpFactory.CreateClient("upstream");

        // Try range request if resuming
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (startOffset > 0)
            request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(startOffset, null);

        var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);

        // 416 = server doesn't support range or file already complete
        if (response.StatusCode == System.Net.HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // File is complete
            progress?.Report(startOffset);
            return;
        }

        response.EnsureSuccessStatusCode();

        // If server didn't honour range, restart from 0
        var isPartial = response.StatusCode == System.Net.HttpStatusCode.PartialContent;
        var fileMode  = (isPartial && startOffset > 0) ? FileMode.Append : FileMode.Create;
        if (!isPartial) startOffset = 0;

        await using var dst    = new FileStream(dstPath, fileMode, FileAccess.Write, FileShare.None, bufferSize, useAsync: true);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);

        var buffer  = new byte[bufferSize];
        long copied = startOffset;
        int  read;

        while ((read = await stream.ReadAsync(buffer, ct)) > 0)
        {
            await dst.WriteAsync(buffer.AsMemory(0, read), ct);
            copied += read;
            progress?.Report(copied);
        }

        await dst.FlushAsync(ct);
        _log.LogDebug("MasterBundleSource: downloaded {Url} ({Bytes} bytes)", url, copied);
    }
}
