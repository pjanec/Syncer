using System.Diagnostics;
using Xunit;

namespace SyncSystem.Publish.Cli.Tests;

/// <summary>
/// End-to-end smoke tests that launch the compiled syncpub CLI as a subprocess.
/// Requires a prior <c>dotnet build SyncSystem.sln -c Debug</c>.
/// </summary>
public sealed class CliSmokeTests : IDisposable
{
    private static readonly string ExePath = FindCliExe();

    private readonly string _tmpBase;
    private readonly string _nasRoot;
    private readonly string _sourceDir;

    public CliSmokeTests()
    {
        _tmpBase   = Path.Combine(Path.GetTempPath(), "SyncSystem.CliTests", Guid.NewGuid().ToString("N")[..8]);
        _nasRoot   = Path.Combine(_tmpBase, "nas");
        _sourceDir = Path.Combine(_tmpBase, "source");

        Directory.CreateDirectory(_nasRoot);
        Directory.CreateDirectory(_sourceDir);

        // Create a small payload: two files of varying types
        File.WriteAllText(Path.Combine(_sourceDir, "readme.txt"), "hello syncpub smoke test");
        File.WriteAllBytes(Path.Combine(_sourceDir, "data.bin"), new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 });
    }

    public void Dispose()
    {
        try { Directory.Delete(_tmpBase, recursive: true); } catch { /* best effort */ }
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private static string FindCliExe()
    {
        var asmLocation = typeof(CliSmokeTests).Assembly.Location;
        var dir         = new DirectoryInfo(Path.GetDirectoryName(asmLocation)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SyncSystem.sln")))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException("Cannot find workspace root (SyncSystem.sln not found).");
        return Path.Combine(dir.FullName, "src", "SyncSystem.Publish.Cli",
                            "bin", "Debug", "net8.0", "SyncSystem.Publish.Cli.exe");
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunCli(params string[] args)
    {
        var psi = new ProcessStartInfo(ExePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start process: {ExePath}");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync();
        var stderrTask = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync().ConfigureAwait(false);
        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (proc.ExitCode, stdout, stderr);
    }

    // ── Publish tests ──────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_BasicPublish_Exits0_AndCreatesVersionDir()
    {
        var (exitCode, _, _) = await RunCli(
            "publish", "BasicBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);

        Assert.Equal(0, exitCode);

        var versionDir = Path.Combine(_nasRoot, "bundles", "BasicBundle", "versions", "v1.0");
        Assert.True(Directory.Exists(versionDir),
            $"Version directory not created: {versionDir}");
        Assert.True(File.Exists(Path.Combine(versionDir, "manifest.json")),
            "manifest.json missing");
        Assert.True(File.Exists(Path.Combine(versionDir, "published.json")),
            "published.json missing");
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_FirstStdoutLine_Is_LogFilePath()
    {
        var (exitCode, stdout, _) = await RunCli(
            "publish", "LogBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);

        Assert.Equal(0, exitCode);

        var firstLine = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        Assert.StartsWith("LOG_FILE=", firstLine);

        var logPath = firstLine["LOG_FILE=".Length..];
        Assert.True(File.Exists(logPath), $"Log file does not exist: {logPath}");
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_FailAfterDraftZipWritten_Exits99_AndNoVersionDir()
    {
        var (exitCode, _, _) = await RunCli(
            "publish", "FailZipBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot,
            "--fail-after", "DraftZipWritten");

        Assert.Equal(99, exitCode);

        var versionDir = Path.Combine(_nasRoot, "bundles", "FailZipBundle", "versions", "v1.0");
        Assert.False(Directory.Exists(versionDir),
            "Version directory must not exist after DraftZipWritten failure");
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_FailAfterBeforeLatestPointer_Exits99_AndPublishedJsonExists()
    {
        var (exitCode, _, _) = await RunCli(
            "publish", "FailGateBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot,
            "--fail-after", "BeforeLatestPointer");

        Assert.Equal(99, exitCode);

        var publishedJson = Path.Combine(
            _nasRoot, "bundles", "FailGateBundle", "versions", "v1.0", "published.json");
        Assert.True(File.Exists(publishedJson),
            $"published.json must exist when aborted after BeforeLatestPointer: {publishedJson}");
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_NasRootNotExist_Exits3()
    {
        var (exitCode, _, _) = await RunCli(
            "publish", "NasBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   Path.Combine(_tmpBase, "nonexistent-nas"));

        Assert.Equal(3, exitCode);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_SourceDirNotExist_Exits2()
    {
        var (exitCode, _, _) = await RunCli(
            "publish", "SrcBundle", "v1.0",
            "--source-dir", Path.Combine(_tmpBase, "nonexistent-src"),
            "--nas-root",   _nasRoot);

        Assert.Equal(2, exitCode);
    }

    // ── List tests ─────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public async Task List_AfterPublish_ReturnsOkAndContainsBundleId()
    {
        await RunCli(
            "publish", "ListTestBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);

        var (exitCode, stdout, _) = await RunCli(
            "list",
            "--nas-root", _nasRoot);

        Assert.Equal(0, exitCode);
        Assert.Contains("ListTestBundle", stdout);
    }

    // ── Verify tests ───────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public async Task Verify_Level1_ExistingBundle_ReturnsOk()
    {
        await RunCli(
            "publish", "VerifyBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);

        var (exitCode, _, _) = await RunCli(
            "verify", "VerifyBundle", "v1.0",
            "--nas-root", _nasRoot,
            "--level",    "1");

        Assert.Equal(0, exitCode);
    }

    // ── Info tests ─────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public async Task Info_ExistingBundle_ReturnsOkAndContainsBundleId()
    {
        await RunCli(
            "publish", "InfoBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);

        var (exitCode, stdout, _) = await RunCli(
            "info", "InfoBundle", "v1.0",
            "--nas-root", _nasRoot);

        Assert.Equal(0, exitCode);
        Assert.Contains("InfoBundle", stdout);
    }

    // ── Clean tests ────────────────────────────────────────────────────────────

    [Fact]
    [Trait("Phase", "1")]
    public async Task CleanDrafts_EmptyNas_Exits0()
    {
        var (exitCode, _, _) = await RunCli(
            "clean-drafts",
            "--nas-root", _nasRoot);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task CleanOrphans_EmptyNas_Exits0()
    {
        var (exitCode, _, _) = await RunCli(
            "clean-orphans",
            "--nas-root", _nasRoot);

        Assert.Equal(0, exitCode);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_SameBundleVersionTwice_SameContent_Exits0_BothTimes()
    {
        // First publish
        var (exit1, _, _) = await RunCli(
            "publish", "IdempBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);
        Assert.Equal(0, exit1);

        // Second publish - identical args, identical source -> must also exit 0
        var (exit2, _, stderr2) = await RunCli(
            "publish", "IdempBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);
        Assert.Equal(0, exit2);
        // stderr must be empty on idempotent success (no ERROR line)
        Assert.DoesNotContain("ERROR", stderr2);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_SameBundleVersion_DifferentContent_Exits4()
    {
        // First publish with original content
        var (exit1, _, _) = await RunCli(
            "publish", "ConflictBundle", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);
        Assert.Equal(0, exit1);

        // Create a different source directory
        var sourceDir2 = Path.Combine(_tmpBase, "source2");
        Directory.CreateDirectory(sourceDir2);
        File.WriteAllText(Path.Combine(sourceDir2, "readme.txt"), "DIFFERENT content for conflict test");

        // Second publish - same version, different content -> must exit 4
        var (exit2, _, stderr2) = await RunCli(
            "publish", "ConflictBundle", "v1.0",
            "--source-dir", sourceDir2,
            "--nas-root",   _nasRoot);
        Assert.Equal(4, exit2);
        Assert.Contains("ERROR [code=4]:", stderr2);
    }

    [Fact]
    [Trait("Phase", "1")]
    public async Task Publish_InvalidBundleId_WithSpecialChars_Exits1()
    {
        var (exitCode, _, stderr) = await RunCli(
            "publish", "Invalid$Bundle!", "v1.0",
            "--source-dir", _sourceDir,
            "--nas-root",   _nasRoot);

        Assert.Equal(1, exitCode);
        Assert.Contains("ERROR [code=1]:", stderr);
    }
}
