using System.Text.Json;
using System.Text.Json.Serialization;
using SyncSystem.Contracts;

namespace SyncSystem.Tests.Integration.Framework;

/// <summary>
/// Test helper that reads, atomically writes, and triggers reload of the cluster's site-config.json.
/// Exposed on <see cref="TestCluster.SiteConfig"/> when a site-config path is available.
/// </summary>
public sealed class SiteConfigEditor
{
    private static readonly JsonSerializerOptions _opts = new()
    {
        PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling         = JsonCommentHandling.Skip,
        AllowTrailingCommas         = true,
    };

    private readonly TestMasterClient _masterClient;

    public string FilePath { get; }

    public SiteConfigEditor(string filePath, TestMasterClient masterClient)
    {
        FilePath       = filePath;
        _masterClient  = masterClient;
    }

    /// <summary>Deserializes and returns the current config from disk.</summary>
    public async Task<SiteConfig> ReadAsync(CancellationToken ct = default)
    {
        var bytes = await File.ReadAllBytesAsync(FilePath, ct);
        return JsonSerializer.Deserialize<SiteConfig>(bytes, _opts)
            ?? throw new InvalidOperationException("SiteConfig deserialization returned null");
    }

    /// <summary>Atomically writes <paramref name="config"/> to disk (write-to-tmp then rename).</summary>
    public async Task WriteAsync(SiteConfig config, CancellationToken ct = default)
    {
        var tmp = FilePath + ".tmp";
        await File.WriteAllBytesAsync(tmp, JsonSerializer.SerializeToUtf8Bytes(config, _opts), ct);
        File.Move(tmp, FilePath, overwrite: true);
    }

    /// <summary>Reads, applies <paramref name="mutator"/>, then writes back atomically.</summary>
    public async Task ModifyAsync(Action<SiteConfig> mutator, CancellationToken ct = default)
    {
        var config = await ReadAsync(ct);
        mutator(config);
        await WriteAsync(config, ct);
    }

    /// <summary>Posts <c>POST /api/config/reload</c> to the master.</summary>
    public Task<HttpResponseMessage> TriggerReloadAsync(CancellationToken ct = default)
        => _masterClient.ReloadConfigAsync(ct);

    /// <summary>Modifies the file, triggers a reload, and returns the updated config.</summary>
    public async Task<SiteConfig> ModifyAndReloadAsync(Action<SiteConfig> mutator, CancellationToken ct = default)
    {
        await ModifyAsync(mutator, ct);
        await TriggerReloadAsync(ct);
        return await ReadAsync(ct);
    }
}
