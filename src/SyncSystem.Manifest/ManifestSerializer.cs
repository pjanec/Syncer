using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace SyncSystem.Manifest;

/// <summary>
/// Serializes and deserializes <see cref="BundleManifest"/> instances as UTF-8 JSON with:
/// <list type="bullet">
///   <item>No BOM</item>
///   <item>LF line endings (not CRLF)</item>
///   <item>Alphabetical property ordering at every nesting level</item>
///   <item>Indented (2-space) output for human readability</item>
///   <item>Null properties omitted</item>
/// </list>
/// </summary>
public static class ManifestSerializer
{
    /// <summary>
    /// Shared <see cref="JsonSerializerOptions"/> configured for manifest serialization.
    /// Other components (e.g. <c>GateWriter</c>, <c>LatestPointerWriter</c>) may reuse these.
    /// </summary>
    public static readonly JsonSerializerOptions Options = BuildOptions();

    /// <summary>
    /// Serializes <paramref name="manifest"/> to UTF-8 JSON bytes.
    /// Output is stable: re-serializing the same manifest produces byte-identical output.
    /// </summary>
    public static byte[] Serialize(BundleManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return SerializeNode(JsonSerializer.SerializeToNode(manifest, Options));
    }

    /// <summary>
    /// Serializes any object to UTF-8 JSON bytes with the same alphabetical-ordering rules.
    /// Used by <c>GateWriter</c> and <c>LatestPointerWriter</c>.
    /// </summary>
    public static byte[] SerializeObject<T>(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return SerializeNode(JsonSerializer.SerializeToNode(value, Options));
    }

    /// <summary>
    /// Deserializes a <see cref="BundleManifest"/> from <paramref name="jsonBytes"/>.
    /// </summary>
    /// <exception cref="JsonException">Thrown when the JSON is invalid or cannot be mapped.</exception>
    public static BundleManifest Deserialize(byte[] jsonBytes)
    {
        ArgumentNullException.ThrowIfNull(jsonBytes);
        return JsonSerializer.Deserialize<BundleManifest>(jsonBytes, Options)
               ?? throw new JsonException("Deserialization produced null — root element was JSON null.");
    }

    // ── Private helpers ────────────────────────────────────────────────────────

    private static byte[] SerializeNode(JsonNode? node)
    {
        var sorted = SortPropertiesAlphabetically(node);

        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            if (sorted is null)
                writer.WriteNullValue();
            else
                sorted.WriteTo(writer);
        }

        var bytes = ms.ToArray();

        // Utf8JsonWriter uses LF on all platforms, but normalise CRLF just in case.
        if (IndexOfCr(bytes) >= 0)
        {
            var text = Encoding.UTF8.GetString(bytes);
            text = text.Replace("\r\n", "\n", StringComparison.Ordinal)
                       .Replace("\r",   "\n", StringComparison.Ordinal);
            bytes = Encoding.UTF8.GetBytes(text);
        }

        return bytes; // MemoryStream + Encoding.UTF8 never prepends a BOM.
    }

    private static int IndexOfCr(byte[] bytes)
    {
        for (var i = 0; i < bytes.Length; i++)
            if (bytes[i] == (byte)'\r') return i;
        return -1;
    }

    /// <summary>
    /// Recursively creates a deep copy of <paramref name="node"/> with all
    /// <see cref="JsonObject"/> properties sorted in ordinal-ascending order.
    /// </summary>
    private static JsonNode? SortPropertiesAlphabetically(JsonNode? node)
    {
        if (node is JsonObject obj)
        {
            var sorted = new JsonObject();
            foreach (var kv in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
            {
                // DeepClone before adding — a node can have only one parent.
                sorted.Add(kv.Key, SortPropertiesAlphabetically(kv.Value?.DeepClone()));
            }
            return sorted;
        }

        if (node is JsonArray arr)
        {
            var sortedArr = new JsonArray();
            foreach (var item in arr)
            {
                sortedArr.Add(SortPropertiesAlphabetically(item?.DeepClone()));
            }
            return sortedArr;
        }

        return node;
    }

    private static JsonSerializerOptions BuildOptions()
    {
        var opts = new JsonSerializerOptions
        {
            PropertyNamingPolicy        = JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition      = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented               = true,
        };

        // DataCategory: no naming policy → "RuntimeAsset", "Config", "Dataset", "ChunkedHugeFile"
        opts.Converters.Add(new JsonStringEnumConverter<DataCategory>());

        // ContainerKind: camelCase → "zip", "none"
        opts.Converters.Add(new JsonStringEnumConverter<ContainerKind>(JsonNamingPolicy.CamelCase));

        // ActivationMode: kebab-case-lower → "atomic-directory-swap", "in-place", "cooperative-hot-swap"
        opts.Converters.Add(new JsonStringEnumConverter<ActivationMode>(JsonNamingPolicy.KebabCaseLower));

        // CompressionMode: camelCase → "store", "deflate"
        opts.Converters.Add(new JsonStringEnumConverter<CompressionMode>(JsonNamingPolicy.CamelCase));

        return opts;
    }
}
