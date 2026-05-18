# BATCH-01: Phase 1 Foundation — Solution Bootstrap, Manifest Schema, NAS Layout, Publish Gate

**Batch Number:** BATCH-01  
**Tasks:** SYN-P1-001, SYN-P1-002, SYN-P1-003, SYN-P1-004  
**Phase:** Phase 1 — Schema, NAS Layout, and Publish Gate  
**Estimated Effort:** 16–20 hours  
**Priority:** HIGH  
**Dependencies:** None (this is the first batch)

---

## 📋 Onboarding & Workflow

### Developer Instructions

This batch bootstraps the entire solution from zero. You will create the .NET solution, all project skeletons, the bundle manifest schema, the NAS directory layout abstraction, and the publish gate protocol. No existing code exists yet — you are building from scratch.

### Required Reading (IN ORDER)

1. **Developer Workflow Guide:** `.guides/DEV-GUIDE.md`
2. **Code Standards:** `.guides/CODE-STANDARDS.md`
3. **Architecture Overview:** `doc/sync_system_architecture_v2.md`
4. **Phase 1 Design:** `doc/phase1_design.md` — READ IN FULL before writing any code
5. **Phase 1 Test Design:** `doc/phase1_test_design.md` — §2.2, §2.4, §2.5 for NAS/gate layout
6. **Task Definitions:** `doc/TASK-DETAIL.md` — see SYN-P1-001, SYN-P1-002, SYN-P1-003, SYN-P1-004

### Source Code Location

- **Primary Work Area:** `src/` (all production code)
- **Test Projects:** `test/` (all test code)
- **Solution File:** `SyncSystem.sln` (root of workspace)
- **Scripts:** `scripts/` (build and test scripts)

### Report Submission

**When done, submit your report to:**  
`.dev/syncer/reports/BATCH-01-REPORT.md`

**If you have questions, create:**  
`.dev/syncer/questions/BATCH-01-QUESTIONS.md`

---

## 🔄 MANDATORY WORKFLOW: Test-Driven Task Progression

**CRITICAL: You MUST complete tasks in sequence with passing tests:**

1. **Task 1 (SYN-P1-001):** Implement → Write stubs → **`dotnet build` exits 0** ✅
2. **Task 2 (SYN-P1-002):** Implement manifest schema → Write unit tests → **ALL tests pass** ✅
3. **Task 3 (SYN-P1-003):** Implement NAS layout → Write unit tests → **ALL tests pass** ✅
4. **Task 4 (SYN-P1-004):** Implement publish gate → Write unit tests → **ALL tests pass** ✅

**DO NOT** move to the next task until:
- ✅ Current task implementation complete
- ✅ Current task tests written  
- ✅ **ALL tests passing** (including all previous task tests)

**DO NOT** stop to ask if it's obvious what to do. Run tests, fix failures, iterate until green. Submit the report only when everything passes.

---

## Context

Phase 1 delivers the static, offline side of the system — what lives on the NAS and how it gets there. This batch establishes the core data models, path abstraction, and atomicity guarantees that all subsequent phases depend on. Nothing else can be built until these foundations exist.

**Related Tasks:**
- [SYN-P1-001](../../../doc/TASK-DETAIL.md#syn-p1-001-solution-and-project-bootstrap) — Solution skeleton and CI infrastructure
- [SYN-P1-002](../../../doc/TASK-DETAIL.md#syn-p1-002-bundle-manifest-schema) — Manifest record types, serialization, groupHash
- [SYN-P1-003](../../../doc/TASK-DETAIL.md#syn-p1-003-nas-directory-layout) — NAS path model, reserved names, atomicity
- [SYN-P1-004](../../../doc/TASK-DETAIL.md#syn-p1-004-publish-gate-protocol) — published.json and latest.json writers

---

## 🎯 Batch Objectives

1. A compilable, warning-free .NET solution with all Phase 1 project stubs
2. Complete `BundleManifest` record hierarchy with serialization and `groupHash` computation
3. `NasPaths` helper, reserved-name enforcement, case-conflict detection, and `_draft/` staging
4. `GateWriter` with atomic `published.json` and `latest.json` writers
5. Unit tests in `SyncSystem.Manifest.Tests` and `SyncSystem.Publish.Tests` covering all above

---

## ✅ Tasks

### Task 1: Solution and Project Bootstrap (SYN-P1-001)

**Task Definition:** See [TASK-DETAIL.md §SYN-P1-001](../../../doc/TASK-DETAIL.md#syn-p1-001-solution-and-project-bootstrap)  
**Design Reference:** `doc/phase1_design.md` §6.1 (project layout)  
**Test Design Reference:** `doc/phase1_test_design.md` §1.1 items 1 and 7

**What to create:**
- `SyncSystem.sln` with all projects listed in `doc/phase1_design.md §6.1`
- `src/SyncSystem.Manifest/SyncSystem.Manifest.csproj` (class library, net8.0)
- `src/SyncSystem.Publish/SyncSystem.Publish.csproj` (class library, net8.0)
- `src/SyncSystem.Publish.Cli/SyncSystem.Publish.Cli.csproj` (executable, net8.0, OutputType=Exe)
- `test/SyncSystem.Manifest.Tests/SyncSystem.Manifest.Tests.csproj` (xUnit, net8.0)
- `test/SyncSystem.Publish.Tests/SyncSystem.Publish.Tests.csproj` (xUnit, net8.0)
- `test/SyncSystem.Publish.Cli.Tests/SyncSystem.Publish.Cli.Tests.csproj` (xUnit, net8.0)
- `test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj` (xUnit, net8.0)
- `scripts/run-tests.ps1` per `doc/phase1_test_design.md §9.1` with `-Phase`, `-NoBuild`, `-KeepArtifacts`, `-Configuration` parameters
- `.github/workflows/phase1-tests.yml` per `doc/phase1_test_design.md §9.3`

**Requirements:**
- All projects target `net8.0`
- `SyncSystem.Publish` references `SyncSystem.Manifest`
- `SyncSystem.Publish.Cli` references `SyncSystem.Publish`
- All test projects reference the corresponding production project + xUnit packages
- `SyncSystem.Tests.Integration` references all production projects
- Empty `Program.cs` in `SyncSystem.Publish.Cli` (just `// TODO`)
- `global.json` pinning `sdk.version` to `8.0.*` or leave absent
- Nullable reference types enabled in all projects (`<Nullable>enable</Nullable>`)
- Warnings as errors: DO NOT enable `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` yet — Phase 1 stubs will have warnings
- `dotnet build SyncSystem.sln -c Release` must exit 0

**Success Criteria:**
- `dotnet build SyncSystem.sln -c Release` exits 0 with no errors
- `dotnet test test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj --filter "Phase=1"` exits 0 (finds zero tests, no errors)

---

### Task 2: Bundle Manifest Schema (SYN-P1-002)

**Task Definition:** See [TASK-DETAIL.md §SYN-P1-002](../../../doc/TASK-DETAIL.md#syn-p1-002-bundle-manifest-schema)  
**Design Reference:** `doc/phase1_design.md` §2 (ALL subsections §2.1 through §2.9)  
**Test Design Reference:** `doc/phase1_test_design.md` §2.3, §4.6

**Files to create (all in `src/SyncSystem.Manifest/`):**

- `BundleManifest.cs` — main record with all fields from `doc/phase1_design.md §2.1–§2.3`
- `DataCategory.cs` — enum: `RuntimeAsset`, `Config`, `Dataset`, `ChunkedHugeFile`
- `ContainerKind.cs` — enum: `Zip`, `None`
- `ActivationDirective.cs` — record with `Mode` and `TargetPath`
- `ActivationMode.cs` — enum: `AtomicDirectorySwap`, `InPlace`, `CooperativeHotSwap`
- `ArchiveInfo.cs` — record with `Name`, `Size`, `Sha256`
- `FileEntry.cs` — record with `RelativePath`, `Size`, `Hash`, `CompressionMode`
- `CompressionMode.cs` — enum: `Store`, `Deflate`
- `FileInfo.cs` — record with `Name`, `Size`
- `ChunkEntry.cs` — record with `Index`, `Offset`, `Size`, `Sha256`
- `HashFormat.cs` — static helper: `Format(byte[])`, `HexToBytes(string)`, `IsValid(string)`
- `ManifestSerializer.cs` — UTF-8, LF line endings, alphabetical property order, no BOM, uses `System.Text.Json`
- `ManifestBuilder.cs` — `BuildZipAsync(...)` and `BuildRawAsync(...)`, `ComputeMerkleRoot(IEnumerable<byte[]>)`

**Key requirements:**
- JSON property names must be camelCase (use `[JsonPropertyName(...)]` or `JsonNamingPolicy.CamelCase`)
- `ManifestSerializer` output: UTF-8, **LF line endings** (not CRLF), no BOM, alphabetical property order within each JSON object (see `doc/phase1_design.md §2.9`)
- For alphabetical property ordering, use a custom `JsonNamingPolicy` or serialize to `JsonNode` and sort properties before writing
- `groupHash` for zip variant = `archive.sha256` (copy, not recompute)
- `groupHash` for raw variant = `SHA256(concat(chunks[0].sha256_bytes || chunks[1].sha256_bytes || ...))` where chunks are sorted by `index` ascending (see `doc/phase1_design.md §2.5`)
- `HashFormat.Format` output: `"sha256:" + lowercase_hex` (64 hex chars)

**Unit tests in `test/SyncSystem.Manifest.Tests/`:**
- Serialization round-trip: zip-variant manifest → JSON → deserialize → byte-identical re-serialize
- Serialization round-trip: raw-variant manifest → JSON → deserialize → byte-identical re-serialize
- `ManifestSerializer` output uses LF (verify `\r\n` is absent)
- `ManifestSerializer` output has no BOM (first 3 bytes are NOT `0xEF 0xBB 0xBF`)
- JSON property order is alphabetical (compare sorted vs actual output)
- `groupHash` for zip == `archive.sha256` 
- `groupHash` for raw == `SHA256(concat(chunk_sha256_bytes))` (assert with known test values)
- `HashFormat.Format` produces lowercase hex prefixed with `"sha256:"`
- `HashFormat.HexToBytes` round-trips with `HashFormat.Format`
- `HashFormat.IsValid` returns false for incorrect formats

---

### Task 3: NAS Directory Layout (SYN-P1-003)

**Task Definition:** See [TASK-DETAIL.md §SYN-P1-003](../../../doc/TASK-DETAIL.md#syn-p1-003-nas-directory-layout)  
**Design Reference:** `doc/phase1_design.md` §3 (ALL subsections §3.1 through §3.8)  
**Test Design Reference:** `doc/phase1_test_design.md` §2.2, §4.2

**Files to create (all in `src/SyncSystem.Publish/`):**

- `NasPaths.cs` — static helper computing all canonical paths: `BundlesRoot`, `BundleDir`, `VersionDir`, `ManifestPath`, `PublishedJsonPath`, `LatestJsonPath`, `DraftDir`, `TrashDir`, `DraftVersionDir(nasRoot, bundleId, version, publishUuid)`
- `ReservedNames.cs` — `static readonly HashSet<string>` with exact set from `doc/phase1_design.md §3.5`; `Enforce(string name)` returning error string if reserved, null if OK
- `CaseConflictDetector.cs` — `FindConflict(string parentDir, string newName)` returning conflicting entry name or null; uses `Directory.GetFileSystemEntries` with case-insensitive comparison
- `NasVolumeChecker.cs` — `CheckSameVolume(string path1, string path2)` using `Path.GetPathRoot`; returns error if roots differ
- `DraftStager.cs` — manages `_draft/{bundleId}/{version}-{publishUuid}/` lifecycle: `CreateDraftDirAsync`, `CommitAsync(draftDir, targetDir)` (uses `Directory.Move`), `CleanupDraftAsync(draftDir)`

**Key requirements:**
- All path computations use `Path.Combine` (never string concatenation with `/`)
- `NasPaths.BundlesRoot(nasRoot)` = `Path.Combine(nasRoot, "bundles")`
- `NasPaths.DraftDir(nasRoot)` = `Path.Combine(nasRoot, "_draft")`
- `NasPaths.TrashDir(nasRoot)` = `Path.Combine(nasRoot, "_trash")`
- Reserved names (from `doc/phase1_design.md §3.5`): `_draft`, `_trash`, `_staging`, `versions`, `latest.json`, `published.json`, `manifest.json`, `bundle.zip`
- Case-conflict detection: if directory `bundles/foo` exists and caller tries to create `bundles/Foo`, reject it
- `Directory.Move` is atomic only when source and destination are on the same volume — `NasVolumeChecker` enforces this

**Unit tests in `test/SyncSystem.Publish.Tests/`:**
- `NasPaths.VersionDir` returns expected path for both local and UNC root (e.g. `\\server\share`)
- `ReservedNames.Enforce` rejects all reserved names (parameterized test with all values)
- `ReservedNames.Enforce` accepts a valid non-reserved name
- `CaseConflictDetector.FindConflict` returns conflict when `foo` exists and `Foo` is requested
- `CaseConflictDetector.FindConflict` returns null when no conflict
- `NasVolumeChecker.CheckSameVolume` detects path-root mismatch (use `Path.GetTempPath()` and a different root like `C:\` vs `D:\` or skip if same drive — use mocked paths for this test)
- `DraftStager.CommitAsync` moves draft directory to target atomically (verify target exists, draft does not)

---

### Task 4: Publish Gate Protocol (SYN-P1-004)

**Task Definition:** See [TASK-DETAIL.md §SYN-P1-004](../../../doc/TASK-DETAIL.md#syn-p1-004-publish-gate-protocol)  
**Design Reference:** `doc/phase1_design.md` §3.2, §3.3, §3.4, §4.2, §4.3, §6.6  
**Test Design Reference:** `doc/phase1_test_design.md` §2.4, §2.5, §6.2, §6.6

**Files to create (all in `src/SyncSystem.Publish/`):**

- `GateWriter.cs` — `WriteAsync(string versionDir, string bundleId, string version, string publishedBy, Guid publishUuid)`:
  1. Reads `manifest.json` from `versionDir`, computes its SHA-256
  2. Constructs `published.json` object with all fields from `doc/phase1_design.md §3.3`
  3. Serializes to `published.json.tmp` (UTF-8, LF), renames to `published.json` with `overwrite: false` (throws if already exists — version conflict)
- `LatestPointerWriter.cs` — `WriteAsync(string bundleDir, string bundleId, string version)`:
  1. Constructs `latest.json` object: `{ bundleId, latest: version, updatedAt: UtcNow }`
  2. Serializes to `latest.json.tmp`, then `File.Move(tmp, dest, overwrite: true)`
- `PublishedByBuilder.cs` — `Build()` returns `"{processName}@{hostname}"`, checks `SYNCPUB_PUBLISHED_BY` env var first (override)

**`published.json` fields** (from `doc/phase1_design.md §3.3`):
```json
{
  "bundleId": "...",
  "version": "...",
  "publishedAt": "2026-05-17T12:00:00Z",
  "publishedBy": "syncpub@MACHINE",
  "publishUuid": "...",
  "manifestSha256": "sha256:..."
}
```

**`latest.json` fields** (from `doc/phase1_design.md §3.4`):
```json
{
  "bundleId": "...",
  "latest": "v1.0",
  "updatedAt": "2026-05-17T12:00:00Z"
}
```

**Unit tests in `test/SyncSystem.Publish.Tests/`:**
- `GateWriter.WriteAsync` creates `published.json` with all required fields
- `published.json` field `manifestSha256` matches `SHA256(File.ReadAllBytes("manifest.json"))` formatted as `"sha256:..."`
- `GateWriter.WriteAsync` throws/returns error if `published.json` already exists (no overwrite)
- `LatestPointerWriter.WriteAsync` creates `latest.json` with correct `bundleId`, `latest`, and `updatedAt` 
- Calling `LatestPointerWriter.WriteAsync` twice updates `latest` to the second version
- `PublishedByBuilder.Build()` returns `"syncpub@{hostname}"` format (or respects env var override)
- `PublishedByBuilder.Build()` with `SYNCPUB_PUBLISHED_BY` env var set returns the env var value

---

## 🧪 Testing Requirements

**Minimum tests:**
- `SyncSystem.Manifest.Tests`: at least 15 unit tests
- `SyncSystem.Publish.Tests`: at least 15 unit tests

**Quality standards:**
- ❌ NOT ACCEPTABLE: Tests that only check "object is not null" or just compile
- ❌ NOT ACCEPTABLE: Tests that only check string presence (`Assert.Contains`)
- ✅ REQUIRED: Tests that verify **actual field values** (e.g., exact `groupHash` value, exact JSON property order, exact path computation result)
- ✅ REQUIRED: Tests that verify **edge cases** (reserved names, case conflicts, env var override)
- ✅ REQUIRED: Tests use real file system operations (use `Path.GetTempPath()` + unique subfolder for test isolation)
- Every test must clean up its temp directory in a `finally` block or `IDisposable` pattern

**Test naming convention:** `{ClassName}_{Scenario}_{ExpectedResult}` (e.g., `HashFormat_Format_ProducesLowercaseHexWithPrefix`)

---

## 📊 Report Requirements

Submit `.dev/syncer/reports/BATCH-01-REPORT.md` with:

```markdown
# BATCH-01 Report

**Status:** COMPLETED  
**Tasks:** SYN-P1-001, SYN-P1-002, SYN-P1-003, SYN-P1-004

## Test Results
[Paste output of: dotnet test SyncSystem.sln --no-build -c Release]

## Developer Insights

**Q1:** What issues did you encounter during implementation? How did you resolve them?

**Q2:** Did you spot any weak points in the existing codebase or design? What would you improve?

**Q3:** What design decisions did you make beyond the instructions? What alternatives did you consider?

**Q4:** What edge cases did you discover that weren't mentioned in the spec?

**Q5:** Suggested commit message for this batch?
```

---

## 🎯 Success Criteria

This batch is DONE when:
- [ ] `dotnet build SyncSystem.sln -c Release` exits 0 with no errors
- [ ] `dotnet test test/SyncSystem.Manifest.Tests/SyncSystem.Manifest.Tests.csproj` exits 0 with ≥15 passing tests
- [ ] `dotnet test test/SyncSystem.Publish.Tests/SyncSystem.Publish.Tests.csproj` exits 0 with ≥15 passing tests
- [ ] `dotnet test test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj --filter "Phase=1"` exits 0 (zero tests found is OK)
- [ ] Report submitted to `.dev/syncer/reports/BATCH-01-REPORT.md`

---

## ⚠️ Quality Standards

**❗ TEST QUALITY EXPECTATIONS**
- **NOT ACCEPTABLE:** Tests that only verify "can I create an instance"
- **NOT ACCEPTABLE:** `Assert.Contains` on JSON output without verifying actual values
- **REQUIRED:** Tests verify actual computed hash values against known expected values
- **REQUIRED:** Tests verify exact file system paths produced by `NasPaths`
- **REQUIRED:** Atomicity tests use real file system operations, not mocks

**❗ CODE QUALITY EXPECTATIONS**
- No magic numbers — all constants named (e.g., `ManifestVersion = 1`)
- Alphabetical JSON property ordering must be verified by test, not assumed
- All public APIs have XML doc comments
- No compiler warnings

---

## 📚 Reference Materials

- **Task Definitions:** `doc/TASK-DETAIL.md` — SYN-P1-001 through SYN-P1-004
- **Phase 1 Design:** `doc/phase1_design.md` — Full design specification
- **Phase 1 Test Design:** `doc/phase1_test_design.md` — Test patterns and requirements
- **Architecture:** `doc/sync_system_architecture_v2.md`
- **Code Standards:** `.guides/CODE-STANDARDS.md`
