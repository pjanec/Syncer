# Phase 1 Test Design
## Publish Gate, NAS Layout, Manifest Schema

*Companion to Test Framework Architecture, Phase 1 System Design*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 1 Tests Cover

Phase 1's system deliverables are: the `syncpub` CLI, the NAS directory layout, the bundle-manifest schema (zip and raw variants), atomic publish via `_draft/` staging, deterministic zip packing for idempotent re-publish, and the per-bundle `latest.json` pointer with per-version `published.json` metadata.

Phase 1's test deliverables establish the framework foundation that all later phase tests build on:

1. **Test project bootstrap** — `SyncSystem.Tests.Integration.csproj`, namespace layout, dependency graph, build-and-test reachable via `dotnet test`.
2. **Aggressive stray-process cleanup** wired into xUnit assembly fixtures, so it runs even though Phase 1 has no long-running processes — Phase 2 onward depends on this being in place.
3. **`TestFsLayout` foundation** — generates per-test directories under `{TestRoot}/{runId}/`, computes paths for NAS, machines, artifacts. Most extensively used in later phases but proven here.
4. **`PublishCli` wrapper** — invokes `syncpub.exe` as a subprocess, captures stdout (including the `LOG_FILE=` announcement), reads its log on failure, returns a typed result. This is *the* canonical way to publish bundles in every later phase's tests too.
5. **`BundleFactory`** — creates source directories of test content (small files, multi-file structures) from in-test descriptions; foundation for `SparseBundleFactory` in Phase 7.
6. **`FsAssertions`** — filesystem assertion helpers used throughout all phases (file exists, content equals, directory contents).
7. **CI/CD pipeline definition** — the actual `.yml` job that runs Phase 1 tests. Each later phase extends this with additional filters; Phase 1 establishes the template.
8. **Phase 1 test cases proper** — covering manifest schema, NAS layout, atomicity, idempotency, error handling for the publish workflow.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Master process | Phase 2 |
| Agent process | Phase 2 |
| HTTP-API-based test endpoints (`/api/test/...`) | Phase 2 (no master yet) |
| Diagnostic-bundle endpoint | Phase 2 |
| Time control (`TimeProvider` injection) | Phase 10 (where it first matters); the framework piece exists from Phase 1 but is unused |
| Failure injection middleware | Phase 4 (where networking matters) |
| Fake-app | Phase 6 |
| Sparse files | Phase 7 (the factory exists; tests don't use it yet) |

### 1.3 Definition of "Tests Pass"

After Phase 1 the CI/CD pipeline runs `dotnet test --filter "Phase=1"` and:

- Exit code 0
- All tests pass deterministically across at least 10 consecutive runs (no flakes)
- Total wall-clock time under 60 seconds on a developer laptop
- On a deliberately-induced failure (e.g. mutate a manifest field check), the framework writes `{TestRoot}/_artifacts/{testName}-{ts}/` containing `syncpub` log files and failure metadata; CI uploads it; an AI agent can read it and identify the assertion that failed without re-running the test

---

## 2. What's Under Test

### 2.1 The `syncpub` CLI

Invocation shape (from Phase 1 system design):

```
syncpub publish
  --source           <path to source files directory>
  --bundle-id        <string identifier>
  --version          <opaque version string>
  --data-category    <RuntimeAsset | Config | Dataset | ChunkedHugeFile>
  --container        <zip | none>
  --activation-mode  <atomic-directory-swap | in-place | cooperative-hot-swap>
  --target-path      <relative path under app data root>
  --nas              <absolute path to NAS bundles directory>
  [--retention-count N]
  [--chunk-size      bytes — only when container=none]
  [--required-for-session]
```

Exit codes (from Phase 1 system design §5.6):

| Code | Meaning |
|---|---|
| `0`  | Success |
| `1`  | Argument or input validation error |
| `2`  | Source files unreadable |
| `3`  | NAS unreachable or write-denied |
| `4`  | Version already exists with different content |
| `5`  | On-NAS verification failed (write corruption) |
| `6`  | Atomic rename failed |
| `10` | Publish succeeded but master notification failed |
| `99` | Unhandled exception |

Each test verifies the exit code is exactly the expected value.

Tests do NOT exercise an "interrupted" exit code — `syncpub` doesn't define one. SIGKILL / hard-crash recovery is observed through tombstone / orphan-directory state on the NAS, not through a process exit code.

### 2.2 The NAS Layout

After a successful publish:

```
{NasRoot}/
  bundles/
    {bundleId}/
      latest.json                                    contains: { version, publishedAt }
      versions/
        {version}/
          manifest.json
          bundle.zip                                 zip variant
            (or)
          {originalFileName}                         raw variant
          published.json
      _draft/                                        empty after success
      _trash/                                        empty in Phase 1 (GC is Phase 11)
```

For raw-variant bundles, the file under `versions/{version}/` has whatever name was in the source (e.g. `dataset.bin`). The manifest's `file.name` field records this.

### 2.3 The Manifest Schema

**Zip variant**:
```json
{
  "schemaVersion":  1,
  "bundleId":       "Scenario-Cfg",
  "version":        "v18",
  "dataCategory":   "Config",
  "container":      "zip",
  "groupHash":      "sha256:abc...",
  "totalBytes":     12345,
  "fileCount":      3,
  "archive": {
    "name":   "bundle.zip",
    "size":   8192,
    "sha256": "sha256:abc..."
  },
  "files": [
    { "path": "config/app.json",   "size": 4096, "sha256": "sha256:..." },
    { "path": "config/feat.json",  "size": 6144, "sha256": "sha256:..." },
    { "path": "templates/x.tmpl",  "size": 2105, "sha256": "sha256:..." }
  ],
  "activation": {
    "mode":       "atomic-directory-swap",
    "targetPath": "Config"
  }
}
```

`groupHash` for the zip variant is *exactly* `archive.sha256`.

**Raw variant**:
```json
{
  "schemaVersion":  1,
  "bundleId":       "TerrainDB",
  "version":        "2026-05-17-001",
  "dataCategory":   "ChunkedHugeFile",
  "container":      "none",
  "groupHash":      "sha256:def...",
  "totalBytes":     1073741824,
  "fileCount":      1,
  "file": {
    "name": "dataset.bin",
    "size": 1073741824
  },
  "chunks": [
    { "index": 0,  "offset": 0,        "size": 67108864, "sha256": "sha256:..." },
    { "index": 1,  "offset": 67108864, "size": 67108864, "sha256": "sha256:..." },
    /* ... */
  ],
  "activation": {
    "mode":       "in-place",
    "targetPath": "Data/Terrain/dataset.bin"
  }
}
```

`groupHash` for the raw variant is the Merkle root: SHA-256 of the concatenation of all chunk hash bytes (in chunk-index order).

### 2.4 The `latest.json` Pointer

```json
{
  "version":     "v18",
  "publishedAt": "2026-05-17T10:30:00Z"
}
```

Updated atomically (`.tmp` then `File.Move` overwrite) after the version directory is moved into place. If multiple versions of a bundle exist, `latest.json` references the most recently published one.

### 2.5 The `published.json` Metadata

```json
{
  "bundleId":      "Scenario-Cfg",
  "version":       "v18",
  "publishedAt":   "2026-05-17T10:30:00Z",
  "publishedBy":   "syncpub@buildhost-01",
  "publishUuid":   "..."
}
```

Lives at `versions/{version}/published.json`. The `publishUuid` is the publish-attempt UUID used to name the `_draft/` directory.

---

## 3. Topology

Phase 1 has no running processes other than the `syncpub` CLI which is short-lived and per-test. The "topology" for Phase 1 is degenerate:

```csharp
public sealed class Phase1Topology
{
    public string NasRoot { get; init; }              // {TestRoot}/{runId}/nas/
    public string SourceRoot { get; init; }           // {TestRoot}/{runId}/publish-source/
    public string ArtifactsRoot { get; init; }        // {TestRoot}/{runId}/artifacts/
    public string LogsRoot { get; init; }             // {TestRoot}/{runId}/logs/
}
```

No `TestCluster` facade with processes yet. Phase 1 tests use a lighter facade:

```csharp
public sealed class Phase1Workspace : IAsyncDisposable
{
    public Phase1Topology Topology { get; }
    public TestFsLayout Fs { get; }
    public BundleFactory Bundles { get; }
    public PublishCli Publish { get; }

    public static Task<Phase1Workspace> CreateAsync(...);
    public ValueTask DisposeAsync();
}
```

The full `TestCluster` arrives in Phase 2. `Phase1Workspace` and `TestCluster` share the same lifecycle hooks (stray-process cleanup, log discovery, artifact preservation on failure) — those are framework concerns that operate above the topology shape.

---

## 4. Framework Pieces Introduced in Phase 1

These framework components are created and proven during Phase 1. Each is reused by all subsequent phases.

### 4.1 `StrayProcessKiller`

Per architecture §15.0. Runs on assembly load/unload and at every workspace setup/teardown. In Phase 1 there are no long-running test processes to kill in practice, but the hook is wired up so Phase 2 inherits it working.

The xUnit assembly fixture:

```csharp
[assembly: AssemblyFixture(typeof(GlobalSetup))]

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

### 4.2 `TestFsLayout`

Generates and manages the per-test directory tree.

```csharp
public sealed class TestFsLayout
{
    public string TestRoot { get; }                                // {GlobalTestRoot}
    public string RunRoot { get; }                                 // {TestRoot}/{runId}
    public string NasRoot { get; }                                 // {RunRoot}/nas
    public string SourceRoot { get; }                              // {RunRoot}/publish-source
    public string MachinesRoot { get; }                            // {RunRoot}/machines   (unused in Phase 1)
    public string ArtifactsRoot { get; }                           // {TestRoot}/_artifacts  (NOT under RunRoot)
    public string LogsRoot { get; }                                // {RunRoot}/logs

    public static TestFsLayout Create(string globalTestRoot);

    public string NasBundleDir(string bundleId);
    public string NasBundleVersionDir(string bundleId, string version);
    public string NasManifestPath(string bundleId, string version);
    public string NasLatestPointerPath(string bundleId);
    public string NasPublishedJsonPath(string bundleId, string version);
    public string NasBundleZipPath(string bundleId, string version);
    public string NasRawFilePath(string bundleId, string version, string fileName);
    public string NasDraftDir(string bundleId);
    public string NasTrashDir(string bundleId);

    public string SourceDir(string bundleId);                      // where test content gets placed pre-publish

    public void DeleteRunRoot();
    public void PreserveLogsForFailure(string testFullName);
}
```

`GlobalTestRoot` defaults to `Path.Combine(Path.GetTempPath(), "SyncSystem.Tests")` — a fixed location under the user's temp dir so artifacts persist across CI runs. Configurable via env var `SYNC_TEST_ROOT`.

### 4.3 `BundleFactory`

Creates source directories of test content.

```csharp
public sealed class BundleFactory
{
    public BundleFactory(TestFsLayout fs);

    public string CreateSourceDir(string bundleId, IReadOnlyDictionary<string, byte[]> files);
    public string CreateSourceDir(string bundleId, IReadOnlyDictionary<string, string> textFiles);
    public string CreateSingleFileSource(string bundleId, string fileName, byte[] content);
    public string CreateEmptySource(string bundleId);              // for negative tests
}
```

Returns absolute path to the source directory, ready to feed to `syncpub --source`. Files are written atomically (`.tmp` then `File.Move`) to avoid race conditions where `syncpub` might see a partial file mid-write — not strictly needed in Phase 1 but it's a hygiene practice that costs nothing.

The factory writes the source files with deterministic byte content where possible (UTF-8 string literals, fixed test fixtures), so the resulting zip hashes are deterministic across runs.

### 4.4 `PublishCli`

The wrapper around `syncpub.exe`. Used in every phase from now on.

```csharp
public sealed class PublishCli
{
    public PublishCli(TestFsLayout fs, ITestOutputHelper output);

    public Task<PublishResult> RunAsync(PublishRequest request, CancellationToken ct = default);
}

public sealed record PublishRequest(
    string SourceDir,
    string BundleId,
    string Version,
    string DataCategory,                            // "RuntimeAsset" | "Config" | "Dataset" | "ChunkedHugeFile"
    string Container,                               // "zip" | "none"
    string ActivationMode,                          // "atomic-directory-swap" | "in-place" | "cooperative-hot-swap"
    string TargetPath,
    int? RetentionCount = null,
    int? ChunkSizeBytes = null,
    bool RequiredForSession = false,
    PublishFailureInjection? FailAfter = null);     // for atomicity tests

public sealed record PublishFailureInjection(PublishFailurePoint Point);

public enum PublishFailurePoint
{
    None,
    DraftZipWritten,           // after _draft/.../bundle.zip exists, before manifest
    DraftManifestWritten,      // after manifest.json exists in _draft, before published.json
    DraftPublishedWritten,     // after published.json exists in _draft, before atomic-move
    BeforeLatestPointer,       // after version directory moved, before latest.json update
    AfterLatestPointer         // success path; same as None but flag-driven for symmetry
}

public sealed record PublishResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    string LogFilePath,        // parsed from "LOG_FILE=..." on stdout
    TimeSpan Duration);
```

The `FailAfter` injection points are test-only behavior in `syncpub` itself, gated by the same `Testing.Enabled` compile-time symbol the master/agent use for their test-only API. When `Testing.Enabled` is false, `syncpub` ignores `--fail-after=` flags entirely.

`PublishCli.RunAsync` launches `syncpub.exe` with redirected stdout/stderr, parses the first stdout line as `LOG_FILE={path}`, captures all output, and returns the typed result. On non-zero exit, the caller (typically a test) reads the log file for diagnostic detail.

### 4.5 `FsAssertions`

Filesystem assertion helpers.

```csharp
public static class FsAssertions
{
    public static void FileExists(string path);
    public static void FileDoesNotExist(string path);
    public static void DirectoryExists(string path);
    public static void DirectoryDoesNotExist(string path);
    public static void DirectoryIsEmpty(string path);
    public static void DirectoryHasExactly(string path, params string[] expectedNames);
    public static void FileSizeIs(string path, long expected);
    public static void FileContentEquals(string path, byte[] expected);
    public static void FileContentEquals(string path, string expectedUtf8);
    public static void FileSha256Is(string path, string expectedSha256);  // "sha256:..." format
    public static void JsonFileContains<T>(string path, Func<T, bool> predicate);
    public static void TextFileMatches(string path, string regexPattern);
}
```

Each method on failure raises an xUnit `XunitException` with a descriptive message that includes:
- The path being checked
- The expected and actual values
- A short directory listing of the parent directory (helps when the assertion's path doesn't exist because something nearby has a slightly different name)

### 4.6 `BundleManifestReader`

Strongly-typed manifest parser:

```csharp
public static class BundleManifestReader
{
    public static BundleManifest Read(string manifestPath);
    public static BundleManifest Parse(string json);
}

public sealed record BundleManifest(
    int SchemaVersion,
    string BundleId,
    string Version,
    string DataCategory,
    string Container,
    string GroupHash,
    long TotalBytes,
    int FileCount,
    ArchiveInfo? Archive,                          // present iff container=zip
    IReadOnlyList<FileEntry>? Files,               // present iff container=zip
    FileEntry? File,                               // present iff container=none
    IReadOnlyList<ChunkEntry>? Chunks,             // present iff container=none
    ActivationInfo Activation);

public sealed record ArchiveInfo(string Name, long Size, string Sha256);
public sealed record FileEntry(string Path, long Size, string Sha256);
public sealed record ChunkEntry(int Index, long Offset, long Size, string Sha256);
public sealed record ActivationInfo(string Mode, string TargetPath);
```

Tests deserialize the production-emitted manifest into this record and inspect it. No reflection or string-based JSON peeking in test code.

### 4.7 `Phase1Workspace`

The top-level facade for Phase 1 tests. Per architecture §11.2's `TestCluster` shape, scaled down:

```csharp
public sealed class Phase1Workspace : IAsyncDisposable
{
    public TestFsLayout Fs { get; }
    public BundleFactory Bundles { get; }
    public PublishCli Publish { get; }
    public string RunId { get; }

    public static async Task<Phase1Workspace> CreateAsync(ITestOutputHelper output)
    {
        StrayProcessKiller.KillAllDotnet();             // belt-and-suspenders alongside assembly fixture
        var runId = Guid.NewGuid().ToString("N")[..8];
        var fs = TestFsLayout.Create(GlobalTestRoot());
        fs.CreateAll(runId);
        output.WriteLine($"[setup] runId = {runId}");
        output.WriteLine($"[setup] nas  = {fs.NasRoot}");
        output.WriteLine($"[setup] logs = {fs.LogsRoot}");
        return new Phase1Workspace(fs, runId, output);
    }

    public async ValueTask DisposeAsync()
    {
        // If the test failed, the FailureCapture hook (registered earlier) preserves artifacts.
        // Either way, delete the run-root.
        try { Fs.DeleteRunRoot(); } catch { /* best-effort */ }
        StrayProcessKiller.KillAllDotnet();
    }
}
```

The failure-capture hook is wired up via an xUnit `TestContext` integration that monitors test outcome and, on failure, calls `Fs.PreserveLogsForFailure(testName)` before disposal completes.

---

## 5. Test Fixtures

### 5.1 Bundle Content Fixtures

A small set of canonical bundle contents used across tests:

| Fixture | Description | Use |
|---|---|---|
| `Empty` | No files | Negative test (publish should reject) |
| `SingleSmallFile` | One UTF-8 text file, ~100 bytes | Smoke test, smallest valid bundle |
| `ThreeJsonFiles` | Three small JSON files in two directories | Typical Config bundle shape |
| `MixedContent` | One JSON, one binary (256 bytes of fixed pattern), one large-ish text (10 KB) | Typical RuntimeAsset bundle shape |
| `SingleRawFile_64MB` | One 64 MB file with deterministic pattern content | Raw bundle single-chunk test |
| `SingleRawFile_192MB` | One 192 MB file (3 chunks at 64 MB each) | Raw bundle multi-chunk test |
| `IdempotencySource_A` | Same as ThreeJsonFiles, distinguishable for re-publish test | Idempotent re-publish test |

The size of `SingleRawFile_192MB` is deliberate — 3 chunks lets us verify the chunk plan without sparse files (Phase 7 introduces sparse for larger sizes). 192 MB of real content takes about 1 second to write on a modern SSD; acceptable.

All fixtures are declared in `Fixtures/BundleFixtures.cs` as static factory methods that take a `BundleFactory` and produce a populated source directory.

### 5.2 Expected Manifests

For each fixture, the expected manifest is computed independently in test code and compared against `syncpub`'s output. The test computes:

- The expected SHA-256 of each input file (from the fixture's known content)
- The expected zip's SHA-256 (only after the first run; subsequent runs check it matches)
- For raw: the expected chunk hashes (from the deterministic content pattern), the expected Merkle root

The independently-computed expected manifest is what makes the test assertions reliable. If `syncpub` produces a different manifest than expected, the test fails with a precise diff, not a vague "doesn't look right".

### 5.3 Determinism Requirements

For the deterministic-zip tests, the fixture content must produce identical bytes on every run. This requires:

- Source files have fixed contents (no timestamps embedded)
- Source files are written with consistent line endings (LF; never CRLF)
- `syncpub`'s zip output uses fixed compression level, fixed entry order, fixed file timestamps inside the zip

The last is `syncpub`'s job — it must zero out per-entry timestamps and sort entries alphabetically. Phase 1 system design specified this. The test verifies it by running publish twice on the same source and asserting byte-equality of the resulting zips.

---

## 6. Test Scenarios

Each scenario is one or more xUnit `[Fact]` methods. The list below describes the scenarios; the per-scenario assertions follow in §7.

### 6.1 Schema Validity

| Scenario | Assertion summary |
|---|---|
| Publish `ThreeJsonFiles` as zip Config | Manifest exists, schema valid, all fields populated correctly |
| Publish `SingleRawFile_64MB` as raw ChunkedHugeFile | Manifest exists, has `file` + `chunks`, no `archive` or `files` |
| Publish `MixedContent` with `activation.mode=cooperative-hot-swap` | Manifest's `activation.mode` reflects request |
| Publish with non-existent `--source` path | Exit code 2 (source unreadable), no NAS changes |
| Publish with `--container=zip` and `--chunk-size=...` | Exit code 1 (argument validation: chunk-size only valid for container=none) |
| Publish with invalid `--bundle-id` (special characters) | Exit code 1 (argument validation) |
| Publish with empty source directory | Exit code 1 (input validation) |

### 6.2 NAS Layout Correctness

| Scenario | Assertion summary |
|---|---|
| Single publish creates correct directory tree | `bundles/{id}/versions/{v}/` exists with `manifest.json`, `bundle.zip` (or raw file), `published.json` |
| Single publish creates `latest.json` | `bundles/{id}/latest.json` exists, points to the published version |
| Single publish leaves `_draft/` empty after success | `bundles/{id}/_draft/` has no subdirectories |
| Two publishes of different versions | Both versions present in `versions/`, `latest.json` points to most recent |
| Three publishes of different bundles | Each bundle has its own directory; no cross-contamination |

### 6.3 Manifest Content Correctness

| Scenario | Assertion summary |
|---|---|
| Zip variant `groupHash` equals `archive.sha256` | Direct equality check between two fields in same manifest |
| Zip variant `archive.sha256` matches actual zip file SHA-256 on NAS | Compute SHA-256 of `bundle.zip` and compare |
| Zip variant `files[*].sha256` match actual source file SHA-256s | Compute each source file's hash and compare |
| Zip variant `archive.size` matches `bundle.zip` size on NAS | `FileInfo(bundle.zip).Length == manifest.archive.size` |
| Zip variant `totalBytes` equals sum of `files[*].size` | Sum check |
| Raw variant `chunks` are contiguous | For each i, `chunks[i].offset == chunks[i-1].offset + chunks[i-1].size`; first offset is 0 |
| Raw variant `chunks` cover the file | Sum of chunk sizes equals `file.size` |
| Raw variant chunk hashes match actual byte ranges | For each chunk, read the byte range, compute SHA-256, compare |
| Raw variant `groupHash` equals Merkle root over chunk hashes | Compute Merkle root independently and compare |
| Raw variant `totalBytes == file.size` | Single equality |
| `published.json` has correct `bundleId`, `version`, valid `publishedAt`, valid UUID | Field-level checks |

### 6.4 Atomicity

These use the `--fail-after=<point>` injection (§4.4).

| Scenario | Setup | Assertion |
|---|---|---|
| Failure after `DraftZipWritten` | `--fail-after=DraftZipWritten` | Exit code non-zero; `versions/{v}/` does NOT exist; `_draft/` may have remnants (acceptable — cleaned on next publish or by Phase 11 GC) |
| Failure after `DraftManifestWritten` | `--fail-after=DraftManifestWritten` | Same — version not visible |
| Failure after `DraftPublishedWritten` | `--fail-after=DraftPublishedWritten` | Same — version not visible |
| Failure between version-dir move and latest.json update | `--fail-after=BeforeLatestPointer` | `versions/{v}/` EXISTS, but `latest.json` either doesn't exist or still points to the previous version |
| SIGKILL (force-terminate the syncpub process) | external kill mid-publish, random timing | Either version is fully published or absent — never a half-baked directory outside `_draft/` |
| Re-publish after partial failure | First publish with `--fail-after`, second publish identical args (no flag) | Second publish succeeds; final NAS state same as if first had succeeded; no leaked draft directories |

### 6.5 Idempotency

| Scenario | Assertion |
|---|---|
| Publish `IdempotencySource_A` twice with same args | Second publish: exit code 0 (idempotent — content identical, treated as success); first version's manifest unchanged |
| Publish with different content but same `(bundleId, version)` | Exit code 4 (version already exists with different content); first version unchanged |
| Publish, delete version dir, re-publish same args | Re-publish succeeds; resulting `bundle.zip` has identical `groupHash` to first one |
| Publish twice with same content but different `--version` | Two distinct version directories; both manifests valid; different `groupHash` only if content differs (they don't, so groupHashes ARE equal across the two versions for zip variant) |

The last test verifies the deterministic-packing property: same content → same zip → same `groupHash`, regardless of version label.

### 6.6 latest.json Pointer Behavior

| Scenario | Assertion |
|---|---|
| Single publish | `latest.json` exists with `version: <published>` |
| Two publishes, second overrides | After second publish, `latest.json` points to second version |
| Two publishes, second fails (`--fail-after=BeforeLatestPointer`) | `latest.json` still points to first version |
| First publish is the only one | `latest.json.publishedAt` is within 5s of test wall-clock now |
| Manual deletion of `latest.json` then publish | Publish succeeds; `latest.json` re-created |

### 6.7 Concurrency

| Scenario | Setup | Assertion |
|---|---|---|
| Two parallel publishes for different bundles | Both invoked via `Task.WhenAll` | Both exit 0; both versions correctly written |
| Two parallel publishes for same bundle, different versions | Both via `Task.WhenAll` | Both exit 0; both versions present; `latest.json` reflects whichever finished last |
| Two parallel publishes for same bundle, same version, same content | Both via `Task.WhenAll` | Both exit 0 (one writes, the other detects identical content and treats as idempotent) |
| Two parallel publishes for same bundle, same version, different content | Both via `Task.WhenAll` | Exactly one exits 0; the other exits 4 (version already exists with different content) |

The last is the most subtle. The losing publisher might find the `_draft/{v}-{uuid1}/` it just started conflicts with the winning publisher's earlier draft. The Phase 1 design specified that each publish attempt uses a unique UUID in its draft directory name (`{version}-{publishUuid}`), so the two attempts coexist in `_draft/`. The check is "after my draft is built, does `versions/{v}/` already exist with different content?" If yes → exit 4, clean up own draft; if no → atomic-move, succeed.

### 6.8 Error Messages

| Scenario | Assertion |
|---|---|
| Each non-zero exit produces a structured stderr line | Stderr line matches regex `ERROR \[code=N\]: <message>` |
| Exit code 1 (validation) | Stderr names the field that failed validation |
| Exit code 2 (source unreadable) | Stderr names the path that couldn't be read |
| Exit code 3 (NAS unreachable) | Stderr names the NAS path that couldn't be written |
| Exit code 4 (already-published with different content) | Stderr names the bundle and version that exist, and the content-hash mismatch |
| Exit code 10 (notify-failed) | Stderr clarifies the publish succeeded but master notification did not |
| Each run writes a log file containing the same detail as stderr | Log file contains the error message; also contains the full publish-plan that was attempted |

---

## 7. Assertion Patterns

### 7.1 Smoke Test Skeleton

The simplest scenario — a single zip publish — looks like:

```csharp
[Fact]
[Trait("Phase", "1")]
public async Task Publish_ZipBundle_CreatesExpectedNasLayout()
{
    await using var ws = await Phase1Workspace.CreateAsync(_output);

    var sourceDir = await BundleFixtures.ThreeJsonFiles(ws.Bundles, "Cfg-A");

    var result = await ws.Publish.RunAsync(new PublishRequest(
        SourceDir:      sourceDir,
        BundleId:       "Cfg-A",
        Version:        "v1",
        DataCategory:   "Config",
        Container:      "zip",
        ActivationMode: "atomic-directory-swap",
        TargetPath:     "Config"));

    Assert.Equal(0, result.ExitCode);

    var versionDir = ws.Fs.NasBundleVersionDir("Cfg-A", "v1");
    FsAssertions.DirectoryExists(versionDir);
    FsAssertions.FileExists(Path.Combine(versionDir, "manifest.json"));
    FsAssertions.FileExists(Path.Combine(versionDir, "bundle.zip"));
    FsAssertions.FileExists(Path.Combine(versionDir, "published.json"));
    FsAssertions.DirectoryIsEmpty(ws.Fs.NasDraftDir("Cfg-A"));

    var manifest = BundleManifestReader.Read(ws.Fs.NasManifestPath("Cfg-A", "v1"));
    Assert.Equal(1,       manifest.SchemaVersion);
    Assert.Equal("Cfg-A", manifest.BundleId);
    Assert.Equal("v1",    manifest.Version);
    Assert.Equal("zip",   manifest.Container);
    Assert.Equal(manifest.Archive!.Sha256, manifest.GroupHash);

    FsAssertions.FileSha256Is(
        Path.Combine(versionDir, "bundle.zip"),
        manifest.Archive.Sha256);

    var latest = JsonSerializer.Deserialize<LatestPointer>(
        File.ReadAllText(ws.Fs.NasLatestPointerPath("Cfg-A")))!;
    Assert.Equal("v1", latest.Version);
}
```

### 7.2 Atomicity Test Pattern

```csharp
[Fact]
[Trait("Phase", "1")]
public async Task Publish_FailureAfterDraftZip_LeavesVersionInvisible()
{
    await using var ws = await Phase1Workspace.CreateAsync(_output);
    var sourceDir = await BundleFixtures.SingleSmallFile(ws.Bundles, "Bundle-X");

    var result = await ws.Publish.RunAsync(new PublishRequest(
        SourceDir:      sourceDir,
        BundleId:       "Bundle-X",
        Version:        "v1",
        DataCategory:   "Config",
        Container:      "zip",
        ActivationMode: "atomic-directory-swap",
        TargetPath:     "Cfg",
        FailAfter:      new PublishFailureInjection(PublishFailurePoint.DraftZipWritten)));

    Assert.NotEqual(0, result.ExitCode);

    // Version not visible: no versions/v1/ directory
    FsAssertions.DirectoryDoesNotExist(ws.Fs.NasBundleVersionDir("Bundle-X", "v1"));

    // No latest.json yet
    FsAssertions.FileDoesNotExist(ws.Fs.NasLatestPointerPath("Bundle-X"));

    // Draft directory may contain remnants — that's OK; cleanup is not Phase 1's job
    // We don't assert on _draft/ content here.
}

[Fact]
[Trait("Phase", "1")]
public async Task Publish_FailureBeforeLatestPointer_LeavesVersionPresentButPointerUntouched()
{
    await using var ws = await Phase1Workspace.CreateAsync(_output);

    // First, publish v1 successfully
    var srcV1 = await BundleFixtures.SingleSmallFile(ws.Bundles, "Bundle-Y");
    await ws.Publish.RunAsync(new PublishRequest(
        SourceDir: srcV1, BundleId: "Bundle-Y", Version: "v1",
        DataCategory: "Config", Container: "zip",
        ActivationMode: "atomic-directory-swap", TargetPath: "Cfg"));

    // Then try to publish v2, failing right before latest.json update
    var srcV2 = await BundleFixtures.SingleSmallFile(ws.Bundles, "Bundle-Y-v2");
    var result = await ws.Publish.RunAsync(new PublishRequest(
        SourceDir: srcV2, BundleId: "Bundle-Y", Version: "v2",
        DataCategory: "Config", Container: "zip",
        ActivationMode: "atomic-directory-swap", TargetPath: "Cfg",
        FailAfter: new PublishFailureInjection(PublishFailurePoint.BeforeLatestPointer)));

    Assert.NotEqual(0, result.ExitCode);

    // v2 version directory IS present (move happened before failure)
    FsAssertions.DirectoryExists(ws.Fs.NasBundleVersionDir("Bundle-Y", "v2"));

    // But latest.json still points to v1
    var latest = JsonSerializer.Deserialize<LatestPointer>(
        File.ReadAllText(ws.Fs.NasLatestPointerPath("Bundle-Y")))!;
    Assert.Equal("v1", latest.Version);
}
```

### 7.3 SIGKILL Atomicity Test

Less deterministic. Run multiple iterations to cover both "killed before move" and "killed after move" cases:

```csharp
[Theory]
[InlineData(10)]   // killed early in publish
[InlineData(50)]   // mid-publish
[InlineData(150)]  // late (move may have happened)
[InlineData(300)]  // very late (likely succeeded already)
[Trait("Phase", "1")]
public async Task Publish_SigkillMidProcess_LeavesNasConsistent(int killAfterMillis)
{
    await using var ws = await Phase1Workspace.CreateAsync(_output);
    var sourceDir = await BundleFixtures.MixedContent(ws.Bundles, "Bundle-Z");

    var killTask = Task.Run(async () =>
    {
        await Task.Delay(killAfterMillis);
        StrayProcessKiller.KillByName("syncpub");
    });

    var result = await ws.Publish.RunAsync(new PublishRequest(
        SourceDir: sourceDir, BundleId: "Bundle-Z", Version: "v1",
        DataCategory: "Config", Container: "zip",
        ActivationMode: "atomic-directory-swap", TargetPath: "Cfg"));
    await killTask;

    // Either success or failure - we don't care which - but NAS state must be coherent.
    // The check: if versions/v1/ exists, it has all required files; otherwise it's absent.
    var versionDir = ws.Fs.NasBundleVersionDir("Bundle-Z", "v1");
    if (Directory.Exists(versionDir))
    {
        FsAssertions.FileExists(Path.Combine(versionDir, "manifest.json"));
        FsAssertions.FileExists(Path.Combine(versionDir, "bundle.zip"));
        FsAssertions.FileExists(Path.Combine(versionDir, "published.json"));
    }
    // No "partial" version directory should ever exist (i.e. a versions/v1 with some but not all files)
}
```

### 7.4 Determinism Test

```csharp
[Fact]
[Trait("Phase", "1")]
public async Task Publish_TwiceWithIdenticalSource_ProducesIdenticalGroupHash()
{
    await using var ws1 = await Phase1Workspace.CreateAsync(_output);
    await using var ws2 = await Phase1Workspace.CreateAsync(_output);

    var src1 = await BundleFixtures.IdempotencySourceA(ws1.Bundles, "Det-Bundle");
    var src2 = await BundleFixtures.IdempotencySourceA(ws2.Bundles, "Det-Bundle");

    await ws1.Publish.RunAsync(new PublishRequest(
        SourceDir: src1, BundleId: "Det-Bundle", Version: "v1",
        DataCategory: "Config", Container: "zip",
        ActivationMode: "atomic-directory-swap", TargetPath: "X"));
    await ws2.Publish.RunAsync(new PublishRequest(
        SourceDir: src2, BundleId: "Det-Bundle", Version: "v1",
        DataCategory: "Config", Container: "zip",
        ActivationMode: "atomic-directory-swap", TargetPath: "X"));

    var m1 = BundleManifestReader.Read(ws1.Fs.NasManifestPath("Det-Bundle", "v1"));
    var m2 = BundleManifestReader.Read(ws2.Fs.NasManifestPath("Det-Bundle", "v1"));
    Assert.Equal(m1.GroupHash,           m2.GroupHash);
    Assert.Equal(m1.Archive!.Sha256,     m2.Archive!.Sha256);   // == groupHash for zip variant
}
```

Two separate workspaces ensure the test isn't accidentally relying on shared state. `groupHash` equality (which equals `archive.sha256` equality for the zip variant, which is computed over every byte of the zip) is exactly equivalent to byte-equality of the zip files themselves — but expressed in the test as the hash comparison, which is what `syncpub` and the rest of the system actually act on.

---

## 8. Logging and Diagnostics

### 8.1 `syncpub` Log Output

`syncpub` follows the same logging policy as the master and agent (architecture §16):

- Structured JSON to its own log file, one event per line
- First stdout line: `LOG_FILE={absolute-path}`
- Log level `Information` for the main publish steps; `Debug` for per-file hashing and zip-entry details

Log file location for a syncpub run is under the test's run-root: `{RunRoot}/logs/syncpub-{bundleId}-{version}-{timestamp}.log`. Each invocation gets its own log file (syncpub is short-lived; rotation isn't relevant).

### 8.2 Test Failure Capture

When a Phase 1 test fails, the framework's failure-capture hook copies:

```
{TestRoot}/_artifacts/{testFullName}-{timestamp}/
  test-output.txt                  ← captured ITestOutputHelper writes
  syncpub-logs/
    {logfile-1}.log
    {logfile-2}.log
    ...
  nas-snapshot/                    ← recursive copy of the test's NAS dir at failure time
    bundles/...
```

The test's `Phase1Workspace.DisposeAsync` checks the xUnit test outcome (via `TestContext.Current`) and triggers preservation before deleting the run-root.

For an AI agent inspecting a failure, three places to look:

1. **Test runner stdout** — assertion message, paths to relevant files, brief context
2. **`syncpub-logs/`** — what `syncpub` actually did, step-by-step, with hashes and timing
3. **`nas-snapshot/`** — the NAS state at the moment of failure, exactly as the test saw it

No process running, no live API to query — Phase 1 is fully forensic. The diagnostic-bundle endpoint and live state introspection arrive in Phase 2.

### 8.3 Test-Runner Stdout Conventions

Per architecture §16.6, the framework writes a setup banner and (on failure) a failure banner:

```
[setup] runId = a1b2c3d4
[setup] nas  = C:\Users\dev\AppData\Local\Temp\SyncSystem.Tests\a1b2c3d4\nas
[setup] logs = C:\Users\dev\AppData\Local\Temp\SyncSystem.Tests\a1b2c3d4\logs

[publish] Cfg-A v1 → exit=0 duration=0.34s
[publish]   log: ...\logs\syncpub-Cfg-A-v1-202605181203.log

[failure] test=Publish_ZipBundle_CreatesExpectedNasLayout
[failure] artifacts: C:\Users\dev\AppData\Local\Temp\SyncSystem.Tests\_artifacts\Publish_ZipBundle_...
[failure]   syncpub-logs/, nas-snapshot/, test-output.txt
```

An AI agent reading this output knows exactly where to drill in.

---

## 9. CI/CD Integration for Phase 1

### 9.1 The Canonical Test Runner Script

Both the developer's manual runs and the GitHub Actions pipeline invoke the same PowerShell script, which lives at `scripts/run-tests.ps1` in the repo. Having one canonical entry point means local and CI runs are observably identical — a passing local run is a strong predictor of a passing CI run.

```powershell
# scripts/run-tests.ps1
#
# Runs the Sync System integration tests.
# Returns the dotnet-test exit code (0 = pass, non-zero = fail).
#
# Examples:
#   .\scripts\run-tests.ps1                       # all phases
#   .\scripts\run-tests.ps1 -Phase 1              # only Phase 1
#   .\scripts\run-tests.ps1 -Phase 1-5            # Phases 1 through 5
#   .\scripts\run-tests.ps1 -Phase 1 -NoBuild     # skip the build step
#   .\scripts\run-tests.ps1 -Phase 1 -KeepArtifacts  # don't wipe _artifacts/ first

[CmdletBinding()]
param(
    [Parameter()][string] $Phase = "",            # "" = all, "N" = single phase, "M-N" = range
    [Parameter()][switch] $NoBuild,
    [Parameter()][switch] $KeepArtifacts,
    [Parameter()][string] $Configuration = "Release"
)

$ErrorActionPreference = "Stop"

function Write-Banner($msg) { Write-Host "[run-tests] $msg" -ForegroundColor Cyan }

# ---------- 1. Stray-process cleanup ----------
Write-Banner "Killing stray dotnet/syncpub/SyncMaster/SyncAgent/FakeApp processes..."
$names = @("dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp")
foreach ($name in $names) {
    Get-Process -Name $name -ErrorAction SilentlyContinue |
        Where-Object { $_.Id -ne $PID } |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

# ---------- 2. Clean old artifacts ----------
if (-not $KeepArtifacts) {
    $artifactsRoot = Join-Path $env:TEMP "SyncSystem.Tests\_artifacts"
    if (Test-Path $artifactsRoot) {
        Write-Banner "Cleaning old artifacts at $artifactsRoot"
        Remove-Item -Recurse -Force $artifactsRoot -ErrorAction SilentlyContinue
    }
}

# ---------- 3. Build production binaries ----------
if (-not $NoBuild) {
    Write-Banner "Building solution ($Configuration)..."
    dotnet build SyncSystem.sln -c $Configuration
    if ($LASTEXITCODE -ne 0) {
        Write-Banner "Build failed (exit $LASTEXITCODE)"
        exit $LASTEXITCODE
    }
}

# ---------- 4. Build the test filter ----------
function Build-PhaseFilter([string] $spec) {
    if ([string]::IsNullOrWhiteSpace($spec)) { return "" }
    if ($spec -match "^(\d+)-(\d+)$") {
        $lo = [int]$Matches[1]; $hi = [int]$Matches[2]
        if ($lo -gt $hi) { throw "Invalid phase range: $spec" }
        return (($lo..$hi | ForEach-Object { "Phase=$_" }) -join "|")
    }
    if ($spec -match "^\d+$") { return "Phase=$spec" }
    throw "Invalid -Phase value: '$spec'. Expected '', 'N', or 'M-N'."
}

$filter = Build-PhaseFilter $Phase

# ---------- 5. Run tests ----------
$testProj = "SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj"
$dotnetArgs = @(
    "test", $testProj,
    "-c", $Configuration,
    "--no-build",
    "--logger", "console;verbosity=normal",
    "--logger", "trx;LogFileName=test-results.trx"
)
if (-not [string]::IsNullOrWhiteSpace($filter)) {
    $dotnetArgs += @("--filter", $filter)
    Write-Banner "Running tests with filter: $filter"
} else {
    Write-Banner "Running all tests (no phase filter)"
}

dotnet @dotnetArgs
$exitCode = $LASTEXITCODE

# ---------- 6. Final cleanup ----------
foreach ($name in $names) {
    Get-Process -Name $name -ErrorAction SilentlyContinue |
        Where-Object { $_.Id -ne $PID } |
        Stop-Process -Force -ErrorAction SilentlyContinue
}

Write-Banner "Done. Exit code: $exitCode"
if ($exitCode -ne 0) {
    $artifactsRoot = Join-Path $env:TEMP "SyncSystem.Tests\_artifacts"
    if (Test-Path $artifactsRoot) {
        Write-Banner "Failure artifacts at: $artifactsRoot"
    }
}
exit $exitCode
```

The script is the contract. Anything CI does, a developer can do locally; anything local can be reproduced in CI. There's no CI-only behavior except for the artifact-upload step (which exists outside the script, in the GHA YAML).

### 9.2 Local Developer Usage

```pwsh
# Smoke test, all phases:
.\scripts\run-tests.ps1

# Phase 1 only:
.\scripts\run-tests.ps1 -Phase 1

# Phases 1 through 5 (after Phase 5 lands):
.\scripts\run-tests.ps1 -Phase 1-5

# Fast iteration: don't rebuild between runs
.\scripts\run-tests.ps1 -Phase 1 -NoBuild
```

The script's exit code is the build's exit code, so it composes naturally with shell pipelines and CI gates.

### 9.3 GitHub Actions Workflow

The workflow just invokes the script. All test-running logic lives in the script; the workflow only adds artifact upload and a runner-level pre-job kill (belt-and-suspenders for CI runners reused across jobs).

```yaml
# .github/workflows/phase1-tests.yml
name: Phase 1 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase1:
    runs-on: windows-latest
    timeout-minutes: 10

    steps:
      - uses: actions/checkout@v4

      - name: Set up .NET 8
        uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '8.0.x'

      - name: Pre-job stray-process kill
        shell: pwsh
        run: |
          $names = @("dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp")
          foreach ($name in $names) {
            Get-Process -Name $name -ErrorAction SilentlyContinue |
              Where-Object { $_.Id -ne $PID } |
              Stop-Process -Force -ErrorAction SilentlyContinue
          }

      - name: Run Phase 1 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase1-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase1-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.4 What This Pipeline Guarantees

- **Identical local/CI logic**: the script is the single source of truth; CI has no special logic the developer can't reproduce
- **Determinism**: pre-job dotnet cleanup at both the script and runner level ensures no zombie processes
- **Reproducibility**: every script run starts with a fresh `_artifacts/` (unless `-KeepArtifacts`)
- **Forensics on failure**: artifacts upload makes failed test diagnosis tractable from CI logs alone
- **Timing**: 10-minute CI timeout is generous (Phase 1 suite typically finishes in under 60 s)
- **Phase scaling**: `Phase=N` for current phase work; `Phase=1-N` for full regression. Future phases extend by appending to the range, not rewriting the script.

### 9.5 What Subsequent Phases Add

Each later phase's test design document specifies:

- The phase number for the new tests (used as `[Trait("Phase", "N")]` on each test)
- A copy-paste GHA workflow `phaseN-tests.yml` that invokes `.\scripts\run-tests.ps1 -Phase N`
- A regression workflow that invokes `.\scripts\run-tests.ps1 -Phase 1-N` (run nightly or on release-candidate branches)
- Any additional runner requirements (Phase 5+ may need higher-RAM runners for larger topologies)

The script itself does not change phase-to-phase. New phases simply add new tests with new `Phase` traits.

---

## 10. Implementation Sequence

The order in which to build Phase 1's tests so each step delivers something runnable:

1. **`SyncSystem.Tests.Integration` project skeleton** — `csproj`, `Framework/` folder, namespace conventions, dependency on production projects via project reference. Smoke test: a single `[Fact]` that asserts `1+1==2` proves `dotnet test` works.

2. **`StrayProcessKiller`** — implementation per architecture §15.0. Test: spawn a `dotnet build` subprocess manually, then invoke `KillAllDotnet`, verify the subprocess died.

3. **`GlobalSetup` assembly fixture** — wires `KillAllDotnet` into xUnit assembly load/unload. Test: same as above but driven by xUnit lifecycle.

4. **`TestFsLayout`** — directory generation, path helpers. Unit tests on path computation.

5. **`BundleFactory`** — produce source directories from in-test content descriptions. Tests on the produced directory structures.

6. **`PublishCli` wrapper** — spawns `syncpub.exe`, captures output, parses `LOG_FILE=` line. Initial smoke test against a real `syncpub` invocation that just does `--help` (zero NAS state required).

7. **`BundleManifestReader`** — JSON deserialization. Unit tests on hand-crafted manifest JSON.

8. **`FsAssertions`** — implementation and unit tests.

9. **`Phase1Workspace` facade** — wraps all of the above with lifecycle. Test: creating and disposing one verifies directory creation, then cleanup.

10. **Failure-capture hook** integration with xUnit. Tests: a deliberately-failing fact verifies artifacts get preserved.

11. **First end-to-end test**: `Publish_ZipBundle_CreatesExpectedNasLayout` (§7.1). This proves the whole stack works.

12. **Manifest content tests** (§6.3) — the core correctness assertions.

13. **Raw-variant tests** — `SingleRawFile_64MB`, `SingleRawFile_192MB`, chunk plan verification, Merkle root computation.

14. **Atomicity tests** with `--fail-after` injection (§6.4). Requires `syncpub` to support the injection flags first — this is a Phase 1 system-side prerequisite.

15. **SIGKILL atomicity test** (§7.3). Theory with multiple kill timings.

16. **Idempotency tests** (§6.5). Determinism asserted byte-for-byte.

17. **`latest.json` tests** (§6.6).

18. **Concurrency tests** (§6.7). Most subtle of Phase 1; warrants careful review of `syncpub`'s draft-UUID handling.

19. **Error-message tests** (§6.8). Verify each non-zero exit code produces a clear, structured error.

20. **CI pipeline** wired up; first push to a feature branch runs the suite.

After step 20, Phase 1 testing is complete. The framework foundation (steps 1–10) is reused unchanged by all later phases.

---

## 11. Locked Decisions

All Phase 1 implementation decisions are locked:

**`syncpub` invocation**: `dotnet path/to/syncpub.dll <args>`. Same as master/agent — no self-contained executables.

**`--fail-after=` injection flag**: command-line argument on `syncpub`, gated by `Testing.Enabled` compile-time symbol. Physically absent from production binaries. Five injection points: `DraftZipWritten`, `DraftManifestWritten`, `DraftPublishedWritten`, `BeforeLatestPointer`, `AfterLatestPointer`.

**Determinism assertion**: `groupHash` equality between independent runs of the same source content. This is exactly equivalent to byte-equality of the zip (since `groupHash == archive.sha256` for the zip variant, computed over every byte) — the hash form is what the rest of the system acts on, so asserting at that layer is canonical. If `syncpub`'s zip output has nondeterminism, the hashes diverge and the test fails.

**Concurrency-test non-determinism**: accepted. The "two parallel publishes for same bundle/version" test may exit code 3 on both runs occasionally if the OS schedules them serially. No artificial race injection.

**NAS-snapshot copy on failure**: Phase 1 copies the full NAS directory (KB-to-MB scale). Phase 7 will revisit when sparse files arrive — at that point the snapshot strategy switches to "record sizes and paths only, never copy sparse-file content".

**Fixture sizes**: real content in Phase 1, including the 192 MB `SingleRawFile_192MB`. ~1 second extra to write on SSD; proves raw-variant tests on real bytes without sparse-file complexity. Sparse files arrive in Phase 7.

**Primary CI/CD system**: GitHub Actions. The canonical entry point is `scripts/run-tests.ps1`, invocable identically from a developer's PowerShell prompt and from the GHA workflow. Local and CI runs use the same logic; only artifact upload is CI-specific.
