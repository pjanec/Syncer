# Sync System — Task Details
**Architecture:** [sync_system_architecture_v2.md](sync_system_architecture_v2.md)
**Test Framework:** [test_framework_architecture.md](test_framework_architecture.md)
**Task Tracker:** [TASK-TRACKER.md](TASK-TRACKER.md)

---

## Phase 1: Schema, NAS Layout, and Publish Gate
**Design:** [phase1_design.md](phase1_design.md)
**Test Design:** [phase1_test_design.md](phase1_test_design.md)

---

### SYN-P1-001: Solution and Project Bootstrap
**Goal:** Stand up the solution structure, the integration test project, and the CI/CD pipeline so that every subsequent task has a working build-and-test harness to land into.

**Design Reference:** phase1_design.md §6.1 (project layout)

**Test Design Reference:** phase1_test_design.md §1.1 items 1 and 7 (test project bootstrap; CI/CD pipeline definition)

**Deliverables:**
- `SyncSystem.sln` declaring all projects listed in phase1_design.md §6.1
- `src/SyncSystem.Manifest/SyncSystem.Manifest.csproj` (class library, empty stubs)
- `src/SyncSystem.Publish/SyncSystem.Publish.csproj` (class library, empty stubs)
- `src/SyncSystem.Publish.Cli/SyncSystem.Publish.Cli.csproj` (executable, empty `Program.cs`)
- `test/SyncSystem.Manifest.Tests/SyncSystem.Manifest.Tests.csproj`
- `test/SyncSystem.Publish.Tests/SyncSystem.Publish.Tests.csproj`
- `test/SyncSystem.Publish.Cli.Tests/SyncSystem.Publish.Cli.Tests.csproj`
- `test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj` (xUnit, namespace layout per phase1_test_design.md §1.1 item 1)
- `scripts/run-tests.ps1` — canonical test runner script (phase1_test_design.md §9.1), supporting `-Phase`, `-NoBuild`, `-KeepArtifacts`, `-Configuration` parameters
- `.github/workflows/phase1-tests.yml` — GitHub Actions workflow that invokes `run-tests.ps1 -Phase 1`, uploads artifacts on failure, runs on `windows-latest` with a 10-minute timeout (phase1_test_design.md §9.3)

**Success Conditions:**
- `dotnet build SyncSystem.sln -c Release` exits 0 with no errors or warnings.
- `dotnet test test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj --filter "Phase=1"` exits 0 (vacuously, as no test methods exist yet; the project compiles and the runner finds zero tests without error).
- `.\scripts\run-tests.ps1 -Phase 1` exits 0 on a developer laptop.
- `.github/workflows/phase1-tests.yml` is syntactically valid YAML (passes `actionlint` or equivalent).
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-002: Bundle Manifest Schema
**Goal:** Implement the complete, strongly-typed manifest model — all common fields, the zip variant, the raw variant, serialization with stable property ordering, and the `groupHash` computation rules.

**Design Reference:** phase1_design.md §2 (all subsections: §2.1 common fields, §2.2 zip-variant fields, §2.3 raw-variant fields, §2.4 examples, §2.5 `groupHash` computation, §2.6 filename safety rules, §2.7 `activation` object, §2.8 hash format, §2.9 JSON encoding)

**Test Design Reference:** phase1_test_design.md §2.3 (manifest schema shape used in test assertions), §4.6 (`BundleManifestReader` and its record types)

**Deliverables:**
- `BundleManifest` record with all fields from phase1_design.md §2.1–§2.3 (both zip and raw variant fields present; zip fields are null for raw and vice versa)
- Supporting records/enums: `DataCategory`, `ContainerKind`, `ActivationDirective`, `ActivationMode`, `ArchiveInfo`, `FileEntry`, `CompressionMode`, `FileInfo`, `ChunkEntry` (per phase1_design.md §6.2)
- `HashFormat` static helper: `Format(byte[])` → `"sha256:..."`, `HexToBytes(string)` → `byte[]`, format validation (phase1_design.md §2.8)
- `ManifestSerializer` providing UTF-8, LF line endings, stable alphabetical property order within each object, no BOM (phase1_design.md §2.9)
- `ManifestBuilder` with `BuildZipAsync` and `BuildRawAsync` (phase1_design.md §6.4), including `ComputeMerkleRoot` for the raw variant Merkle root (phase1_design.md §2.5)
- Unit tests in `SyncSystem.Manifest.Tests` covering serialization round-trips for both variants, `groupHash` computation for zip (equals `archive.sha256`) and raw (Merkle root formula from phase1_design.md §2.5)

**Success Conditions:**
- Serializing and deserializing a zip-variant `BundleManifest` round-trips to byte-identical JSON.
- Serializing and deserializing a raw-variant `BundleManifest` round-trips to byte-identical JSON.
- `ManifestSerializer` output uses LF line endings (no CRLF), UTF-8, no BOM.
- JSON property order is alphabetical within each object level (verified by string comparison against a reference JSON fixture).
- For the zip variant, `groupHash == archive.sha256` (equality asserted in unit tests).
- For the raw variant, `groupHash` equals `SHA256(concat(chunks[0].sha256_bytes, chunks[1].sha256_bytes, ...))` where bytes are ordered by `chunks[].index` ascending (asserted in unit tests with known chunk hashes).
- `HashFormat.Format` produces lowercase hex prefixed with `"sha256:"` for any input.
- `HashFormat.HexToBytes` round-trips with `HashFormat.Format` for any 32-byte input.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-003: NAS Directory Layout
**Goal:** Implement the NAS path model, the atomic staging mechanism via `_draft/`, reserved-name enforcement, case-conflict detection, and UNC/local path handling.

**Design Reference:** phase1_design.md §3 (all subsections: §3.1 top-level structure, §3.2 files inside `versions/{version}/`, §3.3 `published.json` format, §3.4 `latest.json` format, §3.5 reserved paths, §3.6 case sensitivity, §3.7 UNC vs local paths, §3.8 atomic operation requirements)

**Test Design Reference:** phase1_test_design.md §2.2 (NAS layout diagram used in test assertions), §4.2 (`TestFsLayout` path helpers that mirror the production layout)

**Deliverables:**
- `NasPaths` static helper class: computes all canonical paths (`BundlesRoot`, `BundleDir`, `VersionDir`, `ManifestPath`, `PublishedJsonPath`, `LatestJsonPath`, `DraftDir`, `TrashDir`) from a NAS root and `(bundleId, version)` (phase1_design.md §3.1)
- `ReservedNames` set matching phase1_design.md §3.5 exactly; enforcement method that returns an error string if a name is reserved
- Case-conflict detection: refuses to create `bundleId` directory if any existing entry differs only by case (phase1_design.md §3.6)
- Atomic `_draft/` staging: creates `_draft/{bundleId}/{version}-{publishUuid}/`, populates it, then `Directory.Move` to `versions/{version}/` (phase1_design.md §3.8 and §4.1 sequence)
- Volume-check at startup: verifies `_draft/` and `versions/` are on the same volume (phase1_design.md §3.8)
- UNC and local path acceptance via `System.IO.Path` (phase1_design.md §3.7)
- Unit tests in `SyncSystem.Publish.Tests` covering: reserved-name rejection, case-conflict detection, correct path computation for both UNC and local roots, `_draft/` staging path naming

**Success Conditions:**
- `NasPaths.VersionDir(nasRoot, "Foo", "v1")` returns `{nasRoot}/bundles/Foo/versions/v1` (or the OS-normalized equivalent) for both a local path and a UNC path input.
- Publishing a bundle creates exactly the directory tree described in phase1_design.md §3.1: `bundles/{bundleId}/versions/{version}/` with `manifest.json`, the data file(s), and `published.json`; `_draft/` is empty after success; `_trash/` exists but is empty.
- Attempting to publish with a reserved name (`_draft`, `versions`, `published.json`, etc.) returns exit code 1 from `syncpub` without writing anything to the NAS.
- Attempting to publish `bundleId=Foo` when a directory named `foo` already exists returns exit code 1 (case-conflict, phase1_design.md §3.6).
- Volume mismatch between `_draft/` and `versions/` is detected at startup and returns exit code 3.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-004: Publish Gate Protocol
**Goal:** Implement the publish gate — `published.json` written atomically as the last step, `latest.json` pointer updated after the gate is open — making a version visible to all consumers only when fully committed.

**Design Reference:** phase1_design.md §3.2 (file atomicity rules), §3.3 (`published.json` format and all fields including `manifestSha256` and `publishUuid`), §3.4 (`latest.json` format), §4.2 (atomicity guarantees), §4.3 (failure handling at gate write), §6.6 (`GateWriter` implementation)

**Test Design Reference:** phase1_test_design.md §2.4 (`latest.json` structure), §2.5 (`published.json` structure), §6.2 (NAS layout correctness scenarios), §6.6 (`latest.json` pointer behavior scenarios)

**Deliverables:**
- `GateWriter.WriteAsync`: computes `manifestSha256` by reading `manifest.json`, writes `published.json.tmp`, renames to `published.json` with `overwrite: false` (phase1_design.md §6.6)
- `published.json` with all fields: `bundleId`, `version`, `publishedAt`, `publishedBy` (`{tool-name}@{hostname}` format), `publishUuid`, `manifestSha256` (phase1_design.md §3.3)
- `latest.json` writer: writes `{bundleId, latest, updatedAt}` atomically via `.tmp` then `File.Move` overwrite (phase1_design.md §3.4); absence of `latest.json` is not an error when reading (phase1_design.md §3.4 note)
- `publishedBy` construction from `Environment.MachineName` and process name; supports CI override via `SYNCPUB_PUBLISHED_BY` environment variable
- Unit tests in `SyncSystem.Publish.Tests` covering: `published.json` fields are all present and correct, `manifestSha256` matches SHA-256 of the written `manifest.json`, `latest.json` update is atomic (`.tmp` rename observed via filesystem watcher), re-write of `latest.json` updates `latest` and `updatedAt` fields

**Success Conditions:**
- After a successful publish, `published.json` exists at `versions/{version}/published.json` and contains valid `bundleId`, `version`, ISO-8601 UTC `publishedAt`, non-empty `publishedBy`, UUID-format `publishUuid`, and `manifestSha256` matching the actual SHA-256 of `manifest.json`.
- `manifestSha256` in `published.json` equals `SHA256(File.ReadAllBytes("manifest.json"))` formatted as `"sha256:..."` (asserted by independent computation in unit tests).
- After publishing two versions of the same bundle, `latest.json` contains the `version` string of the second-published bundle.
- After a `--fail-after=BeforeLatestPointer` injection, `latest.json` still reflects the previously published version (or does not exist if this is the first publish), while `versions/{v}/` is present.
- A manually deleted `latest.json` is re-created on the next successful publish.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-005: `syncpub` CLI Tool
**Goal:** Implement the full `syncpub` command-line tool with all commands (`publish`, `verify`, `list`, `info`, `clean-drafts`, `clean-orphans`, `notify-only`), the complete internal publish pipeline, all exit codes, and structured log output.

**Design Reference:** phase1_design.md §5 (all subsections: §5.1 command surface, §5.2 examples, §5.3 internal pipeline, §5.4 defaults per category, §5.5 compression mode `auto`, §5.6 exit codes, §5.7 logging)

**Test Design Reference:** phase1_test_design.md §2.1 (`syncpub` invocation shape and exit code table), §6.1 (schema validity / error-path scenarios), §6.8 (error messages)

**Deliverables:**
- `SyncSystem.Publish.Cli` executable (`syncpub`) with all seven commands wired via `System.CommandLine` or equivalent
- `PublishCommand`: full pipeline per phase1_design.md §5.3 (parse → validate → check NAS → scan source → build draft → verify on-NAS → finalize → gate → optional notify → report)
- `VerifyCommand` with `--level 1–5` parameter
- `ListCommand` with optional `--bundle` filter
- `InfoCommand`
- `CleanDraftsCommand` with `--older-than` and `--dry-run`
- `CleanOrphansCommand` with `--dry-run`
- `NotifyOnlyCommand` with `--master-url`
- Category defaults applied per phase1_design.md §5.4 (container, activation mode, compression, chunk size)
- Compression mode `auto` with the exact file-extension list from phase1_design.md §5.5; optional override via `syncpub.compression.json` sidecar or `--compression-rules`
- All exit codes per phase1_design.md §5.6 (0, 1, 2, 3, 4, 5, 6, 10, 99) emitted in the correct situations
- `--fail-after=<point>` test-only flag gated by `Testing.Enabled` compile-time symbol; accepted failure points: `DraftZipWritten`, `DraftManifestWritten`, `DraftPublishedWritten`, `BeforeLatestPointer`, `AfterLatestPointer` (phase1_test_design.md §4.4)
- Structured log output: first stdout line `LOG_FILE={path}`, structured JSON events per phase1_design.md §5.7; log file under per-run location
- `--parallel N` hash workers using `Parallel.ForEachAsync` (phase1_design.md §5.1, §6.4)

**Success Conditions:**
- `syncpub publish` with a valid source directory and NAS path exits 0 and produces the correct NAS layout (verified by NAS directory inspection in integration tests).
- Each of the six non-zero exit codes (1, 2, 3, 4, 5, 6) is produced by its exact triggering condition and not by any other condition.
- Exit code 10 is returned when publish succeeds but the `--master-url` endpoint is unreachable.
- Exit code 99 is produced on deliberate unhandled exception injection and no other code exits 99.
- The first stdout line of every `syncpub` run matches the pattern `LOG_FILE=.+` (parseable by `PublishCli` wrapper).
- `--fail-after=DraftZipWritten` causes a non-zero exit and no `versions/{v}/` directory; `--fail-after=BeforeLatestPointer` causes a non-zero exit but `versions/{v}/` is present.
- `syncpub verify <bundleId> <version> --nas-root <path> --level 4` exits 0 for a correctly published bundle and non-zero for a bundle with a corrupted data file.
- `syncpub list --nas-root <path>` exits 0 and prints all published bundles.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-006: Manifest Validator
**Goal:** Implement the reference manifest validator enforcing both the schema rules (field presence, types, format) and the semantic rules (cross-field consistency, activation compatibility, reserved names, hash format), plus wire it into the `syncpub verify` command.

**Design Reference:** phase1_design.md §6.3 (`ManifestValidator` implementation including `IdRegex`, `ReservedNames`, all `errors.Add` cases for both zip and raw variants), §2.6 (filename safety rules and regex), §2.8 (hash format `"sha256:" + 64 hex chars`), §2.7 (activation mode / container compatibility)

**Test Design Reference:** phase1_test_design.md §6.1 (schema validity test scenarios covering valid zip, valid raw, invalid exit codes)

**Deliverables:**
- `ManifestValidator.Validate(BundleManifest)` returning `ValidationResult(IReadOnlyList<string> Errors)` per phase1_design.md §6.3
- All schema checks: `manifestVersion == 1`, `bundleId` matches `^[A-Za-z0-9_.-]{1,128}$` and not reserved, `version` same rules, `publishedAt` is UTC, `groupHash` format, container-variant field presence/absence
- All semantic checks: zip variant requires `archive` + non-empty `files`, no `file`/`chunks`; raw variant requires `file` + non-empty `chunks`, no `archive`/`files`, `fileCount == 1`; chunk contiguity and coverage; `in-place` activation incompatible with `zip` container
- Per-entry validation: no `..` in `relativePath`, no leading `/`, `sha256:` format for all hashes
- `syncpub verify` at level ≥ 1 runs `ManifestValidator.Validate` on the on-NAS `manifest.json` and reports all errors
- Unit tests covering: every distinct validation rule has at least one failing test case; a fully valid zip-variant manifest and a fully valid raw-variant manifest each pass with zero errors

**Success Conditions:**
- `ManifestValidator.Validate` returns `IsValid == true` for the reference zip-variant and raw-variant examples from phase1_design.md §2.4.
- Every reserved name in phase1_design.md §3.5 causes `IsValid == false` when used as `bundleId` or `version`.
- A manifest with `activation.mode = "in-place"` and `container = "zip"` returns exactly one error naming the incompatibility.
- A raw-variant manifest with non-contiguous chunks (e.g. `chunks[1].offset != chunks[0].offset + chunks[0].size`) returns an error naming the chunk index and the expected vs. actual offset.
- A zip-variant manifest where `files.Count != fileCount` returns an error naming both values.
- A hash field not matching `^sha256:[0-9a-f]{64}$` returns an error naming the field.
- `syncpub verify <id> <version> --nas-root <path>` exits non-zero and prints all validation errors when `manifest.json` fails any rule.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-007: Test Framework Foundation
**Goal:** Implement the complete Phase 1 test framework layer — all helpers, fixtures, and lifecycle hooks — that every subsequent phase's tests build on, proven working by the Phase 1 test cases.

**Design Reference:** phase1_design.md §6.1 (project layout for test projects)

**Test Design Reference:** phase1_test_design.md §1.1 items 2–6 and 8 (stray-process cleanup, `TestFsLayout`, `PublishCli`, `BundleFactory`, `FsAssertions`, phase 1 test cases proper); §3 (`Phase1Topology` and `Phase1Workspace` structure); §4 (all framework component specs: §4.1 `StrayProcessKiller`, §4.2 `TestFsLayout`, §4.3 `BundleFactory`, §4.4 `PublishCli` with `PublishRequest`, `PublishResult`, `PublishFailureInjection`, `PublishFailurePoint`; §4.5 `FsAssertions`; §4.6 `BundleManifestReader`; §4.7 `Phase1Workspace`); §5 (bundle content fixtures: §5.1 all seven fixtures, §5.2 expected-manifest computation, §5.3 determinism requirements); §8 (logging and diagnostics: §8.1 log output, §8.2 failure capture, §8.3 test-runner stdout conventions)

**Deliverables:**
- `GlobalSetup` xUnit assembly fixture (`[assembly: AssemblyFixture(typeof(GlobalSetup))]`): calls `StrayProcessKiller.KillAllDotnet()` and `TestArtifacts.ClearAllOlderThan(24h)` in constructor and `Dispose` (phase1_test_design.md §4.1)
- `StrayProcessKiller` static class: `KillAllDotnet()` kills `dotnet`, `syncpub`, `SyncMaster`, `SyncAgent`, `FakeApp` processes except current PID (phase1_test_design.md §4.1)
- `TestFsLayout` with all path-computation methods listed in phase1_test_design.md §4.2; `GlobalTestRoot` defaults to `%TEMP%\SyncSystem.Tests`, overridable via `SYNC_TEST_ROOT` env var; `DeleteRunRoot()` and `PreserveLogsForFailure(testFullName)` methods
- `BundleFactory` with `CreateSourceDir(bundleId, files)`, `CreateSourceDir(bundleId, textFiles)`, `CreateSingleFileSource`, `CreateEmptySource`; source files written atomically (`.tmp` then `File.Move`) (phase1_test_design.md §4.3)
- `PublishCli` wrapper launching `syncpub.exe` with redirected stdout/stderr, parsing `LOG_FILE=` from first stdout line, returning `PublishResult(ExitCode, Stdout, Stderr, LogFilePath, Duration)` (phase1_test_design.md §4.4)
- `PublishRequest` record with all fields including optional `FailAfter: PublishFailureInjection?` (phase1_test_design.md §4.4)
- `PublishFailureInjection` / `PublishFailurePoint` enum with all six points (phase1_test_design.md §4.4)
- `FsAssertions` with all methods listed in phase1_test_design.md §4.5; failures raise `XunitException` with path, expected/actual values, and parent-directory listing
- `BundleManifestReader.Read(path)` and `BundleManifestReader.Parse(json)` returning the `BundleManifest` record (phase1_test_design.md §4.6)
- `Phase1Workspace` implementing `IAsyncDisposable`: `CreateAsync`, stray-process kill at setup and teardown, `TestFsLayout.DeleteRunRoot()` on dispose, failure-capture hook via xUnit `TestContext` integration (phase1_test_design.md §4.7)
- `BundleFixtures` static class with all seven fixtures: `Empty`, `SingleSmallFile`, `ThreeJsonFiles`, `MixedContent`, `SingleRawFile_64MB`, `SingleRawFile_192MB`, `IdempotencySource_A` (phase1_test_design.md §5.1); fixture content is deterministic (fixed byte patterns, LF line endings, no embedded timestamps)
- Failure capture writes `{TestRoot}/_artifacts/{testFullName}-{timestamp}/` containing `test-output.txt`, `syncpub-logs/`, `nas-snapshot/` (phase1_test_design.md §8.2)
- Test-runner stdout conventions (`[setup]`, `[publish]`, `[failure]` banners) per phase1_test_design.md §8.3

**Success Conditions:**
- `Phase1Workspace.CreateAsync()` completes and produces a per-test directory under `%TEMP%\SyncSystem.Tests\{runId}/`.
- `PublishCli.RunAsync` can invoke `syncpub.exe`, capture its `LOG_FILE=` path, and return a `PublishResult` with the correct exit code (verified against a simple smoke publish).
- `BundleFactory.CreateSourceDir` produces a directory whose files have exactly the declared content with LF line endings.
- Two separate calls to `BundleFixtures.IdempotencySourceA` on two different `BundleFactory` instances produce source directories whose files are byte-identical (determinism requirement per phase1_test_design.md §5.3).
- `FsAssertions.FileDoesNotExist` raises `XunitException` whose message includes the path and a listing of the parent directory's contents.
- On test failure, `{TestRoot}/_artifacts/{testName}-{ts}/syncpub-logs/` contains the `syncpub` log file from that run, and `nas-snapshot/` contains a recursive copy of the test's NAS directory.
- `StrayProcessKiller.KillAllDotnet()` in `GlobalSetup.Dispose` completes without throwing even when no matching processes exist.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

### SYN-P1-008: Phase 1 Integration Tests
**Goal:** Implement all Phase 1 integration test cases covering manifest schema correctness, NAS layout correctness, manifest content correctness, atomicity at every failure point, idempotency, `latest.json` pointer behaviour, concurrency, and error message format.

**Design Reference:** phase1_design.md §4 (publish flow and atomicity guarantees), §5 (CLI exit codes and pipeline)

**Test Design Reference:** phase1_test_design.md §6 (all scenario tables: §6.1 schema validity, §6.2 NAS layout correctness, §6.3 manifest content correctness, §6.4 atomicity, §6.5 idempotency, §6.6 `latest.json` pointer behavior, §6.7 concurrency, §6.8 error messages); §7 (assertion patterns: §7.1 smoke test skeleton, §7.2 atomicity pattern, §7.3 SIGKILL test with `[Theory][InlineData]`, §7.4 determinism test)

**Deliverables:**
- All test methods decorated with `[Trait("Phase", "1")]` so `--filter Phase=1` selects them
- **Schema validity tests** (phase1_test_design.md §6.1): publish zip Config, publish raw ChunkedHugeFile, publish with `cooperative-hot-swap`, invalid `--source` path (exit 2), `--container=zip` with `--chunk-size` (exit 1), invalid `bundleId` characters (exit 1), empty source directory (exit 1)
- **NAS layout tests** (phase1_test_design.md §6.2): single publish creates correct tree, single publish creates `latest.json`, `_draft/` empty after success, two versions of same bundle coexist, three bundles in separate directories
- **Manifest content tests** (phase1_test_design.md §6.3): zip `groupHash == archive.sha256`, `archive.sha256` matches actual zip on NAS, per-file hashes match source, `archive.size` matches zip size, `totalBytes` equals sum of `files[*].size`, raw chunks are contiguous, chunks cover full file, chunk hashes match byte ranges, raw `groupHash` equals Merkle root, raw `totalBytes == file.size`, `published.json` field-level checks
- **Atomicity tests** (phase1_test_design.md §6.4): `--fail-after` at each of `DraftZipWritten`, `DraftManifestWritten`, `DraftPublishedWritten` leaves version invisible; `--fail-after=BeforeLatestPointer` leaves version present but pointer unchanged; SIGKILL mid-publish leaves NAS in a coherent state (`[Theory][InlineData(10), InlineData(50), InlineData(150), InlineData(300)]`); re-publish after partial failure succeeds
- **Idempotency tests** (phase1_test_design.md §6.5): same args twice → exit 0, manifest unchanged; same `(bundleId, version)` different content → exit 4; delete version then re-publish → succeeds with identical `groupHash`; same content different versions → both `groupHash` values equal (deterministic zip)
- **`latest.json` pointer tests** (phase1_test_design.md §6.6): single publish, two publishes (second overrides), second fails before pointer (first still pointed), `publishedAt` within 5s of wall clock, manual deletion then re-publish
- **Concurrency tests** (phase1_test_design.md §6.7): parallel publishes for different bundles, parallel publishes for same bundle / different versions, parallel same bundle / same version / same content, parallel same bundle / same version / different content (exactly one exits 0, the other exits 4)
- **Error message tests** (phase1_test_design.md §6.8): each non-zero exit has structured `ERROR [code=N]: <message>` on stderr; field named in exit-1 message; path named in exit-2 message; NAS path named in exit-3 message; bundle/version and hash mismatch named in exit-4 message; exit-10 clarifies publish succeeded; log file contains error detail and full publish plan

**Success Conditions:**
- `dotnet test --filter Phase=1` selects all tests from this task and zero tests from other phases.
- Every scenario in phase1_test_design.md §6.1–§6.8 has at least one corresponding `[Fact]` or `[Theory]` method.
- The SIGKILL test (`[Theory]` with four `InlineData` timing values) passes on all four timing cases: for each case, the NAS is in a coherent state — either `versions/{v}/` contains all three required files (`manifest.json`, `bundle.zip`, `published.json`) or `versions/{v}/` does not exist at all.
- The determinism test (`Publish_TwiceWithIdenticalSource_ProducesIdenticalGroupHash`) asserts `m1.GroupHash == m2.GroupHash` and `m1.Archive.Sha256 == m2.Archive.Sha256` across two independent `Phase1Workspace` instances.
- The concurrency test for "same bundle / same version / different content" asserts exactly one `PublishResult.ExitCode == 0` and exactly one `PublishResult.ExitCode == 4` out of the two `Task.WhenAll` results.
- Every stderr assertion uses a regex match (e.g. `Assert.Matches(@"ERROR \[code=\d+\]:", result.Stderr)`) rather than substring containment.
- `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs on a developer laptop with total wall-clock time under 60 seconds per run.
- All Phase 1 integration tests pass: `dotnet test --filter Phase=1` exits 0 across 10 consecutive runs in <60s.

---

## Phase 2: Master Skeleton, Agent State Machine, Stub Transfer
**Design:** [phase2_design.md](phase2_design.md)
**Test Design:** [phase2_test_design.md](phase2_test_design.md)

---

### SYN-P2-001: Master Process Skeleton
**Goal:** Stand up the `SyncMaster` ASP.NET Core web host with full Kestrel configuration, a SignalR hub skeleton at `/hubs/sync`, all production DI registrations, structured JSON logging, `TimeProvider` injection, graceful shutdown, and the `Testing.Enabled`-gated health and shutdown endpoints; also establish the `SyncSystem.Contracts` shared-DTO project that both master and test code reference.

**Design Reference:** phase2_design.md §2.1 (master process layout), §2.3 (component boundaries), §11.1 (master Program.cs sketch), §1.4 (cross-cutting requirements: TimeProvider §22.1, structured logging §22.2/§22.3, Testing.Enabled gate §22.4, graceful shutdown §22.8, absolute paths §22.7)

**Test Design Reference:** phase2_test_design.md §4.2 (MasterProcess startup/health-check), §4.4 (TestMasterClient production API surface), §10 (implementation sequence step 1: SyncSystem.Contracts)

**Deliverables:**
- `SyncSystem.Contracts` class library project added to `SyncSystem.sln`: shared record types used by both production and test code — `DeployRequest`, `DeployResponse`, `FleetSnapshot`, `AgentSummary`, `BundleStateSummary`, `IntentSummary`, `IntentDetail`, `BundleSummary`, `MasterStateDump`, `AgentStateDump`, `DiagnosticBundle`, `TraceEntry`, `ComponentHealth`, `OperatorMessageSummary`
- `SyncSystem.Master` ASP.NET Core web project: `Program.cs` wired per phase2_design.md §11.1 with `UseDefaultFiles()`, `UseStaticFiles()`, `MapHub<SyncHub>("/hubs/sync")`, all `Map*Endpoints()` extension calls, and `app.Run()`
- DI registrations for all services from phase2_design.md §2.1: `INasPaths`, `IBundleRegistry`, `IPublishedVersionStore`, `IIntentRepository`, `IFleetState`, `IOperatorMessageQueue`, `ISnapshotWriter`, `IIntentDispatcher`
- `StateSnapshotService` and `StartupRehydrationService` hosted-service stubs (empty `ExecuteAsync` bodies; full implementations in SYN-P2-008)
- `SyncHub : Hub` skeleton with empty `Register`, `ReportStatus`, `AckCommand` method bodies and `OnDisconnectedAsync` override (full implementations in SYN-P2-002)
- `TimeProvider` registered as `services.AddSingleton(TimeProvider.System)` in DI; injected as a constructor parameter in all services that read the current time
- Structured JSON logging (`Serilog` or `Microsoft.Extensions.Logging` with JSON formatter); first line written to stdout on startup matches `LOG_FILE=<absolute-path>` (architecture §22.3); log file location under `{LogsRoot}/current.log`
- `appsettings.json` config schema with sections: `"Nas": { "Root": "" }`, `"Snapshot": { "Path": "", "IntervalSeconds": 60 }`, `"Logging": { ... }`, `"Testing": { "Enabled": false }`; all path values required to be absolute (architecture §22.7)
- `wwwroot/` directory with placeholder `index.html` and `app.js` (full operator UI implementation in SYN-P2-009)
- `POST /api/test/shutdown`: calls `IHostApplicationLifetime.StopApplication()`; gated by `#if TESTING_ENABLED` compile symbol; absent from release builds where `TESTING_ENABLED` is not defined
- `GET /api/test/health`: returns `{"status":"healthy"}` with HTTP 200; same compile gate
- `IHostApplicationLifetime.ApplicationStopping` cancellation token wired to write a final snapshot and flush logs on graceful exit (architecture §22.8)

**Success Conditions:**
- `dotnet build SyncSystem.sln -c Release` exits 0 with no errors or warnings.
- `SyncMaster.dll` starts with a valid generated `appsettings.json`; within 3 s, the first stdout line matches the pattern `LOG_FILE=.+`.
- `GET /api/test/health` returns HTTP 200 with body `{"status":"healthy"}` within 5 s of process start.
- `POST /api/test/shutdown` causes the master process to exit within 5 s; the process exit code is 0.
- A WebSocket upgrade to `/hubs/sync` succeeds (HTTP 101 response) while the master is running.
- A production build with `TESTING_ENABLED` symbol not defined returns HTTP 404 for both `/api/test/health` and `/api/test/shutdown`.
- `builder.Services` contains exactly one registration for `TimeProvider` (verifiable via DI container enumeration in a unit test).
- `LogsRoot`, `Nas.Root`, and `Snapshot.Path` all reject relative paths at startup (throw `InvalidOperationException` or log a fatal error and exit with a non-zero code).
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-002: Agent Registration and Presence
**Goal:** Implement the `SyncAgent` process skeleton with a SignalR client that connects to the master, calls `Register` on connect and reconnect, and handles `ReplayedCommands`; implement the master-side `Register` handler, `IFleetState` tracking, and disconnect handling; equip the agent with a `Testing.Enabled`-gated Kestrel test listener serving health and shutdown endpoints.

**Design Reference:** phase2_design.md §3.1 (hub method signatures and DTOs: `RegisterRequest`, `RegisterResponse`, `InstalledVersion`, `Command`, `StatusReport`, `CommandAck`, `CommandAction`, `AckResult`), §3.2 (connection lifecycle: agent startup sequence, master Register handler, disconnect handling, `IndefiniteRetryPolicy`), §3.3 (idempotency rules), §2.2 (agent process layout and config schema), §1.4 (TimeProvider, logging, Testing.Enabled gate, graceful shutdown, absolute paths), §11.6 (HubProxy sketch)

**Test Design Reference:** phase2_test_design.md §4.2 (MasterProcess), §4.3 (AgentProcess: `AgentId`, `TestApiPort`, `TestApiBaseUrl`, `StopAsync` via `POST /api/test/shutdown`, `Kill` hard-kill), §6.2 (SignalR registration and presence scenarios), §3.3 (generated agent.json config schema)

**Deliverables:**
- `SyncSystem.Agent` .NET 8 worker-service project (Generic Host + `Worker` hosted service): `Program.cs` wiring, `SyncAgentWorker`, `SnapshotReporter` (stub) added to `SyncSystem.sln`
- `HubProxy : IHubProxy` per phase2_design.md §11.6: builds `HubConnection` targeting `{MasterUrl}/hubs/sync`, uses `IndefiniteRetryPolicy` (exponential backoff capped at 60 s), registers `_conn.On<Command>("ReceiveCommand", ...)` handler, calls `Register` on connected and on `Reconnected`
- `IndefiniteRetryPolicy : IRetryPolicy` per phase2_design.md §3.2: `NextRetryDelay` returns `TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(6, ctx.PreviousRetryCount))))`
- `RegisterRequest` / `RegisterResponse` / `InstalledVersion` records in `SyncSystem.Contracts` per phase2_design.md §3.1
- `Command` / `CommandAction` / `CommandAck` / `AckResult` / `StatusReport` records in `SyncSystem.Contracts` per phase2_design.md §3.1
- Master-side `SyncHub.Register(RegisterRequest)` implementation per phase2_design.md §3.2 and §11.2: look up or create `AgentRecord`, mark `presence = Online`, record `ConnectionId`, update reported `InstalledVersions`, reconcile unknown bundles (enqueue `OperatorMessage` for each), query `IIntentRepository.GetPendingForAgentAsync`, compose `ReplayedCommands`, return `RegisterResponse`
- Master-side `SyncHub.OnDisconnectedAsync` implementation: `_fleet.MarkUnreachable(agentId)`, preserve Executing intents per phase2_design.md §3.2
- `IFleetState` implementation: `RegisterAgent(agentId, connectionId, capabilities, currentVersions)`, `GetAgentIdForConnection(connectionId)`, `GetConnectionId(agentId)`, `MarkUnreachable(agentId)`, `UpdateBundleStatus(agentId, report)`, thread-safe in-memory dictionary
- `ReportStatus` and `AckCommand` hub method stubs forwarding to `IFleetState` and `IIntentRepository` (full intent state transitions in SYN-P2-004)
- Agent `agent.json` config schema: `"AgentId"`, `"MasterUrl"`, `"Paths": { "DataRoot", "AppDataRoot", "LogsRoot" }`, `"Capabilities": []`, `"Logging": { ... }`, `"Testing": { "Enabled": false, "ListenPort": 0 }`; all path values required to be absolute
- `TimeProvider` registered as `services.AddSingleton(TimeProvider.System)` in agent DI
- Structured JSON logging on agent; first stdout line `LOG_FILE=<path>`
- Agent test-only Kestrel listener on `Testing.ListenPort` (present only when `Testing.Enabled: true` and `TESTING_ENABLED` compile symbol defined): serves `GET /api/test/health` (returns HTTP 200) and `POST /api/test/shutdown` (calls `IHostApplicationLifetime.StopApplication()`)

**Success Conditions:**
- On agent startup with a valid `agent.json` and a running master, `Register(RegisterRequest)` is invoked on the master's SignalR hub within 5 s; `RegisterRequest.AgentId` matches the configured `AgentId`; `RegisterRequest.CurrentVersions` is an empty list when no bundles are installed.
- Master's `GET /api/status` shows the agent with `presence: "Online"` and correct `agentId` within 5 s of agent startup.
- After agent graceful stop via `POST /api/test/shutdown` on the agent's test listener, master's `GET /api/status` shows the agent with `presence: "Unreachable"` (triggered by `OnDisconnectedAsync` on clean WebSocket close).
- After agent hard kill (`Process.Kill()`), master's `GET /api/status` shows `presence: "Unreachable"` within 30 s (SignalR default `ClientTimeoutInterval`).
- After agent restart, master's `GET /api/status` shows the agent `Online` again with the same `agentId`; no duplicate agent entries are created.
- `RegisterResponse.ReplayedCommands` contains any intents in `Pending` or `Executing` state for that agent; a second `Register` call within the same connection replaces (not appends) the agent's reported state.
- Agent test listener's `GET /api/test/health` returns HTTP 200; `POST /api/test/shutdown` causes the agent process to exit within 5 s.
- Production builds (no `TESTING_ENABLED`) do not open `Testing.ListenPort` and return no response on that port.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-003: Bundle Registry REST API
**Goal:** Implement the full bundle-registry REST surface — CRUD for bundle definitions and the version-registration endpoint that reads a manifest from NAS, validates it with Phase 1's `ManifestValidator`, and records the published version — backed by the in-memory `BundleRegistry` and `IPublishedVersionStore` implementations.

**Design Reference:** phase2_design.md §4 (REST endpoint table for bundle-registry routes), §5.1 (in-memory `BundleRegistry` and `IPublishedVersionStore` with `BundleDefinition` and `PublishedVersion` records, `ConflictException`, `NotFoundException`), §5.2 (version registration flow end-to-end: NAS manifest read, Phase 1 validator, `?autoRegister=true` parameter, idempotency, snapshot trigger), §12.1 (master unit tests for bundle registry)

**Test Design Reference:** phase2_test_design.md §2.1 (master REST endpoints under test), §6.3 (basic deploy happy path — bundle registered before deploy)

**Deliverables:**
- `BundleDefinition` and `PublishedVersion` records in `SyncSystem.Contracts` per phase2_design.md §5.1: `BundleId`, `DataCategory`, `DefaultScope` (`DeploymentScope`), `ActivationMode`, `RetentionCount`, `StaleAfter`, `ChunkSizeBytes`, `CreatedAt` (for `BundleDefinition`); `BundleId`, `Version`, `PublishedAt`, `GroupHash`, `ManifestPath` (for `PublishedVersion`)
- `BundleRegistry : IBundleRegistry` implementation per phase2_design.md §5.1: `RegisterAsync` (throws `ConflictException` if duplicate), `GetAsync` (throws `NotFoundException` if missing), `ListAsync`, `UpdateAsync`, `DeleteAsync`, `ExistsAsync`, calls `_snapshot.MarkDirty()` on mutations; uses `ConcurrentDictionary`
- `PublishedVersionStore : IPublishedVersionStore`: `RecordVersionAsync` with idempotency on content match and `ConflictException` on hash conflict (per §5.1 code sketch), `GetVersionsAsync`, `GetVersionAsync`
- `POST /api/bundles` → 201 with created `BundleDefinition`; 409 on duplicate `bundleId`; 400 on validation failure (missing required fields)
- `GET /api/bundles` → 200 with `{"items":[...]}` array of all `BundleDefinition` records
- `GET /api/bundles/{bundleId}` → 200 with single record; 404 if not found
- `PUT /api/bundles/{bundleId}` → 200 with updated record; 404 if not found
- `DELETE /api/bundles/{bundleId}` → 204; 404 if not found
- `POST /api/bundles/{bundleId}/versions` per phase2_design.md §5.2: (1) 400 if body malformed; (2) 404 if bundle missing and no `?autoRegister=true`; (3) auto-register from category defaults when `?autoRegister=true`; (4) resolve `manifestPath` against `Nas.Root`, read manifest file; (5) run `ManifestValidator.Validate`; (6) 400 with validation errors if invalid; (7) cross-check `manifest.bundleId` matches URL path segment; (8) cross-check `manifest.version` matches body; (9) `IPublishedVersionStore.RecordVersionAsync` — 200 if idempotent same content, 409 if same `(bundleId, version)` with different `groupHash`; (10) trigger snapshot; (11) return 201 with `PublishedVersion` summary
- HTTP problem-detail responses (`application/problem+json`) for 400/404/409 with `title`, `detail`, optional `errors` array

**Success Conditions:**
- `POST /api/bundles` with body `{"bundleId":"Foo","dataCategory":"RuntimeAsset","defaultScope":{"type":"Fleet"},"activationMode":"atomic-directory-swap","retentionCount":3,"staleAfter":"24:00:00","chunkSize":67108864}` returns HTTP 201; response body contains all submitted fields.
- A second `POST /api/bundles` with the same `bundleId` returns HTTP 409.
- `GET /api/bundles` after registering `Foo` returns a JSON array containing exactly one item with `bundleId: "Foo"`.
- `GET /api/bundles/Foo` returns HTTP 200 with `bundleId: "Foo"`.
- `GET /api/bundles/DoesNotExist` returns HTTP 404.
- `POST /api/bundles/Foo/versions` with a `version` whose `manifest.json` exists on NAS and passes validation returns HTTP 201 with `bundleId`, `version`, `publishedAt`, `groupHash`, `manifestPath` fields.
- A second identical `POST /api/bundles/Foo/versions` for the same `(bundleId, version)` returns HTTP 200 (idempotent).
- `POST /api/bundles/Foo/versions` for the same `(bundleId, version)` with a manifest whose `groupHash` differs returns HTTP 409.
- `POST /api/bundles/Missing/versions` without `?autoRegister=true` returns HTTP 404.
- `POST /api/bundles/Missing/versions?autoRegister=true` auto-registers the bundle from category defaults and returns HTTP 201.
- `POST /api/bundles/Foo/versions` with a NAS manifest that fails `ManifestValidator.Validate` returns HTTP 400 with a `errors` array listing each validation error.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-004: Deploy Intent REST API
**Goal:** Implement the deploy-intent REST surface — `POST /api/deploy` creating per-agent intents and dispatching `ReceiveCommand(Stage)` to online agents, intent lifecycle management (list, detail, cancel, retry), fleet-status endpoints, operator message endpoints, and the `IntentDispatcher` background service; also deliver the master's test-only diagnostic endpoints.

**Design Reference:** phase2_design.md §4 (REST endpoint table for intent and status routes), §10.1 (happy path intent dispatch: `ReceiveCommand(Stage, Activate)` sequence), §10.2 (agent disconnect mid-transfer), §10.3 (master restart mid-transfer), §10.4 (intent cancellation: Pending → Cancelled immediately; Executing → `ReceiveCommand(Cancel)` best-effort; offline agent → queued in `ReplayedCommands`), §11.5 (`IntentDispatcher` sketch: `IHubContext<SyncHub>`, online-agent immediate dispatch, offline-agent defer)

**Test Design Reference:** phase2_test_design.md §4.4 (`TestMasterClient` production and test-only methods), §4.8 (`DiagnosticBundle` record types), §6.4 (state machine transition trace assertions), §6.7 (test API endpoint scenarios)

**Deliverables:**
- `Intent` and `IntentRepository : IIntentRepository` implementation: `CreateAsync`, `GetAsync`, `ListAsync` (filterable by state, agentId), `UpdateStateAsync` (appends a `HistoryEntry` per transition with `at`, `state`), `GetPendingForAgentAsync`; in-memory with snapshot integration (`MarkDirty()` on every state change)
- `POST /api/deploy`: accepts body `{"intentId":<guid>,"bundleId","version","target":{"type":"Agent","agentIds":[...]},"priority"}`; `target.type != "Agent"` → 400; creates one `Intent` per `agentId` in `Pending` state; calls `IIntentDispatcher.DispatchAsync` for each online agent (sends `ReceiveCommand(Stage)` immediately); returns 202 with array of `{intentId, agentId, state}` summaries
- `GET /api/intents` → 200 with `{"items":[...], "total":N}` list of `IntentSummary` records; optional query params `?state=&agentId=&bundleId=`
- `GET /api/intents/{intentId}` → 200 with `IntentDetail` (all fields plus `history[]` with `at`, `state` per transition entry); 404 if not found
- `DELETE /api/intents/{intentId}` → per §10.4: if `Pending` → set `Cancelled`, return 200; if `Executing` → set `Cancelled`, send `ReceiveCommand(Cancel)` to agent if online (or queue in replay if offline), return 200; if terminal state → 409 with "already in terminal state" detail
- `POST /api/intents/{intentId}/retry` → re-queue a `Failed` intent to `Pending` and dispatch; 409 if not in `Failed` state
- `GET /api/status` → 200 with `FleetSnapshot`: `{"agents":[{"agentId","presence","lastSeenAt","capabilities":[],"bundles":{"<bundleId>":{"state","version","progressPct"}}}]}`
- `GET /api/status/{agentId}` → 200 with single-agent view from `IFleetState`; 404 if unknown
- `GET /api/messages` → 200 with `{"items":[{"messageId","severity","title","detail","createdAt"}]}`; optional `?dismissed=false`
- `DELETE /api/messages/{messageId}` → 204 (dismiss); 404 if not found
- `IntentDispatcher : IIntentDispatcher` per phase2_design.md §11.5: looks up `ConnectionId` from `IFleetState`, calls `IHubContext<SyncHub>.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct)`, updates intent state to `Executing`; used by both `POST /api/deploy` and the `Register` replay path
- `SyncHub.AckCommand` full implementation: `Received` → `Executing`; `Complete` → `Complete`; `Failed` → `Failed` + operator message; `NotApplicable` → `Complete` (per phase2_design.md §11.2)
- Test-only endpoints (all gated by `TESTING_ENABLED`):
  - `GET /api/test/state/master` → 200 with `MasterStateDump`: full in-memory state dump (bundle registry, published versions, all intents with history, fleet view, messages queue)
  - `GET /api/test/diagnostic-bundle` → 200 with `DiagnosticBundle` (per phase2_test_design.md §4.8): `capturedAt`, `masterState`, `agentStates` (empty in Phase 2 — populated by test framework from agent-side calls), `intents` with trace entries, `caches` (empty array), `fleetSyncMode` (null), `recentWarnings`, `componentHealth`
  - `GET /api/test/trace/intent/{intentId}` → 200 with `IntentTrace`: `{"intentId","state","traceEntries":[{"at","kind","fromState","toState","agentId","detail"}]}`; entries ordered chronologically by `at`; 404 if not found

**Success Conditions:**
- `POST /api/deploy` with `target.type: "Agent"` and a valid `agentIds` list, `bundleId`, and `version` returns HTTP 202 with one intent summary per agent.
- `POST /api/deploy` with `target.type: "Fleet"` returns HTTP 400.
- For an online agent, within 1 s of `POST /api/deploy`, the master calls `Clients.Client(connectionId).SendAsync("ReceiveCommand", cmd)` where `cmd.Action == "Stage"` and `cmd.CommandId == intentId`.
- `GET /api/intents` returns the created intent(s) with `state: "Pending"` or `state: "Executing"`.
- `GET /api/intents/{intentId}` returns `state`, `agentId`, `bundleId`, `version`, and a `history` array with at least one entry `{at, state: "Pending"}`.
- After an agent acks `AckResult.Complete`, `GET /api/intents/{intentId}` returns `state: "Complete"`.
- `DELETE /api/intents/{intentId}` on a `Pending` intent returns HTTP 200; subsequent `GET` shows `state: "Cancelled"`.
- `GET /api/status` returns a JSON object with an `agents` array; each entry has `agentId`, `presence`, and `bundles` map.
- `GET /api/test/state/master` returns a JSON object with non-null `fleet`, `intents`, and `bundles` keys.
- `GET /api/test/diagnostic-bundle` returns HTTP 200; response deserializes to `DiagnosticBundle` with non-null `masterState` and non-null `agentStates` (empty array is acceptable), and `schemaVersion` field.
- `GET /api/test/trace/intent/{intentId}` for a completed intent returns at least two trace entries with monotonically non-decreasing `at` timestamps.
- All test-only `/api/test/*` endpoints return HTTP 404 in production builds (no `TESTING_ENABLED`).
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-005: Agent State Machine
**Goal:** Implement the `StateMachineRunner` with the full Phase 2 state machine — all transitions from `Unknown` through `Active` including `TransferFailed`/`VerificationFailed`/`ActivationFailed` sidelines — backed by the SQLite `agent.db` schema with WAL mode, startup reconciliation, per-transition persistence, idempotency on restart, and the agent's test-only state-inspection endpoints.

**Design Reference:** phase2_design.md §7.1 (state diagram), §7.2 (transition triggers table), §7.3 (persistence per transition: `BundleState` table updated on every transition; `ReportStatus` throttled to every 5 % or 2 s), §7.4 (idempotency on restart: per-state behaviour table), §6.3 (SQLite schema: `BundleState`, `InstalledVersion`, `PendingIntent`, `TransferJob`, `VerificationResult`, `FailedFile`, `ActivationHistory` tables; WAL mode; all indexes), §6.4 (agent startup reconciliation: filesystem vs table), §11.3 (StateMachineRunner sketch: Channel inbox, `HandleStageAsync` with retry loop, `HandleActivateAsync`, `HandleCancelAsync`, `HandleVerifyAsync`, backoff constants)

**Test Design Reference:** phase2_test_design.md §2.3 (state machine states and diagram), §6.4 (state machine transition scenarios), §4.5 (TestAgentClient state inspection methods)

**Deliverables:**
- `BundleState` enum with all Phase 2 values: `Unknown`, `Queued`, `Transferring`, `Transferred`, `Verifying`, `Staged`, `ReadyToActivate`, `Activating`, `Active`, `TransferFailed`, `VerificationFailed`, `ActivationFailed` (plus `NotApplicable`, `Corrupt`, `RollbackPending`, `RolledBack`, `AwaitingSafeWindow`, `ActivationPending` as valid enum members not reached in Phase 2)
- `StateMachineRunner` per phase2_design.md §11.3: `Channel.CreateUnbounded<Command>` inbox, `RunAsync(CancellationToken)` loop, `HandleAsync` dispatcher, idempotency check via `IAgentDb.IsCommandDoneAsync`
- `HandleStageAsync`: state sequence `Queued → Transferring → Transferred → Verifying → Staged → ReadyToActivate`; retry loop (max 3 attempts, backoffs: 1 s, 5 s, 30 s) on `TransferFailed`; auto-retry on `VerificationFailed` once (second failure is terminal)
- `HandleActivateAsync`: validates `BundleState == ReadyToActivate` before proceeding; `Activating → Active` on success; `Activating → ActivationFailed` on exception; no auto-retry in Phase 2
- `HandleCancelAsync`: aborts in-progress transfer if any; transitions to appropriate terminal or reset state
- `ReportStatus` throttle: tracks last-reported `progressPct` and last-reported time; skips hub call if less than 5 % change and less than 2 s since last report
- `agent.db` SQLite schema per phase2_design.md §6.3: all seven tables (`BundleState`, `InstalledVersion`, `PendingIntent`, `TransferJob`, `VerificationResult`, `FailedFile`, `ActivationHistory`) with all columns, primary keys, and indexes; schema created on first run; `PRAGMA journal_mode=WAL` applied on every connection open
- Startup reconciliation per phase2_design.md §6.4: (1) for each `InstalledVersion` row, verify `versions/{bundleId}/{version}/` directory exists on disk; (2) for each `versions/{bundleId}/{version}/` directory, ensure an `InstalledVersion` row exists; (3) reconcile `active/` junctions vs `BundleState.CurrentVersion`; discrepancies enqueued as `OperatorMessage` warnings on next master reconnect
- On restart, load all non-`Done` `PendingIntent` rows and re-enqueue to `StateMachineRunner` inbox; idempotency ensures no duplicate side effects
- `IAgentDb` interface: `GetBundleStateAsync`, `SetBundleStateAsync`, `RecordInstalledVersionAsync`, `UpsertPendingIntentAsync`, `IsCommandDoneAsync`, `MarkCommandDoneAsync`, `GetInstalledVersionsAsync`; all writes within SQLite transactions
- Agent test-only endpoints on `Testing.ListenPort` Kestrel listener (gated by `TESTING_ENABLED`):
  - `GET /api/test/state/agent` → 200 with `AgentStateDump`: all per-bundle states from `BundleState` table, all rows from `InstalledVersion` table, all non-Done `PendingIntent` rows
  - `GET /api/test/bundles/{bundleId}/state` → 200 with single `BundleStateSummary` from `BundleState` table; 404 if not found
  - `GET /api/test/installed-versions` → 200 with array of `InstalledVersion` rows
  - `GET /api/test/pending-commands` → 200 with array of non-Done `PendingIntent` rows
  - `POST /api/test/force-replay-commands` → 204; re-enqueues all non-Done `PendingIntent` rows to `StateMachineRunner`

**Success Conditions:**
- On receiving a `Stage` command for an unknown bundle, a `BundleState` row is inserted with `State = "Queued"` before any transfer begins; `UpdatedAt` is set to current UTC.
- State transitions in order for a successful Stage: `Queued → Transferring → Transferred → Verifying → Staged → ReadyToActivate`; each transition updates `BundleState.State` and `BundleState.UpdatedAt` in `agent.db` (verifiable by querying the SQLite file after the test).
- State transitions for a successful Activate: `ReadyToActivate → Activating → Active`; `BundleState.CurrentVersion` is set to the activated version; `ActivationHistory` table gains one row with `Result = "Success"`.
- `TransferFailed` is entered when the transfer engine returns `Success = false`; `BundleState` state is set to `TransferFailed`; after a backoff period the state returns to `Queued` automatically (first retry within 2 s, second within 6 s, third within 36 s of first failure); after 3 failures, `AckResult.Failed` is sent and no further retries occur.
- After agent restart with `BundleState.State = "Transferring"`, the runner re-reads the `PendingIntent` row and restarts the transfer from byte 0 (no resume).
- After agent restart with `BundleState.State = "ReadyToActivate"`, the state machine does not automatically activate; it awaits the next `Activate` command.
- A duplicate `CommandId` (command already in `Done` state in `PendingIntent`) results in `AckResult.Complete` sent immediately without re-executing any state transitions.
- `PRAGMA journal_mode` on `agent.db` returns `"wal"` (verifiable by direct SQLite query in tests).
- `GET /api/test/state/agent` returns a JSON object whose `bundleStates` array reflects the current `BundleState` table content.
- `GET /api/test/bundles/{bundleId}/state` returns the `state` and `currentVersion` fields matching the `BundleState` row.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-006: Stub Transfer Engine
**Goal:** Implement the `DirectHttpStubEngine` single-GET transfer engine, the `ITransferEngine` interface, and the master data-plane `/content/bundles/` route that serves bundle files directly from NAS; the agent uses this engine to download `manifest.json` then the bundle file during the `Transferring` state.

**Design Reference:** phase2_design.md §8.1 (stub semantics: single HTTP GET, no resume, no chunking), §8.2 (`ITransferEngine` interface, `TransferJob`, `TransferResult`, `TransferProgress` records), §8.3 (`DirectHttpStubEngine` implementation: streaming GET, progress reporting, exception → `TransferResult(false)`), §8.4 (data-plane URL resolution: master maps `/content/bundles/{bundleId}/{version}/{*path}` → NAS file, `enableRangeProcessing: true`, 404 if missing), §5.2 (full version-registration and content URL pattern)

**Test Design Reference:** phase2_test_design.md §2.1 (static file serving described), §2.2 (agent directory structure: `staging/{bundleId}/{version}/`, `versions/{bundleId}/{version}/`), §6.3 (basic deploy happy path — file SHA-256 assertions)

**Deliverables:**
- `ITransferEngine` interface in `SyncSystem.Agent` (or `SyncSystem.Contracts`): `string MethodId { get; }`, `Task<TransferResult> ExecuteAsync(TransferJob job, BundleManifest manifest, IProgress<TransferProgress> progress, CancellationToken ct)`
- `TransferJob`, `TransferResult`, `TransferProgress` records per phase2_design.md §8.2
- `DirectHttpStubEngine : ITransferEngine` per phase2_design.md §8.3: `MethodId = "DirectHttpStub"`; uses `HttpClient` with `HttpCompletionOption.ResponseHeadersRead`; streams response to `job.StagingPath` in 80 KB chunks; reports `TransferProgress` on every chunk; catches all exceptions and returns `TransferResult(false, 0, ex.Message)`; creates `StagingPath` parent directory if missing
- Manifest pre-fetch step before zip download: agent GETs `{SourceUrl.Replace("bundle.zip","manifest.json")}` (or the configured manifest URL), parses with Phase 1 `BundleManifestReader`, stores to `staging/{bundleId}/{version}/manifest.json`
- Post-download SHA-256 verification in `StateMachineRunner.HandleStageAsync`: for zip-variant, computes `SHA-256(staging/{id}/{v}/bundle.zip)` and compares to `manifest.archive.sha256`; mismatch → `VerificationFailed`; for raw-variant, computes `SHA-256` of the single downloaded file and compares to `manifest.groupHash`
- Master data-plane endpoint: `app.MapGet("/content/bundles/{bundleId}/{version}/{*path}", ...)` per phase2_design.md §8.4: resolves `{nasRoot}/bundles/{bundleId}/versions/{version}/{path}` via `INasPaths`; returns `Results.File(nasPath, "application/octet-stream", enableRangeProcessing: true)`; returns 404 if file not found on NAS; path must not contain `..` (returns 400)
- After successful transfer and move from `staging/` to `versions/`, staging directory is deleted (clean-up)

**Success Conditions:**
- `GET /content/bundles/{bundleId}/{version}/bundle.zip` on the master returns HTTP 200 with the NAS file contents; `Content-Length` header matches the actual file size.
- `GET /content/bundles/{bundleId}/{version}/manifest.json` returns HTTP 200 with the NAS manifest JSON.
- `GET /content/bundles/{id}/{v}/nonexistent.txt` returns HTTP 404.
- `GET /content/bundles/{id}/{v}/../../../etc/passwd` (or any path with `..`) returns HTTP 400.
- `DirectHttpStubEngine.MethodId` equals `"DirectHttpStub"`.
- After `ExecuteAsync` returns `Success = true`, `job.StagingPath` contains the complete file; SHA-256 of the file equals `manifest.archive.sha256` for the zip variant.
- `TransferProgress` events are reported: the first event has `BytesDownloaded > 0`; the last event has `BytesDownloaded == TransferResult.BytesTransferred`.
- When the master's `/content/` endpoint returns HTTP 500, `TransferResult.Success == false` and `ErrorDetail` is non-null and non-empty.
- After a completed Stage, `staging/{bundleId}/{version}/` no longer exists on disk; `versions/{bundleId}/{version}/bundle.zip` and `versions/{bundleId}/{version}/manifest.json` both exist.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-007: Atomic Activation
**Goal:** Implement the `IActivator` interface and `DirectorySwapActivator` that atomically repoints the `active/{bundleId}` NTFS junction to `versions/{bundleId}/{version}/` for zip-variant bundles (no extraction in Phase 2), and records every activation attempt in `ActivationHistory`.

**Design Reference:** phase2_design.md §7.2 (transition triggers: `ReadyToActivate → Activating → Active` on Activate command), §11.3 (HandleActivateAsync sketch: validates `BundleState == ReadyToActivate`, activates, sets `Active` or `ActivationFailed`), §11.4 (DirectorySwapActivator sketch: `JunctionWriter.RepointAsync` for the junction), §2.2 (agent directory layout: `active/{bundleId}` junction, `versions/{bundleId}/{version}/`), §6.3 (`ActivationHistory` table schema)

**Test Design Reference:** phase2_test_design.md §2.2 (agent directory structure with junction), §6.3 (basic deploy happy path — `FsAssertions.JunctionTargetEquals(junctionPath, versionDir)`), §11 (locked decisions: "Junction in Phase 2 points to the version directory containing `bundle.zip`; Phase 4 introduces extraction")

**Deliverables:**
- `IActivator` interface: `Task<ActivationResult> ActivateAsync(string bundleId, string version, CancellationToken ct)`
- `ActivationResult(bool Success, string? ErrorDetail)` record
- `DirectorySwapActivator : IActivator`: reads manifest from `versions/{bundleId}/{version}/manifest.json` to determine container kind; for `ContainerKind.Zip` and `ContainerKind.Raw` in Phase 2, target of junction is always `{DataRoot}/versions/{bundleId}/{version}/` (no extraction; per test design locked decision); calls `JunctionWriter.RepointAsync` to atomically update the NTFS junction at `{DataRoot}/active/{bundleId}`
- `JunctionWriter` static helper: `RepointAsync(string junctionPath, string newTarget)` — creates a new junction at a temp path under the same parent, then `Directory.Move` (atomic rename on NTFS) over the old junction path; creates `active/` parent directory if it does not exist; if the junction path does not yet exist, creates it directly
- `ActivationHistory` row written on every `ActivateAsync` call: `BundleId`, `FromVersion` (current `BundleState.CurrentVersion` before activation), `ToVersion`, `Result` (`"Success"` or `"Failed"`), `ActivatedAt` (from `TimeProvider`)
- On activation exception, `StateMachineRunner.HandleActivateAsync` catches the error, sets `BundleState = ActivationFailed`, writes `ActivationHistory` row with `Result = "Failed"`, sends `AckResult.Failed` to master; no automatic retry in Phase 2

**Success Conditions:**
- After `ActivateAsync` succeeds for a zip-variant bundle version `v1`, NTFS junction `{DataRoot}/active/{bundleId}` exists and its resolved target is `{DataRoot}/versions/{bundleId}/v1/` (verifiable via `FsAssertions.JunctionTargetEquals`).
- Reading `{DataRoot}/active/{bundleId}/bundle.zip` via `File.ReadAllBytes` returns the same bytes as `{DataRoot}/versions/{bundleId}/v1/bundle.zip` (junction resolved correctly by the file system).
- Activating a second version `v2` over an existing `v1` junction updates the junction to point to `versions/{bundleId}/v2/`; reading through `active/{bundleId}` subsequently returns files from `v2`.
- `ActivationHistory` table contains exactly one row per `ActivateAsync` call; `Result` is `"Success"` when activation completes without error and `"Failed"` when an exception is thrown.
- When `JunctionWriter.RepointAsync` throws, `BundleState` is set to `ActivationFailed`; the junction (if previously valid) is either in its old state or in the new state — never absent (atomic swap guarantee).
- `active/` parent directory is created if it does not exist; no `DirectoryNotFoundException` is thrown on first activation.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-008: Master In-Memory State with JSON Snapshots
**Goal:** Implement `StateSnapshotService` with debounced dirty-flag writes, atomic JSON snapshot serialization to `master-state.json`, `StartupRehydrationService` that hydrates all repositories from the snapshot on startup, graceful-shutdown final write, and the `POST /api/test/force-snapshot` test-only endpoint.

**Design Reference:** phase2_design.md §6.1 (snapshot schema: `schemaVersion`, `snapshotAt`, `bundles[]`, `publishedVersions[]`, `intents[]`, `messages[]`; atomic write via `.tmp` + `File.Move`; no agent fleet state in snapshot; snapshot triggers and debounce logic), §6.2 (master startup sequence: load snapshot → validate `schemaVersion` → hydrate services → start Kestrel), §1.4 (TimeProvider for timestamps; `Snapshot.IntervalSeconds` configurable — default 60 s production / 5 s tests; graceful shutdown writes final snapshot via `ApplicationStopping`)

**Test Design Reference:** phase2_test_design.md §6.5 (master snapshot persistence scenarios: file exists after interval, contains intents, force-snapshot mtime, schemaVersion check, graceful shutdown writes), §5.3 (cluster config tweaks: `SnapshotIntervalSeconds = 5` for snapshot persistence tests)

**Deliverables:**
- `StateSnapshotService : BackgroundService`: periodic loop sleeping `Snapshot.IntervalSeconds`; dirty-flag debounce: if `_dirty` flag set and last-dirty time > 1 s ago, write immediately rather than waiting for periodic tick (ensures critical events are captured within ~2 s); calls `ISnapshotWriter.FlushAsync()` on each write cycle; uses `TimeProvider` for current-time check
- `ISnapshotWriter`: `void MarkDirty()`, `Task FlushAsync(CancellationToken ct)` (serializes full state to `{Snapshot.Path}.tmp`, renames to `{Snapshot.Path}` with overwrite); `MarkDirty()` called by `BundleRegistry` on register/update/delete, `IPublishedVersionStore` on record, `IIntentRepository` on create and terminal state changes, `IOperatorMessageQueue` on enqueue
- `master-state.json` JSON schema per phase2_design.md §6.1: `schemaVersion: 1`, `snapshotAt` (UTC ISO-8601), `bundles[]`, `publishedVersions[]`, `intents[]` (each with `history[]`), `messages[]`; fleet/agent state is **not** included
- Atomic write: serialize to `{path}.tmp` first; then `File.Move(tmpPath, path, overwrite: true)`; intermediate state never partially overwriting the live snapshot
- `StartupRehydrationService : IHostedService`: executes before `StateSnapshotService` (registered first in DI); loads `master-state.json` if present; validates `schemaVersion == 1` (logs a fatal error and exits with non-zero code if `schemaVersion` is unrecognized); hydrates `IBundleRegistry`, `IPublishedVersionStore`, `IIntentRepository`, `IOperatorMessageQueue`; creates an empty state (no error) if file is absent
- Graceful shutdown via `IHostApplicationLifetime.ApplicationStopping` cancellation: `StateSnapshotService` calls `FlushAsync` synchronously when stopping so the final snapshot is written before the process exits
- `POST /api/test/force-snapshot`: calls `ISnapshotWriter.FlushAsync()` immediately; returns HTTP 204; gated by `TESTING_ENABLED`

**Success Conditions:**
- After `Snapshot.IntervalSeconds` elapses from startup, `master-state.json` exists at the configured absolute path and is valid JSON with `schemaVersion: 1`.
- `master-state.json` does not contain an `agents` key or any fleet/presence data (agent state is volatile and excluded from the snapshot per phase2_design.md §6.1).
- After registering a bundle and waiting up to `IntervalSeconds + 2 s`, `master-state.json` contains that bundle in `bundles[]` with all registered fields.
- After a completed intent, `master-state.json` contains that intent in `intents[]` with a `history[]` array reflecting its terminal state.
- `POST /api/test/force-snapshot` returns HTTP 204; the `master-state.json` file's `LastWriteTimeUtc` is within 1 s of the call.
- After a graceful master stop (`POST /api/test/shutdown`), `master-state.json` `LastWriteTimeUtc` is within 2 s of the stop time.
- After master restarts with an existing `master-state.json`, `GET /api/bundles` returns the previously registered bundles (rehydrated from snapshot, not empty).
- After master restarts with an existing `master-state.json`, `GET /api/intents` returns the previously created intents with their history preserved.
- If `master-state.json` is absent at startup, master starts cleanly with empty collections; no error or exception in startup logs.
- If `master-state.json` contains `schemaVersion: 99` (unknown), master logs a fatal error and exits with a non-zero exit code before accepting any connections.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-009: Operator Monitoring Page
**Goal:** Deliver the read-only operator monitoring page at `/` — a static HTML page with a JavaScript polling loop that refreshes fleet state, recent intents, and operator messages every 5 seconds from the master's REST API.

**Design Reference:** phase2_design.md §9.1 (full `index.html` and `app.js` listing: fleet table columns, intent table columns, message list, CSS state/presence classes, `setInterval(refresh, 5000)`, simultaneous `Promise.all` fetch of `/api/status`, `/api/intents?limit=50`, `/api/messages?dismissed=false&limit=20`)

**Test Design Reference:** phase2_test_design.md §6.3 (deploy happy path mentions fleet table visible in operator UI), §12.4 (acceptance tests for operator UI: 3 agents connected → table shows 3 Online rows; mid-transfer → bundle column shows `Transferring (NN%)`)

**Deliverables:**
- `wwwroot/index.html` per phase2_design.md §9.1: `<!doctype html>`, `<table id="fleet">` with `<thead>` columns `Agent`, `Presence`, `Last Seen`, `Bundles`; `<table id="intents">` with columns `Intent`, `Kind`, `Agent`, `Bundle`, `State`, `Progress`; `<ul id="messages">`; `<script src="app.js"></script>`; all CSS classes inline: `.state-Active`, `.state-Transferring`, `.state-TransferFailed`, `.state-VerificationFailed`, `.state-ActivationFailed`, `.presence-Online`, `.presence-Unreachable`
- `wwwroot/app.js` per phase2_design.md §9.1: `async function refresh()` fetching `Promise.all([/api/status, /api/intents?limit=50, /api/messages?dismissed=false&limit=20])`; renders fleet `tbody` using `status.agents` with per-bundle state spans including `progressPct`; renders intents `tbody`; renders messages `<ul>`; sets `#updated` text; `refresh()` called immediately on load; `setInterval(refresh, 5000)` for periodic refresh
- `app.UseDefaultFiles()` and `app.UseStaticFiles()` already wired in `Program.cs` (SYN-P2-001); this task populates the `wwwroot/` files

**Success Conditions:**
- `GET /` on the master returns HTTP 200 with `Content-Type: text/html`.
- The response body contains both `<table id="fleet">` and `<table id="intents">` elements.
- `GET /app.js` returns HTTP 200 with JavaScript content containing `setInterval(refresh, 5000)`.
- After a successful deploy that reaches `Active`, the fleet table rendered by the JS (parseable from `/api/status` JSON) would show the agent row with a span containing `class="state-Active"` and the bundle ID.
- The `app.js` `refresh` function calls exactly three `fetch` calls simultaneously via `Promise.all`: `/api/status`, `/api/intents?limit=50`, `/api/messages?dismissed=false&limit=20`.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-010: Test Framework Phase 2 Additions
**Goal:** Extend the Phase 1 test framework with all Phase 2 process-management and assertion infrastructure: `TestCluster` facade, `MasterProcess`, `AgentProcess`, `TestMasterClient`, `TestAgentClient`, topology builders, `EventuallyAsync` with diagnostic capture, `PreparedBundles`, stray-process cleanup for production processes, per-test failure artifact capture, and the Phase 2 CI/CD workflow file.

**Design Reference:** (n/a — test-framework task; references architecture §22 cross-cutting requirements for consistency)

**Test Design Reference:** phase2_test_design.md §1.1 (items 1–7: all Phase 2 framework deliverables), §3 (topology: §3.1 `Minimal`, §3.2 `MasterPlusAgents(n)`, §3.3 generated config schema for master and agent), §4.1 (`TestCluster` facade: `StartAsync` lifecycle steps, `DisposeAsync` lifecycle steps, `EventuallyAsync`, `CaptureDiagnosticBundleAsync`), §4.2 (`MasterProcess`: `StartAsync`, `StopAsync`, `Kill`, `RestartAsync`, `LogFilePath`, `IsRunning`), §4.3 (`AgentProcess`: same as master plus `AgentId`, `TestApiPort`, `TestApiBaseUrl`), §4.4 (`TestMasterClient`: production API methods, test-only API methods), §4.5 (`TestAgentClient`: all test-only methods; agent Kestrel listener compile gate), §4.6 (`TestClusterTopologyBuilder`: `Empty()`, `Minimal()`, `MasterPlusAgents(n)`, `TopologyBuilder` fluent API), §4.7 (`EventualAssertions.EventuallyAsync`: 30 s default timeout, 200 ms poll, `TestTimeoutException` with diagnostic bundle), §4.8 (`DiagnosticBundle` record hierarchy), §5.2 (`PreparedBundles` static class), §8 (logging/diagnostics: §8.1 per-process log paths, §8.2 test runner stdout banners, §8.3 failure capture directory layout), §9.1 (`.github/workflows/phase2-tests.yml`), §10 (implementation sequence), §11 (locked decisions)

**Deliverables:**
- `StrayProcessKiller.KillAllDotnet()` updated to also kill `SyncMaster` and `SyncAgent` process names in addition to the existing Phase 1 names (`dotnet`, `syncpub`, `FakeApp`)
- `TestClusterTopology` record and `TestClusterTopologyBuilder` static class per phase2_test_design.md §4.6: `Empty()`, `Minimal()` (1 master + 1 agent `SIM-01`), `MasterPlusAgents(n)` (1 master + n agents `SIM-01..SIM-NN`); `TopologyBuilder` fluent API with `WithMaster(port?)`, `WithAgent(agentId, segment?, testApiPort?)`, `Build()`; topology carries `SnapshotIntervalSeconds` property (default 5 for tests)
- `MasterProcess : IAsyncDisposable` per phase2_test_design.md §4.2: `StartAsync` launches `dotnet SyncMaster.dll` with generated `appsettings.json`, parses `LOG_FILE=` from first stdout line, polls `GET /api/test/health` until 200 (up to 15 s); `StopAsync` sends `POST /api/test/shutdown` and waits up to 5 s; `Kill` calls `Process.Kill()`; `RestartAsync` = `StopAsync` (or `Kill`) then `StartAsync`; properties `LogFilePath`, `ListenPort`, `BaseUrl`, `IsRunning`, `ProcessId`
- `AgentProcess : IAsyncDisposable` per phase2_test_design.md §4.3: same lifecycle as `MasterProcess` plus `AgentId`, `TestApiPort`, `TestApiBaseUrl`; startup health-check polls `GET {TestApiBaseUrl}/api/test/health` then waits for agent to appear `Online` in master's `GET /api/status` (up to 15 s total)
- `TestCluster : IAsyncDisposable` per phase2_test_design.md §4.1: `StartAsync` sequence: (1) `StrayProcessKiller.KillAllDotnet()`, (2) generate `runId`, create directory tree, allocate ports from pool starting at 9000, (3) write config files, (4) `TestClusterValidator.AssertOnlyMasterHasNasConfig(topology)` (throws `InvalidTopologyException` if any agent config has `Paths.NasRoot`), (5) launch master, (6) launch each agent; `DisposeAsync` sequence: (1) capture diagnostic bundle if test failed, (2) preserve artifacts, (3) graceful stop all agents then master, (4) force-kill any survivors, (5) delete `RunRoot` unless `KeepArtifacts`, (6) `StrayProcessKiller.KillAllDotnet()`; properties `Fs`, `Bundles`, `Publish`, `Master`, `Agents`, `MasterClient`, `RunId`, `Topology`; methods `Agent(agentId)`, `AgentClient(agentId)`, `EventuallyAsync(...)`, `CaptureDiagnosticBundleAsync()`
- `TestMasterClient` per phase2_test_design.md §4.4: all production methods (`DeployAsync`, `GetFleetAsync`, `GetIntentsAsync`, `GetIntentAsync`, `GetBundlesAsync`) and test-only methods (`GetTestStateAsync`, `GetDiagnosticBundleAsync`, `GetIntentTraceAsync`, `ForceSnapshotAsync`, `HealthAsync`); uses `HttpClient` with JSON deserialization to `SyncSystem.Contracts` records; logs each request/response to `ITestOutputHelper`
- `TestAgentClient` per phase2_test_design.md §4.5: all test-only methods (`GetStateAsync`, `GetBundleStateAsync(bundleId)`, `GetInstalledVersionsAsync`, `GetPendingCommandsAsync`, `ForceReplayCommandsAsync`, `HealthAsync`)
- `EventualAssertions.EventuallyAsync` per phase2_test_design.md §4.7: default timeout 30 s, poll interval 200 ms; on timeout throws `TestTimeoutException` with `description`, last condition return value, and captured `DiagnosticBundle`; `TestCluster.EventuallyAsync` pre-wires `onTimeoutCapture` to `CaptureDiagnosticBundleAsync`
- `DiagnosticBundle` and all nested record types per phase2_test_design.md §4.8 in `SyncSystem.Contracts`: `DiagnosticBundle`, `IntentWithTrace`, `TraceEntry`, `ComponentHealth`; `CapturedAt`, `MasterState`, `AgentStates`, `Intents`, `Caches` (empty list in Phase 2), `FleetSyncMode` (null in Phase 2), `RecentWarnings`, `ComponentHealth`
- `PreparedBundles` static class per phase2_test_design.md §5.2: `SingleSmallFileAsync(cluster, bundleId, version)`, `ThreeJsonFilesAsync(cluster, bundleId, version)` — each invokes `syncpub` via Phase 1 `PublishCli`, registers the bundle via `TestMasterClient`, and returns `PreparedBundle(BundleId, Version, GroupHash, Files, NasVersionDir)`
- Test config generation: `TestCluster.StartAsync` writes master `appsettings.json` and agent `agent.json` per §3.3 schemas; master config includes `Testing: { Enabled: true }` and `Snapshot: { IntervalSeconds: 5 }` (or topology-override value); agent config includes `Testing: { Enabled: true, ListenPort: <allocated> }`
- Failure artifact capture per phase2_test_design.md §8.3: on test failure, `TestCluster.DisposeAsync` writes `{TestRoot}/_artifacts/{testFullName}-{timestampUtc}/`: `diagnostic-bundle.json` (from `GET /api/test/diagnostic-bundle`), `failure-summary.json` (test name, exception, paths), `machines/master/current.log` (copy of master log), `machines/{agentId}/current.log` per agent
- Test runner stdout banners per phase2_test_design.md §8.2: `[setup] runId = ...`, `[setup] launched master (pid=...)`, `[setup] launched agent ... registered in ...s`, `[setup] cluster ready in ...s`; on failure: `[failure] test=...`, `[failure] artifacts: ...`
- `.github/workflows/phase2-tests.yml` per phase2_test_design.md §9.1: `runs-on: windows-latest`, `timeout-minutes: 15`, pre-job stray-process kill step, `.\scripts\run-tests.ps1 -Phase 1-2` step, upload `*.trx` always, upload `_artifacts/` on failure
- `scripts/run-tests.ps1` updated to accept `-Phase 2` and `-Phase 1-2` values, running `dotnet test --filter Phase=2` or `Phase=1|Phase=2` respectively

**Success Conditions:**
- `TestClusterTopologyBuilder.Minimal()` returns a topology with exactly 1 master config and 1 agent config with `AgentId == "SIM-01"`.
- `TestCluster.StartAsync(Minimal(), output)` completes within 30 s; both `MasterProcess.IsRunning` and `AgentProcess.IsRunning` are true; `cluster.MasterClient.HealthAsync()` returns true; `cluster.AgentClient("SIM-01").HealthAsync()` returns true.
- After `await cluster.DisposeAsync()`, no `SyncMaster` or `SyncAgent` processes remain running (verified by post-dispose process enumeration).
- `TestClusterTopologyBuilder.MasterPlusAgents(5)` starts a cluster with 5 agents; all 5 appear in `GET /api/status` as `Online` within 15 s.
- `TestCluster.EventuallyAsync(condition, timeout: 30s, description: "...")` throws `TestTimeoutException` with the description string when condition never returns true; the exception message includes the path to the captured `diagnostic-bundle.json`.
- `PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-A", "v1")` returns a `PreparedBundle` with `GroupHash` matching the SHA-256 of `bundle.zip` on NAS; a subsequent `GET /api/bundles/Cfg-A` returns the registered bundle.
- On a deliberately-failed test (via `Assert.True(false)`), `{TestRoot}/_artifacts/{testName}-{ts}/` is populated with `diagnostic-bundle.json` and `machines/master/current.log` before the test runner reports failure.
- `TestClusterValidator.AssertOnlyMasterHasNasConfig` throws `InvalidTopologyException` when an agent topology entry has a `Paths.NasRoot` key in its generated config.
- `scripts/run-tests.ps1 -Phase 2` exits 0 on a clean build with no test failures.
- `.github/workflows/phase2-tests.yml` is syntactically valid YAML and includes both a stray-process-kill step and the `.\scripts\run-tests.ps1 -Phase 1-2` invocation.
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

### SYN-P2-011: Phase 2 Integration Tests
**Goal:** Implement all Phase 2 integration test cases covering cluster startup/health, SignalR registration and presence, end-to-end deploy happy path, per-state-machine transition assertions, master snapshot persistence, restart resilience for both master and agent, test-API endpoint correctness, and diagnostic-bundle capture on failure.

**Design Reference:** phase2_design.md §12 (acceptance test inventory: §12.1 master unit tests, §12.2 agent unit tests, §12.3 end-to-end, §12.4 operator UI), §10.2 (agent disconnect mid-transfer reconnect flow), §10.3 (master restart mid-transfer flow)

**Test Design Reference:** phase2_test_design.md §6.1 (cluster startup and health scenarios), §6.2 (SignalR registration and presence scenarios), §6.3 (basic deploy happy path scenarios), §6.4 (state machine transition scenarios), §6.5 (master snapshot persistence scenarios), §6.6 (restart resilience scenarios), §6.7 (test API endpoint scenarios), §6.8 (diagnostic capture on failure scenarios), §7.1 (smoke test pattern), §7.2 (basic deploy pattern), §7.3 (multi-agent deploy pattern), §7.4 (master restart resilience pattern), §7.5 (agent crash recovery pattern)

**Deliverables:**
- All test methods decorated `[Trait("Phase", "2")]`; all in `SyncSystem.Tests.Integration` project
- **Cluster startup and health** (phase2_test_design.md §6.1): `Cluster_MinimalTopology_StartsAndStops` (master healthy, agent healthy, agent visible Online); `Cluster_FailsToStart_PortInUse` (StartAsync throws with diagnostic, no zombie processes); `Cluster_Dispose_LeavesNoZombieProcesses` (post-dispose process scan); `Cluster_MasterPlusAgents5_AllOnline` (all 5 agents Online within 10 s using 60 s eventual timeout)
- **SignalR registration and presence** (phase2_test_design.md §6.2): `Agent_RegistersOnStartup` (fleet shows correct `agentId`, `presence: "Online"`, recent `lastSeenAt`); `Agent_GracefulStop_BecomesUnreachable` (master shows `Unreachable` within 5 s); `Agent_Reconnects_AfterRestart` (master shows `Online` again; `agentId` unchanged); `Agent_HardKill_BecomesUnreachableWithinTimeout` (60 s eventual assertion); `MultipleAgents_RegisterSimultaneously` (all appear Online within 10 s)
- **Basic deploy happy path** (phase2_test_design.md §6.3, §7.2): `Deploy_SingleAgent_ReachesActive` (per §7.2 pattern: manifest correct, zip SHA-256 matches, junction points to correct version dir, files accessible through junction); `Deploy_ManifestDownloadedCorrectly` (agent manifest.json byte-for-byte matches NAS copy); `Deploy_BundleZipHashMatches` (agent's `bundle.zip` SHA-256 == `manifest.archive.sha256`); `Deploy_ActiveJunctionPointsToVersionDir` (`FsAssertions.JunctionTargetEquals`); `Deploy_FiveAgents_AllReachActive` (per §7.3 pattern: 60 s eventual timeout)
- **State machine transitions** (phase2_test_design.md §6.4): `StateMachine_KeyMilestonesInOrder` (intent trace contains `Queued`, `Transferring`, `Active` entries in chronological order; tolerates missing intermediate states); `StateMachine_TraceEntriesMonotonicallyNonDecreasing`; `StateMachine_TransferringObservable` (poll agent `/api/test/bundles/{id}/state` catches `Transferring` before `Active`); `StateMachine_SqliteBundleStateActive` (after deploy, `BundleState.State == "Active"` in agent's `agent.db`)
- **Master snapshot persistence** (phase2_test_design.md §6.5): `Snapshot_FileExistsAfterInterval` (with `SnapshotIntervalSeconds = 1` override); `Snapshot_ContainsIntentAfterDeploy`; `Snapshot_ForceSnapshotEndpoint_UpdatesMtime` (`POST /api/test/force-snapshot` → mtime within 1 s); `Snapshot_SchemaVersionIsOne`; `Snapshot_GracefulShutdown_WritesSnapshot` (`StopAsync` → mtime within 2 s)
- **Restart resilience** (phase2_test_design.md §6.6, §7.4, §7.5): `Master_Restart_PreservesCompletedDeployment` (per §7.4 pattern); `Master_CrashRestart_AgentReplaysState` (master `Kill` then restart; agent re-registers; intent eventually Complete); `Agent_GracefulRestart_BundleRemainsActive` (junction intact, no re-transfer); `Agent_HardCrash_MidTransfer_RecoversAfterRestart` (per §7.5 pattern: agent killed during `Transferring`; on restart transfer restarts from byte 0; eventually reaches `Active`)
- **Test API endpoints** (phase2_test_design.md §6.7): `TestApi_MasterState_ReturnsFullState` (fleet, intents, bundles all present); `TestApi_AgentState_ReturnsPerBundleStates`; `TestApi_DiagnosticBundle_AllSectionsPopulated` (round-trip deserialization); `TestApi_IntentTrace_MultipleEntriesChronological`; `TestApi_Health_Returns200_BothProcesses`
- **Diagnostic capture on failure** (phase2_test_design.md §6.8): `DiagnosticCapture_IntentionalTimeout_ArtifactsPresent` (use `EventuallyAsync` with 1 s timeout on never-true condition; verify `_artifacts/{name}/diagnostic-bundle.json` exists and is parseable); `DiagnosticCapture_BundleJsonParseable`; `DiagnosticCapture_FailureSummaryPresent`
- Each test uses `TestCluster` via `await using var cluster = await TestCluster.StartAsync(...)` and `PreparedBundles.*` for bundle setup; no `Task.Delay`-based waits — only `EventuallyAsync` conditions

**Success Conditions:**
- `dotnet test --filter Phase=2` selects all tests from this task and zero tests from Phase 1 or other phases.
- Every scenario in phase2_test_design.md §6.1–§6.8 has at least one corresponding `[Fact]` or `[Theory]` method.
- `Deploy_SingleAgent_ReachesActive`: agent's local `active/{bundleId}` junction resolves to `versions/{bundleId}/v1/`; reading `active/{bundleId}/bundle.zip` returns bytes with SHA-256 matching `PreparedBundle.GroupHash`.
- `Deploy_FiveAgents_AllReachActive`: all 5 agents show `state: "Active"` for the deployed bundle within 60 s using `EventuallyAsync`.
- `StateMachine_KeyMilestonesInOrder`: `GET /api/test/trace/intent/{id}` for a completed intent contains trace entries with `kind: "StateTransition"` where a `Queued` entry precedes a `Transferring` entry which precedes an `Active` entry by timestamp.
- `Agent_HardCrash_MidTransfer_RecoversAfterRestart`: agent is killed after `EventuallyAsync` confirms `Transferring` state; after `StartAsync`, agent eventually reaches `Active`; the test does NOT assert "no bytes re-downloaded" (that property belongs to Phase 4).
- `Master_Restart_PreservesCompletedDeployment`: after `ForceSnapshotAsync` + `Master.RestartAsync`, agent re-registers and `GET /api/intents/{id}` returns `state: "Complete"`; no second intent is created.
- `DiagnosticCapture_IntentionalTimeout_ArtifactsPresent`: after `TestTimeoutException` is caught (or expected via `Assert.ThrowsAsync`), `Path.Combine(TestRoot, "_artifacts", ...)` directory exists and contains `diagnostic-bundle.json`; the file deserializes to `DiagnosticBundle` without error.
- Phase 1 tests continue to pass: `dotnet test --filter Phase=1` exits 0 (no regression from new framework code).
- All Phase 2 integration tests pass: `dotnet test --filter Phase=2` exits 0 across 10 consecutive runs.

---

## Phase 3: Site Configuration, Identity Mapping, Group Membership
**Design:** [phase3_design.md](phase3_design.md)
**Test Design:** [phase3_test_design.md](phase3_test_design.md)

---

### SYN-P3-001: Site-Config Schema and Loading
**Goal:** Implement the `SiteConfig` JSON schema, deserialization, all validation rules, `ISiteConfigStore`/`SiteConfigStore`, and the `POST /api/config/reload` and `GET /api/config` REST endpoints; master reads the config at startup and reloads atomically on demand, leaving the old config in effect on any failure.

**Design Reference:** phase3_design.md §2.1 (file location, format, path override via `appsettings.json` `Paths.SiteConfigPath`), §2.2 (full schema), §2.3 (field reference for all top-level objects), §2.4 (validation rules table), §2.6 (bootstrap behaviour when file missing), §2.7 (reload flow: parse → validate → ensured → swap → push → 200 diff), §6 (REST endpoints `POST /api/config/reload`, `GET /api/config`), §7.1 (snapshot `schemaVersion` bump to 2 and migration from v1), §7.2 (agent `agent.json` reduced to four fields)

**Test Design Reference:** phase3_test_design.md §2.1 (test-facing schema shape), §6.1 (site config loading scenarios), §7.5 (invalid config rejection assertion pattern using `ClusterStartupException`)

**Deliverables:**
- `SiteConfig`, `SiteConfigTopology`, `SiteConfigAgent`, `SiteConfigSegment`, `SiteConfigMaster`, `SiteConfigNas`, `BundleEnsuredEntry`, `CategoryDefault`, `SiteConfigOperational` records in `SyncSystem.Contracts` with all fields from phase3_design.md §2.2; `AgentSlice.Empty(agentId, configVersion)` factory for agents absent from topology
- `SiteConfigValidator.Validate(SiteConfig)` implementing every rule from phase3_design.md §2.4: `schemaVersion == 1`; unique `agentId` values; unique `logicalNodeId` values across all agents; every `agents[].segmentId` references a declared segment; every `segments[].relayAgentId` references an existing `agentId` with `isRelay: true`; exactly one agent with `isMaster: true` and that agent's `agentId` matches `topology.master.agentId`; `bundles.ensured[].bundleId` passes filename safety rules (per phase1_design.md §2.6); valid `categoryDefaults` keys; duration string parsing (`"24h"`, `"1h"`, `"30m"`); size string parsing (`"64MB"`, `"1GB"`); all violations collected in a single pass (no early exit)
- `SiteConfigSerializer.Deserialize(byte[])` and `SiteConfigSerializer.Serialize(SiteConfig)` — UTF-8, no BOM; returns structured error (line/column) on malformed JSON
- `ISiteConfigStore` interface: `SiteConfig Current { get; }`, `AgentSlice ComputeSlice(string agentId)`, `Task<ReloadResult> ReloadAsync(CancellationToken)`, `event EventHandler<ConfigChangedEventArgs>? Changed`
- `SiteConfigStore : ISiteConfigStore` per phase3_design.md §10.1: reads from configured path via `appsettings.json` `Paths.SiteConfigPath`; returns `ReloadResult` with `isEmpty: true` and does not fail if file missing; on load failure writes structured error; atomically swaps `_current` under `_swapLock`; fires `Changed` after swap; writes non-blocking warnings to `IOperatorMessageQueue` for connected agents absent from topology and for capabilities referenced by bundle registry but absent from all topology agents
- Master startup: reads `site-config.json` — fails with structured error and non-zero exit code if file present but invalid; starts cleanly with empty topology if file absent (logs warning `"No site config loaded; topology features disabled."`)
- `POST /api/config/reload` endpoint: runs parse → validate → `ApplyEnsuredAsync` → atomic swap; returns HTTP 200 with diff summary (count of agents whose slices changed, list of newly auto-registered bundle IDs) or HTTP 400 with list of validation errors; old config remains in effect on validation or ensured-apply failure
- `GET /api/config` endpoint: returns `{ "configVersion", "loadedFrom", "config": { /* full SiteConfig */ } }`
- `master-state.json` schema bumped to `schemaVersion: 2`; migration from `schemaVersion: 1`: treats absent `membership` field as empty, rewrites as v2 at next snapshot
- Agent `agent.json` reduced to four fields: `AgentId`, `MasterUrl`, `DataRoot`, `AppDataRoot` per phase3_design.md §7.2

**Success Conditions:**
- Master starts with a valid `site-config.json`; `GET /api/config` returns HTTP 200 with `config.topology.agents` matching the file content, a non-empty ISO-8601 `configVersion`, and `loadedFrom` equal to the configured path.
- Master starts without a `site-config.json`; `GET /api/config` returns HTTP 200 with `config.topology.agents: []`; operator message queue contains a warning `"No site config loaded; topology features disabled."`.
- `POST /api/config/reload` with a valid updated file returns HTTP 200; body contains a diff summary; subsequent `GET /api/config` returns the new content.
- `POST /api/config/reload` with `schemaVersion: 99` returns HTTP 400; body names `"Unsupported schemaVersion"`; subsequent `GET /api/config` still returns the previously loaded config unchanged.
- `POST /api/config/reload` with duplicate `agentId` values returns HTTP 400; body names the duplicate IDs.
- `POST /api/config/reload` with the same `logicalNodeId` declared on two different agents returns HTTP 400; body names the conflicting ID and both agents hosting it.
- `POST /api/config/reload` where `segments[].relayAgentId` references an agent without `isRelay: true` returns HTTP 400.
- Master startup fails with a non-zero exit code and structured error output (including line/column) when `site-config.json` is present but contains malformed JSON.
- `SiteConfigValidator.Validate` returns `IsValid: false` for each of the rule violations listed in phase3_design.md §2.4; all violations from a single invalid document are reported in one call.
- `master-state.json` written after a Phase 3 upgrade contains `schemaVersion: 2`; a master that loads a `schemaVersion: 1` snapshot treats `membership` as empty and rewrites the file as `schemaVersion: 2` on next snapshot.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-002: Per-Agent Slice Computation and ConfigUpdate Push
**Goal:** Implement `AgentSlice` computation from `SiteConfig`, include the slice in `RegisterResponse`, push `ConfigUpdate` SignalR messages to only the affected agents when config reloads, and persist the slice on the agent in `agent-config-cache.json` and the `AgentSlice` SQLite row for restart resilience.

**Design Reference:** phase3_design.md §2.8 (full slice schema with all fields and field semantics), §2.9 (agent slice caching: path `{DataRoot}/agent-config-cache.json`, atomic write via `.tmp` + rename, read on startup before connecting), §5.1 (`ConfigUpdate` SignalR method, `ConfigUpdateMessage` record, `StatusReport.AppliedConfigVersion` new field), §5.2 (`RegisterResponse` updated with `Slice` field), §10.1 (`SiteConfigStore.ComputeSlice` implementation), §10.4 (`ConfigPushService` subscribing to `ISiteConfigStore.Changed`), §10.5 (`AgentSliceManager` implementation), §10.6 (agent `HubProxy.ConfigUpdate` handler)

**Test Design Reference:** phase3_test_design.md §2.3 (per-agent slice test schema), §4.3 (`TestAgentClient.GetSliceAsync`), §4.5 (`CapturedConfigUpdates`), §6.2 (slice push on register scenarios), §6.3 (slice push on config reload scenarios), §8.2 (`configUpdatesReceived` counter on `/api/test/state/agent`)

**Deliverables:**
- `AgentSlice` record in `SyncSystem.Contracts`: `AgentId`, `SegmentId`, `IsRelay`, `IsMaster`, `Capabilities`, `LogicalNodeIds`, `DataSource` (`Kind: string`, `Url: string`), `CategoryDefaults`, `EnsuredBundles` (list of `EnsuredBundleHint(BundleId, DataCategory)`), `AppSettings`, `ConfigVersion`
- `SiteConfigStore.ComputeSlice(string agentId)`: reads `Current`; returns `AgentSlice.Empty(agentId, configVersion)` if agent not in topology; sets `DataSource.Kind = "Master"`, `DataSource.Url = topology.master.dataPlaneUrl`; includes `CategoryDefaults` and `EnsuredBundles` hints from config; sets `ConfigVersion` to the config's loaded timestamp
- `SiteConfigDiff` computation inside `ReloadAsync`: compares the serialized slice for each agent before and after swap; `AgentsWithChangedSlices` contains only agents whose slice content actually changed; an identical reload produces an empty diff
- `ConfigPushService : BackgroundService` per phase3_design.md §10.4: subscribes to `ISiteConfigStore.Changed`; for each `agentId` in `diff.AgentsWithChangedSlices`, retrieves SignalR connection ID from `IFleetState`; if online, sends `ConfigUpdate(ConfigUpdateMessage(slice, configVersion.ToString("O")))` via `IHubContext<SyncHub>`; silently skips offline agents (they receive the updated slice in their next `RegisterResponse`)
- `RegisterResponse` record gains `AgentSlice Slice` field; `SyncHub.Register` calls `_config.ComputeSlice(req.AgentId)` and includes the result in the response
- Agent `HubProxy`: adds `_conn.On<ConfigUpdateMessage>("ConfigUpdate", ...)` handler that calls `_sliceManager.ApplyAsync(msg.Slice)` per phase3_design.md §10.6
- `AgentSliceManager` per phase3_design.md §10.5: `LoadFromCache()` reads `agent-config-cache.json` at agent startup (tolerates missing file with a log warning and returns empty slice); `ApplyAsync(AgentSlice)` writes atomically via `.tmp` + `File.Move` and upserts the single-row `AgentSlice` table in `agent.db`
- `StatusReport` record gains `string? AppliedConfigVersion` field; agent sets it to `AgentSliceManager.Current.ConfigVersion` on every `ReportStatus` call
- Agent test API `/api/test/state/agent` response extended: gains `slice` (current `AgentSlice`), `configUpdatesReceived` (int counter, increments on each received `ConfigUpdate`), `lastConfigUpdateAt` (nullable ISO-8601 timestamp)
- Agent test API `/api/test/state/agent/slice` sub-endpoint: returns current `AgentSlice` directly (used by `TestAgentClient.GetSliceAsync`)

**Success Conditions:**
- When an agent registers, the `RegisterResponse` contains a `Slice` object where `slice.agentId` equals the registering agent's ID; `slice.segmentId`, `slice.logicalNodeIds`, `slice.capabilities`, and `slice.isRelay` all match the `site-config.json` declaration for that agent.
- `slice.dataSource.kind` equals `"Master"` for all agents in Phase 3; `slice.dataSource.url` equals `topology.master.dataPlaneUrl` from the loaded site config.
- `slice.configVersion` is a non-empty ISO-8601 string equal to the value returned in `GET /api/config`.
- After the agent processes `RegisterResponse`, `GET {agentTestApi}/api/test/state/agent/slice` returns a JSON object whose fields match the slice delivered in the response.
- `agent-config-cache.json` exists at `{DataRoot}/agent-config-cache.json` after the agent processes its first `RegisterResponse`; the file deserializes to `AgentSlice` without error.
- On a reload that changes only `SIM-01`'s `logicalNodeIds`: `SIM-01`'s `configUpdatesReceived` counter increments by exactly 1; `SIM-02`'s `configUpdatesReceived` does not change (verified with a 1-second settling wait).
- A no-op reload (identical config bytes) sends zero `ConfigUpdate` SignalR messages to any agent.
- `ReportStatus` calls from the agent after applying a slice include `appliedConfigVersion` equal to the most recently received `slice.configVersion`; master's `GET /api/status/{agentId}` reflects this in the `appliedConfigVersion` field.
- After agent restart with the master briefly unavailable, `GET {agentTestApi}/api/test/state/agent/slice` returns the cached slice before the agent has reconnected; `configVersion` in the response matches the last slice applied before the restart.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-003: Two-Tier Identity Mapping
**Goal:** Implement `IIdentityResolver` with `logicalNodeId → agentId` lookup and target resolution, rebuild the inverse map on every config reload, extend fleet status responses to include `logicalNodeIds`/`capabilities`/`segmentId`/`currentGroupId`/`appliedConfigVersion`, and extend `POST /api/membership` to accept `logicalNodeId` as an alternative identifier.

**Design Reference:** phase3_design.md §3.1 (identity model: `agentId` is machine identity, `logicalNodeId` is app-level integer), §3.2 (resolution rules: one LN per agent, multiple LNs per agent valid, zero LNs valid, globally unique), §3.3 (API resolution: `POST /api/deploy` with `target.type: "LogicalNode"`, `POST /api/membership` by `logicalNodeId`, status response fields), §10.2 (`IIdentityResolver` and `IdentityResolver` implementation sketch)

**Test Design Reference:** phase3_test_design.md §2.2 (two-tier identity model under test), §3.1 (`TopologyBuilder.WithAgent` `logicalNodes` parameter), §3.2 (`MultiLogicalNode` template), §6.4 (identity resolution scenarios), §7.4 (identity resolution assertion pattern with full code)

**Deliverables:**
- `IIdentityResolver` interface: `string? ResolveAgentId(int logicalNodeId)`, `IReadOnlyList<int> GetLogicalNodes(string agentId)`, `AgentResolutionResult ResolveTarget(DeployTarget target)`
- `IdentityResolver : IIdentityResolver` per phase3_design.md §10.2: rebuilds `logicalNodeId → agentId` inverse map whenever `ISiteConfigStore.Current` is read (or lazily cached and invalidated on `ISiteConfigStore.Changed`); `ResolveAgentId` returns null for unknown IDs; `GetLogicalNodes` returns empty list for unknown `agentId`; deduplicates agent IDs when multiple logical node IDs map to the same agent
- `AgentResolutionResult` with cases: `Success(IReadOnlySet<string> agentIds)`, `NotFound(string detail)`, `BadRequest(string detail)`, `EmptySet` (Group/Capability matching zero agents — valid, not an error)
- `IdentityResolver.ResolveTarget` per phase3_design.md §8 resolution table (all five target types — see SYN-P3-004 for full wiring); for `LogicalNode`: maps each ID, deduplicates, returns `NotFound` listing all unknown IDs if any fail
- `GET /api/status` and `GET /api/status/{agentId}` agent objects extended with: `logicalNodeIds: int[]`, `capabilities: string[]`, `segmentId: string?`, `currentGroupId: string?`, `appliedConfigVersion: string?`; agents absent from site config show `logicalNodeIds: []`, `capabilities: []`, `segmentId: null`
- `POST /api/membership` body extended: accepts `logicalNodeId: int?` as alternative to `agentId`; master resolves via `IIdentityResolver.ResolveAgentId`; returns HTTP 404 if unknown; returns HTTP 400 if both `agentId` and `logicalNodeId` provided (even if consistent); membership always stored keyed by `agentId`
- `POST /api/deploy` body for `target.type: "LogicalNode"`: `{ "logicalNodeIds": int[] }`; sub-intent body gains `appliesToLogicalNodes: int[]` traceability field; HTTP 404 on any unknown ID with zero intents created

**Success Conditions:**
- `IIdentityResolver.ResolveAgentId(42)` returns `"SIM-01"` when topology declares `SIM-01.logicalNodeIds = [42, 43]`.
- `IIdentityResolver.GetLogicalNodes("SIM-01")` returns `[42, 43]` for that agent.
- `IIdentityResolver.ResolveAgentId(999)` returns null for an undeclared logical node ID.
- `POST /api/deploy` with `target: { "type": "LogicalNode", "logicalNodeIds": [42, 43] }` where both belong to `SIM-01` creates exactly one sub-intent for `SIM-01`; `GET /api/intents/{id}` shows `appliesToLogicalNodes: [42, 43]`.
- `POST /api/deploy` with `target: { "type": "LogicalNode", "logicalNodeIds": [42, 999] }` returns HTTP 404; body names `999` as unknown; no intents are created.
- `POST /api/membership { "logicalNodeId": 42, "groupId": "session-A" }` succeeds; response body `agentId` equals `"SIM-01"`; `GET /api/membership/agents?groupId=session-A` returns `["SIM-01"]`.
- `POST /api/membership { "agentId": "SIM-01", "logicalNodeId": 42, "groupId": "session-A" }` (both identifiers provided) returns HTTP 400.
- `GET /api/status` response objects include `logicalNodeIds`, `capabilities`, and `segmentId` matching the site config declaration; agents not present in topology show empty arrays and null segment.
- After a config reload that reassigns `logicalNodeId: 42` from `SIM-01` to `SIM-03`, `IIdentityResolver.ResolveAgentId(42)` returns `"SIM-03"`.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-004: Extended Deploy Targeting
**Goal:** Implement all five `target.type` variants (`Fleet`, `Agent`, `LogicalNode`, `Group`, `Capability`) in `POST /api/deploy` via `IIdentityResolver.ResolveTarget`; wire resolution into sub-intent creation with traceability fields; return HTTP 202 with `intentCount: 0` (not an error) for Group/Capability resolving to an empty agent set.

**Design Reference:** phase3_design.md §8 (targeting resolution table for all five types with exact inclusion/exclusion rules), §2.5 (bundle scope evaluation), §3.3 (`LogicalNode` resolution and deduplication), §6 (`POST /api/deploy` extended target types and response shape), §10.2 (`IdentityResolver.ResolveTarget` implementation)

**Test Design Reference:** phase3_test_design.md §6.7 (Fleet vs Capability vs Group scope scenarios), §6.9 (multi-logical-node-per-agent scenarios)

**Deliverables:**
- `DeployTarget` record with discriminating `Type` string and type-specific fields: `AgentIds: string[]?` (for `Agent`), `LogicalNodeIds: int[]?` (for `LogicalNode`), `GroupId: string?` (for `Group`), `CapabilityFilter: string?` (for `Capability`); `Fleet` requires no additional fields
- `IdentityResolver.ResolveTarget` per phase3_design.md §10.2 and §8:
  - `Fleet`: all agents in `topology.agents[]` where `!isMaster && !isRelay`
  - `Agent`: validates each `agentId` exists in topology or is a currently-connected unassigned agent; `NotFound` listing all unknown IDs if any fail
  - `LogicalNode`: maps each ID via `ResolveAgentId`, deduplicates; `NotFound` listing all unknown IDs if any fail; atomic (all-or-nothing)
  - `Group`: all agents in `IFleetState.GetAgentsInGroup(groupId)`; zero matches → `EmptySet` (not error)
  - `Capability`: all agents in topology where `capabilities.Contains(capabilityFilter)`; zero matches → `EmptySet` (not error)
- `POST /api/deploy` handler updated: calls `IIdentityResolver.ResolveTarget`; on `NotFound` returns HTTP 404 with detail; on `BadRequest` returns HTTP 400 with detail; on `EmptySet` or `Success` with zero agents returns HTTP 202 `{ "intentCount": 0, "agentIds": [], "message": "No agents matched the target" }`; on `Success` with N agents creates N sub-intents and returns HTTP 202 `{ "intentCount": N, "agentIds": [...] }`
- Sub-intent traceability fields: `appliesToLogicalNodes: int[]?` (for `LogicalNode`), `appliesToGroup: string?` (for `Group`), `appliesToCapability: string?` (for `Capability`); populated on each created sub-intent
- `GET /api/intents/{id}` response extended: includes `target` object (as submitted) and `resolvedAgentIds: string[]`

**Success Conditions:**
- `POST /api/deploy` with `target.type: "Fleet"` on a topology of 3 sim agents + 1 relay + 1 master creates exactly 3 sub-intents (master and relay excluded by `!isMaster && !isRelay`); all 3 agents eventually reach `Active`.
- `POST /api/deploy` with `target.type: "Capability"` and `capabilityFilter: "trainer"` where only `SIM-01` declares `"trainer"` creates exactly 1 intent for `SIM-01`; `SIM-02` receives no Stage command.
- `POST /api/deploy` with `target.type: "Capability"` and `capabilityFilter: "nonexistent"` returns HTTP 202 with `intentCount: 0`; the intent registry count is unchanged after the call.
- `POST /api/deploy` with `target.type: "Group"` and `groupId: "session-A"` where 2 agents are in that group creates exactly 2 intents; both agents eventually reach `Active`.
- `POST /api/deploy` with `target.type: "Group"` targeting a group with no members returns HTTP 202 with `intentCount: 0`.
- `POST /api/deploy` with `target.type: "Agent"` and an offline agent creates one intent; that intent is dispatched when the agent reconnects.
- `POST /api/deploy` with `target.type: "LogicalNode"` where 2 of 3 supplied IDs are unknown returns HTTP 404; body names both unknown IDs; zero intents are created.
- `POST /api/deploy` with `target.type: "LogicalNode"` targeting logical nodes `42` and `43` (both on `SIM-01`) creates exactly one intent for `SIM-01`; `GET /api/intents/{id}` shows `appliesToLogicalNodes: [42, 43]`.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-005: Group Membership
**Goal:** Implement `MembershipService` with `POST /api/membership` (set/clear), `GET /api/membership/agents` (list by group), `GET /api/groups` (all populated groups), per-agent `currentGroupId` in `IFleetState`, membership in the `master-state.json` snapshot, and the auto-deploy trigger for Group-scoped bundles on group join.

**Design Reference:** phase3_design.md §4.1 (membership model: nullable `currentGroupId` per agent, in-memory, snapshotted), §4.2 (`POST /api/membership` body/response/errors: 404 unknown agent, 400 inconsistent identifiers, 409 already in group), §4.2.1 (`GET /api/membership/agents?groupId=...`), §4.3 (auto-deploy logic on group join), §4.4 (conflict policy: per-agent lock, first-wins), §6 (`GET /api/groups` response shape), §7.1 (snapshot `membership[]` field with `since` timestamp), §10.3 (`MembershipService` implementation sketch)

**Test Design Reference:** phase3_test_design.md §4.2 (`TestMasterClient.SetMembershipAsync`, `GetMembershipForGroupAsync`), §6.5 (group membership scenarios), §6.6 (auto-deploy on group join scenarios), §7.3 (auto-deploy on join assertion pattern with full code)

**Deliverables:**
- `IFleetState` extended: `void SetCurrentGroup(string agentId, string? groupId)`, `string? GetCurrentGroup(string agentId)`, `IReadOnlyList<string> GetAgentsInGroup(string groupId)`, `IReadOnlyList<(string AgentId, string? GroupId)> GetAllMemberships()`; per-agent lock (`SemaphoreSlim`) serializes concurrent membership changes for the same agent
- `MembershipService` per phase3_design.md §10.3: resolves `logicalNodeId → agentId` via `IIdentityResolver` when needed; acquires per-agent lock; throws `ConflictException` (→ HTTP 409) if agent is already in a different non-null group and new `groupId` is also non-null; calls `IFleetState.SetCurrentGroup`; invokes auto-deploy logic; calls `ISnapshotWriter.MarkDirty()`; returns `MembershipResult(agentId, previousGroupId, currentGroupId, triggeredIntentIds)`
- Auto-deploy logic (phase3_design.md §4.3): for each bundle in registry where `defaultScope.type == "Group"` and `defaultScope.groupId == newGroupId`: get `latestPublishedVersion`; skip if null; skip if `agent.activeVersionOf(bundle) == latest`; else create `Intent(Deploy, agentId, bundleId, latestVersion, appliesToGroup: groupId)` via `IIntentDispatcher`; collect intent IDs
- `POST /api/membership` endpoint: HTTP 200 `{ "agentId", "previousGroupId", "currentGroupId", "triggeredIntents": ["..."] }`; HTTP 404 for unknown agent/LN; HTTP 400 for both identifiers provided; HTTP 409 for already-in-group with body naming the current group
- `GET /api/membership/agents?groupId=...`: HTTP 200 `{ "groupId", "agents": [...] }` — agents ordered by `agentId` ascending; empty `agents: []` for unknown or empty group (not 404); HTTP 400 if `groupId` param absent or empty string
- `GET /api/groups`: HTTP 200 `{ "groups": [{ "groupId", "memberAgents": [{ "agentId", "logicalNodeIds" }] }] }` — only groups with at least one member listed; `logicalNodeIds` populated from `IIdentityResolver.GetLogicalNodes`
- Snapshot `membership[]` array: `{ "agentId", "currentGroupId", "since" }` per entry; `since` is UTC timestamp of the `SetMembership` call; rehydrated from snapshot on master restart
- `TestMasterClient.SetMembershipAsync(SetMembershipRequest)` wrapping `POST /api/membership`; `TestMasterClient.GetMembershipForGroupAsync(string groupId)` wrapping `GET /api/membership/agents`
- `SetMembershipRequest(string? AgentId, int? LogicalNodeId, string? GroupId)` and `SetMembershipResponse(string AgentId, string? PreviousGroupId, string? CurrentGroupId, IReadOnlyList<string> TriggeredIntents)` records in `SyncSystem.Contracts`

**Success Conditions:**
- `POST /api/membership { "agentId": "SIM-01", "groupId": "session-A" }` returns HTTP 200; `GET /api/membership/agents?groupId=session-A` immediately returns `{ "agents": ["SIM-01"] }`.
- `POST /api/membership { "agentId": "SIM-01", "groupId": null }` returns HTTP 200 with `currentGroupId: null`; subsequent `GET /api/membership/agents?groupId=session-A` returns `{ "agents": [] }`.
- `POST /api/membership` for an unknown `agentId` returns HTTP 404; no state change.
- `POST /api/membership` for an agent already in `session-A` with `groupId: "session-B"` returns HTTP 409; body names `session-A` as the current group.
- `GET /api/membership/agents` without a `groupId` query parameter returns HTTP 400.
- `GET /api/membership/agents?groupId=no-such-group` returns HTTP 200 with `{ "agents": [] }`.
- After master restart (with prior `ForceSnapshot`), `GET /api/membership/agents?groupId=session-A` returns the same agent list as before restart.
- Auto-deploy: when `SIM-01` joins group `session-A` and a Group-scoped bundle for `session-A` has a published version, `POST /api/membership` response includes the auto-deploy intent ID in `triggeredIntents`; agent eventually reaches `Active` for that bundle.
- Auto-deploy idempotency: if the agent already has the bundle `Active` at `latestVersion` before joining, `triggeredIntents` is empty for that bundle.
- Concurrent `POST /api/membership` for two different agents both succeed; final state consistent for each agent independently.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-006: `bundles.ensured` Mechanism
**Goal:** Implement `bundles.ensured[]` processing on every successful config reload — auto-register absent bundles, warn on shape mismatch without modifying the existing registration, leave identical registrations untouched — and implement `POST /api/bundles/rescan` for runtime NAS rescanning.

**Design Reference:** phase3_design.md §2.5 (`bundles.ensured[]` three-case semantics), §2.7 (reload flow: `ApplyEnsuredAsync` called before the atomic config swap), §6 (`POST /api/bundles/rescan` endpoint and response shape), §10.1 (`SiteConfigStore.ApplyEnsuredAsync` implementation sketch)

**Test Design Reference:** phase3_test_design.md §4.4 (`PreparedBundles.WithScopeAsync`, `BundleScopeSpec`), §6.1 (site config loading — bundle registry has ensured entries after startup)

**Deliverables:**
- `SiteConfigStore.ApplyEnsuredAsync` per phase3_design.md §10.1: for each `bundles.ensured[]` entry — if bundle absent from registry: calls `IBundleRegistry.RegisterAsync`, enqueues `OperatorMessage.Info("Bundle {id} auto-registered from site config.")` — if bundle present with byte-identical shape (per `BundleDefinitionComparer.ShapeEqual`): no action — if bundle present with different shape: enqueues `OperatorMessage.Warning("ensured bundle shape mismatch", ...)` naming the bundle and instructing resolution via `PUT /api/bundles/{id}`; called inside `ReloadAsync` before the atomic swap; if it throws, the reload fails and old config remains
- `BundleDefinitionComparer.ShapeEqual(existing, entry)` comparing fields: `bundleId`, `dataCategory`, `defaultScope.type`, `activationMode`, `retentionCount`, `staleAfter`, `chunkSize`
- Removing an entry from `ensured[]` does not remove the bundle from the registry; deletion remains explicit via `DELETE /api/bundles/{bundleId}`
- `POST /api/bundles/rescan` endpoint per phase3_design.md §6: scans `{NasRoot}/bundles/` for `latest.json` files and updates in-memory registry with newly discovered versions; returns `{ "rescannedAt": "...", "bundlesScanned": N, "versionsAdded": M, "newVersions": [{ "bundleId", "version", "publishedAt" }] }`; idempotent (calling with nothing new returns `versionsAdded: 0`); also invoked automatically by master at startup
- `BundleScopeSpec(string Type, string? GroupId, string? Capability, bool RequiredForSession)` record in `SyncSystem.Contracts`; `defaultScope` field added to bundle registration/manifest records; `GET /api/bundles/{id}` response includes `defaultScope` and `requiredForSession`
- `PreparedBundles.WithScopeAsync(cluster, bundleId, version, scope, files?)` helper; existing `SingleSmallFileAsync` and `ThreeJsonFilesAsync` gain optional `scope` parameter defaulting to `new BundleScopeSpec("Fleet")`; all `PreparedBundles` helpers auto-call `RescanBundlesAsync` after publishing so tests need no explicit rescan
- `TestMasterClient.RescanBundlesAsync()` wrapping `POST /api/bundles/rescan`; `TestMasterClient.GetBundleAsync(string bundleId)` wrapping `GET /api/bundles/{bundleId}`

**Success Conditions:**
- Master starts with `site-config.json` containing one `bundles.ensured[]` entry for `GlobalAITables`; `GET /api/bundles/GlobalAITables` returns HTTP 200; operator message queue contains `"Bundle GlobalAITables auto-registered from site config."`.
- `POST /api/config/reload` adding a second `ensured` entry registers that bundle; `GET /api/bundles/{id}` returns HTTP 200; operator message queue gains the corresponding info message.
- `POST /api/config/reload` with an `ensured` entry for a bundle already registered with an identical shape enqueues no new operator message; registration unchanged.
- `POST /api/config/reload` with an `ensured` entry for a bundle registered with a different `dataCategory` returns HTTP 200 (reload succeeds); operator message queue gains a `warning` message naming the mismatch; `GET /api/bundles/{id}` returns the original registration unchanged.
- Removing `GlobalAITables` from `ensured[]` and reloading: `GET /api/bundles/GlobalAITables` still returns HTTP 200; no warning enqueued.
- `POST /api/bundles/rescan` on a NAS with 3 known bundles and 1 new bundle returns `{ "versionsAdded": 1, "newVersions": [{ "bundleId": "...", ... }] }`; `GET /api/bundles/{newId}` returns HTTP 200.
- `POST /api/bundles/rescan` when nothing has changed returns `{ "versionsAdded": 0, "newVersions": [] }`.
- After `PreparedBundles.SingleSmallFileAsync(cluster, bundleId, version)` returns, `GET /api/bundles/{bundleId}` returns HTTP 200 without any additional `RescanBundlesAsync` call in test code.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-007: Operator UI Topology View
**Goal:** Extend the operator monitoring page to group agents by segment, display logical node IDs, capabilities, current group, and `appliedConfigVersion` per agent, add a Groups section, add a config version banner, and mark agents whose `appliedConfigVersion` lags behind the master's current config with a `config-stale` CSS class; the page remains read-only vanilla JS.

**Design Reference:** phase3_design.md §9.1 (full page layout ASCII diagram with all columns, segment headers, relay display, Groups section, config banner), §9.2 (read-only policy — no controls added)

**Test Design Reference:** phase3_test_design.md §6.1 (fleet endpoint shows declared agents as Offline — UI must reflect topology from the first poll)

**Deliverables:**
- `wwwroot/index.html` updated: agent table `<thead>` columns are `Agent`, `Presence`, `Last Seen`, `Segment`, `Logical Nodes`, `Capabilities`, `Group`, `Config Ver`, `Bundles`; agent rows rendered inside segment `<tbody>` sections each preceded by a segment header row showing `segmentId`, description, and relay agent ID; agents with null `segmentId` placed under a `"Unassigned"` pseudo-segment header row; `<section id="groups">` lists each active group and its member agent IDs; `<p id="config-version">` shows `configVersion` from `GET /api/config`; all existing CSS state and presence classes retained
- `wwwroot/app.js` updated: `refresh()` calls `Promise.all([/api/status, /api/intents?limit=50, /api/messages?dismissed=false&limit=20, /api/groups, /api/config])` (5 parallel fetches); groups agents from `/api/status` by `segmentId` (null → `"Unassigned"`) before rendering; renders segment header rows with relay `agentId`; renders per-agent `logicalNodeIds` as comma-separated integers, `capabilities` as comma-separated strings, `currentGroupId`, and `appliedConfigVersion` (first 10 characters for display compactness); applies CSS class `config-stale` to agent row when `agent.appliedConfigVersion !== configResponse.configVersion`; populates `<section id="groups">` from `GET /api/groups` response; sets `<p id="config-version">` text from `GET /api/config`
- CSS additions to `index.html`: `.segment-header` (bold background row), `.segment-unassigned` (distinct style for the pseudo-segment), `.agent-row` (base row style), `.config-stale` (highlight for lagging agents)

**Success Conditions:**
- `GET /` on a master loaded with a 2-segment site config returns HTML containing both segment `segmentId` strings as segment header row content.
- `app.js` `refresh()` calls exactly 5 `fetch` calls via `Promise.all`: `/api/status`, `/api/intents?limit=50`, `/api/messages?dismissed=false&limit=20`, `/api/groups`, `/api/config`.
- An agent with `logicalNodeIds: [42, 43]` and `capabilities: ["render","physics"]` is rendered in a row where the `Logical Nodes` cell text contains `"42, 43"` and the `Capabilities` cell text contains `"render, physics"`.
- An agent absent from site config appears under a segment header row with text `"Unassigned"`.
- `<section id="groups">` is present; when `GET /api/groups` returns a group with two member agents, both `agentId` values appear within that section.
- `<p id="config-version">` is present and its text matches the `configVersion` value from `GET /api/config`.
- An agent whose `appliedConfigVersion` differs from the master's `configVersion` has CSS class `config-stale` applied to its row; an agent that is up-to-date does not have that class.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-008: Test Framework Phase 3 Additions
**Goal:** Extend the test framework with `TopologyBuilder` Phase 3 parameters (logical nodes, capabilities, segments, initial memberships), `SiteConfigBuilder`, `SiteConfigEditor`, `CapturedConfigUpdates`, `TestMasterClient`/`TestAgentClient` Phase 3 methods, `PreparedBundles` scope support, the `MultiLogicalNode` topology template, failure-artifact site-config copy, diagnostic-bundle enrichment, and the Phase 3 CI/CD workflow file.

**Design Reference:** (n/a — test-framework task)

**Test Design Reference:** phase3_test_design.md §3 (topology: §3.1 `TopologyBuilder` extensions, §3.2 `MultiLogicalNode` template, §3.3 `SiteConfigBuilder.Render`, §3.4 logical node ID allocation rules, §3.5 capability tag conventions), §4.1 (`SiteConfigEditor` full API), §4.2 (`TestMasterClient` Phase 3 additions with record signatures), §4.3 (`TestAgentClient.GetSliceAsync`), §4.4 (`PreparedBundles` enhancements and `BundleScopeSpec`), §4.5 (`CapturedConfigUpdates`), §4.6 (failure capture: copy `site-config.json`), §8.1 (site config in artifacts), §8.2 (`configUpdatesReceived` visibility), §8.3 (diagnostic-bundle enrichment), §9.1 (Phase 3 CI/CD workflow YAML), §10 (implementation sequence)

**Deliverables:**
- `TopologyBuilder.WithAgent` gains `int[]? logicalNodes = null` and `string[]? capabilities = null` parameters; `logicalNodes` defaults to a single auto-assigned ID (monotonically increasing, stable for a given topology object); `capabilities` defaults to `[]`
- `TopologyBuilder.WithSegment(string segmentId, string relayAgentId)` method
- `TopologyBuilder.WithInitialGroupMembership(string agentId, string groupId)` method
- `TestClusterTopology` record extended: `Segments[]`, per-agent `LogicalNodeAssignments` (`agentId → int[]`), per-agent `Capabilities` (`agentId → string[]`), `InitialGroupMemberships` (`agentId → groupId`)
- `TestClusterTopologyBuilder.MultiLogicalNode()` pre-built template: 1 master + `SIM-01` (`logicalNodeIds: [42, 43]`) + `SIM-02` (`logicalNodeIds: [44, 45]`), all in segment `master-segment`
- `SiteConfigBuilder` static class: `Render(TestClusterTopology topo)` returns valid `site-config.json` JSON string; `WriteToFile(TestClusterTopology topo, string filePath)` writes atomically; includes `topology`, `bundles.ensured: []`, and test-appropriate `operational` defaults
- `TestCluster.StartAsync` updated: calls `SiteConfigBuilder.WriteToFile` to `{RunRoot}/machines/master/config/site-config.json` before launching master; sets `Paths.SiteConfigPath` in master `appsettings.json`; after cluster is online, calls `POST /api/membership` for each `InitialGroupMembership` entry
- `SiteConfigEditor` class per phase3_test_design.md §4.1: properties `FilePath`; methods `ReadAsync`, `WriteAsync`, `ModifyAsync(Action<SiteConfig>)`, `TriggerReloadAsync`, `ModifyAndReloadAsync(Action<SiteConfig>)`; writes atomically via `.tmp` + `File.Move`; available as `cluster.SiteConfig`
- `TestMasterClient` Phase 3 methods per phase3_test_design.md §4.2: `ReloadConfigAsync`, `SetMembershipAsync(SetMembershipRequest)`, `GetMembershipForGroupAsync(string groupId)`, `RescanBundlesAsync`, `GetBundleAsync(string bundleId)`; with `SetMembershipRequest(string? AgentId, int? LogicalNodeId, string? GroupId)`, `SetMembershipResponse(string AgentId, string? PreviousGroupId, string? CurrentGroupId, IReadOnlyList<string> TriggeredIntents)`, `MembershipQueryResponse(string GroupId, IReadOnlyList<string> Agents)`, `RescanResponse(int Discovered, int TotalKnown, IReadOnlyList<string> NewBundleIds)` records
- `TestAgentClient.GetSliceAsync` per phase3_test_design.md §4.3: `GET {agentTestApi}/api/test/state/agent/slice` → `AgentSlice`
- `PreparedBundles.WithScopeAsync(cluster, bundleId, version, scope, files?)` per phase3_test_design.md §4.4; `BundleScopeSpec(string Type, string? GroupId, string? Capability, bool RequiredForSession)` record; existing helpers gain optional `BundleScopeSpec? scope` parameter; all helpers auto-call `RescanBundlesAsync`
- `CapturedConfigUpdates` per phase3_test_design.md §4.5: `ForAgent(agentId)`, `WaitForNextAsync(agentId, timeout?)`, `CountFor(agentId)`; backed by polling `/api/test/state/agent` `configUpdatesReceived` counter on the agent process
- Failure-capture hook (phase3_test_design.md §4.6): copies master's `site-config.json` to `{TestRoot}/_artifacts/{testName}-{ts}/site-config.json`
- `/api/test/diagnostic-bundle` response extended: gains `siteConfig` (full `SiteConfig` object) and per-agent `slice` and `configUpdatesReceived` fields per phase3_test_design.md §8.3
- `scripts/run-tests.ps1` updated to accept `-Phase 3` and `-Phase 1-3`
- `.github/workflows/phase3-tests.yml` per phase3_test_design.md §9.1: `runs-on: windows-latest`, `timeout-minutes: 15`, pre-job stray-process kill step for `dotnet`, `syncpub`, `SyncMaster`, `SyncAgent`, `FakeApp`, `.\scripts\run-tests.ps1 -Phase 1-3` step, upload `*.trx` always, upload `_artifacts/` on failure

**Success Conditions:**
- `TestClusterTopologyBuilder.MultiLogicalNode()` returns a topology where `SIM-01` has `logicalNodeIds == [42, 43]` and `SIM-02` has `logicalNodeIds == [44, 45]`; both in segment `master-segment`.
- `SiteConfigBuilder.Render(MultiLogicalNode())` produces JSON that deserializes to a `SiteConfig` where `topology.agents` lists `SIM-01` with `logicalNodeIds: [42, 43]` and `SIM-02` with `logicalNodeIds: [44, 45]`.
- `TestCluster.StartAsync` writes `site-config.json` before the master process starts; master's `GET /api/config` after startup returns a non-empty `configVersion` and `topology.agents` matching the topology.
- `cluster.SiteConfig.ModifyAndReloadAsync(mutator)` writes the mutated file atomically and calls `POST /api/config/reload` exactly once; master's `GET /api/config` after the call reflects the mutation.
- `cluster.SiteConfig` is a `SiteConfigEditor` instance with `FilePath` pointing to the path written by `TestCluster.StartAsync`.
- `TestMasterClient.SetMembershipAsync(new SetMembershipRequest("SIM-01", null, "session-A"))` returns `SetMembershipResponse` with `AgentId == "SIM-01"` and `CurrentGroupId == "session-A"`.
- `TestAgentClient.GetSliceAsync()` returns `AgentSlice` with `AgentId` matching the agent and `LogicalNodeIds`/`Capabilities` matching the topology declaration.
- On a deliberately-failed test, `{TestRoot}/_artifacts/{testName}-{ts}/site-config.json` exists and deserializes without error.
- `GET /api/test/diagnostic-bundle` returns JSON with a non-null `siteConfig` object and `agentStates[*].configUpdatesReceived` integer field.
- `scripts/run-tests.ps1 -Phase 3` exits 0 on a clean build with no test failures.
- `.github/workflows/phase3-tests.yml` is syntactically valid YAML; includes a stray-process-kill step and `.\scripts\run-tests.ps1 -Phase 1-3`.
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

### SYN-P3-009: Phase 3 Integration Tests
**Goal:** Implement all Phase 3 integration test cases covering site-config loading and validation, slice push on register and reload, identity resolution, group membership, auto-deploy on group join, capability/Fleet/Group scope deploys, `bundles.ensured`, multi-logical-node-per-agent invariants, restart resilience via slice cache, and the `requiredForSession` flag.

**Design Reference:** phase3_design.md §1.3 (definition of done), §2.4 (validation rules), §2.5 (ensured bundles), §2.6 (bootstrap with missing config), §2.9 (restart resilience via cache), §3.3 (identity API resolution), §4.3 (auto-deploy logic), §8 (targeting resolution), §11 (locked decisions)

**Test Design Reference:** phase3_test_design.md §6.1–§6.9 (all test scenario tables), §7.1–§7.5 (assertion patterns with full code), §9 (§9.1 CI/CD workflow, §9.2 local usage, §9.3 resource bounds)

**Deliverables:**
- All test methods decorated `[Trait("Phase", "3")]`; all in `SyncSystem.Tests.Integration` project
- **Site config loading** (phase3_test_design.md §6.1): `SiteConfig_ValidAtStartup_AgentsDeclaredAsOffline`; `SiteConfig_Missing_MasterStartsWithEmptyTopology`; `SiteConfig_MalformedJson_MasterFailsToStart`; `SiteConfig_DuplicateAgentIds_PreventsStartup`; `SiteConfig_DuplicateLogicalNodeIds_PreventsStartup` (per §7.5 pattern — `ClusterStartupException` with both agent IDs and the duplicate LN ID in `MasterStderr`); `SiteConfig_SegmentReferencesNonExistentRelay_PreventsStartup`; `SiteConfig_AgentReferencesNonExistentSegment_PreventsStartup`
- **Slice push on register** (phase3_test_design.md §6.2): `Slice_DeliveredOnRegister_MatchesTopology` (per §7.1 pattern — `AgentId`, `SegmentId`, `LogicalNodeIds`, `Capabilities`, `IsRelay`, `DataSource.Kind`, `DataSource.Url` all verified); `Slice_DataSource_KindIsMaster_UrlIsDataPlaneUrl`; `Slice_TwoAgentsRegisterSimultaneously_EachGetsOwnSlice`; `Slice_AgentReconnects_SliceRedelivered_NoDrift`
- **Slice push on config reload** (phase3_test_design.md §6.3): `ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent` (per §7.2 pattern — positive `EventuallyAsync` + 1-second negative assertion for unaffected agent); `ConfigReload_RemovingLogicalNode_SliceLosesId`; `ConfigReload_ChangingCapabilities_AffectedAgentReceivesUpdate`; `ConfigReload_OperationalChange_AllAgentsReceiveUpdate`; `ConfigReload_NoChange_NoConfigUpdateSent`; `ConfigReload_Invalid_OldConfigStillInEffect`
- **Identity resolution** (phase3_test_design.md §6.4): `Deploy_TargetingLogicalNodeId_ResolvesToCorrectAgent` (per §7.4 pattern — correct agent `Active`, other agent untouched); `Deploy_TargetingLogicalNodeId_OfflineAgent_IntentQueued`; `SetMembership_ByLogicalNodeId_ResolvesToAgent`; `SetMembership_UnknownLogicalNodeId_Returns404`; `SetMembership_ByAgentId_SkipsResolution`
- **Group membership** (phase3_test_design.md §6.5): `Membership_SetGroupId_AgentAppearsInGroupQuery`; `Membership_ClearGroupId_AgentRemovedFromGroupQuery`; `Membership_QueryEmptyGroup_ReturnsEmptyList`; `Membership_OfflineAgent_MembershipStored`; `Membership_ConcurrentDifferentAgents_BothSucceed`; `Membership_PersistedAcrossMasterRestart`
- **Auto-deploy on group join** (phase3_test_design.md §6.6): `GroupMembership_Join_AutoDeploysGroupScopedBundle` (per §7.3 pattern — `triggeredIntents` non-empty, agent reaches `Active`, other agent untouched); `GroupMembership_Join_BundleAlreadyActive_NoNewIntent`; `GroupMembership_Join_NoBundlesForGroup_NoIntents`; `GroupMembership_Leave_BundleRemainsActive`; `GroupMembership_JoinA_ClearA_JoinB_BothBundlesDeployed`
- **Fleet, Capability, Group scope** (phase3_test_design.md §6.7): `Deploy_FleetScope_AllSimAgentsReachActive`; `Deploy_CapabilityScope_OnlyMatchingAgentReachesActive`; `Deploy_CapabilityScope_NoMatchingAgents_ZeroIntents`; `Deploy_GroupScope_InGroupAgentsReachActive`; `Deploy_GroupScope_EmptyGroup_ZeroIntents`
- **`requiredForSession` flag** (phase3_test_design.md §6.8): `RequiredForSession_FlagPersistedInRegistry`; `RequiredForSession_AbsentDefaultsFalse`; `RequiredForSession_DeployBehavesIdenticallyToNonRequired`
- **Multi-logical-node-per-agent** (phase3_test_design.md §6.9): `MultiLogicalNode_DeployToAgent_ExactlyOneStageCommand`; `MultiLogicalNode_DeployByLogicalNodeId_OnlyHostAgentReceivesStage`; `MultiLogicalNode_Slice_ListsBothIds`
- **`bundles.ensured`**: `Ensured_AutoRegisteredOnStartup`; `Ensured_NoActionOnIdenticalShape`; `Ensured_WarnOnShapeMismatch_NoOverwrite`; `Ensured_RemovedFromConfig_BundleRemainsInRegistry`
- **Restart resilience**: `SliceCache_AgentRestarts_CacheReadBeforeReconnect`; `SliceCache_AgentReconnects_SliceOverwrittenByRegisterResponse`
- All tests use `[Trait("Phase", "3")]`, `await using var cluster = await TestCluster.StartAsync(...)`, `PreparedBundles.*` for bundle setup; positive assertions via `cluster.EventuallyAsync`; the one documented negative assertion (no ConfigUpdate to unaffected agent) uses `Task.Delay(1000)` per phase3_test_design.md §7.2

**Success Conditions:**
- `dotnet test --filter Phase=3` selects all tests from this task and zero tests from Phase 1 or Phase 2.
- Every scenario row in phase3_test_design.md §6.1–§6.9 has at least one corresponding `[Fact]` or `[Theory]` method.
- `SiteConfig_DuplicateLogicalNodeIds_PreventsStartup`: `TestCluster.StartAsync` throws `ClusterStartupException`; `ex.MasterStderr` contains `"logicalNodeId 42"`, `"SIM-01"`, and `"SIM-02"`.
- `Slice_DeliveredOnRegister_MatchesTopology`: `GetSliceAsync()` returns `AgentSlice` where `AgentId`, `SegmentId`, `LogicalNodeIds`, `Capabilities`, `DataSource.Kind == "Master"`, and `DataSource.Url` all match the topology declaration and the master's data-plane URL.
- `ConfigReload_AddingLogicalNode_PushesUpdateToAffectedAgent`: after `ModifyAndReloadAsync`, `SIM-01`'s `configUpdatesReceived` counter increments and `GetSliceAsync()` includes the new logical node ID; `SIM-02`'s `configUpdatesReceived` is unchanged after a 1-second wait.
- `Deploy_TargetingLogicalNodeId_ResolvesToCorrectAgent`: `SIM-02` (host of logical node `44`) reaches `Active`; `SIM-01`'s bundle state is null or `"None"`.
- `GroupMembership_Join_AutoDeploysGroupScopedBundle`: `SetMembershipAsync` response contains the auto-deploy intent ID in `TriggeredIntents`; agent reaches `Active` via `EventuallyAsync`; the non-group agent never acquires the bundle.
- `Deploy_CapabilityScope_NoMatchingAgents_ZeroIntents`: `POST /api/deploy` returns HTTP 202 with `intentCount: 0`; intent registry count is unchanged after the call.
- `Membership_PersistedAcrossMasterRestart`: after `ForceSnapshotAsync` and `Master.RestartAsync`, `GetMembershipForGroupAsync("session-A")` returns the same agent list as before restart.
- `SliceCache_AgentRestarts_CacheReadBeforeReconnect`: after agent restart with master unavailable, `GET {agentTestApi}/api/test/state/agent/slice` returns a slice whose `configVersion` matches the last received slice before restart.
- Phase 1 and Phase 2 tests continue to pass: `dotnet test --filter Phase=1` and `dotnet test --filter Phase=2` both exit 0 (no regression).
- All Phase 3 integration tests pass: `dotnet test --filter Phase=3` exits 0 across 10 consecutive runs.

---

## Phase 4: DirectHttp Transfer, Master Pull Cache, Zip Extraction
**Design:** [phase4_design.md](phase4_design.md)
**Test Design:** [phase4_test_design.md](phase4_test_design.md)

---

### SYN-P4-001: Master Pull Cache — On-Disk Structure and Sentinel Atomicity
**Goal:** Implement the master's on-disk pull cache: directory layout under `{CacheRoot}/`, sentinel-based atomicity via `_fill/` staging and atomic `Directory.Move` to `bundles/`, startup scan and cleanup of stale `_fill/` entries, `INasReader` interface and `NasReader` implementation, `.nas-reads.json` sidecar persistence, and operator-visible `GET /api/cache/status` endpoint.

**Design Reference:** phase4_design.md §2.1 (purpose and properties), §2.2 (directory layout and `.nas-reads.json` sidecar), §2.3 (fill state machine and `CacheEntry` record), §2.4 (fill operation steps a–h), §2.7 (atomicity guarantees), §7.1 (master `appsettings.json` `Cache` block), §8.2 (`INasReader` and `NasReader` implementations), §3.4 (`GET /api/cache/status` response shape)

**Test Design Reference:** phase4_test_design.md §2.2 (cache directory layout and fill coalescing summary), §4.2 (cache state endpoint shape)

**Deliverables:**
- `CacheFillState` enum: `NotCached`, `Filling`, `Cached`, `Failed`
- `CacheEntry` sealed record: `BundleId`, `Version`, `State`, `BytesTotal`, `BytesPulled`, `StartedAt`, `CompletedAt`, `FillTask`, `FailedAttempts`
- `ICacheCoordinator` interface: `EnsureCachedAsync(bundleId, version, ct)`, `Get(bundleId, version)`, `ListEntries()`
- `CacheEntryHandle` internal class tracking per-entry state, `AsyncLock`, and fill task reference
- Cache directory layout: `{CacheRoot}/bundles/{bundleId}/{version}/` (fully cached), `{CacheRoot}/_fill/{bundleId}/{version}/` (in-progress), `{CacheRoot}/_trash/` (evicted entries)
- `.nas-reads.json` sidecar written alongside cached content: `{ "upstreamKind": "Nas", "upstreamReadCount": N }`; counter incremented atomically on each successful fill; persisted so it survives master restart
- Startup logic: scan `bundles/` and populate coordinator map with `Cached` entries; delete all `_fill/` directories; clean `_trash/` entries older than `TrashRetentionHours` (default 24 h)
- `INasReader` interface: `ManifestPath`, `ArchivePath`, `RawFilePath`, `CopyAsync`; `NasReader` implementation: prefers `LocalPath` when it exists on disk, falls back to `UncPath`; buffered async stream copy with 4 MB buffer
- `CacheOptions` bound from `Cache` appsettings block: `Root`, `MaxConcurrentFills` (default 4), `FillBufferSizeBytes` (default 4 MB), `MaxFillRetries` (default 3), `TrashRetentionHours` (default 24)
- `GET /api/cache/status` returns `{ cacheRoot, diskFreeGB, diskTotalGB, entries: [{ bundleId, version, state, bytesTotal, bytesPulled?, startedAt?, completedAt? }] }`
- `POST /api/cache/evict { bundleId, version }` — moves `bundles/{id}/{v}/` to `_trash/{ts}-{id}-{v}/`, removes from coordinator; returns 200 `{ evicted, bytesReclaimed }`, 404 if not present, 409 if entry has active reads

**Success Conditions:**
- On master startup with `bundles/TerrainTextures/v1/` present (containing `manifest.json` and `bundle.zip`), `ICacheCoordinator.Get("TerrainTextures", "v1")` returns a `CacheEntry` with `State == Cached`.
- A `_fill/TerrainTextures/v1/` directory left over from a crash is deleted on startup; `ICacheCoordinator.Get` returns `null` (not Cached) for that entry.
- `Directory.Move` from `_fill/{id}/{v}/` to `bundles/{id}/{v}/` is the sole commit point; if interrupted before the move, no observer sees the entry as Cached.
- `.nas-reads.json` written to `bundles/{id}/{v}/` contains `upstreamReadCount: 1` after a single fill; after a second fill cycle (evict + refill) it contains `upstreamReadCount: 2`.
- `GET /api/cache/status` returns `state: "Cached"` for a fully cached entry and `state: "Filling"` for an in-progress fill; `diskFreeGB` is a positive number matching the actual disk state.
- `POST /api/cache/evict { "bundleId": "TerrainTextures", "version": "v1" }` returns 200 and the `bundles/TerrainTextures/v1/` directory no longer exists; `ICacheCoordinator.Get` returns null.
- `POST /api/cache/evict` on a non-existent entry returns HTTP 404.
- `CacheOptions.MaxConcurrentFills = 1` with 3 simultaneous fill requests causes only 1 NAS read at a time (tested via `NasReadDelayMs` knob in unit tests).
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-002: Concurrent Request Coalescing on Master
**Goal:** Implement per-`(bundleId, version)` fill coalescing in `CacheCoordinator` so that multiple simultaneous HTTP requests for the same uncached version queue behind a single fill `Task`, never triggering a second NAS read; validate the CAL property (N agents → 1 NAS read) and the global fill-slot semaphore.

**Design Reference:** phase4_design.md §2.3 (in-memory state, `CacheEntry.FillTask` shared by all waiters), §2.4 (fill operation step 3: "if state == Filling, await existing FillTask"), §2.5 (concurrent fill coordination, `_fillSlots` semaphore), §8.1 (`CacheCoordinator.EnsureCachedAsync` and `ExecuteFillAsync` code sketch)

**Test Design Reference:** phase4_test_design.md §2.2 (fill coalescing state-machine description), §4.3 (NAS read counter), §4.4 (`Cache.NasReadDelayMs` knob), §6.2 (CAL invariant scenarios), §7.1 (CAL invariant test code)

**Deliverables:**
- `CacheCoordinator.EnsureCachedAsync`: when `State == Filling`, releases entry lock and awaits the existing `FillTask` (never spawns a second fill for the same key)
- `CacheCoordinator.EnsureCachedAsync`: when `State == NotCached` or `Failed`, transitions to `Filling`, creates a new `TaskCompletionSource<string>`, assigns `FillTask`, releases lock, and fires `ExecuteFillAsync` on the thread pool
- `SemaphoreSlim _fillSlots` with capacity `CacheOptions.MaxConcurrentFills`; acquired before the actual NAS copy in `ExecuteFillAsync`, released in `finally`
- `nasReadCount` increment inside `ExecuteFillAsync` immediately before setting `State = Cached`; persisted to `.nas-reads.json` sidecar via interlocked update
- On `ExecuteFillAsync` failure: `State = Failed`, `FailedAttempts++`, `FillTask = null`, `tcs.SetException(ex)`; the entry's lock is re-acquirable so the next request can retry
- `Cache.NasReadDelayMs` test knob (compile-gated): when > 0, `ExecuteFillAsync` sleeps for that duration during the NAS copy, guaranteeing overlap with concurrent requests in tests; production binary ignores this setting
- Unit tests: `CacheCoordinator_TenConcurrentRequests_OneNasRead`; `CacheCoordinator_FillSlotSemaphore_LimitsParallelism`; `CacheCoordinator_FillFailure_SecondRequestRetriggersFill`

**Success Conditions:**
- With `NasReadDelayMs = 500`, 10 simultaneous calls to `EnsureCachedAsync("Cfg-A", "v1")` result in exactly one `INasReader.CopyAsync` call (verified via a mock/test double counting invocations).
- When the first fill task faults (NAS read throws), the second concurrent waiter also receives the same exception; a third call to `EnsureCachedAsync` after both failures starts a new fill (state reset to `NotCached`→`Filling`).
- `_fillSlots` with capacity 2 and 5 concurrent `EnsureCachedAsync` calls for 5 different uncached versions: at most 2 `CopyAsync` calls in flight simultaneously at any instant.
- `.nas-reads.json` shows `upstreamReadCount: 1` after 10 simultaneous requests for the same version all successfully complete.
- Coalescing holds across `State == Failed` resets: a failed fill followed by 5 simultaneous retries still results in exactly 1 NAS read (not 5).
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-003: Master Data-Plane Byte-Range Serving from Cache
**Goal:** Upgrade the master's `GET /content/bundles/{bundleId}/{version}/{*path}` endpoint to serve files from the pull cache with full RFC 7233 byte-range support, trigger cache fill on miss via `ICacheCoordinator.EnsureCachedAsync`, return stable ETags derived from the manifest's `archive.sha256`, and return HTTP 503 with `Retry-After` when the cache entry is in `Failed` state.

**Design Reference:** phase4_design.md §3.1 (endpoint resolution steps, fill-on-miss flow), §3.2 (byte-range support, `Results.File(enableRangeProcessing: true)`, ETag derivation, example 206 response), §3.3 (concurrent request fan-out), §2.6 (503 with `Retry-After: 300` on `Failed` state), §8.3 (data-plane endpoint code sketch)

**Test Design Reference:** phase4_test_design.md §2.1 (master-side byte-range serving), §6.1 (happy-path transfer with cache state assertions)

**Deliverables:**
- `GET /content/bundles/{bundleId}/{version}/{**path}` endpoint: calls `ICacheCoordinator.EnsureCachedAsync`; on success resolves full path under `{CacheRoot}/bundles/{id}/{v}/`; returns `Results.File(fullPath, contentType, enableRangeProcessing: true, entityTag: ...)` where ETag is `"sha256-{archive.sha256}"` (or `"sha256-{file.sha256}"` for raw bundles) read from the cached manifest
- HTTP 404 when the resolved path does not exist within the cached directory
- HTTP 503 with `Retry-After: 300` response header when `ICacheCoordinator` returns a failed state (including when `EnsureCachedAsync` throws after max retries)
- HTTP 500 with problem details when `EnsureCachedAsync` throws `InvalidDataException` (NAS hash mismatch during fill)
- `GET /content/bundles/{bundleId}/{version}/manifest.json` also routes through the cache coordinator — serving the manifest triggers a fill if the version is not yet cached
- Path traversal prevention: reject any `path` segment containing `..` or resolving outside `{CacheRoot}/bundles/{bundleId}/{version}/`
- Unit tests: `DataPlane_CacheMiss_TriggersFill`; `DataPlane_CacheHit_ServesFileWithCorrectETag`; `DataPlane_RangeRequest_Returns206WithContentRange`; `DataPlane_FailedCacheEntry_Returns503WithRetryAfter`; `DataPlane_ManifestRequest_TriggersFillIfNotCached`

**Success Conditions:**
- `GET /content/bundles/TerrainTextures/v1/bundle.zip` with `Range: bytes=500000-` returns HTTP 206 with `Content-Range: bytes 500000-{total-1}/{total}` and a body of exactly `total - 500000` bytes.
- ETag on response matches `"sha256-{archive.sha256}"` from the manifest; a second request returns the same ETag; `If-None-Match` with that ETag returns HTTP 304.
- When cache entry is `Failed`, response is HTTP 503 with `Retry-After: 300` header present.
- `GET /content/bundles/X/v1/../../../etc/passwd` returns HTTP 400 (path traversal rejected).
- 10 simultaneous `GET /content/.../bundle.zip` requests to an uncached entry all receive HTTP 200 (or 206); exactly one fill occurs (verified via `nasReadCount == 1` in subsequent `GET /api/cache/status`).
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-004: DirectHttp Transfer Engine on Agent
**Goal:** Replace the Phase 2 stub `ITransferEngine` implementation with `DirectHttpEngine`: a production HTTP byte-range transfer engine with configurable timeouts, retry policy, per-chunk progress reporting, resume via `Range` header on `IOException`/timeout, graceful handling of HTTP 416 (stale staging file), and manifest prefetch with local caching.

**Design Reference:** phase4_design.md §4.1 (`ITransferEngine` interface and `DirectHttpEngine` class with `DirectHttpOptions`; `IHttpClientFactory` registration with `SocketsHttpHandler`), §4.2 (resume semantics: `BytesDownloaded`, `Range` header, 200 vs 206 vs 416 handling), §4.3 (transfer implementation code — buffer loop, progress throttling, `FileMode.Append`), §4.4 (error category table — 404 permanent, 503 honour `Retry-After`, 5xx transient, `IOException` transient, `TaskCanceledException` transient, `OperationCanceledException` no-retry), §4.5 (manifest fetch and local caching under `agent/manifests/{bundleId}/{version}.json`), §7.2 (agent `Transfer` appsettings block)

**Test Design Reference:** phase4_test_design.md §2.1 (agent-side transfer behavior: HEAD/GET, SHA-256 during streaming, retry with backoff), §4.5 (agent transfer state endpoint — `transfers` array with `bytesDownloaded`, `attempts`, `lastError`), §6.3 (byte-range resume scenarios)

**Deliverables:**
- `DirectHttpEngine : ITransferEngine` with `MethodId = "DirectHttp"`, injected `HttpClient` (via `IHttpClientFactory`), and `DirectHttpOptions` (buffer 1 MB, request timeout 30 min, max 4 connections per server)
- `SocketsHttpHandler` configured: `PooledConnectionLifetime = 2 min`, `MaxConnectionsPerServer = 4`, `AutomaticDecompression = None` (bundles already compressed)
- Resume logic: if `job.BytesDownloaded > 0` and staging file size equals `BytesDownloaded`, send `Range: bytes={BytesDownloaded}-`; on 200 overwrite from byte 0; on 206 open `FileMode.Append`; on 416 delete staging file and return `TransferResult(Success: false)` with detail `"Range not satisfiable; staging cleared"`
- Buffer loop: 1 MB buffer; progress reported every 500 ms via `IProgress<TransferProgress>`; `TransferJob.BytesDownloaded` updated in SQLite every 500 ms (worst-case restart loss is 500 ms of transfer progress)
- Error classification per §4.4: 404 → `TransferResult(Success: false, Permanent: true)` (state machine promotes to terminal fail without retry); 503 + `Retry-After` → `TransferResult` with parsed delay; 5xx / `IOException` / `TaskCanceledException` → transient; `OperationCanceledException` → rethrow (no retry)
- Manifest prefetch: `GET {sourceBase}/manifest.json`; cached to `{DataRoot}/manifests/{bundleId}/{version}.json`; if file already exists and version matches, skip HTTP fetch (restart resilience)
- `TransferJob` SQLite table (from Phase 2): `BundleId`, `Version`, `BytesDownloaded`, `Attempts`, `LastError`, `LastErrorAt` — all updated by `DirectHttpEngine` via the state machine runner
- `GET /api/test/state/agent` response `transfers` array extended: `stagingPath`, `totalBytes`, `bytesDownloaded`, `attempts`, `lastError`, `lastErrorAt` per in-progress or most-recently-completed transfer job
- Unit tests: `DirectHttp_FullDownload_WritesAllBytes`; `DirectHttp_ResumesFrom50Percent_AppendsBytes`; `DirectHttp_416Response_ClearsStagingFile`; `DirectHttp_IOException_ReturnsFalseWithDetail`; `DirectHttp_404_ReturnsPermanentFailure`

**Success Conditions:**
- A clean download of a 1 MB bundle: staging file size equals manifest `archive.size` after completion; `TransferResult.Success == true`; `BytesDownloaded` in SQLite equals `archive.size`.
- A resumed download: staging file pre-seeded with 500 KB, `BytesDownloaded = 500000`; engine sends `Range: bytes=500000-`; server responds 206; staging file grows from 500 KB to full size; no bytes are re-written in the 0–499999 range.
- HTTP 416 response: staging file deleted; `TransferResult.Success == false`; state machine re-queues from scratch (BytesDownloaded reset to 0).
- HTTP 404 response: `TransferResult` carries `Permanent: true`; state machine transitions to terminal `TransferFailed` without retry.
- Progress is reported at most once per 500 ms and always once at completion; `totalBytes` in the progress event matches `Content-Length` (full) or `Content-Range` total (partial).
- Manifests fetched once and cached; agent restart with master unreachable reads manifest from `{DataRoot}/manifests/{bundleId}/{version}.json` without making an HTTP call.
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-005: Stream-Extract-Verify Pipeline on Agent
**Goal:** Implement `ZipExtractVerifier` — a single-pass stream-extract-and-hash pipeline that opens the staged zip, extracts each entry to `extracted/`, and computes SHA-256 simultaneously, halting and reporting `VerificationFailed` on the first per-file hash mismatch; also verify the whole-zip hash before extraction; atomic-move `extracted/` from staging to `versions/{id}/{v}/extracted/` only on full success.

**Design Reference:** phase4_design.md §5.1 (`ZipExtractVerifier.ExtractAndVerifyAsync` full code sketch: whole-zip hash check first, per-entry streaming hash via `SHA256.TransformBlock`, `VerificationResult.Failed` on mismatch, progress reporting every 100 entries), §5.2 (failure handling: partial `targetDir` left intact for forensics, state machine transitions to `VerificationFailed`; raw bundles use chunk-sequential verification), §5.3 (updated local layout: `staging/{id}/{v}/bundle.zip` → `versions/{id}/{v}/bundle.zip`; `extracted/` moved atomically; manifest copied alongside), §6.1 (state machine changes: `Verifying` now does stream-extract-verify instead of post-extraction re-read), §6.3 (resume on restart: if `Verifying` at restart, delete partial `extracted/` and re-extract from staging zip)

**Test Design Reference:** phase4_test_design.md §2.3 (zip extraction with per-file verification; state machine `Verifying` flow; junction repoints to `extracted/`), §5.1 (bundle fixtures: `MediumZip`, `OneMegabyteZip`), §6.1 (happy-path extraction assertions), §6.5 (verification failure scenarios: wrong per-file hash, missing manifest entry), §6.6 (junction and extraction behavior)

**Deliverables:**
- `IZipExtractVerifier` interface: `ExtractAndVerifyAsync(zipPath, manifest, targetDir, progress, ct) → Task<VerificationResult>`
- `ZipExtractVerifier : IZipExtractVerifier`: (1) compute whole-zip SHA-256, compare to `manifest.Archive.Sha256`, fail fast if mismatch; (2) open zip, verify entry count matches `manifest.Files.Count`; (3) for each entry: validate `entry.FullName` against `manifest.Files` by `RelativePath`, stream-copy to `targetDir/{relativePath}` while running `SHA256.TransformBlock`, compare final hash to `manifest.Files[i].Sha256`, return `VerificationFailed` immediately on mismatch; (4) return `VerificationResult.Success`
- `VerificationResult` record: `Success: bool`, `Detail: string?`, `FailedFile: string?` (for per-file failures)
- On verification failure: partial `targetDir` is left on disk for forensics (not deleted by the verifier itself); state machine transitions to `VerificationFailed` and moves staging to `_failed/`
- Atomic promotion: after full success, `Directory.Move(stagingExtractedDir, versionsExtractedDir)`; then `File.Move(stagingZipPath, versionsZipPath)`; then write `manifest.json` alongside
- `Activating → Active` state transition simplified: repoints NTFS junction to `versions/{bundleId}/{version}/extracted/` (not the version root as in Phase 2); for raw bundles points to `versions/{bundleId}/{version}/{filename}`
- Restart recovery: if agent restarts in `Verifying` state, `extracted/` under staging is deleted and re-extraction begins from the staging zip (which is still present)
- Raw bundle verification (Phase 4 acceptable): sequential read of staged raw file against `manifest.chunks[].sha256`
- Unit tests: `Extractor_ValidZip_ExtractsAllFilesWithCorrectContent`; `Extractor_WrongFileHash_ReturnsFailedForFirstMismatch`; `Extractor_ExtraManifestEntry_ReturnsEntryCountMismatch`; `Extractor_WholeZipHashMismatch_FailsFastBeforeExtraction`; `Extractor_PartialExtractionOnFailure_DirectoryLeftIntact`

**Success Conditions:**
- A valid 5-file `MediumZip`: all 5 files appear under `extracted/` with byte-for-byte content matching the originals; `VerificationResult.Success == true`; staging directory for that version is gone; `versions/{id}/{v}/bundle.zip` exists alongside `extracted/`.
- A zip where `manifest.Files[2].Sha256` is flipped: extraction halts at entry 2 (entries 0 and 1 were extracted); `VerificationResult.Success == false`; `FailedFile` names the third file's relative path; state machine transitions to `VerificationFailed`.
- Whole-zip hash mismatch: `VerificationResult.Failed` is returned before any file is written to `targetDir` (no partial extraction created).
- Agent restarts in `Verifying`: on next run, re-extraction succeeds; the `extracted/` directory in staging from the previous partial run is gone before the new extraction starts.
- `active/{bundleId}` NTFS junction target is `versions/{bundleId}/{version}/extracted/`, not the version root; reading `active/{bundleId}/{file}` returns the same bytes as the original source file.
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-006: NAS→Cache Fill Pipeline on Master
**Goal:** Implement the complete NAS-to-cache fill pipeline within `CacheCoordinator.ExecuteFillAsync`: read manifest from NAS, determine container kind (Zip vs raw), stream the payload to `_fill/{id}/{v}/`, verify the zip's whole-file SHA-256 against the manifest, then atomically rename to `bundles/{id}/{v}/`; handle failure cleanup and retry scheduling per the documented retry policy.

**Design Reference:** phase4_design.md §2.4 (fill operation steps a–h in full detail: `mkdir _fill`, resolve NAS path, copy `manifest.json`, read manifest, copy zip/raw, verify zip hash, atomic `Directory.Move`, complete `FillTask`), §2.6 (failure retry policy table: attempt 1 immediate, 2 at 5 s, 3 at 30 s, 4+ leaves state `Failed` after 5 min; `FailedAttempts` resets on master restart), §2.7 (atomicity guarantees: `_fill/` and `bundles/` must be on the same volume; startup validates this), §2.8 (cache skip deferred — every file goes through cache even for local NAS), §8.1 (`ExecuteFillAsync` code sketch with error path)

**Test Design Reference:** phase4_test_design.md §6.4 (master restart mid-fill: `_fill/` cleanup on startup; fill restarts fresh on next request), §6.2 (CAL invariant: NAS fill happens once regardless of agent count)

**Deliverables:**
- `ExecuteFillAsync` fully implemented per §2.4 steps: creates `_fill/{id}/{v}/`, copies `manifest.json`, parses manifest, copies `bundle.zip` (or raw file) with 4 MB buffered async stream copy, verifies zip SHA-256 for Zip-container bundles (skips whole-file verify for raw), calls `Directory.Move(_fill/{id}/{v}/, bundles/{id}/{v}/)`, writes `.nas-reads.json` sidecar, sets `State = Cached`, completes `FillTask`
- Failure path: deletes `_fill/{id}/{v}/` on any exception, sets `State = Failed`, increments `FailedAttempts`, faults `FillTask`; if `FailedAttempts < MaxFillRetries`, schedules a retry with the documented delays (5 s, 30 s, 5 min); after `MaxFillRetries`, enqueues an `OperatorMessage` and stays in `Failed` state
- Volume validation at startup: asserts `_fill/` and `bundles/` are on the same volume (by checking `Path.GetPathRoot`); throws `InvalidOperationException` at startup if they differ
- `_fill/` cleanup at startup: `Directory.Delete(_fill/, recursive: true)` followed by recreation; ensures no partial fill from a previous crash is ever served
- `FailedAttempts` resets to 0 on master restart (in-memory only; not persisted — per-entry failure counts are not meaningful across restarts)
- SMB session: `NasReader.CopyAsync` uses the OS-managed SMB session via `FileStream`; no explicit credential injection in Phase 4 (uses master service account); logs a structured warning if copy duration exceeds 60 s
- Progress reporting: `BytesPulled` updated on `CacheEntryHandle` every 4 MB during NAS copy; visible in `GET /api/cache/status` as `bytesPulled` for in-progress fills
- Unit tests: `Fill_ValidZip_CompletesAndMovesToBundles`; `Fill_HashMismatch_LeavesStateFailedAndCleansFillDir`; `Fill_NasReadFails_RetryScheduled`; `Fill_StartupCleansFillDir`; `Fill_VolumeValidation_FailsIfDifferentRoots`

**Success Conditions:**
- A successful fill: `bundles/{id}/{v}/` exists containing `manifest.json`, `bundle.zip`, and `.nas-reads.json` (`upstreamReadCount: 1`); `_fill/{id}/{v}/` does not exist.
- A fill where the NAS zip has a corrupt byte (SHA-256 mismatch): `_fill/{id}/{v}/` is deleted; `State == Failed`; `FailedAttempts == 1`; `bundles/{id}/{v}/` does not exist.
- A fill where `INasReader.CopyAsync` throws `IOException` three times: after the third failure, `State == Failed` and `FailedAttempts == MaxFillRetries`; an `OperatorMessage` is enqueued; no further retry is scheduled.
- Master restart with `_fill/TerrainTextures/v1/` present (from a simulated crash): on startup the directory is deleted; `ICacheCoordinator.Get` returns null; the next agent request starts a fresh fill.
- Bytes on disk in `_fill/{id}/{v}/bundle.zip` are removed on fill failure — no leaked partial files.
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-007: Failure Injection Middleware (Test-Only)
**Goal:** Implement the network failure injection middleware on the master's HTTP pipeline — activated only when `Testing.Enabled == true` (compile-gated) — supporting three actions (`Drop`, `Delay`, `ReturnStatus`) with per-rule path-pattern matching, `AfterBytes` triggering, and `MatchCount` exhaustion; expose test API endpoints for rule management; wrap in `TestMasterClient` convenience methods.

**Design Reference:** phase4_design.md §1.3 (failure injection as a Phase 4 deliverable), §11 (locked decisions: three actions only in Phase 4, master-side only, `Cache.NasReadDelayMs` is compile-gated)

**Test Design Reference:** phase4_test_design.md §4.1 (`NetworkFailureRule` and `NetworkFailureAction` types, test API endpoint definitions, `TestMasterClient` wrapping, `TestCluster.DisposeAsync` cleanup), §6.3 (byte-range resume via `Drop` rule), §6.5 (verification failure uses tampered manifest, not middleware corruption), §6.8 (coalescing + network failure combined)

**Deliverables:**
- `NetworkFailureAction` enum: `Drop`, `Delay`, `ReturnStatus`
- `NetworkFailureRule` sealed record: `RuleId` (auto-assigned `Guid`), `PathPattern` (glob-style), `Action`, `AfterBytes: int?`, `DelayMs: int?`, `Status: int?`, `MatchCount: int?` (null = infinite)
- `NetworkFailureMiddleware` class registered in the master's HTTP pipeline only when `Testing.Enabled == true`; compile-gated via `#if TESTING_ENABLED` or equivalent build flag
- Rule matching: `PathPattern` glob match against `HttpContext.Request.Path`; `AfterBytes` causes the middleware to stream that many bytes before executing the action; `MatchCount` decremented on each match, rule auto-removed when counter reaches 0
- Action implementations: `Drop` — aborts the response by calling `HttpContext.Abort()` at the appropriate byte position; `Delay` — `await Task.Delay(DelayMs)` before forwarding; `ReturnStatus` — returns the given HTTP status code with an empty body (no forwarding to inner handler)
- Test API endpoints (all gated by `Testing.Enabled`):
  - `POST /api/test/inject/network-failure` → 200 `{ ruleId }`
  - `POST /api/test/inject/network-recovery { ruleId }` → 200 (removes specific rule)
  - `GET /api/test/inject/network-failure` → list of active rules
  - `DELETE /api/test/inject/network-failure` → clears all rules, returns 200
- `TestMasterClient` additions: `InjectNetworkFailureAsync(rule)`, `RemoveNetworkFailureAsync(ruleId)`, `ClearAllNetworkFailuresAsync()`
- `TestCluster.DisposeAsync` calls `ClearAllNetworkFailuresAsync()` as defensive cleanup
- Unit tests: `Middleware_DropAction_AbortsConnection`; `Middleware_DropAfterBytes_StreamsBeforeDrop`; `Middleware_MatchCount1_RemovesAfterFirstHit`; `Middleware_DelayAction_AddsLatency`; `Middleware_ReturnStatus_Returns503`; `Middleware_PatternMatch_OnlyMatchingPathsAffected`

**Success Conditions:**
- `POST /api/test/inject/network-failure { "pathPattern": "/content/bundles/*/v1/bundle.zip", "action": "Drop", "matchCount": 1 }` returns `{ "ruleId": "..." }`; the next `GET /content/bundles/X/v1/bundle.zip` is aborted mid-stream; the rule is no longer returned by `GET /api/test/inject/network-failure` after the match.
- `AfterBytes: 500000` on a 1 MB response: the first 500 KB arrive at the client; then the connection is dropped; staging file on agent is exactly 500000 bytes.
- `MatchCount: null` (infinite): every subsequent request matching the pattern is dropped until `DELETE /api/test/inject/network-failure` is called.
- A `Drop` rule with `PathPattern: "/content/bundles/Cfg-A/*"` does not affect requests to `/content/bundles/Cfg-B/...`.
- After `TestCluster.DisposeAsync`, `GET /api/test/inject/network-failure` returns an empty array (all rules cleared).
- Production build (without `TESTING_ENABLED` flag): middleware class is absent from the assembly; test endpoints return HTTP 404.
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-008: Test Framework Phase 4 Additions
**Goal:** Extend the test framework with all Phase 4 infrastructure: `GET /api/test/state/cache` endpoint and strongly-typed `CacheStateDump`, `TestMasterClient.GetCacheStateAsync()`, `TestMasterClient.ForceCacheRescanAsync()`, `TransferAssertions` helpers, `PreparedBundles.MediumZipAsync` and `PreparedBundles.OneMegabyteZipAsync`, `NasReadDelayMs` config knob wiring, failure-capture extensions (master cache directory copy, `agent.db` VACUUM snapshot), and diagnostic bundle enrichment with cache state and active failure rules.

**Design Reference:** phase4_design.md §3.4 (`GET /api/cache/status` response shape used as basis for test endpoint), §3.5 (eviction endpoint), §7.1 (master `appsettings.json` `Cache.NasReadDelayMs` and `GcEnabled`)

**Test Design Reference:** phase4_test_design.md §4.2 (`GET /api/test/state/cache` response shape with `nasReadCount`, `activeReads`, `lastAccessed`), §4.3 (NAS read counter and `.nas-reads.json` persistence), §4.4 (`NasReadDelayMs` knob, applied to master `appsettings.json` in `TestClusterTopologyBuilder.WithMasterConfig`), §4.5 (`GET /api/test/state/agent` `transfers` array extensions), §4.6 (`TestMasterClient` Phase 4 additions), §4.7 (`TransferAssertions` static helpers), §5.1 and §5.2 (`MediumZip` and `OneMegabyteZip` fixtures; `PreparedBundles` extensions; `PreparedBundle.Files`), §8.1 (cache state in diagnostic bundle), §8.2 (active failure rules in diagnostic bundle), §8.3 (master cache directory copied to failure artifacts), §8.4 (agent `agent.db` copied via `VACUUM INTO`)

**Deliverables:**
- `GET /api/test/state/cache` endpoint on master: returns `CacheStateDump` with `entries: [{ bundleId, version, state, sizeBytes, filledFromNas, nasReadCount, activeReads, lastAccessed }]`, `totalEntries`, `totalSizeBytes`, `trashEntries`
- `CacheStateDump` and `CacheEntryDump` strongly-typed DTOs in `SyncSystem.Tests.Framework`
- `TestMasterClient.GetCacheStateAsync()` → `CacheStateDump`
- `TestMasterClient.ForceCacheRescanAsync()` — calls master's rescan endpoint to re-walk `bundles/` and update in-memory coordinator state (useful after manual cache mutations in tests)
- `TestClusterTopologyBuilder.WithMasterConfig(Action<MasterTestConfig> configure)` wires `Cache.NasReadDelayMs` and other test knobs into the generated `appsettings.json`; `MasterTestConfig.Cache.NasReadDelayMs` defaults to 0
- `TransferAssertions` static class: `AssertNasReadCountAsync(cluster, bundleId, version, expected)` — polls `GetCacheStateAsync()` until entry's `nasReadCount` equals expected or timeout; `AssertCacheStateAsync(cluster, bundleId, version, expectedState)` — asserts `state` field; `AssertJunctionPointsToExtractedAsync(cluster, agentId, bundleId, version)` — resolves junction target via `TestCluster.Fs` and asserts path ends with `extracted`
- `PreparedBundles.MediumZipAsync(cluster, bundleId, version, scope?)` — creates and publishes a zip containing 5 files totaling ~500 KB; `PreparedBundle` record gains `Files: IReadOnlyDictionary<string, byte[]>` (relative path → content)
- `PreparedBundles.OneMegabyteZipAsync(cluster, bundleId, version, scope?)` — creates and publishes a single ~1 MB file in a zip
- `TestCluster.Fs.AgentExtractedDir(agentId, bundleId, version)` → resolved path to `versions/{id}/{v}/extracted/`
- `TestCluster.Fs.AgentActiveJunction(agentId, bundleId)` → resolved path to `active/{bundleId}` junction
- `TestCluster.Fs.NasManifestPath(bundleId, version)` → path to NAS manifest (for tampering tests)
- Failure-capture hook extended: on test failure, copies master's `{CacheRoot}/bundles/` subtree to `_artifacts/{testName}-{ts}/master-cache/`; copies each agent's `agent.db` via `VACUUM INTO` to `_artifacts/{testName}-{ts}/agents/{agentId}/agent.db`
- Diagnostic bundle enrichment: `caches[]` field with all cache entries at capture time; `activeNetworkFailureRules[]` array with all active injection rules at capture time

**Success Conditions:**
- `TestMasterClient.GetCacheStateAsync()` called against a master with one fully cached entry returns `CacheStateDump.Entries.Single()` where `State == "Cached"` and `NasReadCount == 1`.
- `WithMasterConfig(c => c.Cache.NasReadDelayMs = 500)` causes the generated `appsettings.json` to contain `"NasReadDelayMs": 500` under the `Cache` key; the master process reads and applies this value.
- `TransferAssertions.AssertNasReadCountAsync(cluster, "Cfg-A", "v1", 1)` passes immediately when `nasReadCount == 1`; throws `XunitException` with the current cache state dump when the count differs.
- `TransferAssertions.AssertJunctionPointsToExtractedAsync` passes when junction resolves to `...versions/{id}/{v}/extracted`; fails with the actual path in the exception message otherwise.
- `PreparedBundles.MediumZipAsync` returns a `PreparedBundle` where `Files.Count == 5` and each `Files[path]` byte array matches what was extracted after a successful deploy.
- On test failure, `_artifacts/{testName}-{ts}/master-cache/bundles/` exists and contains the cache entries present at failure time; `agents/{agentId}/agent.db` is a valid SQLite file readable by `Microsoft.Data.Sqlite`.
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-009: Phase 4 Integration Tests
**Goal:** Implement the complete Phase 4 integration test suite covering all scenarios documented in phase4_test_design.md §6–§7: happy-path real transfer with extraction and junction verification, byte-range resume across network failure and multiple drops, master cache fill coalescing (CAL invariant) at 5 and 10 agents, master restart mid-fill and mid-transfer, per-file hash failure detection, tampered-manifest verification failure, combined coalescing-with-network-drop scenario, and the `POST /api/verify` smoke test.

**Design Reference:** phase4_design.md §1.3 (definition of done — the five operator-observable scenarios), §6 (agent state machine in Phase 4 with all state transitions), §11 (locked decisions governing test expectations: junction repoints to `extracted/`, `nasReadCount` is cumulative, verification tests use manifest tampering not byte injection)

**Test Design Reference:** phase4_test_design.md §6.1 (happy-path scenarios), §6.2 (cache fill coalescing / CAL invariant scenarios), §6.3 (byte-range resume scenarios), §6.4 (master restart scenarios), §6.5 (verification failure scenarios), §6.6 (junction and extraction behavior), §6.7 (concurrent multi-bundle deploys), §6.8 (network failure combined with coalescing), §7.1 (CAL invariant test code), §7.2 (byte-range resume test code), §7.3 (zip extraction verification test code), §7.4 (master restart mid-transfer test code), §7.5 (verification failure test code), §9 (CI/CD integration and run-tests script)

**Deliverables:**
- All tests in `SyncSystem.Tests/Phase4/` with `[Trait("Phase", "4")]` on every `[Fact]` and `[Theory]`
- `Transfer_HappyPath_SingleAgent_ReachesActive`: deploy `MediumZip` to 1 agent; assert all state transitions occur (`Queued → Transferring → Transferred → Verifying → Staged → ReadyToActivate → Active`); assert `nasReadCount == 1`
- `Extraction_PerFileContentMatchesOriginal`: per §7.3 — assert each file in `extracted/` matches `PreparedBundle.Files`; assert junction target; assert app-visible files readable through junction
- `Transfer_NetworkDropMidStream_ResumesViaByteRange`: per §7.2 — inject `Drop` at 500 KB, verify partial transfer observed (`bytesDownloaded > 400000`), verify agent reaches `Active`, verify `attempts >= 2`
- `Transfer_MultipleDrops_ResumesCumulatively`: inject `Drop` with `MatchCount: 3, AfterBytes: 200000`; verify agent eventually reaches `Active` after 3 interrupted transfers; staging file grows monotonically across retries
- `Transfer_PersistentDrop_ReachesTransferFailed`: inject `Drop` with `MatchCount: null`; verify agent exhausts retries and reports `TransferFailed`; intent visible as failed in `GET /api/intents/{id}`
- `Transfer_RuleRemoved_OperatorRetry_Succeeds`: inject `Drop`, wait for `TransferFailed`, remove rule, operator-retry intent, verify agent reaches `Active`
- `Cache_FillCoalescing_FiveAgentsOneNasRead`: 5 agents, `NasReadDelayMs=500`; assert all 5 `Active`; assert `nasReadCount == 1`
- `Cache_FillCoalescing_TenAgentsOneNasRead`: per §7.1 with N=10; all 10 `Active`; `nasReadCount == 1`
- `Cache_SecondDeployAfterFillComplete_NasReadCountUnchanged`: deploy Bundle-A to SIM-01, wait for `Active`; deploy Bundle-A to SIM-02; assert `nasReadCount` remains 1
- `Cache_TwoDifferentBundles_EachNasReadCountOne`: deploy two bundles simultaneously to 5 agents; assert two cache entries each with `nasReadCount == 1`
- `Master_RestartMidTransfer_AgentResumesAcrossRestart`: per §7.4 — `NasReadDelayMs=1000`; capture `bytesDownloaded` before restart; restart master; assert agent reaches `Active`; assert `nasReadCount == 1`
- `Master_CacheSurvivesRestart_NoNasRefill`: fill cache, restart master, deploy to a new agent; assert `nasReadCount` stays 1
- `Master_FillDirClearedOnStartup_NextRequestStartsFreshFill`: inject delay, start deploy, kill master mid-fill, restart; assert `_fill/{id}/{v}/` absent after restart; subsequent deploy succeeds
- `Extraction_TamperedManifest_ReportsVerificationFailed`: per §7.5 — flip one file's SHA-256 in NAS manifest, rescan, deploy; assert agent reaches `VerificationFailed`; assert `versions/{id}/{v}/` does not exist
- `Extraction_ExtraManifestEntry_ReportsVerificationFailed`: manifest declares file not in zip; assert `VerificationFailed` with detail naming the missing entry
- `Cache_StateDuringFill_ShowsFillingThenCached`: with `NasReadDelayMs=500`, deploy; while filling assert `state: "Filling"`; after complete `state: "Cached"`
- `Coalescing_WithNetworkDrop_FirstAgentResumesFourServedFromCache`: per §6.8 — 5 agents, `Drop` at 200 KB `MatchCount: 1`; assert all 5 `Active`; assert `nasReadCount == 1`
- `Verify_Command_ActiveBundle_PassesHashCheck`: after deploy reaches `Active`, issue `POST /api/verify`; assert intent result is `Success`
- `Phase2_StubEngine_NotRegistered`: verify `DirectHttpEngine` is the registered `ITransferEngine`; `DirectHttpEngine.MethodId == "DirectHttp"`
- CI/CD workflow file at `.github/workflows/phase4-tests.yml` per phase4_test_design.md §9.1
- `scripts/run-tests.ps1 -Phase 4` and `scripts/run-tests.ps1 -Phase 1-4` both succeed

**Success Conditions:**
- Every scenario row in phase4_test_design.md §6.1–§6.8 has at least one corresponding `[Fact]` or `[Theory]` method.
- `Transfer_NetworkDropMidStream_ResumesViaByteRange`: agent's staging file at the moment of drop is exactly `AfterBytes` bytes (±1 MB buffer); on retry, `Range: bytes={AfterBytes}-` is sent (verified via `GetStateAsync().Transfers[].BytesDownloaded`); agent reaches `Active`.
- `Cache_FillCoalescing_TenAgentsOneNasRead`: `CacheStateDump.Entries.Single(e => e.BundleId == "Cfg-A").NasReadCount == 1` after all 10 agents reach `Active`.
- `Extraction_TamperedManifest_ReportsVerificationFailed`: agent reaches `VerificationFailed`; `GetBundleStateAsync(bundleId).State == "VerificationFailed"`; `versions/{bundleId}/{version}/extracted/` does not exist on the agent's filesystem.
- `Master_RestartMidTransfer_AgentResumesAcrossRestart`: `bytesDownloaded` after restart is greater than `bytesBeforeRestart` (agent did not re-download from byte 0); final `nasReadCount == 1`.
- `Verify_Command_ActiveBundle_PassesHashCheck`: `GET /api/intents/{id}` returns `state: "Succeeded"` with no error detail.
- `dotnet test --filter Phase=4` selects all tests from this task and zero tests from Phases 1–3.
- Phase 1, 2, and 3 tests continue to pass: `dotnet test --filter Phase=1`, `--filter Phase=2`, `--filter Phase=3` all exit 0 (no regression from Phase 2 junction semantic changes).
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

### SYN-P4-010: Verify Command and Endpoint
**Goal:** Implement `POST /api/verify` on the master and the corresponding `Verify` command handler on the agent, enabling operators to trigger an on-demand integrity re-check of an `Active` bundle by re-hashing all extracted files against their manifest-recorded SHA-256 values.

**Design Reference:** phase4_design.md §8 (Verify intent: `POST /api/verify` request shape, intent lifecycle, operator endpoint), §6.2 (agent state machine `Verifying` state used for both initial and re-verification pass), §4.3 (per-file hash verification logic — same pipeline already implemented in SYN-P4-005 and reused here)

**Test Design Reference:** phase4_test_design.md §6.1 (`Verify_Command_ActiveBundle_PassesHashCheck` test scenario), §4.6 (`TestMasterClient.PostVerifyAsync(agentId, bundleId)`)

**Deliverables:**
- `POST /api/verify` endpoint on master: JSON body `{ "agentId": string, "bundleId": string }`; creates a `Verify` intent; dispatches `Verify` command to the agent via SignalR; returns HTTP 202 with `{ "intentId": string }`.
- `Verify` added to `CommandAction` enum.
- Agent `CommandHandler.HandleVerifyAsync`: re-runs the per-file hash check against the `extracted/` directory; on all-pass, transitions intent to `Succeeded`; on any hash mismatch, transitions to `VerificationFailed` and emits an operator-message warning naming each mismatched file.
- `POST /api/verify` validation: returns HTTP 400 if `agentId` unknown; returns HTTP 404 if bundle not found for that agent; returns HTTP 409 if bundle state is not `Active`.
- `TestMasterClient.PostVerifyAsync(string agentId, string bundleId, CancellationToken ct)` — calls the endpoint, returns `intentId`; used in SYN-P4-009 integration tests.

**Success Conditions:**
- `POST /api/verify` with a valid `agentId` + `bundleId` in `Active` state returns HTTP 202 with a non-empty `intentId`.
- `POST /api/verify` with an unknown `agentId` returns HTTP 400; with a non-`Active` bundle returns HTTP 409 with a descriptive error body.
- After the `Verify` command completes on an unmodified `Active` bundle, `GET /api/intents/{intentId}` returns `state: "Succeeded"` with no error detail.
- After the `Verify` command completes on a tampered `Active` bundle (one extracted file's bytes mutated on disk), `GET /api/intents/{intentId}` returns `state: "VerificationFailed"` naming the corrupted file in the error detail.
- `Verify_Command_ActiveBundle_PassesHashCheck` from phase4_test_design.md §6.1 passes.
- All Phase 4 integration tests pass: `dotnet test --filter Phase=4` exits 0 across 10 consecutive runs.

---

## Phase 5: Cascading via Segment Relays
**Design:** [phase5_design.md](phase5_design.md)
**Test Design:** [phase5_test_design.md](phase5_test_design.md)

---

### SYN-P5-001: Relay Data-Plane HTTP Listener
**Goal:** Implement the `RelayDataPlaneHost` — a slice-driven hosted service that starts a Kestrel listener on the relay's `dataPlaneUrl` port when the agent's slice has `isRelay: true`, serves bundle bytes from the relay cache via `GET /content/bundles/{bundleId}/{version}/{*path}`, and stops or restarts the listener when the slice changes. Add site-config validation rules for relay topology correctness.

**Design Reference:** phase5_design.md §2.1 (site config additions; validation rules: `isRelay` flag, `dataPlaneUrl` requirement, mutual exclusivity with `isMaster`, one relay per segment), §4.1 (relay process shape: `RelayDataPlaneHost`, `RelayCacheCoordinator`, directory layout with `relay-cache/` vs `versions/`), §4.2 (`RelayDataPlaneHost.ExecuteAsync`/`ReconcileAsync` lifecycle pseudocode), §4.3 (listener configuration: `0.0.0.0:{port}` binding, `Relay.BindAddress`, `MaxConcurrentFills`)

**Test Design Reference:** phase5_test_design.md §2.1 (relay process differences from regular agent: data-plane Kestrel, owns `CacheCoordinator`, receives `CacheWarm`), §4.1 (`AgentProcess.IsRelay`, `Port`, `TestApiPort`, `DataPlaneBaseUrl` fields), §3.3 (generated relay `agent.json` config shape: `IsRelay`, `DataPlaneUrl`, `Paths.RelayCacheRoot`, `Cache.*`)

**Deliverables:**
- `RelayDataPlaneHost : BackgroundService` in `SyncSystem.Agent`; always registered in DI; `ReconcileAsync` checks `slice.IsRelay` to decide whether to run
- Kestrel sub-application started on `dataPlaneUrl`'s port, bound to `0.0.0.0:{port}` by default; binding address overridable via `Relay.BindAddress` in `agent.json`; `Relay.MaxConcurrentFills` config key (default 2) passed to `RelayCacheCoordinator`
- `GET /content/bundles/{bundleId}/{version}/{*path}` endpoint: proxies into `RelayCacheCoordinator.ServeAsync`; uses `CountingFileResult` (phase5_design.md §7.2) to increment/decrement `activeReads`; supports `Range` header for byte-range serving; returns 404 if `NotCached`, 202 with `Retry-After: 1` if `Filling`
- `GET /api/cache/status` informational endpoint on relay's data-plane Kestrel (same shape as master's)
- Site-config validation additions per phase5_design.md §2.1: every `segments[].relayAgentId` references an agent with `isRelay: true` OR `isMaster: true`; every agent with `isRelay: true` has non-empty `dataPlaneUrl` parseable as an absolute HTTP URL; each segment has exactly one relay; an agent cannot be both `isRelay` and `isMaster`; returns HTTP 400 on any violation
- Slice lifecycle: `isRelay` false→true starts listener; true→false stops listener; `dataPlaneUrl` change while running stops old port and starts new port
- `agent.json` schema additions: `IsRelay`, `DataPlaneUrl`, `Paths.RelayCacheRoot`, `Cache.*` (relay cache options)
- When `Testing.Enabled == true`, relay's Kestrel also serves `/api/test/*` endpoints (same test-only infrastructure as master's compile-gated endpoints, phase5_test_design.md §2.1)
- Unit tests: `RelayHost_SliceWithIsRelay_StartsListener`; `RelayHost_SliceWithIsRelayFalse_DoesNotStart`; `RelayHost_SliceUrlChanges_RestartsListener`; `SiteConfig_RelayWithoutDataPlaneUrl_Returns400`; `SiteConfig_SegmentWithTwoRelays_Returns400`; `SiteConfig_AgentBothIsRelayAndIsMaster_Returns400`

**Success Conditions:**
- After a site-config reload that designates `REL-A1` as relay, `REL-A1`'s process binds to the declared `dataPlaneUrl` port; `GET {dataPlaneUrl}/content/bundles/{id}/{v}/bundle.zip` returns bytes from the relay cache when the entry is `Cached`.
- Site-config reload changing the relay's `dataPlaneUrl` causes the listener to stop on the old port and start on the new port without restarting the process.
- Site-config reload with `isRelay: false` for a previously-relay agent causes the listener to stop; `relay-cache/` files remain on disk.
- A config with two relays designated for one segment returns HTTP 400 naming the segment; the previous config remains in effect.
- A config with `isRelay: true` but missing `dataPlaneUrl` returns HTTP 400 naming the offending agent.
- `GET /content/bundles/{id}/{v}/bundle.zip` from the relay returns HTTP `206 Partial Content` for a valid `Range: bytes=N-` header when the entry is `Cached`.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-002: Relay Pull Cache
**Goal:** Implement the relay's `CacheCoordinator` backed by `MasterBundleSource` — an HTTP-based upstream source that pulls bundles from the master's data-plane URL with byte-range resume — by introducing the `IBundleSource` abstraction, adapting Phase 4's NAS reader as `NasBundleSource`, and implementing `MasterBundleSource` as the relay's upstream. The relay's cache root is `relay-cache/`, structurally identical to the master's but with `upstreamKind: "Master"` in the sidecar.

**Design Reference:** phase5_design.md §3.1 (relay cache directory structure: `bundles/`, `_fill/`, `_trash/`; `.upstream-reads.json` sidecar with `upstreamKind` field generalizing Phase 4's `.nas-reads.json`), §3.2 (`IBundleSource` interface; `NasBundleSource` adaptation; `MasterBundleSource` with byte-range resume), §3.3 (fill coalescing carries forward unchanged at relay layer), §3.4 (in-flight coalescing across multiple relays pulling same bundle from master simultaneously), §4.1 (`relay-cache/` separate from `versions/`; relay startup scan)

**Test Design Reference:** phase5_test_design.md §2.1 (relay owns `CacheCoordinator` with `IBundleSource` pointing at master; relay has no app workload in `versions/`), §2.2 (cascade fill invariant table), §4.3 (generalized `CacheEntry` with `UpstreamKind` and `UpstreamReadCount` replacing `nasReadCount`; test assertion pattern for master and relay), §3.3 (relay `agent.json` config: `Paths.RelayCacheRoot`, `Cache.UpstreamReadDelayMs` test knob)

**Deliverables:**
- `IBundleSource` interface per phase5_design.md §3.2: `ManifestUrl`, `CopyManifestAsync`, `CopyArchiveAsync`, `CopyRawAsync`
- `NasBundleSource : IBundleSource` — Phase 4's `INasReader` adapted to the new interface; master's DI registration unchanged; no behavior change
- `MasterBundleSource : IBundleSource` — uses the same `HttpClient` as `DirectHttpEngine`; pulls `manifest.json` and `bundle.zip` from master's data-plane URL; supports `Range` header and byte-range resume on `IOException` or timeout
- `CacheCoordinator` refactored to accept `IBundleSource` in constructor; all fill paths call `IBundleSource.Copy*Async` instead of hardcoded NAS reader; master passes `NasBundleSource`, relay passes `MasterBundleSource`
- Sidecar file `.upstream-reads.json` with fields `upstreamKind` ("Nas" for master, "Master" for relay) and `upstreamReadCount`; `.nas-reads.json` accepted as synonym on read for backwards compatibility
- `RelayCacheRoot` configured as `{DataRoot}/relay-cache`; coordinator uses this root exclusively; relay's `versions/` root is untouched
- Relay startup scan: marks `Cached` for every `bundles/{id}/{v}/` found in `relay-cache/`; deletes any `_fill/{id}/{v}/` (crash leftovers); deletes `_trash/*` older than `TrashRetentionHours`
- `Cache.UpstreamReadDelayMs` config knob on relay (analogous to `NasReadDelayMs` on master): delays upstream fill; enables coalescing tests
- Unit tests: `MasterBundleSource_CopiesArchive_SuccessfulFill`; `MasterBundleSource_ConnectionDropMidFill_ByteRangeResume`; `CacheCoordinator_NasBundleSource_WritesUpstreamKindNas`; `CacheCoordinator_MasterBundleSource_WritesUpstreamKindMaster`; `RelayCacheCoordinator_StartupScan_MarksCachedEntries`; `RelayCacheCoordinator_StartupScan_DeletesLeftoverFillDirs`

**Success Conditions:**
- After a relay fills a bundle entry: `relay-cache/bundles/{id}/{v}/manifest.json`, `bundle.zip`, and `.upstream-reads.json` (with `upstreamKind: "Master"`, `upstreamReadCount: 1`) exist; `relay-cache/_fill/{id}/{v}/` does not exist.
- Master cache entry sidecar contains `upstreamKind: "Nas"`, `upstreamReadCount: 1`; this is unchanged from Phase 4.
- Relay restart with intact `relay-cache/bundles/{id}/{v}/`: coordinator marks entry `Cached` without re-pulling; `upstreamReadCount` stays 1.
- Relay restart with `relay-cache/_fill/{id}/{v}/` present: directory deleted on startup; subsequent agent request triggers fresh fill.
- 10 agents simultaneously requesting the same uncached bundle from relay: relay fills exactly once from master (`relay.upstreamReadCount == 1`); master fills exactly once from NAS (`master.upstreamReadCount == 1`).
- Two relays simultaneously pulling the same uncached bundle from master (with `NasReadDelayMs=500`): master's coordinator runs one fill; both relays receive bytes from the same fill; `master.upstreamReadCount == 1`.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-003: Presence-Aware Slice Computation
**Goal:** Extend the master's slice computation so that each non-relay, non-master agent's `dataSource.url` points to its segment's relay when the relay is `Online` and falls back to the master URL when the relay is `Unreachable`; fire `ConfigUpdate` to affected agents whenever relay presence changes, with a 2-second coalesce window to suppress update storms from rapidly flapping relays.

**Design Reference:** phase5_design.md §2.2 (`ComputeDataSource` pseudocode with all five cases: isMaster, isRelay, relay==master, relayPresence==Online, fallback to master), §2.3 (new `ConfigUpdate` triggers: relay `OnConnectedAsync`/`OnDisconnectedAsync`; `FleetState.UpdatePresence` event; 2-second coalesce window), §2.4 (agent reads `dataSource.url` fresh per transfer attempt; `Stage` command loses `SourceUrl`), §2.5 (bootstrap order: offline agents receive correct slice on next `Register`)

**Test Design Reference:** phase5_test_design.md §2.3 (`AgentSlice.DataSource` JSON shape: `kind`, `url`, `relayAgentId`), §4.6 (`DataSource` record with `Kind`, `Url`, `RelayAgentId?`), §6.4 (presence-aware slice scenarios), §7.3 (`Slice_RelayPresenceChange_PushedWithThrottling` code)

**Deliverables:**
- `DataSource` sealed record: `string Kind` ("Relay" or "Master"), `string Url`, `string? RelayAgentId` (non-null when Kind=Relay)
- `AgentSlice` gains `DataSource DataSource` field; replaces the static Phase 3 `dataSource.url` string
- `ComputeDataSource(AgentDescriptor agent)` on `ConfigPushService` (or `SliceComputer`) implementing the five-branch logic from phase5_design.md §2.2
- `FleetState.UpdatePresence(agentId, PresenceState)` raises `IPresenceChanged` event; `ConfigPushService` subscribes; on presence change for a relay agent, recomputes slices for all non-relay agents in that segment and enqueues `ConfigUpdate`
- Presence-change coalescing: per-segment `CancellationTokenSource` reset on each new presence event within the 2-second window; slice push deferred until the window expires; a relay that connects and disconnects within the window produces at most one `ConfigUpdate` per affected agent
- `ConfigUpdate` payload includes the full current `DataSource`; agents replace their slice's `DataSource` on receipt
- Agent's `DirectHttpEngine` reads `_slice.Current.DataSource.Url` at the start of each transfer attempt; does not cache the URL across attempts; on empty/invalid URL reports `Stage` intent `Failed` with "no valid dataSource in slice"
- `GET /api/agents/{agentId}/slice` response includes `dataSource` with all three fields
- Unit tests: `ComputeDataSource_RelayOnline_ReturnsRelayKind`; `ComputeDataSource_RelayUnreachable_ReturnsMasterKind`; `ComputeDataSource_MasterSegment_AlwaysMasterKind`; `ComputeDataSource_RelayIsMasterAgent_ReturnsMasterKind`; `PresenceChange_CoalescedWithin2s_ProducesAtMostOneConfigUpdate`

**Success Conditions:**
- Agent in a non-master segment with relay `Online`: `dataSource.kind == "Relay"` and `dataSource.url == relay's dataPlaneUrl` and `dataSource.relayAgentId == relay's agentId`.
- Agent in the master's own segment: `dataSource.kind == "Master"` always, regardless of any relay's presence state.
- Graceful relay stop: within 5 seconds of relay's SignalR disconnect, affected agents receive a `ConfigUpdate`; slice flips to `dataSource.kind == "Master"`.
- Relay reconnect: within 5 seconds of relay's SignalR reconnect, affected agents receive a `ConfigUpdate`; slice flips back to `dataSource.kind == "Relay"`.
- Relay flaps Online → Offline → Online within 1 second: agents receive at most 2 `ConfigUpdate` messages for the entire flap sequence.
- An agent offline during a relay presence change receives the correct current slice on its next `Register` call without a separate `ConfigUpdate`.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-004: Cascade Fill Path
**Goal:** Wire the complete master → relay → agent cascade so that NAS bundle bytes flow: NAS → master's `CacheCoordinator` (via `NasBundleSource`) → relay's `CacheCoordinator` (via `MasterBundleSource`) → agent's `DirectHttpEngine` reading `dataSource.url` from slice per attempt. Relays have no `NasRoot` configured; `Stage` command no longer carries `SourceUrl`.

**Design Reference:** phase5_design.md §3.1 (end-to-end fill cascade walkthrough; subsequent agents served from warm relay cache), §3.3 (concurrent fill coalescing at each layer), §3.4 (in-flight coalescing when two relays pull same bundle from master simultaneously; coalescing works regardless of cascade depth), §9.1 (`Stage` command `SourceUrl` field removed; agent reads from slice)

**Test Design Reference:** phase5_test_design.md §2.2 (cascade fill invariant table: `nasReadCount=1`, each relay's `upstreamReadCount=1`, total master→relay = S, total relay→agent = sum of agents-per-segment), §6.1 (basic cascade scenarios: 1 agent, 2 agents same segment, 10 agents with relay-side coalescing), §6.2 (multi-segment CAL invariant scenarios), §7.1 (cascade CAL invariant test code)

**Deliverables:**
- Relay startup config enforcement: `Paths.NasRoot` absent on relay; any code path accessing `NasRoot` on a relay fails fast with a `ConfigurationException` at startup (message names the field)
- `Command` record: `SourceUrl` field removed; SignalR/proto schema updated; agents that receive a `Stage` command without `SourceUrl` read `slice.Current.DataSource.Url`
- Agent `StateMachineRunner.HandleStageAsync`: reads `slice.Current.DataSource.Url` at the start of each transfer attempt; constructs `manifestUrl` and `archiveUrl` from this base URL
- Relay's `MasterBundleSource` configured with the master's `dataPlaneUrl` sourced from the relay's own slice (relay's `dataSource` always points to master per `ComputeDataSource`)
- Relay's data-plane `GET /content/bundles/{id}/{v}/{*path}` endpoint: calls `_coordinator.EnsureCachedAsync(bundleId, version)` then serves from `relay-cache/bundles/{id}/{v}/`; HTTP 202 with `Retry-After: 1` while fill is in progress
- Integration test: 10 agents in one segment with `Cache.UpstreamReadDelayMs=500` on relay — all 10 reach `Active`; relay's `upstreamReadCount == 1` (relay-side coalescing confirmed); master's `upstreamReadCount == 1`
- Unit tests: `Agent_StageCommand_ReadsDataSourceFromSlice`; `Relay_NasRootPresent_ThrowsOnStartup`; `CascadeFill_TwoRelaysSameBundleSimultaneous_OneNasRead`

**Success Conditions:**
- Single agent in non-master segment: master cache `upstreamKind: "Nas"`, `upstreamReadCount: 1`; relay cache `upstreamKind: "Master"`, `upstreamReadCount: 1`; agent reaches `Active`.
- 10 agents same segment with `UpstreamReadDelayMs=500`: all 10 `Active`; relay `upstreamReadCount == 1`; master `upstreamReadCount == 1`.
- 2-segment fleet deploy (3 agents per segment): `master.upstreamReadCount == 1`; each relay's `upstreamReadCount == 1`; all 6 agents `Active`.
- Two relays pulling same uncached bundle simultaneously (with `NasReadDelayMs=500`): master's `upstreamReadCount == 1`; both relays' `upstreamReadCount == 1`.
- Relay with `Paths.NasRoot` present in config: process startup emits a `ConfigurationException` and exits; the relay does not bind its Kestrel port.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-005: Proactive Relay Cache Warming
**Goal:** Implement `CacheWarm` as a first-class `CommandAction` and `IntentKind`; when the master dispatches `Stage` commands to agents in a non-master segment it also creates one `CacheWarm` intent per distinct non-master-segment relay and dispatches it in parallel; the relay's `CacheWarm` handler calls `EnsureCachedAsync` and acknowledges on completion; `CacheWarm` intents are first-class: persisted in master snapshot, visible in `GET /api/intents`, cancellable.

**Design Reference:** phase5_design.md §5.1 (latency problem motivating proactive warming), §5.2 (`CacheWarm` command shape, `CommandAction.CacheWarm`, relay handler), §5.3 (when master sends warm commands: `pendingWarms.Distinct()`, parallel with Stage dispatches; master-segment skipped), §5.4 (operator visibility; CacheWarm failure does not block agent Stage), §9.2 (`HandleCacheWarmAsync` pseudocode), §9.3 (`IntentKind.CacheWarm`), §9.4 (snapshot schema version 2 → 3; silent migration of old snapshots)

**Test Design Reference:** phase5_test_design.md §2.4 (`CacheWarm` intent observability: `kind`, `agentId`, `bundleId`, `version`, `state`, `createdAt`, `completedAt`), §4.5 (CacheWarm intent in `GET /api/intents`), §6.3 (CacheWarm intent scenarios), §7.5 (`Deploy_NonMasterSegment_CreatesCacheWarmIntent` test code)

**Deliverables:**
- `CommandAction.CacheWarm` enum value added to the shared command model
- `IntentKind.CacheWarm` enum value; `master-state.json` schema version bumped 2 → 3; silent migration: version-2 snapshots load without error, `CacheWarm` intents absent from pre-existing state
- `CacheWarm` intent type: fields `bundleId`, `version`, `agentId` (the relay); state machine `Queued → Dispatched → Complete | Failed | Cancelled`; persisted in master snapshot alongside `Deploy` intents
- Master deploy-intent resolution: for each distinct non-master-segment relay implied by the resolved agent set, create exactly one `CacheWarm` intent and dispatch it in parallel with `Stage` dispatches; relays in the master's own segment are skipped
- Relay `StateMachineRunner.HandleCacheWarmAsync`: calls `_relayCache.EnsureCachedAsync(bundleId, version, ct)`; on success acks `AckResult.Complete`; on exception acks `AckResult.Failed` with message; marks command done in `agent.db`; does not interact with `BundleState` table
- `GET /api/intents` includes `CacheWarm` intents; operator `DELETE /api/intents/{id}` cancels a pending/in-flight `CacheWarm` via `CancellationToken`; already-complete intents: cancel is a no-op returning 200
- `TestMasterClient.GetCacheWarmIntentsAsync(agentId?, ct)` convenience method filtering `GET /api/intents` by `kind == "CacheWarm"`
- Unit tests: `MasterDeploy_NonMasterSegment_CreatesCacheWarmIntent`; `MasterDeploy_MasterSegmentOnly_NoCacheWarmIntent`; `MasterDeploy_TwoSegmentsSameRelay_ExactlyOneWarmIntent`; `Relay_CacheWarmCommand_EnsuresCachedAndAcksComplete`; `CacheWarmIntent_CancelMidFill_AbortsAndReportsSuccess`

**Success Conditions:**
- Multi-segment fleet deploy (2 non-master segments): exactly 2 `CacheWarm` intents in `GET /api/intents`; each targets the correct relay `agentId`; both reach `Complete` within the deploy duration.
- Deploy targeting agents only in the master's own segment: 0 `CacheWarm` intents created.
- `CacheWarm` intent failure (relay killed before fill completes): intent reaches `Failed`; agents in the affected segment receive `Stage` commands; agents fall back to master via slice failover; deploy continues to completion.
- Relay's cache entry is `Cached` before the first agent's transfer attempt begins (when warming finishes before agent startup latency): verifiable by checking relay cache state after `CacheWarm` intent reaches `Complete` and before any work agent reaches `Transferring`.
- Cancelling a `CacheWarm` intent mid-fill: relay's fill is interrupted; `relay-cache/_fill/{id}/{v}/` is deleted; intent state is `Cancelled`.
- Phase 4 `master-state.json` (schema version 2) loads without error on a Phase 5 master; existing intents are preserved; no `CacheWarm` intents appear from the old snapshot.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-006: Relay Cache Disk-Watermark LRU GC
**Goal:** Implement disk-watermark-driven LRU eviction on relays: after each fill completes, if total relay cache disk usage exceeds `WatermarkPercent` of `MaxCacheGB`, evict cache entries in LRU order (by `lastAccessedAt`) skipping entries with `activeReads > 0` or younger than `MinCacheAge`, moving evictees to `_trash/` and deleting them after `TrashRetentionHours`. The same eviction code is wired on the master but gated off by `Cache.GcEnabled` (false on master, true on relays).

**Design Reference:** phase5_design.md §7.1 (eviction policy; three skip rules), §7.2 (`CountingFileResult`; `CacheEntryHandle.ActiveReads` increment/decrement; `LastAccessedAt` updated on each serve), §7.3 (`EvictIfOversizedAsync` pseudocode; `Directory.Move` to `_trash/{yyyyMMddHHmmss}-{id}-{v}/`; `OperatorMessage.Warning` if still over target), §7.4 (trash cleanup `BackgroundService`; hourly sweep), §7.5 (GC enabled on relays, disabled on master; `Cache.GcEnabled` flag), §7.6 (full `Cache` config schema)

**Test Design Reference:** phase5_test_design.md §4.7 (relay cache GC test knobs: `MaxCacheGB: 0.1`, `MinCacheAgeMinutes: 0`, `TrashRetentionHours: 0.0167`; combined usage to force fast eviction), §5.2 (`RelayCacheFixtures.FillRelayCacheToCapacityAsync`), §6.6 (GC scenario table), §7.4 (`RelayCache_OverWatermark_LRUEviction` test code)

**Deliverables:**
- `CacheEntryHandle` gains `int ActiveReads` (Interlocked increment/decrement) and `DateTimeOffset LastAccessedAt` (updated in serve finally block)
- `CountingFileResult : IResult` wrapping `Results.File(path, enableRangeProcessing: true)`; increments `handle.ActiveReads` before streaming; decrements and updates `handle.LastAccessedAt` in finally
- `EvictIfOversizedAsync()` called by `CacheCoordinator` after each successful fill: selects `Cached` entries with `ActiveReads == 0` and `age >= MinCacheAge`, sorted by `LastAccessedAt` ascending; evicts until `totalBytes <= targetBytes`; moves each evictee to `_trash/{yyyyMMddHHmmss}-{bundleId}-{version}/` via `Directory.Move`; removes entry from in-memory map; logs each eviction; enqueues `OperatorMessage.Warning` if still over target after exhausting all candidates
- `TrashCleanupService : BackgroundService` sweeps `_trash/` every hour (configurable via `Cache.TrashSweepIntervalSeconds`; tests set to 5 s); deletes directories older than `TrashRetentionHours`
- `Cache.GcEnabled` config flag: defaults `true` on relay, `false` on master; `EvictIfOversizedAsync` returns immediately when `false`
- `Cache.UpstreamReadDelayMs` knob on relay (mirrors master's `NasReadDelayMs`): delays upstream reads; used in coalescing-under-eviction tests
- `RelayCacheFixtures.FillRelayCacheToCapacityAsync(cluster, relayAgentId, bundleCount)`: publishes `bundleCount` small bundles, deploys each to one agent in the relay's segment, waits for all to be `Cached` on relay; returns when relay is near watermark
- Unit tests: `Eviction_OldestEntryEvictedFirst`; `Eviction_ActiveReadsEntrySkipped`; `Eviction_MinCacheAgeRespected`; `TrashCleanup_OldEntries_Deleted`; `GcDisabled_MasterConfig_NoEviction`; `EvictionInsufficient_ProducesOperatorWarning`

**Success Conditions:**
- Relay with `MaxCacheGB=0.005` (5 MB) and `WatermarkPercent=80` after 10 sequential 1 MB bundle deploys: `relay-cache` total size ≤ 4 MB; oldest LRU entries evicted to `_trash/`; most-recently-accessed entries remain `Cached` in `bundles/`.
- An entry with `ActiveReads > 0` (response streaming in progress) is never evicted: inject a response delay so a serve is in-flight during an eviction round; verify the in-flight entry stays in `bundles/`.
- `MinCacheAgeMinutes=5` (default): entries cached less than 5 minutes ago are not selected for eviction even if they are the LRU candidates.
- `MinCacheAgeMinutes=0` (test override): entries are immediately eligible; eviction round clears oldest-accessed entries first.
- After eviction, `_trash/{ts}-{id}-{v}/` directories are present; after `TrashRetentionHours` elapses and cleanup runs, `_trash/` is empty.
- Master with `GcEnabled: false`: cache growing past watermark does not trigger eviction; no entries appear in `_trash/`.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-007: CAL Validation
**Goal:** Implement the `CalValidation` test helper providing four automated in-process assertions that together confirm the CAL invariant — NAS read exactly once (master sidecar), relay read master exactly once (relay sidecar confirming no SMB), no relay has `NasRoot` configured, and all `CacheWarm` intents completed — and produce a human-readable operational runbook documenting the manual five-test SMB session count procedure.

**Design Reference:** phase5_design.md §8.1 (CAL invariant: 1 SMB session to NAS, 0 from relays/nodes, all inter-machine transport is HTTP), §8.2 (five-test procedure: NAS SMB session count, no SMB from nodes, no SMB from relays, HTTP traffic shape, cache hit ratio), §8.3 (operational acceptance sign-off table), §8.4 (failure remediation: stale `net use` mappings, service-account interactive sessions)

**Test Design Reference:** phase5_test_design.md §1.2 (manual `Get-SmbSession` count deferred — not automated in tests; CAL property validated via `upstreamReadCount` sidecars and relay config inspection), §2.2 (cascade fill invariant confirming `upstreamKind: "Master"` on relay means relay never spoke SMB), §2.3 (relay sidecar `upstreamKind: "Master"` as the architectural proof of no-SMB-from-relay)

**Deliverables:**
- `CalValidation` static class in `SyncSystem.Tests.Framework`:
  - `AssertNasSeenOnce(CacheStateDump masterCache, string bundleId, string version)` — asserts `UpstreamReadCount == 1` and `UpstreamKind == "Nas"` on the matching master cache entry; throws `XunitException` naming actual values on failure
  - `AssertRelaySeenMasterOnce(CacheStateDump relayCache, string bundleId, string version)` — asserts `UpstreamReadCount == 1` and `UpstreamKind == "Master"` on the relay cache entry; a value of `"Nas"` for `UpstreamKind` causes a descriptive failure indicating the relay spoke SMB directly
  - `AssertNoNasRootOnRelay(TestCluster cluster)` — reads each relay process's generated `agent.json` and asserts `Paths.NasRoot` is absent or null; fails naming any relay that has a non-null `NasRoot`
  - `AssertCacheWarmIntentsComplete(IReadOnlyList<IntentSummary> warmIntents, int expectedCount)` — asserts `warmIntents.Count == expectedCount` and all entries have `State == "Complete"`; fails naming any non-complete intent
  - `ValidateCalInvariant(TestCluster cluster, ITestOutputHelper output, string bundleId, string version, string[] relayIds)` — calls all four assertions in sequence; prints a pass/fail table to `output`; throws `AggregateException` collecting all failures if multiple assertions fail
- Operational runbook: `doc/cal-validation-runbook.md` documenting all five manual tests from phase5_design.md §8.2 including exact PowerShell commands (`Get-SmbSession`, `Get-SmbConnection`, Kestrel access-log inspection), expected outputs, and the sign-off table from §8.3; remediation steps from §8.4
- Unit tests: `CalValidation_NasSeenOnce_PassesCorrectEntry`; `CalValidation_NasSeenOnce_FailsWrongUpstreamKind`; `CalValidation_RelaySeenMasterOnce_FailsWhenKindIsNas`; `CalValidation_NoNasRoot_FailsWhenRelayHasNasRoot`; `CalValidation_WarmIntents_FailsOnNonCompleteIntent`

**Success Conditions:**
- `AssertNasSeenOnce` passes when the master cache entry has `UpstreamReadCount == 1` and `UpstreamKind == "Nas"`; throws `XunitException` with the actual count and kind when either condition fails.
- `AssertRelaySeenMasterOnce` passes when relay cache entry has `UpstreamReadCount == 1` and `UpstreamKind == "Master"`; throws with diagnostic when `UpstreamKind == "Nas"` (relay spoke SMB directly — architectural violation).
- `AssertNoNasRootOnRelay` passes when all relay `agent.json` files have no `Paths.NasRoot` key or a null value; throws naming the offending relay when any relay has a non-null `NasRoot`.
- `AssertCacheWarmIntentsComplete` passes when `warmIntents.Count == expectedCount` and all are `Complete`; throws naming any intent still `Dispatched` or `Failed`.
- `ValidateCalInvariant` used in the multi-segment cascade test: all four assertions pass after a `TwoSegments` or `FullCascade` deploy, confirming the NAS saw exactly 1 SMB session equivalent per the sidecar-based proxy measure.
- `doc/cal-validation-runbook.md` exists and contains all five PowerShell procedures and the sign-off table from phase5_design.md §8.3.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-008: Test Framework Phase 5 Additions
**Goal:** Extend the test framework with all Phase 5 infrastructure: multi-segment topology builder extensions (`WithSegment`, `WithRelay`, pre-built templates), relay-awareness in `AgentProcess` and `TestCluster`, relay-specific config generation, generalized `CacheEntry` DTO with `UpstreamKind`/`UpstreamReadCount`, `CacheWarm` intent observability, relay failure injection support, `AgentSlice.DataSource` assertions, and per-relay failure-capture artifacts.

**Design Reference:** phase5_design.md §7.6 (relay `Cache` config schema: all production and test knobs), §10.2 (`GET /api/relays/status` aggregated endpoint shape)

**Test Design Reference:** phase5_test_design.md §3.1 (topology builder extensions with validation rules), §3.2 (pre-built templates: `OneSegmentWithRelay`, `TwoSegments`, `FullCascade`), §3.3 (generated relay `agent.json`), §4.1 (`AgentProcess` relay fields), §4.2 (`TestCluster.Relays`, `WorkAgents`, `Relay(agentId)`), §4.3 (generalized `CacheEntry`), §4.4 (relay failure injection), §4.5 (`CacheWarm` intent observability), §4.6 (`AgentSlice.DataSource`), §4.7 (GC test knobs), §4.8 (`TestMasterClient` Phase 5 additions), §5.1 (reused fixtures), §5.2 (`RelayCacheFixtures`), §8.1 (relay state in diagnostic bundle), §8.2 (per-relay failure-capture), §8.3 (slice update trace in agent state dump)

**Deliverables:**
- `TopologyBuilder.WithSegment(segmentId, relayAgentId?)` — declares a segment; `Build()` validates all agent `segmentId` references are declared
- `TopologyBuilder.WithRelay(agentId, segmentId, port?, testApiPort?)` — for relays `testApiPort == port`; relay `agent.json` has no `Paths.NasRoot`; has `Cache.*` knobs
- `TestClusterTopologyBuilder.OneSegmentWithRelay(int agentCount)`, `TwoSegments(int agentsA, int agentsB)`, `FullCascade(int segmentCount, int agentsPerSegment)` static factory methods
- `AgentProcess` additions: `bool IsRelay`, `string DataPlaneBaseUrl` ($"http://127.0.0.1:{Port}"), `int TestApiPort` (== `Port` for relays; separate for non-relays)
- `TestCluster` additions: `IReadOnlyList<AgentProcess> Relays`, `IReadOnlyList<AgentProcess> WorkAgents`, `AgentProcess Relay(string agentId)`; `AgentClient(id)` selects `TestApiBaseUrl` = `DataPlaneBaseUrl` for relay agents
- `TestClusterTopologyBuilder.WithRelayConfig(agentId, Action<RelayTestConfig> configure)` — wires per-relay cache test knobs into generated config; `RelayTestConfig.Cache` fields: `UpstreamReadDelayMs`, `MaxCacheGB`, `WatermarkPercent`, `MinCacheAgeMinutes`, `TrashRetentionHours`, `TrashSweepIntervalSeconds`
- `CacheEntry` DTO updated: `string UpstreamKind`, `int UpstreamReadCount` replace `NasReadCount`; add `int ActiveReads`, `DateTimeOffset? LastAccessed`, `DateTimeOffset? FilledAt`; `CacheStateDump.TotalSizeBytes` present
- `TestAgentClient.GetCacheStateAsync()` — works for relay agents (calls relay's `/api/cache/status` on `DataPlaneBaseUrl`)
- `TestAgentClient.GetSliceAsync()` — returns `AgentSlice` with `DataSource` field (`Kind`, `Url`, `RelayAgentId`)
- `TestMasterClient.GetCacheWarmIntentsAsync(string? agentId, CancellationToken ct)` — filters `GET /api/intents` by `kind == "CacheWarm"`
- `TestMasterClient.GetRelaysStatusAsync(CancellationToken ct)` — calls `GET /api/relays/status`; returns `RelayStatusDump` per phase5_test_design.md §4.8
- Relay failure injection: `TestAgentClient(relayId).InjectNetworkFailureAsync(rule)` targets relay's Kestrel data-plane (failure injection middleware registered on relay when `Testing.Enabled`); same `NetworkFailureRule` type as Phase 4
- `RelayCacheFixtures.FillRelayCacheToCapacityAsync(TestCluster cluster, string relayAgentId, int bundleCount)` per phase5_test_design.md §5.2
- `CalValidation` static helper (as specified in SYN-P5-007)
- Failure-capture hook: on test failure, copies each relay's `relay-cache/bundles/` subtree and `agent.db` to `_artifacts/{testName}-{ts}/machines/{relayId}/relay-cache/` and `.../agent.db`
- Diagnostic bundle additions: `relays[]` array per §8.1; per-agent state includes `recentSliceChanges[]` and `configUpdatesReceived` per §8.3

**Success Conditions:**
- `TestClusterTopologyBuilder.TwoSegments(2, 2)` produces topology with 1 master, 2 relays, 4 work agents; `cluster.Relays.Count == 2`; `cluster.WorkAgents.Count == 4`.
- `FullCascade(5, 4)` produces 1 master + 5 relays + 20 work agents; `cluster.Agents.Count == 26`.
- Generated relay `agent.json` has `IsRelay: true`, `DataPlaneUrl` on the assigned port, `Paths.RelayCacheRoot` set, and no `Paths.NasRoot`.
- `TestAgentClient.GetCacheStateAsync()` on a relay returns `CacheStateDump` where all entries have `UpstreamKind == "Master"`.
- `TestAgentClient.GetCacheStateAsync()` on the master returns entries with `UpstreamKind == "Nas"`.
- `WithRelayConfig("REL-A", c => c.Cache.MaxCacheGB = 0.005)` produces relay `agent.json` with `Cache.MaxCacheGB == 0.005`.
- `TestAgentClient.GetSliceAsync()` on a work agent in a non-master segment returns `DataSource.Kind == "Relay"` when the relay is `Online`.
- On test failure in a `TwoSegments` topology, `_artifacts/` contains `machines/REL-A/relay-cache/bundles/` and `machines/REL-B/relay-cache/bundles/`.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-009: Phase 5 Integration Tests
**Goal:** Implement the complete Phase 5 integration test suite covering all scenarios documented in phase5_test_design.md §6–§7: single-segment cascade (1, 2, 10 agents), multi-segment CAL invariant (2 and 3 segments), CacheWarm intent dispatch and completion, presence-aware slice (online, offline, flap throttling), relay failover mid-transfer with byte-range resume, relay cache LRU eviction, per-relay failure injection isolation, relay restart resilience, and the CAL property validated end-to-end via `CalValidation.ValidateCalInvariant`.

**Design Reference:** phase5_design.md §11.1–§11.6 (acceptance test tables per feature area), §1.3 (definition of done: relay serving; NAS sees 1 SMB; relay failover; LRU eviction; CAL validation passes)

**Test Design Reference:** phase5_test_design.md §6.1 (basic cascade scenarios), §6.2 (multi-segment CAL invariant scenarios), §6.3 (CacheWarm intent scenarios), §6.4 (presence-aware slice scenarios), §6.5 (relay failover mid-transfer scenarios), §6.6 (relay cache GC scenarios), §6.7 (per-relay failure injection scenarios), §7.1 (`Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment` code), §7.2 (`RelayFailover_MidTransfer_AgentResumesAgainstMaster` code), §7.3 (`Slice_RelayPresenceChange_PushedWithThrottling` code), §7.4 (`RelayCache_OverWatermark_LRUEviction` code), §7.5 (`Deploy_NonMasterSegment_CreatesCacheWarmIntent` code)

**Deliverables:**
- All tests in `SyncSystem.Tests/Phase5/` with `[Trait("Phase", "5")]` on every `[Fact]` and `[Theory]`
- `Cascade_SingleAgent_RelayServes_NasReadOnce`: `OneSegmentWithRelay(1)` — agent `Active`; `master.UpstreamReadCount == 1`; `REL-A.UpstreamReadCount == 1`; relay cache entry `Cached`
- `Cascade_TwoAgentsSameSegment_RelayServesEach_UpstreamReadOnce`: `OneSegmentWithRelay(2)` — both `Active`; relay `UpstreamReadCount == 1`; master `UpstreamReadCount == 1`
- `Cascade_TenAgentsSameSegment_RelaySideCoalescing`: `OneSegmentWithRelay(10)` with `UpstreamReadDelayMs=500` — all 10 `Active`; relay `UpstreamReadCount == 1`; master `UpstreamReadCount == 1`
- `Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment`: per §7.1 — `TwoSegments(3, 3)` with delays; all 6 `Active`; `master.UpstreamReadCount == 1`; `REL-A.UpstreamReadCount == 1`; `REL-B.UpstreamReadCount == 1`; 2 CacheWarm intents `Complete`; `CalValidation.ValidateCalInvariant` passes
- `Cascade_ThreeSegments_FullCascadeCAL`: `FullCascade(3, 3)` — all 9 work agents `Active`; each of 3 relays' `UpstreamReadCount == 1`; master `UpstreamReadCount == 1`; `CalValidation.ValidateCalInvariant` passes
- `Cascade_MasterSegmentAgent_PullsDirectlyFromMaster`: custom topology with 1 agent in master-segment + 1 non-master segment with 2 agents — master-segment agent's `DataSource.Kind == "Master"`; non-master agents' `DataSource.Kind == "Relay"`; master `UpstreamReadCount == 1`
- `CacheWarm_TwoSegmentDeploy_TwoIntentsCreatedAndComplete`: `TwoSegments(1, 1)` — exactly 2 `CacheWarm` intents; each targets correct relay; both `Complete`
- `CacheWarm_MasterSegmentOnly_ZeroWarmIntents`: agents only in master-segment — `GetCacheWarmIntentsAsync()` returns empty list
- `CacheWarm_RelayKilledBeforeWarmCompletes_AgentsFallBackToMaster`: relay killed mid-fill for CacheWarm; slice flips to master; all agents reach `Active` via master; master `UpstreamReadCount == 1`
- `Slice_AgentInNonMasterSegment_InitialSliceHasRelayKind`: `OneSegmentWithRelay(1)` after startup — `DataSource.Kind == "Relay"`, `DataSource.RelayAgentId == "REL-A"`
- `Slice_RelayKilled_SliceFlipsToMaster`: kill relay; wait up to 45 s; agent `DataSource.Kind == "Master"`
- `Slice_RelayRestarted_SliceFlipsBackToRelay`: relay killed → slice to master → relay restarted → slice back to relay
- `Slice_RelayPresenceChange_PushedWithThrottling`: per §7.3 — relay killed and restarted within 1 s; agent receives ≤ 2 `ConfigUpdate` messages for the entire event
- `RelayFailover_MidTransfer_AgentResumesAgainstMaster`: per §7.2 — relay killed during `Transferring`; `bytesDownloaded > 0` before kill; slice updates to master URL; agent reaches `Active`; `master.UpstreamReadCount == 1` (no NAS re-read)
- `RelayFailover_ByteRangePreserved_NoFullRedownload`: verify `bytesDownloaded` after recovery > `bytesDownloaded` before kill (resume, not restart); staging file grows monotonically
- `RelayFailover_RelayReturns_NextDeployUsesRelay`: after failover-completed deploy, restart relay; new deploy: agents' slices flip back to relay; relay serves the new bundle
- `RelayCache_OverWatermark_LRUEviction`: per §7.4 — 5 MB cache, 10 × 1 MB bundles; `rs.TotalSizeBytes < 5_000_000 * 0.9`; oldest bundle not in `rs.Entries`; most-recent bundle in `rs.Entries` as `Cached`
- `RelayCache_ActiveReadsProtected_InFlightEntryNotEvicted`: inject serve delay; trigger eviction round; in-flight entry absent from eviction; another LRU candidate evicted instead
- `RelayCache_TrashClearedAfterRetention`: `TrashRetentionHours=0.0167` (1 min); eviction populates `_trash/`; after 90 s `_trash/` is empty
- `RelayCache_RestartWithWarmCache_NoUpstreamRefill`: fill relay cache; restart relay process; deploy bundle to new agent; relay serves from cache; `UpstreamReadCount` unchanged
- `RelayFailureInjection_TargetedRelay_OtherSegmentUnaffected`: `TwoSegments(2, 2)` — inject `Drop` on `REL-A`; seg-A agents fail-over or retry; seg-B agents reach `Active` normally without any failure
- `CalNoNasRoot_AllRelays_ValidatedByHelper`: `AssertNoNasRootOnRelay(cluster)` passes on `TwoSegments` topology
- CI/CD workflow `.github/workflows/phase5-tests.yml`: runs `.\scripts\run-tests.ps1 -Phase 5` on `windows-latest`, 15-minute timeout, uploads artifacts on failure
- `scripts/run-tests.ps1 -Phase 1-5` succeeds: exits 0 with no regression across Phases 1–4

**Success Conditions:**
- Every scenario row in phase5_test_design.md §6.1–§6.7 has at least one corresponding `[Fact]` or `[Theory]` method.
- `Cascade_TwoSegments_OneNasReadOneMasterReadPerSegment`: after all 6 agents reach `Active`, `CalValidation.ValidateCalInvariant` returns with all four assertions passing; `master.UpstreamReadCount == 1`; each relay's `UpstreamReadCount == 1`; all `CacheWarm` intents `Complete`.
- `RelayFailover_MidTransfer_AgentResumesAgainstMaster`: `bytesDownloaded` at relay-kill time is > 0; after `Active`, `bytesDownloaded == bundle size`; `master.UpstreamReadCount == 1` (no NAS re-read triggered by failover).
- `RelayCache_OverWatermark_LRUEviction`: `rs.TotalSizeBytes < MaxCacheBytes * WatermarkPercent / 100` after all eviction rounds; `rs.Entries` contains no entry for `deployedBundles[0]`; `rs.Entries` contains an entry for `deployedBundles[^1]` with `State == "Cached"`.
- `dotnet test --filter Phase=5` selects all tests from this task and zero tests from Phases 1–4.
- Phase 1–4 tests continue to pass: `dotnet test --filter Phase=1`, `--filter Phase=2`, `--filter Phase=3`, `--filter Phase=4` all exit 0 (no regression from Phase 5 changes including `Stage` command schema change).
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

### SYN-P5-010: Relay Status Aggregator
**Goal:** Implement the master-side `RelayStatusPoller` background service that periodically polls each relay's `/api/cache/status` HTTP endpoint and aggregates results into an in-memory `IRelayStatusRegistry`, exposed via `GET /api/relays/status` for the operator UI and test framework.

**Design Reference:** phase5_design.md §10.1 (relay status polling: master polls each relay's `/api/cache/status` on a configurable interval, default 30 s), §10.2 (`GET /api/relays/status` response shape: `relays[]` array with per-relay `agentId`, `segmentId`, `presenceState`, `dataPlaneUrl`, `cacheEntries[]`, `totalSizeBytes`, `lastPolledAt`, `lastError`), §2.2 (relay presence in `IFleetState` — cache-stats dimension added on top of existing presence)

**Test Design Reference:** phase5_test_design.md §4.8 (`TestMasterClient.GetRelaysStatusAsync` — calls `GET /api/relays/status`; `RelayStatusDump` DTO with `Relays[]`; each entry has `AgentId`, `SegmentId`, `PresenceState`, `CacheEntries[]`, `LastPolledAt`), §6.1 (basic cascade test: `GetRelaysStatusAsync()` returns entry for the relay with `PresenceState == "Online"` and at least one cache entry after a deploy)

**Deliverables:**
- `RelayStatusPoller : BackgroundService` on master: every `Relay.StatusPollIntervalSeconds` seconds (default 30; configurable via `appsettings.json`), iterates all relays in site config, issues `GET /api/cache/status` on each relay's `dataPlaneUrl`; stores `RelayStatusSnapshot` in `IRelayStatusRegistry`; relay unreachable → stores `presenceState: "Unreachable"` + `lastError`; no exception propagated.
- `IRelayStatusRegistry` + `RelayStatusRegistry` (singleton, thread-safe `ConcurrentDictionary<string, RelayStatusSnapshot>`).
- `GET /api/relays/status` endpoint on master: reads from `IRelayStatusRegistry`; returns `{ "relays": RelayStatusResponse[] }`.
- `RelayStatusResponse` DTO: `agentId`, `segmentId`, `presenceState` (`"Online"` / `"Unreachable"`), `dataPlaneUrl`, `cacheEntries[]`, `totalSizeBytes`, `lastPolledAt`, `lastError?`.
- Test knob: `Relay.StatusPollIntervalSeconds` defaults to 30; test topologies set to 1 for fast convergence.
- `TestMasterClient.GetRelaysStatusAsync()` — returns `RelayStatusDump`; referenced by existing SYN-P5-008 and SYN-P5-009 tests.

**Success Conditions:**
- `GET /api/relays/status` on a master with no relays configured returns `{ "relays": [] }` (HTTP 200).
- After a bundle is deployed through a relay in a `OneSegmentWithRelay(1)` topology, `GET /api/relays/status` returns one entry with `presenceState == "Online"` and `cacheEntries` containing the deployed bundle within 2 poll intervals.
- When a relay process is killed, its entry transitions to `presenceState == "Unreachable"` with a non-null `lastError` within 2 poll intervals.
- `TestMasterClient.GetRelaysStatusAsync()` returns a `RelayStatusDump` matching the DTO shape in phase5_test_design.md §4.8; existing SYN-P5-009 tests that reference this method compile and pass.
- All Phase 5 integration tests pass: `dotnet test --filter Phase=5` exits 0 across 10 consecutive runs.

---

## Phase 6: Cooperative Safe-Window Activation
**Design:** [phase6_design.md](phase6_design.md)
**Test Design:** [phase6_test_design.md](phase6_test_design.md)

---

### SYN-P6-001: AwaitingSafeWindow State in Agent State Machine
**Goal:** Add the `AwaitingSafeWindow` state to the agent's per-bundle state machine so that when an `Activate` command arrives for a bundle whose `manifest.activation.mode` is `cooperative-hot-swap`, the agent parks in `AwaitingSafeWindow` rather than proceeding directly to `Activating`. The state persists in a new `PendingActivate` SQLite table so it survives agent restarts.

**Design Reference:** phase6_design.md §6 (agent state machine updates), §6.1 (new state and branching diagram), §6.2 (new transition triggers table), §6.3 (`StateMachineRunner.HandleActivateAsync` and `SignalSafeWindowAsync` code), §6.4 (`PendingActivate` SQLite table DDL), §6.5 (agent restart behaviour)

**Test Design Reference:** phase6_test_design.md §2.1 (cooperative-hot-swap activation mode state-machine routing diagram), §6.1 (single-LN happy path: agent reaches `AwaitingSafeWindow` before any signal)

**Deliverables:**
- `BundleState.AwaitingSafeWindow` enum value added to the agent's `BundleState` enum
- `StateMachineRunner.HandleActivateAsync` updated: when `manifest.Activation.Mode == ActivationMode.CooperativeHotSwap`, transitions to `AwaitingSafeWindow`, reports status, and records a row in `PendingActivate` — does not Ack the command yet
- `StateMachineRunner.SignalSafeWindowAsync(string bundleId, bool windowOpen, CancellationToken ct)` — on `windowOpen: true`, reads `PendingActivate` row, transitions to `Activating`, calls `PerformActivationAsync`; idempotent (no-op if no pending row); ignores `windowOpen: false`
- `PendingActivate` SQLite table: `BundleId TEXT PRIMARY KEY`, `Version TEXT NOT NULL`, `CommandId TEXT NOT NULL`, `EnteredAt TEXT NOT NULL`; schema migration runs at agent startup
- DAL methods: `RecordPendingActivateAsync`, `GetPendingActivateAsync`, `MarkCommandDoneAsync` (already exists but must clear `PendingActivate` row on completion)
- Agent's SignalR client registers `_conn.On<SignalSafeWindowMessage>("SignalSafeWindow", ...)` handler, routing to `SignalSafeWindowAsync`
- `ActivationMode.CooperativeHotSwap` constant available in the manifest model (Phase 1 accepted it as a string; Phase 6 makes the enum value live)
- Unit tests for the three `HandleActivateAsync` branches: `atomic-directory-swap` (no new state), `in-place` (no new state), `cooperative-hot-swap` (enters `AwaitingSafeWindow`)
- Unit tests for `SignalSafeWindowAsync`: signal with no pending row is no-op; signal with pending row triggers `PerformActivationAsync`; `windowOpen: false` signal is no-op

**Success Conditions:**
- Agent receiving an `Activate` command for an `atomic-directory-swap` bundle transitions directly to `Activating` — `BundleState.AwaitingSafeWindow` is never entered.
- Agent receiving an `Activate` command for a `cooperative-hot-swap` bundle transitions to `AwaitingSafeWindow` and records a row in `PendingActivate`; state reported to master via `ReportStatus`.
- `GetPendingActivateAsync("X")` returns the row with correct `BundleId`, `Version`, and `CommandId` while in `AwaitingSafeWindow`.
- After agent process restart, loading `agent.db` re-exposes the `PendingActivate` row; agent re-reports `AwaitingSafeWindow` on the subsequent `Register` call.
- `SignalSafeWindowAsync("X", true)` while in `AwaitingSafeWindow` clears the `PendingActivate` row, transitions to `Activating`, and completes activation.
- `SignalSafeWindowAsync("X", false)` is a no-op: state remains `AwaitingSafeWindow`, row remains.
- Calling `SignalSafeWindowAsync` for a bundle with no `PendingActivate` row is a no-op (no exception).
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-002: POST /api/safe-window Endpoint
**Goal:** Implement the `POST /api/safe-window` REST endpoint on the master. The consuming app calls this to declare whether a given logical node is currently using a given bundle (`windowOpen: true` = safe to swap; `false` = in use). The endpoint stores the flag in `SafeWindowCoordinator`, evaluates the AND gate, and returns a rich response including `agentSwapEligible`, blocking logical node list, and `signalSent`.

**Design Reference:** phase6_design.md §4 (`SafeWindowCoordinator` interface, implementation, wiring), §4.1 (interface and result types), §4.2 (`SetWindowAsync` implementation with AND computation), §4.3 (wiring points: endpoint → coordinator), §8.1 (endpoint request/response JSON contract, 200/400/404 status codes)

**Test Design Reference:** phase6_test_design.md §4.3 (`TestMasterClient.PostSafeWindowAsync`, `SafeWindowRequest`, `SafeWindowResponse` DTOs), §6.1 (single-LN happy path: `response.SignalSent == true` on the posting call), §6.6 (edge cases: unknown `logicalNodeId` → 404; unknown `bundleId` → 200 with flag stored)

**Deliverables:**
- `ISafeWindowCoordinator` interface and `SafeWindowCoordinator` singleton implementation registered in master DI
- `SafeWindowCoordinator._windowFlags: ConcurrentDictionary<(int logicalNodeId, string bundleId), bool>` — ephemeral, not persisted in snapshot
- `SafeWindowCoordinator._agentAwaiting: ConcurrentDictionary<(string agentId, string bundleId), bool>` — ephemeral, rebuilt from agent state reports
- `SafeWindowCoordinator.SetWindowAsync` — resolves `agentId` from `logicalNodeId` via `IIdentityResolver` (404 if not found), stores flag, calls `ComputeAnd`, fires `SignalSafeWindow` SignalR push if AND is true and agent is awaiting
- `SafeWindowResult` record: `AgentId`, `AgentSwapEligible`, `AgentSwapEligibleReason`, `SignalSent`
- `POST /api/safe-window` controller action: deserialises `SafeWindowRequest` (`logicalNodeId`, `bundleId`, `windowOpen`), calls `coordinator.SetWindowAsync`, maps result to `SafeWindowResponse` JSON per §8.1 shape
- Response includes `signalSent` boolean so callers can observe whether this specific POST caused the signal to fire
- `IIdentityResolver.GetLogicalNodes(agentId)` method returns all logical node IDs mapped to the given agent (used by `ComputeAnd`)
- HTTP-level unit tests: `POST /api/safe-window` with valid body → 200; with unknown `logicalNodeId` → 404; with malformed body → 400

**Success Conditions:**
- `POST /api/safe-window` with a known `logicalNodeId` and any `bundleId` returns `200 OK` with a `SafeWindowResponse` body.
- Response body includes all fields documented in phase6_design.md §8.1: `logicalNodeId`, `bundleId`, `windowOpen`, `agentId`, `agentSwapEligible`, `agentSwapEligibleReason`, `signalSent`.
- `POST /api/safe-window` with an unknown `logicalNodeId` returns `404 Not Found`.
- `POST /api/safe-window` with a malformed body (missing required fields) returns `400 Bad Request`.
- When only one of two logical nodes on an agent has posted `windowOpen: true`, `agentSwapEligible` is `false` and `agentSwapEligibleReason` names the blocking node.
- When all logical nodes on an agent have posted `windowOpen: true` while the agent is in `AwaitingSafeWindow`, `signalSent` is `true` on the triggering post.
- Posting `windowOpen: true` for a `bundleId` with no active await intent returns `signalSent: false` and stores the flag harmlessly.
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-003: AND Fan-In Semantics on Master
**Goal:** Implement the AND-gate logic in `SafeWindowCoordinator` such that `SignalSafeWindow` is only fired to an agent when *every* logical node mapped to that agent has reported `windowOpen: true` for the given bundle, and the agent is simultaneously in `AwaitingSafeWindow` for that bundle. This is the core correctness guarantee of Phase 6.

**Design Reference:** phase6_design.md §4.2 (`ComputeAnd` private method — iterates all logical nodes for agent, accumulates blocking list), §5 (AND semantics edge cases: vacuous-true for 0 LNs, single LN, multiple LNs all report, one never reports, concurrent POSTs, bundle with no open intent), §4.4 (master restart: `_agentAwaiting` rebuilt from `Register`; `_windowFlags` empty until apps re-heartbeat)

**Test Design Reference:** phase6_test_design.md §2.2 (AND fan-in description with coordinator maps and pseudo-code), §6.2 (multi-LN AND fan-in scenarios table), §7.2 (`CooperativeActivation_TwoLogicalNodes_RequiresBothFlags` code — posts one flag, verifies no signal; posts second, verifies signal fires), §6.6 (vacuous-true for agent with 0 logical nodes)

**Deliverables:**
- `ComputeAnd(string agentId, string bundleId)` private method: calls `IIdentityResolver.GetLogicalNodes(agentId)`, iterates each LN, checks `_windowFlags.GetValueOrDefault((ln, bundleId), false)`, accumulates `blocking` list; returns `(AllOpen: bool, Blocking: List<int>)`
- AND result drives both the `SetWindowAsync` path (triggered by `POST /api/safe-window`) and the `NotifyAwaitingAsync` path (triggered by `ReportStatus` or `Register`): both call `ComputeAnd` after their respective state update and fire `SignalSafeWindow` if all conditions are met
- Vacuous AND: `GetLogicalNodes` returns empty list → `blocking.Count == 0` → `AllOpen == true`; signal fires immediately on `NotifyAwaitingAsync` for such agents
- Concurrent POST safety: `ConcurrentDictionary` atomic updates; if two posts both compute AND as `true` and both attempt to send, the agent's `SignalSafeWindowAsync` is idempotent (no-op if not in `AwaitingSafeWindow`)
- Integration test: agent with two logical nodes (42, 43); deploy cooperative bundle; post `windowOpen: true` for LN 42 only → `agentSwapEligible: false`, response reason includes "43", agent stays in `AwaitingSafeWindow` after 1-second wait; post `windowOpen: true` for LN 43 → `agentSwapEligible: true`, `signalSent: true`, agent reaches `Active`
- Integration test: three logical nodes on one agent; two of three post `true` → agent stays in `AwaitingSafeWindow`; third post → signal fires, agent reaches `Active`
- Integration test: agent with zero logical nodes receives cooperative bundle → signal fires immediately on `NotifyAwaitingAsync`, no `POST /api/safe-window` required

**Success Conditions:**
- With two logical nodes on an agent: posting `windowOpen: true` for only LN 42 yields `agentSwapEligible: false`; the `AgentSwapEligibleReason` string contains "43"; `signalSent` is `false`; agent remains in `AwaitingSafeWindow` after a 1-second settling wait.
- Posting `windowOpen: true` for LN 43 (the second and final flag) yields `agentSwapEligible: true`, `signalSent: true`, and the agent transitions to `Active`.
- With three logical nodes: the AND requires all three; two-of-three results in `agentSwapEligible: false`; the third post fires the signal.
- An agent with zero logical nodes that receives a cooperative bundle transitions from `AwaitingSafeWindow` to `Active` without any `POST /api/safe-window` call (vacuous AND).
- Concurrent `POST /api/safe-window` calls for the same agent do not produce duplicate `SignalSafeWindow` deliveries that cause incorrect state in the agent state machine.
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-004: SignalSafeWindow SignalR Push (Master → Agent)
**Goal:** Implement the `SignalSafeWindow` SignalR message that the master sends to an agent at the exact moment the AND-gate first becomes true while the agent is in `AwaitingSafeWindow` for that bundle. The message carries `bundleId` and `windowOpen: true`; the agent's handler routes to `StateMachineRunner.SignalSafeWindowAsync` to complete the activation.

**Design Reference:** phase6_design.md §7 (SignalR hub additions), §7.1 (`SignalSafeWindowMessage` DTO, agent-side `_conn.On<>` registration), §7.2 (updated `ReportStatus` wiring: calls `NotifyAwaitingAsync` or `NotifyNotAwaitingAsync`), §7.3 (updated `Register` handler primes coordinator from `currentVersions[]`), §4.2 (`SendSignalAsync` — resolves `connId` via `IFleetState`, calls `_hub.Clients.Client(connId).SendAsync`; no-op if agent offline)

**Test Design Reference:** phase6_test_design.md §2.3 (one-way `SignalSafeWindow(true)` — sent at most once per activation cycle; `false` never sent by master; agent ignores second signal), §7.1 (`response.SignalSent == true` on the triggering post; agent reaches `Active` after signal)

**Deliverables:**
- `SignalSafeWindowMessage` DTO record: `string BundleId`, `bool WindowOpen`
- `SafeWindowCoordinator.SendSignalAsync(string agentId, string bundleId, bool windowOpen, CancellationToken ct)` — resolves `connId` from `IFleetState.GetConnectionId(agentId)`; no-op if null (agent offline); calls `_hub.Clients.Client(connId).SendAsync("SignalSafeWindow", msg, ct)`
- `SyncHub.ReportStatus` updated: calls `NotifyAwaitingAsync` on `BundleState.AwaitingSafeWindow`; calls `NotifyNotAwaitingAsync` for all other states
- `SyncHub.Register` updated: after processing replayed commands, iterates `req.CurrentVersions`, calls `NotifyAwaitingAsync` for any bundle in `AwaitingSafeWindow` state (rebuilds `_agentAwaiting` on reconnect)
- Agent-side `SyncHubClient` registers `_conn.On<SignalSafeWindowMessage>("SignalSafeWindow", async msg => await _runner.SignalSafeWindowAsync(msg.BundleId, msg.WindowOpen, ct))` on connection setup
- Master logs `"SignalSafeWindow sent: {AgentId}/{BundleId}"` at `Information` level when signal fires
- If agent is offline when AND becomes true, signal is not queued (SignalR connection-scoped); when agent reconnects and re-registers, `Register` handler re-runs `NotifyAwaitingAsync` which re-evaluates AND and re-fires if still true

**Success Conditions:**
- When the AND-gate becomes true while the agent is connected and in `AwaitingSafeWindow`, the agent receives `SignalSafeWindow` and transitions to `Activating` within the `EventuallyAsync` window.
- The `signalSent` field in the `POST /api/safe-window` response is `true` on exactly one call per activation cycle — the one that caused the AND to flip to true — and `false` on all subsequent calls.
- If the agent is offline when AND becomes true, no exception is thrown on the master side; when the agent reconnects and re-registers, the signal fires again via `NotifyAwaitingAsync` re-evaluation.
- `SyncHub.ReportStatus` with `AwaitingSafeWindow` state calls `NotifyAwaitingAsync`; with any other state calls `NotifyNotAwaitingAsync`; verified by unit test with a mock coordinator.
- `SyncHub.Register` with a `currentVersions` entry in `AwaitingSafeWindow` calls `NotifyAwaitingAsync` for that bundle; verified by unit test.
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-005: GET /api/safe-window/pending Endpoint
**Goal:** Implement the `GET /api/safe-window/pending?logicalNodeId={id}` endpoint that lets a consuming app discover which bundles on its logical node are currently waiting on a safe-window signal. The response includes the per-bundle awaiting entry with `currentWindowFlags` across all logical nodes mapped to the same agent, letting each app identify whether it is the blocker.

**Design Reference:** phase6_design.md §8.2 (endpoint specification, query parameters, `200`/`404` responses, `currentWindowFlags` map, `stalenessSeconds` field), §2.6 (annotated JSON response example with `currentWindowFlags`, `agentSwapEligible`)

**Test Design Reference:** phase6_test_design.md §4.3 (`TestMasterClient.GetPendingForLogicalNodeAsync(int logicalNodeId)`; `SafeWindowPendingResponse` with `Pending` list), §6.5 (coordinator status visibility scenarios: LN with no pending → empty array 200; LN with one pending → correct entry; `currentWindowFlags` map present)

**Deliverables:**
- `GET /api/safe-window/pending` controller action: reads `logicalNodeId` query param (400 if missing; 404 if unknown), resolves `agentId`, queries `SafeWindowCoordinator.GetSnapshot()` for `_agentAwaiting` entries for this agent, joins with active `Intent` records to obtain `version`, `enteredAwaitingAt`, `manifestActivationMode`; computes `stalenessSeconds` from `EnteredAt`; projects `currentWindowFlags` from `_windowFlags` for all LNs on this agent
- `SafeWindowPendingResponse` response DTO per phase6_design.md §8.2: `logicalNodeId`, `agentId`, `pending[]` with fields: `bundleId`, `version`, `manifestActivationMode`, `enteredAwaitingAt`, `stalenessSeconds`, `currentWindowFlags`, `agentSwapEligible`
- `SafeWindowCoordinator.GetSnapshot()` returns `SafeWindowSnapshot` with `WindowFlags` and `AgentAwaiting` dictionaries; used by both this endpoint and the status endpoint (SYN-P6-007)
- Returns `200 OK` with empty `pending: []` array when no cooperative bundles are awaiting for this logical node's agent (not 404)
- `TestMasterClient.GetPendingForLogicalNodeAsync(int logicalNodeId)` extension method added for test use

**Success Conditions:**
- `GET /api/safe-window/pending?logicalNodeId=42` when no cooperative deploy is in flight returns `{ "pending": [] }` with `200 OK`.
- `GET /api/safe-window/pending?logicalNodeId=42` when bundle `Cfg-A` is in `AwaitingSafeWindow` returns a `pending` array with one entry: `bundleId == "Cfg-A"`, `manifestActivationMode == "cooperative-hot-swap"`, `currentWindowFlags` contains keys for all logical nodes mapped to that agent.
- `currentWindowFlags` correctly reflects the master's `_windowFlags` map at the time of the request — a flag posted via `POST /api/safe-window` is visible in subsequent `GET /api/safe-window/pending` responses.
- `GET /api/safe-window/pending?logicalNodeId=9999` (unknown) returns `404 Not Found`.
- `GET /api/safe-window/pending` without `logicalNodeId` returns `400 Bad Request`.
- The `agentSwapEligible` field in each pending entry correctly mirrors the current AND-gate state (false when at least one flag is false or unreported).
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-006: Safe-Window Intent Survival Across Restarts
**Goal:** Ensure that `AwaitingSafeWindow` activation intents are durable across both agent and master restarts. The agent's `PendingActivate` SQLite table (introduced in SYN-P6-001) is the durable record on the agent side; the master's existing Intent snapshot (Phase 2) covers the master side. After either restart, the system re-converges to the same waiting state without operator intervention.

**Design Reference:** phase6_design.md §6.5 (agent restart behaviour — loads `PendingActivate`, re-reports `AwaitingSafeWindow` on Register), §4.4 (master restart behaviour — `_windowFlags` and `_agentAwaiting` empty; rebuilt when agents reconnect and apps re-heartbeat), §3.3 (master ephemeral state rationale — flags not persisted; `_agentAwaiting` rebuilt from Register)

**Test Design Reference:** phase6_test_design.md §2.4 (level-triggered model and restart recovery flow), §6.4 (restart resilience scenarios table), §7.4 (`CooperativeActivation_MasterRestart_RecoversViaHeartbeat` code — fake-app with `Heartbeat` policy re-asserts after master restart, agent reaches `Active`), §6.4 (agent restart: `PendingActivate` row preserved; on Register reports `AwaitingSafeWindow`; master re-evaluates AND)

**Deliverables:**
- Agent startup code: on load, reads all `PendingActivate` rows; for each, confirms `agent.db` bundle state is `AwaitingSafeWindow`; if inconsistent, repairs by re-setting state to `AwaitingSafeWindow` (idempotent)
- Agent `Register` request includes bundle in `currentVersions[]` with `State = AwaitingSafeWindow` whenever `PendingActivate` row exists for that bundle
- Master `Register` handler primes `_agentAwaiting` from any `AwaitingSafeWindow` entries in `currentVersions[]` (SYN-P6-004 deliverable), then immediately re-evaluates AND; if AND is already true (apps had pre-posted), signal fires before `Register` response is sent
- Integration test — agent restart: deploy cooperative bundle, wait for `AwaitingSafeWindow`, kill and restart agent, assert agent re-reports `AwaitingSafeWindow` on reconnect and `PendingActivate` row is intact; then post `windowOpen: true`, assert agent reaches `Active`
- Integration test — master restart: deploy cooperative bundle, post `windowOpen: true` for all LNs (signal fires, agent reaches `Active`); deploy v2, wait for `AwaitingSafeWindow`; restart master; agent reconnects; without re-posting flags, `_windowFlags` is empty; set `Heartbeat` policy on fake-apps; within `PollingIntervalMs` fake-apps re-post; assert agent reaches `Active` for v2
- Integration test — signal lost (agent crashed after signal sent but before `PerformActivationAsync` completes): after agent restart, `PendingActivate` row is still present; `Register` causes master to re-fire signal; agent reaches `Active`

**Success Conditions:**
- After agent process is killed and restarted while in `AwaitingSafeWindow`, the agent re-reports `BundleState.AwaitingSafeWindow` to the master in its next `Register` call; `PendingActivate` row is present in `agent.db`.
- After master process is killed and restarted, `_windowFlags` is empty; `_agentAwaiting` is repopulated from agent `Register` calls; the intent remains in master's snapshot (Phase 2 snapshot mechanism).
- With fake-app `Heartbeat` policy active, master restart followed by agent reconnect and app re-heartbeat leads to signal re-firing and agent reaching `Active` within `30 s` (3× `PollingIntervalMs` headroom).
- If AND was already true when master restarted, the first app re-heartbeat post causes `SetWindowAsync` to fire the signal immediately; agent reaches `Active`.
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-007: Operator UI Safe-Window Panel
**Goal:** Add a "Safe-Window Activity" panel to the operator UI that displays every (agent, bundle) pair currently in `AwaitingSafeWindow`, the per-logical-node window flags, AND-eligibility, staleness, and which logical nodes are blocking the gate. The panel polls `GET /api/safe-window/status` at the same 5-second interval as the rest of the UI.

**Design Reference:** phase6_design.md §9 (operator UI updates — panel layout, column descriptions, staleness-turns-red threshold, per-entry detail on click), §8.3 (`GET /api/safe-window/status` endpoint — JSON shape, `asOf`, `agents[]` with `awaiting[]` per agent), §3.4 (activation mode recap table — context for why some bundles appear here)

**Test Design Reference:** phase6_test_design.md §6.5 (coordinator status visibility: `GET /api/safe-window/status` returns all agents in `AwaitingSafeWindow`; empty array when no cooperative deploys in flight), §4.3 (`TestMasterClient.GetSafeWindowStatusAsync()` returning `SafeWindowStatusDump`)

**Deliverables:**
- `GET /api/safe-window/status` controller action: calls `SafeWindowCoordinator.GetSnapshot()`, joins with `IFleetState` to obtain `logicalNodeIds` per agent, filters to agents where `_agentAwaiting[(agentId, *)] == true` for at least one bundle; projects to response JSON per phase6_design.md §8.3
- `SafeWindowStatusDump` response DTO: `asOf: DateTimeOffset`, `agents[]` with fields: `agentId`, `logicalNodeIds[]`, `awaiting[]` (each: `bundleId`, `version`, `windowFlags`, `agentSwapEligible`, `enteredAwaitingAt`)
- Operator UI "Safe-Window Activity" panel (`safe-window-panel.js` / Razor partial): table with columns `Agent`, `Bundle`, `Version`, `Entered`, `Stale`, `Blocking LN`; staleness cell turns red when `stalenessSeconds > staleAfterThreshold`; row click shows per-LN flag detail popover
- Panel is rendered conditionally: hidden when `agents[]` is empty (no cooperative activity in flight)
- Poll interval wired to the same 5-second `setInterval` as the existing UI panels
- `TestMasterClient.GetSafeWindowStatusAsync()` test helper added (calls `GET /api/safe-window/status`)
- HTTP-level unit test: `GET /api/safe-window/status` when coordinator is empty returns `{ "agents": [] }` with 200; when one agent has one awaiting bundle, returns correct structure

**Success Conditions:**
- `GET /api/safe-window/status` returns `200 OK` with `{ "agents": [] }` when no cooperative bundles are in `AwaitingSafeWindow`.
- `GET /api/safe-window/status` with one agent in `AwaitingSafeWindow` returns a response with one entry in `agents[]`, the correct `bundleId`, correct `windowFlags` for all logical nodes on that agent, and `agentSwapEligible` reflecting the current AND state.
- After the signal fires and the agent reaches `Active`, a subsequent `GET /api/safe-window/status` response no longer contains that (agent, bundle) entry.
- `TestMasterClient.GetSafeWindowStatusAsync()` returns a `SafeWindowStatusDump` usable in test assertions (`Assert.DoesNotContain`, `Assert.Single`, etc.).
- The operator UI panel makes a GET request to `/api/safe-window/status` on each 5-second poll cycle (verified by network-request log in the UI integration test, or by observing the request count increment).
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-008: FakeApp Process
**Goal:** Implement the `FakeApp` process — a self-contained ASP.NET Core executable that simulates a consuming application: it polls `GET /api/safe-window/pending`, acts per a per-bundle `WindowPolicy`, and exposes its own HTTP scripting API for test control. This is a new top-level process type in the system, introduced architecturally in Phase 6. It is the counterpart to `MasterProcess` and `AgentProcess` in the test infrastructure.

**Design Reference:** phase6_design.md (§1.1 deliverable list — "FakeApp process that simulates consuming app"), §3.1 (conceptual role of the app in safe-window signaling)

**Test Design Reference:** phase6_test_design.md §1.1 (fake-app architectural rationale and deliverables list), §3 (topology builder extensions — `WithFakeApp`, `CooperativeSingleLogicalNode`, `CooperativeMultiLogicalNode`, fake-app `fakeapp.json` shape), §4.1 (`FakeAppProcess` class with full API: `StartAsync`, `StopAsync`, `Kill`, `RestartAsync`, `LogFilePath`, `IsRunning`, `ProcessId`), §3.3 (fake-app config fields: `LogicalNodeId`, `MasterUrl`, `ApiPort`, `PollingIntervalMs`, `Paths.LogsRoot`, `Testing.Enabled`)

**Deliverables:**
- `src/SyncSystem.FakeApp/SyncSystem.FakeApp.csproj` — ASP.NET Core executable; companion to `SyncSystem.Master` and `SyncSystem.Agent` projects
- Hosted polling service: every `PollingIntervalMs` calls `GET /api/safe-window/pending?logicalNodeId={id}` on master; for each pending bundle applies the registered `WindowPolicy`; tracks `PendingChecksPerformed` counter
- `WindowPolicy` enum: `Manual` (do nothing), `AlwaysOpen` (post `windowOpen: true` when bundle appears in pending), `AlwaysClosed` (post `windowOpen: false`), `Heartbeat` (re-assert current policy state every poll interval regardless of pending)
- Per-bundle policy registry: `Dictionary<string bundleId, WindowPolicy>` updated via scripting API
- Scripting HTTP API on `ApiPort`:
  - `PUT /api/fakeapp/policy/{bundleId}` — sets `WindowPolicy` for a bundle; body `{ "policy": "AlwaysOpen" }`
  - `DELETE /api/fakeapp/policy/{bundleId}` — clears policy (reverts to `Manual`)
  - `POST /api/fakeapp/window/{bundleId}` — one-shot forward to master `POST /api/safe-window`; body `{ "windowOpen": true }`; returns master's response
  - `GET /api/fakeapp/state` — returns `FakeAppState` JSON: `logicalNodeId`, `startedAt`, `windowPostsSent`, `pendingChecksPerformed`, `policies`
  - `POST /api/fakeapp/shutdown` — graceful shutdown (same pattern as master and agent)
- `fakeapp.json` config loaded at startup: `LogicalNodeId`, `MasterUrl`, `ApiPort`, `PollingIntervalMs`, `Paths.LogsRoot`, `Testing.Enabled`
- Serilog structured JSON logging; first stdout line: `LOG_FILE=<path>` (same convention as master and agent)
- `StrayProcessKiller.KillAllDotnet()` already covers `FakeApp.exe` per the existing kill-by-process-name mechanism in the test framework (no code change needed there)

**Success Conditions:**
- `dotnet FakeApp.dll` starts successfully with a valid `fakeapp.json`, writes `LOG_FILE=...` as its first stdout line, and begins polling master.
- `GET /api/fakeapp/state` returns a `FakeAppState` JSON with the correct `logicalNodeId`, `startedAt` timestamp, and zero counters immediately after startup.
- `PUT /api/fakeapp/policy/Cfg-A` with `{ "policy": "AlwaysOpen" }` causes the polling loop to call `POST /api/safe-window` on the master the next time `Cfg-A` appears in `/api/safe-window/pending`; `windowPostsSent` counter increments.
- `POST /api/fakeapp/window/Cfg-A` with `{ "windowOpen": true }` directly forwards a `POST /api/safe-window` to the master and returns the master's `SafeWindowResponse`.
- `POST /api/fakeapp/shutdown` causes the process to exit with code 0 within 5 seconds.
- When `PollingIntervalMs = 1000`, `pendingChecksPerformed` increments at least once per 2 seconds (accounting for processing time).
- `FakeAppProcess.Kill()` terminates the process immediately (same semantics as `AgentProcess.Kill()`).
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-009: Test Framework Phase 6 Additions
**Goal:** Extend the test framework with all Phase 6 infrastructure: `FakeAppProcess` wrapper (launch, parse `LOG_FILE=`, stop, kill, restart), `FakeAppHandle` scripting interface (`SetWindowPolicyAsync`, `PostWindowOpenAsync`, `GetStateAsync`), `TopologyBuilder.WithFakeApp` / pre-built cooperative topology templates, `TestMasterClient` Phase 6 extensions, `PreparedBundles.CooperativeAsync`, and safe-window state assertion helpers.

**Design Reference:** phase6_design.md §4.1 (coordinator interface — used by test assertion helpers calling `GET /api/safe-window/status`), §8 (endpoint contracts — tested via `TestMasterClient` extensions)

**Test Design Reference:** phase6_test_design.md §3 (topology builder extensions and pre-built templates), §4.1 (`FakeAppProcess` full class definition), §4.2 (`FakeAppHandle` class with `SetWindowPolicyAsync`, `ClearWindowPolicyAsync`, `PostWindowOpenAsync`, `GetStateAsync`, `GetPendingActivationsAsync`; `WindowPolicy` enum; `FakeAppState` record), §4.3 (`TestMasterClient` Phase 6 extensions: `PostSafeWindowAsync`, `GetPendingForLogicalNodeAsync`, `GetSafeWindowStatusAsync`; all new DTOs), §4.4 (diagnostic bundle `safeWindow` section), §4.5 (failure-capture additions for fake-app log directories), §4.6 (`PreparedBundles.CooperativeAsync`)

**Deliverables:**
- `FakeAppProcess` class in the test framework (mirrors `MasterProcess`/`AgentProcess`): `int LogicalNodeId`, `int ApiPort`, `string ApiBaseUrl`, `string LogFilePath`, `bool IsRunning`, `int ProcessId`; methods `StartAsync`, `StopAsync` (via `POST /api/fakeapp/shutdown`), `Kill`, `RestartAsync`; parses `LOG_FILE=` from stdout on startup
- `FakeAppHandle` class: wraps `FakeAppProcess` HTTP API with typed methods — `SetWindowPolicyAsync(string bundleId, WindowPolicy policy)`, `ClearWindowPolicyAsync(string bundleId)`, `PostWindowOpenAsync(string bundleId, bool windowOpen)` → returns `SafeWindowResponse`, `GetStateAsync()` → returns `FakeAppState`, `GetPendingActivationsAsync()` → returns `IReadOnlyList<PendingActivation>`
- `TopologyBuilder.WithFakeApp(int logicalNodeId, int? apiPort = null)` — allocates port from pool; `Build()` validates the `logicalNodeId` is declared on some agent in the topology
- `TestClusterTopologyBuilder.CooperativeSingleLogicalNode()` — 1 master + 1 agent (SIM-01, LN 42) + 1 fake-app (LN 42) = 3 processes
- `TestClusterTopologyBuilder.CooperativeMultiLogicalNode()` — 1 master + 2 agents (SIM-01: LNs 42,43; SIM-02: LNs 44,45) + 4 fake-apps = 7 processes
- `TestCluster.FakeApp(int logicalNodeId)` accessor returning the `FakeAppHandle` for that LN; `TestCluster.FakeApps` collection
- `TestCluster.StartAsync` extended to launch fake-apps as part of cluster startup and stop them on dispose; setup banner logs `[setup] launched fake-app LN={id} (pid={pid}) → {url}`
- `TestMasterClient.PostSafeWindowAsync(SafeWindowRequest)` → `SafeWindowResponse`
- `TestMasterClient.GetPendingForLogicalNodeAsync(int logicalNodeId)` → `SafeWindowPendingResponse`
- `TestMasterClient.GetSafeWindowStatusAsync()` → `SafeWindowStatusDump`
- All new DTOs: `SafeWindowRequest`, `SafeWindowResponse`, `SafeWindowPendingResponse`, `PendingActivationDetail`, `SafeWindowStatusDump`, `AgentAwaitingEntry`, `FakeAppState`, `WindowPolicy` enum
- `PreparedBundles.CooperativeAsync(TestCluster cluster, string bundleId, string version, BundleScopeSpec? scope = null, IReadOnlyDictionary<string, byte[]>? files = null)` — publishes bundle with `activation.mode: "cooperative-hot-swap"`; defaults to `ThreeJsonFiles` content, Fleet scope
- Diagnostic bundle `safeWindow` section per phase6_test_design.md §4.4: `windowFlags[]`, `agentAwaiting[]`, `signalsSent[]` (ring buffer last 50); accessible via `cluster.GetDiagnosticBundleAsync()`
- Failure-capture hook additions: on test failure, copies `machines/fake-app-LN-{id}/logs/current.log` for each fake-app to `_artifacts/{testName}-{ts}/machines/fake-app-LN-{id}/logs/`

**Success Conditions:**
- `TestClusterTopologyBuilder.CooperativeSingleLogicalNode()` produces topology with 1 master, 1 work agent, 1 fake-app; `cluster.FakeApps.Count == 1`; `cluster.FakeApp(42).LogicalNodeId == 42`.
- `TestClusterTopologyBuilder.CooperativeMultiLogicalNode()` produces topology with 1 master, 2 work agents, 4 fake-apps; `cluster.FakeApps.Count == 4`.
- `TopologyBuilder.WithFakeApp(999)` where LN 999 is not declared on any agent throws a validation exception from `Build()`.
- `FakeAppProcess.StartAsync` completes, `IsRunning == true`, `LogFilePath` is non-null and points to the written log file.
- `FakeAppHandle.GetStateAsync()` returns `FakeAppState` with the correct `LogicalNodeId` and `WindowPostsSent == 0` immediately after startup.
- `FakeAppHandle.PostWindowOpenAsync("Cfg-A", true)` returns a `SafeWindowResponse` from the master (round-trip through fake-app process).
- On test failure in `CooperativeMultiLogicalNode` topology, `_artifacts/` contains `machines/fake-app-LN-42/logs/current.log`, `machines/fake-app-LN-43/logs/current.log`, etc.
- `PreparedBundles.CooperativeAsync` publishes a bundle whose manifest `activation.mode` is `"cooperative-hot-swap"` — verified by reading back the manifest from the NAS.
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-010: Phase 6 Integration Tests
**Goal:** Implement the complete Phase 6 integration test suite covering all scenarios documented in phase6_test_design.md §6–§7: cooperative hot-swap happy path (single LN), two-LN AND fan-in (the central correctness assertion), pre-posted flag before deploy, activation mode dispatch (cooperative vs atomic vs in-place), master and agent restart resilience, cancel during `AwaitingSafeWindow`, fake-app policy-driven activation (`AlwaysOpen`, `Heartbeat`), coordinator status and pending endpoints, and edge cases.

**Design Reference:** phase6_design.md §10 (acceptance tests tables §10.1–§10.6), §1.3 (definition of done)

**Test Design Reference:** phase6_test_design.md §6 (all scenario tables: §6.1 single-LN, §6.2 multi-LN AND fan-in, §6.3 activation mode dispatch, §6.4 restart resilience, §6.5 coordinator status visibility, §6.6 edge cases), §7 (full assertion patterns with code: §7.1 single-LN happy path, §7.2 two-LN AND fan-in, §7.3 pre-posted flags, §7.4 master restart with heartbeat, §7.5 cancel during awaiting, §7.6 fake-app `AlwaysOpen` policy), §9.1 (`phase6-tests.yml` CI/CD workflow)

**Deliverables:**
- All test methods in `SyncSystem.Tests/Phase6/` with `[Trait("Phase", "6")]` on every `[Fact]` and `[Theory]`
- `CooperativeActivation_SingleLogicalNode_HappyPath` (§7.1): agent reaches `AwaitingSafeWindow`; `GetPendingForLogicalNodeAsync(42)` returns entry with `agentSwapEligible: false`; `PostSafeWindowAsync` returns `SignalSent: true`; agent reaches `Active`
- `CooperativeActivation_TwoLogicalNodes_RequiresBothFlags` (§7.2): post LN 42 only → `agentSwapEligible: false`, reason names LN 43, `SignalSent: false`; 1-second wait; still `AwaitingSafeWindow`; post LN 43 → `agentSwapEligible: true`, `SignalSent: true`; agent reaches `Active`
- `CooperativeActivation_ThreeLogicalNodes_AllThreeMustReport`: 3 LNs on agent; two post → blocked; third post → signal fires; agent reaches `Active`
- `CooperativeActivation_PreSetFlags_ActivatesImmediately` (§7.3): post `windowOpen: true` before deploy; deploy; agent reaches `Active` without observable dwell in `AwaitingSafeWindow`
- `CooperativeActivation_FlagsPreSetPartially_PartiallyBlockedThenResolved`: pre-set one of two flags; deploy; agent in `AwaitingSafeWindow`; post second flag → signal fires; agent reaches `Active`
- `ActivationMode_AtomicDirectorySwap_BypassesAwaitingSafeWindow`: atomic bundle → agent reaches `Active` without entering `AwaitingSafeWindow`
- `ActivationMode_InPlace_BypassesAwaitingSafeWindow`: in-place bundle → same
- `ActivationMode_ConcurrentCooperativeAndAtomic_AtomicActivatesFirst`: deploy cooperative and atomic bundles simultaneously; atomic reaches `Active` before cooperative's signal fires
- `CooperativeActivation_AgentRestart_AwaitingStateSurvives`: kill and restart agent in `AwaitingSafeWindow`; verify `PendingActivate` row survives; re-report `AwaitingSafeWindow` on reconnect; post `windowOpen: true`; agent reaches `Active`
- `CooperativeActivation_MasterRestart_RecoversViaHeartbeat` (§7.4): fake-app `Heartbeat` policy; master restart wipes `_windowFlags`; fake-app heartbeats restore; agent reaches `Active` for v2 within 30 s
- `CooperativeActivation_CancelDuringAwaiting_RestoresReadyToActivate` (§7.5): cancel intent; agent transitions to `ReadyToActivate`; `GetSafeWindowStatusAsync()` no longer shows this (agent, bundle) pair
- `CooperativeActivation_FakeAppAlwaysOpenPolicy_AutoActivates` (§7.6): fake-app `AlwaysOpen` policy; no direct `PostSafeWindowAsync` from test; agent reaches `Active`; `fakeAppState.WindowPostsSent >= 1`; `fakeAppState.PendingChecksPerformed >= 1`
- `CooperativeActivation_IdempotentSignal_SignalFiredOnce`: post `windowOpen: true` twice; first returns `SignalSent: true`; second returns `SignalSent: false`; agent transitions once
- `SafeWindowPending_EmptyWhenNoDeploy`: `GetPendingForLogicalNodeAsync(42)` returns empty pending array before any deploy
- `SafeWindowPending_ShowsCurrentFlags`: pending entry `currentWindowFlags` map reflects posted flags for all LNs on agent
- `SafeWindowStatus_FullSnapshotShowsAllAwaiting`: `GetSafeWindowStatusAsync()` includes all (agent, bundle) pairs in `AwaitingSafeWindow`; clears after activation
- `SafeWindowStatus_EmptyWhenNoCooperativeDeploys`: status endpoint returns `{ "agents": [] }` when no cooperative activity
- `SafeWindow_UnknownLogicalNodeId_Returns404`: `POST /api/safe-window` with unknown LN → 404
- `SafeWindow_UnknownBundleId_Returns200FlagStored`: `POST /api/safe-window` with known LN, unknown bundleId → 200, `SignalSent: false`
- `SafeWindow_VacuousAnd_AgentWithZeroLogicalNodes_ActivatesImmediately`: zero-LN agent with cooperative bundle activates without any `POST /api/safe-window`
- `CooperativeActivation_WindowFlipsFalseAfterSignal_NoEffect`: post true → signal fires → post false → activation completes normally; no rollback
- CI/CD workflow `.github/workflows/phase6-tests.yml`: per phase6_test_design.md §9.1 — runs `.\scripts\run-tests.ps1 -Phase 1-6` on `windows-latest`, 25-minute timeout, pre-job stray-process kill covering `FakeApp`, uploads `*.trx` and failure artifacts
- `scripts/run-tests.ps1 -Phase 1-6` succeeds: exits 0 across Phases 1–5 with no regression

**Success Conditions:**
- Every scenario row in phase6_test_design.md §6.1–§6.6 has at least one corresponding `[Fact]` or `[Theory]` method.
- `CooperativeActivation_TwoLogicalNodes_RequiresBothFlags`: after posting LN 42 only, a `Task.Delay(1000)` settling wait confirms agent is still in `AwaitingSafeWindow`; after posting LN 43, `SignalSent: true` is returned and the agent reaches `Active` within the `EventuallyAsync` window.
- `CooperativeActivation_MasterRestart_RecoversViaHeartbeat`: master restart followed by fake-app `Heartbeat` re-posts; agent reaches `Active` for v2 within `TimeSpan.FromSeconds(30)`; `master.UpstreamReadCount` does not increase due to restart.
- `CooperativeActivation_FakeAppAlwaysOpenPolicy_AutoActivates`: `fakeAppState.WindowPostsSent >= 1` and `fakeAppState.PendingChecksPerformed >= 1` after test; agent reached `Active` without any `PostSafeWindowAsync` call from the test runner.
- `dotnet test --filter Phase=6` selects all tests from this task and zero tests from Phases 1–5.
- Phase 1–5 tests continue to pass: `dotnet test --filter Phase=1`, `--filter Phase=2`, `--filter Phase=3`, `--filter Phase=4`, `--filter Phase=5` all exit 0 (no regression from Phase 6 changes).
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

### SYN-P6-011: AwaitingSafeWindow Staleness Checker
**Goal:** Implement the `StaleAwaitingWindowChecker` background service on the master that periodically scans all `AwaitingSafeWindow` intents and emits an operator-message warning when an intent has waited longer than the `staleAfter` threshold declared in the bundle manifest's `activation` directive.

**Design Reference:** phase6_design.md §8 (stale intent detection: `StaleAwaitingWindowChecker : BackgroundService`, scan interval default 60 s, `staleAfter` threshold from `manifest.activation.staleAfter`, operator-message warning format, implementation step 17 in design sequence), §7.2 (activation directive schema: `staleAfter` as ISO 8601 duration, e.g., `"PT30M"`), §3.5 (operator-message service interface)

**Test Design Reference:** phase6_test_design.md §6.6 (`CooperativeActivation_StaleAfterThreshold_EmitsWarning` edge-case scenario), §4.6 (`TestMasterClient.GetOperatorMessagesAsync` used to assert warning was emitted)

**Deliverables:**
- `StaleAwaitingWindowChecker : BackgroundService` in `SyncSystem.Master`: every `SafeWindow.StaleCheckIntervalSeconds` seconds (default 60; configurable in `appsettings.json`), queries `IIntentRepository` for all `AwaitingSafeWindow` intents; for each, reads `activation.staleAfter` from the bundle manifest; when `UtcNow - intent.EnteredStateAt >= staleAfter`, calls `IOperatorMessageService.WarnAsync(...)` with agent ID, bundle ID, version, blocking logical-node IDs, and elapsed time.
- De-duplication: warning for the same `intentId` emitted at most once per `staleAfter` elapsed interval (tracks `lastWarnedAt` per intent in-memory; warns again only after another full `staleAfter` elapses).
- `staleAfter` field parsing: `System.Xml.XmlConvert.ToTimeSpan(value)` (ISO 8601 duration); if absent from manifest, checker skips that intent silently.
- Test knob: `SafeWindow.StaleCheckIntervalSeconds = 1` in test topologies for fast assertion.

**Success Conditions:**
- A bundle published with `activation.staleAfter: "PT5S"` and deployed to an agent that never posts `windowOpen: true`: after ≥ 5 s, `TestMasterClient.GetOperatorMessagesAsync()` returns at least one warning entry naming the intent and bundle.
- A bundle published without `activation.staleAfter`: no staleness warning is emitted regardless of elapsed time.
- `StaleCheckIntervalSeconds = 1` in test topology: warning appears within 3 seconds of the `staleAfter` threshold being crossed.
- De-duplication: only one warning emitted per `staleAfter` interval; a second warning does not appear until another full `staleAfter` has elapsed.
- `CooperativeActivation_StaleAfterThreshold_EmitsWarning` from phase6_test_design.md §6.6 passes.
- All Phase 6 integration tests pass: `dotnet test --filter Phase=6` exits 0 across 10 consecutive runs.

---

## Phase 7: Chunked Huge-File Transfer
**Design:** [phase7_design.md](phase7_design.md)
**Test Design:** [phase7_test_design.md](phase7_test_design.md)

---

### SYN-P7-001: ChunkedHugeFileEngine on Agent
**Goal:** Implement `ChunkedHugeFileEngine` as an `ITransferEngine` — automatically selected when `manifest.container == "none"` — that pre-allocates the staging file as sparse via `FileStream.SetLength`, builds a work list from unverified chunks, and drains it through a `SemaphoreSlim(MaxParallelChunks)`. Configurable parallelism (default 4), with chunk-aggregated progress reporting (`progressPct = verifiedChunks * 100 / totalChunks`).

**Design Reference:** phase7_design.md §3.1 (concurrency model: SemaphoreSlim work-list drain), §3.4 (per-task FileStream Approach B: FileShare.ReadWrite, seek to chunk offset), §3.5 (pre-allocation via SetLength — fast metadata operation, physical blocks only on write), §5.2 (engine selection by manifest.container), §7.1 (engine code sketch), §8.1 (agent.json ChunkedHugeFile config section)

**Test Design Reference:** phase7_test_design.md §2.1 (ChunkedHugeFileEngine mechanics: pre-allocate sparse, load ChunkState, drain via SemaphoreSlim), §3.2 (agent.json config tweaks: MaxParallelChunks overridable per test)

**Deliverables:**
- `ChunkedHugeFileEngine` class implementing `ITransferEngine` in `SyncSystem.Agent`
- `ChunkedHugeFileOptions` configuration record: `MaxParallelChunks` (default 4), `MaxChunkAttempts` (default 3), `BufferSizeBytes` (default 1 MiB)
- Pre-allocation: `FileStream.SetLength(manifest.File.Size)` on first transfer attempt; does not re-truncate if file already exists at the correct length
- Engine selection in agent runner: `manifest.Container == ContainerKind.None && manifest.Chunks != null` → `ChunkedHugeFileEngine`; `ContainerKind.Zip` → existing `DirectHttpEngine`
- Per-task `FileStream` with `FileShare.ReadWrite` opened at each chunk's offset (Approach B)
- `SemaphoreSlim(MaxParallelChunks)` concurrency gate around chunk tasks
- `MaxConnectionsPerServer` on agent's `HttpClient` set equal to `MaxParallelChunks`
- Progress reporting via `IProgress<TransferProgress>`: `percentComplete = 100 * completedChunks / totalChunks`
- `agent.json` `ChunkedHugeFile:` section wired into DI
- Structured log: "Resuming chunked transfer: {Verified}/{Total} chunks already verified, downloading {Pending}"

**Success Conditions:**
- `SelectEngine` returns `ChunkedHugeFileEngine` for a manifest with `container == "none"` and non-empty `chunks[]`, and `DirectHttpEngine` for `container == "zip"`.
- Pre-allocation creates the staging file at exactly `manifest.File.Size` bytes before any chunk download begins; a subsequent restart does not call `SetLength` again.
- `MaxParallelChunks = 1` and `MaxParallelChunks = 4` both execute without exception against a stub HTTP server serving known chunks.
- Progress reports are emitted as chunks complete; the final progress report has `percentComplete = 100`.
- `MaxConnectionsPerServer` on the `HttpClient` equals `MaxParallelChunks` from config.
- Master and relay side are **not modified** by this task; all changes are confined to the agent.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-002: ChunkState SQLite Table
**Goal:** Introduce the `ChunkState` SQLite table in the agent's `agent.db` — tracking per-chunk verification state for each `(bundleId, version)` — with a schema migration from the Phase 2 baseline and a complete `IChunkStateRepository` / `ChunkStateRepository` implementation.

**Design Reference:** phase7_design.md §6.1 (table schema: BundleId, Version, ChunkIndex, Verified, LastAttemptAt, FailureCount, BytesAttempted; primary key; IX_ChunkState_Bundle index), §6.3 (restart recovery: load verified set, build work list = Verified=0 or no row)

**Test Design Reference:** phase7_test_design.md §2.4 (ChunkState schema and observable fields), §4.2 (chunk-state observability via /api/test/state/agent), §10 steps 1–2 (IChunkStateRepository + migration sequence)

**Deliverables:**
- `ChunkState` DDL migration applied to `agent.db` on startup (migration numbered sequentially after Phase 2's migrations)
- `IChunkStateRepository` interface with methods: `GetVerifiedSetAsync`, `MarkVerifiedAsync`, `IncrementFailureAsync`, `ClearAsync`
- `ChunkStateRepository` implementation using Dapper against `agent.db`, per code sketch in phase7_design.md §7.2
- `GetVerifiedSetAsync`: single SELECT loading all `Verified=1` rows for `(bundleId, version)` into a `HashSet<int>`
- `MarkVerifiedAsync`: `INSERT ... ON CONFLICT DO UPDATE SET Verified=1, LastAttemptAt=@now`
- `IncrementFailureAsync`: UPSERT incrementing `FailureCount` and updating `LastAttemptAt`
- Unit tests: insert verified, re-insert idempotent, failure count increments, verified set accurate after mixed operations
- Unit tests: migration runs cleanly against a blank DB and against a pre-existing Phase-2-era `agent.db`

**Success Conditions:**
- Migration against a blank DB produces the `ChunkState` table with the schema from phase7_design.md §6.1 (all columns, primary key, `IX_ChunkState_Bundle` index).
- Migration against a pre-existing Phase-2-era `agent.db` succeeds without data loss in other tables.
- `GetVerifiedSetAsync("B", "v1")` on an empty table returns an empty `HashSet<int>`.
- After `MarkVerifiedAsync("B", "v1", 3)`, `GetVerifiedSetAsync` returns `{ 3 }`.
- `MarkVerifiedAsync` is idempotent: calling it twice for the same chunk leaves `FailureCount == 0` and `Verified == 1`.
- After `IncrementFailureAsync("B", "v1", 5)` twice, the row has `FailureCount == 2`.
- `ClearAsync("B", "v1")` removes all rows for that `(bundleId, version)` but not rows for other bundles.
- Master and relay side are **not modified** by this task.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-003: Per-Chunk Download and Verification
**Goal:** Implement the per-chunk download and SHA-256 verification inner loop: byte-range GET per chunk, hash computed during the write stream (single pass, no re-read), comparison against `manifest.chunks[i].sha256`, `ChunkState.MarkVerified` on success, `ChunkResult.Failed` on mismatch or server error.

**Design Reference:** phase7_design.md §4.1 (streaming hash: SHA256.TransformBlock during write, single pass), §4.2 (retry policy: attempt 1 immediate, +5s, +30s; stop at MaxChunkAttempts; IncrementFailureAsync per failed attempt), §7.1 (`TryDownloadAndVerifyAsync` code sketch: Range header, 206 check, excess/insufficient-bytes guards, hash comparison)

**Test Design Reference:** phase7_test_design.md §2.1 (per-chunk mechanics: open FileStream at offset, issue GET with Range header, stream into file, compute SHA-256 during stream), §4.3 (RangeHeaderPattern failure injection for specific chunk targeting), §10 steps 8–9 (sequential variant first; unit tests with stub HTTP server)

**Deliverables:**
- `TryDownloadAndVerifyAsync(TransferJob, ChunkEntry, stagingPath, ct)`: GET with `Range: bytes={offset}-{offset+size-1}`, expects 206, streams into FileStream at chunk offset while feeding bytes through `SHA256.TransformBlock`, compares final hash to `chunk.Sha256`, returns `ChunkResult`
- Excess-bytes guard: if server returns more than `chunk.Size` bytes → `ChunkResult.Failed("server returned excess bytes")`
- Insufficient-bytes guard: if `bytesWritten != chunk.Size` → `ChunkResult.Failed($"got {bytesWritten} bytes, expected {chunk.Size}")`
- Non-206 guard: `ChunkResult.Failed($"expected 206, got {status}")`
- `DownloadAndVerifyChunkAsync` retry wrapper with backoff from phase7_design.md §4.2; calls `IncrementFailureAsync` on each failure
- `ChunkResult` record and `ChunkFailedException` class per phase7_design.md §7.1
- Unit tests: valid chunk (hash matches) → success; tampered bytes → failure after MaxAttempts; 500 response → failure; 206 but 1 byte short → failure

**Success Conditions:**
- Hash is computed from the bytes actually written (streaming, no re-read); an independent post-transfer hash of the staged file bytes confirms agreement.
- A chunk where the server returns incorrect bytes fails with `ChunkResult.Failed` containing "hash mismatch"; `ChunkState.FailureCount` increments once per attempt.
- A chunk where the connection drops at 30 MB (half-chunk) fails with "got N bytes, expected M" and triggers retry.
- After `MaxChunkAttempts`, `DownloadAndVerifyChunkAsync` returns failure without further retries.
- A successful chunk download results in `ChunkState.Verified == 1` for that chunk index.
- Master and relay side are **not modified** by this task; all changes are confined to the agent.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-004: Resume from Last Verified Chunk
**Goal:** Ensure the engine skips already-verified chunks on every invocation: load `ChunkState` rows at engine start, build work list from chunks where `Verified == 0` or no row exists, and never issue a GET for a chunk already marked `Verified == 1`.

**Design Reference:** phase7_design.md §2.2 (agent uses chunk plan: "if ChunkState row exists with Verified=1, skip"), §6.3 (restart recovery: engine loads ChunkState, work list = Verified=0 or no row), §7.1 (engine code sketch: `var verified = await _chunkState.GetVerifiedSetAsync(...)`, `var workList = manifest.Chunks.Where(c => !verified.Contains(c.Index))`)

**Test Design Reference:** phase7_test_design.md §2.2 (resume semantics: all Verified=1 rows skipped on retry; worst-case lost progress bounded by chunks-in-flight), §6.2 (per-chunk resume across network failure), §6.4 (agent restart mid-chunked-transfer), §7.3 (agent crash recovery assertion: `totalAttempted < 1.2 × bundleSize`)

**Deliverables:**
- `GetVerifiedSetAsync` called at the top of `ExecuteAsync`; returned `HashSet<int>` used to filter the work list before any download begins
- Work list construction: `manifest.Chunks.Where(c => !verified.Contains(c.Index)).ToList()`
- Structured log: "Resuming chunked transfer: {Verified}/{Total} chunks already verified, downloading {Pending}" — emitted even on the first attempt (Verified=0 then)
- Integration test: verify ≥30 chunks of a 10 GB bundle, hard-kill agent, restart, confirm work list omits already-verified chunks, confirm final `AllVerified == true`
- `BytesAttempted` aggregate assertion: after agent crash at ~30% into a 10 GB bundle and successful restart, `totalAttempted < 12 GB`
- Regression: `ChunkState` rows for `(bundleId, v1)` do not affect `(bundleId, v2)` — each version's verified set is independent

**Success Conditions:**
- On restart with 40 of 160 chunks already `Verified=1`, the engine downloads exactly 120 chunks; confirmed by `ChunkStateDump.VerifiedCount == 160` and `BytesAttempted` total ≤ `(160 - 40) × chunkSize + ε`.
- A verified chunk's bytes are **never** re-requested after a restart; master cache `upstreamReadCount` does not increase beyond 1.
- `ChunkState` rows from a prior `(bundleId, v1)` transfer do not affect a subsequent `(bundleId, v2)` transfer.
- After an agent crash mid-transfer of a 10 GB sparse bundle, the restart delivers `AllVerified == true` and `totalAttempted < 12 GB` (per §7.3 assertion).
- Master and relay side are **not modified** by this task.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-005: Final Merkle-Root Check
**Goal:** After all chunks verify individually, compute the bundle's `groupHash` from the manifest's chunk hashes (SHA-256 over concatenated raw 32-byte hashes in chunk-index order) and compare to `manifest.groupHash`; advance to `Transferred` only on match; report `VerificationFailed` on mismatch.

**Design Reference:** phase7_design.md §4.3 (`ComputeMerkleRoot` code sketch: foreach chunk `HashFormat.HexToBytes(c.Sha256)`, `sha.TransformBlock`, `HashFormat.Format(sha.Hash)`; mismatch is a hard failure — defense against manifest tampering), §5.1 (Merkle check happens inside `Transferring`; `Verifying` for raw bundles is a residual file-size check only per §7.4)

**Test Design Reference:** phase7_test_design.md §2.5 (Merkle root: SHA-256 of concatenated chunk-hash bytes in index order; mismatch → VerificationFailed), §6.1 (happy path: AllVerified and groupHash check both pass), §9.3 (manifest hash mismatch acceptance test)

**Deliverables:**
- `ComputeMerkleRoot(IReadOnlyList<ChunkEntry> chunks)` private method: iterates chunks in index order, `HashFormat.HexToBytes` for each hash, feeds 32-byte blocks through `SHA256.TransformBlock`, returns `HashFormat.Format(sha.Hash)`
- Post-all-chunks check: `if (computed != manifest.GroupHash) return TransferResult.Failure($"groupHash mismatch: computed {computed}, expected {manifest.GroupHash}")`
- `HandleVerifyAsync` for raw bundles: only checks `fileInfo.Length == manifest.File.Size` (no file re-hash); all heavy verification was done per-chunk during `Transferring`
- `TransferResult.Failure` with mismatch detail propagated through state machine to `TransferFailed`
- Unit test: manifest with correct chunk hashes but wrong `groupHash` → engine returns failure with "groupHash mismatch"
- Unit test: manifest where all chunk hashes and `groupHash` are consistent → engine returns success

**Success Conditions:**
- `ComputeMerkleRoot` for a 16-chunk bundle with all-zero chunks produces the expected constant hash value, verified by a unit test that computes it independently.
- A manifest with correct per-chunk hashes but a tampered `groupHash` causes `TransferResult.Failure("groupHash mismatch")`; agent enters `TransferFailed`, not `Active`.
- A manifest where both per-chunk hashes and `groupHash` are correct causes the engine to return `TransferResult.Success`.
- `HandleVerifyAsync` for raw bundles does **not** re-read the file's bytes; the only check is `file.Length == manifest.File.Size`.
- Merkle root computation is purely in-memory — no additional file I/O after all chunks are written.
- Master and relay side are **not modified** by this task.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-006: Chunk Retry and Corruption Handling
**Goal:** Implement the per-chunk retry policy with configured backoff, failure count tracking in `ChunkState`, operator-message warning when a chunk exhausts its retry budget, and propagation of persistent failure through the state machine to `TransferFailed` — without auto-purging the master cache.

**Design Reference:** phase7_design.md §4.2 (retry policy: attempt 1 immediate, attempt 2 +5s, attempt 3 +30s; stop at MaxChunkAttempts; operator-message warning), §4.4 (persistent failure recovery sequence: agent exhausts retries, reports TransferFailed, operator manually evicts cache, operator retries intent, master refills from NAS, fresh bytes succeed), §8.1 (MaxChunkAttempts default 3)

**Test Design Reference:** phase7_test_design.md §6.2 (persistent failure: Drop with MatchCount:null for chunk 5 → VerificationFailed after 3 attempts; ChunkState[5].FailureCount==3; chunks 0–4 still Verified=true), §6.7 (cache corruption: corrupt byte in master cache; affected chunk fails 3 times; operator evicts; retry succeeds), §4.3 (RangeHeaderPattern failure injection)

**Deliverables:**
- `BackoffFor(int attempt)` static method: attempt 1 → 5s, attempt 2 → 30s, attempt ≥3 → 2 min
- Retry loop in `DownloadAndVerifyChunkAsync`: up to `MaxChunkAttempts` attempts with backoff; each failure calls `IncrementFailureAsync`
- Operator-message warning on exhaustion: `IOperatorMessageService.WarnAsync("Persistent chunk failure on agent {agentId} for bundle {bundleId} v{version} chunk {idx}. Consider purging master cache and retrying.")`
- `ChunkFailedException` propagated from `ExecuteAsync` via `Task.WhenAll`, causing `TransferResult.Failure`
- Agent enters `TransferFailed`; does **not** call any cache eviction endpoint automatically
- Resume on subsequent retry-intent: engine skips previously-verified chunks (SYN-P7-004 semantics); only the failing chunks are re-attempted
- Unit test: stub server always returns wrong hash for chunk 5; after MaxChunkAttempts, `ChunkState[5].FailureCount == 3`; operator-message warning emitted; other chunks unaffected
- Integration test (§6.7): corrupt a byte in master cache within chunk 5's range; second-agent transfer fails after MaxChunkAttempts; `VerificationFailed`; operator evicts via `POST /api/cache/evict`; retry intent reaches `Active`

**Success Conditions:**
- After 3 Drop-injected attempts on chunk 5, `ChunkState[5].FailureCount == 3` and `Verified == 0`.
- All other chunks that verified before the failure remain `Verified == 1`; failure is isolated to the failing chunk.
- Operator-message warning text contains "chunk" and the bundle identity; visible via test-API operator-message log.
- Agent state machine reaches `TransferFailed`; master cache `nasReadCount` stays at 1 (agent did not auto-evict).
- On operator cache evict + retry intent: master performs 1 additional NAS read (`nasReadCount == 2`); previously-verified chunks are skipped; previously-failing chunk succeeds; agent reaches `Active`.
- Master and relay side are **not modified** by this task (the cache eviction endpoint used in tests is implemented in SYN-P7-010 in this same phase).
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-007: SparseBundleFactory Test Helper
**Goal:** Implement `SparseBundleFactory` — a test-framework helper (not production code) that uses `FSCTL_SET_SPARSE` via `DeviceIoControl` to create declared-huge files with near-zero actual disk allocation, paired with deterministic manifests built from the pre-computed `ZeroChunk64MBSha256` constant.

**Design Reference:** phase7_design.md §3.5 (pre-allocation via SetLength creates sparse file on NTFS; physical blocks allocated only on first write), §6.2 (raw-bundle staging layout)

**Test Design Reference:** phase7_test_design.md §4.1 (SparseBundleFactory full class definition: ZeroChunk64MBSha256 constant, CreateSparseRawAsync method, mechanism: sparse file + constant chunk hashes + Merkle root + syncpub), §5.3 (sparse-file property self-test: fileInfo.Length == declared, GetSparseSize < 10 MB), §10 steps 1–3 (ZeroChunk64MBSha256, SparseFile.CreateAsync, SparseBundleFactory.CreateSparseRawAsync), §11 (locked decisions: sparse files are canonical mechanism; constant is pinned; sizes are multiples of 64 MB)

**Deliverables:**
- `SparseBundleFactory` static class in the test framework (`SyncSystem.Tests.Integration`)
- `ZeroChunk64MBSha256` string constant: SHA-256 of 64 × 1024 × 1024 zero bytes, pre-computed and pinned in the form `"sha256:XXXX..."` (computed once via `SHA256.HashData(new byte[64*1024*1024])`)
- `SparseFile.CreateAsync(string path, long declaredSizeBytes)` — Windows-only: opens file, issues `DeviceIoControl(FSCTL_SET_SPARSE)`, sets length to `declaredSizeBytes` via `FileStream.SetLength`; resulting file reads back as zeros with near-zero on-disk allocation
- `SparseBundleFactory.CreateSparseRawAsync(TestCluster, bundleId, version, totalSizeBytes, chunkSizeBytes=64MB, scope=null, ct)`: creates sparse file at publish-source path, builds per-chunk hash list (all `ZeroChunk64MBSha256` for full-size chunks, computed once for tail chunk), computes Merkle root, invokes `syncpub` with `--container=none --chunk-size=N`, returns `PreparedBundle`
- `GetSparseSize(string path)` helper using `GetCompressedFileSize` Win32 API
- Unit test: recomputes `ZeroChunk64MBSha256` at runtime via `SHA256.HashData(new byte[64*1024*1024])` and asserts exact equality — guards against future runtime changes
- Self-test `SparseBundleFactory_FileIsActuallySparse` (§5.3): `fileInfo.Length == 1073741824`; `GetSparseSize(nasFile) < 10 * 1024 * 1024`
- NAS-snapshot failure-capture extension: detects sparse files via `GetCompressedFileSize` (on-disk size << logical size) and writes a metadata record instead of copying bytes — keeps failure artifacts under 10 MB even when 100 GB bundles are in play

**Success Conditions:**
- After `SparseFile.CreateAsync(path, 1073741824L)`, `new FileInfo(path).Length == 1073741824` and `GetSparseSize(path) < 10 MB`; `FSCTL_SET_SPARSE` is explicitly invoked (not relying on implicit sparseness).
- `SparseBundleFactory_FileIsActuallySparse` self-test passes: the published NAS file is sparse per `GetCompressedFileSize`.
- `ZeroChunk64MBSha256` unit test passes on any standard .NET 8 runtime.
- A bundle produced by `SparseBundleFactory` has `container == "none"`, correct `chunks[]` count, all chunk SHA-256s equal `ZeroChunk64MBSha256` (for full-size chunks), and a `groupHash` consistent with those hashes.
- Agent can download, verify, and stage a sparse bundle (downloaded bytes are zeros, matching pre-computed hashes).
- On a test failure during a 1 GB sparse bundle transfer, the failure-artifact directory is under 10 MB (sparse-aware snapshot in effect).
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-008: Test Framework Phase 7 Additions
**Goal:** Extend the test framework with all Phase 7 infrastructure: `PreparedBundles.SparseRaw_*` helpers (1 GB / 10 GB / 100 GB), `TestAgentClient.GetChunkStateAsync`, `ChunkStateDump` / `ChunkStateEntry` DTOs, `ChunkAssertions` helper class, `NetworkFailureRule.RangeHeaderPattern`, `/api/test/state/agent` enriched with `chunkStates[]`, and diagnostic-bundle `chunkStates` extension.

**Design Reference:** phase7_design.md §6.1 (ChunkState schema — backing the observability layer), §8.1 (agent.json ChunkedHugeFile section — test-overridable)

**Test Design Reference:** phase7_test_design.md §4.2 (ChunkState observability: /api/test/state/agent chunkStates[], TestAgentClient.GetChunkStateAsync, ChunkStateDump/ChunkStateEntry records), §4.3 (NetworkFailureRule.RangeHeaderPattern: regex matched against Range header; null = any), §4.4 (PreparedBundles.SparseRaw_* helpers: 1 GB / 10 GB / 100 GB; all multiples of 64 MB), §4.5 (ChunkAssertions: AssertAllVerifiedAsync, AssertVerifiedCountAsync, AssertChunkAttemptsAsync with ChunkStateDump in failure messages), §4.6 (diagnostic bundle agentStates[].chunkStates[]), §5.1 (fixture size table and disk-usage budget)

**Deliverables:**
- `ChunkStateDump` record: `BundleId`, `Version`, `TotalChunks`, `VerifiedCount`, `IReadOnlyList<ChunkStateEntry> Chunks`; computed `bool AllVerified`, `int FailedAttempts`
- `ChunkStateEntry` record: `Index`, `Verified`, `FailureCount`, `BytesAttempted`, `LastAttemptAt`
- `TestAgentClient.GetChunkStateAsync(string bundleId, string version, ct)`: calls `GET /api/test/state/agent`, extracts `chunkStates[]`, deserializes to `ChunkStateDump`
- `/api/test/state/agent` endpoint enriched with `chunkStates[]` from agent's SQLite `ChunkState` table, grouped by `(bundleId, version)`
- `NetworkFailureRule` extended with `string? RangeHeaderPattern` (optional; null = match any, preserving all existing behaviour); failure-injection middleware updated to also match this regex against the `Range` header value when non-null
- `PreparedBundles.SparseRaw1GBAsync(cluster, bundleId, version, scope)` — 16 chunks × 64 MB
- `PreparedBundles.SparseRaw10GBAsync(cluster, bundleId, version, scope)` — 160 chunks × 64 MB
- `PreparedBundles.SparseRaw100GBAsync(cluster, bundleId, version, scope)` — 1600 chunks × 64 MB; intended for Heavy-tagged tests only
- `ChunkAssertions.AssertAllVerifiedAsync(cluster, agentId, bundleId, version)` — failure message includes full `ChunkStateDump`
- `ChunkAssertions.AssertVerifiedCountAsync(cluster, agentId, bundleId, version, expected)` — asserts exact count
- `ChunkAssertions.AssertChunkAttemptsAsync(cluster, agentId, bundleId, version, chunkIndex, expectedFailureCount)` — asserts per-chunk failure count
- Diagnostic bundle `agentStates[].chunkStates[]` per phase7_test_design.md §4.6; accessible via `cluster.GetDiagnosticBundleAsync()`
- `agent.json` template extended with `ChunkedHugeFile:` section; cluster config API allows per-test override of `MaxParallelChunks`

**Success Conditions:**
- `PreparedBundles.SparseRaw1GBAsync` returns a `PreparedBundle` whose manifest has `chunks.Length == 16`; all chunk SHA-256s equal `ZeroChunk64MBSha256`.
- `TestAgentClient.GetChunkStateAsync("TerrainDB", "v1")` after a successful 1 GB transfer returns `AllVerified == true` and `VerifiedCount == 16`.
- A `NetworkFailureRule` with `RangeHeaderPattern = @"bytes=335544320-"` trips only on chunk-5 requests; a chunk-0 request (`bytes=0-67108863`) is not affected; existing tests using rules without `RangeHeaderPattern` are unaffected.
- `ChunkAssertions.AssertAllVerifiedAsync` passes after a successful 1 GB transfer; the assertion failure message includes the full `ChunkStateDump` when it fails.
- `ChunkAssertions.AssertChunkAttemptsAsync(cluster, "SIM-01", "TerrainDB", "v1", 5, 1)` passes after a single injected failure on chunk 5.
- Diagnostic bundle from `cluster.GetDiagnosticBundleAsync()` includes `chunkStates[]` for each agent that performed a chunked transfer.
- Phase 1–6 tests are unaffected: `NetworkFailureRule.RangeHeaderPattern` is null by default; middleware behaviour for all existing tests is unchanged.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-009: Phase 7 Integration Tests
**Goal:** Implement the complete Phase 7 integration test suite covering all scenarios from phase7_test_design.md §6–§7: chunked transfer happy path, per-chunk resume across network failure, master restart mid-transfer, agent restart mid-transfer, parallel chunk concurrency, cache coalescing CAL invariants, chunk hash mismatch / cache corruption, cascade CAL, and the heavy 100 GB sparse transfer.

**Design Reference:** phase7_design.md §9 (acceptance tests: §9.1 happy path, §9.2 resume cases, §9.3 verification cases, §9.4 concurrency, §9.5 edge cases), §1.3 (definition of done: operator kills network mid-chunk; next attempt resumes from last completed chunk, not start)

**Test Design Reference:** phase7_test_design.md §6 (all scenario tables: §6.1 happy path, §6.2 per-chunk resume, §6.3 master restart, §6.4 agent restart, §6.5 parallel concurrency, §6.6 cache coalescing, §6.7 cache corruption, §6.8 Heavy 100 GB), §7 (assertion patterns with code: §7.1 happy path, §7.2 per-chunk resume, §7.3 agent crash recovery, §7.4 cascade CAL), §9.1–§9.2 (CI/CD workflow YAML), §11 (locked decisions)

**Deliverables:**
- All test methods in `SyncSystem.Tests/Phase7/` with `[Trait("Phase", "7")]` on every `[Fact]` and `[Theory]`
- `ChunkedTransfer_OneGBSparse_AllChunksVerified` (§7.1): `Minimal` topology; 1 GB sparse bundle; agent reaches `Active`; `AllVerified == true`; `VerifiedCount == 16`; `FailedAttempts == 0`
- `ChunkedTransfer_ChunkFailure_OnlyThatChunkRetries` (§7.2): inject `Drop` with `RangeHeaderPattern` for chunk 5, `MatchCount=1`; agent reaches `Active`; `chunk5.FailureCount >= 1`; all other chunks `FailureCount == 0`
- `ChunkedTransfer_MidChunkDrop_ChunkRetriesFromScratch`: inject `Drop` with `AfterBytes: 30_000_000` for chunk 5; agent reaches `Active`; chunk 5 shows `FailureCount >= 1`
- `ChunkedTransfer_MultipleChunkFailures_AllEventuallyVerified`: inject Drop rules for chunks 5, 6, 7 individually; all three show `FailureCount >= 1`; all others 0; `AllVerified == true`
- `ChunkedTransfer_PersistentChunkFailure_ReachesVerificationFailed`: persistent Drop for chunk 5 (`MatchCount: null`); state is `VerificationFailed`; `ChunkState[5].FailureCount == 3`; chunks 0–4 remain `Verified == true`
- `ChunkedTransfer_RecoveryAfterRuleRemoved`: persistent rule then remove and retry intent; chunk 5 eventually succeeds; agent reaches `Active`
- `ChunkedTransfer_MasterRestartMidTransfer` (§6.3): 10 GB bundle; restart master at ~50% chunks verified; agent resumes after master recovery; master `nasReadCount == 1`
- `ChunkedTransfer_AgentRestart_ResumesFromChunkState` (§7.3): 10 GB bundle; kill agent at ≥30 chunks verified; restart; `AllVerified == true`; `totalAttempted < 12 GB`
- `ChunkedTransfer_AgentRestartCycle_PreservesChunkState`: kill, restart, kill, restart; `ChunkState` survives each cycle; `AllVerified == true`; total chunk fetches < 2 × totalChunks
- `ChunkedTransfer_MaxParallelChunks_1_Sequential`: `MaxParallelChunks=1`; 1 GB bundle; transfer completes; no race conditions
- `ChunkedTransfer_MaxParallelChunks_16_High`: `MaxParallelChunks=16`; 1 GB bundle; transfer completes; no file corruption; all chunk bytes at correct offsets
- `ChunkedTransfer_NonOverlappingWrites_BytesAtCorrectOffset`: after transfer, bytes at each chunk's declared offset are all zeros; no chunk wrote outside its declared range
- `ChunkedTransfer_CacheCoalescing_5Agents_OneNasRead` (§6.6): `MasterPlusAgents(5)`, 1 GB bundle, `NasReadDelayMs=500`; all 5 active; master `nasReadCount == 1`
- `ChunkedTransfer_TwoSegments_OneNasReadOneMasterReadPerRelay` (§7.4): `TwoSegments(2, 2)`, 1 GB; all 4 agents active; master `nasReadCount == 1`; each relay `upstreamReadCount == 1`; all `AllVerified == true`
- `ChunkedTransfer_CacheCorruption_ChunkHashMismatch` (§6.7): corrupt 1 byte in master cache within chunk 5's range; second agent's transfer fails chunk 5 after 3 attempts; `VerificationFailed`; `ChunkState[5].FailureCount == 3`
- `ChunkedTransfer_CacheCorruption_EvictAndRetrySucceeds` (§6.7): after corruption failure, `POST /api/cache/evict`; retry intent; master `nasReadCount == 2`; agent reaches `Active`
- `ChunkedTransfer_MerkleRootMismatch_RejectsBundle`: manifest with correct per-chunk hashes but wrong `groupHash`; engine returns failure with "groupHash mismatch"; agent enters `TransferFailed`
- `SparseBundleFactory_FileIsActuallySparse` (§5.3): 1 GB sparse file; `fileInfo.Length == 1073741824`; `GetSparseSize < 10 MB`
- `ZeroChunk64MBSha256_ConstantMatchesComputedValue`: recomputes from `SHA256.HashData(new byte[64*1024*1024])`; asserts equality with pinned constant
- `ChunkedTransfer_Heavy_100GBSparse_SingleAgent` (`[Trait("Heavy","true")]`, §6.8): `SparseRaw_100GB`, `Minimal`; 1600 chunks all verified; agent reaches `Active`; no per-chunk failure
- `.github/workflows/phase7-tests.yml` committed: runs `.\scripts\run-tests.ps1 -Phase 1-7` on `windows-latest`, 30-minute timeout, pre-job stray-process kill covering `dotnet syncpub SyncMaster SyncAgent FakeApp`, uploads `*.trx` and failure artifacts
- Heavy nightly workflow updated: adds Phase 7 heavy tests; timeout extended to 60 minutes
- Phase 1–6 regression: `dotnet test --filter Phase=1` through `--filter Phase=6` all exit 0

**Success Conditions:**
- Every scenario row in phase7_test_design.md §6.1–§6.8 has at least one corresponding `[Fact]` or `[Theory]` method.
- `ChunkedTransfer_AgentRestart_ResumesFromChunkState`: pre-kill `VerifiedCount >= 30`; post-restart `AllVerified == true`; `totalAttempted < 12 GB` — confirms chunk-level resume, not full re-download.
- `ChunkedTransfer_PersistentChunkFailure_ReachesVerificationFailed`: `ChunkState[5].FailureCount == 3`; chunks 0–4 remain `Verified == true`; operator-message warning visible in test-API log.
- `ChunkedTransfer_CacheCorruption_EvictAndRetrySucceeds`: master `nasReadCount == 2` after evict+retry confirms fresh NAS fill; agent reaches `Active`.
- `ChunkedTransfer_TwoSegments_OneNasReadOneMasterReadPerRelay`: master `upstreamReadCount == 1`; both relays `upstreamReadCount == 1`; all 4 work-agents `AllVerified == true`.
- `SparseBundleFactory_FileIsActuallySparse`: `GetSparseSize(nasFile) < 10 * 1024 * 1024` — sparse property verified via `GetCompressedFileSize` Win32 API.
- `dotnet test --filter Phase=7` selects all Phase 7 tests and zero tests from Phases 1–6.
- Phase 1–6 tests continue to pass (no regression): `dotnet test --filter Phase=1` through `--filter Phase=6` all exit 0.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

### SYN-P7-010: Basic POST /api/cache/evict Endpoint
**Goal:** Implement `POST /api/cache/evict` on the master as a first-class endpoint that removes a specific cached bundle version from the master pull cache, so that Phase 7's corruption-recovery test (`ChunkedTransfer_CacheCorruption_EvictAndRetrySucceeds`) can pass. SYN-P11-008 will extend this with GC-integrated trash management and relay-scoped variants.

**Design Reference:** phase4_design.md §3.5 (eviction endpoint concept: request shape, 204/409/404 response semantics), phase7_design.md §4.4 (persistent failure recovery: operator evicts cache entry; master refills from NAS on next request; agent retries successfully)

**Test Design Reference:** phase7_test_design.md §6.7 (`ChunkedTransfer_CacheCorruption_EvictAndRetrySucceeds`: after chunk corruption causes `VerificationFailed`, operator calls `POST /api/cache/evict`; retry intent triggers fresh NAS fill; `nasReadCount == 2`; agent reaches `Active`)

**Deliverables:**
- `POST /api/cache/evict` endpoint on master: JSON body `{ "bundleId": string, "version": string }`.
- `Cached` state: moves version directory to `{CacheRoot}/_trash/{bundleId}/{version}/` via `Directory.Move`; updates `ICacheCoordinator` to `NotCached`; returns HTTP 204.
- `Filling` state: returns HTTP 409 with body `{ "error": "EntryFilling", "message": "Cache fill in progress" }`; no state change.
- Entry not in coordinator: returns HTTP 404.
- `ICacheCoordinator.EvictAsync(string bundleId, string version)` method added.
- `_trash/` directory swept on startup by the Phase 4 orphan-cleanup routine; SYN-P11-009 adds a scheduled sweep.
- `TestMasterClient.EvictCacheAsync(string bundleId, string version, CancellationToken ct)` — referenced by SYN-P7-009; this task provides the implementation.

**Success Conditions:**
- `POST /api/cache/evict` on a `Cached` entry returns HTTP 204; entry is absent from `GET /api/cache/status` immediately after; version directory absent from `{CacheRoot}/bundles/{bundleId}/{version}/`.
- `POST /api/cache/evict` on a `Filling` entry returns HTTP 409; fill completes successfully afterward; no corruption introduced.
- `POST /api/cache/evict` on an entry not in the coordinator returns HTTP 404.
- After eviction + retry intent, master performs a fresh NAS fill (`nasReadCount` increments from 1 to 2); agent receives correct bytes and reaches `Active`.
- `ChunkedTransfer_CacheCorruption_EvictAndRetrySucceeds` from SYN-P7-009 passes.
- Phase 4 regression tests unaffected.
- All Phase 7 integration tests pass: `dotnet test --filter Phase=7` exits 0 across 10 consecutive runs.

---

## Phase 8: Recordings Upload, Session Lifecycle, Replay
**Design:** [phase8_design.md](phase8_design.md)
**Test Design:** [phase8_test_design.md](phase8_test_design.md)

---

### SYN-P8-001: Agent Recording Zip Staging
**Goal:** Implement the agent-side zip staging step (Stage A of the upload protocol): on receipt of an `UploadRecording` command from the master, validate declared source file paths and sizes, create a compressed temp zip at `{DataRoot}/staging/uploads/upload-{sessionId}-{logicalNodeId}.zip` using Deflate Optimal, record the zip's total size and SHA-256 in the `RecordingUploadJob` SQLite row, and transition the job from `Preparing` to `Uploading` (or `Failed` if source files are missing or inaccessible).

**Design Reference:** phase8_design.md §3.1 (Stage A — local zip creation: validation, zip path, Deflate Optimal, SHA-256 recording); §6.1 (SQLite `RecordingUploadJob` schema: `State`, `TempZipPath`, `SourceFilesJson`, `TotalBytes`, `NextChunkIndex`); §6.2 (local directory layout: `staging/uploads/`); §6.3 (upload state machine: `Preparing → Uploading`, `Preparing → Failed`); §6.5 (restart behaviour for `Preparing` state: delete partial temp zip, restart zipping); §10.1 (`UploadRecording` `CommandAction` enum value); §10.2 (`UploadRecording` command payload: `sessionId`, `logicalNodeId`, `files[]`)

**Test Design Reference:** phase8_test_design.md §2.1 (per-LN upload lifecycle state machine, `Preparing → Uploading` transition); §4.1 (`FakeAppHandle.DeclareRecordingAsync` — writes declared files to disk and triggers `POST /api/recordings`); §6.1 (happy-path scenario: single LN 1 MB, agent's `RecordingUploadJob.State = Complete`, `bytesUploaded == totalBytes`); §6.2 (upload mechanics: source file missing → `Preparing → Failed`; size change between declare and zip → restart zip from scratch)

**Deliverables:**
- `RecordingUploadJob` SQLite table on agent with columns per phase8_design.md §6.1: `SessionId`, `LogicalNodeId`, `IntentId`, `State`, `TempZipPath`, `SourceFilesJson`, `TotalChunks`, `TotalBytes`, `NextChunkIndex`, `FailureCount`, `StartedAt`, `UpdatedAt`; indices `IX_RecordingUploadJob_State`
- `RecordingUploader.StageZipAsync(Command cmd, CancellationToken ct)` — validates each declared file path exists and size matches; creates `{DataRoot}/staging/uploads/upload-{sid}-{ln}.zip` using `System.IO.Compression.ZipArchive` with `Deflate` / `Optimal`; records per-file SHA-256 in `SourceFilesJson` (for changed-file detection on retry); computes temp zip total bytes and SHA-256; calls `_repo.MarkUploadingAsync` on success
- `RecordingCommandHandler.HandleUploadRecordingAsync` — entry point dispatched by `StateMachineRunner` on `CommandAction.UploadRecording`; calls `StageZipAsync` then hands off to chunk upload (SYN-P8-002)
- `RecordingUploadRepository.GetOrCreateAsync`, `MarkUploadingAsync`, `MarkFailedAsync`, `GetAsync` — SQLite CRUD for `RecordingUploadJob`
- Restart recovery: on agent start, `RecordingUploadRepository.FindPreparingJobsAsync` deletes any partial temp zip and resets state to allow re-staging; `FindUploadingJobsAsync` returns jobs ready for chunk resume (SYN-P8-008)
- `CommandAction.UploadRecording` enum value and deserialization of `Command.Files[]` and `Command.LogicalNodeId`

**Success Conditions:**
- Given a `CooperativeSingleLogicalNode` cluster with `FakeApp(42)` declaring a 1 MB file: agent's `RecordingUploadJob` transitions through `Preparing`; `staging/uploads/upload-{sid}-42.zip` exists on disk before the first chunk PUT; zip is a valid zip archive containing the declared file with Deflate compression.
- Source file missing at zip time: agent transitions `Preparing → Failed`; `RecordingUploadJob.State == "Failed"`; no temp zip left on disk; `RecordingUpload` intent on master shows state `Failed`.
- Agent restart during `Preparing` (partial temp zip present): on restart, partial zip is deleted; agent re-enters `Preparing` and re-creates the zip; eventually reaches `Uploading`.
- `SourceFilesJson` on the `RecordingUploadJob` row contains the path, declared size, and SHA-256 of each input file recorded at zip-creation time.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-002: Chunked Recording Upload
**Goal:** Implement Stage B of the upload protocol on the agent: read the temp zip in sequential 64 MB chunks, PUT each chunk to the master with an `X-Chunk-SHA256` header, persist `NextChunkIndex` in SQLite after each successful 204 response (enabling per-chunk resume), apply the 3-attempt retry policy (backoff: 5 s, 30 s, 2 min) on transient errors, and POST to the complete endpoint after all chunks are sent.

**Design Reference:** phase8_design.md §3.1 (Stage B — chunked upload loop: `NextChunkIndex`, 64 MB buffer, SHA-256 per chunk, `NextChunkIndex` increment on 204, retry on 4xx/5xx); §3.2 (chunk size fixed at 64 MB; last chunk smaller); §3.3 (PUT endpoint contract: `X-Chunk-SHA256` required, 204 success, 409 hash mismatch response); §3.4 (POST complete endpoint contract: body `totalChunks`, `totalBytes`, `finalSHA256`; 200 response with `nasPath`); §6.1 (`RecordingUploadJob.NextChunkIndex` persisted per successful chunk); §12.1 (`RecordingUploader.UploadAsync` code sketch: Stage B loop, `PutChunkAsync` helper, complete call)

**Test Design Reference:** phase8_test_design.md §2.1 (chunked PUT loop, per-chunk 204, `NextChunkIndex` increment); §6.1 (single LN 70 MB file → exactly 2 chunks, verified via `diagnostic.recordings.uploadIntents[].totalChunks`); §6.2 (chunk hash mismatch injected via fault → master returns 409 → agent retries chunk; final SHA-256 mismatch on complete → 409 → agent may re-PUT); §6.3 (agent restart mid-upload: resumes from `NextChunkIndex`); §7.3 (master restart mid-upload test code: verifies `NextChunkIndex` survives and upload resumes from correct chunk)

**Deliverables:**
- `RecordingUploader.UploadAsync` Stage B: sequential chunk loop from `job.NextChunkIndex` to `job.TotalChunks - 1`; `FileStream.Seek` to `chunkIndex * 64MB`; `SHA256.HashData` per chunk buffer; PUT with `X-Chunk-SHA256: sha256:{hex}`; on 204 → `_repo.SetNextChunkIndexAsync`; on 409 → do not retry (corrupted chunk); on other 4xx/5xx → retry up to 3 times with backoff delays (5 s, 30 s, 2 min)
- `RecordingUploadRepository.SetNextChunkIndexAsync`, `IncrementFailureAsync` — per-chunk SQLite mutations
- POST complete: `{ totalChunks, totalBytes, finalSHA256 }` to `/content/recordings/{sid}/{ln}/complete`; on 200 → `_repo.MarkCompleteAsync`, delete temp zip, `_hub.AckCommandAsync(intentId, Complete)`; on 409 → `MarkFailedAsync`
- Progress reporting: `_hub.ReportStatusAsync(Uploading, pctComplete)` after each successful chunk; `pct = (N+1) * 100 / totalChunks`
- `UploaderOptions`: `ChunkSizeBytes` (default 67108864), `MaxChunkAttempts` (default 3), `RetryDelaysSeconds` (5, 30, 120)
- Uploads go directly to master, never through relay; `_slice.Current.DataSource.Url` always resolves to the master URL for recording uploads

**Success Conditions:**
- Single LN 70 MB file: `RecordingUploadJob.TotalChunks == 2`; master `_staging/{sid}/42/chunks/` contains exactly files `0` and `1` after both chunks accepted; POST complete succeeds; `/NAS/Recordings/{sid}/42.zip` exists.
- `NextChunkIndex` is persisted to SQLite after each 204; an agent killed between chunk N and chunk N+1 resumes from N on restart without re-sending chunk N.
- Chunk hash mismatch injected for one chunk: master returns 409; agent logs warning, increments `FailureCount`, and marks the job `Failed` (409 is not retried by the agent); `RecordingUploadJob.State == "Failed"`.
- Upload goes directly to master (verified by checking `_staging/` appears on master, not on any relay); relay data-plane request counters are zero for recording uploads.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-003: Master Recording Receive and NAS Staging
**Goal:** Implement the master-side chunk receive and assembly pipeline: accept PUT requests for individual 64 MB chunks (validate `X-Chunk-SHA256`, write atomically to `_staging/{sessionId}/{logicalNodeId}/chunks/{N}` via `.tmp`-then-rename), accept the POST complete request (verify all chunks present, verify `totalBytes` and `finalSHA256` by streaming assembly, atomically move assembled zip to `/NAS/Recordings/{sessionId}/{logicalNodeId}.zip`), delete `_staging` entry, and update session state. Also implement master startup cleanup of orphaned staging entries per system design §5.3.

**Design Reference:** phase8_design.md §3.3 (PUT endpoint contract: status codes, hash validation, write to `_staging/{sid}/{ln}/chunks/{N}` via `.tmp`); §3.4 (complete endpoint contract: chunk count verification, streaming assembly with running SHA-256, `finalSHA256` verification, atomic move to `/NAS/Recordings/{sid}/{ln}.zip`, staging cleanup); §5.1 (NAS layout: `_staging/`, final session folder, `_trash/`); §5.2 (atomic operations table: `.tmp` rename for chunks, `_assembled.zip` intermediary, `File.Move` for final placement); §5.3 (startup cleanup: delete orphan `_staging/{sid}/{ln}/` where no living Executing intent exists; delete `_staging` for Complete intents); §12.2 (chunk receive endpoint code sketch); §12.3 (complete endpoint code sketch)

**Test Design Reference:** phase8_test_design.md §2.1 (master side of upload: chunk validation, staging layout, assemble on complete); §2.3 (NAS layout assertions: `_staging/`, per-LN zip, `_session.json`); §4.3 (`RecordingsLayout` helpers: `NasStagingChunksDir`, `NasStagingChunkFile`, `NasNodeZip`); §6.2 (chunk hash mismatch → 409 from PUT; final SHA-256 mismatch → 409 from complete); §6.4 (master restart: `_staging/` chunks survive restart; agent resumes; assembly succeeds with pre-restart chunks intact)

**Deliverables:**
- `PUT /content/recordings/{sessionId:guid}/{logicalNodeId:int}/chunks/{n:int}` endpoint: extract and validate `X-Chunk-SHA256` header (400 if missing); verify session and active upload intent exist (404 if not); stream body to `{stagingDir}/{n}.tmp`; compute SHA-256 of received bytes; compare to declared hash (409 on mismatch); `File.Move` tmp → `{n}`; update `intent.BytesUploaded`; return 204
- `POST /content/recordings/{sessionId:guid}/{logicalNodeId:int}/complete` endpoint: enumerate `chunks/` directory for files with integer names; verify count == `body.TotalChunks` (409 if mismatch); assemble: stream-copy each chunk in order to `_assembled.zip.tmp` while computing running SHA-256 and counting bytes; verify `totalBytes` (409 if mismatch); verify `finalSHA256` (409 if mismatch); `File.Move` assembled to `_assembled.zip`; `File.Move` to `/NAS/Recordings/{sid}/{ln}.zip`; delete `_staging/{sid}/{ln}/`; update `session.CompletedNodes`; snapshot; return 200 `{ nasPath, completedAt }`
- `GET /content/recordings/{sessionId}/{logicalNodeId}.zip` endpoint: stream directly from `/NAS/Recordings/{sid}/{ln}.zip` (no pull cache); `Results.File` with `enableRangeProcessing: true`; 404 if not found
- `INasPaths.RecordingStagingChunks(sessionId, logicalNodeId)` — path helper for `_staging/{sid}/{ln}/chunks/`
- `RecordingStartupCleaner.CleanOrphanedStagingAsync(ct)` — called on master startup: deletes `_staging/{sid}/{ln}/` for any (sid, ln) with no living Executing intent in snapshot or with Complete intent; leaves Executing intent staging intact; deletes `_trash/` entries older than `TrashRetentionHours`
- Master `Recordings` config section: `NasRoot`, `ChunkSizeBytes` (67108864), `MaxConcurrentUploads` (64), `StartupCleanupOnStaleStaging` (true)

**Success Conditions:**
- PUT with missing `X-Chunk-SHA256` header returns 400; no staging file created.
- PUT with body whose SHA-256 does not match declared header returns 409; no staging file committed (`.tmp` cleaned up).
- After all chunks PUT and complete: `/NAS/Recordings/{sid}/{ln}.zip` exists; `_staging/{sid}/{ln}/` is deleted; zip is byte-for-byte equal to the temp zip the agent created.
- Startup cleanup: after simulating a pre-snapshot crash that left orphan `_staging/{sid}/{ln}/` with no intent in snapshot, `RecordingStartupCleaner` deletes it on next master start.
- Master serves `GET /content/recordings/{sid}/{ln}.zip` byte-for-byte identical to what the agent uploaded; `Content-Type: application/zip`.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-004: Session Lifecycle on Master
**Goal:** Implement the full recording session state model on the master: auto-create a `RecordingSession` on the first `POST /api/recordings` for a new `sessionId`, add each subsequent node declaration to `ExpectedNodes`, track `CompletedNodes` as per-LN uploads finish, implement `POST /api/sessions/{id}/finalize` (with optional `expectedNodes` body override and `?force=true`), write `_session.json` to NAS on finalize, persist session and `RecordingUpload` intent state in the master snapshot alongside existing intents.

**Design Reference:** phase8_design.md §4.1 (`RecordingSession` record, `SessionStatus` enum, `UploadIntentRecord` record, `UploadIntentState` enum); §4.2 (auto-creation on first POST: `GetOrCreate`, `ExpectedNodes += ln`, intent creation, snapshot, 202 response); §4.3 (finalize: optional `expectedNodes` override, `missing = ExpectedNodes − CompletedNodes`, `status = Complete` if empty / `Partial` if force / 409 if not force, write `_session.json` via `.tmp`-then-rename, update snapshot); §4.4 (intent persistence: `RecordingUpload` and `RecordingDownload` intents in snapshot alongside `Deploy`/`Activate`); §4.5 (session state after master restart: hydrate from snapshot, walk NAS for completed zips, replay Executing intents)

**Test Design Reference:** phase8_test_design.md §2.2 (session lifecycle: auto-create, `Pending → Complete/Partial`, `_session.json` shape); §2.4 (finalize semantics: all complete → 200 `Complete`; missing + no force → 409 with `missingNodes`; missing + force → 200 `Partial`; `expectedNodes` body override changes the authoritative set); §6.5 (finalize scenario table: all-complete, missing-no-force 409, force-partial, `expectedNodes` override, unknown sessionId, re-finalize idempotency)

**Deliverables:**
- `RecordingSession` record: `SessionId`, `CreatedAt`, `FinalizedAt?`, `Status` (`Pending`/`Complete`/`Partial`), `ExpectedNodes`, `CompletedNodes`, `MissingNodes`, `UploadIntents`
- `SessionRepository.GetOrCreate(sessionId)` — creates `Pending` session if absent; adds LN to `ExpectedNodes` if already exists; persists snapshot
- `POST /api/recordings` endpoint: parse `{ sessionId, logicalNodeId, files[] }`; `GetOrCreate`; create `RecordingUpload` intent; dispatch `ReceiveCommand(UploadRecording, ...)`; snapshot; return 202 `{ intentId }`
- `SessionService.FinalizeAsync(sessionId, body, force)`: resolve `ExpectedNodes` (body override takes precedence); compute `missing`; if empty → `Complete`; else if force → `Partial`; else 409 with `{ missingNodes, pendingIntents }`; write `_session.json` (`.tmp`-then-rename); update session in repository; snapshot; return 200 `{ status, finalizedAt, missingNodes }`
- `POST /api/sessions/{sessionId}/finalize` endpoint wired to `SessionService.FinalizeAsync`
- `_session.json` shape: `{ sessionId, finalizedAt, participatingNodes, status, missingNodes }` per phase8_design.md §2.2
- Snapshot serialization extended with `sessions[]` and `recordingIntents[]` arrays, survives master restart with full hydration including `CompletedNodes` reconciliation from NAS zips
- 404 if `sessionId` not found in snapshot or NAS

**Success Conditions:**
- First `POST /api/recordings { sessionId: S, logicalNodeId: 42 }`: session S created in master state with `Status = Pending`, `ExpectedNodes = {42}`; second call with `logicalNodeId: 44` adds 44 to `ExpectedNodes` without creating a new session.
- `POST /api/sessions/S/finalize` when all expected LNs are Complete: returns 200 `{ status: "Complete", missingNodes: [] }`; `/NAS/Recordings/S/_session.json` written with `"status": "Complete"`; `session.FinalizedAt` set.
- `POST /api/sessions/S/finalize` with LN 44 still uploading and no `?force=true`: returns 409 with `missingNodes: [44]`; no `_session.json` written.
- `POST /api/sessions/S/finalize?force=true` with LN 44 still uploading: returns 200 `{ status: "Partial", missingNodes: [44] }`; `_session.json` written with `"status": "Partial"`.
- `POST /api/sessions/S/finalize` with `body.expectedNodes = [42]` when both 42 and 44 are Complete: returns 200 `{ status: "Complete" }` (44 excluded from expected set).
- After master restart, `RecordingSession` and all `RecordingUpload` intents are fully hydrated from snapshot; in-flight upload intents replay to agents.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-005: Session Listing and Deletion
**Goal:** Implement `GET /api/sessions` (list with `status`, `since`, `until`, `cursor`, `limit` filters), `GET /api/sessions/{id}` (full session detail with per-LN intent state), and `DELETE /api/sessions/{id}` (reject if any upload is in-flight with 409, else move NAS folder to `_trash/{ts}-{sessionId}/`, remove session from master state, broadcast `EvictSession` command to all agents). Implement agent-side `EvictSession` handler that removes extracted recordings for the deleted session.

**Design Reference:** phase8_design.md §8.1 (list sessions: query params, response shape including `totalBytes`; `totalBytes` computed from NAS file sizes on demand); §8.2 (session detail: full per-node intent state); §8.3 (delete session: 409 if Executing/Pending intent exists, `Directory.Move` to `_trash/{ts}-{sid}`, snapshot, broadcast `EvictSession`); §8.4 (agent handles `EvictSession`: delete `recordings/{sessionId}/` recursively, delete `ExtractedRecording` rows, ack Complete; idempotent no-op if not present); §8.5 (operator recovery: `_trash/` retention window); §10.1 (`EvictSession` `CommandAction` enum value); §10.2 (`EvictSession` command payload: `sessionId`)

**Test Design Reference:** phase8_test_design.md §2.6 (delete and eviction: `_trash/` move, `EvictSession` broadcast, agent no-op if not present); §4.2 (`TestMasterClient.GetSessionsAsync`, `GetSessionAsync`, `DeleteSessionAsync`); §6.6 (listing scenarios: all sessions, `?status=complete`, `?status=pending`, `GET /{id}` with per-LN intents, unknown id, `totalBytes`); §6.8 (delete and eviction scenarios: delete with no extracted copies, delete with extracted copies on agents, delete with in-flight 409, trash retention)

**Deliverables:**
- `GET /api/sessions` endpoint: reads from `SessionRepository`; supports `status` filter (`pending`/`complete`/`partial`), `since`/`until` date filters, `cursor`/`limit` pagination; computes `totalBytes` by summing NAS `{ln}.zip` file sizes; returns `{ items[], nextCursor }`
- `GET /api/sessions/{sessionId}` endpoint: returns `SessionDetail` with `Summary` (all `SessionSummary` fields) plus `UploadIntents[]` (per-LN `intentId`, `agentId`, `state`, `bytesUploaded`)
- `DELETE /api/sessions/{sessionId}` endpoint: 404 if not found; 409 with message "cancel uploads first" if any `RecordingUpload` intent for this session is `Pending` or `Executing`; else `Directory.Move(/NAS/Recordings/{sid}, /NAS/Recordings/_trash/{ts}-{sid})`; remove session from `SessionRepository`; snapshot; for each agent create and dispatch `EvictSession` intent; return 204
- `EvictSession` intent kind persisted in master snapshot like other intents; agents receive `ReceiveCommand(EvictSession, sessionId)` via SignalR
- `CommandAction.EvictSession` enum value and command payload deserialization on agent
- Agent `RecordingEvictionHandler.HandleEvictSessionAsync(Command cmd, ct)`: if `ExtractedRecording` rows exist for `sessionId`, delete `{DataRoot}/recordings/{sessionId}/` recursively and delete rows; ack Complete (no-op if no rows)
- `_trash/` directory management: `Directory.Move` with timestamp-prefixed name; startup cleanup of `_trash/` entries older than `TrashRetentionHours` (default 168 h)

**Success Conditions:**
- `GET /api/sessions` returns all sessions including `Pending`, `Complete`, and `Partial`; `?status=complete` returns only Complete sessions.
- `GET /api/sessions/{id}` for a Complete session returns `SessionDetail` with `UploadIntents[]` all in `Complete` state and correct `bytesUploaded` values.
- `GET /api/sessions/{unknownId}` returns 404.
- `DELETE /api/sessions/{id}` with an in-flight upload (LN uploading) returns 409; session and NAS folder unchanged.
- `DELETE /api/sessions/{id}` when all uploads complete: `/NAS/Recordings/{sid}/` no longer exists; `_trash/` contains a folder matching `*-{sid}`; all agents receive `EvictSession` and remove their `recordings/{sid}/` directories; agents ack Complete.
- Agents that never replayed the session ack `EvictSession` as a no-op with Complete.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-006: Replay Flow
**Goal:** Implement the replay flow end-to-end: `POST /api/recordings/replay` on master creates one `RecordingDownload` intent per (sessionId, logicalNodeId) targeting the agent hosting each LN, dispatches `DownloadRecording` commands; agent receives command, downloads the zip from `GET /content/recordings/{sid}/{ln}.zip` (served directly from NAS, no pull cache), extracts to `{DataRoot}/recordings/{sessionId}/{logicalNodeId}/`, inserts an `ExtractedRecording` row, and acks Complete. If already extracted, agent updates `LastAccessedAt` and acks Complete immediately without re-downloading.

**Design Reference:** phase8_design.md §7.1 (replay trigger: POST body, 202 response, one `RecordingDownload` intent per (sid, ln)); §7.2 (agent behaviour: check `ExtractedRecording` table first; if present → bump `LastAccessedAt` + ack; else download to staging, extract, insert row, delete staged zip, ack); §7.3 (master serves zip from NAS directly, `Results.File` with range processing; no pull cache for recordings); §7.4 (concurrent replays: each agent gets own HTTP stream; `FileShare.Read`); §6.4 (download state machine: `Preparing → Downloading → Extracting → Complete / Failed`)

**Test Design Reference:** phase8_test_design.md §2.5 (replay: `RecordingDownload` intent kind, agent download-and-extract flow, idempotent re-replay); §4.2 (`TestMasterClient.ReplaySessionAsync`); §5.2 (`PreparedSessions.SeedSessionOnNasAsync` — seeds finalized session on NAS directly for replay tests without live upload); §6.7 (replay scenarios: single LN byte-for-byte match, multi-LN, idempotent re-replay, unknown sessionId, LN not in session, partial session replay, `intent.Kind == "RecordingDownload"`); §7.1 (full lifecycle test code including byte-equality assertion on extracted files)

**Deliverables:**
- `POST /api/recordings/replay` endpoint: parse `{ sessionId, logicalNodeIds[] }`; for each LN, resolve hosting agent from site config; create `RecordingDownload` intent (kind `"RecordingDownload"`, distinct from `"Deploy"`); dispatch `ReceiveCommand(DownloadRecording, sessionId, logicalNodeId)` to target agent; return 202 `{ intents[] }`; 404 if session not found on master or NAS
- `RecordingDownloadHandler.HandleDownloadRecordingAsync(Command cmd, ct)` on agent: query `ExtractedRecording` table for (sid, ln); if found → `UPDATE LastAccessedAt`, ack Complete; else → `GET /content/recordings/{sid}/{ln}.zip` streaming to `staging/downloads/download-{sid}-{ln}.zip`; extract zip to `recordings/{sid}/{ln}/`; insert `ExtractedRecording` row; delete staged zip; ack Complete
- `ExtractedRecording` SQLite table: `SessionId`, `LogicalNodeId`, `LocalPath`, `ExtractedAt`, `LastAccessedAt`, `SizeBytes`; `IX_ExtractedRecording_LastAccessed` index
- `GET /content/recordings/{sessionId}/{logicalNodeId}.zip` endpoint on master (implemented in SYN-P8-003); no pull cache; `FileShare.Read`
- `CommandAction.DownloadRecording` enum value and command payload deserialization
- Intent kind field `"RecordingDownload"` stored in snapshot and returned by `GET /api/intents/{id}`; tests verify `intent.Kind == "RecordingDownload"` (not `"Deploy"`)
- `PreparedSessions.SeedSessionOnNasAsync` helper (test infrastructure, may be in SYN-P8-009) used by replay tests

**Success Conditions:**
- Replay a finalized session (LN 42, 1 MB `recording.bin`): `RecordingDownload` intent reaches Complete; `{DataRoot}/recordings/{sid}/42/recording.bin` exists on the hosting agent; file content is byte-for-byte equal to the original declared content.
- Multi-LN replay: LN 42 and LN 44 on separate agents; both `RecordingDownload` intents Complete; both extracted directories contain correct byte-equal content with no cross-contamination.
- Second replay of same (sid, ln): agent updates `LastAccessedAt` and acks Complete immediately; no new download from master (master request log shows zero new range reads for that zip).
- `intent.Kind == "RecordingDownload"` for all intents created by `POST /api/recordings/replay`.
- Replay of a session with `status: "Partial"` (LN 43 missing): replay for LN 42 succeeds; replay for LN 43 fails with "zip not present on NAS".
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-007: Node-Local LRU GC for Recordings
**Goal:** Implement disk-watermark-driven LRU eviction of extracted recordings on the agent: after every successful extraction and on a periodic schedule (every 30 minutes), check disk usage and `ExtractedRecording` count; if disk free percent falls below `WatermarkPercent` or count exceeds `KeepLastNSessions`, evict the LRU entries (ordered by `LastAccessedAt ASC`) by moving them to `{DataRoot}/recordings/_trash/{ts}-{sid}-{ln}/`; never evict entries with `ActiveReads > 0`; sweep trash after `TrashRetentionHours`.

**Design Reference:** phase8_design.md §9.1 (eviction policy: `WatermarkPercent`, `KeepLastNSessions`, periodic + post-extraction trigger, LRU by `LastAccessedAt`, evict until watermark and count satisfied); §9.2 (ActiveReads detection: Option A — skip entries where `ActiveReads > 0`; note: Phase 8 implements Option A, no pin mechanism); §9.3 (no NAS-side GC; canonical zips on NAS untouched by local GC)

**Test Design Reference:** phase8_test_design.md §2.7 (LRU GC contract: eviction moves to agent `_trash/`, canonical NAS zip untouched, `EvictSession` from operator is separate from GC); §3.2 (agent config: `Recordings.MaxCacheGB = 0.005`, `WatermarkPercent = 90`, `MinRecordingAgeMinutes = 0`, `TrashRetentionHours = 0.0167`); §5.1 (size fixtures: `Recording_1MB`, `Recording_70MB`, `Recording_1GB` Heavy); §6.9 (GC scenarios: fill-past-watermark evicts LRU; `ActiveReads` protection; `MinRecordingAgeMinutes` respected; `EvictSession` vs GC distinction; trash retention); §7.5 (LRU GC test code: 10 × 5 MB sessions replayed; assert cache ≤ watermark; newest session still cached; oldest evicted)

**Deliverables:**
- `RecordingGarbageCollector` service on agent: runs on `IHostedService` periodic timer (30 min default); also triggered synchronously after each successful `RecordingDownloadHandler` extraction
- `GcPolicy` resolved from `agent.json` `Recordings` section: `MaxCacheGB`, `WatermarkPercent`, `MinRecordingAgeMinutes`, `TrashRetentionHours`, `KeepLastNSessions`
- `EvictLruUntilOkAsync(ct)`: query `ExtractedRecording` rows ordered by `LastAccessedAt ASC`; skip rows where `ActiveReads > 0` or age < `MinRecordingAgeMinutes`; for each candidate: `Directory.Move({DataRoot}/recordings/{sid}/{ln}/, {DataRoot}/recordings/_trash/{ts}-{sid}-{ln}/)`, delete `ExtractedRecording` row, log eviction; break when disk free ≥ `WatermarkPercent` and count ≤ `KeepLastNSessions`
- `RecordingTrashSweeper`: called from periodic GC runner; deletes `_trash/` subdirectories older than `TrashRetentionHours`
- `agent.json` `Recordings` section: `CacheRoot`, `MaxCacheGB`, `WatermarkPercent`, `MinRecordingAgeMinutes`, `TrashRetentionHours`, `GcEnabled`, `StagingRoot`
- `ActiveReads` tracking: `ExtractedRecording` table gains `ActiveReads INTEGER NOT NULL DEFAULT 0`; content-serving layer increments on open, decrements on close; GC skips entries where `ActiveReads > 0`
- `EvictSession` (SYN-P8-005) bypasses `ActiveReads` and `MinRecordingAge` checks — operator-driven eviction is unconditional

**Success Conditions:**
- 10 × 1 MB sessions replayed to one agent configured with `MaxCacheGB = 0.005` (5 MB): after all 10 replays, `RecordingsCacheState.TotalSizeBytes < 5_000_000 * (WatermarkPercent/100)`; `Extracted.Count ≤ KeepLastNSessions`; most-recently accessed session is still in cache; oldest session is not.
- An `ExtractedRecording` with `ActiveReads > 0` is skipped during eviction; the next LRU-eligible entry (with `ActiveReads == 0`) is evicted instead.
- Operator `DELETE /api/sessions/{id}` triggers `EvictSession` which removes the extracted copy regardless of `ActiveReads` or `MinRecordingAgeMinutes`; this is separate from the GC-driven eviction path.
- Canonical `/NAS/Recordings/{sid}/{ln}.zip` is never touched or modified by node-local GC.
- After eviction, `_trash/{ts}-{sid}-{ln}/` exists; after `TrashRetentionHours` elapses, it is swept.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-008: Upload Resume Across Restarts
**Goal:** Ensure upload state survives both agent and master restarts with correct per-chunk granularity. Agent restart during `Preparing`: delete partial temp zip, restart zipping from scratch (zipping is fast — no chunk-level resume for Stage A). Agent restart during `Uploading`: temp zip is intact; agent resumes chunk upload from `NextChunkIndex` persisted in SQLite — do not re-upload already-acknowledged chunks. Master restart: `_staging/` chunks are on NAS and survive; agents reconnect via `Register` (with `ActiveRecordingUploads[]` in `RegisterRequest`), receive replayed `UploadRecording` commands, and resume from their persisted `NextChunkIndex`.

**Design Reference:** phase8_design.md §3.5 (resume semantics: agent restart mid-upload → resume from `NextChunkIndex`; master restart mid-upload → agents pause, reconnect, receive replayed command, resume from `NextChunkIndex`; master restart between last chunk and complete → agent retries complete, master assembles from intact `_staging/`; PUT is idempotent — re-PUT of an already-received chunk just succeeds again); §4.5 (session state after master restart: hydrate from snapshot, reconcile `CompletedNodes` by scanning NAS, replay Executing intents); §6.5 (agent restart behaviour per state: `Preparing` → delete zip + restart; `Uploading` → resume from `NextChunkIndex`; `Complete` / `Failed` → no-op); §10.3 (`RegisterRequest` extension: `ActiveRecordingUploads[] { SessionId, LogicalNodeId, NextChunkIndex, TotalBytesSoFar }`)

**Test Design Reference:** phase8_test_design.md §6.3 (agent restart resume scenarios: mid-upload restart → `NextChunkIndex` preserved → resumes without re-sending confirmed chunks; `Preparing` restart → temp zip deleted → re-created; `Complete` restart → no-op); §6.4 (master restart resume scenarios: mid-upload restart → chunks 0..N in `_staging/` intact → agent resumes from N+1; restart between last chunk and complete → agent retries complete → assembles from intact staging; snapshot+restart with partial session → `CompletedNodes` preserved); §7.3 (master restart mid-upload test code: 70 MB two-chunk upload, kill master after chunk 0 committed, verify agent resumes from chunk 1)

**Deliverables:**
- `StateMachineRunner.RecoverRecordingJobsAsync(ct)` on agent startup: query `RecordingUploadJob` rows; for `Preparing` jobs → delete `TempZipPath` if exists, re-issue `StageZipAsync`; for `Uploading` jobs → hand off directly to Stage B upload loop starting at `NextChunkIndex`; for `Complete`/`Failed` → no action
- `RegisterRequest` extension: add `IReadOnlyList<RecordingProgress> ActiveRecordingUploads` where `RecordingProgress` carries `SessionId`, `LogicalNodeId`, `NextChunkIndex`, `TotalBytesSoFar`; agent populates from `RecordingUploadJob` rows in `Uploading` state at registration time
- Master `RegisterHandler` extension: read `ActiveRecordingUploads` from agent's `RegisterRequest`; cross-check against master's `RecordingUpload` intent state; correct `BytesUploaded` discrepancies; rehydrate `CompletedNodes` by scanning NAS for existing `{ln}.zip` files on startup
- `RecordingUploader.UploadAsync` Stage B is re-entrant from any `NextChunkIndex` value: opens `FileStream` at `offset = NextChunkIndex * chunkSizeBytes` and continues from there; chunk PUT is idempotent (master writes `.tmp`-then-rename — re-PUT of same index overwrites identical content)
- Master snapshot reconciliation on restart: `SessionRepository.ReconcileCompletedNodesFromNasAsync(ct)` — for each session in snapshot, scan `/NAS/Recordings/{sid}/` for `{ln}.zip` files and add to `CompletedNodes`; called during `IHostedService.StartAsync`

**Success Conditions:**
- Agent restart when `NextChunkIndex = 5` of 8-chunk upload: after restart, agent resumes from chunk 5; chunks 0–4 are not re-PUT (verified: master `_staging/{sid}/{ln}/chunks/` shows no updated-timestamp change for files 0–4 after restart).
- Agent restart when `State = Preparing` (temp zip partial): partial zip deleted on restart; new zip created; upload completes successfully.
- Master restart after agent has PUT 5 of 8 chunks: `_staging/{sid}/{ln}/chunks/` still contains files 0–4 after restart; agent reconnects, receives replayed `UploadRecording`; resumes from `NextChunkIndex = 5`; complete succeeds; no duplicate NAS read (NAS read count unchanged).
- `RegisterRequest.ActiveRecordingUploads` populated by agent and logged by master on reconnect; master's `BytesUploaded` value for the intent is updated to match agent's reported `TotalBytesSoFar`.
- `RecordingSession.CompletedNodes` is correctly hydrated from NAS scan after master restart even when snapshot was written before the complete endpoint updated it (i.e. snapshot+crash race).
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-009: Test Framework Phase 8 Additions
**Goal:** Extend the test framework with all Phase 8 infrastructure: `FakeAppHandle` recording driver methods (`DeclareRecordingAsync`, `WaitForUploadCompleteAsync`, `GetUploadProgressAsync`), `TestMasterClient` recording endpoints (declare, finalize, list, get, delete, replay), `RecordingsLayout` NAS and agent path helpers, `RecordingDataGenerator` for deterministic and sparse test bytes, `PreparedSessions.SeedSessionOnNasAsync` for direct NAS seeding, and the diagnostic-bundle `recordings` section (sessions, upload intents with chunk progress, agent extracted-recording cache state).

**Design Reference:** phase8_design.md §5.1 (NAS layout used by path helpers); §6.1 (`RecordingUploadJob` and `ExtractedRecording` SQLite schemas — backing the observability layer); §6.2 (agent local directories: `recordings/`, `staging/uploads/`, `staging/downloads/`)

**Test Design Reference:** phase8_test_design.md §4.1 (`FakeAppHandle` recording driver: `DeclareRecordingAsync`, `WaitForUploadCompleteAsync`, `GetUploadProgressAsync`, `DeclaredFile`, `DeclareRecordingResponse`, `UploadCompletion`, `RecordingUploadProgress` records; driver writes files to disk then calls `POST /api/recordings`; production upload path executes end-to-end); §4.2 (`TestMasterClient` recording endpoints: `DeclareRecordingAsync`, `FinalizeSessionAsync`, `GetSessionsAsync`, `GetSessionAsync`, `DeleteSessionAsync`, `ReplaySessionAsync`; all associated request/response records); §4.3 (`RecordingsLayout` helpers: NAS-side `NasRecordingsRoot`, `NasSessionDir`, `NasSessionMarker`, `NasNodeZip`, `NasStagingChunksDir`, `NasStagingChunkFile`, `NasTrashRoot`; agent-side `AgentRecordingsRoot`, `AgentExtractedRecordingDir`, `AgentUploadStagingZip`); §4.4 (diagnostic-bundle `recordings` section: `sessions[]`, `uploadIntents[]` with `nextChunkIndex`/`totalChunks`/`bytesUploaded`, `agentRecordingCaches[]`); §4.5 (`RecordingDataGenerator.DeterministicBytes`, `ZeroBytes`, `PatternBytes`); §4.6 (failure-capture additions: `master-recordings-staging/`, `master-recordings-nas/`, agent `staging/` and `recordings/` included in artifact copy); §5.1 (size fixtures: `Recording_1MB`, `Recording_70MB`, `Recording_1GB` Heavy); §5.2 (`PreparedSessions.SeedSessionOnNasAsync`, `PreparedSessionNode`, `PreparedSession`)

**Deliverables:**
- `FakeAppHandle.DeclareRecordingAsync(sessionId, files[], ct)`: writes each `DeclaredFile.Content` to `{fakeApp.DataRoot}/{file.RelativePath}`; calls `POST /api/recordings { sessionId, logicalNodeId, files[] }` on master; returns `DeclareRecordingResponse { IntentId, SessionId, LogicalNodeId }`
- `FakeAppHandle.WaitForUploadCompleteAsync(sessionId, timeout, ct)`: polls `TestAgentClient.GetRecordingJobStateAsync(sessionId, logicalNodeId)` until `State == "Complete"` or `"Failed"`; returns `UploadCompletion { State, NasPath, TotalBytes, FailureReason }`
- `FakeAppHandle.GetUploadProgressAsync(ct)`: calls agent test API and returns `IReadOnlyList<RecordingUploadProgress>` from `RecordingUploadJob` rows
- `TestMasterClient` additions: `DeclareRecordingAsync`, `FinalizeSessionAsync(sessionId, request?, force)`, `GetSessionsAsync(statusFilter?, since?, until?)`, `GetSessionAsync(sessionId)`, `DeleteSessionAsync(sessionId)`, `ReplaySessionAsync(request)` — all request/response records per phase8_test_design.md §4.2
- `RecordingsLayout` class wired into `TestFsLayout` as `cluster.Fs.Recordings`; all NAS-side and agent-side path helpers per §4.3
- `/api/test/state/agent` enriched with `recordingJobs[]` (from `RecordingUploadJob` table) and `extractedRecordings[]` (from `ExtractedRecording` table); accessible via `TestAgentClient.GetStateAsync().RecordingsCacheState`
- `TestMasterDiagnosticClient.GetDiagnosticBundleAsync()` returns bundle with `recordings.sessions[]`, `recordings.uploadIntents[]` (per phase8_test_design.md §4.4), `recordings.agentRecordingCaches[]`
- `RecordingDataGenerator.DeterministicBytes(long size, int seed)`, `ZeroBytes(long size)`, `PatternBytes(long size, byte[] pattern)` static helpers
- `PreparedSessions.SeedSessionOnNasAsync(cluster, nodes[], ct)`: writes per-LN zips and `_session.json` directly to `/NAS/Recordings/{newGuid}/`; returns `PreparedSession { SessionId, Status, NodesByLn }`
- Failure-capture hook extended: copy `master-recordings-staging/` (`/NAS/Recordings/_staging/`) and `master-recordings-nas/` (`/NAS/Recordings/{sid}/`) to test artifact output on failure
- `agent.json` template extended with `Recordings:` section per phase8_test_design.md §3.2; cluster config API allows per-test override of `MaxCacheGB`, `WatermarkPercent`, `MinRecordingAgeMinutes`, `TrashRetentionHours`

**Success Conditions:**
- `FakeAppHandle.DeclareRecordingAsync(sid, [new DeclaredFile("x.bin", bytes)])` writes `x.bin` to disk and triggers `POST /api/recordings`; `WaitForUploadCompleteAsync` returns `State = "Complete"` with a non-null `NasPath` after the production upload pipeline completes.
- `RecordingsLayout.NasNodeZip(sid, 42)` returns the correct path; `FsAssertions.FileExists(...)` passes after a completed upload in tests.
- `cluster.Fs.Recordings.NasSessionMarker(sid)` path points to `_session.json`; readable as JSON matching the `_session.json` shape from phase8_design.md §2.2.
- `RecordingDataGenerator.DeterministicBytes(1_000_000, seed: 42)` returns the same bytes across calls; `DeterministicBytes(1_000_000, seed: 42)` differs from `DeterministicBytes(1_000_000, seed: 44)`.
- `PreparedSessions.SeedSessionOnNasAsync` with two nodes produces a valid finalized session folder on NAS with two `.zip` files and `_session.json`; `status: "Complete"` in the JSON.
- Diagnostic bundle `recordings.uploadIntents[]` contains `nextChunkIndex` and `totalChunks` fields for an in-progress upload.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-010: Phase 8 Integration Tests
**Goal:** Implement the complete Phase 8 integration test suite covering all scenario tables from phase8_test_design.md §6–§7: per-LN upload happy path (single LN, multi-file, two chunks, concurrent multi-LN), upload mechanics edge cases (idempotent re-declare, missing source, chunk hash mismatch), resume across agent restart (mid-upload, mid-preparing, post-complete), resume across master restart (mid-upload, between last chunk and complete, snapshot+restart, orphaned staging cleanup), finalize (all-complete, missing-no-force 409, force-partial, `expectedNodes` override), session listing and filtering, replay (single LN byte-equal, multi-LN, idempotent, partial session, intent kind), delete and `EvictSession` broadcast, node-local LRU GC, and diagnostic visibility.

**Design Reference:** phase8_design.md §1.3 (definition of done: 10-node upload, master kill mid-upload resume, agent kill mid-upload resume, finalize 409 / force partial, delete+evict, replay byte-equal, LRU watermark eviction)

**Test Design Reference:** phase8_test_design.md §6.1 (per-LN upload happy path scenarios); §6.2 (upload mechanics: unknown LN, idempotent re-declare, missing file, changed file, chunk hash mismatch, final SHA-256 mismatch); §6.3 (agent restart resume); §6.4 (master restart resume: mid-upload, last-chunk-then-complete, snapshot+restart, orphaned staging); §6.5 (finalize: all-complete, missing-no-force, force-partial, `expectedNodes` override, unknown id, re-finalize); §6.6 (listing and filtering); §6.7 (replay: single LN, multi-LN, idempotent, unknown id, LN not in session, partial session, intent kind); §6.8 (delete and eviction); §6.9 (node-local GC: watermark eviction, ActiveReads protection, MinAge, EvictSession vs GC); §6.10 (diagnostic visibility); §7 (assertion-pattern code: §7.1 full lifecycle, §7.2 finalize-with-missing, §7.3 master-restart resume, §7.4 concurrent multi-LN, §7.5 LRU GC, §7.6 delete+evict broadcast)

**Deliverables:**
- All test methods in `SyncSystem.Tests/Phase8/` with `[Trait("Phase", "8")]` on every `[Fact]` and `[Theory]`
- `Recording_SingleLn_1MB_LifecycleComplete`: `CooperativeSingleLogicalNode`; declare 1 MB; `WaitForUploadCompleteAsync`; assert `NasNodeZip` exists; `RecordingUploadJob.State == "Complete"`; `bytesUploaded == totalBytes`
- `Recording_SingleLn_70MB_TwoChunks`: same topology; 70 MB file; assert `uploadIntents[].totalChunks == 2` in diagnostic bundle
- `Recording_SingleLn_MultipleFiles_ZipContainsAllPaths`: declare `a.bin` (10 KB), `b.bin` (20 KB), `nested/c.bin` (5 KB); extract zip from NAS in-memory; assert all three entries present with correct content
- `Recording_MultiLn_ConcurrentUpload_BothAssembledIndependently` (§7.4): two LNs in parallel; both zips on NAS; extract each and verify distinct content per seed; no cross-contamination
- `Recording_Declare_UnknownLn_Returns400`: `POST /api/recordings` with unregistered LN; assert 400; no session created
- `Recording_Declare_Idempotent_NoNewIntent`: declare same (sid, ln) twice; master creates no second intent
- `Recording_SourceFileMissing_JobFails`: declared file not on agent disk; `RecordingUploadJob.State == "Failed"`; no NAS zip; intent state Failed
- `Recording_AgentRestart_MidUpload_ResumesFromNextChunk` (§6.3): slow chunk writes; kill agent after chunk 0 confirmed; restart; assert `RecordingUploadJob.NextChunkIndex` was preserved; upload completes; no chunk 0 re-PUT
- `Recording_AgentRestart_DuringPreparing_RestartsZip`: kill agent with partial temp zip; restart; partial zip deleted; new zip created; upload completes
- `Recording_MasterRestart_MidUpload_ResumesFromStaging` (§7.3): 70 MB two-chunk upload; kill master after chunk 0 committed; restart; agent resumes from chunk 1; `_staging/` had chunk 0 intact; complete succeeds
- `Recording_MasterRestart_BetweenLastChunkAndComplete`: kill master after final chunk PUT; agent retries complete after master up; all chunks in `_staging/`; assembly succeeds
- `Recording_MasterRestart_SnapshotPreservesCompletedNodes`: two LNs; one Complete, one mid-upload; restart master; `CompletedNodes` preserved; in-flight upload resumes
- `Recording_MasterStartup_CleansOrphanedStaging`: inject pre-snapshot crash leaving orphan `_staging/{sid}/{ln}/` with no intent; restart master; orphan staging deleted
- `Recording_Finalize_AllComplete_WritesSessionJson` (§7.1, §7.2): both LNs complete; finalize returns 200 `Complete`; `_session.json` exists; `status == "Complete"`; `missingNodes: []`
- `Recording_Finalize_MissingLn_Returns409_NoSessionJson` (§7.2): one LN mid-upload; no force; assert 409 with `missingNodes` body; no `_session.json`
- `Recording_Finalize_Force_WritesPartialSessionJson` (§7.2): one LN mid-upload; `?force=true`; assert 200 `Partial`; `_session.json` has `status: "Partial"` and `missingNodes: [44]`
- `Recording_Finalize_ExpectedNodesOverride`: session has LN 42+43 both Complete; finalize with `expectedNodes: [42]`; returns 200 `Complete`; `participatingNodes: [42]`
- `Recording_Finalize_UnknownSession_Returns404`
- `Recording_GetSessions_ReturnsAllStatuses`: create Pending, Complete, and Partial sessions; `GET /api/sessions` returns all three; `?status=complete` returns only Complete
- `Recording_GetSession_Detail_ShowsPerLnIntents`: Complete session; detail has all `UploadIntents` in Complete state with correct `bytesUploaded`
- `Recording_Replay_SingleLn_ContentMatchesByteForByte` (§7.1): seed via `PreparedSessions`; replay; extract path exists; `Assert.Equal(originalContent, File.ReadAllBytes(extractedPath))`
- `Recording_Replay_MultiLn_AllIntentsComplete`: seed two-LN session; replay both; both intents Complete; both extracted directories present
- `Recording_Replay_Idempotent_NoRedownload`: replay then replay again; second replay: `LastAccessedAt` updated; no new chunk reads from master
- `Recording_Replay_IntentKind_IsRecordingDownload`: assert `intent.Kind == "RecordingDownload"` (not `"Deploy"`)
- `Recording_Replay_PartialSession_MissingLnFails`: partial session (LN 42 only); replay `[42, 43]`; LN 42 completes; LN 43 fails (zip not on NAS)
- `Recording_Delete_NasMovedToTrash_EvictBroadcast` (§7.6): seed + replay to both agents; delete; NAS folder in `_trash/`; both agents' `recordings/{sid}/` removed; all ack Complete
- `Recording_Delete_InFlightUpload_Returns409`: attempt delete while LN uploading; 409; session unchanged; upload continues
- `Recording_Delete_AgentWithoutSession_EvictIsNoop`: agents never replayed; delete; `EvictSession` dispatched; agents ack Complete; no error
- `RecordingGC_OverWatermark_EvictsLRU` (§7.5): 10 × 5 MB sessions replayed to agent with `MaxCacheGB=0.005`; `TotalSizeBytes < watermark`; count ≤ `KeepLastNSessions`; newest cached; oldest evicted
- `RecordingGC_ActiveReads_ProtectsEntry`: pin `ActiveReads > 0` on one entry; trigger GC; protected entry present; next LRU evicted
- `RecordingGC_EvictSession_IgnoresActiveReads`: `ActiveReads > 0` on entry; operator delete → `EvictSession`; entry unconditionally removed
- `Recording_DiagnosticBundle_ShowsSessionAndChunkProgress`: during in-flight upload, `GetDiagnosticBundleAsync()`; assert `recordings.sessions[]` has pending session; `recordings.uploadIntents[]` has entry with `nextChunkIndex > 0` and `totalChunks`
- `.github/workflows/phase8-tests.yml`: runs `.\scripts\run-tests.ps1 -Phase 1-8` on `windows-latest`, 30-minute timeout, pre-job stray-process kill, uploads `*.trx` and failure artifacts
- Phase 1–7 regression: `dotnet test --filter Phase=1` through `--filter Phase=7` all exit 0

**Success Conditions:**
- Every scenario row in phase8_test_design.md §6.1–§6.10 has at least one corresponding `[Fact]` or `[Theory]` method.
- `Recording_AgentRestart_MidUpload_ResumesFromNextChunk`: pre-kill `NextChunkIndex >= 1`; post-restart upload completes; master `_staging/{sid}/{ln}/chunks/0` modification time unchanged after restart — confirms chunk 0 was not re-PUT.
- `Recording_MasterRestart_MidUpload_ResumesFromStaging`: after master restart and upload completion, `/NAS/Recordings/{sid}/42.zip` exists; master NAS read count is 0 for the staging chunks (agent PUT to staging, not triggered by a NAS read).
- `RecordingGC_OverWatermark_EvictsLRU`: `agentState.RecordingsCacheState.TotalSizeBytes < 5_000_000 * 0.9`; `Extracted.Count <= KeepLastNSessions`; sessions[^1] (newest) present in cache; sessions[0] (oldest) absent.
- Upload traffic goes node→master directly in all upload tests: no relay data-plane request counters increment during upload (relays serve download direction only).
- `dotnet test --filter Phase=8` selects all Phase 8 tests and zero tests from Phases 1–7.
- Phase 1–7 tests continue to pass (no regression): `dotnet test --filter Phase=1` through `--filter Phase=7` all exit 0.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

### SYN-P8-011: Operator UI Sessions Panel
**Goal:** Extend the master's operator monitoring page (`GET /`) with a Sessions panel showing live session list, per-session status, per-node upload progress, and session finalization and deletion controls.

**Design Reference:** phase8_design.md §9 (operator UI additions: sessions panel layout, per-node upload progress, finalize/delete buttons, implementation step 19 in design sequence), §4.4 (`GET /api/sessions` response shape: `sessions[]` with `sessionId`, `createdAt`, `status`, `nodes[]`), §4.1 (per-node upload status fields: `bytesUploaded`, `totalBytes`, `state`)

**Test Design Reference:** phase8_test_design.md §5.1 (UI polling extensions: `GET /api/sessions` included in operator UI poll cycle; `sessionsPanel` section expected in `GET /`; test verifies session rows are rendered during an active upload)

**Deliverables:**
- `wwwroot/index.html` updated: Sessions panel section added below the fleet table; visible when `sessions.length > 0`.
- `app.js` updated: Sessions panel polls `GET /api/sessions` every 5 s; each session row renders `sessionId`, `createdAt`, status badge (`Uploading` / `Finalized – complete` / `Finalized – partial`), node count `{completeNodes}/{totalNodes}`, per-node progress bar (inline `bytesUploaded / totalBytes` as %).
- Finalize button: issues `POST /api/sessions/{id}/finalize`; on HTTP 409 shows error toast with missing-node list from response body.
- Delete button: shows confirmation prompt; on confirm issues `DELETE /api/sessions/{id}`; removes row from DOM on 204.
- All updates in-place; no page reload required.

**Success Conditions:**
- `GET /` HTML contains a sessions panel element.
- When 3 sessions exist (1 `Uploading`, 1 `Finalized-complete`, 1 `Finalized-partial`), the panel renders 3 rows with correct status badges.
- Per-node progress bars update on each poll to reflect current `bytesUploaded / totalBytes`.
- Clicking Finalize on a session with all nodes complete triggers `POST /api/sessions/{id}/finalize`; status changes to `Finalized – complete` on next poll.
- Clicking Finalize on a session with a pending node shows an error toast listing the missing node IDs.
- Clicking Delete with confirmation triggers `DELETE /api/sessions/{id}` and removes the row.
- All Phase 8 integration tests pass: `dotnet test --filter Phase=8` exits 0 across 10 consecutive runs.

---

## Phase 9: Coordinated Deployment (Two-Phase Commit) and Session-Ready Gating
**Design:** [phase9_design.md](phase9_design.md)
**Test Design:** [phase9_test_design.md](phase9_test_design.md)

---

### SYN-P9-001: DeploymentTransaction Aggregate
**Goal:** Implement the `DeploymentTransaction` aggregate on the master — the entity that groups per-agent intents into a single coordinated unit, tracks per-agent progress through `AgentTxStage`, and manages the overall transaction lifecycle through all states: `Pending`, `Preparing`, `ReadyToCommit`, `Committing`, `Complete`, `PrepareFailed`, `AwaitingOperator`, `CommitFailed`, `RollingBack`, `RolledBack`, `Cancelled`. Persisted in the master snapshot; restoreable after restart. Enforces the one-active-transaction-per-(`bundleId`, `groupId`) invariant.

**Design Reference:** phase9_design.md §3.1 (`DeploymentTransaction` record shape, `TransactionState` and `FailurePolicy` enums, `AgentTxState` and `AgentTxStage` enums); §2.1 (full lifecycle state diagram); §9.1 (one active transaction per bundle/group — 409 on conflict); §9.2 (single-agent transaction membership); §11.2 (snapshot additions — `transactions[]` array, schema version bump to 4)

**Test Design Reference:** phase9_test_design.md §2.1 (Transaction Concept — state diagram, per-agent intent linking); §4.1 (`TransactionSummary`, `TransactionDetail`, `TransactionChildIntent`, `TransactionTraceEntry` DTO records)

**Deliverables:**
- `DeploymentTransaction` sealed record with all fields from phase9_design.md §3.1: `TransactionId`, `BundleId`, `Version`, `Scope`, `FailurePolicy`, `State`, `RequiredAgents` (frozen `IReadOnlySet<string>`), `AgentStates` (`IReadOnlyDictionary<string, AgentTxState>`), `SubIntentIds`, `CommitIntentIds`, `CreatedAt`, `PreparedAt`, `CommittedAt`, `CompletedAt`
- `TransactionState` enum: `Pending`, `Preparing`, `ReadyToCommit`, `Committing`, `Complete`, `PrepareFailed`, `AwaitingOperator`, `CommitFailed`, `RollingBack`, `RolledBack`, `Cancelled`
- `FailurePolicy` enum: `RollbackAll`, `OperatorIntervention`
- `AgentTxState` sealed record: `AgentId`, `Stage`, `PreviousVersion`, `UpdatedAt`, `Error`
- `AgentTxStage` enum: `Pending`, `Preparing`, `Ready`, `Activating`, `Active`, `Failed`, `RolledBack`
- `IDeploymentTransactionService` interface with `CreateAsync`, `ObserveAgentStateAsync`, `GetAsync`, `ListAsync`, `CancelAsync`, `ForceCommitAsync`, `RollbackAsync`
- `DeploymentTransactionService` skeleton (storage, concurrency check): `ConcurrentDictionary<string, DeploymentTransaction>` in-memory store; `IsTerminal(TransactionState)` helper covering `Complete`, `RolledBack`, `Cancelled`
- 409 Conflict response when a second deploy targets the same `(bundleId, groupId)` while any non-terminal transaction exists; body includes existing `transactionId`
- Master snapshot `transactions[]` array serialized and deserialized; schema version bumped to 4; on first load of schema version 3 snapshot, `transactions` hydrated as empty list
- `TransactionSummary`, `TransactionDetail`, `TransactionChildIntent`, `TransactionTraceEntry` API response records matching phase9_test_design.md §4.1

**Success Conditions:**
- `DeploymentTransactionService.CreateAsync` returns a transaction in `Pending`/`Preparing` state with a frozen `RequiredAgents` set that does not change when the group membership changes after creation
- Round-trip snapshot: snapshot written while a transaction is `Committing` loads back with the same `State`, all `AgentStates`, `SubIntentIds`, `CommitIntentIds`, and all timestamp fields intact
- A second `POST /api/deploy` targeting the same bundle on the same group while the first transaction is in `Preparing` returns 409 with the existing `transactionId` in the response body
- A second deploy for a *different* bundle on the same group succeeds (no 409)
- `IsTerminal` returns `true` for `Complete`, `RolledBack`, `Cancelled`; `false` for all other states
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-002: Prepare Phase Dispatch
**Goal:** When a transaction is created, transition it to `Preparing` and dispatch `Stage` sub-intents to all required agents in parallel via `Task.WhenAll`. Track per-agent `BundleState` progress by correlating `ReportStatus` SignalR calls to the transaction. Automatically transition the transaction to `ReadyToCommit` the moment all required agents reach `AgentTxStage.Ready` (`BundleState.ReadyToActivate`). Handle agent failures during prepare by delegating to the configured `FailurePolicy`. Survive master restart during `Preparing`: restore from snapshot and resume when agents reconnect.

**Design Reference:** phase9_design.md §5.1 (state-update loop — correlate agent reports, increment ready count, transition to `ReadyToCommit`); §5.2 (agent failures during prepare — branch on `FailurePolicy`); §3.2 (relationship to intents — one `Stage` sub-intent per required agent); §3.3 (resolution at creation — frozen required-agents set, parallel dispatch); §11.3 (master restart recovery for `Preparing` transactions)

**Test Design Reference:** phase9_test_design.md §2.1 (Transaction Concept — `Preparing → ReadyToCommit` path); §6.1 (Happy-Path Two-Phase Commit — 3-agent and single-agent cases); §6.7 (Master Restart Mid-Transaction — restart during `Preparing`, resume to `Complete`)

**Deliverables:**
- `DeploymentTransactionService.CreateAsync`: after creating sub-intents, dispatches all `Stage` commands via `Task.WhenAll` over per-agent `_dispatcher.DispatchAsync` calls; sets `transaction.State = Preparing`; persists snapshot
- `DeploymentTransactionService.ObserveAgentStateAsync`: called by the master's `ReportStatus` handler; maps `BundleState` → `AgentTxStage` via `MapBundleStateToTxStage`; updates `AgentStates[agentId].Stage`; calls `EvaluateTransitionAsync`
- `EvaluateTransitionAsync` in `Preparing`: if all `AgentStates.Values` have `Stage == Ready` → set `State = ReadyToCommit`, set `PreparedAt`, auto-commit (call `BeginCommitAsync` immediately unless `commitDelay > 0`)
- `MapBundleStateToTxStage` mapping table per phase9_design.md §10.3: `Queued/Transferring/Transferred/Verifying/Staged → Preparing`; `ReadyToActivate → Ready`; `Activating/AwaitingSafeWindow → Activating`; `Active (target version) → Active`; `TransferFailed/VerificationFailed/ActivationFailed → Failed`
- Agent failure during `Preparing`: call `HandlePrepareFailureAsync` which branches on `FailurePolicy` (delegates to `RollbackAll` or `OperatorIntervention` paths)
- Master restart recovery: on startup, for each transaction in `Preparing`, re-evaluate all `AgentStates` as agents reconnect and send `ReportStatus`; if all now `Ready`, auto-transition to `ReadyToCommit → Committing`
- Operator message emitted when transaction enters `ReadyToCommit`: `"Transaction {txId} ready to commit — all {N} agents at ReadyToActivate"`

**Success Conditions:**
- With 3 agents in a group, all 3 `Stage` sub-intents are dispatched before `CreateAsync` returns; the `SubIntentIds` list has exactly 3 entries
- Transaction state transitions from `Preparing` to `ReadyToCommit` only after the third agent (not the second) reports `ReadyToActivate`; no premature commit
- After master restart mid-`Preparing` with 1 of 3 agents already at `Ready`, the 2 remaining agents continue staging; transaction eventually reaches `ReadyToCommit` → `Committing` → `Complete` without operator intervention
- Single-agent transaction goes through `Preparing → ReadyToCommit → Committing → Complete` using the same code path as a multi-agent transaction
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-003: ReadyToActivate Agent State
**Goal:** Establish `ReadyToActivate` as the explicit holding state in the agent bundle state machine: after staging and verification complete, an agent enters `ReadyToActivate` and **waits for an explicit `Activate` command** dispatched by the master — it does not activate unilaterally. The agent reports this state to the master via `ReportStatus`. In a cancelled or rolled-back transaction, an agent at `ReadyToActivate` stays there (staged version on disk) and never self-activates. The `active/{bundleId}` junction is only repointed when an `Activate` (or `Rollback`) command is received.

**Design Reference:** phase9_design.md §10.1 (agent state vocabulary — `ReadyToActivate` sits between `Staged` and `Activating`; agent does not know about transactions); §10.3 (master-side `AgentTxStage.Ready` maps to agent's `BundleState.ReadyToActivate`); §5.1 (master correlates `ReadyToActivate` report to increment ready count); §5.3 (cancellation during prepare — agents at `ReadyToActivate` keep staged version on disk; no self-activation)

**Test Design Reference:** phase9_test_design.md §2.1 (Transaction Concept — prepare phase brings agents to `ReadyToActivate` before master dispatches `Activate`); §6.1 (Happy-Path — all agents reach `ReadyToActivate` before any `Activate` is dispatched); §6.2 (RollbackAll on Prepare Failure — successfully-prepared agents remain at `ReadyToActivate` with staged version on disk, never transition to `Activating`)

**Deliverables:**
- Agent `BundleState.ReadyToActivate` state: entered after `Staging` completes (verification passes, `versions/{bundleId}/{v}/extracted/` present on disk)
- Agent `StateMachineRunner`: upon entering `ReadyToActivate`, calls `_hub.ReportStatusAsync(bundleId, BundleState.ReadyToActivate, version)` and then **waits**; no further state progression without an incoming `Activate` or `Rollback` command
- Agent does not set `active/{bundleId}` junction at `ReadyToActivate`; junction is only repointed in `HandleActivateAsync` or `HandleRollbackAsync`
- `ReadyToActivate` state survives agent restart: `BundleState.ReadyToActivate` is persisted in SQLite; on restart, agent re-reports `ReadyToActivate` to master
- Staged version files remain intact in `versions/{bundleId}/{v}/` at `ReadyToActivate` — accessible for future `Activate` or for rollback target lookup
- On transaction cancel (`Cancel` command received while `ReadyToActivate`): agent transitions back to `Staged` (or `None` if no prior version), no junction change; staged files remain in place for GC (Phase 11)
- Master `ObserveAgentStateAsync` correctly maps `ReadyToActivate` report → `AgentTxStage.Ready` and triggers `EvaluateTransitionAsync`

**Success Conditions:**
- After staging completes, `GET /api/test/state/agent` (or equivalent) shows `BundleState == "ReadyToActivate"` for that bundle; state persists for at least 10 seconds without any Activate command being issued
- In a `RollbackAll` cancelled transaction, an agent that reached `ReadyToActivate` **never** transitions to `Activating`; verified by asserting `BundleState != "Active"` and `BundleState != "Activating"` after `RolledBack` is reached
- After agent restart from `ReadyToActivate`, the master receives a `ReportStatus(ReadyToActivate)` and the transaction's `AgentTxStage` for that agent returns to `Ready` without requiring a new `Stage` command
- `versions/{bundleId}/{v}/extracted/` directory exists and is byte-complete on disk when agent is at `ReadyToActivate` (content matches NAS source)
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-004: Simultaneous Activate Dispatch
**Goal:** When a transaction transitions from `ReadyToCommit` to `Committing`, dispatch `Activate` commands to all required agents **simultaneously** using `Task.WhenAll` over per-agent `Clients.Client(connId).SendAsync(...)` calls. Capture each agent's `PreviousVersion` at dispatch time. Track per-agent activation results via `ReportStatus`. Transition to `Complete` when all agents report `Active` for the target version; delegate to failure handling if any agent reports `Failed` during commit.

**Design Reference:** phase9_design.md §6.1 (auto-commit on `ReadyToCommit`; optional `commitDelay`); §6.2 (commit dispatch — `Task.WhenAll`, individual per-agent commands with unique `commandId`, capture `PreviousVersion`); §6.3 (per-agent activation paths: `atomic-directory-swap`, `in-place`, `cooperative-hot-swap → AwaitingSafeWindow`); §6.5 (commit completion — `Complete`, `CompletedAt`, operator message); §11.1 (SignalR dispatch — individual sends, not group broadcast)

**Test Design Reference:** phase9_test_design.md §6.1 (Happy-Path — 3-agent and 20-agent coordinated deploy); §7.1 (assertion-pattern code — `TransactionAssertions.WaitForStateAsync` to `Complete`, verify `ActivatedCount == 3`); §6.7 (Master Restart During Committing — master restarts after dispatch, still reaches `Complete`)

**Deliverables:**
- `BeginCommitAsync`: for each agent in `RequiredAgents` with `AgentTxStage.Ready`, reads current active version → sets `AgentStates[agentId].PreviousVersion`; creates one `CommitIntent` (`Activate` kind) per agent via `_intents.CreateAsync`; dispatches `ReceiveCommand(Activate, bundleId, version)` via `Task.WhenAll`; sets `transaction.State = Committing`; sets `transaction.CommittedAt`; persists snapshot
- All `Activate` `SendAsync` calls are initiated before any acknowledgment is awaited — entire dispatch in a single `await Task.WhenAll(...)` call
- Master does **not** use SignalR group broadcast for Activate dispatch; each command has a unique `commandId` linked to the per-agent `CommitIntent`
- `EvaluateTransitionAsync` in `Committing`: if all `AgentStates.Values.Stage == Active` → `State = Complete`, `CompletedAt = now`, persist snapshot, emit operator message `"Transaction {txId} committed successfully on {N} agents"`
- `EvaluateTransitionAsync` in `Committing`: if any `AgentStates.Values.Stage == Failed` → call `HandleCommitFailureAsync` (delegates to `RollbackAll` or `OperatorIntervention` per §6.4)
- Master restart recovery for `Committing`: on restart, re-evaluate `AgentStates` as agents reconnect; if all `Active` → `Complete`; if any `Failed` → apply `FailurePolicy`
- Trace entry written for `ReadyToCommit` → `Committing` transition with `CommittedAt` timestamp

**Success Conditions:**
- On a 20-agent group, the timestamps of the first and last `Activate` `SendAsync` calls (logged at Debug level) are within 1 second of each other; verified in test logs or via `TransactionDetail.Trace`
- `PreviousVersion` for each agent in `AgentStates` is non-null and matches the version that was `Active` for that bundle on that agent immediately before dispatch (null if the agent had no prior active version)
- `Transaction.State == Complete` only after all `RequiredAgents` have `AgentTxStage.Active`; not triggered prematurely by a subset
- After master restart mid-`Committing` (all `Activate` dispatched, none yet `Active`), master rebuilds state from agent reports and reaches `Complete` without re-dispatching `Activate` to agents that already received it
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-005: RollbackAll Failure Policy
**Goal:** Implement the `RollbackAll` failure policy path on the master for both prepare-phase and commit-phase failures. On prepare failure: transition `Preparing → PrepareFailed → RollingBack` (cancel remaining sub-intents, no staged versions need revert since nothing committed) → `RolledBack`. On commit failure: for each agent that activated, dispatch `Rollback` commands with the captured `PreviousVersion`; for agents mid-`Activating`, send best-effort `Cancel`; transition to `RollingBack` → `RolledBack`. Validate and reject `cooperative-hot-swap` bundles combined with `RollbackAll` at `POST /api/deploy` time.

**Design Reference:** phase9_design.md §5.2 (prepare-phase failure with `RollbackAll`: `PrepareFailed → RollingBack → RolledBack`, cancel remaining sub-intents); §6.4 (commit-phase failure with `RollbackAll`: dispatch `Rollback` to `Active` agents, `Cancel` to `Activating` agents, `RollingBack → RolledBack`); §8.1–§8.2 (Rollback command payload and agent handler); §2.3 (`RollbackAll` incompatible with `cooperative-hot-swap` — validation at creation)

**Test Design Reference:** phase9_test_design.md §6.2 (RollbackAll on Prepare Failure — scenarios and assertions); §6.4 (Cooperative+RollbackAll Rejection — 400, no intent/transaction created); §7.2 (assertion-pattern code — `WaitForStateAsync("RolledBack")`, verify no agent Active for rolled-back bundle)

**Deliverables:**
- `HandlePrepareFailureAsync` for `RollbackAll`: `State = PrepareFailed` → iterate non-terminal sub-intents, send `Cancel` commands → `State = RollingBack` → once all cancelled/acked → `State = RolledBack`; prepare-phase `RollingBack` does **not** require dispatching `Rollback` commands (no agent committed yet)
- `HandleCommitFailureAsync` for `RollbackAll` (per phase9_design.md §6.4 code): for each `AgentTxStage.Active` agent → create `Rollback` sub-intent with `PreviousVersion`, dispatch `ReceiveCommand(Rollback, bundleId, PreviousVersion)`; for each `Activating` agent → send best-effort `Cancel`; `State = RollingBack`; on all rollback agents `ack Complete` → `State = RolledBack`
- `EvaluateTransitionAsync` in `RollingBack`: when all agents have `Stage` in `{RolledBack, Failed}` → `State = RolledBack`, `CompletedAt = now`, emit operator warning
- `POST /api/deploy` validation: if `requireCoordination == true && failurePolicy == "RollbackAll"` and `bundle.ActivationMode == cooperative-hot-swap` → return 400 with body `"Cooperative-hot-swap activation is incompatible with RollbackAll: once the safe-window signal has fired, the activation cannot be atomically rolled back."`; no intent or transaction created

**Success Conditions:**
- On a 3-agent group with one agent failing during prepare (`TransferFailed`), transaction reaches `RolledBack`; none of the 3 agents have the new version as their current `Active` version; the two prepared-but-not-activated agents have the staged bundle on disk in `versions/{bundleId}/{v}/` but `active/{bundleId}` junction was never set to the new version
- On commit-phase failure (one agent `ActivationFailed` after two activated), the two activated agents receive `Rollback` commands and return to `PreviousVersion`; after `RolledBack`, `BundleState.CurrentVersion` for those two agents equals the captured `PreviousVersion`
- `POST /api/deploy` with a `cooperative-hot-swap` bundle and `failurePolicy: "RollbackAll"` returns 400; `GET /api/transactions` returns empty list; `GET /api/intents` returns no intents for that bundle — no partial state created
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-006: OperatorIntervention Failure Policy
**Goal:** Implement the `OperatorIntervention` failure policy path: on prepare-phase failure, transition to `AwaitingOperator` and halt; on commit-phase failure, transition to `CommitFailed` and halt. Master takes no further automatic action in either halted state. Expose the three distinct operator-resolution endpoints that allow the operator to force-commit (proceed with prepared agents), cancel (transition to `Cancelled`), or rollback post-`Complete`. Enforce correct 4xx responses for invalid transitions.

**Design Reference:** phase9_design.md §5.2 (prepare failure with `OperatorIntervention`: `AwaitingOperator`; operator options: retry sub-intent, cancel, force-commit); §6.4 OperatorIntervention handling (`CommitFailed`, operator-message escalation, no auto-action); §12.1 (endpoints: `DELETE`, `POST .../commit?force=true`, `POST .../rollback`); §9.1 (409 semantics)

**Test Design Reference:** phase9_test_design.md §6.3 (OperatorIntervention — proceed with partial, cancel); §6.8 (Operator Resolution Endpoints — all edge cases: cancel during Preparing, cancel during AwaitingOperator, force-commit, rollback after Complete, 404, 409 terminal, 409 force-commit from wrong state); §7.3 (assertion-pattern code)

**Deliverables:**
- `HandlePrepareFailureAsync` for `OperatorIntervention`: `State = AwaitingOperator`; emit operator error message `"Transaction {txId} halted; operator action required"`; no further automatic state change
- `HandleCommitFailureAsync` for `OperatorIntervention`: `State = CommitFailed`; emit operator error escalation; already-committed agents stay at new version; already-failed agents stay at their failed state
- `ForceCommitAsync`: valid only from `AwaitingOperator`; dispatches `Activate` to all agents with `AgentTxStage.Ready`; transitions to `Committing`; agents in `Failed` remain failed and contribute to `failedCount`; returns 409 if called from any state other than `AwaitingOperator`
- `CancelAsync` (`DELETE`): valid from `Pending`, `Preparing`, `ReadyToCommit`, `AwaitingOperator`; cancels all active sub-intents (sends `Cancel` to agents); transitions to `Cancelled`; returns 409 with `terminalState` field if called on `Complete`, `RolledBack`, `Cancelled`; returns 404 for unknown `transactionId`
- `RollbackAsync` (`POST .../rollback`): valid from any state including `Complete`; creates `Rollback` intents for each agent currently at the new version (`AgentTxStage.Active`); transitions to `RollingBack` → `RolledBack`; returns 404 for unknown `transactionId`
- `staleAfter` elapsed in `AwaitingOperator`: operator warning message emitted; transaction remains in `AwaitingOperator` (no auto-cancel)
- `DELETE .../transactions/{id}?rollback=true`: combined cancel + revert; cancels prepare-phase agents and issues `Rollback` to any already-committed agents

**Success Conditions:**
- With `OperatorIntervention` + one failing agent, transaction enters `AwaitingOperator` and remains there for at least 30 seconds without any state change; confirmed by polling `GET /api/transactions/{id}` every 2 seconds
- After `ForceCommitAsync` from `AwaitingOperator` (2 of 3 agents prepared), transaction reaches `Complete` with `activatedCount == 2` and `failedCount == 1`; the failed agent's bundle state is unchanged from its failure state
- After `CancelAsync` from `AwaitingOperator`, transaction state becomes `Cancelled`; no agents activate; staged files remain on disk (GC'd by Phase 11)
- `ForceCommitAsync` called when transaction is in `Preparing` (not `AwaitingOperator`) returns 409
- `CancelAsync` called on a `Complete` transaction returns 409 with `terminalState: "Complete"` in body
- `RollbackAsync` on `POST /api/transactions/{id}/rollback` after `Complete` creates `Rollback` intents; agents revert to `PreviousVersion`
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-007: Rollback Mechanism on Agent
**Goal:** Implement the `Rollback` command action on the agent. Upon receiving `ReceiveCommand(Rollback, bundleId, targetVersion)`, the agent: verifies the target version exists in the `InstalledVersion` table **and** on disk (dependency on Phase 4 §6.1 retention rule keeping the immediately previous version); repoints `active/{bundleId}` junction from the current version to `versions/{bundleId}/{targetVersion}/extracted`; marks the current version as `RolledBack` in `InstalledVersion`; updates `BundleState.CurrentVersion` to `targetVersion`; reports `Active` for `targetVersion`; acknowledges `Complete`. For cooperative-hot-swap bundles, rollback waits for a `SignalSafeWindow` before repointing, mirroring cooperative activation semantics.

**Design Reference:** phase9_design.md §8.1 (`CommandAction.Rollback` added to enum; command payload shape); §8.2 (agent rollback handler — verify on disk, repoint junction, mark `RolledBack`, report `Active`, ack `Complete`; missing-version failure path); §8.3 (cooperative rollback restricted — `AwaitingSafeWindow` gate, same semantics as cooperative activation); §10.2 (agent bundle state transition added: `Active(v43) → Activating → Active(v17, rolled back)`)

**Test Design Reference:** phase9_test_design.md §6.2 (RollbackAll on Prepare Failure — assertion that successfully-prepared agents revert to prior `Active` version after rollback; verified by `BundleState.CurrentVersion == PreviousVersion`); §6.3 (OperatorIntervention — `POST /api/transactions/{id}/rollback` after `Complete` reverts all Active agents); §5.3 (Phase 4 `NetworkFailureRule` pattern — dependency on prior-version on disk)

**Deliverables:**
- `CommandAction.Rollback` added to the `CommandAction` enum (alongside `Stage`, `Activate`, `Cancel`, `Verify`, `CacheWarm`, `UploadRecording`, `DownloadRecording`, `EvictSession`)
- `StateMachineRunner.HandleRollbackAsync(Command cmd, CancellationToken ct)`: reads `targetVersion` from `cmd.Version`; queries `InstalledVersion` table for `(bundleId, targetVersion)` — if missing or not on disk, `AckAsync(cmd.CommandId, AckResult.Failed, $"Rollback target {targetVersion} not on disk")`; for `atomic-directory-swap`/`in-place`: repoints `active/{bundleId}` junction to `versions/{bundleId}/{targetVersion}/extracted`; marks prior `Active` version's `InstalledVersion` row as `RolledBack`; sets `BundleState.CurrentVersion = targetVersion`; calls `ReportStatusAsync(bundleId, BundleState.Active, targetVersion)`; calls `AckAsync(cmd.CommandId, AckResult.Complete)`
- For cooperative-hot-swap bundles: transition to `BundleState.AwaitingSafeWindow` for `targetVersion`, persist `PendingRollback` record in SQLite, wait for `SignalSafeWindow(true)` before repointing (mirrors Phase 6 cooperative activation semantics)
- `ActivationHistory` entry written with `Result: RolledBack`, `Version: targetVersion`, `Timestamp: now`
- **Prerequisite dependency**: Phase 4 §6.1 retention rule ("Active version + immediately previous version kept on disk") must be in place; rollback test setup verifies `versions/{bundleId}/{previousVersion}/` exists before issuing rollback command

**Success Conditions:**
- After a successful rollback, `active/{bundleId}` junction resolves to `versions/{bundleId}/{targetVersion}/extracted`; `File.ReadAllText(Path.Combine(activeJunction, "manifest.json"))` contains `targetVersion`
- `BundleState.CurrentVersion == targetVersion` after rollback; the new (rolled-back-from) version's row in `InstalledVersion` has `Status == RolledBack`
- `ActivationHistory` has an entry with `Result: RolledBack` for the agent/bundle pair
- Rollback to a version not on disk returns `AckResult.Failed` with message containing `"not on disk"`; `active/{bundleId}` junction is unchanged
- Cooperative rollback: agent enters `AwaitingSafeWindow` immediately upon receiving `Rollback`; repoint only occurs after `SignalSafeWindow(true)`
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-008: Session-Ready Gating
**Goal:** Implement `GET /api/groups/{groupId}/readiness` which computes and returns whether all agents in the group have the latest published version of every `requiredForSession` bundle currently `Active`. The endpoint always returns 200 (it is a query, not an action) with `readyToStart: bool` and a detailed per-agent breakdown of what is missing. Activates the `requiredForSession` flag (first defined in Phase 3) for real use. Empty groups return `readyToStart: true` vacuously. Non-`requiredForSession` bundles are ignored.

**Design Reference:** phase9_design.md §7.1 (concept and response shape with `perAgent[]` breakdown); §7.2 (readiness computation — members, required bundles, latest published version, per-agent missing list); §7.3 (vacuous group — empty → `readyToStart: true`); §7.4 (polling pattern — no SignalR push, endpoint is idempotent query); §13.2 (`SessionReadinessService` code sketch)

**Test Design Reference:** phase9_test_design.md §2.5 (Group-Readiness Gate — response shape, polling pattern, polling helper); §4.2 (`TestMasterClient.GetGroupReadinessAsync`, `WaitForGroupReadyAsync`); §4.5 (`PreparedBundles.RequiredForSessionAsync`); §6.6 (Group-Readiness Gate — all scenarios: ready, not-ready mid-transfer, TransferFailed, no required bundles, empty group); §7.5 and §7.6 (assertion-pattern code)

**Deliverables:**
- `ISessionReadinessService` and `SessionReadinessService` per phase9_design.md §13.2; injected into DI
- `GET /api/groups/{groupId}/readiness` controller action → 200 always; response body: `groupId`, `readyToStart`, `asOf` (UTC timestamp), `memberAgents[]`, `perAgent[{ agentId, ready, missing[{ bundleId, expectedVersion, currentVersion, status, transactionId }] }]`
- Readiness computation: members = agents with `currentGroupId == groupId`; required bundles = bundles where `defaultScope.groupId == groupId AND defaultScope.requiredForSession == true`; for each agent/bundle pair, compare `agent.GetActiveVersion(bundleId)` to `bundle.latestPublishedVersion`; non-matching → missing entry with current `BundleState` and `transactionId` (if any active transaction covers this bundle/agent)
- Vacuous group (no members): `readyToStart: true`, `memberAgents: []`, `perAgent: []`
- Bundles with `requiredForSession == false` never appear in `missing[]` regardless of `Active` state
- Structured log: Debug on every call; Info when `readyToStart` changes (ready↔not-ready transition) with `MissingCount`, `Missing[]`
- `TestMasterClient.GetGroupReadinessAsync(groupId)` → `GET /api/groups/{groupId}/readiness`; returns `GroupReadiness { GroupId, ReadyToStart, MemberCount, ReadyCount, MissingBundles }` (test-side record per phase9_test_design.md §4.2)
- `TestMasterClient.WaitForGroupReadyAsync(groupId, timeout)` → polls until `readyToStart: true` or timeout; throws with last readiness detail on timeout
- `PreparedBundles.RequiredForSessionAsync(cluster, bundleId, version, groupId, files?)` → publishes Group-scoped bundle with `requiredForSession: true`

**Success Conditions:**
- After all group members activate the required bundle, `GetGroupReadinessAsync` returns `ReadyToStart == true` and `MissingBundles.Count == 0`
- While a transaction is in flight (bundle `Transferring`), `GetGroupReadinessAsync` returns `ReadyToStart == false`; `MissingBundles` contains an entry with `BundleId == bundle.BundleId` and `CurrentState == "Transferring"`
- For a group with zero members, response is `ReadyToStart == true`, `MemberCount == 0`
- A bundle with `requiredForSession == false` that is not `Active` does **not** appear in `MissingBundles`
- `WaitForGroupReadyAsync` resolves successfully (within the 60-second timeout) after all agents complete activation; failure-path timeout includes the last `GroupReadiness` detail in the exception message
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-009: Transaction REST API
**Goal:** Implement the full transaction operator surface on the master: extend `POST /api/deploy` response to include `transactionId`; add `GET /api/transactions` (list, filterable), `GET /api/transactions/{id}` (full detail with child intents and trace), `DELETE /api/transactions/{id}` (cancel; `?rollback=true` also reverts committed agents), `POST /api/transactions/{id}/commit?force=true` (force-commit from `AwaitingOperator`), `POST /api/transactions/{id}/rollback` (operator-initiated rollback, works even from `Complete`). Enforce correct status codes: 200, 202, 404, 409.

**Design Reference:** phase9_design.md §12.1 (new endpoints table); §12.2 (`POST /api/deploy` extended response — `transactionId` null when non-coordinated, `state`, `resolvedAgents`, `createdAt`); §12.3 (`GET /api/transactions/{id}` detail shape — `agentStates[]`, `subIntents[]`, `trace[]`); §9.1 (409 for overlapping active transaction); §11.2 (snapshot schema version 4)

**Test Design Reference:** phase9_test_design.md §4.1 (DTO records: `TransactionSummary`, `TransactionDetail`, `TransactionChildIntent`, `TransactionTraceEntry`); §4.2 (`TestMasterClient` extensions — typed methods for all new endpoints); §6.8 (Operator Resolution Endpoints — all edge cases)

**Deliverables:**
- `POST /api/deploy` response (`DeployResponse`) extended with `TransactionId` (null when `requireCoordination` resolved to `false`), `State`, `ResolvedAgents`, `CreatedAt`
- `GET /api/transactions`: returns `IReadOnlyList<TransactionSummary>`; supports query parameters `?state=`, `?bundleId=`, `?groupId=` for filtering; unfiltered returns all non-GC'd transactions
- `GET /api/transactions/{transactionId}`: returns `TransactionDetail` with `Summary`, `Children` (per-child `IntentId`, `AgentId`, `State`, `CreatedAt`, `LastError`), `Trace` (per-entry `At`, `Kind`, `AgentId?`, `Detail?`); 404 for unknown id
- `DELETE /api/transactions/{id}`: calls `CancelAsync(transactionId, rollback: false)`; 200 on success; 409 with `{ "terminalState": "..." }` if already terminal; 404 if unknown
- `DELETE /api/transactions/{id}?rollback=true`: calls `CancelAsync(transactionId, rollback: true)`; also reverts any committed agents via `Rollback` intents
- `POST /api/transactions/{id}/commit?force=true`: calls `ForceCommitAsync(transactionId)`; 200 from `AwaitingOperator`; 409 from any other state; 404 if unknown
- `POST /api/transactions/{id}/rollback`: calls `RollbackAsync(transactionId)`; 200 always (queues rollback); 404 if unknown; 409 if already rolling back or rolled back
- `IntentSummary` (returned by `GET /api/intents`) gains `transactionId` field (null when intent not part of a transaction) per phase9_test_design.md §2.2
- All `TestMasterClient` typed methods compile against the DTO records defined in SYN-P9-010

**Success Conditions:**
- `POST /api/deploy` with `RequireCoordination: true` returns a response where `TransactionId` is non-null and matches the transaction returned by `GET /api/transactions/{id}`
- `GET /api/transactions?state=Preparing` returns only transactions currently in `Preparing`; `GET /api/transactions?bundleId=X` returns only transactions for bundle `X`
- `GET /api/transactions/{id}` shows child intents with `transactionId` field equal to the transaction's `TransactionId`
- `DELETE` on a `Complete` transaction returns 409 with body containing `"terminalState"` key
- `POST .../commit?force=true` from `Preparing` (not `AwaitingOperator`) returns 409
- Non-coordinated deploy (`RequireCoordination: false`) returns `TransactionId: null` and does not create a transaction entry
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-010: Test Framework Phase 9 Additions
**Goal:** Implement all test framework additions required by Phase 9: typed DTO records, `TestMasterClient` extensions for transaction and readiness endpoints, `TransactionAssertions` helper, `PreparedBundles.RequiredForSessionAsync`, `DeployRequest`/`DeployResponse` extensions, per-test failure-capture of transaction detail JSON, and diagnostic-bundle `transactions[]` section. No new topology processes — Phase 9 reuses existing topologies with `WithInitialGroupMembership`.

**Design Reference:** phase9_design.md §1.3 (Definition of Done — test scenarios that must be expressible); §11.3 (restart recovery — test must be able to trigger master restart and observe recovery); §11.2 (snapshot schema version 4 — test cluster must accept version 4 snapshots)

**Test Design Reference:** phase9_test_design.md §4.1 (`TransactionSummary`, `TransactionDetail`, `TransactionChildIntent`, `TransactionTraceEntry` records); §4.2 (`TestMasterClient` extensions — all typed methods, `GroupReadiness`, `MissingBundle` records); §4.3 (diagnostic-bundle `transactions[]` section shape); §4.4 (failure-capture: `transactions/{transactionId}-detail.json`); §4.5 (`PreparedBundles.RequiredForSessionAsync`); §4.6 (`TransactionAssertions.WaitForStateAsync`, `AssertReachedAsync`); §3.2 (`WithInitialGroupMembership` in topology builder)

**Deliverables:**
- `TransactionSummary`, `TransactionDetail`, `TransactionChildIntent`, `TransactionTraceEntry` sealed records matching phase9_test_design.md §4.1 field-for-field
- `GroupReadiness` and `MissingBundle` sealed records matching phase9_test_design.md §4.2
- `TestMasterClient` additions: `GetTransactionsAsync()`, `GetTransactionAsync(transactionId)`, `CancelTransactionAsync(transactionId)`, `ForceCommitTransactionAsync(transactionId)`, `RollbackTransactionAsync(transactionId)`, `GetGroupReadinessAsync(groupId)`, `WaitForGroupReadyAsync(groupId, timeout)`
- `DeployRequest` extended with nullable `RequireCoordination: bool?` and `FailurePolicy: string?`; existing tests compile because both fields are optional (default null)
- `DeployResponse` extended with `TransactionId: string?`, `State: string`, `ResolvedAgents: IReadOnlyList<string>`, `CreatedAt: DateTimeOffset`; existing tests compile (new fields ignored if not referenced)
- `TransactionAssertions.WaitForStateAsync(cluster, transactionId, expectedState, timeout?)`: polls `GetTransactionAsync` until state matches or timeout; on timeout throws with message including `transactionId`, current state, and full `Trace[]` array (self-diagnosing)
- `TransactionAssertions.AssertReachedAsync(cluster, transactionId, finalState)`: calls `WaitForStateAsync` then returns the `TransactionDetail`
- `PreparedBundles.RequiredForSessionAsync(cluster, bundleId, version, groupId, files?)`: publishes bundle with `defaultScope.type == "Group"`, `defaultScope.groupId == groupId`, `defaultScope.requiredForSession == true`
- `TestClusterTopologyBuilder.WithInitialGroupMembership(agentId, groupId)`: pre-populates group membership in the test cluster's initial fleet state (already used in Phase 3; validated to work correctly with Phase 9 deploy targeting)
- Failure-capture hook: on test failure, for each active or recently-completed transaction, write `{TestRoot}/_artifacts/{testName}-{ts}/transactions/{transactionId}-detail.json` containing the full `TransactionDetail` JSON
- Diagnostic bundle (from `TestMasterDiagnosticClient.GetDiagnosticBundleAsync()`) includes `transactions[]` array per phase9_test_design.md §4.3 shape: `transactionId`, `bundleId`, `version`, `failurePolicy`, `state`, `targetCount`, `preparedCount`, `activatedCount`, `failedCount`, `children[]`, `trace[]`

**Success Conditions:**
- `TransactionAssertions.WaitForStateAsync` timeout message includes the transaction's current `State` and the full `Trace` array — a failing test is diagnosable from the assertion output alone without attaching a debugger
- `DeployRequest` with all four optional fields (`Deadline`, `RequireCoordination`, `FailurePolicy`, and prior `Priority`) compiles; existing Phase 1–8 tests that construct `DeployRequest` with positional args or named params continue to compile without modification
- On a test failure while a transaction is in `Preparing`, the `_artifacts` directory contains `{transactionId}-detail.json` with at least `state: "Preparing"` and the child-intent breakdown
- `WaitForGroupReadyAsync` with a 60-second timeout resolves successfully in `GroupReadiness_PolledUntilReady_EventuallyReachesReady` test
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-011: Phase 9 Integration Tests
**Goal:** Implement the complete Phase 9 integration test suite covering all scenario tables from phase9_test_design.md §6–§7: happy-path two-phase commit (3-agent, single-agent, two consecutive), RollbackAll on prepare failure, RollbackAll on commit failure, OperatorIntervention (proceed with partial, cancel), cooperative+RollbackAll rejection, cooperative+OperatorIntervention accepted, group-readiness gate (ready, polling, missing detail, empty group, non-required bundle ignored), master restart mid-transaction (Preparing, Committing, AwaitingOperator), and all operator-resolution endpoint edge cases.

**Design Reference:** phase9_design.md §1.3 (Definition of Done — all six observable operator scenarios must be exercisable from tests)

**Test Design Reference:** phase9_test_design.md §6.1 (Happy-Path Two-Phase Commit); §6.2 (RollbackAll on Prepare Failure); §6.3 (OperatorIntervention on Prepare Failure); §6.4 (Cooperative+RollbackAll Rejection); §6.5 (Cooperative+OperatorIntervention Transaction); §6.6 (Group-Readiness Gate); §6.7 (Master Restart Mid-Transaction); §6.8 (Operator Resolution Endpoints); §7.1–§7.7 (assertion-pattern code samples); §9.1 (CI/CD workflow `.github/workflows/phase9-tests.yml`)

**Deliverables:**
All test methods in `SyncSystem.Tests/Phase9/` with `[Trait("Phase", "9")]` on every `[Fact]` and `[Theory]`:

- `Transaction_RollbackAllPolicy_AllAgentsReachActive` (§7.1): 3-agent group; `RollbackAll`; `WaitForStateAsync("Complete")`; assert `ActivatedCount == 3`, `FailedCount == 0`; all 3 agents `BundleState == "Active"`
- `Transaction_SingleAgent_FullStateMachineCompletes`: 1-agent group; full `Pending → Preparing → ReadyToCommit → Committing → Complete` traversal; transaction `ActivatedCount == 1`
- `Transaction_TwoConsecutive_BothComplete_NoInterference`: deploy two different bundles back-to-back; both transactions reach `Complete`; no 409; no cross-contamination of agent states
- `Transaction_OneAgentFails_RollbackAllPreventsActivation` (§7.2): 3 agents; inject persistent network failure; `WaitForStateAsync("RolledBack")`; assert no agent has new version `Active`; `ActivatedCount == 0`
- `Transaction_CommitFailure_RollbackAll_RevertsActivatedAgents`: inject activation failure on one agent during commit; 2 activated agents receive `Rollback`; all 3 revert to `PreviousVersion`; `State == "RolledBack"`
- `Transaction_OperatorIntervention_ProceedWithPartial` (§7.3): inject prepare failure; `WaitForStateAsync("AwaitingOperator")`; `ForceCommitTransactionAsync`; `WaitForStateAsync("Complete")`; `ActivatedCount >= 2`, `FailedCount >= 1`
- `Transaction_OperatorIntervention_Cancel_TransitionsToRolledBack`: inject prepare failure; `AwaitingOperator`; `CancelTransactionAsync`; `WaitForStateAsync("Cancelled")`; no agents activate
- `Deploy_CooperativeBundleWithRollbackAll_RejectedAtCreate` (§7.4): cooperative bundle; `RollbackAll`; assert 400 response body contains `"cooperative-hot-swap"` and `"RollbackAll"`; `GetTransactionsAsync()` empty; `GetIntentsAsync()` no entry for that bundle
- `Deploy_CooperativeBundleWithOperatorIntervention_Accepted`: cooperative bundle; `OperatorIntervention`; assert 202; transaction created; no 400
- `Deploy_CooperativeBundle_RequireCoordinationFalse_Accepted`: cooperative bundle; `RequireCoordination: false`; assert 202; no transaction; per-agent intents created directly
- `Transaction_Cooperative_AllSafeWindowsFire_Complete` (§6.5): 3-agent cooperative topology; `OperatorIntervention`; commit dispatched; all agents enter `AwaitingSafeWindow`; all fake apps post safe-window flags; all agents activate; `WaitForStateAsync("Complete")`
- `GroupReadiness_AllRequiredBundlesActive_ReadyToStartTrue` (§7.5): deploy `requiredForSession` bundle; `WaitForStateAsync("Complete")`; `GetGroupReadinessAsync` → `ReadyToStart == true`, `MissingBundles` empty
- `GroupReadiness_PolledUntilReady_EventuallyReachesReady` (§7.6): deploy without awaiting; initial readiness `false`; `WaitForGroupReadyAsync(60s)` resolves; final readiness `true`
- `GroupReadiness_MissingRequiredBundle_ReportsCurrentState` (§7.6b): inject persistent transfer failure; `GetGroupReadinessAsync` → `ReadyToStart == false`; `MissingBundles` contains entry with `BundleId` matching and `CurrentState` in `{"Transferring", "TransferFailed"}`
- `GroupReadiness_EmptyGroup_ReadyToStartTrue`: group with no members; `GetGroupReadinessAsync` → `ReadyToStart == true`, `MemberCount == 0`
- `GroupReadiness_NonRequiredBundle_DoesNotBlockReadiness`: deploy non-`requiredForSession` bundle; leave it inactive; `GetGroupReadinessAsync` → `ReadyToStart == true` (bundle not in `MissingBundles`)
- `Transaction_MasterRestartDuringPreparing_ResumesToComplete` (§7.7): medium bundle; 3 agents; wait until `PreparedCount >= 1`; `ForceSnapshotAsync`; `Master.RestartAsync`; `WaitForStateAsync("Complete", 120s)`; all 3 agents `Active`
- `Transaction_MasterRestartDuringCommitting_ResumesToComplete`: wait until `Committing`; restart master; `WaitForStateAsync("Complete", 120s)`; no duplicate Activate dispatches
- `Transaction_MasterRestartAtAwaitingOperator_StaysAwaitingOperator`: inject failure; `AwaitingOperator`; restart master; after restart still `AwaitingOperator`; `ForceCommitTransactionAsync` succeeds; `Complete`
- `Cancel_DuringPreparing_TransitionsToRolledBack` (§6.8): mid-prepare; `CancelTransactionAsync`; `WaitForStateAsync("Cancelled")`; no agents activate
- `Cancel_DuringAwaitingOperator_TransitionsToRolledBack`: `AwaitingOperator`; `CancelTransactionAsync`; `Cancelled`; staged-but-not-activated work cancelled
- `ForceCommit_DuringAwaitingOperator_CommitsPartially`: `AwaitingOperator` (2 ready, 1 failed); `ForceCommitTransactionAsync`; `Complete`; 2 agents `Active`; 1 agent unchanged
- `Cancel_UnknownTransactionId_Returns404`: `CancelTransactionAsync("txn-does-not-exist")` → `HttpRequestException` with 404 status
- `Cancel_AlreadyResolved_Returns409WithTerminalState`: `Complete` transaction; `CancelTransactionAsync` → 409; response body contains `"terminalState"`
- `ForceCommit_DuringPreparing_Returns409`: transaction in `Preparing`; `ForceCommitTransactionAsync` → 409
- `Rollback_AfterComplete_RevertsAllAgents`: `Complete` transaction; `RollbackTransactionAsync`; all agents revert to `PreviousVersion`; `active/{bundleId}` junction points to prior version
- `.github/workflows/phase9-tests.yml`: runs `.\scripts\run-tests.ps1 -Phase 1-9` on `windows-latest`, 35-minute timeout, pre-job stray-process kill for `dotnet`/`syncpub`/`SyncMaster`/`SyncAgent`/`FakeApp`, uploads `*.trx` and failure artifacts per phase9_test_design.md §9.1
- Phase 1–8 regression: `dotnet test --filter Phase=1` through `--filter Phase=8` all exit 0

**Success Conditions:**
- Every scenario row in phase9_test_design.md §6.1–§6.8 has at least one corresponding `[Fact]` or `[Theory]` method in `SyncSystem.Tests/Phase9/`
- `Transaction_OneAgentFails_RollbackAllPreventsActivation`: after `RolledBack`, none of the 3 agents show new version as `Active`; all `active/{bundleId}` junctions either absent or pointing to a prior version
- `Transaction_OperatorIntervention_ProceedWithPartial`: `txn.Summary.ActivatedCount >= 2`, `txn.Summary.FailedCount >= 1`, `txn.Summary.State == "Complete"`
- `Transaction_MasterRestartDuringPreparing_ResumesToComplete`: transaction reaches `Complete` within 120 seconds after restart; the already-ready agent does not re-execute staging (its `NextChunkIndex` or transfer counters are unchanged after restart)
- `GroupReadiness_PolledUntilReady_EventuallyReachesReady`: `WaitForGroupReadyAsync` returns `ReadyToStart == true` within 60 seconds
- `Deploy_CooperativeBundleWithRollbackAll_RejectedAtCreate`: response status 400; `GetTransactionsAsync()` returns empty list; `GetIntentsAsync()` returns no intent for that bundle/version
- `dotnet test --filter Phase=9` selects all Phase 9 tests and zero tests from Phases 1–8
- Phase 1–8 tests continue to pass: `dotnet test --filter Phase=1` through `--filter Phase=8` all exit 0
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs

---

### SYN-P9-012: Operator UI Transactions Panel
**Goal:** Extend the master's operator monitoring page with a Transactions panel showing active and recently-completed `DeploymentTransaction` records, per-agent stage progress, sub-intent links, and action buttons for force-commit and cancel/rollback.

**Design Reference:** phase9_design.md §12 (operator UI: transactions panel layout, per-agent stage display, action buttons, implementation step 20 in design sequence), §12.1 (`GET /api/transactions` response shape: `transactions[]` with `transactionId`, `bundleId`, `version`, `state`, `failurePolicy`, `agentStages[]`), §12.3 (force-commit endpoint `POST /api/transactions/{id}/force-commit`; cancel endpoint `DELETE /api/transactions/{id}?rollback=true`)

**Test Design Reference:** phase9_test_design.md §5.1 (UI polling extension: `transactionsPanel` section expected in `GET /`; test verifies transaction rows rendered during `Preparing` phase)

**Deliverables:**
- `wwwroot/index.html` updated: Transactions panel added; visible when at least one transaction is active or completed within the past 5 minutes.
- `app.js` updated: Transactions panel polls `GET /api/transactions?active=true&recentMinutes=5` every 5 s.
- Each transaction row renders: `transactionId` (truncated), `bundleId`, `version`, `state` badge (color-coded: Preparing=yellow, ReadyToCommit/Committing=blue, Complete=green, RolledBack=orange, AwaitingOperator=red), `failurePolicy`, per-agent summary (`{prepared}/{total} prepared, {activated}/{total} committed`).
- Expandable per-agent section: each agent row shows `stage` and a link to its sub-intent.
- Force-Commit button: visible in `AwaitingOperator` state only; issues `POST /api/transactions/{id}/force-commit`.
- Cancel button: visible in `Preparing` and `AwaitingOperator` states; shows confirmation; issues `DELETE /api/transactions/{id}?rollback=true`.

**Success Conditions:**
- `GET /` HTML contains a transactions panel element.
- A transaction in `Preparing` state renders with a yellow badge and `0/{total} committed`.
- A transaction in `AwaitingOperator` state renders with a red badge and a Force-Commit button that issues the correct API call on click.
- After a transaction reaches `Complete`, it remains visible for 5 minutes then disappears from the panel.
- Per-agent expandable section renders correct `stage` and sub-intent link.
- All Phase 9 integration tests pass: `dotnet test --filter Phase=9` exits 0 across 10 consecutive runs.

---

## Phase 10: Fleet Sync Window Scheduler
**Design:** [phase10_design.md](phase10_design.md)
**Test Design:** [phase10_test_design.md](phase10_test_design.md)

---

### SYN-P10-001: FleetSyncMode Gate State
**Goal:** Implement the `FleetSyncModeState` record on the master, thread-safe `IFleetSyncModeService` with lock-guarded enable/disable, persistence in the master snapshot (schema version bump from 4 to 5 with migration), and `GET /api/fleet-sync-mode` endpoint returning the current state and intent counts.

**Design Reference:** phase10_design.md §2 (The FleetSyncMode Gate), §2.1 (`FleetSyncModeState` record and `FleetSyncEnableSource` enum), §2.2 (effects of `Enabled == true`), §2.3 (effects of `Enabled == false`), §2.4 (why gate survives restart), §2.5 (persistent state — schema version 5 JSON layout), §11.2 (`GET /api/fleet-sync-mode`)

**Test Design Reference:** phase10_test_design.md §2.5 (scheduler state visibility — `GET /api/test/state/fleet-sync` endpoint and full response shape), §4.3 (`TestMasterClient.GetFleetSyncStateAsync`, `FleetSyncState` record fields — `Mode`, `Source`, `CurrentWindow`, `ConfiguredWindow`, `AgentsWithGroup`, `IntentCounts`, `InFlightBySegment`, `LastTickAt`)

**Deliverables:**
- `FleetSyncModeState` sealed record with `Enabled`, `EnabledAt`, `ScheduledOffAt`, `Source` (`FleetSyncEnableSource` enum: `None`, `Scheduled`, `Operator`)
- `IFleetSyncModeService` interface with `Current` property, `TryEnableAsync(DateTimeOffset? scheduledOffAt, FleetSyncEnableSource source, CancellationToken)`, `DisableAsync(CancellationToken)`, and `Changed` event
- `FleetSyncModeService` implementation: lock-guarded state, `TryEnableAsync` checks blocking groups via `IFleetState.GetAgentsWithGroup()`, broadcasts `SetFleetSyncMode` SignalR event, marks snapshot dirty
- Master snapshot schema version bumped from 4 to 5; migration: absent `fleetSyncMode` field defaults to `{ enabled: false, source: None }`
- `GET /api/fleet-sync-mode` endpoint returning `enabled`, `enabledAt`, `scheduledOffAt`, `source`, `configuredWindow`, `agentsWithGroup`, `pendingFleetIntents`, `executingFleetIntents`, `completedFleetIntents`
- `GET /api/fleet-sync-mode/preview` dry-run endpoint per phase10_design.md §11.3 returning `wouldEnable`, `blockingGroups`, `wouldDispatchIntents`, `perSegment[]` — read-only, no state mutation
- `AgentSlice` updated to carry `FleetSyncMode: bool` and `FleetSyncOffAt: DateTimeOffset?`; agents cache at connect time per phase10_design.md §10.2
- `SetFleetSyncMode` SignalR message handler registered on agent (informational log per phase10_design.md §10.1)
- `GET /api/test/state/fleet-sync` diagnostic endpoint (compile-gated `Testing.Enabled`) returning full `FleetSyncState` JSON per phase10_test_design.md §2.5

**Success Conditions:**
- Master snapshot with schema version 4 (no `fleetSyncMode` field) loads successfully and defaults to `Enabled = false, Source = None`
- Master snapshot with `fleetSyncMode.enabled = true` survives a master restart with `Enabled` still `true` on reload
- `GET /api/fleet-sync-mode` returns 200 with `enabled: false` immediately after fresh service start
- `GET /api/fleet-sync-mode/preview` returns `wouldEnable: true` when no agents have group memberships; returns `wouldEnable: false` with non-empty `blockingGroups` when agents have memberships; calling it 3 times in succession returns identical bodies and creates zero intents
- `AgentSlice.FleetSyncMode` is `false` on fresh agent connection; after gate enable a newly-connecting agent's `RegisterResponse` carries `FleetSyncMode: true`
- Thread-safety: 10 concurrent calls to `TryEnableAsync` while no groups are active results in exactly one `Enabled` state transition; the rest return `AlreadyEnabled`
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-002: POST /api/fleet-sync-mode Toggle Endpoint
**Goal:** Wire the `POST /api/fleet-sync-mode` endpoint to `IFleetSyncModeService`. When `enabled: true`, check for active group memberships and return 409 with the blocking group/agent list if any are found; otherwise enable and broadcast `FleetSyncModeChanged`. When `enabled: false`, always succeed. Setting to the current value is a no-op (idempotent, returns 200).

**Design Reference:** phase10_design.md §4 (Operator-Triggered Toggle — request/response shapes), §4.1 (interaction between operator and scheduler — operator source sticky), §7.1 (enable refused when groups active), §7.3 (disable always succeeds), §11.1 (`POST /api/fleet-sync-mode`)

**Test Design Reference:** phase10_test_design.md §2.3 (mutual exclusion — strict gate, both 409 directions), §4.3 (`SetFleetSyncModeAsync` returning `SetFleetSyncModeResult` with `StatusCode`, `ErrorCode`, `ActiveGroups`, `Agents`), §6.5 (mutual exclusion test scenario table), §7.4 (assertion pattern — `FleetSync_EnableRefused_WhenAgentsHaveGroupMembership`)

**Deliverables:**
- `POST /api/fleet-sync-mode` endpoint calling `IFleetSyncModeService.TryEnableAsync` or `DisableAsync` depending on `enabled` field
- On `enabled: true` with blocking agents: 409 with JSON body containing `activeGroups` (group ID strings) and `agents` (agent ID strings) plus an implementation-specific error field; mode stays `Disabled`
- On `enabled: true` with no blocking agents: 200 with full response body including `enabled: true`, `source: "Operator"`, `scheduledOffAt: null`
- On `enabled: false`: always 200; in-flight fleet-sync intents are not cancelled
- Idempotent: `POST { enabled: true }` when already enabled returns 200 without re-firing dispatcher; `POST { enabled: false }` when already disabled returns 200
- `FleetSyncModeChanged` SignalR event pushed to all connected agents on actual state change only (not on no-op idempotent calls)

**Success Conditions:**
- `POST /api/fleet-sync-mode { enabled: true }` with SIM-01 in group `"session-A"` returns 409; response body `activeGroups` contains `"session-A"` and `agents` contains `"SIM-01"`; `GET /api/fleet-sync-mode` confirms `enabled: false`
- After clearing all group memberships the same `POST` returns 200; `GET /api/fleet-sync-mode` confirms `enabled: true`, `source: "Operator"`, `scheduledOffAt: null`
- `POST /api/fleet-sync-mode { enabled: false }` returns 200 regardless of in-flight fleet-sync intent count; those intents continue to completion
- 5 consecutive `POST { enabled: true }` calls after the first succeeds all return 200; `FleetSyncModeChanged` SignalR event fires exactly once
- Operator-enabled source (`Source = Operator`) is not overwritten by a subsequent scheduler tick that finds the window already active per phase10_design.md §4.1
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-003: Scheduled Window Trigger
**Goal:** Implement `FleetSyncScheduler` as a `BackgroundService` that reads `operational.fleetSyncWindow` from site config, uses injected `TimeProvider` for all current-time queries, and polls every 60 seconds (1 second in tests) to automatically enable/disable `FleetSyncMode` at window boundaries. Handles cross-midnight windows. Reconciles on startup. Only auto-disables if scheduler was the enabling source.

**Design Reference:** phase10_design.md §3.1 (window format — `"HH:MM-HH:MM"`, cross-midnight), §3.2 (the scheduler — polling algorithm, source-ownership rule), §3.3 (when enable fails due to active groups — operator warning, no retry within tick), §3.4 (cross-midnight `IsWithinWindow` implementation), §3.5 (DST and clock changes), §12.1 (scheduler code sketch — `FleetSyncScheduler : BackgroundService`)

**Test Design Reference:** phase10_test_design.md §2.1 (fleet sync window configuration in site config), §3.1 (topology builder extensions — `WithFleetSyncWindow`, `WithMaxConcurrentPerSegment`, `WithWarmRelaysBeforeDispatch`, `WithStopAtWindowEnd`), §3.3 (test-friendly window configuration — `WithStandardTestWindow`, `WithOperatorOnlyFleetSync`), §6.1 (time control smoke tests), §6.2 (window entry auto-deploy), §6.7 (edge cases — no window, cross-midnight, startup-with-past-window, site-config reload mid-window)

**Deliverables:**
- `FleetSyncScheduler : BackgroundService` with `ReconcileOnceAsync` called at startup (catch-up) then on every `PeriodicTimer` tick
- `IsWithinWindow(DateTimeOffset now, TimeOnly start, TimeOnly end)` per phase10_design.md §3.4 — handles `start <= end` (same-day) and `start > end` (cross-midnight)
- `ComputeNextEndInstant(DateTimeOffset now, TimeOnly end)` for populating `ScheduledOffAt`
- Scheduler auto-disables only when `state.Source == FleetSyncEnableSource.Scheduled`; operator-enabled mode persists until the operator disables
- On `TryEnable` failure (groups active): logs `OperatorMessage.Warning`; waits for next poll; no retry within same tick
- Hot-reload: after `POST /api/config/reload`, new `fleetSyncWindow` value honoured on next poll
- Poll interval injectable via `IOptions<FleetSyncOptions>`: 60 s production default; set to 1 s in test topology via `WithFleetSyncWindow` builder
- `WithFleetSyncWindow(string)`, `WithMaxConcurrentPerSegment(int)`, `WithWarmRelaysBeforeDispatch(bool)`, `WithStopAtWindowEnd(bool)` builder methods on `TopologyBuilder`
- `FleetSyncConfigurations.WithStandardTestWindow()` sets `"02:00-06:00"` / `maxConcurrentPerSegment: 2`; `WithOperatorOnlyFleetSync()` sets `fleetSyncWindow: ""`

**Success Conditions:**
- Cluster configured with `"02:00-06:00"`; time set to `02:00:30`: within 2 scheduler ticks `GET /api/fleet-sync-mode` returns `enabled: true, source: "Scheduled"`
- Cluster configured with `"02:00-06:00"`; time set to `06:00:30`: `FleetSyncMode` stays `Disabled`
- Cross-midnight window `"22:00-04:00"`: advancing time `23:00 → 03:00 → 04:30` keeps mode `Enabled` from 23:00 through 04:00, then `Disabled` by 04:30
- Startup catch-up: master with persisted `Enabled = true, Source = Scheduled` that restarts when current time is outside the window — scheduler disables on first `ReconcileOnceAsync`
- Startup catch-up: master restarts when current time is inside the window and `Enabled = false` — scheduler enables within the first tick
- Operator enables at 22:00 (`Source = Operator`); scheduled window ends at 05:00; scheduler does **not** disable (source is `Operator`)
- `fleetSyncWindow: ""`: scheduler ticks but never enables; operator `POST { enabled: true }` still works
- After `POST /api/config/reload` with updated window string, the new window is honoured on the next scheduler tick
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-004: TimeProvider Injection for Time-Controllable Tests
**Goal:** Introduce `TimeProvider` injection into the scheduler, membership service, session-timeout service, recording auto-finalize, and all other time-sensitive master components. Implement `TestTimeProvider` (test-only subclass) with `Frozen`/`Advancing` drift modes. Add compile-gated `POST /api/test/time/set` and `GET /api/test/time` endpoints. Implement `TestCluster.SetTimeAsync`, `GetTimeAsync`, and `AdvanceTimeAsync` that propagate test time to all cluster processes. Master `RestartAsync` hook re-applies the last-set time after restart.

**Design Reference:** phase10_design.md §12.1 (scheduler injects `TimeProvider _time`; `_time.GetLocalNow()` usage); architecture doc §7 (TimeProvider injection required since Phase 2 — no direct `DateTimeOffset.UtcNow` in production scheduler/membership paths)

**Test Design Reference:** phase10_test_design.md §2.4 (time-control API — `POST /api/test/time/set`, `GET /api/test/time`, `TimeDriftMode` enum), §4.1 (`TestTimeProvider` implementation — `Frozen` and `Advancing` modes, `Set(DateTimeOffset, TimeDriftMode)`), §4.2 (`TestCluster` time-control methods — `SetTimeAsync`, `GetTimeAsync`, `AdvanceTimeAsync`; restart hook per §7.5 description), §6.1 (time control smoke tests — all four scenarios), §7.1 (assertion pattern — `TimeControl_SetAdvancing_AllProcessesAgree`)

**Deliverables:**
- `TimeProvider` registered in DI at startup only: `TimeProvider.System` in production; `TestTimeProvider` when `Testing.Enabled` is true (compile-gate at registration; no `#if` in production code paths)
- `TestTimeProvider : TimeProvider` implementing `GetUtcNow()` as `_baseTime` (Frozen) or `_baseTime + (DateTimeOffset.UtcNow - _baseSetAt)` (Advancing); `Set(DateTimeOffset time, TimeDriftMode drift)` for mutation
- `POST /api/test/time/set` (compile-gated): body `{ time, drift }`; calls `TestTimeProvider.Set`; returns `{ appliedAt, drift }` — 200 OK
- `GET /api/test/time` (compile-gated): returns `{ currentTime, drift, setAt, realElapsedSinceSet }` — 200 OK
- `TestCluster.SetTimeAsync(DateTimeOffset, TimeDriftMode)`: calls `POST /api/test/time/set` on master first, then agents and fake-apps; total propagation ≤ ~10 ms across loopback
- `TestCluster.GetTimeAsync()`: queries master `GET /api/test/time` and returns `currentTime`
- `TestCluster.AdvanceTimeAsync(TimeSpan delta)`: calls `GetTimeAsync()` then `SetTimeAsync(current + delta, Advancing)`
- `TimeDriftMode` enum: `Frozen`, `Advancing`
- Master `RestartAsync` hook: after process restart, automatically re-applies the most-recently-set test time (Advancing, accounting for real elapsed during restart) — tests need not call `SetTimeAsync` after restarts
- All time-sensitive master components (`FleetSyncScheduler`, `MembershipService` session-timeout paths, recording auto-finalize) inject `TimeProvider`; zero direct `DateTimeOffset.UtcNow` calls remain in these paths
- `POST /api/test/time/set` returns 404 in production builds where `Testing.Enabled = false`

**Success Conditions:**
- `cluster.SetTimeAsync(target, Frozen)`: all processes report a time within ±100 ms of `target`; after 3 real seconds all processes still report within ±200 ms of `target`
- `cluster.SetTimeAsync(target, Advancing)`: after 2 real seconds all processes report a time in `[target + 1.9 s, target + 4.0 s]`
- Calling `POST /api/test/time/set` on the master alone does not update agents — cluster-wide propagation by `TestCluster.SetTimeAsync` is distinguishable from single-process calls
- Master restarts while time is set to Advancing: `GetTimeAsync()` after restart returns a time that has advanced monotonically (no regression to real system UTC)
- `POST /api/test/time/set` returns 404 on a production binary (`Testing.Enabled = false`)
- Scheduler poll interval is 1 second in test topology (set via `WithFleetSyncWindow` builder) and 60 seconds in the default production configuration
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-005: Auto-Deploy on Gate Enable
**Goal:** Implement `FleetSyncDispatcher` that runs once each time `FleetSyncMode` flips to `true`. Scans all fleet-scoped and capability-scoped bundles, resolves target agents, compares active versions to latest published, and creates `Deploy` intents (priority `Background`) for agents missing the latest version. Idempotent: skips agents already at latest, skips tuples with existing Pending or Executing intent. Does not auto-retry Failed intents.

**Design Reference:** phase10_design.md §5.1 (dispatcher algorithm — scan loop pseudocode), §5.2 (scope resolution via Phase 3 `IdentityResolver` — Fleet excludes master/relay, Capability matches `capabilities[]`), §5.3 (Background priority, no deadline, informational only), §5.4 (idempotency on re-enable — duplicate-check logic), §12.3 (dispatcher code sketch — `FleetSyncDispatcher`, `DispatchAsync`, `GetSummary`)

**Test Design Reference:** phase10_test_design.md §2.2 (auto-deploy inside a window — scan algorithm, per-agent intent creation), §6.2 (window entry auto-deploy scenarios — single bundle, multiple bundles, already-active, newer version v2), §6.8 (fleet sync preview dry-run — preview uses same scan path read-only), §7.2 (assertion pattern — `FleetSync_WindowEntry_AutoDeploysFleetBundles`)

**Deliverables:**
- `IFleetSyncDispatcher` interface: `Task DispatchAsync(CancellationToken)`, `FleetSyncSummary GetSummary()`
- `FleetSyncDispatcher` iterates `IBundleRegistry.ListAsync`, filters `DefaultScope.Type in (Fleet, Capability)`, calls `IBundleRegistry.GetLatestVersionAsync`, resolves agents via `IIdentityResolver`, checks `IFleetState.GetActiveVersion`, calls `IIntentRepository.HasPendingOrExecutingAsync`, creates `IntentRequest.Deploy` with `IntentPriority.Background`
- `IFleetSyncModeService.TryEnableAsync` fires `_ = Task.Run(() => _dispatcher.DispatchAsync(ct))` after successful state flip per phase10_design.md §12.2
- Fleet scope: all agents where `isMaster == false` and `isRelay == false`
- Capability scope: agents whose `capabilities[]` contains the scope's filter string
- `Failed` intents are not auto-retried; operator must call `POST /api/intents/{id}/retry`
- Dispatcher logs count of planned and created intents at `Information` level on completion
- `GET /api/fleet-sync-mode/preview` reuses the scan logic in read-only mode (no `CreateAsync` calls)

**Success Conditions:**
- Window enters with 1 Fleet-scope bundle `v1`, 2 agents, neither has it active: within 2 dispatcher ticks 2 Deploy intents exist; both agents eventually reach `Active` for `v1`
- Same topology but both agents already have `v1` active before window opens: dispatcher creates zero new intents
- Agents active on `v1`; `v2` published before window opens: dispatcher creates intents targeting `v2`; agents reach `Active` for `v2`
- Re-enable after a window that left 5 Pending intents: no duplicate intents created for the same (agent, bundle, version) tuples
- Capability-scoped bundle with filter `"sim"`: only agents with `"sim"` in `capabilities[]` receive an intent
- Failed intent for (SIM-01, bundle-A, v1): re-enable creates no new intent for that tuple
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-006: Throttled Cross-Segment Dispatch
**Goal:** Implement `SegmentDispatchQueue` with per-segment `SemaphoreSlim` concurrency limits enforcing `maxConcurrentPerSegment`. Each segment's queue operates independently — segments dispatch in parallel up to their own limit. Pre-warm relay caches for non-master segments via `CacheWarm` intents (when `warmRelaysBeforeDispatch: true`) before per-agent `Stage` commands. Semaphore slot released only on intent terminal state.

**Design Reference:** phase10_design.md §6.1 (dispatch queue — `SegmentDispatchQueue` code sketch with `Dictionary<string, SemaphoreSlim>` and `Channel<Intent>`), §6.2 (relay pre-warming — group by `(bundleId, version, segmentId)`, dispatch `CacheWarm` for non-master online relays), §6.3 (cross-segment parallelism — 10 segments × 5 concurrent), §6.4 (intent completion reporting — poll/subscribe `IIntentRepository` events), §9.1 (configuration table — `maxConcurrentPerSegment` default 5, `warmRelaysBeforeDispatch` default `true`)

**Test Design Reference:** phase10_test_design.md §2.2 (auto-deploy — `maxConcurrentPerSegment` semaphore), §6.3 (per-segment concurrency throttling scenarios — full scenario table), §7.3 (assertion pattern — `FleetSync_MaxConcurrentPerSegment_LimitsParallelDispatch`)

**Deliverables:**
- `SegmentDispatchQueue` with `Dictionary<string, SemaphoreSlim>` per segment, `Channel<Intent>` unbounded write, `RunAsync` consumer loop
- Consumer: acquires semaphore for the intent's segment; calls `_dispatcher.DispatchAsync(intent, ct)`; awaits `WaitForIntentCompletionAsync`; releases semaphore in `finally`
- `WaitForIntentCompletionAsync` subscribes to `IIntentRepository` events or polls until `Complete`, `Failed`, or `Cancelled`; no busy-loop
- Relay pre-warming phase (before `RunAsync`): groups work by `(bundleId, version, segmentId)`; for each unique non-master segment where relay is online and not already cached, creates and dispatches `CacheWarm` intent
- `warmRelaysBeforeDispatch: false` skips pre-warming entirely
- Offline relay: segment falls back to direct master pull (existing Phase 5 cascade behaviour)
- `maxConcurrentPerSegment` default 5; `WithMaxConcurrentPerSegment(int)` builder sets it in test topologies

**Success Conditions:**
- `FullCascade(3, 4)`, `maxConcurrentPerSegment = 2`, 6 Fleet-scope bundles, `Cache.NasReadDelayMs = 500`: over 10 samples no segment exceeds 2 concurrent in-flight intents; all bundles eventually reach `Active`
- Serial dispatch (`maxConcurrentPerSegment = 1`): within a segment, no two intents ever in-flight simultaneously
- Per-segment independence: in a 2-segment topology with limit 2, segment A backpressure does not delay segment B from filling its 2 concurrent slots
- `warmRelaysBeforeDispatch: true` with non-master segment: `CacheWarm` intent appears for the segment relay before per-agent intents for that segment are issued
- `warmRelaysBeforeDispatch: false`: zero `CacheWarm` intents created; per-agent intents issued directly
- Master restart while queue is active: dispatch resumes from existing Pending intents; concurrency limits re-enforced from fresh semaphore state
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-007: Mutual Exclusion With Sessions
**Goal:** Enforce bidirectional mutual exclusion between `FleetSyncMode` and group membership. Direction 1 (gate → session): `POST /api/fleet-sync-mode { enabled: true }` returns 409 with blocking group/agent list when any agent has a non-null `currentGroupId`. Direction 2 (session → gate): `POST /api/membership` with non-null `groupId` returns 409 while gate is on. Clear-membership (`groupId: null`) is always permitted in both directions.

**Design Reference:** phase10_design.md §7.1 (enable refused when groups active — 409 body shape), §7.2 (membership refused when mode active — 409 body with `scheduledOffAt`), §7.3 (no conflict during disable), §12.4 (membership guard code snippet — guard placed at top of `MembershipService.SetMembershipAsync`)

**Test Design Reference:** phase10_test_design.md §2.3 (mutual exclusion — both 409 directions, clear-membership always allowed, disable always succeeds; note on `error` field not being contract-locked), §6.5 (mutual exclusion test scenario table — full 6 rows), §7.4 (assertion patterns for both directions — `FleetSync_EnableRefused_WhenAgentsHaveGroupMembership` and `FleetSync_MembershipRefused_WhileModeActive`)

**Deliverables:**
- `MembershipService.SetMembershipAsync` guard: `if (req.GroupId is not null && _fleetSyncMode.Current.Enabled)` throw `ConflictException` with message `"FleetSyncMode is active; group memberships disabled"` and detail `{ scheduledOffAt }` per phase10_design.md §12.4
- `POST /api/membership` returns 409 with body including `scheduledOffAt` (and an implementation-specific error field) when guard fires
- `POST /api/membership { groupId: null }` bypasses the guard unconditionally
- `POST /api/fleet-sync-mode { enabled: true }` calls `IFleetSyncModeService.TryEnableAsync`; on `TryEnableResult.Blocked` returns 409 with `activeGroups` and `agents` arrays
- `POST /api/fleet-sync-mode { enabled: false }` always returns 200; does not cancel in-flight intents
- Scheduler's `ReconcileOnceAsync` calls `TryEnableAsync` and on `Blocked` logs `OperatorMessage.Warning` with agent count

**Success Conditions:**
- Direction 1: `POST { enabled: true }` with SIM-01 in group `"session-A"` → 409; `activeGroups` contains `"session-A"`; `agents` contains `"SIM-01"`; `GET /api/fleet-sync-mode` shows `enabled: false`, `agentsWithGroup: 1`
- Direction 2: fleet sync enabled; `POST /api/membership { groupId: "session-A" }` → 409; response body includes `scheduledOffAt`; agent's `currentGroupId` remains null
- Clear-membership allowed: fleet sync enabled; `POST /api/membership { groupId: null }` → 200
- Clearing all memberships then retrying enable → 200; mode `Enabled`
- Disable always succeeds: `POST { enabled: false }` with 100 in-flight fleet-sync intents → 200; those intents continue
- Scheduler blocked by active groups: scheduler log contains `OperatorMessage.Warning` entry with blocking agent count; mode stays `Disabled` until next poll after groups cleared
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-008: Window-End Behaviour
**Goal:** Implement window-close sequence: gate flips off (`Enabled = false, Source = None`), `SetFleetSyncMode(false)` SignalR push broadcast to all agents, operator summary message logged, `SegmentDispatchQueue` stops accepting new intents. In-flight transfers complete naturally. Pending intents stay Pending (eligible for next window). If `stopAtWindowEnd: true` in site config, un-dispatched Pending fleet-sync intents are cancelled at close.

**Design Reference:** phase10_design.md §7.4 (in-flight intents across window boundary — scenario walkthrough), §7.5 (no hard cancel of Pending at window end — rationale and `stopAtWindowEnd` config flag), §8 (window closure — full 6-step sequence)

**Test Design Reference:** phase10_test_design.md §6.4 (window expiry scenarios — full scenario table: time past end, in-flight continue, Pending remain, `stopAtWindowEnd: true`, bundle published during/after window), §7.6 (assertion patterns — `FleetSync_WindowExpires_PendingIntentsRemain_NoNewDispatches` and `FleetSync_StopAtWindowEnd_CancelsPendingAtClose`)

**Deliverables:**
- `FleetSyncModeService.DisableAsync`: sets `Enabled = false, Source = None`; marks snapshot dirty; broadcasts `SetFleetSyncMode(false)` SignalR; fires `Changed` event; enqueues `OperatorMessage.Info` with counts of completed/in-flight/Pending intents
- `SegmentDispatchQueue.RunAsync` consumer: checks `IFleetSyncModeService.Current.Enabled` before acquiring each semaphore slot; when false, stops dequeuing new items (in-flight slots held until completion)
- `stopAtWindowEnd: true` path in `DisableAsync`: queries `IIntentRepository` for Pending fleet-sync intents from the current window (priority `Background`, state `Pending`, created after `EnabledAt`); calls `CancelAsync` on each; logs count cancelled
- `stopAtWindowEnd: false` (default): Pending intents remain untouched at gate close
- `WithStopAtWindowEnd(bool)` topology builder method (already declared in SYN-P10-003 deliverables; implemented here in the actual service path)
- Re-enable on next window: `FleetSyncDispatcher.DispatchAsync` detects existing Pending intents for the same (agent, bundle, version) tuples via `HasPendingOrExecutingAsync` and does not duplicate them

**Success Conditions:**
- `stopAtWindowEnd: false`: after advancing time past window end and mode becoming `Disabled`, `GET /api/intents` still shows Pending fleet-sync intents; no new fleet-sync intents appear in the 5 seconds following `Disabled` confirmation
- `stopAtWindowEnd: true`: after gate close, all un-dispatched Pending fleet-sync intents transition to `Cancelled` within one scheduler tick; `GET /api/intents` shows `Cancelled` but zero `Pending` for those intents
- In-flight at gate close: intents with `Transferring` or `Staged` state at the moment gate closes continue to `Complete`; `SetFleetSyncMode(false)` SignalR push does not interrupt active transfers
- `OperatorMessage.Info` is logged with text that includes counts of completed, in-flight, and Pending intents at gate close
- Next window opening: existing Pending intents from the previous window are dispatched by the new `DispatchAsync` run (not duplicated); they reach `Active` during the new window
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-009: Operator UI Fleet Sync Panel
**Goal:** Extend the operator UI with a "Fleet Sync Active" banner (visible only when `FleetSyncMode.Enabled == true`), a per-segment fleet sync progress pane, and a window schedule display. Polled at the same 5-second interval as the rest of the fleet UI. All existing operator UI functionality from Phases 5–9 continues working without regression.

**Design Reference:** phase10_design.md §15 (operator UI — banner layout `"⚙ FLEET SYNC ACTIVE — until HH:MM:MM (Source)"`, per-segment progress table columns, 5-second polling)

**Test Design Reference:** phase10_test_design.md §1.2 (fleet sync UI workflow explicitly deferred from Phase 10 integration test scope — no automated integration test scenarios for the UI); UI correctness validated by manual smoke test

**Deliverables:**
- "Fleet Sync Active" banner rendered at the top of the fleet page when `GET /api/fleet-sync-mode` returns `enabled: true`; displays source (`Scheduled` or `Operator`), `scheduledOffAt` time if non-null, and aggregate intent counts (`Pending`, `Executing`, `Complete`, `Failed`)
- Banner absent from the DOM when `enabled: false`
- "Fleet Sync Progress" pane: per-segment rows with `Segment`, `Pending`, `Executing`, `Complete`, `Failed` columns; data sourced from `GET /api/fleet-sync-mode` response fields or a dedicated per-segment breakdown; updated every 5 seconds
- Window schedule display: when `configuredWindow` is non-null, a read-only label shows the configured window string; when mode is `Enabled` and `scheduledOffAt` is non-null, a countdown is displayed
- No JavaScript console errors on page load or during polling in three states: `Disabled`, `Enabled` (operator), `Enabled` (scheduled with active intents)
- All existing operator UI panels (fleet table, intent list, safe-window panel, transaction panel) continue to function correctly

**Success Conditions:**
- With fleet sync disabled: banner element is absent from the DOM; progress pane shows `Disabled` state or is hidden
- With fleet sync enabled (operator toggle, no scheduled window): banner text contains `"FLEET SYNC ACTIVE"`; `scheduledOffAt` section is absent; progress pane shows non-zero intent counts within one poll cycle after first dispatch
- With scheduled fleet sync enabled: banner includes the scheduled-off time string; pane counts update on each 5-second poll
- No JavaScript console errors in any of the three states above
- Navigating from the fleet page to other UI sections and back does not break the banner state or polling loop
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-010: Test Framework Phase 10 Additions
**Goal:** Implement all test framework additions required by Phase 10: `TestTimeProvider` and time-control endpoints (coordinate with SYN-P10-004 — idempotent if already present), `TestCluster` time methods, `TestMasterClient` fleet sync extensions, `FleetSyncConfigurations` topology builder extensions, `TimeAssertions` helpers, per-test failure-capture of `fleet-sync-state.json`, and the `fleetSync` section in the diagnostic bundle. All framework pieces must be in place before Phase 10 test cases are authored.

**Design Reference:** phase10_design.md §14 (implementation sequence — steps 1–16 as sequencing guide)

**Test Design Reference:** phase10_test_design.md §4.1 (`TestTimeProvider` — `Frozen`/`Advancing` modes), §4.2 (`TestCluster` time-control methods — `SetTimeAsync`, `GetTimeAsync`, `AdvanceTimeAsync`, `TimeDriftMode`), §4.3 (`TestMasterClient` fleet sync extensions — `GetFleetSyncStateAsync`, `SetFleetSyncModeAsync`, `GetFleetSyncPreviewAsync`; all DTO records field-for-field), §4.4 (diagnostic-bundle `fleetSync` section), §4.5 (failure-capture: `fleet-sync-state.json`), §4.6 (`TimeAssertions` — `EventuallyAtTimeAsync`, `AssertEventOccurredWithinAsync`), §5.3 (`FleetSyncConfigurations` static class — `WithStandardTestWindow`, `WithWindow`, `WithOperatorOnlyFleetSync`)

**Deliverables:**
- `TestTimeProvider : TimeProvider` (idempotent if SYN-P10-004 already delivered)
- `TestCluster.SetTimeAsync(DateTimeOffset, TimeDriftMode)`, `GetTimeAsync()`, `AdvanceTimeAsync(TimeSpan)`
- `TimeDriftMode` enum: `Frozen`, `Advancing`
- `TestMasterClient.GetFleetSyncStateAsync()` → `FleetSyncState`
- `TestMasterClient.SetFleetSyncModeAsync(bool enabled)` → `SetFleetSyncModeResult` (does **not** throw on 409; returns structured result with `StatusCode`, `ErrorCode`, `ActiveGroups`, `Agents`)
- `TestMasterClient.GetFleetSyncPreviewAsync()` → `FleetSyncPreview`
- Sealed records matching phase10_test_design.md §4.3 field-for-field: `FleetSyncState`, `CurrentWindow`, `FleetSyncIntentCounts`, `SetFleetSyncModeResult`, `FleetSyncPreview`, `FleetSyncPreviewSegment`
- `FleetSyncConfigurations` static class: `WithStandardTestWindow(this TopologyBuilder)` sets `"02:00-06:00"` / `maxConcurrentPerSegment: 2`; `WithWindow(this TopologyBuilder, string, int)` for custom windows; `WithOperatorOnlyFleetSync(this TopologyBuilder)` sets `fleetSyncWindow: ""`
- `TimeAssertions.EventuallyAtTimeAsync(TestCluster, Func<Task<bool>>, DateTimeOffset latestBy, ...)` and `AssertEventOccurredWithinAsync(TestCluster, DateTimeOffset start, DateTimeOffset end, Func<Task<bool>>, ...)`
- Failure-capture hook: on test failure, write `{TestRoot}/_artifacts/{testName}-{ts}/fleet-sync-state.json` with full `FleetSyncState` and configured window string at failure time
- Diagnostic bundle includes `fleetSync` section per phase10_test_design.md §4.4: `mode`, `source`, `currentWindow`, `configuredWindow`, `agentsWithGroup`, `intentCounts`, `inFlightBySegment`, `lastTickAt`, `intentsCreatedInWindow[]`

**Success Conditions:**
- `cluster.SetTimeAsync(target, Frozen)` then `cluster.GetTimeAsync()` returns a value within ±100 ms of `target`; all processes agree within ±200 ms
- `cluster.AdvanceTimeAsync(TimeSpan.FromMinutes(90))` advances all processes by 90 minutes from their current test time (not from real UTC)
- `TestMasterClient.SetFleetSyncModeAsync(true)` when groups are active returns `StatusCode == 409`, non-null `ActiveGroups` and `Agents`; does not throw
- `TestMasterClient.SetFleetSyncModeAsync(true)` when no groups are active returns `StatusCode == 200`
- `GetFleetSyncPreviewAsync()` when mode is `Disabled` and groups are clear returns `WouldEnable: true`; calling it 3 times in succession returns identical `WouldDispatchIntents`
- On a test failure while `FleetSyncMode.Enabled = true`, `_artifacts` directory contains `fleet-sync-state.json` with `mode: "Enabled"` and non-null `currentWindow`
- `WithStandardTestWindow()` on a `TopologyBuilder` produces a site config with `fleetSyncWindow: "02:00-06:00"` and `maxConcurrentPerSegment: 2`
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

### SYN-P10-011: Phase 10 Integration Tests
**Goal:** Implement the complete Phase 10 integration test suite covering all scenario tables from phase10_test_design.md §6–§7: time-control smoke tests, window-entry auto-deploy (single and multi-bundle), per-segment concurrency throttling, window expiry (both `stopAtWindowEnd` settings), mutual exclusion (both directions of the strict gate), master restart inside/outside window, ad-hoc operator toggle, cross-midnight window, fleet sync preview dry-run, and all edge cases. Every test method carries `[Trait("Phase", "10")]`.

**Design Reference:** phase10_design.md §13 (acceptance tests — §13.1 scheduler, §13.2 mutual exclusion, §13.3 dispatcher, §13.4 cascade integration, §13.5 window close, §13.6 restart)

**Test Design Reference:** phase10_test_design.md §6.1 (time control smoke tests), §6.2 (window entry auto-deploy), §6.3 (per-segment concurrency throttling), §6.4 (window expiry), §6.5 (mutual exclusion — strict gate), §6.6 (master restart within window), §6.7 (edge cases), §6.8 (fleet sync preview dry-run), §7.1–§7.7 (assertion-pattern code samples — all referenced test method implementations)

**Deliverables:**
All test methods in `SyncSystem.Tests/Phase10/` with `[Trait("Phase", "10")]` on every `[Fact]`:

- `TimeControl_SetAdvancing_AllProcessesAgree` (§7.1): set time to `"2026-12-25T02:00:00Z"` Advancing; query master and all agents; each within ±2 s of set value
- `TimeControl_SetFrozen_TimeDoesNotAdvance`: set Frozen; wait 3 real seconds; all processes still report within ±200 ms of the set value
- `TimeControl_AdvanceTime_AllProcessesAdvance`: call `AdvanceTimeAsync(90m)`; all processes report original + 90 m (±2 s)
- `FleetSync_WindowEntry_AutoDeploysFleetBundles` (§7.2): `Minimal` + `WithStandardTestWindow`; publish Fleet-scope bundle; advance to `02:00:30`; `EventuallyAsync` until all agents `Active`; assert `GetFleetSyncStateAsync().CurrentWindow != null`
- `FleetSync_WindowEntry_MultipleFleetBundles`: 3 published Fleet-scope bundles; all reach `Active` on all agents
- `FleetSync_WindowEntry_BundleAlreadyActive_NoNewIntent`: deploy bundle pre-window; advance into window; no new Deploy intent created for that bundle/agents
- `FleetSync_WindowEntry_NewerVersionPublished_IntentTargetsV2`: agents active on `v1`; publish `v2`; advance into window; new intent targets `v2`; agents reach `Active` for `v2`
- `FleetSync_MaxConcurrentPerSegment_LimitsParallelDispatch` (§7.3): `FullCascade(3, 4)` + limit 2; 6 bundles; `Cache.NasReadDelayMs = 500`; sample per-segment in-flight over 10 samples; no segment exceeds 2; all bundles eventually `Active`
- `FleetSync_PerSegment_Independence`: limit 2, 2 segments; segment A queuing does not block segment B from filling its 2 concurrent slots
- `FleetSync_SerialDispatch_MaxConcurrent1`: limit 1 on a segment; no two intents in-flight simultaneously in that segment
- `FleetSync_EnableRefused_WhenAgentsHaveGroupMembership` (§7.4 Dir 1): initial membership SIM-01/SIM-02 in `"session-A"`; `SetFleetSyncModeAsync(true)` → 409; `ActiveGroups` contains `"session-A"`; `Agents` contains `"SIM-01"` and `"SIM-02"`; mode stays `Disabled`; clear memberships; retry → 200; mode `Enabled`; `AgentsWithGroup == 0`
- `FleetSync_MembershipRefused_WhileModeActive` (§7.4 Dir 2): enable mode (no prior memberships); `SetMembershipAsync("SIM-01", "session-A")` → 409; `SetMembershipAsync("SIM-01", null)` → 200; disable mode; `SetMembershipAsync("SIM-01", "session-A")` → 200
- `FleetSync_ScheduledEnableBlocked_WhenGroupsActive`: configure window; advance to window start while agents have membership; scheduler logs `InWindow_GateRefused`; mode stays `Disabled`; clear membership; next tick enables mode
- `FleetSync_DisableAlwaysSucceeds_InFlightContinue`: enable mode with 100 in-flight fleet-sync intents; `SetFleetSyncModeAsync(false)` → 200; in-flight intents continue to `Complete` or `Failed`
- `FleetSync_WindowExpires_PendingIntentsRemain_NoNewDispatches` (§7.6): `FullCascade(3,2)` + `"02:00-02:01"` window + `stopAtWindowEnd: false` + `NasReadDelayMs = 5000`; 4 bundles; advance 70 s past window end; mode `Disabled`; Pending intents remain; no new intents in subsequent 3 s
- `FleetSync_StopAtWindowEnd_CancelsPendingAtClose`: same with `stopAtWindowEnd: true`; after gate close, all un-dispatched Pending fleet-sync intents become `Cancelled`; no `Pending` remain
- `FleetSync_InFlightIntents_ContinueAfterWindowClose`: in-flight intents at gate-close time eventually reach `Complete`; window close does not interrupt active transfers
- `FleetSync_MasterRestartInWindow_SchedulerResumes` (§7.5): `TwoSegments(2,2)` + standard window; advance to window; wait for Enabled + at least one dispatch; restart master; mode `Enabled` after restart with non-null `CurrentWindow`; all agents `Active`
- `FleetSync_MasterRestartOutsideWindow_NoFalseDispatches`: advance to non-window time; restart master; mode stays `Disabled`; no fleet-sync intents created
- `FleetSync_MasterRestartAtWindowBoundary`: advance to T-1 s before window; restart; advance to T+5 s; master detects in-window and enables normally
- `FleetSync_OperatorToggle_EnablesOutsideWindow`: `WithOperatorOnlyFleetSync` (no schedule); `SetFleetSyncModeAsync(true)` → 200; auto-deploy fires; bundles dispatched to all agents; all reach `Active`
- `FleetSync_OperatorEnabledMode_PersistsAcrossScheduledWindowEnd`: operator enables outside window; scheduled window boundary passes; `Source == Operator` — scheduler does not disable; mode stays `Enabled` until operator `POST { enabled: false }`
- `FleetSync_CrossMidnightWindow`: configure `"22:00-04:00"`; advance `23:00 → 03:00`; mode `Enabled` throughout; advance to `04:30`; mode `Disabled`
- `FleetSync_NoWindowConfigured_OperatorOnly_Works`: `fleetSyncWindow: ""`; time advances through any hour; mode stays `Disabled`; `GetFleetSyncStateAsync().ConfiguredWindow == null`; operator `POST { enabled: true }` still works
- `FleetSync_StartupCatchUp_EnablesIfInsideWindow`: master persists `Enabled = false`; restart with time inside window; scheduler enables within 2 ticks
- `FleetSync_StartupCatchUp_DisablesIfOutsideWindow`: master persists `Enabled = true, Source = Scheduled`; restart with time outside window; scheduler disables on startup catch-up
- `FleetSync_SiteConfigReload_NewWindowHonoured`: start with `"02:00-06:00"`; advance to `03:00`; mode `Enabled`; reload config with `"10:00-14:00"`; advance to `07:00`; mode `Disabled` (outside new window)
- `FleetSync_RelayPreWarm_CacheWarmIntentsCreated`: `TwoSegments(2,2)` + `warmRelaysBeforeDispatch: true`; enter window; `CacheWarm` intent appears for the non-master segment relay before per-agent intents for that segment
- `FleetSyncPreview_ReturnsPlannedWorkWithoutMutatingState` (§7.7): publish 2 Fleet-scope bundles; call preview 2×; both identical; no intents created; mode stays `Disabled`; then enable — actual dispatch count matches preview `WouldDispatchIntents`
- `FleetSyncPreview_WithBlockingGroups_ReportsBlockingAndStillShowsCounts`: one agent in group; preview → `WouldEnable: false`; `BlockingGroups` contains the group; `WouldDispatchIntents >= 0`
- `FleetSync_IdempotentDispatch_NoDuplicateIntents`: enter window; let dispatcher run; re-enable (disable then enable); dispatcher creates zero additional intents for the same (agent, bundle, version) tuples where Pending intents already exist
- `FleetSync_CapabilityScoped_OnlyMatchingAgentsTargeted`: Capability-scoped bundle with filter `"sim"`; only agents with `"sim"` in `capabilities[]` receive intents; agents without it are not targeted
- `.github/workflows/phase10-tests.yml`: runs `.\scripts\run-tests.ps1 -Phase 1-10` on `windows-latest`; 40-minute timeout; pre-job stray-process kill for `dotnet`/`syncpub`/`SyncMaster`/`SyncAgent`/`FakeApp`; uploads `*.trx` and failure artifacts on failure
- Phase 1–9 regression: `dotnet test --filter Phase=1` through `--filter Phase=9` all exit 0

**Success Conditions:**
- Every scenario row in phase10_test_design.md §6.1–§6.8 has at least one corresponding `[Fact]` method in `SyncSystem.Tests/Phase10/`
- `FleetSync_EnableRefused_WhenAgentsHaveGroupMembership`: `result.ActiveGroups` contains the group ID; `result.Agents` contains all agent IDs with that membership; `result.StatusCode == 409`; subsequent `GetFleetSyncStateAsync().Mode == "Disabled"`
- `FleetSync_MasterRestartInWindow_SchedulerResumes`: after restart, `GetFleetSyncStateAsync()` shows `Mode == "Enabled"` and non-null `CurrentWindow` within 15 seconds; all work agents reach `Active` for the test bundle within 90 seconds
- `FleetSync_WindowExpires_PendingIntentsRemain_NoNewDispatches`: Pending fleet-sync intents present after gate close; zero new fleet-sync intents created in the 3 seconds following `mode: Disabled` confirmation
- `FleetSync_MaxConcurrentPerSegment_LimitsParallelDispatch`: over 10 samples, every segment's in-flight count ≤ `maxConcurrentPerSegment`; all bundles eventually `Active`
- `TimeControl_SetFrozen_TimeDoesNotAdvance`: after 3 real seconds all processes report time within ±200 ms of the frozen value
- Time can be advanced via `cluster.AdvanceTimeAsync`: scheduler sees the new time within 1 scheduler poll interval (1 second in tests) and takes the appropriate window action
- `dotnet test --filter Phase=10` selects all Phase 10 tests and zero tests from Phases 1–9
- Phase 1–9 tests continue to pass: `dotnet test --filter Phase=1` through `--filter Phase=9` all exit 0
- All Phase 10 integration tests pass: `dotnet test --filter Phase=10` exits 0 across 10 consecutive runs

---

## Phase 11: Garbage Collection
**Design:** [phase11_design.md](phase11_design.md)
**Test Design:** [phase11_test_design.md](phase11_test_design.md)

### SYN-P11-001: Node-Local Bundle-Version GC
**Goal:** Implement continuous disk-watermark LRU eviction and master-command-triggered explicit GC for bundle versions installed on each agent, enforcing the four-rule retention policy (Active, rollback target, non-terminal states, and up to `keepLastN - 2` additional versions ordered by `InstalledAt` descending).

**Design Reference:** phase11_design.md §3 (§3.1 retention rules, §3.2 continuous eviction, §3.3 explicit eviction triggered by master, §3.4 preview computation on master side)

**Test Design Reference:** phase11_test_design.md §6.4 (retention policy correctness), §6.9 (ChunkState cleanup — implicit in eviction), §7.3 (node-local retention with Active protection assertion pattern)

**Deliverables:**
- `AgentBundleGcService` hosted service running every 30 minutes (disk-watermark LRU trigger): computes disk free percent under `DataRoot`; for each `bundleId` evicts the oldest eligible `InstalledVersion` entries (skipping Active, rollback target, and non-terminal-state versions) until disk free rises above `diskWatermarkPercent`; stops as soon as watermark is satisfied
- Agent-side `RunGarbageCollection` command handler: receives `ReceiveCommand(RunGarbageCollection)` from master; applies all four retention rules to compute the full eviction set; for each evictable version removes `versions/{bundleId}/{version}/` directory recursively, deletes `InstalledVersion` row, deletes `ChunkState` rows for `(bundleId, version)` — all within a single SQLite transaction per version; returns `GarbageCollectionResult` (`BundleVersionsEvicted`, `BundleBytesReclaimed`, `RecordingsEvicted`, `RecordingBytesReclaimed`, `ChunkStateRowsPruned`, `FailureDetail`) serialised in `AckCommand` payload
- `RunGarbageCollection` added to `CommandAction` enum (phase11_design.md §10.1)
- `CommandAck.Payload` field (`object?`) added for command-specific result data; null for all pre-Phase 11 commands
- Master-side agent preview: derives per-agent eviction set from `FleetState.AgentBundleStates` (from Register reports) without per-agent SignalR round trips; trade-off (potentially slightly stale) documented
- Master dispatches `ReceiveCommand(RunGarbageCollection)` to each agent as part of `POST /api/gc/run` agents phase; collects `AckCommand` results and aggregates into the GC intent body

**Success Conditions:**
- Agent with 5 installed versions (v5 Active, v4 rollback target, v1/v2/v3 unreferenced) and `keepLastN=2`: explicit GC evicts v1, v2, and v3; v4 and v5 remain in `versions/` directory
- Active version is never evicted regardless of `keepLastN` setting — verified by asserting `BundleState.State == "Active"` and `CurrentVersion == vN` unchanged after GC run
- Version in `ReadyToActivate` state on the agent: not evicted even when it exceeds `keepLastN` count
- Versions in all other non-terminal states (`Queued`, `Transferring`, `Transferred`, `Verifying`, `Staged`, `AwaitingSafeWindow`, `ActivationPending`, `Activating`): none evicted regardless of retention count
- Continuous watermark GC fires when disk free drops below threshold; stops evicting once free rises above threshold; does not enforce `keepLastN`
- `AckCommand` payload deserialises to `GarbageCollectionResult` with correct non-zero counts after a run that actually evicted versions
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-002: Master Cache GC Enabled
**Goal:** Enable Phase 5's gated `Cache.GcEnabled` flag by default for the master, activating continuous LRU eviction with watermark and trash semantics identical to relay cache GC, and integrate master cache eviction into the Phase 11 explicit GC run with aggressive explicit-mode rules.

**Design Reference:** phase11_design.md §4 (§4.1 enabling by default, §4.2 explicit eviction endpoint `POST /api/cache/evict`, §4.3 explicit GC eviction rules — more aggressive than continuous watermark)

**Test Design Reference:** phase11_test_design.md §2.1 (master cache GC scope description), §6.3 (ActiveReads protection scenarios), §6.4 (master cache watermark and LRU correctness), §7.4 (ActiveReads protection assertion pattern)

**Deliverables:**
- `Cache.GcEnabled` default changed from `false` to `true` in master default configuration; existing Phase 5 continuous LRU eviction code activates without further changes
- Continuous LRU skip rules enforced: `State != Cached`, `ActiveReads > 0`, age < `MinCacheAgeMinutes`; evictees moved to `_trash/{timestamp}-{bundleId}-{version}/`; `TrashRetentionHours` default 24 h
- `POST /api/cache/evict` endpoint promoted from Phase 7 stub to full implementation: `Cached` state → atomically move to `_trash/`, mark `NotCached` in coordinator, return `200` with `{ evicted: true, wasState: "Cached", bytesReclaimed: long, trashPath: string }`; `Filling` state → `409 Conflict`; `NotCached` state → `200` with `{ evicted: false, wasState: "NotCached" }`; unknown `(bundleId, version)` → `200` with `{ evicted: false }`
- Explicit GC master cache step (within `POST /api/gc/run`): keep every `(bundleId, version)` referenced by a live `PublishedVersion`; keep every entry with `ActiveReads > 0`; keep every entry referenced by an in-flight `Stage` or `CacheWarm` intent; evict everything else — this is more aggressive than continuous LRU and will clean cache entries for unpublished versions
- `GET /api/cache/status` extended with GC-related fields: last continuous eviction time, trash size, counts of entries evicted by continuous vs explicit GC since last restart

**Success Conditions:**
- Cache entry with `ActiveReads > 0` during GC run: entry NOT evicted; GC selects a different LRU candidate; verified by `Gc_MasterCache_ActiveReadsProtected` pattern (phase11_test_design.md §7.4)
- After continuous GC fires under watermark pressure: total cache size drops below `WatermarkPercent`; oldest entries (by last-access time) evicted first
- `POST /api/cache/evict` on a `Cached` entry: returns `200`, `evicted: true`, `bytesReclaimed > 0`, non-empty `trashPath`; `GET /api/cache/status` shows that entry as `NotCached`
- `POST /api/cache/evict` on a `Filling` entry: returns `409`; fill completes successfully after the 409 response
- Explicit GC evicts cache entries for versions no longer present in the `PublishedVersion` registry (i.e. where an old publish was superseded and the cache entry was never cleaned)
- After `POST /api/cache/evict`, the next agent deploy for the same `(bundleId, version)` triggers a fresh NAS-to-cache fill; agent reaches `Active` successfully
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-003: NAS GC Implementation
**Goal:** Implement per-bundle version retention on NAS — computing the protected set, moving excess versions to a `_trash/` directory, running trash retention sweeps, cleaning `_staging` and `_fill/` orphans — while explicitly excluding recordings from all NAS GC activity.

**Design Reference:** phase11_design.md §5 (§5.1 retention rules and `protected_versions` formula, §5.2 eviction mechanics and `Directory.Move`, §5.3 recordings not affected, §5.4 `_staging` orphan cleanup, §5.5 master cache `_fill/` cleanup, §5.6 concurrency with publish and in-flight transfers)

**Test Design Reference:** phase11_test_design.md §6.2 (run-mode atomic execution), §6.4 (NAS retention policy correctness including `requiredForSession`), §6.5 (trash retention), §6.10 (GC does not touch recordings), §7.2 (NAS retention run assertion pattern)

**Deliverables:**
- NAS GC worker invoked as NAS phase of `POST /api/gc/run`: for each `bundleId` in `BundleRegistry`, computes `protected_versions = { latest.json target } ∪ { any version Active/non-terminal on any agent per FleetState } ∪ { any version referenced by Pending/Executing intent } ∪ { top N by publishedAt desc, where N = bundle.retentionCount }`; moves `evictable = all_nas_versions − protected_versions` to `bundles/_trash/{timestamp}-{bundleId}-{version}/` using `Directory.Move`
- `bundle.retentionCount` defaults to 3; per-bundle override respected from bundle registry metadata
- `extraForRequiredForSession` setting: when `bundle.requiredForSession == true`, retains `retentionCount + extra` versions (default extra = 1)
- Per-bundle locking during retention computation and application to prevent race conditions with concurrent publishes
- Trash retention sweep: sweeps `bundles/_trash/` for directories older than `TrashRetentionHours` (default 168 h = 7 days); permanently deletes them; runs on each GC run and on a background timer
- `_staging` orphan cleanup (per phase11_design.md §5.4): every 6 h and on each GC run, walks `/NAS/Recordings/_staging/{sid}/{ln}/`; checks `IntentRepository` for matching `UploadRecording` intent; deletes directory if intent is null or terminal (`Complete`/`Failed`/`Cancelled`) AND directory mtime > `stagingOrphanHours` (default 48 h); active intents (`Pending`/`Executing`) always protected
- `_fill/` orphan cleanup (per phase11_design.md §5.5): on master startup and each GC run, removes `_fill/` directories in master cache older than 48 h with no active fill task
- Recordings (`/NAS/Recordings/`) completely excluded — no NAS GC logic touches that path

**Success Conditions:**
- 7 published versions with `keepLastN=5`: after GC, exactly v1 and v2 in `bundles/_trash/`; v3–v7 still in `bundles/{bundleId}/versions/`; `latest.json` unmodified and still points to v7
- Version currently Active on any agent: not moved to `_trash/` even when it falls outside the `keepLastN` window
- Version referenced by an in-flight `Pending` deploy intent: not evicted; after intent reaches terminal state, version may become eligible on the next GC run
- `requiredForSession: true` bundle with `keepLastN=3` and 7 versions: v1–v3 evicted; v4–v7 retained (4 versions = `keepLastN + extraForRequiredForSession`)
- Time advanced past `TrashRetentionHours`: trash directories permanently deleted on next sweep; no versions remain in `_trash/` after sweep
- `_staging` directory with no matching intent and age > 48 h: absent after GC run; directory with `Executing` upload intent: untouched regardless of age
- `{NasRoot}/recordings/` contents identical before and after any GC run, including All-scope GC — recordings never touched
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-004: GC Safety Floor Computation
**Goal:** Implement and enforce the cross-scope safety floor that prevents deletion of any bundle version in a non-terminal or Active state on any agent, or referenced by any in-flight intent, ensuring the invariant that GC never destroys data that the system is currently using or is about to use.

**Design Reference:** phase11_design.md §5.1 (`protected_versions` formula including fleet state query), §3.1 (agent retention rules 1–3 covering all non-terminal states), §5.6 (concurrency with in-flight transfers and new publishes)

**Test Design Reference:** phase11_test_design.md §6.4 (Active version always retained — explicit scenario row), §2.1 (safety semantics across all three GC scopes)

**Deliverables:**
- `GcSafetyFloor` service: builds the protected set by querying master's `FleetState` snapshot; set includes every `(bundleId, version)` pair where any agent's state for that bundle version is in `{Active, Queued, Transferring, Transferred, Verifying, Staged, ReadyToActivate, AwaitingSafeWindow, ActivationPending, Activating}` (all non-terminal states from the agent state machine)
- Intent-based protection layer: queries `IntentRepository` for all intents in `{Pending, Executing}` states; extracts `(bundleId, version)` from each intent body; adds to protected set
- Safety floor is computed once at GC plan build time (snapshot semantics); plan reflects point-in-time state
- NAS retention worker consults safety floor before computing `evictable`; no version in the protected set appears in any eviction list
- Agent preview computation on master (for node-local scope) consults per-agent non-terminal state check before marking a version evictable for that agent
- Preview report `reason` field for a retained version that would otherwise be evictable: includes a human-readable explanation (e.g. `"Active on SIM-03"`, `"Referenced by intent deploy-xxx"`)
- Master cache explicit GC step also consults safety floor: `ActiveReads > 0` and in-flight `Stage`/`CacheWarm` intent checks are the cache-scope equivalent

**Success Conditions:**
- Agent in `ReadyToActivate` on version vX: vX absent from NAS eviction plan and node-local eviction plan in both preview and run, even when vX falls outside `keepLastN` — verified in a topology where vX is the only reason for protection
- Agent in `Active` on version vX across a 10-agent topology with heterogeneous active versions: each agent's active version absent from every scope's eviction list
- Each non-terminal state individually tested — agent placed in `Staged`, `AwaitingSafeWindow`, `ActivationPending` on version vX: GC plan contains no eviction for vX in any scope
- Version referenced by a `Pending` Deploy intent: excluded from NAS eviction plan; once intent completes and version falls outside retention, included in the next GC plan
- Safety floor does not block eviction of genuinely unreferenced old versions: v1 and v2 of a bundle where v5 is Active and `keepLastN=3` — v1 and v2 appear correctly in both preview and run output
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-005: POST /api/gc/preview Dry-Run API
**Goal:** Implement `POST /api/gc/preview` to compute and return a comprehensive, scope-filtered eviction plan across NAS, master cache, and all agents — synchronously from in-memory state, without making any changes to any scope.

**Design Reference:** phase11_design.md §6 (§6.1 endpoint request/response shape, §6.2 implementation strategy — in-memory only, no per-agent round trips, §6.3 what preview deliberately omits)

**Test Design Reference:** phase11_test_design.md §2.2 (dry-run preview contract and `previewId` binding), §6.1 (dry-run preview correctness scenario table), §7.1 (dry-run preview assertion pattern with state-unchanged verification)

**Deliverables:**
- `POST /api/gc/preview` handler: accepts `GcPreviewRequest` (`scope`, optional `agentIds` filter); delegates to `IGcPlanBuilder.BuildAsync`; wraps result as `GcPreview` response with `previewId`, `generatedAt`, per-scope sections (`nodeLocal`, `masterCache`, `nas`), and `grandTotalBytes`
- Per-scope `EvictionEntry` includes `bundleId`, `version`, `sizeBytes`, `reason` (`"ExceedsRetention"` or `"WatermarkExceeded"` or `"Unpublished"`), and `lastAccessedAt` (nullable; populated for cache entries)
- `previewId` generated as a UUID-based correlation token; stored in a bounded in-memory `ConcurrentDictionary<string, CachedPreview>` keyed by id with a 15-minute TTL (configurable via `operational.gc.previewTtlMinutes`); not persisted in snapshot (transient)
- Scope filter: `scope=Nas` → only `nas` populated, `nodeLocal` and `masterCache` are null; `scope=NodeLocal` → only `nodeLocal` populated; `scope=MasterCache` → only `masterCache` populated; `scope=All` → all three populated
- Optional `agentIds` filter: when provided with `scope=NodeLocal` or `scope=All`, restricts `nodeLocal` computation to listed agents only
- Preview is idempotent: calling twice with no intervening state changes returns identical eviction entries and identical `grandTotalBytes` (though `previewId` differs between calls)
- Preview with no eligible evictions: all eviction lists empty arrays, `grandTotalBytes == 0`, all scope sections present with empty arrays (not null)
- `previewId` older than TTL: subsequent `POST /api/gc/run` referencing it returns `410 Gone`

**Success Conditions:**
- `POST /api/gc/preview` on a cluster with 5 published versions and `nasKeepLastN=3`: `preview.Nas.Evictions` contains exactly v1 and v2 (and no others); v3/v4/v5 absent
- Preview called twice in succession without intervening state changes: `preview1.GrandTotalBytes == preview2.GrandTotalBytes`; `preview1.Nas.Evictions` and `preview2.Nas.Evictions` contain identical `(bundleId, version)` pairs
- NAS file system, cache coordinator entries, and agent `InstalledVersion` lists are byte-for-byte identical before and after any number of preview calls — verified by comparing directory listings and cache entry counts at call boundaries
- `scope=Nas`: `preview.NodeLocal == null` and `preview.MasterCache == null`; `preview.Nas != null` with correctly computed evictions
- Active version on any agent: absent from all preview eviction lists regardless of scope or `keepLastN` configuration
- `previewId` with age > TTL: `POST /api/gc/run` with that id returns `410 Gone`
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-006: POST /api/gc/run API
**Goal:** Implement `POST /api/gc/run` to execute the GC plan as a tracked `Gc` intent with optional preview binding, sequential three-scope execution (NAS → master cache → agents), real-time observable progress, crash-safe resume on master restart, and cancellation support.

**Design Reference:** phase11_design.md §7 (§7.1 endpoint and 202 response, §7.1.1 preview binding and hash comparison, §7.2 intent body and `progress` field, §7.3 execution order — NAS first, §7.4 cancellation semantics, §7.5 concurrent run guard, §7.6 restart-mid-run resume strategy), §11.1–§11.4 (all GC REST endpoints)

**Test Design Reference:** phase11_test_design.md §2.2 (preview binding and stale-previewId 409), §2.3 (atomic execution and crash recovery), §6.2 (run-mode scenario table), §6.8 (master crash mid-GC scenarios)

**Deliverables:**
- `POST /api/gc/run` handler: accepts `GcRunRequest` (`previewId?`, `scope?`); returns `202 Accepted` with `GcRunResponse` (`runId`); execution is asynchronous via background task
- Preview binding: when `previewId` provided, looks up from in-memory cache; computes current plan hash; if equal, proceeds with `previewMatched: true` in intent; if different, returns `409 Conflict` with body `{ error: "PreviewStale", previewId, reason, previewedAt, currentAsOf }`; calls without `previewId` always proceed (scheduled-GC path)
- `Gc` intent created before execution begins: `kind: "Gc"`, `state: "Executing"`, `scope`, `plan` body (per-scope byte/count estimates), `progress: { nas: "Pending", masterCache: "Pending", agentsTotal: N, agentsCompleted: 0, agentsFailed: 0 }`; intent persisted in master snapshot
- NAS phase executes first: per-bundle lock → move evictables to `_trash/` → `intent.progress.nas = "Complete"`
- Master cache phase next: walk coordinator, evict per plan → `intent.progress.masterCache = "Complete"`
- Agents phase last: for each agent send `ReceiveCommand(RunGarbageCollection)`; await `AckCommand`; aggregate `GarbageCollectionResult` payload; update `agentsCompleted` / `agentsFailed` as each agent responds; `intent.progress.agentsCompleted` updates in real time
- `intent.state = "Complete"` set after all phases finish; per-scope and per-agent eviction counts written to intent body
- Cancellation via `DELETE /api/intents/{gcIntentId}`: best-effort stop during NAS and cache phases; stops sending new RunGarbageCollection commands during agents phase; already-dispatched commands complete on their agents; no rollback of moved evictees
- Concurrent run guard: `POST /api/gc/run` while another is in `Pending` or `Executing` returns `409 Conflict` with `{ gcIntentId: "..." }`
- Master restart mid-run: startup logic detects `Executing` GC intent; re-executes from the current phase's beginning (idempotent — already-evicted versions are gone, re-scan simply finds less to do)
- `GET /api/gc/status`: `currentRun` (null when idle), `lastRun`, `scheduledNext`, `deferredFor` — per phase11_design.md §11.2
- `GET /api/gc/history`: paginated list of recent runs, newest first — per phase11_design.md §11.3
- `GET /api/gc/runs/{runId}`: full per-run detail including per-scope eviction breakdown and per-agent disposition — per phase11_design.md §11.4

**Success Conditions:**
- `POST /api/gc/run` with valid `previewId`: intent `previewMatched: true`; every `(bundleId, version)` listed in `preview.Nas.Evictions` found in NAS `_trash/`; every entry in `preview.MasterCache.Evictions` found in cache `_trash/`; every eviction in `preview.NodeLocal.Agents[].Evictions` absent from the corresponding agent's `versions/` directory — byte-for-byte agreement between preview plan and actual run outcome
- `POST /api/gc/run` with stale `previewId` (2 new versions published since preview): `409 Conflict`, `error: "PreviewStale"`, non-null `reason` string
- Second `POST /api/gc/run` while first is `Executing`: `409 Conflict` with existing `intentId` in body
- Master killed mid-NAS-phase (after 2 of 5 bundles processed): after restart, `GET /api/gc/runs/{runId}` eventually shows `status: "Complete"`; the 2 already-moved versions remain in `_trash/`; the remaining 3 are evicted in the resumed run; no half-present version directories at any point
- `DELETE /api/intents/{gcIntentId}` during agents phase: master stops dispatching to uncontacted agents; intent reaches a terminal state; `GET /api/gc/runs/{runId}` shows partial per-agent results
- `GET /api/gc/history` after 3 sequential runs: returns all 3 entries in `runs[]` in newest-first order; each entry has correct `triggeredBy`, `status`, `evictedBytes`
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-007: Scheduled GC Trigger
**Goal:** Implement the daily scheduled GC trigger via `operational.gc.schedule.scheduledTime` using Phase 10's `TimeProvider` infrastructure, with `deferOnFleetSync` and `deferOnActiveTransaction` gates, observable `deferredFor` state, and bidirectional mutual exclusion with Phase 10's fleet sync scheduler.

**Design Reference:** phase11_design.md §8 (§8.1 site config schema, §8.2 scheduler algorithm including `lastScheduledRun` persistence and missed-run semantics, §8.3 interaction with fleet sync window), §2.4 (scheduled GC overview), §2.5 (mutual exclusion rule — only one coordinated operation at a time)

**Test Design Reference:** phase11_test_design.md §2.4 (scheduled GC contract), §2.5 (mutual exclusion semantics), §6.6 (scheduled GC trigger scenario table), §6.7 (mutual exclusion scenario table), §7.5 (scheduled GC assertion pattern), §7.6 (mutual exclusion with fleet sync assertion pattern)

**Deliverables:**
- `GcScheduler` hosted service: ticks every 60 seconds (1 second in tests via `TimeProvider`); reads `operational.gc.schedule.scheduledTime` (`HH:MM` format); fires when within 60 seconds of scheduled time in master local TZ and `gc.lastScheduledRun` is not today; persists `gc.lastScheduledRun` in master snapshot to prevent duplicate firings within same day
- `deferOnFleetSync: true` (default): when `FleetSyncMode.Enabled == true`, scheduler records `deferredFor = { reason: "FleetSyncActive", scheduledOffAt }` and skips; if deferral persists past the scheduled time's 60-second window, that day's run is lost (no backfill)
- `deferOnActiveTransaction: false` (default): when any `DeploymentTransaction` is in `Preparing` or `Committing` state, records `deferredFor = { reason: "ActiveTransaction", transactionIds[] }` and skips (only when flag explicitly set to `true`)
- Manual `POST /api/gc/run` bypasses all deferral gates — always executes regardless of fleet sync or transaction state
- Bidirectional exclusion: Phase 10 `FleetSyncScheduler` checks for in-progress `Gc` intent before dispatching; if found, records its own `deferredFor.activeGc` and skips that tick
- `GET /api/gc/status.deferredFor` reflects current deferral; clears to `null` after a run proceeds or the deferral condition resolves
- `GET /api/gc/status.scheduledNext` reflects the next wall-clock instant at which the scheduler would fire (using `TimeProvider`)
- Site config reload: new `scheduledTime` respected on next tick without master restart
- `triggeredBy: "Schedule"` written to `GcRun` record for scheduler-initiated runs; `triggeredBy: "Operator"` for manual runs

**Success Conditions:**
- `WithFastTestGcSchedule()` topology + `AdvanceTimeAsync` past a minute boundary: `GET /api/gc/history` shows a run with `triggeredBy: "Schedule"` and `status: "Complete"` appearing within 1 scheduler poll interval of the advanced time
- Fleet sync window active when scheduled GC time arrives: `GET /api/gc/status` shows `deferredFor.reason: "FleetSyncActive"`; no GC run created during the window; after `AdvanceTimeAsync` past window end, GC fires on the next scheduler tick
- GC `Executing` when Phase 10 fleet sync scheduler ticks into a window: fleet sync scheduler's diagnostic bundle shows `deferredFor.activeGc` populated; no fleet sync Deploy intents dispatched; after GC reaches `Complete`, fleet sync scheduler resumes normally
- `WithGcEnabled(false)`: any number of `AdvanceTimeAsync` calls past scheduled instants produce no entries in `GET /api/gc/history`
- `scheduledTime: ""`: scheduler produces zero runs regardless of time advancement
- `deferredFor` clears to `null` in `GET /api/gc/status` within one scheduler tick after the deferral condition resolves
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-008: Manual Cache Eviction Endpoint
**Goal:** Promote `POST /api/cache/evict` from Phase 7's deferred stub to a fully operational endpoint, enabling operators to force a specific master cache entry out of the pull cache and trigger a fresh NAS fill on the next request — the primary recovery path for persistently corrupted cache entries.

**Design Reference:** phase11_design.md §4.2 (full endpoint behaviour: Cached/Filling/NotCached state handling, move-to-trash mechanics, response schema), §11.1 (endpoint listed as "Promoted from Phase 7")

**Test Design Reference:** phase11_test_design.md §2.1 (master cache GC scope; manual eviction as recovery path mentioned in Phase 7 §11)

**Deliverables:**
- `POST /api/cache/evict` request: `{ "bundleId": string, "version": string }`
- `Cached` state: atomically move entry directory to `_trash/{timestamp}-{bundleId}-{version}/` using `Directory.Move`; update cache coordinator to mark entry `NotCached`; return `200 OK` with `{ evicted: true, wasState: "Cached", bytesReclaimed: long, trashPath: string }`
- `Filling` state: return `409 Conflict` with body `{ error: "EntryFilling", message: "entry is currently being filled; wait for fill to complete or cancel its triggering intent" }`; no state change
- `NotCached` state: return `200 OK` with `{ evicted: false, wasState: "NotCached" }`; no side effects
- Unknown `(bundleId, version)` (not in cache coordinator): return `200 OK` with `{ evicted: false }`
- After eviction, the next agent `Stage` command for this `(bundleId, version)` triggers the Phase 4 pull-cache fill from NAS (no special handling needed — coordinator state `NotCached` causes the existing fill path to execute)
- Idempotent: second call for same `(bundleId, version)` after eviction returns `{ evicted: false, wasState: "NotCached" }`

**Success Conditions:**
- `POST /api/cache/evict` on a `Cached` entry: `200 OK`, `evicted: true`, `wasState: "Cached"`, `bytesReclaimed > 0`, non-empty `trashPath`; `GET /api/cache/status` shows entry as `NotCached`
- After eviction, deploy same `(bundleId, version)` to an agent not yet holding that version: master performs fresh NAS-to-cache fill; agent receives file intact (no chunk-hash failures); agent reaches `Active`
- `POST /api/cache/evict` on a `Filling` entry: `409 Conflict`; fill operation completes successfully after the 409; no corruption introduced
- `POST /api/cache/evict` on `NotCached`: `200 OK`, `evicted: false` — no error thrown, no side effects
- Corrupted cache entry scenario (Phase 7 §11 recovery path): simulate chunk-hash failure by overwriting cache bytes; call `POST /api/cache/evict`; subsequent deploy succeeds with fresh NAS copy; no chunked-transfer retries needed
- Second call (idempotency): returns `{ evicted: false, wasState: "NotCached" }` — never errors on double eviction
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-009: ChunkState and _staging Orphan Cleanup
**Goal:** Prune `ChunkState` SQLite rows on agents when their corresponding bundle version is evicted by GC, and sweep stale `_staging` directories (NAS recording uploads and master cache fills) whose owning intents have completed or no longer exist.

**Design Reference:** phase11_design.md §9 (ChunkState row cleanup — implicit in agent eviction, same transaction), §5.4 (`_staging` orphan cleanup algorithm and `stagingOrphanHours` default), §5.5 (master cache `_fill/` cleanup — startup and per-GC-run)

**Test Design Reference:** phase11_test_design.md §6.9 (ChunkState cleanup scenario table: single version, multiple versions, verification via API)

**Deliverables:**
- Agent GC handler (SYN-P11-001 extension): within the same SQLite transaction as `InstalledVersion` row deletion for `(bundleId, version)`, executes `DELETE FROM ChunkState WHERE BundleId = ? AND Version = ?`; `GarbageCollectionResult.ChunkStateRowsPruned` reports the count
- NAS `_staging` sweep task: runs every 6 h via hosted service AND at the start of each `POST /api/gc/run` NAS phase; for each directory under `/NAS/Recordings/_staging/{sid}/{ln}/`, queries `IntentRepository` for `UploadRecording` intent matching `(sid, ln)`; deletes directory recursively if: (a) no matching intent exists, or (b) matching intent is in terminal state (`Complete`, `Failed`, `Cancelled`), AND (c) directory mtime is older than `stagingOrphanHours` (default 48 h); active intents (`Pending`, `Executing`) always protect their directory
- Master cache `_fill/` sweep: runs on master startup (Phase 5 §2.7 existing behaviour, now also triggered on each GC run); removes `_fill/` directories older than 48 h with no corresponding active fill task in the cache coordinator
- GC run intent body includes `stagingOrphansRemoved: int` and `fillOrphansRemoved: int` in a `bookkeeping` sub-object alongside the per-scope eviction counts

**Success Conditions:**
- Node-local GC evicts version vX of a chunked bundle: `cluster.AgentClient("SIM-01").GetChunkStateAsync(evictedBundleId, evictedVersion)` returns 404 or an empty list immediately after the GC run completes
- Multiple chunked-bundle versions evicted in a single GC run: all corresponding `ChunkState` rows cleaned; row counts for evicted versions are zero; `ChunkState` rows for retained versions are intact
- `ChunkState` deletion happens atomically within the same SQLite transaction as `InstalledVersion` deletion: no orphaned `ChunkState` rows remain if the GC agent process crashes between the two operations (test simulates process kill; verified on restart via row count query)
- `_staging` directory with no matching `UploadRecording` intent and mtime > 48 h: directory absent after GC run; `stagingOrphansRemoved >= 1` in intent body
- `_staging` directory with `UploadRecording` intent in `Executing` state: directory untouched regardless of age
- `_staging` directory with `UploadRecording` intent in `Complete` state and mtime > 48 h: cleaned on GC run
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-010: Test Framework Phase 11 Additions
**Goal:** Extend the test framework with all GC-specific infrastructure required by Phase 11 tests: typed DTOs, `TestMasterClient` GC extensions, `TopologyBuilder` retention and schedule additions, multi-version setup helpers, pre-built GC configurations, diagnostic bundle GC section, failure-capture GC state artifact, and observability helpers for GC run progress and NAS trash state.

**Design Reference:** phase11_design.md §12 (code sketches for `IGcPlanBuilder`, `GcPlan`, and related types)

**Test Design Reference:** phase11_test_design.md §3.2 (retention policy builder), §4 (§4.1 GC DTOs field-for-field, §4.2 `TestMasterClient` GC extensions, §4.3 diagnostic-bundle GC section, §4.4 failure-capture, §4.5 multi-version setup helpers), §5.2 (pre-built GC configurations)

**Deliverables:**
- GC DTO sealed records in `SyncSystem.Tests/Framework/Gc/`: `GcPreviewRequest`, `GcPreview`, `NodeLocalPreview`, `AgentEvictionPreview`, `MasterCachePreview`, `NasPreview`, `EvictionEntry`, `GcRunRequest`, `GcRunResponse`, `GcRunSummary`, `GcEvictedBytes`, `PerAgentGcResult` — fields match phase11_test_design.md §4.1 exactly
- `TestMasterClient` Phase 11 additions: `PreviewGcAsync(GcPreviewRequest, CancellationToken)` → `GcPreview`; `RunGcAsync(GcRunRequest, CancellationToken)` → `GcRunResponse`; `GetGcHistoryAsync(CancellationToken)` → `IReadOnlyList<GcRunSummary>`; `GetGcRunAsync(string runId, CancellationToken)` → `GcRunSummary`
- `TopologyBuilder` additions (idempotent if prior phases already added some): `WithRetentionPolicy(int? nasKeepLastN, int? nodeLocalKeepLastN, double? masterCacheMaxGB, int? masterCacheWatermarkPercent, int? minCacheAgeMinutes, TimeSpan? trashRetention)`; `WithGcSchedule(string scheduledTime, string scope, bool enabled)`; `WithGcEnabled(bool)`
- `GcConfigurations` static extension class: `WithAggressiveTestRetention(TopologyBuilder)` sets `nasKeepLastN: 2`, `nodeLocalKeepLastN: 1`, `masterCacheMaxGB: 0.05`, `masterCacheWatermarkPercent: 80`, `minCacheAgeMinutes: 0`, `trashRetention: 1 minute`; `WithGcDisabled(TopologyBuilder)` calls `WithGcEnabled(false)`; `WithFastTestGcSchedule(TopologyBuilder)` sets a schedule that fires at every test-clock minute boundary with `scope: "All"`
- `MultiVersionSetup` static class: `PublishMultipleVersionsAsync(TestCluster, string bundleId, IReadOnlyList<string> versions, BundleScopeSpec?)` → `IReadOnlyList<PreparedBundle>`; `DeployAllToFleetAsync(TestCluster, IReadOnlyList<PreparedBundle>, TimeSpan?)` — deploys each version sequentially, awaits `Active` state before deploying next
- Diagnostic bundle `gc` section deserialised: `GcDiagnosticBundle` record with `Schedule`, `CurrentRun`, `RecentRuns[]`, `LastTickAt`, `DeferredFor`
- Failure-capture hook: on test failure, writes `gc-state.json` to `{TestRoot}/_artifacts/{testName}-{ts}/` containing full `GcDiagnosticBundle` at failure time
- `GcRunObserver`: subscribes to `GET /api/gc/runs/{runId}` polling; records phase transitions (`nas`, `masterCache`, `agents`) and timestamps; used to assert sequential execution order
- `NasTrashAssertions` static class: `AssertVersionInTrashAsync(TestCluster, bundleId, version)`, `AssertVersionNotInTrashAsync(TestCluster, bundleId, version)`, `AssertNasTrashEmptyAsync(TestCluster)`
- `CacheEvictionHelpers` static class: `SimulateCacheCorruptionAsync(TestCluster, bundleId, version)` (overwrites a byte in the cached file); `AssertFreshFillAfterEvictionAsync(TestCluster, bundleId, version, agentId)`

**Success Conditions:**
- `TestMasterClient.PreviewGcAsync(new GcPreviewRequest("All"))` returns a non-null `GcPreview` with non-null `PreviewId` and `GeneratedAt` within ±5 s of real clock
- `TestMasterClient.GetGcHistoryAsync()` returns `IReadOnlyList<GcRunSummary>` with no exception on empty history (returns empty list, not null)
- `WithAggressiveTestRetention()` applied to any `TopologyBuilder`: resulting site config contains `nas.keepLastN: 2`, `nodeLocal.keepLastN: 1`, `masterCache.maxCacheGB: 0.05`, `minCacheAgeMinutes: 0`, `trashRetentionHours` equivalent to 1 minute
- `MultiVersionSetup.PublishMultipleVersionsAsync(cluster, "Cfg-A", ["v1","v2","v3"])`: NAS directory listing for `Cfg-A` shows all three version directories; each version's `published.json` readable; returns 3 `PreparedBundle` records with correct `BundleId` and `Version`
- `MultiVersionSetup.DeployAllToFleetAsync(cluster, versions)`: after call, all agents report `Active` on the last version in the list; earlier versions exist in agent `versions/` directory
- On test failure with `GcScheduler` configured: `_artifacts/{testName}/gc-state.json` present; JSON parses to `GcDiagnosticBundle`; `schedule.scheduledTime` matches the configured value
- `WithFastTestGcSchedule()`: applying to `Minimal` topology and advancing time by 90 seconds causes at least one scheduled GC run to appear in history
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs

---

### SYN-P11-011: Phase 11 Integration Tests
**Goal:** Implement the complete Phase 11 integration test suite covering all scenario tables from phase11_test_design.md §6–§7: dry-run preview correctness per scope, run-mode atomic execution and preview-matching, ActiveReads protection, retention policy correctness across all three scopes, trash retention lifecycle, scheduled GC triggers, bidirectional mutual exclusion with fleet sync, master crash mid-GC, ChunkState cleanup, `_staging` orphan cleanup, and verification that GC never touches recordings. Every test method carries `[Trait("Phase", "11")]`.

**Design Reference:** phase11_design.md §1.3 (definition of done), §2.2 (idempotency), §2.3 (atomic execution), §2.5 (mutual exclusion with fleet sync), §7.6 (restart mid-run resume)

**Test Design Reference:** phase11_test_design.md §6.1 (dry-run preview), §6.2 (run-mode atomic execution), §6.3 (ActiveReads protection), §6.4 (retention policy correctness), §6.5 (trash retention), §6.6 (scheduled GC triggers), §6.7 (mutual exclusion), §6.8 (master crash mid-GC), §6.9 (ChunkState cleanup), §6.10 (GC does not touch recordings), §7.1–§7.6 (all assertion pattern implementations)

**Deliverables:**
All test methods in `SyncSystem.Tests/Phase11/` with `[Trait("Phase", "11")]` on every `[Fact]`:

**Preview correctness (§6.1):**
- `Gc_Preview_NasScope_ListsCorrectEvictions`: `Minimal` + 5 versions, `keepLastN=3`; preview.Nas lists v1 and v2; v3/v4/v5 absent
- `Gc_Preview_NodeLocalScope_ListsCorrectEvictions`: `Minimal` + deploy 3 versions, `nodeLocalKeepLastN=1`; preview.NodeLocal lists v1 and v2 for SIM-01; v3 absent (Active)
- `Gc_Preview_MasterCacheScope_ListsOldestEntries`: cache with entries exceeding watermark; preview.MasterCache lists oldest entries first
- `Gc_Preview_IsIdempotent`: call preview twice; identical `grandTotalBytes` and identical entry lists
- `Gc_Preview_DoesNotModifyState` (§7.1): NAS, cache, and agent version lists unchanged after preview calls
- `Gc_Preview_ScopeFilter_NasOnly`: `scope=Nas`; `nodeLocal == null`, `masterCache == null`, `nas != null`
- `Gc_Preview_NoEligibleEvictions`: recently-deployed cluster; all lists empty; `grandTotalBytes == 0`

**Run-mode atomic execution (§6.2):**
- `Gc_Run_NasRetention_EvictsExcessVersions` (§7.2): run with valid `previewId`; v1/v2 in NAS `_trash/`; v3/v4/v5 on NAS; `latest.json` unchanged
- `Gc_Run_NodeLocal_PreservesActiveVersion` (§7.3): run node-local GC; only Active version remains in `versions/`; `BundleState` unchanged
- `Gc_Run_MasterCache_EvictsPerPlan`: run master cache GC; evicted entries in `_trash/`; coordinator reflects `NotCached`
- `Gc_Run_WithPreviewId_MatchesPlanExactly`: every entry in preview maps exactly to an eviction in run — no extra evictions, no missing evictions (byte-for-byte plan agreement)
- `Gc_Run_StalePreviewId_Returns409`: publish 2 versions between preview and run; `409 Conflict`, `error: "PreviewStale"`
- `Gc_Run_WithoutPreviewId_Succeeds`: run without `previewId`; re-evaluates and executes immediately
- `Gc_Run_ConcurrentRun_Returns409`: start run; immediately start second run; second gets `409` with existing `intentId`

**ActiveReads protection (§6.3):**
- `Gc_MasterCache_ActiveReadsProtected` (§7.4): cache entry with `ActiveReads > 0` during GC; entry NOT evicted; GC selects different candidate
- `Gc_MasterCache_MultipleActiveReads_AllSkipped`: multiple entries with `ActiveReads > 0`; all skipped; GC may evict less than preview computed (preview computed at different moment)

**Retention policy correctness (§6.4):**
- `Gc_Retention_Nas_KeepLastN`: 7 versions, `keepLastN=5`; v1/v2 evicted; v3–v7 retained
- `Gc_Retention_NodeLocal_KeepLastN`: agent has 5 versions, v5 Active; `keepLastN=2`; v1/v2/v3 evicted; v4 retained (within keepLastN); v5 retained (Active)
- `Gc_Retention_RequiredForSession_ExtraRetention`: `requiredForSession=true`, `keepLastN=3`, 7 versions; v1–v3 evicted; v4–v7 retained
- `Gc_Retention_ActiveVersion_AlwaysRetained`: 10 versions, v2 Active, `keepLastN=1`; v2 never evicted; only v1 potentially retained by keepLastN rule; all others evicted

**Safety floor (§6.4 — Active-version protection explicitly):**
- `Gc_SafetyFloor_ReadyToActivate_Blocks_NasEviction`: agent in `ReadyToActivate` on vX; vX absent from NAS preview and run eviction lists even when outside `keepLastN`
- `Gc_SafetyFloor_AllNonTerminalStates_Protect`: agent cycles through each non-terminal state on version vX; GC plan contains no eviction for vX in any state
- `Gc_SafetyFloor_PendingIntent_Protects_NasVersion`: version referenced by a `Pending` Deploy intent; excluded from NAS GC plan

**Trash retention (§6.5):**
- `Gc_Trash_RetentionPeriod_TrashClearedAfterTime`: GC moves versions to trash; `AdvanceTimeAsync` past `TrashRetentionHours`; trash directories permanently deleted on next sweep
- `Gc_Trash_InspectableWithinRetention`: trash entries present and readable before retention expires

**Scheduled GC triggers (§6.6):**
- `Gc_Scheduled_TriggersAtScheduledTime` (§7.5): `WithFastTestGcSchedule`; advance time; history shows `triggeredBy: "Schedule"`, `status: "Complete"`
- `Gc_Scheduled_ScopeRespected`: schedule with `scope=Nas`; only NAS evictions; nodeLocal and masterCache untouched
- `Gc_Scheduled_Disabled_NoRuns`: `WithGcEnabled(false)`; advance time; history empty
- `Gc_Scheduled_MultipleDays_MultiplRunsInHistory`: advance time through 3 daily schedule triggers; history shows 3 `Schedule` runs

**Mutual exclusion (§6.7):**
- `Gc_DefersDuringFleetSyncWindow` (§7.6): GC scheduled while fleet sync active; `deferredFor.reason: "FleetSyncActive"`; GC runs after window ends
- `Gc_FleetSync_DefersDuringGcRun`: GC executing when fleet sync window opens; fleet sync `deferredFor.activeGc` populated; resumes after GC completes
- `Gc_IndependentDeploys_NotBlocked`: Phase 3 `Independent`-policy deploy in flight; GC runs normally alongside it

**Master crash mid-GC (§6.8):**
- `Gc_Crash_DuringNasPhase_ResumesConsistently`: master killed after partial NAS evictions; after restart, GC resumes; final state consistent — no half-present version directories
- `Gc_Crash_DuringMasterCachePhase_CoordinatorRebuilds`: master killed mid-cache eviction; after restart, coordinator rebuilt from on-disk state; cache state matches filesystem reality
- `Gc_Crash_DuringAgentsPhase_MasterReissuesCommands`: master killed mid-agent-dispatch; after restart, master re-issues GC commands to uncontacted agents; all agents report complete

**ChunkState cleanup (§6.9):**
- `Gc_NodeLocal_ChunkStateRows_PrunedWithVersion`: evict chunked-bundle version; `ChunkState` rows for that version gone; rows for retained version intact
- `Gc_NodeLocal_ChunkState_MultipleVersions_PrunedAtomically`: multiple versions evicted; all `ChunkState` rows cleaned; verified via direct DB query

**Staging orphan cleanup:**
- `Gc_Staging_OrphanWithNoIntent_Cleaned`: `_staging` directory with no matching intent older than threshold; cleaned on GC run
- `Gc_Staging_OrphanWithActiveIntent_Protected`: `_staging` directory with `Executing` intent; untouched
- `Gc_Staging_CompletedIntent_Cleaned`: `_staging` directory with `Complete` intent older than threshold; cleaned

**GC does not touch recordings (§6.10):**
- `Gc_AllScope_DoesNotTouchRecordingsNas`: recordings on NAS (`{NasRoot}/recordings/`) unchanged before and after All-scope GC
- `Gc_AllScope_DoesNotTouchAgentRecordingCache`: agent `recordings-cache/` directory unchanged after All-scope GC (Phase 8's own LRU manages it)

**Workflow tests (§1.3 definition of done):**
- `Gc_Workflow_PreviewThenRun_OperatorFlow`: publish excess versions; call preview; inspect report; call run with `previewId`; verify all expected evictions occurred; no unexpected evictions
- `Gc_Workflow_ScheduledDailyAt0600_FiresAndCleans`: configure schedule at `06:00`; advance from `05:59` to `06:01`; GC fires; history entry with `startedAt` close to `06:00`
- `Gc_Workflow_CorruptedCacheEntry_EvictAndRefill`: simulate cache corruption; call `POST /api/cache/evict`; deploy same version to new agent; fresh fill succeeds; agent reaches `Active`

**CI/CD:**
- `.github/workflows/phase11-tests.yml`: runs `.\scripts\run-tests.ps1 -Phase 1-11` on `windows-latest`; 50-minute timeout; pre-job stray-process kill for `dotnet`/`syncpub`/`SyncMaster`/`SyncAgent`/`FakeApp`; uploads `*.trx` and failure artifacts (`gc-state.json`, `fleet-sync-state.json`, `diagnostic-bundle.json`) on failure

**Success Conditions:**
- Every scenario row in phase11_test_design.md §6.1–§6.10 has at least one corresponding `[Fact]` method in `SyncSystem.Tests/Phase11/`
- `Gc_Run_WithPreviewId_MatchesPlanExactly`: for every `(bundleId, version)` pair in `preview.Nas.Evictions`, the pair is found in NAS `_trash/` after the run; for every pair in `preview.NodeLocal.Agents[].Evictions`, the agent's `versions/{bundleId}/{version}/` directory is absent; no evictions occur that were not listed in the preview — byte-for-byte plan agreement between preview and run
- `Gc_SafetyFloor_ReadyToActivate_Blocks_NasEviction` and `Gc_Retention_ActiveVersion_AlwaysRetained`: Active version is never present in any eviction list in any test run, verified across all 10 consecutive runs — this invariant is non-negotiable
- `Gc_Preview_IsIdempotent`: calling preview N times returns identical `grandTotalBytes` and identical `(bundleId, version)` pairs in all eviction lists
- `Gc_Crash_DuringNasPhase_ResumesConsistently`: after master restart, `GET /api/gc/runs/{runId}` reaches `status: "Complete"` within 30 seconds; `GetNasVersions` shows only retained versions; no version directory contains partial content
- `Gc_DefersDuringFleetSyncWindow`: `GET /api/gc/status.deferredFor.reason == "FleetSyncActive"` while window is active; GC run appears in history within 10 seconds of fleet sync window ending
- `Gc_AllScope_DoesNotTouchRecordingsNas`: recording directory listing byte-identical before and after GC across 10 consecutive runs of this test
- `dotnet test --filter Phase=11` selects all Phase 11 tests and zero tests from Phases 1–10
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs
- Full suite regression: `dotnet test` (all phases) exits 0 — the complete system with GC enabled does not break any earlier phase's tests

---

### SYN-P11-012: Operator UI Maintenance Tab
**Goal:** Extend the master's operator monitoring page with a Maintenance tab hosting the Garbage Collection control panel: dry-run preview with per-scope byte counts, run confirmation workflow with live progress, scheduled GC status, and manual cache eviction control.

**Design Reference:** phase11_design.md §10 (Maintenance tab: GC preview/run UI, per-scope progress, scheduled GC status, manual eviction control, implementation step in design sequence), §5.2 (`POST /api/gc/preview` response shape used for rendering the preview breakdown), §6.2 (`GET /api/gc/runs/{id}` progress shape for live progress polling)

**Test Design Reference:** phase11_test_design.md §5.1 (UI additions: Maintenance tab present in `GET /`; `gcPanel` section; test validates preview byte counts are rendered in page body after calling `POST /api/gc/preview`)

**Deliverables:**
- `wwwroot/index.html` updated: "Maintenance" tab added to the navigation bar; tab content hidden until clicked.
- GC Preview section: "Run Preview" button issues `POST /api/gc/preview`; on success renders three scope rows (Agent-local, Master cache, NAS) with version counts and estimated bytes to free, plus a grand total.
- Execute GC section: "Execute GC" button (disabled until a successful preview): issues `POST /api/gc/run` with the `previewId`; disables button and shows progress area.
- GC run progress: polls `GET /api/gc/runs/{id}` every 2 s while `status != "Complete"/"Failed"/"Cancelled"`; renders per-scope status labels and per-agent pruning progress.
- Cancel GC button: visible while run is active; issues `DELETE /api/gc/runs/{id}` with confirmation.
- Scheduled GC status: reads `GET /api/gc/status`; displays next scheduled run time (or "Not scheduled") and last run summary.
- Manual cache eviction: `bundleId` + `version` input fields; "Evict" button issues `POST /api/cache/evict`; shows green "Evicted" badge on 204 or inline error on 404/409.

**Success Conditions:**
- `GET /` HTML contains a Maintenance tab link and its content section (may be hidden; element must exist in DOM).
- After `POST /api/gc/preview` succeeds, the panel renders all three scope rows with byte counts from the response.
- "Execute GC" button is disabled before a successful preview and enabled after one.
- While a GC run is in progress, the panel updates per-scope status at least twice before `Complete`.
- Scheduled GC section shows "Not scheduled" when no `gcSchedule` is in site config; shows next-run time when configured.
- Manual eviction: valid `bundleId`/`version` → green "Evicted" badge; unknown pair → inline HTTP 404 error.
- All Phase 11 integration tests pass: `dotnet test --filter Phase=11` exits 0 across 10 consecutive runs.
