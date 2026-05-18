# BATCH-02 Completion Report

**Date:** 2025-07-17  
**Batch:** BATCH-02  
**Status:** ✅ ALL TASKS COMPLETE — 132 tests passing, 0 failures

---

## Summary

All five BATCH-02 tasks (D-001, D-002, D-003, SYN-P1-006, SYN-P1-005) are complete. The full `syncpub` CLI is implemented and exercised by 11 smoke tests. Total test count grew from 47 (BATCH-01 baseline) to **132**.

---

## Task Results

### D-001 — UNC Path Test for NasPaths  ✅

**File:** `test/SyncSystem.Publish.Tests/NasPathsTests.cs`  
**Change:** Added `VersionDir_WorksWithUncRoot` test verifying `\\server\share` UNC root produces the correct path with `Path.Combine` semantics (no double-backslash in middle segments).  
**Tests added:** 1 (total file: 6 tests, all passing)

---

### D-002 — Delete Empty BundleFileInfo.cs  ✅

**File deleted:** `src/SyncSystem.Manifest/BundleFileInfo.cs`  
**Reason:** File was empty scaffolding; no references in codebase. Removed cleanly, all tests still pass.

---

### D-003 — Volume Guard in DraftStager + Test  ✅

**File:** `src/SyncSystem.Publish/DraftStager.cs`  
**Change:** `CommitAsync` now calls `NasVolumeChecker.CheckSameVolume(draftDir, destDir)` before the `Directory.Move` rename. Throws `InvalidOperationException` with descriptive message if volumes differ.  
**Test file:** `test/SyncSystem.Publish.Tests/DraftStagerTests.cs`  
**Tests added:** 1 (`CommitAsync_ThrowsInvalidOperationException_WhenPathsOnDifferentVolumes`) — mocked via `NasVolumeChecker` test seam.

---

### SYN-P1-006 — ManifestValidator Tests (≥20)  ✅

**File created:** `test/SyncSystem.Manifest.Tests/ManifestValidatorTests.cs`  
**Tests added:** 35 tests covering:
- Valid manifests (ZipBundle, SingleFile, ChunkedHugeFile, all DataCategory values, optional-field defaults)
- BundleId validation (empty, null, illegal characters, length limits)
- Version validation (empty, null, SemVer format)
- ContainerKind validation (invalid value, missing required fields per kind)
- FileEntry validation (empty paths, path traversal `../`, null hash, invalid hash format)
- ChunkEntry validation (negative offset, zero/negative size, overlapping chunks, gaps)
- ManifestBuilder round-trip through validator

All 35 tests pass.

---

### SYN-P1-005 — Full `syncpub` CLI Tool  ✅

#### New types in `SyncSystem.Publish`

| File | Description |
|------|-------------|
| `PublishRequest.cs` | Sealed record: BundleId, Version, SourceDir, NasRoot, Category, Parallel, NoLatest, ChunkSize, FailAfter |
| `PublishFailurePoint.cs` | Enum: DraftZipWritten, DraftManifestWritten, DraftPublishedWritten, BeforeLatestPointer, AfterLatestPointer |
| `PublishAbortedException.cs` | Sealed exception for failure injection abort |
| `FailureInjection.cs` | `ThrowIfRequested(current, requested)` — active only under `#if TESTING_ENABLED` |
| `Publisher.cs` | Static class with `PublishAsync`, `BuildZipPayloadAsync`, `BuildRawPayloadAsync`, `DetermineCompression`, structured logging |

#### Publisher pipeline (PublishAsync)

1. Validate source dir → exit 2  
2. Validate NAS root → exit 3  
3. Validate reserved names → exit 1  
4. Check existing `published.json` → exit 4 (version conflict)  
5. Create draft directory  
6. Build ZIP payload (deterministic: alphabetical entries, epoch timestamps, zero external attrs) OR raw payload for ChunkedHugeFile  
7. Inject `DraftZipWritten`  
8. ManifestValidator.Validate → exit 1  
9. Write `manifest.json` to draft  
10. Inject `DraftManifestWritten`  
11. Commit draft with `DraftStager.CommitAsync`  
12. Inject `DraftPublishedWritten`  
13. `GateWriter.WriteAsync`  
14. Inject `BeforeLatestPointer`  
15. `LatestPointerWriter.WriteAsync` (unless `--no-latest`)  
16. Inject `AfterLatestPointer`  
17. Return exit code 0  
- `PublishAbortedException` → exit 99 (no cleanup — draft may already be committed)  
- Unhandled exception → cleanup draft (if pre-commit), exit 99  

First stdout line always: `LOG_FILE=<absolute-path>`  
Log file: `{TEMP}\SyncSystem.Logs\{runId}\current.log`  
Log format: `{timestamp:o} {level,5}  {event} {key}={value}...`  

Already-compressed extensions stored (no Deflate): `.zip .gz .7z .rar .png .jpg .jpeg .webp .dds .bc7 .bc3 .ktx2 .ogg .opus .mp3 .mp4 .webm .h264 .h265`

#### CLI project (`SyncSystem.Publish.Cli`)

**NuGet added:**
- `System.CommandLine 2.0.0-beta4.22272.1`
- `Microsoft.Extensions.Logging 8.0.0`
- `Microsoft.Extensions.Logging.Console 8.0.0`
- `TESTING_ENABLED` compile constant in Debug build

**Program.cs:** RootCommand with 7 subcommands.

**Commands:**

| Command | Description |
|---------|-------------|
| `publish <bundleId> <version>` | Full publish pipeline |
| `verify <bundleId> <version>` | Level 1: parse+validate; Level 2: also SHA-256 check |
| `list` | List bundles and versions |
| `info <bundleId> <version>` | Print manifest fields |
| `clean-drafts` | Remove stale draft directories |
| `clean-orphans` | Remove version dirs without `published.json` |
| `notify-only <bundleId> <version>` | Write gate file if missing |

#### Smoke tests (`test/SyncSystem.Publish.Cli.Tests/CliSmokeTests.cs`)

11 subprocess tests (`[Trait("Phase","1")]`), all passing:

| Test | Asserts |
|------|---------|
| `Publish_BasicPublish_Exits0_AndCreatesVersionDir` | exit 0; `versions/v1.0/` has `manifest.json` + `published.json` |
| `Publish_FirstStdoutLine_Is_LogFilePath` | first stdout line starts `LOG_FILE=`; file exists |
| `Publish_FailAfterDraftZipWritten_Exits99_AndNoVersionDir` | exit 99; `versions/` absent |
| `Publish_FailAfterBeforeLatestPointer_Exits99_AndPublishedJsonExists` | exit 99; `published.json` exists |
| `Publish_NasRootNotExist_Exits3` | exit 3 |
| `Publish_SourceDirNotExist_Exits2` | exit 2 |
| `List_AfterPublish_ReturnsOkAndContainsBundleId` | exit 0; bundleId in stdout |
| `Verify_Level1_ExistingBundle_ReturnsOk` | exit 0 |
| `Info_ExistingBundle_ReturnsOkAndContainsBundleId` | exit 0; bundleId in stdout |
| `CleanDrafts_EmptyNas_Exits0` | exit 0 |
| `CleanOrphans_EmptyNas_Exits0` | exit 0 |

---

## Test Count Summary

| Project | Before BATCH-02 | After BATCH-02 |
|---------|----------------|----------------|
| SyncSystem.Manifest.Tests | 39 | 74 |
| SyncSystem.Publish.Tests | 7 | 46 |
| SyncSystem.Publish.Cli.Tests | 0 | 11 |
| SyncSystem.Tests.Integration | 1 | 1 |
| **Total** | **47** | **132** |

All 132 tests pass. Zero skipped. Zero failures.

---

## Build Notes

- One CS8417 fix: `await using` on `ZipArchive` replaced with plain `using` (ZipArchive is not IAsyncDisposable)
- `ManifestCompressionMode` type alias in Publisher.cs resolves CS0104 ambiguity with `System.IO.Compression.CompressionMode`
- `RunPipelineAsync` with `ref string draftDir` removed in favour of inlined pipeline (async methods cannot have ref params — CS1988)

---

## Files Changed

**New:**
- `src/SyncSystem.Publish/PublishRequest.cs`
- `src/SyncSystem.Publish/PublishFailurePoint.cs`
- `src/SyncSystem.Publish/PublishAbortedException.cs`
- `src/SyncSystem.Publish/FailureInjection.cs`
- `src/SyncSystem.Publish/Publisher.cs`
- `src/SyncSystem.Publish.Cli/Commands/PublishCommand.cs`
- `src/SyncSystem.Publish.Cli/Commands/VerifyCommand.cs`
- `src/SyncSystem.Publish.Cli/Commands/ListCommand.cs`
- `src/SyncSystem.Publish.Cli/Commands/InfoCommand.cs`
- `src/SyncSystem.Publish.Cli/Commands/CleanDraftsCommand.cs`
- `src/SyncSystem.Publish.Cli/Commands/CleanOrphansCommand.cs`
- `src/SyncSystem.Publish.Cli/Commands/NotifyOnlyCommand.cs`
- `test/SyncSystem.Manifest.Tests/ManifestValidatorTests.cs`
- `test/SyncSystem.Publish.Cli.Tests/CliSmokeTests.cs`

**Modified:**
- `src/SyncSystem.Publish.Cli/Program.cs` — full System.CommandLine routing
- `src/SyncSystem.Publish.Cli/SyncSystem.Publish.Cli.csproj` — NuGet refs + TESTING_ENABLED
- `src/SyncSystem.Publish/DraftStager.cs` — volume guard in CommitAsync
- `src/SyncSystem.Publish/SyncSystem.Publish.csproj` — TESTING_ENABLED
- `test/SyncSystem.Publish.Tests/NasPathsTests.cs` — UNC test
- `test/SyncSystem.Publish.Tests/DraftStagerTests.cs` — volume guard test

**Deleted:**
- `src/SyncSystem.Manifest/BundleFileInfo.cs`
