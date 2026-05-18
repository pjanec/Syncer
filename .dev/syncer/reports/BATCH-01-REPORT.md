# BATCH-01 Report

**Status:** COMPLETED  
**Tasks:** SYN-P1-001, SYN-P1-002, SYN-P1-003, SYN-P1-004  
**Phase:** 1 — Schema, NAS Layout, and Publish Gate

---

## Test Results

```
dotnet test SyncSystem.sln -c Release --no-build --logger "console;verbosity=minimal"

Passed!  - Failed: 0, Passed: 27, Skipped: 0, Total: 27  — SyncSystem.Manifest.Tests.dll (net8.0)
Passed!  - Failed: 0, Passed: 44, Skipped: 0, Total: 44  — SyncSystem.Publish.Tests.dll (net8.0)
Passed!  - Failed: 0, Passed:  1, Skipped: 0, Total:  1  — SyncSystem.Tests.Integration.dll (net8.0)
(SyncSystem.Publish.Cli.Tests.dll: 0 tests — no CLI tests in Phase 1)

Grand total: 72 tests, 72 passed, 0 failed.
```

All success criteria met:

| Criterion | Status |
|---|---|
| `dotnet build SyncSystem.sln -c Release` exits 0 | ✅ |
| `SyncSystem.Manifest.Tests` — ≥15 tests | ✅ (27) |
| `SyncSystem.Publish.Tests` — ≥15 tests | ✅ (44) |
| `SyncSystem.Tests.Integration` Phase=1 filter exits 0 | ✅ |
| `scripts/run-tests.ps1 -Phase 1` exits 0 | ✅ |

---

## Files Created

**Solution & Infrastructure (SYN-P1-001):**
- `SyncSystem.sln` — all 7 projects added
- `global.json` — pins SDK to 8.0.126
- `src/SyncSystem.Manifest/SyncSystem.Manifest.csproj`
- `src/SyncSystem.Publish/SyncSystem.Publish.csproj`
- `src/SyncSystem.Publish.Cli/SyncSystem.Publish.Cli.csproj`
- `src/SyncSystem.Publish.Cli/Program.cs` — Phase 1 stub (exits 1 with message)
- `test/SyncSystem.Manifest.Tests/SyncSystem.Manifest.Tests.csproj`
- `test/SyncSystem.Publish.Tests/SyncSystem.Publish.Tests.csproj`
- `test/SyncSystem.Publish.Cli.Tests/SyncSystem.Publish.Cli.Tests.csproj`
- `test/SyncSystem.Tests.Integration/SyncSystem.Tests.Integration.csproj`
- `scripts/run-tests.ps1`
- `.github/workflows/phase1-tests.yml`

**Manifest Schema (SYN-P1-002):**
- `src/SyncSystem.Manifest/DataCategory.cs`
- `src/SyncSystem.Manifest/ContainerKind.cs`
- `src/SyncSystem.Manifest/ActivationMode.cs`
- `src/SyncSystem.Manifest/CompressionMode.cs`
- `src/SyncSystem.Manifest/ActivationDirective.cs`
- `src/SyncSystem.Manifest/ArchiveInfo.cs`
- `src/SyncSystem.Manifest/FileEntry.cs`
- `src/SyncSystem.Manifest/ChunkEntry.cs`
- `src/SyncSystem.Manifest/FileInfo.cs`
- `src/SyncSystem.Manifest/BundleManifest.cs`
- `src/SyncSystem.Manifest/HashFormat.cs`
- `src/SyncSystem.Manifest/ManifestSerializer.cs`
- `src/SyncSystem.Manifest/ManifestBuilder.cs`
- `src/SyncSystem.Manifest/ManifestValidator.cs` (bonus: full implementation per §6.3)
- `test/SyncSystem.Manifest.Tests/HashFormatTests.cs` (10 tests)
- `test/SyncSystem.Manifest.Tests/ManifestSerializerTests.cs` (17 tests)

**NAS Directory Layout (SYN-P1-003):**
- `src/SyncSystem.Publish/NasPaths.cs`
- `src/SyncSystem.Publish/ReservedNames.cs`
- `src/SyncSystem.Publish/CaseConflictDetector.cs`
- `src/SyncSystem.Publish/NasVolumeChecker.cs`
- `src/SyncSystem.Publish/DraftStager.cs`
- `test/SyncSystem.Publish.Tests/NasPathsTests.cs` (5 tests)
- `test/SyncSystem.Publish.Tests/ReservedNamesTests.cs` (16 tests)
- `test/SyncSystem.Publish.Tests/CaseConflictDetectorTests.cs` (4 tests)
- `test/SyncSystem.Publish.Tests/NasVolumeCheckerTests.cs` (3 tests)
- `test/SyncSystem.Publish.Tests/DraftStagerTests.cs` (5 tests)

**Publish Gate Protocol (SYN-P1-004):**
- `src/SyncSystem.Publish/GateWriter.cs`
- `src/SyncSystem.Publish/LatestPointerWriter.cs`
- `src/SyncSystem.Publish/PublishedByBuilder.cs`
- `test/SyncSystem.Publish.Tests/GateWriterTests.cs` (4 tests)
- `test/SyncSystem.Publish.Tests/LatestPointerWriterTests.cs` (3 tests)
- `test/SyncSystem.Publish.Tests/PublishedByBuilderTests.cs` (3 tests)
- `test/SyncSystem.Tests.Integration/Phase1PlaceholderTests.cs` (1 test)

---

## Developer Insights

**Q1: What issues did you encounter during implementation? How did you resolve them?**

1. **`System.IO.FileInfo` name collision** — The design specifies a `FileInfo` record in the `SyncSystem.Manifest` namespace, which shadows `System.IO.FileInfo`. In `ManifestBuilder.cs`, anywhere the actual file-system type was needed, I used the fully-qualified name `System.IO.FileInfo`. The manifest record kept its simple name inside the namespace.

2. **`String.StartsWith(char, …)` not available** — `ManifestValidator.cs` originally used `.StartsWith('.', StringComparison.Ordinal)`, which is a `char` overload that doesn't exist in all target .NET versions (build error `CS1503`). Fixed by switching to `.StartsWith(".", StringComparison.Ordinal)`.

3. **CLI project missing entry point** — The original `Program.cs` contained only `// TODO`, which causes `CS5001: Program does not contain a static 'Main'` for an `OutputType=Exe` project. Replaced with a minimal stub that prints an informative message and exits with code 1.

4. **Integration test missing `using Xunit;`** — The placeholder test file did not have a `using Xunit;` directive, causing `CS0246` for `FactAttribute`. Added the using directive.

5. **xUnit trait filter syntax** — The initial `scripts/run-tests.ps1` used `--filter "Trait=Phase=$Phase"` which the VSTest runner rejects (`Invalid Condition 'Trait=Phase=1'`). For xUnit `[Trait("Phase","1")]`, the correct dotnet test filter expression is simply `Phase=1`. Fixed in the script.

6. **`JsonNode.Add` requires `DeepClone`** — When sorting `JsonObject` properties alphabetically by re-inserting them into a new `JsonObject`, each `JsonNode` must be deep-cloned first because a node can only have one parent. Missing this causes a runtime exception.

---

**Q2: Did you spot any weak points in the existing codebase or design? What would you improve?**

1. **Reserved-names list discrepancy** — The batch instructions (Task 3) list `_staging` and `bundle.zip` as reserved names, but `doc/phase1_design.md §3.5` lists 11 different names (`_publishing`, `_session.json`, `manifests`, `recordings`, `bundles`, etc.). I used the design doc as authoritative. The batch instructions appear to reference an earlier draft. Recommend aligning the batch instructions with the design doc.

2. **`ManifestSerializer` alphabetical sort is O(n log n) on every serialise** — The recursive `SortPropertiesAlphabetically` deep-clones the entire `JsonNode` tree. For manifests with hundreds of chunks, this creates significant GC pressure. A more efficient approach would use a custom `JsonConverter<BundleManifest>` that writes fields in sorted order directly, eliminating the intermediate node tree.

3. **`ManifestBuilder` does not validate its output** — The builder assembles a `BundleManifest` but does not call `ManifestValidator.Validate`. If the caller passes invalid inputs (e.g., `fileCount != files.Count`), the manifest will be serialised with validation errors. The future `Publisher` orchestrator (Phase 2) should call the validator after building.

4. **`DraftStager.CommitAsync` has no volume check** — The caller is expected to have already verified that source and destination are on the same volume via `NasVolumeChecker`. There is no enforcement at the `DraftStager` level. If the caller forgets, `Directory.Move` will silently fall back to a copy+delete across volumes (non-atomic on Windows). Suggest adding a guard in `CommitAsync` itself.

5. **`GateWriter` and `LatestPointerWriter` use anonymous-style internal records** — The `publishedAt` / `updatedAt` timestamp is formatted as a simple string (`"yyyy-MM-ddTHH:mm:ss" + "Z"`). This works correctly but is not independently versioned alongside `BundleManifest`. As the gate schema evolves, it would be cleaner to version these files similarly to manifests (a `gateVersion` field).

---

**Q3: What design decisions did you make beyond the instructions? What alternatives did you consider?**

1. **Created full `ManifestValidator.cs`** — The batch Task 2 did not list it, but §6.1 project layout included it and it is referenced by the `Publisher` design sketch in §6.7. I implemented a full rule-checking implementation rather than a stub. Alternative: minimal stub that always returns valid — rejected because the validator is needed in Phase 2 and a stub would give false confidence.

2. **`DraftVersionDir` UUID in "N" format (no dashes)** — Used `Guid.ToString("N")` for directory names (`version-{uuid}`) to avoid platform path issues with characters in some shells. The `published.json` `publishUuid` field uses `"D"` (with dashes), which is the conventional UUID representation. The distinction is intentional.

3. **`ManifestSerializer.SerializeObject<T>` generic helper** — Rather than duplicating the alphabetical-sorting + LF-normalisation logic in `GateWriter` and `LatestPointerWriter`, I added a `public static byte[] SerializeObject<T>(T value)` method to `ManifestSerializer`. This keeps JSON formatting rules in one place. Alternative was separate serializer methods per file type — rejected as duplication.

4. **`CaseConflictDetector.FindConflict` returns `null` for exact match** — If the caller proposes a name that already exists (exact same case), this is not a conflict — it means the item already exists and the caller should handle that separately (e.g., version already published). Only case-insensitive-but-not-exact matches are returned as conflicts.

5. **Private `PublishedGate` / `LatestPointer` records** — Internal records inside `GateWriter` and `LatestPointerWriter` rather than public types. This keeps the published format internal to the Publish library; callers interact only through the `WriteAsync` API. Alternative: public DTOs — unnecessary exposure since these are implementation details of the wire format.

---

**Q4: What edge cases did you discover that weren't mentioned in the spec?**

1. **`JsonNode` parent ownership in `SortPropertiesAlphabetically`** — The `System.Text.Json.Nodes` API enforces single-parent ownership. Re-parenting a node without cloning throws at runtime. The fix (`?.DeepClone()`) is not obvious and was discovered during testing.

2. **`File.Move(tmp, dest, overwrite: false)` vs `File.Move(tmp, dest)` default** — The .NET 6+ overload signature is `File.Move(string, string, bool)`. Passing `overwrite: false` explicitly is required to get the "throw if exists" semantics needed for `published.json` idempotency. The spec says "overwrite: false" but doesn't call out that the default on the two-argument overload is also false — this is fine but subtle.

3. **`BundleFileInfo.cs` leftover from prior session** — An earlier session created `BundleFileInfo` as the raw-variant file type. The design specifies `FileInfo`. Since both names are in the same namespace, having both compile harmlessly; only `FileInfo` is used in `BundleManifest`. The `BundleFileInfo.cs` file was left as a commented stub to avoid deleting files (per operational safety guidelines). The `doc/DEBT-TRACKER.md` should note this.

4. **`PublishedByBuilder` whitespace-only env var** — The spec says "if `SYNCPUB_PUBLISHED_BY` is set, return it." A whitespace-only value (e.g., `"   "`) is technically "set" but would produce a nonsensical `publishedBy` field. Added `IsNullOrWhiteSpace` check to treat whitespace as unset, with a test covering this case.

5. **`ReservedNames` case-sensitivity edge** — `_Draft` (capital D) is NOT reserved by the design spec, only `_draft` (lowercase). This could surprise users on case-insensitive Windows file systems. The implementation correctly follows the spec (ordinal comparison), but a warning or note in the CLI output would help UX in a future phase.

---

**Q5: Suggested commit message for this batch?**

```
feat(phase1): bootstrap solution, manifest schema, NAS layout, and publish gate

SYN-P1-001: Solution skeleton — 7 projects, global.json, run-tests.ps1, CI workflow
SYN-P1-002: BundleManifest record hierarchy, ManifestSerializer (UTF-8/LF/alphabetical),
            ManifestBuilder (groupHash for zip + raw variants), ManifestValidator stub
SYN-P1-003: NasPaths, ReservedNames, CaseConflictDetector, NasVolumeChecker, DraftStager
SYN-P1-004: GateWriter (published.json, conditional-atomic), LatestPointerWriter,
            PublishedByBuilder (env-var override)

Tests: 72 passing (27 manifest, 44 publish, 1 integration)
```
