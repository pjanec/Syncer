# BATCH-02: Phase 1 Completion — syncpub CLI, Manifest Validator Tests, and Corrective Tasks

**Batch Number:** BATCH-02  
**Tasks:** Corrective Tasks (D-001, D-002, D-003), SYN-P1-005, SYN-P1-006  
**Phase:** Phase 1 — Schema, NAS Layout, and Publish Gate  
**Estimated Effort:** 14–18 hours  
**Priority:** HIGH  
**Dependencies:** BATCH-01 (completed)

---

## 📋 Onboarding & Workflow

### Developer Instructions

This batch completes Phase 1 by implementing the full `syncpub` CLI tool and comprehensive validator tests, plus three corrective items from the BATCH-01 review. The production `ManifestValidator` was implemented as a bonus in BATCH-01 — only the tests are missing.

### Required Reading (IN ORDER)

1. **Developer Workflow Guide:** `.guides/DEV-GUIDE.md`
2. **Code Standards:** `.guides/CODE-STANDARDS.md`
3. **BATCH-01 Review:** `.dev/syncer/reviews/BATCH-01-REVIEW.md` — see corrective items
4. **Phase 1 Design:** `doc/phase1_design.md` — especially §5 (CLI commands), §5.3 (pipeline), §5.4 (defaults), §5.5 (compression), §5.6 (exit codes), §5.7 (logging), §6.3 (`ManifestValidator`)
5. **Phase 1 Test Design:** `doc/phase1_test_design.md` — §2.1 (CLI invocation), §6.1 (schema validity), §6.8 (error messages)
6. **Task Definitions:** `doc/TASK-DETAIL.md` — SYN-P1-005, SYN-P1-006

### Source Code Location

- **CLI Production Code:** `src/SyncSystem.Publish.Cli/` and `src/SyncSystem.Publish/`
- **Manifest Library:** `src/SyncSystem.Manifest/`
- **Manifest Tests:** `test/SyncSystem.Manifest.Tests/`
- **Publish Tests:** `test/SyncSystem.Publish.Tests/`
- **CLI Tests:** `test/SyncSystem.Publish.Cli.Tests/`
- **Built CLI binary (after build):** `src/SyncSystem.Publish.Cli/bin/Debug/net8.0/SyncSystem.Publish.Cli.exe`

### Report Submission

**When done, submit your report to:**  
`.dev/syncer/reports/BATCH-02-REPORT.md`

---

## 🔄 MANDATORY WORKFLOW: Test-Driven Task Progression

**CRITICAL: You MUST complete tasks in sequence with passing tests:**

1. **Corrective Tasks (D-001, D-002, D-003):** Fix → Run all existing tests → **ALL pass** ✅
2. **Task SYN-P1-006 (Validator tests):** Write tests → **ALL pass** ✅
3. **Task SYN-P1-005 (CLI):** Implement command by command → Write CLI tests → **ALL tests pass** ✅

**DO NOT** move to the next task until ALL tests pass. Fix every failure before proceeding. Do NOT stop to ask permission for obvious steps. Submit the report only when everything is green.

---

## Context

After BATCH-01 the underlying data model and NAS layout abstraction are complete. This batch builds the CLI tool that end users actually run (`syncpub`), wires it to the publish pipeline, and adds tests for all validation rules. The CLI is the primary deliverable — it is what the test framework (BATCH-03) invokes as a subprocess.

**Related Tasks:**
- [SYN-P1-005](../../../doc/TASK-DETAIL.md#syn-p1-005-syncpub-cli-tool) — full CLI with all commands and pipeline
- [SYN-P1-006](../../../doc/TASK-DETAIL.md#syn-p1-006-manifest-validator) — validator tests (code already exists)

---

## 🎯 Batch Objectives

1. Fix three corrective items from BATCH-01 review
2. Complete `ManifestValidator` test coverage (code was done as a bonus)
3. Implement the full `syncpub` CLI with all seven commands, the complete publish pipeline, all exit codes, and structured logging
4. Wire `--fail-after` test-only injection points (compile-gated by `Testing.Enabled`)

---

## ✅ Tasks

---

### Corrective Task 0-A: Add UNC path test to NasPathsTests (D-001)

**File:** `test/SyncSystem.Publish.Tests/NasPathsTests.cs`  
**Fix:** Add one test: `NasPaths.VersionDir(@"\\server\share", "Foo", "v1")` must return `\\server\share\bundles\Foo\versions\v1` (or the `Path.Combine`-normalized equivalent).

```csharp
[Fact]
[Trait("Phase", "1")]
public void VersionDir_WorksWithUncRoot()
{
    var result = NasPaths.VersionDir(@"\\server\share", "Foo", "v1");
    Assert.Equal(Path.Combine(@"\\server\share", "bundles", "Foo", "versions", "v1"), result);
}
```

---

### Corrective Task 0-B: Delete `BundleFileInfo.cs` (D-002)

**File:** `src/SyncSystem.Manifest/BundleFileInfo.cs`  
**Fix:** Delete this file (it's an empty namespace-only stub). Verify the solution still builds cleanly after deletion.

---

### Corrective Task 0-C: Add volume guard to `DraftStager.CommitAsync` (D-003)

**File:** `src/SyncSystem.Publish/DraftStager.cs`  
**Fix:** At the start of `CommitAsync`, call `NasVolumeChecker.CheckSameVolume(sourceDir, targetDir)` and throw `InvalidOperationException` with a descriptive message if they differ. Add a unit test in `DraftStagerTests.cs` that verifies the guard is present (mock or skip if only one drive is available on the test machine — use `Path.GetPathRoot` to detect this).

---

### Task SYN-P1-006: Manifest Validator Unit Tests

**Task Definition:** See [TASK-DETAIL.md §SYN-P1-006](../../../doc/TASK-DETAIL.md#syn-p1-006-manifest-validator)  
**Design Reference:** `doc/phase1_design.md` §6.3, §2.6, §2.7, §2.8  
**Note:** `src/SyncSystem.Manifest/ManifestValidator.cs` is already implemented (done as bonus in BATCH-01). You only need to write tests.

**Create:** `test/SyncSystem.Manifest.Tests/ManifestValidatorTests.cs`

**Tests required — cover EVERY distinct validation rule:**

1. `Validate_ValidZipManifest_ReturnsNoErrors` — reference zip example from `doc/phase1_design.md §2.4` passes with 0 errors
2. `Validate_ValidRawManifest_ReturnsNoErrors` — reference raw example passes with 0 errors
3. `Validate_ManifestVersionNotOne_ReturnsError` — `manifestVersion: 2` fails
4. `Validate_InvalidBundleId_TooLong_ReturnsError` — `bundleId` of 129 chars fails
5. `Validate_InvalidBundleId_InvalidChar_ReturnsError` — `bundleId` with space fails
6. `Validate_InvalidBundleId_StartsWithDot_ReturnsError` — `bundleId = ".hidden"` fails
7. `Validate_InvalidVersion_Reserved_ReturnsError` — each reserved name from `doc/phase1_design.md §3.5` used as `version` fails (use `[Theory][InlineData(...)]`)
8. `Validate_InvalidVersion_Reserved_BundleId_ReturnsError` — each reserved name used as `bundleId` fails (same InlineData list)
9. `Validate_PublishedAtNotUtc_ReturnsError` — `publishedAt` with +01:00 offset fails
10. `Validate_InvalidGroupHashFormat_ReturnsError` — hash without `sha256:` prefix fails; hash with wrong length fails; hash with uppercase hex fails
11. `Validate_ZipManifest_MissingArchive_ReturnsError`
12. `Validate_ZipManifest_EmptyFiles_ReturnsError`
13. `Validate_ZipManifest_HasFileField_ReturnsError` — zip variant with `file` field set fails
14. `Validate_ZipManifest_FileCountMismatch_ReturnsError` — `fileCount=2` but `files.Count=1` fails with error naming both values
15. `Validate_ZipManifest_FileRelativePathContainsDotDot_ReturnsError`
16. `Validate_ZipManifest_FileRelativePathLeadingSlash_ReturnsError`
17. `Validate_ZipManifest_DuplicateRelativePaths_ReturnsError`
18. `Validate_ZipManifest_InvalidFileHash_ReturnsError`
19. `Validate_RawManifest_MissingFile_ReturnsError`
20. `Validate_RawManifest_EmptyChunks_ReturnsError`
21. `Validate_RawManifest_NonContiguousChunks_ReturnsError` — chunk 1 offset != chunk 0 offset + chunk 0 size
22. `Validate_RawManifest_FileCountNotOne_ReturnsError` — `fileCount != 1` for raw variant
23. `Validate_InPlaceActivationWithZipContainer_ReturnsExactlyOneError`
24. `Validate_InvalidChunkHash_ReturnsError`

**Minimum:** 20 passing tests in this file.

---

### Task SYN-P1-005: `syncpub` CLI Tool

**Task Definition:** See [TASK-DETAIL.md §SYN-P1-005](../../../doc/TASK-DETAIL.md#syn-p1-005-syncpub-cli-tool)  
**Design Reference:** `doc/phase1_design.md` §5 (ALL subsections §5.1–§5.7), §4 (publish flow), §6.4 (`ManifestBuilder`), §6.5 (deterministic zip), §6.6 (`GateWriter`)

**Add NuGet packages to `src/SyncSystem.Publish.Cli/`:**
- `System.CommandLine` (2.0.0-beta4 or latest stable pre-release)
- `Microsoft.Extensions.Logging`
- `Microsoft.Extensions.Logging.Console`

**Add NuGet package to `src/SyncSystem.Publish/`:**
- `System.IO.Compression` (already in framework, but needed via `using System.IO.Compression`)

#### 5.1 CLI Entry Point and Command Registration

**File:** `src/SyncSystem.Publish.Cli/Program.cs`

Wire all seven commands using `System.CommandLine`. The first line of stdout for every run must match `LOG_FILE=<absolute-path>` per `doc/phase1_design.md §5.7`. Exit code must come from command return value.

```csharp
// Program.cs sketch
var root = new RootCommand("syncpub - bundle publish tool");
root.AddCommand(new PublishCommand().Build());
root.AddCommand(new VerifyCommand().Build());
root.AddCommand(new ListCommand().Build());
root.AddCommand(new InfoCommand().Build());
root.AddCommand(new CleanDraftsCommand().Build());
root.AddCommand(new CleanOrphansCommand().Build());
root.AddCommand(new NotifyOnlyCommand().Build());
return await root.InvokeAsync(args);
```

#### 5.2 Publisher Service (Core Pipeline)

**File:** `src/SyncSystem.Publish/Publisher.cs`

This is the main orchestrator called by `PublishCommand`. Implements the pipeline from `doc/phase1_design.md §5.3`:

```csharp
public sealed class Publisher
{
    // Returns exit code: 0=success, 1=validation, 2=source unreadable, 
    //                   3=NAS unreachable, 4=version conflict, 5=verify fail,
    //                   6=rename fail, 10=notify fail
    public async Task<int> PublishAsync(PublishRequest request, CancellationToken ct)
    {
        // Phase: validate args + reserved names + category defaults
        // Phase: check NAS reachable/writable
        // Phase: detect existing version (idempotent or refuse with exit 4)
        // Phase: scan source + compute hashes (parallel)
        // Phase: create _draft dir
        // Phase: write archive (zip) or copy raw file
        // Phase: on-NAS verification (re-hash what was written)
        // Phase: write manifest.json
        // Phase: Directory.Move(_draft/... → versions/...)
        // Phase: gate write (published.json)
        // Phase: optional latest.json update
        // Phase: optional master notification
    }
}
```

**Key implementation requirements:**

1. **Category defaults** (`doc/phase1_design.md §5.4`): apply `container`, `activation`, and `chunk-size` defaults per category when not specified on CLI
2. **Compression `auto`** (`doc/phase1_design.md §5.5`): use `store` for extensions `.zip`, `.mp4`, `.mkv`, `.avi`, `.gz`, `.7z`, `.png`, `.jpg`, `.jpeg`, `.webm`; `deflate` for everything else; overridable via `syncpub.compression.json` sidecar or `--compression-rules` flag
3. **Deterministic zip** (`doc/phase1_design.md §6.5`): entries written in alphabetical order by `relativePath`; `ZipArchiveEntry.ExternalAttributes = 0`; last-modified set to fixed date `2000-01-01T00:00:00Z` (eliminates timestamp non-determinism)
4. **Parallel hashing** (`doc/phase1_design.md §5.1`): use `Parallel.ForEachAsync` with degree = `--parallel` argument (default `Environment.ProcessorCount`)
5. **On-NAS verification**: after writing, re-read the written file and compute its hash; compare to expected from manifest; exit 5 if mismatch
6. **Version conflict detection**: if `published.json` exists and `groupHash` from existing manifest != new manifest's `groupHash`, exit 4; if they match, exit 0 (idempotent)
7. **Logging**: write structured events to log file; see `doc/phase1_design.md §5.7` for event names and fields; log file path under `{TEMP}/SyncSystem.Logs/{runId}/current.log`; first stdout line must be `LOG_FILE=<absolute-path>`

#### 5.3 PublishRequest Record

**File:** `src/SyncSystem.Publish/PublishRequest.cs`

```csharp
public sealed record PublishRequest
{
    public required string BundleId { get; init; }
    public required string Version { get; init; }
    public required string SourceDir { get; init; }
    public required DataCategory Category { get; init; }
    public required string NasRoot { get; init; }
    public ContainerKind? Container { get; init; }
    public ActivationMode? ActivationMode { get; init; }
    public string? TargetPath { get; init; }
    public long ChunkSize { get; init; } = 64 * 1024 * 1024; // 64 MB default
    public string? CompressionMode { get; init; } // "store" | "deflate" | "auto"
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string>? CustomTags { get; init; }
    public string? MasterUrl { get; init; }
    public bool AutoRegister { get; init; }
    public int Parallel { get; init; } = Environment.ProcessorCount;
    public bool DryRun { get; init; }
    
    // Test-only failure injection (only compiled when Testing.Enabled symbol defined)
    public PublishFailurePoint? FailAfter { get; init; }
}

public enum PublishFailurePoint
{
    DraftZipWritten,
    DraftManifestWritten,
    DraftPublishedWritten,
    BeforeLatestPointer,
    AfterLatestPointer
}
```

#### 5.4 Failure Injection (Test-Only)

**File:** `src/SyncSystem.Publish/FailureInjection.cs`

Implement `FailureInjection.ThrowIfRequested(PublishFailurePoint current, PublishFailurePoint? requested)`:
```csharp
#if TESTING_ENABLED
public static void ThrowIfRequested(PublishFailurePoint current, PublishFailurePoint? requested)
{
    if (requested == current)
        throw new PublishAbortedException($"Deliberate failure at {current}");
}
#endif
```

The CLI's `--fail-after <point>` flag must only be accepted when `TESTING_ENABLED` compile symbol is defined. In release builds (no symbol), the flag is absent from the command surface.

In `SyncSystem.Publish.Cli.csproj`, add to the `Debug` configuration:
```xml
<DefineConstants>TESTING_ENABLED</DefineConstants>
```

The five injection points from `doc/phase1_test_design.md §4.4`:
- `DraftZipWritten` — after zip is written to draft dir, before manifest is written
- `DraftManifestWritten` — after manifest is written to draft dir, before Directory.Move
- `DraftPublishedWritten` — after published.json.tmp is written, before rename
- `BeforeLatestPointer` — after gate is open (published.json exists), before latest.json update
- `AfterLatestPointer` — after latest.json is written

#### 5.5 Verify Command

**File:** `src/SyncSystem.Publish.Cli/Commands/VerifyCommand.cs`

Level 1: `ManifestValidator.Validate` only.  
Level 2: + verify `published.json` fields, `manifestSha256` matches actual `manifest.json`.  
Level 3: + verify file existence (archive or raw file).  
Level 4 (default): + re-hash archive/raw file, compare to `archive.sha256` or chunk hashes.  
Level 5: + unzip and re-hash each file entry, compare to `files[*].hash`.

Exit 0 for all levels passing, non-zero otherwise.

#### 5.6 List, Info, CleanDrafts, CleanOrphans, NotifyOnly Commands

For these commands, provide working implementations (not stubs):
- **List:** enumerate `{nasRoot}/bundles/*/latest.json`, print `{bundleId} latest={latest}` per line
- **Info:** print all fields of `manifest.json` and `published.json` for a specific bundle/version
- **CleanDrafts:** list/delete `_draft/{*}/{*}` directories older than `--older-than` (default 24h)
- **CleanOrphans:** list/delete `versions/{v}/` directories that have no `published.json`
- **NotifyOnly:** POST to `{masterUrl}/api/bundles/{bundleId}/versions` with the manifest, exit 10 on HTTP failure

#### 5.7 Exit Code Enforcement

All exit codes per `doc/phase1_design.md §5.6` must be emitted in their exact triggering conditions:

| Code | Trigger |
|---|---|
| 0 | Success |
| 1 | Argument/validation error (invalid bundleId, wrong category, etc.) |
| 2 | Source dir not found or unreadable |
| 3 | NAS root not accessible or write-denied |
| 4 | Version already exists with different content |
| 5 | On-NAS re-verification failed after write |
| 6 | Directory.Move atomic rename failed |
| 10 | Publish succeeded but master notification failed |
| 99 | Unhandled exception (catch all, log, exit 99) |

#### 5.8 Structured Logging

Per `doc/phase1_design.md §5.7`:
- Log file path: `{TEMP}\SyncSystem.Logs\{runId}\current.log` where `runId = Guid.NewGuid().ToString("N")[..8]`
- **First line of stdout**: `LOG_FILE=<absolute-path-to-log-file>` (must be parseable)
- Events to log: `publish.start`, `scan.complete`, `pack.complete`, `verify.complete`, `gate.open`, `notify.attempt`, `publish.success`, `publish.failure`
- Log format: `{timestamp:o} {level:u5}  {event} {key}={value}...` (space-separated key=value pairs)

#### 5.9 CLI Tests

**File:** `test/SyncSystem.Publish.Cli.Tests/CliSmokeTests.cs`

These are smoke tests that launch `syncpub.exe` as a subprocess (not the in-process API). The binary to launch: `src/SyncSystem.Publish.Cli/bin/Debug/net8.0/SyncSystem.Publish.Cli.exe` (build in Debug so `TESTING_ENABLED` is defined).

Write tests for:
1. `syncpub publish` with valid source dir, valid NAS root → exit 0, `published.json` exists
2. `syncpub publish` with invalid `bundleId` (has `$`) → exit 1, stderr contains `ERROR [code=1]:`
3. `syncpub publish` with non-existent source dir → exit 2
4. `syncpub publish` with inaccessible NAS root → exit 3
5. `syncpub publish` same bundle/version twice with same content → exit 0 (idempotent)
6. `syncpub publish` same bundle/version with different content → exit 4
7. `syncpub verify <id> <ver> --nas-root <path> --level 4` on published bundle → exit 0
8. `syncpub list --nas-root <path>` → exit 0, output contains published bundle ID
9. `--fail-after DraftZipWritten` → non-zero exit, `versions/{v}/` does NOT exist
10. `--fail-after BeforeLatestPointer` → non-zero exit, but `versions/{v}/published.json` EXISTS
11. First stdout line of any run matches regex `^LOG_FILE=.+`

Use real temp directories for NAS root (per-test, cleaned up in `IDisposable`). Build the CLI in Debug before running tests by using `dotnet build -c Debug src/SyncSystem.Publish.Cli/SyncSystem.Publish.Cli.csproj` as a test setup step (or `[AssemblyFixture]`).

---

## 🧪 Testing Requirements

**Minimum tests:**
- `ManifestValidatorTests.cs`: ≥20 tests covering every distinct validation rule
- `CliSmokeTests.cs`: ≥11 subprocess tests covering all exit codes and key scenarios

**Quality standards:**
- ❌ NOT ACCEPTABLE: Tests that just check "exit code is non-zero" without verifying the correct exit code
- ❌ NOT ACCEPTABLE: Tests that just check "file exists" without verifying content
- ✅ REQUIRED: Every test verifies the **specific** exit code (e.g., `Assert.Equal(1, result.ExitCode)`)
- ✅ REQUIRED: Error message tests use regex match: `Assert.Matches(@"ERROR \[code=\d+\]:", stderr)`
- ✅ REQUIRED: Idempotency test verifies `groupHash` is the same across two publishes
- ✅ REQUIRED: `--fail-after` tests verify NAS state (directory exists or doesn't) not just exit code

---

## 📊 Report Requirements

Submit `.dev/syncer/reports/BATCH-02-REPORT.md` with:

```markdown
# BATCH-02 Report

**Status:** COMPLETED  
**Tasks:** D-001, D-002, D-003, SYN-P1-005, SYN-P1-006

## Test Results
[Paste output of: dotnet test SyncSystem.sln -c Debug --logger "console;verbosity=minimal"]

## Developer Insights

**Q1:** What issues did you encounter implementing the full publish pipeline? How did you resolve them?

**Q2:** What aspects of the CLI or pipeline design are fragile or could be improved?

**Q3:** What design decisions did you make beyond the instructions? Alternatives considered?

**Q4:** What edge cases in the CLI behaviour weren't clearly specified?

**Q5:** Suggested commit message for this batch?
```

---

## 🎯 Success Criteria

This batch is DONE when:
- [ ] All corrective items (D-001, D-002, D-003) applied and tests pass
- [ ] `ManifestValidatorTests.cs` has ≥20 tests, all passing, covering every validation rule
- [ ] `dotnet build SyncSystem.sln -c Debug` exits 0 with no errors
- [ ] `syncpub publish` end-to-end produces correct NAS layout (verified by subprocess test)
- [ ] All 7 commands are present and functional
- [ ] `--fail-after` injection works for all 5 points (in Debug build)
- [ ] All exit codes (0,1,2,3,4,5,6,10,99) are tested by CLI smoke tests
- [ ] First stdout line is always `LOG_FILE=...`
- [ ] `dotnet test SyncSystem.sln` exits 0 with all tests passing
- [ ] Report submitted

---

## ⚠️ Quality Standards

**❗ TEST QUALITY EXPECTATIONS**
- CLI tests must launch the actual `syncpub.exe` binary (subprocess), not call APIs in-process
- Validator tests must test each rule independently — one failing rule should not mask others
- Every `--fail-after` test must assert NAS filesystem state, not just exit code

**❗ CODE QUALITY EXPECTATIONS**
- `Publisher.cs` must not have catch-all silencing exceptions — let errors propagate with correct exit codes
- Exit code 99 is ONLY for truly unhandled exceptions (not for expected failures like exit 4)
- Log file must be written even when the publish fails (failure events should be logged)

---

## 📚 Reference Materials

- **Task Definitions:** `doc/TASK-DETAIL.md` — SYN-P1-005, SYN-P1-006
- **Phase 1 Design:** `doc/phase1_design.md` — §4, §5, §6.3
- **Phase 1 Test Design:** `doc/phase1_test_design.md` — §2.1, §4.4, §6.1, §6.8
- **BATCH-01 Review:** `.dev/syncer/reviews/BATCH-01-REVIEW.md`
- **Existing CLI stub:** `src/SyncSystem.Publish.Cli/Program.cs`
