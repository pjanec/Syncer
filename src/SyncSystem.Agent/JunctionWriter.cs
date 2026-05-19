using System.Diagnostics;

namespace SyncSystem.Agent;

public sealed class JunctionWriter
{
    private readonly ILogger<JunctionWriter> _log;

    public JunctionWriter(ILogger<JunctionWriter> log) => _log = log;

    public async Task CreateJunctionAsync(string junctionPath, string targetDir, CancellationToken ct)
    {
        if (Directory.Exists(junctionPath))
            Directory.Delete(junctionPath);

        _log.LogInformation("Creating junction {JunctionPath} -> {Target}", junctionPath, targetDir);
        await RunMklinkAsync(junctionPath, targetDir, ct);
    }

    public async Task RepointAsync(string junctionPath, string newTargetDir, CancellationToken ct)
    {
        if (Directory.Exists(junctionPath))
        {
            // Delete the junction (not the target)
            Directory.Delete(junctionPath, recursive: false);
        }
        _log.LogInformation("Repointing junction {JunctionPath} -> {Target}", junctionPath, newTargetDir);
        await RunMklinkAsync(junctionPath, newTargetDir, ct);
    }

    public bool IsJunction(string path)
    {
        if (!Directory.Exists(path)) return false;
        var info = new DirectoryInfo(path);
        return info.Attributes.HasFlag(FileAttributes.ReparsePoint);
    }

    public string? GetJunctionTarget(string junctionPath)
    {
        if (!IsJunction(junctionPath)) return null;
        return Directory.ResolveLinkTarget(junctionPath, returnFinalTarget: false)?.FullName;
    }

    private async Task RunMklinkAsync(string junctionPath, string targetDir, CancellationToken ct)
    {
        // NTFS junctions don't require elevation (unlike symlinks)
        var psi = new ProcessStartInfo("cmd.exe")
        {
            Arguments = $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to start cmd.exe");

        await proc.WaitForExitAsync(ct);

        if (proc.ExitCode != 0)
        {
            var err = await proc.StandardError.ReadToEndAsync(ct);
            throw new IOException($"mklink /J failed (exit {proc.ExitCode}): {err}");
        }
    }
}
