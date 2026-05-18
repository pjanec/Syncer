using System.Diagnostics;

namespace SyncSystem.Publish;

/// <summary>
/// Determines the <c>publishedBy</c> identity string for a publish operation.
/// </summary>
public static class PublishedByBuilder
{
    /// <summary>Environment variable that, when set, overrides the auto-detected identity.</summary>
    public const string EnvVarName = "SYNCPUB_PUBLISHED_BY";

    /// <summary>
    /// Returns the publisher identity string.
    /// <list type="number">
    ///   <item>If the <c>SYNCPUB_PUBLISHED_BY</c> environment variable is set and non-empty, returns its value.</item>
    ///   <item>Otherwise returns <c>"{processName}@{hostname}"</c>.</item>
    /// </list>
    /// </summary>
    public static string Build()
    {
        var envOverride = Environment.GetEnvironmentVariable(EnvVarName);
        if (!string.IsNullOrWhiteSpace(envOverride))
            return envOverride;

        var processName = Process.GetCurrentProcess().ProcessName;
        var hostname    = Environment.MachineName;
        return $"{processName}@{hostname}";
    }
}
