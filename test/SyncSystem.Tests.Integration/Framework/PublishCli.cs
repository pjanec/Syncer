using System.Diagnostics;
using System.Reflection;

namespace SyncSystem.Tests.Integration.Framework;

// ── Request / Result DTOs ──────────────────────────────────────────────────────────────────────

public sealed record PublishRequest(
    string SourceDir,
    string BundleId,
    string Version,
    string DataCategory        = "RuntimeAsset",
    string Container           = "zip",
    string ActivationMode      = "atomic-directory-swap",
    string TargetPath          = "Default",
    string? NasRoot            = null,
    int?   RetentionCount      = null,
    int?   ChunkSizeBytes      = null,
    bool   RequiredForSession  = false,
    PublishFailureInjection? FailAfter = null);

public sealed record PublishResult(
    int    ExitCode,
    string Stdout,
    string Stderr)
{
    public bool Success => ExitCode == 0;
}

public sealed record PublishFailureInjection(PublishFailurePoint FailAt);

public enum PublishFailurePoint
{
    DraftZipWritten,
    DraftManifestWritten,
    DraftPublishedWritten,
    BeforeLatestPointer,
    AfterLatestPointer,
}

// ── PublishCli runner ─────────────────────────────────────────────────────────────────────────

public static class PublishCli
{
    private static string? _cachedExePath;

    public static string FindCliExe()
    {
        if (_cachedExePath is not null && File.Exists(_cachedExePath))
            return _cachedExePath;

        // Walk up from assembly directory to find SyncSystem.sln
        var dir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location)!;
        while (dir is not null)
        {
            var sln = Path.Combine(dir, "SyncSystem.sln");
            if (File.Exists(sln))
            {
                var exe = Path.Combine(dir, "src", "SyncSystem.Publish.Cli",
                    "bin", "Debug", "net8.0", "SyncSystem.Publish.Cli.exe");
                if (File.Exists(exe))
                {
                    _cachedExePath = exe;
                    return exe;
                }
            }
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException(
            "SyncSystem.Publish.Cli.exe not found. Build the solution first.");
    }

    public static async Task<PublishResult> RunAsync(
        PublishRequest req,
        CancellationToken ct = default)
    {
        var exe  = FindCliExe();
        var args = BuildArgs(req);

        using var proc = new Process();
        proc.StartInfo = new ProcessStartInfo
        {
            FileName               = exe,
            Arguments              = string.Join(" ", args),
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
            CreateNoWindow         = true,
        };

        proc.Start();
        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);

        return new PublishResult(
            proc.ExitCode,
            await stdoutTask,
            await stderrTask);
    }

    private static string[] BuildArgs(PublishRequest req)
    {
        var list = new List<string>
        {
            "publish",
            req.BundleId,
            req.Version,
            "--source-dir",    Quote(req.SourceDir),
            "--nas-root",      Quote(req.NasRoot!),
            "--category",      req.DataCategory,
            "--container",     req.Container,
            "--activation-mode", req.ActivationMode,
            "--target-path",   req.TargetPath,
        };

        if (req.RetentionCount.HasValue)
        {
            list.Add("--retention-count");
            list.Add(req.RetentionCount.Value.ToString());
        }

        if (req.ChunkSizeBytes.HasValue)
        {
            list.Add("--chunk-size");
            list.Add(req.ChunkSizeBytes.Value.ToString());
        }

        if (req.RequiredForSession)
            list.Add("--required-for-session");

        if (req.FailAfter is not null)
        {
            list.Add("--fail-after");
            list.Add(req.FailAfter.FailAt.ToString());
        }

        return list.ToArray();
    }

    private static string Quote(string s) =>
        s.Contains(' ') ? $"\"{s}\"" : s;
}
