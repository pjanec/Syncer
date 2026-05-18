# BATCH-03 Developer Instructions

**Tasks:** Corrective C-0, SYN-P1-007, SYN-P1-008  
**Estimated effort:** ~20–26 hours  
**Must pass at end:** `dotnet test SyncSystem.sln -c Debug --filter "Phase=1"` exits 0

---

## Context

You are implementing the final deliverables for Phase 1: correcting three issues found in the BATCH-02 review, adding the full integration test framework (SYN-P1-007), and writing all Phase 1 integration test scenarios (SYN-P1-008).

Design references:
- `doc/phase1_design.md` — system design
- `doc/phase1_test_design.md` — test design (authoritative for test framework and scenarios)
- `doc/TASK-DETAIL.md` — task success conditions

Build and test with:
```
dotnet build SyncSystem.sln -c Debug
dotnet test SyncSystem.sln -c Debug --filter "Phase=1" --logger "console;verbosity=detailed"
dotnet test SyncSystem.sln -c Debug --logger "console;verbosity=minimal"
```

After completing all tasks, ALL 132 existing tests must still pass plus the new ones.

---

## CORRECTIVE TASK C-0: Publisher Idempotency + CLI Arg Gaps + Error Messages

This corrective task fixes three P1 issues found in the BATCH-02 review. It must be completed before any new task work.

### C-0.1 — Extend `PublishRequest` with missing fields

**File:** `src/SyncSystem.Publish/PublishRequest.cs`

Add the following fields to the `PublishRequest` record:

```csharp
/// <summary>Container kind. Defaults to Zip for non-chunked payloads.</summary>
public ContainerKind? Container { get; init; }   // null = infer from Category

/// <summary>Activation mode. Defaults to AtomicDirectorySwap.</summary>
public ActivationMode ActivationMode { get; init; } = ActivationMode.AtomicDirectorySwap;

/// <summary>Relative path under agent app-data root for activation. Null = use default.</summary>
public string? TargetPath { get; init; }

/// <summary>When true, bundle is required for session launch.</summary>
public bool RequiredForSession { get; init; }
```

Import `SyncSystem.Manifest` — it's already referenced.

### C-0.2 — Extend `PublishCommand.cs` with missing CLI options

**File:** `src/SyncSystem.Publish.Cli/Commands/PublishCommand.cs`

Add the following options (before the `#if TESTING_ENABLED` block):

```csharp
var containerOpt = new Option<string>("--container",
    () => "zip",
    "Container format: zip | none");

var activationOpt = new Option<string>("--activation-mode",
    () => "atomic-directory-swap",
    "Activation mode: atomic-directory-swap | in-place | cooperative-hot-swap");

var targetPathOpt = new Option<string?>("--target-path",
    "Relative path under agent app-data root");

var requiredOpt = new Option<bool>("--required-for-session",
    "Bundle is required to launch the session");
```

Register them on the command and wire into `PublishRequest`:

```csharp
req = new PublishRequest
{
    // ... existing fields ...
    Container         = ParseContainer(ctx.ParseResult.GetValueForOption(containerOpt)),
    ActivationMode    = ParseActivationMode(ctx.ParseResult.GetValueForOption(activationOpt)),
    TargetPath        = ctx.ParseResult.GetValueForOption(targetPathOpt),
    RequiredForSession = ctx.ParseResult.GetValueForOption(requiredOpt),
};
```

Add private helpers:

```csharp
private static ContainerKind? ParseContainer(string? value) =>
    value switch
    {
        "none" => ContainerKind.None,
        "zip"  => ContainerKind.Zip,
        _      => null,
    };

private static ActivationMode ParseActivationMode(string? value) =>
    value switch
    {
        "in-place"             => ActivationMode.InPlace,
        "cooperative-hot-swap" => ActivationMode.CooperativeHotSwap,
        _                      => ActivationMode.AtomicDirectorySwap,
    };
```

Also add validation in `PublishCommand.SetHandler`:  
- If `--container=zip` and `--chunk-size` is explicitly provided (>0 and non-default), write `ERROR [code=1]: chunk-size is only valid when container=none` to stderr and set `ctx.ExitCode = 1; return`.  
- If `--container=none` and the source directory has more than 1 file, the publisher itself will return exit 1 (handled by Publisher).

### C-0.3 — Fix idempotency in `Publisher.cs`

**File:** `src/SyncSystem.Publish/Publisher.cs`

**Problem:** Step 4 always returns 4 when `published.json` exists. Must be: same content → 0, different content → 4.

**Required changes:**

1. Add `TextWriter? stderr = null` parameter to `PublishAsync` signature (keep backward compat with default null).

2. Replace step 4 (the block checking `File.Exists(NasPaths.PublishedJsonPath(...))`) with a "save existing groupHash" approach:

```csharp
// ── 4. Check for existing published version ──────────────────────────────
var bundleDir  = NasPaths.BundleDir(req.NasRoot, req.BundleId);
var versionDir = NasPaths.VersionDir(req.NasRoot, req.BundleId, req.Version);

string? existingGroupHash = null;
if (File.Exists(NasPaths.PublishedJsonPath(req.NasRoot, req.BundleId, req.Version)))
{
    var existingManifestPath = Path.Combine(versionDir, "manifest.json");
    if (File.Exists(existingManifestPath))
    {
        var existingBytes    = await File.ReadAllBytesAsync(existingManifestPath, ct);
        var existingManifest = ManifestSerializer.Deserialize(existingBytes);
        existingGroupHash    = existingManifest?.GroupHash;
    }
    else
    {
        // Orphaned state: published.json exists but no manifest.json → treat as conflict
        var msg = $"version already exists but manifest.json is missing: {versionDir}";
        Log(log, "ERROR", "version.orphaned", ("versionDir", versionDir));
        WriteStderr(stderr, 4, msg);
        return 4;
    }
}
```

3. Add use of `req.Container` and `req.ActivationMode` in step 6 — change:
```csharp
// Old:
BundleManifest manifest;
if (req.Category == DataCategory.ChunkedHugeFile)
    manifest = await BuildRawPayloadAsync(req, draftDir, log, ct);
else
    manifest = await BuildZipPayloadAsync(req, draftDir, log, ct);
```
to:
```csharp
// New: respect explicit Container override; default to zip for non-chunked
var useRaw = (req.Container ?? (req.Category == DataCategory.ChunkedHugeFile
    ? ContainerKind.None : ContainerKind.Zip)) == ContainerKind.None;

BundleManifest manifest;
if (useRaw)
    manifest = await BuildRawPayloadAsync(req, draftDir, log, ct);
else
    manifest = await BuildZipPayloadAsync(req, draftDir, log, ct);
```

4. After step 6 injection point `DraftZipWritten`, add the idempotency resolution block:

```csharp
FailureInjection.ThrowIfRequested(PublishFailurePoint.DraftZipWritten, req.FailAfter);

// ── 6b. Idempotency / conflict check ────────────────────────────────────
if (existingGroupHash is not null)
{
    if (existingGroupHash == manifest.GroupHash)
    {
        Log(log, "INFO ", "version.idempotent",
            ("bundleId", req.BundleId), ("version", req.Version), ("groupHash", manifest.GroupHash));
        await TryCleanupDraftAsync(draftDir, log);
        draftDir = string.Empty;
        return 0;
    }
    var conflictMsg = $"version already published with different content: {req.BundleId}/{req.Version}" +
        $" (existing={existingGroupHash[..22]}... new={manifest.GroupHash[..22]}...)";
    Log(log, "ERROR", "version.conflict",
        ("existing", existingGroupHash), ("new", manifest.GroupHash));
    WriteStderr(stderr, 4, conflictMsg);
    await TryCleanupDraftAsync(draftDir, log);
    draftDir = string.Empty;
    return 4;
}
```

5. Use `req.ActivationMode` and `req.TargetPath` in `BuildZipPayloadAsync` and `BuildRawPayloadAsync`:

In `BuildZipPayloadAsync`, change:
```csharp
Activation = new ActivationDirective(ActivationMode.AtomicDirectorySwap),
```
to:
```csharp
Activation = new ActivationDirective(req.ActivationMode, req.TargetPath),
```

In `BuildRawPayloadAsync`, change:
```csharp
Activation = new ActivationDirective(ActivationMode.InPlace),
```
to:
```csharp
Activation = new ActivationDirective(req.ActivationMode, req.TargetPath),
```

6. Add stderr output for ALL non-zero returns (exits 1, 2, 3, 99). Add `WriteStderr` calls before each return statement:
- exit 2: `WriteStderr(stderr, 2, $"source directory not found: {req.SourceDir}");`
- exit 3: `WriteStderr(stderr, 3, $"NAS root unreachable: {req.NasRoot}");`
- exit 1 (reserved names): `WriteStderr(stderr, 1, bundleIdError ?? versionError!);`
- exit 1 (manifest invalid): `WriteStderr(stderr, 1, $"manifest validation failed: {string.Join("; ", validation.Errors)}");`
- exit 99 (aborted): `WriteStderr(stderr, 99, ex.Message);`
- exit 99 (unhandled): `WriteStderr(stderr, 99, $"{ex.GetType().Name}: {ex.Message}");`

7. Add `WriteStderr` helper at bottom of class:

```csharp
private static void WriteStderr(TextWriter? stderr, int code, string message)
{
    stderr?.WriteLine($"ERROR [code={code}]: {message}");
    stderr?.Flush();
}
```

8. Update `PublishCommand.cs` to pass `Console.Error` as stderr:

```csharp
ctx.ExitCode = await Publisher.PublishAsync(req, Console.Out, Console.Error, ctx.GetCancellationToken())
    .ConfigureAwait(false);
```

### C-0.4 — Add 3 new smoke tests to `CliSmokeTests.cs`

**File:** `test/SyncSystem.Publish.Cli.Tests/CliSmokeTests.cs`

Add the following three tests:

**Test 1 — Idempotent re-publish:**
```csharp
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

    // Second publish — identical args, identical source → must also exit 0
    var (exit2, _, stderr2) = await RunCli(
        "publish", "IdempBundle", "v1.0",
        "--source-dir", _sourceDir,
        "--nas-root",   _nasRoot);
    Assert.Equal(0, exit2);
    // stderr must be empty on idempotent success (no ERROR line)
    Assert.DoesNotContain("ERROR", stderr2);
}
```

**Test 2 — Conflict (different content, same version):**
```csharp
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

    // Second publish — same version, different content → must exit 4
    var (exit2, _, stderr2) = await RunCli(
        "publish", "ConflictBundle", "v1.0",
        "--source-dir", sourceDir2,
        "--nas-root",   _nasRoot);
    Assert.Equal(4, exit2);
    Assert.Contains("ERROR [code=4]:", stderr2);
}
```

**Test 3 — Invalid bundleId exits 1:**
```csharp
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
```

**Verification:** Run `dotnet test SyncSystem.sln -c Debug --filter "Phase=1"` — 132 + 3 = 135 tests must pass (or more, once you add the integration tests).

---

## TASK SYN-P1-007: Test Framework Foundation

**Target project:** `test/SyncSystem.Tests.Integration/`

All new code goes in `test/SyncSystem.Tests.Integration/`. The project currently only has `Phase1PlaceholderTests.cs` (1 test) — keep it, and add the framework beside it.

### Project structure to create

```
test/SyncSystem.Tests.Integration/
  GlobalSetup.cs
  Framework/
    StrayProcessKiller.cs
    TestArtifacts.cs
    TestFsLayout.cs
    BundleFactory.cs
    PublishCli.cs          (contains PublishCli, PublishRequest, PublishResult, PublishFailureInjection, PublishFailurePoint)
    FsAssertions.cs
    BundleManifestReader.cs
    Phase1Workspace.cs
  Fixtures/
    BundleFixtures.cs
```

### Dependency: add xUnit AssemblyFixtures NuGet

The `AssemblyFixture` attribute requires `Xunit.Extensions.AssemblyFixture`:

Add to `test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj`:
```xml
<PackageReference Include="Xunit.Extensions.AssemblyFixture" Version="1.4.8" />
```

### 7.1 `GlobalSetup.cs`

```csharp
using Xunit;
using SyncSystem.Tests.Integration.Framework;

[assembly: AssemblyFixture(typeof(SyncSystem.Tests.Integration.GlobalSetup))]

namespace SyncSystem.Tests.Integration;

public sealed class GlobalSetup : IDisposable
{
    public GlobalSetup()
    {
        StrayProcessKiller.KillAllDotnet();
        TestArtifacts.ClearAllOlderThan(TimeSpan.FromHours(24));
    }

    public void Dispose() => StrayProcessKiller.KillAllDotnet();
}
```

### 7.2 `Framework/StrayProcessKiller.cs`

```csharp
namespace SyncSystem.Tests.Integration.Framework;

public static class StrayProcessKiller
{
    private static readonly string[] TargetNames =
        ["dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp",
         "SyncSystem.Publish.Cli"];

    public static void KillAllDotnet()
    {
        var currentPid = Environment.ProcessId;
        foreach (var name in TargetNames)
        {
            try
            {
                foreach (var proc in System.Diagnostics.Process.GetProcessesByName(name))
                {
                    if (proc.Id == currentPid) continue;
                    try { proc.Kill(entireProcessTree: true); proc.WaitForExit(3000); }
                    catch { /* best-effort */ }
                    finally { proc.Dispose(); }
                }
            }
            catch { /* best-effort */ }
        }
    }
}
```

### 7.3 `Framework/TestArtifacts.cs`

```csharp
namespace SyncSystem.Tests.Integration.Framework;

public static class TestArtifacts
{
    public static void ClearAllOlderThan(TimeSpan age)
    {
        var root = TestFsLayout.GlobalTestRoot();
        if (!Directory.Exists(root)) return;
        var cutoff = DateTime.UtcNow - age;
        foreach (var dir in Directory.GetDirectories(root))
        {
            try
            {
                if (Directory.GetCreationTimeUtc(dir) < cutoff)
                    Directory.Delete(dir, recursive: true);
            }
            catch { /* best-effort */ }
        }
    }
}
```

### 7.4 `Framework/TestFsLayout.cs`

Implement exactly the public API from `doc/phase1_test_design.md §4.2`:

```csharp
namespace SyncSystem.Tests.Integration.Framework;

public sealed class TestFsLayout
{
    public string TestRoot   { get; }   // GlobalTestRoot()
    public string RunRoot    { get; }   // {TestRoot}/{runId}
    public string NasRoot    { get; }   // {RunRoot}/nas
    public string SourceRoot { get; }   // {RunRoot}/publish-source
    public string MachinesRoot { get; } // {RunRoot}/machines
    public string ArtifactsRoot { get; } // {TestRoot}/_artifacts  (NOT under RunRoot)
    public string LogsRoot   { get; }   // {RunRoot}/logs

    // constructor is private — use Create()
    private TestFsLayout(string testRoot, string runId) { ... }

    public static TestFsLayout Create(string globalTestRoot) { ... }

    // Creates all directories for this run
    public void CreateAll(string runId) { ... }

    // NAS path helpers
    public string NasBundleDir(string bundleId)
        => Path.Combine(NasRoot, "bundles", bundleId);
    public string NasBundleVersionDir(string bundleId, string version)
        => Path.Combine(NasBundleDir(bundleId), "versions", version);
    public string NasManifestPath(string bundleId, string version)
        => Path.Combine(NasBundleVersionDir(bundleId, version), "manifest.json");
    public string NasLatestPointerPath(string bundleId)
        => Path.Combine(NasBundleDir(bundleId), "latest.json");
    public string NasPublishedJsonPath(string bundleId, string version)
        => Path.Combine(NasBundleVersionDir(bundleId, version), "published.json");
    public string NasBundleZipPath(string bundleId, string version)
        => Path.Combine(NasBundleVersionDir(bundleId, version), "bundle.zip");
    public string NasRawFilePath(string bundleId, string version, string fileName)
        => Path.Combine(NasBundleVersionDir(bundleId, version), fileName);
    public string NasDraftDir(string bundleId)
        => Path.Combine(NasBundleDir(bundleId), "_draft");
    public string NasTrashDir(string bundleId)
        => Path.Combine(NasBundleDir(bundleId), "_trash");

    // Source directory for a given bundleId (under SourceRoot)
    public string SourceDir(string bundleId)
        => Path.Combine(SourceRoot, bundleId);

    // Delete the entire RunRoot
    public void DeleteRunRoot()
        { try { if (Directory.Exists(RunRoot)) Directory.Delete(RunRoot, true); } catch { } }

    // Preserve logs for a failed test
    public void PreserveLogsForFailure(string testFullName)
    {
        var ts = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        var safe = string.Concat(testFullName.Select(c =>
            Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var dest = Path.Combine(ArtifactsRoot, $"{safe}-{ts}");
        Directory.CreateDirectory(dest);

        // Copy syncpub log files
        var logsDir = Path.Combine(dest, "syncpub-logs");
        Directory.CreateDirectory(logsDir);
        if (Directory.Exists(LogsRoot))
            CopyDirectory(LogsRoot, logsDir);

        // Copy NAS snapshot
        var nasSnapshotDir = Path.Combine(dest, "nas-snapshot");
        Directory.CreateDirectory(nasSnapshotDir);
        if (Directory.Exists(NasRoot))
            CopyDirectory(NasRoot, nasSnapshotDir);
    }

    public static string GlobalTestRoot()
        => Environment.GetEnvironmentVariable("SYNC_TEST_ROOT")
           ?? Path.Combine(Path.GetTempPath(), "SyncSystem.Tests");

    private static void CopyDirectory(string source, string dest)
    {
        foreach (var dir in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(dir.Replace(source, dest));
        foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            File.Copy(file, file.Replace(source, dest), overwrite: true);
    }
}
```

**Important:** `TestFsLayout.Create(globalTestRoot)` creates a new layout with a fresh `runId = Guid.NewGuid().ToString("N")[..8]`. `CreateAll(runId)` is called later from `Phase1Workspace.CreateAsync` to actually mkdir the directories. The `RunRoot` property is fixed at construction as `{TestRoot}/{runId}`.

### 7.5 `Framework/BundleFactory.cs`

```csharp
namespace SyncSystem.Tests.Integration.Framework;

public sealed class BundleFactory
{
    private readonly TestFsLayout _fs;

    public BundleFactory(TestFsLayout fs) => _fs = fs;

    public string CreateSourceDir(string bundleId, IReadOnlyDictionary<string, byte[]> files)
    {
        var dir = _fs.SourceDir(bundleId);
        Directory.CreateDirectory(dir);
        foreach (var (relPath, content) in files)
        {
            var fullPath = Path.Combine(dir, relPath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            var tmp = fullPath + ".tmp";
            File.WriteAllBytes(tmp, content);
            File.Move(tmp, fullPath, overwrite: true);
        }
        return dir;
    }

    public string CreateSourceDir(string bundleId, IReadOnlyDictionary<string, string> textFiles)
    {
        // Convert text files to bytes (UTF-8, LF line endings)
        var bytes = textFiles.ToDictionary(
            kvp => kvp.Key,
            kvp => System.Text.Encoding.UTF8.GetBytes(kvp.Value.Replace("\r\n", "\n")));
        return CreateSourceDir(bundleId, bytes);
    }

    public string CreateSingleFileSource(string bundleId, string fileName, byte[] content)
        => CreateSourceDir(bundleId, new Dictionary<string, byte[]> { [fileName] = content });

    public string CreateEmptySource(string bundleId)
    {
        var dir = _fs.SourceDir(bundleId);
        Directory.CreateDirectory(dir);
        return dir;
    }
}
```

### 7.6 `Framework/PublishCli.cs`

Contains `PublishCli`, `PublishRequest`, `PublishResult`, `PublishFailureInjection`, `PublishFailurePoint`.

```csharp
using System.Diagnostics;
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

public sealed class PublishCli
{
    private static readonly string ExePath = FindCliExe();
    private readonly TestFsLayout _fs;
    private readonly ITestOutputHelper _output;

    public PublishCli(TestFsLayout fs, ITestOutputHelper output)
    {
        _fs = fs;
        _output = output;
    }

    public async Task<PublishResult> RunAsync(
        PublishRequest request,
        CancellationToken ct = default)
    {
        var args = BuildArgs(request);
        _output.WriteLine($"[publish] syncpub {string.Join(" ", args)}");

        var psi = new ProcessStartInfo(ExePath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError  = true,
            UseShellExecute        = false,
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);

        var sw = Stopwatch.StartNew();
        using var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start: {ExePath}");

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        var stdout   = await stdoutTask.ConfigureAwait(false);
        var stderr   = await stderrTask.ConfigureAwait(false);
        sw.Stop();

        // Parse LOG_FILE= from first stdout line
        var logFilePath = string.Empty;
        var firstLine   = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                                .FirstOrDefault()?.Trim() ?? string.Empty;
        if (firstLine.StartsWith("LOG_FILE=", StringComparison.Ordinal))
            logFilePath = firstLine["LOG_FILE=".Length..].Trim();

        if (proc.ExitCode != 0 && !string.IsNullOrEmpty(logFilePath) && File.Exists(logFilePath))
        {
            _output.WriteLine($"[failure] syncpub exited {proc.ExitCode}; log: {logFilePath}");
            try
            {
                var logContent = await File.ReadAllTextAsync(logFilePath, ct).ConfigureAwait(false);
                // Copy log to the test run's logs dir for PreserveLogsForFailure
                var logDest = Path.Combine(_fs.LogsRoot, Path.GetFileName(logFilePath));
                Directory.CreateDirectory(Path.GetDirectoryName(logDest)!);
                await File.WriteAllTextAsync(logDest, logContent, ct).ConfigureAwait(false);
            }
            catch { /* best-effort */ }
        }

        return new PublishResult(proc.ExitCode, stdout, stderr, logFilePath, sw.Elapsed);
    }

    private static List<string> BuildArgs(PublishRequest req)
    {
        var args = new List<string>
        {
            "publish",
            req.BundleId,
            req.Version,
            "--source-dir",     req.SourceDir,
            "--nas-root",       req.NasRoot ?? throw new ArgumentException("NasRoot required"),
            "--category",       req.DataCategory,
            "--container",      req.Container,
            "--activation-mode", req.ActivationMode,
            "--target-path",    req.TargetPath,
        };
        if (req.RetentionCount.HasValue)
        {
            args.Add("--retention-count");
            args.Add(req.RetentionCount.Value.ToString());
        }
        if (req.ChunkSizeBytes.HasValue)
        {
            args.Add("--chunk-size");
            args.Add(req.ChunkSizeBytes.Value.ToString());
        }
        if (req.RequiredForSession)
            args.Add("--required-for-session");
        if (req.FailAfter is not null)
        {
            args.Add("--fail-after");
            args.Add(req.FailAfter.Point.ToString());
        }
        return args;
    }

    private static string FindCliExe()
    {
        var asmLocation = typeof(PublishCli).Assembly.Location;
        var dir = new DirectoryInfo(Path.GetDirectoryName(asmLocation)!);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "SyncSystem.sln")))
            dir = dir.Parent;
        if (dir is null)
            throw new InvalidOperationException("Cannot find workspace root (SyncSystem.sln not found).");
        return Path.Combine(dir.FullName, "src", "SyncSystem.Publish.Cli",
                            "bin", "Debug", "net8.0", "SyncSystem.Publish.Cli.exe");
    }
}

// ── DTOs ──────────────────────────────────────────────────────────────────────

public sealed record PublishRequest(
    string SourceDir,
    string BundleId,
    string Version,
    string DataCategory         = "RuntimeAsset",
    string Container            = "zip",
    string ActivationMode       = "atomic-directory-swap",
    string TargetPath           = "Default",
    string? NasRoot             = null,           // resolved by Phase1Workspace when null
    int? RetentionCount         = null,
    int? ChunkSizeBytes         = null,
    bool RequiredForSession     = false,
    PublishFailureInjection? FailAfter = null);

public sealed record PublishResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    string LogFilePath,
    TimeSpan Duration);

public sealed record PublishFailureInjection(PublishFailurePoint Point);

public enum PublishFailurePoint
{
    None,
    DraftZipWritten,
    DraftManifestWritten,
    DraftPublishedWritten,
    BeforeLatestPointer,
    AfterLatestPointer,
}
```

**Important:** The `NasRoot` in `PublishRequest` is resolved by `Phase1Workspace` before calling `RunAsync`. The workspace sets it from `Fs.NasRoot`.

Update `Phase1Workspace.RunAsync` (in `Phase1Workspace.cs`) to inject `NasRoot` if null:

```csharp
public Task<PublishResult> RunAsync(PublishRequest request, CancellationToken ct = default)
    => Publish.RunAsync(request with { NasRoot = request.NasRoot ?? Fs.NasRoot }, ct);
```

### 7.7 `Framework/FsAssertions.cs`

Implement all methods listed in `doc/phase1_test_design.md §4.5`. Each method on failure raises `Xunit.Sdk.XunitException` with a descriptive message including the path and a short directory listing of the parent dir.

```csharp
using System.Security.Cryptography;
using System.Text.Json;
using Xunit.Sdk;

namespace SyncSystem.Tests.Integration.Framework;

public static class FsAssertions
{
    public static void FileExists(string path)
    {
        if (!File.Exists(path))
            throw new XunitException($"Expected file to exist: {path}\n{ParentListing(path)}");
    }

    public static void FileDoesNotExist(string path)
    {
        if (File.Exists(path))
            throw new XunitException($"Expected file NOT to exist: {path}\n{ParentListing(path)}");
    }

    public static void DirectoryExists(string path)
    {
        if (!Directory.Exists(path))
            throw new XunitException($"Expected directory to exist: {path}\n{ParentListing(path)}");
    }

    public static void DirectoryDoesNotExist(string path)
    {
        if (Directory.Exists(path))
            throw new XunitException($"Expected directory NOT to exist: {path}");
    }

    public static void DirectoryIsEmpty(string path)
    {
        if (!Directory.Exists(path)) return; // non-existent = empty for this assertion
        var entries = Directory.GetFileSystemEntries(path);
        if (entries.Length != 0)
            throw new XunitException(
                $"Expected directory to be empty: {path}\nContains:\n  " +
                string.Join("\n  ", entries.Select(Path.GetFileName)));
    }

    public static void DirectoryHasExactly(string path, params string[] expectedNames)
    {
        DirectoryExists(path);
        var actual   = Directory.GetFileSystemEntries(path)
                                .Select(Path.GetFileName).OrderBy(x => x).ToArray();
        var expected = expectedNames.OrderBy(x => x).ToArray();
        if (!actual.SequenceEqual(expected))
            throw new XunitException(
                $"Directory contents mismatch: {path}\n" +
                $"  Expected: {string.Join(", ", expected)}\n" +
                $"  Actual:   {string.Join(", ", actual)}");
    }

    public static void FileSizeIs(string path, long expected)
    {
        FileExists(path);
        var actual = new System.IO.FileInfo(path).Length;
        if (actual != expected)
            throw new XunitException($"File size mismatch: {path}\n  Expected: {expected}\n  Actual: {actual}");
    }

    public static void FileContentEquals(string path, byte[] expected)
    {
        FileExists(path);
        var actual = File.ReadAllBytes(path);
        if (!actual.SequenceEqual(expected))
            throw new XunitException(
                $"File content mismatch: {path}\n  Expected length: {expected.Length}\n  Actual length: {actual.Length}");
    }

    public static void FileContentEquals(string path, string expectedUtf8)
        => FileContentEquals(path, System.Text.Encoding.UTF8.GetBytes(expectedUtf8));

    public static void FileSha256Is(string path, string expectedSha256)
    {
        FileExists(path);
        using var fs     = File.OpenRead(path);
        var hashBytes    = SHA256.HashData(fs);
        var actual       = "sha256:" + Convert.ToHexString(hashBytes).ToLowerInvariant();
        if (actual != expectedSha256)
            throw new XunitException(
                $"SHA-256 mismatch: {path}\n  Expected: {expectedSha256}\n  Actual:   {actual}");
    }

    public static void JsonFileContains<T>(string path, Func<T, bool> predicate)
    {
        FileExists(path);
        var json = File.ReadAllText(path);
        var obj  = JsonSerializer.Deserialize<T>(json,
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        if (obj is null || !predicate(obj))
            throw new XunitException(
                $"JSON file failed predicate: {path}\n  Content: {json[..Math.Min(300, json.Length)]}");
    }

    public static void TextFileMatches(string path, string regexPattern)
    {
        FileExists(path);
        var content = File.ReadAllText(path);
        if (!System.Text.RegularExpressions.Regex.IsMatch(content, regexPattern))
            throw new XunitException(
                $"Text file does not match pattern '{regexPattern}': {path}\n" +
                $"  Content: {content[..Math.Min(300, content.Length)]}");
    }

    // ── Internal helpers ──────────────────────────────────────────────────────

    private static string ParentListing(string path)
    {
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent)) return "(parent directory does not exist)";
        var entries = Directory.GetFileSystemEntries(parent);
        if (entries.Length == 0) return "(parent directory is empty)";
        return "Parent listing:\n  " + string.Join("\n  ", entries.Select(Path.GetFileName));
    }
}
```

### 7.8 `Framework/BundleManifestReader.cs`

Provides strongly-typed manifest reading for test code. These are TEST-side types, not the production `SyncSystem.Manifest.BundleManifest` record (which uses different serialization wrappers). Define them here in the test project:

```csharp
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SyncSystem.Tests.Integration.Framework;

public static class BundleManifestReader
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static TestBundleManifest Read(string manifestPath)
    {
        var json = File.ReadAllText(manifestPath);
        return Parse(json);
    }

    public static TestBundleManifest Parse(string json)
        => JsonSerializer.Deserialize<TestBundleManifest>(json, Options)
           ?? throw new InvalidOperationException($"Failed to parse manifest JSON: {json[..Math.Min(200, json.Length)]}");
}

// Test-side manifest records (camelCase JSON, nullable collections)
public sealed record TestBundleManifest(
    [property: JsonPropertyName("schemaVersion")]  int? SchemaVersion,
    [property: JsonPropertyName("bundleId")]       string BundleId,
    [property: JsonPropertyName("version")]        string Version,
    [property: JsonPropertyName("dataCategory")]   string DataCategory,
    [property: JsonPropertyName("container")]      string Container,
    [property: JsonPropertyName("groupHash")]      string GroupHash,
    [property: JsonPropertyName("totalBytes")]     long TotalBytes,
    [property: JsonPropertyName("fileCount")]      int FileCount,
    [property: JsonPropertyName("archive")]        TestArchiveInfo? Archive,
    [property: JsonPropertyName("files")]          IReadOnlyList<TestFileEntry>? Files,
    [property: JsonPropertyName("file")]           TestFileEntry? File,
    [property: JsonPropertyName("chunks")]         IReadOnlyList<TestChunkEntry>? Chunks,
    [property: JsonPropertyName("activation")]     TestActivationInfo? Activation);

public sealed record TestArchiveInfo(
    [property: JsonPropertyName("name")]   string Name,
    [property: JsonPropertyName("size")]   long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record TestFileEntry(
    [property: JsonPropertyName("path")]   string Path,
    [property: JsonPropertyName("size")]   long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record TestChunkEntry(
    [property: JsonPropertyName("index")]  int Index,
    [property: JsonPropertyName("offset")] long Offset,
    [property: JsonPropertyName("size")]   long Size,
    [property: JsonPropertyName("sha256")] string Sha256);

public sealed record TestActivationInfo(
    [property: JsonPropertyName("mode")]       string Mode,
    [property: JsonPropertyName("targetPath")] string? TargetPath);
```

**Note:** The production manifest uses `ManifestVersion` for `schemaVersion` and camelCase field names. Use `PropertyNameCaseInsensitive = true` for resilience.

### 7.9 `Framework/Phase1Workspace.cs`

```csharp
using Xunit.Abstractions;

namespace SyncSystem.Tests.Integration.Framework;

public sealed class Phase1Workspace : IAsyncDisposable
{
    private readonly ITestOutputHelper _output;

    public TestFsLayout Fs      { get; }
    public BundleFactory Bundles { get; }
    public PublishCli    Publish { get; }
    public string        RunId   { get; }

    private Phase1Workspace(
        TestFsLayout fs, BundleFactory bundles, PublishCli publish,
        string runId, ITestOutputHelper output)
    {
        Fs      = fs;
        Bundles = bundles;
        Publish = publish;
        RunId   = runId;
        _output = output;
    }

    public static Task<Phase1Workspace> CreateAsync(ITestOutputHelper output)
    {
        StrayProcessKiller.KillAllDotnet();
        var runId = Guid.NewGuid().ToString("N")[..8];
        var fs    = TestFsLayout.Create(TestFsLayout.GlobalTestRoot());
        fs.CreateAll(runId);
        output.WriteLine($"[setup] runId = {runId}");
        output.WriteLine($"[setup] nas   = {fs.NasRoot}");
        output.WriteLine($"[setup] logs  = {fs.LogsRoot}");
        var bundles = new BundleFactory(fs);
        var publish = new PublishCli(fs, output);
        return Task.FromResult(new Phase1Workspace(fs, bundles, publish, runId, output));
    }

    /// <summary>
    /// Run publish, automatically injecting NasRoot from the workspace.
    /// </summary>
    public Task<PublishResult> RunPublishAsync(
        PublishRequest request, CancellationToken ct = default)
        => Publish.RunAsync(request with { NasRoot = request.NasRoot ?? Fs.NasRoot }, ct);

    public async ValueTask DisposeAsync()
    {
        try { Fs.DeleteRunRoot(); }
        catch { /* best-effort */ }
        StrayProcessKiller.KillAllDotnet();
        await Task.CompletedTask;
    }
}
```

`TestFsLayout.CreateAll(runId)` must create: `RunRoot`, `NasRoot`, `SourceRoot`, `MachinesRoot`, `LogsRoot`, `ArtifactsRoot`.

### 7.10 `Fixtures/BundleFixtures.cs`

Defines all 7 canonical test fixtures. Each factory method creates the source directory and returns its path.

```csharp
namespace SyncSystem.Tests.Integration.Fixtures;

public static class BundleFixtures
{
    /// <summary>Empty source directory — for negative tests.</summary>
    public static string Empty(BundleFactory factory, string bundleId)
        => factory.CreateEmptySource(bundleId);

    /// <summary>One UTF-8 text file, ~100 bytes.</summary>
    public static string SingleSmallFile(BundleFactory factory, string bundleId)
        => factory.CreateSourceDir(bundleId, new Dictionary<string, string>
        {
            ["readme.txt"] = "Hello SyncSystem Phase 1 — single small file fixture.\n"
        });

    /// <summary>Three small JSON files in two directories (Config bundle shape).</summary>
    public static string ThreeJsonFiles(BundleFactory factory, string bundleId)
        => factory.CreateSourceDir(bundleId, new Dictionary<string, string>
        {
            ["config/app.json"]   = "{\"version\":1,\"mode\":\"release\"}\n",
            ["config/feat.json"]  = "{\"featureA\":true,\"featureB\":false}\n",
            ["templates/x.tmpl"]  = "Hello {{name}}, welcome to {{app}}.\n",
        });

    /// <summary>One JSON + one binary (256 bytes fixed pattern) + one 10 KB text (RuntimeAsset shape).</summary>
    public static string MixedContent(BundleFactory factory, string bundleId)
    {
        // Fixed binary pattern: bytes 0..255 repeated
        var binData = new byte[256];
        for (int i = 0; i < 256; i++) binData[i] = (byte)i;

        // 10 KB of deterministic text (no timestamps)
        var textSb = new System.Text.StringBuilder();
        for (int i = 0; i < 200; i++)
            textSb.AppendLine($"Line {i:D4}: The quick brown fox jumps over the lazy dog.");
        var text = textSb.ToString().Replace("\r\n", "\n");

        return factory.CreateSourceDir(bundleId, new Dictionary<string, byte[]>
        {
            ["config.json"] = System.Text.Encoding.UTF8.GetBytes("{\"mixed\":true}\n"),
            ["data/binary.bin"] = binData,
            ["data/text.txt"] = System.Text.Encoding.UTF8.GetBytes(text),
        });
    }

    /// <summary>One 64 MB file with deterministic byte pattern (single-chunk raw bundle).</summary>
    public static string SingleRawFile_64MB(BundleFactory factory, string bundleId)
    {
        const int size = 64 * 1024 * 1024;
        var data = MakeDeterministicBytes(size, seed: 0x42);
        return factory.CreateSingleFileSource(bundleId, "dataset.bin", data);
    }

    /// <summary>One 192 MB file (3 chunks at 64 MB each) for multi-chunk raw bundle test.</summary>
    public static string SingleRawFile_192MB(BundleFactory factory, string bundleId)
    {
        const int size = 192 * 1024 * 1024;
        var data = MakeDeterministicBytes(size, seed: 0x77);
        return factory.CreateSingleFileSource(bundleId, "bigdata.bin", data);
    }

    /// <summary>Same content as ThreeJsonFiles — used for idempotency tests.</summary>
    public static string IdempotencySource_A(BundleFactory factory, string bundleId)
        => ThreeJsonFiles(factory, bundleId);

    // ── Private helpers ──────────────────────────────────────────────────────

    private static byte[] MakeDeterministicBytes(int size, byte seed)
    {
        var data = new byte[size];
        // Pattern: repeating 0..255 XOR'd with seed for variety
        for (int i = 0; i < size; i++)
            data[i] = (byte)((i % 256) ^ seed);
        return data;
    }
}
```

**Import:** Add `using SyncSystem.Tests.Integration.Framework;` at top of `BundleFixtures.cs`.

### C-0 + 7 Verification step

After implementing corrective task C-0 and SYN-P1-007, run:
```
dotnet build SyncSystem.sln -c Debug
dotnet test SyncSystem.sln -c Debug --logger "console;verbosity=minimal"
```
All existing tests must still pass (132+ now with corrective tests). Framework types must compile.

Write a quick smoke test in a temporary helper (or use the existing `Phase1PlaceholderTests.cs`) to verify `Phase1Workspace.CreateAsync` works end-to-end:

```csharp
[Fact]
[Trait("Phase", "1")]
public async Task Phase1Workspace_CreateAndDispose_Works()
{
    await using var ws = await Phase1Workspace.CreateAsync(_output);
    Assert.True(Directory.Exists(ws.Fs.NasRoot), "NAS root should be created");
    Assert.True(Directory.Exists(ws.Fs.SourceRoot), "Source root should be created");
}
```

---

## TASK SYN-P1-008: Phase 1 Integration Tests

**File:** `test/SyncSystem.Tests.Integration/Phase1IntegrationTests.cs`

All tests must be decorated `[Trait("Phase", "1")]`. Use `Phase1Workspace`, `BundleFixtures`, `FsAssertions`, and `BundleManifestReader` throughout.

The test class receives `ITestOutputHelper` via constructor injection:

```csharp
public sealed class Phase1IntegrationTests
{
    private readonly ITestOutputHelper _output;
    public Phase1IntegrationTests(ITestOutputHelper output) => _output = output;
    // ... all tests use:  await using var ws = await Phase1Workspace.CreateAsync(_output);
}
```

### 6.1 Schema Validity Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task SchemaValidity_ZipConfig_ThreeJsonFiles_ManifestValid()
// Calls BundleFixtures.ThreeJsonFiles, publishes as Config/zip/atomic-directory-swap
// Asserts: exit 0, manifest.Container=="zip", manifest.SchemaVersion==1,
//          manifest.BundleId correct, manifest.Archive not null, manifest.Files.Count==3,
//          manifest.GroupHash == manifest.Archive.Sha256

[Fact][Trait("Phase","1")]
public async Task SchemaValidity_RawChunkedHugeFile_64MB_ManifestValid()
// Calls BundleFixtures.SingleRawFile_64MB, publishes as ChunkedHugeFile/none/in-place --chunk-size 67108864
// Asserts: exit 0, manifest.Container=="none", manifest.File not null, manifest.Archive is null,
//          manifest.Files is null, manifest.Chunks.Count==1, chunks[0].Index==0, chunks[0].Offset==0

[Fact][Trait("Phase","1")]
public async Task SchemaValidity_CooperativeHotSwap_ActivationModeInManifest()
// Publishes MixedContent with --activation-mode cooperative-hot-swap --target-path "App/Config"
// Asserts: exit 0, manifest.Activation.Mode == "cooperative-hot-swap",
//          manifest.Activation.TargetPath == "App/Config"

[Fact][Trait("Phase","1")]
public async Task SchemaValidity_NonExistentSourcePath_Exits2_NoNasChanges()
// Invokes publish with a non-existent source path
// Asserts: exit 2, stderr matches ERROR [code=2]:, NasRoot has no bundles/ subdirectory

[Fact][Trait("Phase","1")]
public async Task SchemaValidity_ContainerZipWithChunkSize_Exits1()
// Publish with Container=zip and --chunk-size 67108864
// Asserts: exit 1, stderr matches ERROR [code=1]:

[Fact][Trait("Phase","1")]
public async Task SchemaValidity_InvalidBundleId_SpecialChars_Exits1()
// Publish with bundleId = "Invalid$Bundle!"
// Asserts: exit 1, stderr matches ERROR [code=1]:

[Fact][Trait("Phase","1")]
public async Task SchemaValidity_EmptySourceDirectory_Exits1()
// Publishes BundleFixtures.Empty
// Asserts: exit 1, stderr matches ERROR [code=1]:
```

### 6.2 NAS Layout Correctness Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task NasLayout_SinglePublish_CreatesCorrectDirectoryTree()
// Single zip publish of SingleSmallFile
// Asserts: versionDir exists, manifest.json exists, bundle.zip exists, published.json exists
// FsAssertions.DirectoryIsEmpty(ws.Fs.NasDraftDir("BundleX"))

[Fact][Trait("Phase","1")]
public async Task NasLayout_SinglePublish_CreatesLatestJson()
// Single zip publish, read latest.json, assert version matches

[Fact][Trait("Phase","1")]
public async Task NasLayout_SinglePublish_DraftDirEmptyAfterSuccess()
// Publish success → FsAssertions.DirectoryIsEmpty(ws.Fs.NasDraftDir(bundleId))

[Fact][Trait("Phase","1")]
public async Task NasLayout_TwoVersionsSameBundle_BothPresent()
// Publish v1 and v2 of same bundle, assert both version dirs exist,
// latest.json points to v2

[Fact][Trait("Phase","1")]
public async Task NasLayout_ThreeBundlesSeparateDirs_NoContamination()
// Publish bundles A, B, C; assert each has its own dir, no cross-contamination
```

### 6.3 Manifest Content Correctness Tests

These are the most detailed tests. Implement them using independent hash computation:

```csharp
[Fact][Trait("Phase","1")]
public async Task ManifestContent_Zip_GroupHashEqualsArchiveSha256()

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Zip_ArchiveSha256MatchesActualZipOnNas()
// FsAssertions.FileSha256Is(zipPath, manifest.Archive.Sha256)

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Zip_FileHashesMatchSourceFiles()
// For each FileEntry in manifest.Files:
// Compute SHA-256 of the original source file content → compare to entry.Sha256

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Zip_ArchiveSizeMatchesActualZipSize()
// new System.IO.FileInfo(zipPath).Length == manifest.Archive.Size

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Zip_TotalBytesEqualsSumOfFileSizes()
// manifest.TotalBytes == manifest.Files.Sum(f => f.Size)

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Raw_ChunksAreContiguous()
// SingleRawFile_64MB; chunks[0].Offset==0, sum of sizes == file.Size

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Raw_ChunksCoverFullFile()
// sum of chunk.Size == manifest.File.Size

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Raw_ChunkHashesMatchByteRanges()
// Read each byte range from the NAS raw file, compute SHA-256, compare to chunk.Sha256

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Raw_GroupHashEqualsMerkleRoot()
// Compute Merkle root from chunk hashes independently, compare to manifest.GroupHash

[Fact][Trait("Phase","1")]
public async Task ManifestContent_Raw_TotalBytesEqualsFileSize()
// manifest.TotalBytes == manifest.File.Size

[Fact][Trait("Phase","1")]
public async Task ManifestContent_PublishedJson_FieldsCorrect()
// Deserialize published.json, assert bundleId, version correct,
// publishedAt is a parseable DateTimeOffset within 30s of test start,
// publishUuid is a non-empty Guid string
```

For hash helpers in test code, add a private static helper:
```csharp
private static string ComputeSha256(byte[] data)
    => "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data)).ToLowerInvariant();

private static string ComputeFileSha256(string path)
{
    using var fs = File.OpenRead(path);
    return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs)).ToLowerInvariant();
}
```

For the Merkle root in test code:
```csharp
private static string ComputeMerkleRoot(IEnumerable<string> chunkSha256s)
{
    // SHA-256 of concatenated raw chunk hash bytes
    var allBytes = chunkSha256s
        .SelectMany(h => Convert.FromHexString(h["sha256:".Length..]))
        .ToArray();
    return "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(allBytes)).ToLowerInvariant();
}
```

### 6.4 Atomicity Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task Atomicity_FailAfterDraftZipWritten_VersionInvisible()
// Publish with FailAfter=DraftZipWritten
// Assert: ExitCode != 0, FsAssertions.DirectoryDoesNotExist(versionDir)

[Fact][Trait("Phase","1")]
public async Task Atomicity_FailAfterDraftManifestWritten_VersionInvisible()

[Fact][Trait("Phase","1")]
public async Task Atomicity_FailAfterDraftPublishedWritten_VersionInvisible()

[Fact][Trait("Phase","1")]
public async Task Atomicity_FailBeforeLatestPointer_VersionPresentPointerUntouched()
// Publish v1 successfully, then publish v2 with FailAfter=BeforeLatestPointer
// Assert: v2 versionDir EXISTS, latest.json still points to v1

[Theory][InlineData(10)][InlineData(50)][InlineData(150)][InlineData(300)]
[Trait("Phase","1")]
public async Task Atomicity_SigKill_NasCoherent(int delayMs)
// Start publish process, kill it after delayMs milliseconds
// Assert: either versionDir fully present (3 files) OR completely absent
// No half-baked state outside _draft/
// Implementation: launch syncpub as separate Process (not via PublishCli), kill via proc.Kill()

[Fact][Trait("Phase","1")]
public async Task Atomicity_RepublishAfterPartialFailure_Succeeds()
// Publish with FailAfter=DraftZipWritten (fails), then publish again with no FailAfter
// Assert second publish exits 0, version dir present and correct
```

**SIGKILL implementation detail:** For `Atomicity_SigKill_NasCoherent`, do NOT use `PublishCli.RunAsync` (which waits for exit). Instead, manually start the process, wait `delayMs`, call `proc.Kill(true)` (entire tree), then inspect NAS state. The coherence check is:
- If `versions/{v}/` exists: assert all 3 files (`manifest.json`, `bundle.zip`, `published.json`) exist
- If `versions/{v}/` does not exist: assert it truly does not exist (no partial dirs)
- In either case, there must be no subdirectories of `versions/{v}/` that contain only some of the 3 required files

### 6.5 Idempotency Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task Idempotency_PublishTwiceSameContent_BothExit0_ManifestUnchanged()
// Publish IdempotencySource_A twice with same args
// Assert: first exit 0, second exit 0, manifest from v1 unchanged (read both times, same groupHash)

[Fact][Trait("Phase","1")]
public async Task Idempotency_PublishDifferentContent_SameVersion_Exits4()
// Publish v1 with content A, then publish v1 with content B
// Assert: second exit 4, stderr matches ERROR [code=4]:, first version unchanged

[Fact][Trait("Phase","1")]
public async Task Idempotency_DeleteVersionThenRepublish_Succeeds_SameGroupHash()
// Publish IdempotencySource_A → note groupHash → delete versionDir → publish again
// Assert: second exit 0, new groupHash == original groupHash

[Fact][Trait("Phase","1")]
public async Task Idempotency_SameContentDifferentVersion_BothGroupHashesEqual()
// Publish ThreeJsonFiles as v1 and as v2 (same source content, different version arg)
// Assert: both exit 0, manifest1.GroupHash == manifest2.GroupHash (deterministic zip)
```

### 6.6 latest.json Pointer Behavior Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task LatestPointer_SinglePublish_LatestJsonCreated()
// Publish, assert latest.json exists with version == published version

[Fact][Trait("Phase","1")]
public async Task LatestPointer_TwoPublishes_SecondOverrides()
// Publish v1, v2; assert latest.json.version == "v2"

[Fact][Trait("Phase","1")]
public async Task LatestPointer_SecondPublishFailsBeforePointer_FirstStillPointed()
// Publish v1, then publish v2 with FailAfter=BeforeLatestPointer
// Assert: latest.json.version still == "v1"

[Fact][Trait("Phase","1")]
public async Task LatestPointer_PublishedAt_WithinFiveSecondsOfNow()
// Single publish; read latest.json; assert publishedAt is within 5s of test start

[Fact][Trait("Phase","1")]
public async Task LatestPointer_ManualDelete_ThenRepublish_Recreated()
// Publish v1, delete latest.json, publish v1 again (idempotent: exit 0), latest.json re-created
```

**JSON type for latest.json deserialization:**
```csharp
private sealed record LatestPointer(
    [property: System.Text.Json.Serialization.JsonPropertyName("version")] string Version,
    [property: System.Text.Json.Serialization.JsonPropertyName("publishedAt")] DateTimeOffset PublishedAt);
```

**JSON type for published.json deserialization:**
```csharp
private sealed record PublishedJson(
    [property: System.Text.Json.Serialization.JsonPropertyName("bundleId")]    string BundleId,
    [property: System.Text.Json.Serialization.JsonPropertyName("version")]     string Version,
    [property: System.Text.Json.Serialization.JsonPropertyName("publishedAt")] DateTimeOffset PublishedAt,
    [property: System.Text.Json.Serialization.JsonPropertyName("publishedBy")] string? PublishedBy,
    [property: System.Text.Json.Serialization.JsonPropertyName("publishUuid")] string PublishUuid);
```

### 6.7 Concurrency Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task Concurrency_TwoParallelPublishes_DifferentBundles_BothExit0()
// Task.WhenAll: publish "Bundle-A" v1, "Bundle-B" v1 concurrently
// Assert: both exit 0

[Fact][Trait("Phase","1")]
public async Task Concurrency_TwoParallelPublishes_SameBundle_DifferentVersions_BothExit0()
// Task.WhenAll: publish "Bundle-C" v1, "Bundle-C" v2 concurrently
// Assert: both exit 0, both version dirs present

[Fact][Trait("Phase","1")]
public async Task Concurrency_TwoParallelPublishes_SameVersion_SameContent_BothExit0()
// Task.WhenAll: publish "Bundle-D" v1 x2 with identical source
// Assert: both exit 0 (one writes, other detects idempotent match)

[Fact][Trait("Phase","1")]
public async Task Concurrency_TwoParallelPublishes_SameVersion_DifferentContent_ExactlyOneExit0OneExit4()
// Two different source dirs, same (bundleId, version)
// Task.WhenAll both publishes
// Assert: results contain exactly one exit 0 and exactly one exit 4
```

### 6.8 Error Message Tests

```csharp
[Fact][Trait("Phase","1")]
public async Task ErrorMessages_Exit1_MatchesPattern()
// Empty source dir → exit 1; Assert.Matches(@"ERROR \[code=1\]:", result.Stderr)

[Fact][Trait("Phase","1")]
public async Task ErrorMessages_Exit2_MatchesPattern_NamesPath()
// Non-existent source → exit 2; stderr matches ERROR [code=2]: and contains the path

[Fact][Trait("Phase","1")]
public async Task ErrorMessages_Exit3_MatchesPattern_NamesNasPath()
// Non-existent NAS root → exit 3; stderr matches ERROR [code=3]: and contains NAS path

[Fact][Trait("Phase","1")]
public async Task ErrorMessages_Exit4_MatchesPattern_NamesConflict()
// Publish twice with different content → exit 4; stderr matches ERROR [code=4]:
// assert stderr contains bundleId and version

[Fact][Trait("Phase","1")]
public async Task ErrorMessages_LogFileContainsErrorDetail()
// Non-existent source path → exit 2; read log file, assert it contains the error event
// LogFilePath parsed from stdout "LOG_FILE=..." line
```

---

## Success Conditions

After all three tasks are complete:

1. `dotnet build SyncSystem.sln -c Debug` exits 0, zero errors, zero warnings.
2. `dotnet test SyncSystem.sln -c Debug --logger "console;verbosity=minimal"` exits 0. ALL tests pass (132 baseline + new corrective + new integration).
3. `dotnet test SyncSystem.sln -c Debug --filter "Phase=1"` exits 0. Selects ONLY Phase=1 tests. At minimum 50 Phase 1 tests.
4. `Phase1Workspace.CreateAsync` produces directories under `%TEMP%\SyncSystem.Tests\{runId}/`.
5. The idempotency smoke test passes: same source → same groupHash on second publish.
6. The conflict test passes: different source → exit 4, stderr contains `ERROR [code=4]:`.
7. All 6.1–6.8 scenario tables have at least one test each.

---

## Common Pitfalls

- **`xunit.extensions.assemblyfixture`**: `[assembly: AssemblyFixture(...)]` requires the `Xunit.Extensions.AssemblyFixture` package. Without it, the attribute is unknown.
- **`ITestOutputHelper` import**: `using Xunit.Abstractions;`
- **`XunitException`**: `using Xunit.Sdk;` — this is in the `xunit.core` package already referenced.
- **`ReadToEndAsync` with CancellationToken**: `.NET 8` `ReadToEndAsync(ct)` exists on `StreamReader`. Use it.
- **`.Replace("\r\n", "\n")` on all text fixture content**: Prevents CRLF from changing hashes between Windows runs.
- **`Path.Combine` vs `Path.DirectorySeparatorChar`**: Use `Path.Combine` for all path construction. When building zip relative paths, use `/` (forward slash) as separator.
- **`File.Move` with `overwrite: true`**: Available in .NET 6+. Use it for atomic file writes (`.tmp` then move).
- **Don't reference `SyncSystem.Manifest` types directly in test framework** (except `BundleManifestReader` which uses its own test-side record types). The test framework uses `TestBundleManifest` which deserializes from JSON independently.
- **`ManifestSerializer.Deserialize` takes `byte[]`** — not `string`. For the idempotency check in `Publisher.cs`, use `File.ReadAllBytesAsync` then `ManifestSerializer.Deserialize(bytes)`.
- **`--target-path` must have a value**: In `PublishCli.BuildArgs`, always pass `--target-path`. Default to `"Default"` if not specified in the request.
- **`chunk-size` option**: The `--chunk-size` option should be added to `PublishCommand.cs` if it doesn't exist. The `PublishRequest.ChunkSize` field exists; wire it.
- **Empty source validation**: Publisher must return exit 1 when source directory is empty (no files). Currently this check is in `BuildZipPayloadAsync` — it throws `InvalidOperationException` on empty file list? No — actually it just creates an empty zip. Add explicit check: if `sourceFiles.Count == 0` → log error, return exit 1.

---

## Report

After completing all work, create `.dev/syncer/reports/BATCH-03-REPORT.md` with:
- All tasks completed
- Test count summary (before and after)
- List of all new files created and files modified
- Any issues encountered and how resolved
- Suggested commit message
