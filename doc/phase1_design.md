# Phase 1 Detailed Design
## Schema, NAS Layout, and Publish Gate

*Companion to Architecture Design Document Revision 2 and API Specification*
*Targets `Phase 1` from §21 of the architecture doc*
*C# / .NET 8 · Windows · May 2026*

---

## 1. Phase Scope

### 1.1 In Scope

Phase 1 delivers the static, off-line side of the system — what exists on the NAS and how it gets there. No master, no agents, no SignalR, no transfer.

Deliverables:

1. **Manifest schema** covering all four downward data categories
2. **NAS directory layout** with atomic-operation rules
3. **Publish gate protocol** — what makes a version "real"
4. **Publish CLI tool** (`syncpub`) — command surface, internal pipeline, error handling
5. **Reference manifest validator** — schema + semantic rules
6. **Acceptance tests** — what "Phase 1 done" means

### 1.2 Out of Scope (deferred to later phases)

- Master agent and its REST surface (Phase 2)
- Site config, agent slices, SignalR (Phase 3)
- All transfer engines and downloading (Phases 4, 5, 7)
- Activation on nodes (Phases 6, 9)
- Recordings (Phase 8)
- Garbage collection (Phase 11)

### 1.3 Definition of Done

After Phase 1 the operator can:

- Place source files in a directory and run a single CLI command to publish a versioned bundle to the NAS
- Open the NAS and see a consistent, immutable bundle version with a manifest, a gate, and the data files
- Re-verify any published version's integrity offline (no network involvement)
- List, inspect, and re-verify all published versions of all bundles

The output of Phase 1 is the input contract that all later phases consume.

---

## 2. Manifest Schema

The manifest is the single source of truth describing a bundle version. It is written into the version directory and is the authoritative description consumed by master, relays, and agents in later phases.

### 2.1 Common Fields

Present on every manifest regardless of category:

| Field | Type | Notes |
|---|---|---|
| `manifestVersion` | int | Schema version. Currently `1`. Increment on breaking changes. |
| `bundleId` | string | Stable id of the bundle. ASCII letters, digits, `-`, `_`, `.`, max 128 chars. |
| `version` | string | Version string. Filename-safe (see §2.6). Max 128 chars. |
| `dataCategory` | enum | `RuntimeAsset` \| `Config` \| `Dataset` \| `ChunkedHugeFile` |
| `container` | enum | `zip` \| `none` |
| `publishedAt` | string | ISO8601 UTC timestamp, e.g. `2026-05-17T12:00:00Z` |
| `groupHash` | string | Single representative hash for the bundle (see §2.5). Lowercase hex SHA-256, prefix `sha256:`. |
| `totalBytes` | long | Total on-disk size on the NAS (archive size for zip; file size for raw). |
| `fileCount` | int | Logical file count. For zip: entries inside the zip. For raw: always 1. |
| `activation` | object | Activation directive (see §2.7). |
| `description` | string? | Optional human-readable description. |
| `customTags` | object? | Optional opaque key-value pairs for publisher metadata. |

### 2.2 Zip-Variant Fields (RuntimeAsset, Config, Dataset)

Additional fields when `container == "zip"`:

| Field | Type | Notes |
|---|---|---|
| `archive` | object | The zip file metadata (see below). |
| `archive.name` | string | Filename of the zip within the version directory, e.g. `bundle.zip`. |
| `archive.size` | long | Size of the zip file in bytes. |
| `archive.sha256` | string | SHA-256 of the zip file contents. Lowercase hex, prefix `sha256:`. |
| `files` | array | List of files inside the zip. |
| `files[].relativePath` | string | Path within the zip. Forward slashes only. No `..` segments. |
| `files[].size` | long | Uncompressed file size. |
| `files[].hash` | string | SHA-256 of the uncompressed file content. |
| `files[].compressionMode` | enum | `store` \| `deflate` |

### 2.3 Raw-Variant Fields (ChunkedHugeFile)

Additional fields when `container == "none"`:

| Field | Type | Notes |
|---|---|---|
| `file` | object | The raw file metadata. |
| `file.name` | string | Filename within the version directory, e.g. `dataset.zip`. |
| `file.size` | long | File size in bytes. |
| `chunks` | array | Per-chunk metadata, in order from offset 0. |
| `chunks[].index` | int | Zero-based chunk index. |
| `chunks[].offset` | long | Byte offset within the file. |
| `chunks[].size` | int | Chunk size in bytes (last chunk may be smaller). |
| `chunks[].sha256` | string | SHA-256 of the chunk's bytes. |

No per-file hash is recorded for the raw variant — whole-file hashing is deferred to on-demand recovery operations (architecture doc §14.2, Level 6).

### 2.4 Examples

**RuntimeAsset (zip):**
```json
{
  "manifestVersion": 1,
  "bundleId": "TerrainTextures",
  "version": "v42",
  "dataCategory": "RuntimeAsset",
  "container": "zip",
  "publishedAt": "2026-05-17T12:00:00Z",
  "groupHash": "sha256:7a2f...",
  "totalBytes": 1073741824,
  "fileCount": 1247,
  "activation": {
    "mode": "atomic-directory-swap"
  },
  "archive": {
    "name": "bundle.zip",
    "size": 1073741824,
    "sha256": "sha256:7a2f..."
  },
  "files": [
    {
      "relativePath": "grass/grass_a.dds",
      "size": 4194304,
      "hash": "sha256:aabb...",
      "compressionMode": "store"
    },
    {
      "relativePath": "manifest_inner.txt",
      "size": 256,
      "hash": "sha256:ccdd...",
      "compressionMode": "deflate"
    }
  ]
}
```

**Config (zip):**
```json
{
  "manifestVersion": 1,
  "bundleId": "ScenarioA-Config",
  "version": "r12345",
  "dataCategory": "Config",
  "container": "zip",
  "publishedAt": "2026-05-17T12:00:00Z",
  "groupHash": "sha256:9b3c...",
  "totalBytes": 524288,
  "fileCount": 17,
  "activation": {
    "mode": "atomic-directory-swap",
    "targetPath": "Data/Configs/ScenarioA"
  },
  "archive": {
    "name": "bundle.zip",
    "size": 524288,
    "sha256": "sha256:9b3c..."
  },
  "files": [
    {
      "relativePath": "scenario.json",
      "size": 81920,
      "hash": "sha256:eeff...",
      "compressionMode": "deflate"
    }
  ]
}
```

**ChunkedHugeFile (raw):**
```json
{
  "manifestVersion": 1,
  "bundleId": "TerrainDatabase",
  "version": "2026-05-17-001",
  "dataCategory": "ChunkedHugeFile",
  "container": "none",
  "publishedAt": "2026-05-17T12:00:00Z",
  "groupHash": "sha256:e3d1...",
  "totalBytes": 549755813888,
  "fileCount": 1,
  "activation": {
    "mode": "in-place",
    "targetPath": "Data/TerrainDatabase/dataset.zip"
  },
  "file": {
    "name": "dataset.zip",
    "size": 549755813888
  },
  "chunks": [
    { "index": 0,    "offset": 0,           "size": 67108864, "sha256": "sha256:1111..." },
    { "index": 1,    "offset": 67108864,    "size": 67108864, "sha256": "sha256:2222..." },
    { "index": 8191, "offset": 549688705024, "size": 67108864, "sha256": "sha256:zzzz..." }
  ]
}
```

### 2.5 `groupHash` Computation

A single representative hash for the version, enabling fast fleet-wide equality checks without re-reading bundle contents.

For zip variant:
```
groupHash = archive.sha256
```

For raw variant (Merkle-style root over chunk hashes):
```
groupHash = SHA256( concat( chunks[0].sha256_bytes, chunks[1].sha256_bytes, ... ) )
```

Where `sha256_bytes` is the 32-byte raw digest (not hex string). The concatenation order is by `chunks[].index` ascending.

### 2.6 Filename Safety Rules

Both `bundleId` and `version` end up as directory names on disk. Rules:

- ASCII only
- Letters, digits, hyphen `-`, underscore `_`, period `.`
- Length 1–128 characters
- Cannot start with `.` (no hidden directories)
- Cannot be `_draft`, `_publishing`, `manifests`, `versions`, `latest.json`, `published.json` (reserved)
- Case-sensitive in the manifest; case-preserved on Windows (which is case-insensitive in lookup — see §3.3)

Regex: `^[A-Za-z0-9_.-]{1,128}$` with the additional rules above.

### 2.7 `activation` Object

| Field | Type | Required when | Notes |
|---|---|---|---|
| `mode` | enum | always | `atomic-directory-swap` \| `in-place` \| `cooperative-hot-swap` |
| `targetPath` | string | optional | Relative path under the agent's app data root. If omitted, agent uses `{appDataRoot}/{bundleId}/active`. Forward slashes; no `..`. |

Mode semantics (full details deferred to Phase 6 and 9 design docs):
- `atomic-directory-swap` — agent extracts the zip, then repoints a directory symlink/junction.
- `in-place` — agent writes the file directly to `targetPath`, replacing the existing file. App must guarantee no open handles at activation time.
- `cooperative-hot-swap` — agent waits for `SignalSafeWindow` before swap. Otherwise identical to `atomic-directory-swap`.

### 2.8 Hash Format

All hashes in the manifest use the format `sha256:` followed by lowercase hex digest (64 hex chars). Example: `sha256:a3f5b9c7d2e1...`. The prefix is required to allow future algorithm changes.

### 2.9 JSON Encoding

- UTF-8, no BOM
- LF line endings (not CRLF) for stable hashing if the manifest itself is ever hashed
- Property order: stable, alphabetical within each object, to make manifest re-generation byte-identical for unchanged content

---

## 3. NAS Directory Layout

### 3.1 Top-Level Structure

```
/NAS/SyncRoot/
  bundles/
    {bundleId}/
      versions/
        {version}/
          manifest.json
          published.json
          bundle.zip                 (zip variant) OR
          {filename}                 (raw variant)
      latest.json
  recordings/
    {sessionId}/
      _session.json
      {logicalNodeId}.zip
  _draft/
    {bundleId}/
      {version}/                     work in progress; agents never read
  _trash/
    {timestamp}-{bundleId}-{version}/    deleted versions, retained briefly for safety
```

### 3.2 Files Inside `versions/{version}/`

| File | Purpose | Atomicity |
|---|---|---|
| `manifest.json` | The bundle manifest as defined in §2 | Written before `published.json`; never modified after gate is written |
| `published.json` | The publish gate. Its existence makes the version valid. | Written *last*, atomically (write to temp + rename) |
| `bundle.zip` | The bundle data (zip variant) | Written before manifest; immutable after gate |
| `{filename}` | The bundle data (raw variant), name from `file.name` | Written before manifest; immutable after gate |

### 3.3 `published.json` Format

Tiny pointer file. Its presence is the publish signal.

```json
{
  "bundleId":       "TerrainTextures",
  "version":        "v42",
  "publishedAt":    "2026-05-17T12:00:00Z",
  "publishedBy":    "syncpub@buildhost-01",
  "publishUuid":    "8c4e2a1b-...",
  "manifestSha256": "sha256:f4a2..."
}
```

`manifestSha256` is the SHA-256 of the bytes of `manifest.json` in the same directory. This lets any reader verify the manifest has not been tampered with after publication without recomputing all file hashes.

`publishedBy` is an operator-facing provenance string: `{tool-name}@{hostname}` for human builds (e.g. `syncpub@buildhost-01`), or `{tool-name}/{pipeline-id}` for CI builds. Free-form; not validated beyond length (≤ 256 chars). Useful in audit logs and `GET /api/bundles/{bundleId}/versions/{v}` responses.

`publishUuid` is the UUID assigned to the publish attempt — already used internally to name the per-attempt staging directory (`_draft/{version}-{publishUuid}/`, see §6.x on concurrency). Recording it in `published.json` makes the linkage between staged draft and committed version observable post-hoc; helps diagnose interrupted publishes and reconcile orphaned `_draft/` directories.

### 3.4 `latest.json` Format

Per-bundle pointer to the current latest published version. Written by the master in Phase 2, not by the publish CLI. In Phase 1 the CLI does not write this file.

```json
{
  "bundleId":  "TerrainTextures",
  "latest":    "v42",
  "updatedAt": "2026-05-17T12:00:30Z"
}
```

Note for Phase 1: tooling reads `latest.json` if present; absence is not an error (Phase 1 alone never writes it).

### 3.5 Reserved Paths

The following names are reserved and the CLI refuses to use them as `bundleId` or `version`:

```
_draft, _publishing, _trash, _session.json, published.json, manifest.json,
manifests, versions, latest.json, recordings, bundles
```

### 3.6 Case Sensitivity

Windows file systems are case-insensitive in lookup but case-preserving in display. The CLI:

- Treats `bundleId` and `version` as **case-sensitive** in the manifest
- Refuses to publish `bundleId` "Foo" if a directory `foo` already exists (case-conflict detected)
- Same rule for `version` within a bundle

### 3.7 UNC vs Local Paths

The CLI accepts the NAS root as either:

- UNC path: `\\nas\sync` (when CLI runs on a remote machine)
- Local path: `D:\Sync` (when CLI runs on the NAS / master machine)

Internally the CLI uses `System.IO.Path` operations and resolves both consistently.

### 3.8 Atomic Operation Requirements

| Operation | Mechanism | Why |
|---|---|---|
| Move `_draft/{bundleId}/{version}/` → `versions/{version}/` | `Directory.Move` (or `MoveFile` Win32) | Single-directory atomic rename within the same volume |
| Write `published.json` | Write to `published.json.tmp`, then `File.Move(tmp, "published.json", overwrite: false)` | Atomic rename ensures readers never see partial content |
| Move deleted version to `_trash/` | `Directory.Move` | Atomic; reversible briefly |

The `_draft/` and `versions/` directories must be on the same volume for `Directory.Move` to be atomic. The CLI verifies this at startup.

---

## 4. Publish Flow

### 4.1 Sequence

```
┌─────────┐                                  ┌─────┐                     ┌────────┐
│ Builder │                                  │ CLI │                     │  NAS   │
└────┬────┘                                  └──┬──┘                     └────┬───┘
     │                                          │                             │
     │ syncpub publish ...                      │                             │
     │─────────────────────────────────────────>│                             │
     │                                          │                             │
     │                                          │ validate args               │
     │                                          │ check NAS reachable         │
     │                                          │────────────────────────────>│
     │                                          │                             │
     │                                          │ enumerate source files      │
     │                                          │ compute hashes (parallel)   │
     │                                          │                             │
     │                                          │ create _draft/{bId}/{ver}/  │
     │                                          │────────────────────────────>│
     │                                          │                             │
     │                                          │ pack zip (or copy raw)      │
     │                                          │ write file(s)               │
     │                                          │────────────────────────────>│
     │                                          │                             │
     │                                          │ verify on-NAS hashes        │
     │                                          │  match in-memory manifest   │
     │                                          │<────────────────────────────│
     │                                          │                             │
     │                                          │ write manifest.json         │
     │                                          │────────────────────────────>│
     │                                          │                             │
     │                                          │ atomic Directory.Move:      │
     │                                          │   _draft/{...} → versions/  │
     │                                          │────────────────────────────>│
     │                                          │                             │
     │                                          │ atomic write of             │
     │                                          │   published.json            │
     │                                          │   (gate is now open)        │
     │                                          │────────────────────────────>│
     │                                          │                             │
     │                                          │ (optional)                  │
     │                                          │ POST /api/bundles/{id}/     │
     │                                          │      versions to master     │
     │                                          │                             │
     │ result: success(version, groupHash)      │                             │
     │<─────────────────────────────────────────│                             │
```

### 4.2 Atomicity Guarantees

The system relies on three atomic operations:

1. **Directory rename** of the draft to its final versioned location. After this point, the version data is in its final place but the gate is not yet open.
2. **File rename** of `published.json.tmp` to `published.json`. This is the gate-open moment. Before this, no reader treats the version as valid.
3. **Crash recovery is implicit**: if the CLI crashes at any point, the worst that happens is a stale `_draft/` directory or a version directory without a gate. Both are harmless — no reader treats them as published.

### 4.3 Failure Handling

| Failure Point | Recovery |
|---|---|
| During hash computation | Nothing on NAS yet. Re-run CLI. |
| During `_draft/` population | Stale `_draft/` left on NAS. `syncpub clean-drafts` removes drafts older than 24h. |
| During directory move | If move failed, draft remains; re-run. If move succeeded but CLI crashed before gate, version directory exists without gate — agents ignore it. `syncpub clean-orphans` lists/removes such directories. |
| During gate write | If `.tmp` exists but rename failed, re-run will re-create and rename. |
| After gate, during master notification | Gate is open; readers can see the version. Re-run with `--notify-only` to retry notification. |

### 4.4 Idempotency

Running `syncpub publish` twice with the same `(bundleId, version, source-dir)` and unchanged source files produces a byte-identical manifest (because of stable property ordering and deterministic zip packing — see §6.5) and detects the version already exists, reporting success without re-uploading.

If the source files have changed (any hash differs), the CLI fails with "version already published with different content; use a new version string".

---

## 5. Publish CLI: `syncpub`

### 5.1 Command Surface

```
syncpub publish <bundleId> <version>
    [--source-dir <path>]            required
    [--category <cat>]               required: RuntimeAsset|Config|Dataset|ChunkedHugeFile
    [--nas-root <path>]              required, UNC or local
    [--activation <mode>]            optional, defaults per category (§5.4)
    [--target-path <path>]           optional, activation target override
    [--container <type>]             optional, defaults per category
    [--chunk-size <size>]            optional, ChunkedHugeFile only, default 64MB
    [--compression <mode>]           optional, zip variant: store|deflate|auto (§5.5)
    [--description <text>]           optional
    [--tag <key>=<value>]            optional, repeatable, becomes customTags
    [--master-url <url>]             optional, notify master after publish
    [--auto-register]                optional, forwarded to master
    [--parallel <N>]                 optional, parallel hash workers, default = CPU count
    [--dry-run]                      validate, don't write
    [--force]                        overwrite existing version (refused unless content identical)

syncpub verify <bundleId> <version>
    [--nas-root <path>]              required
    [--level <1|2|3|4|5>]            verification depth, default 4

syncpub list
    [--nas-root <path>]              required
    [--bundle <bundleId>]            optional filter

syncpub info <bundleId> <version>
    [--nas-root <path>]              required

syncpub clean-drafts
    [--nas-root <path>]              required
    [--older-than <duration>]        optional, default 24h
    [--dry-run]                      optional

syncpub clean-orphans
    [--nas-root <path>]              required
    [--dry-run]                      optional

syncpub notify-only <bundleId> <version>
    [--nas-root <path>]              required
    [--master-url <url>]             required
    [--auto-register]                optional
```

### 5.2 Examples

Publish runtime assets:
```
syncpub publish TerrainTextures v42 \
  --source-dir D:\build\textures\v42 \
  --category RuntimeAsset \
  --nas-root \\nas\sync \
  --activation atomic-directory-swap
```

Publish a config bundle, notify the master:
```
syncpub publish ScenarioA-Config r12345 \
  --source-dir D:\build\configs\scenarioA \
  --category Config \
  --nas-root \\nas\sync \
  --target-path Data/Configs/ScenarioA \
  --master-url http://master.local:8080 \
  --description "Scenario A config rev 12345"
```

Publish a half-terabyte pre-zipped dataset:
```
syncpub publish TerrainDatabase 2026-05-17-001 \
  --source-dir D:\build\terrain \
  --category ChunkedHugeFile \
  --nas-root \\nas\sync \
  --chunk-size 64MB \
  --activation in-place \
  --target-path Data/TerrainDatabase/dataset.zip \
  --parallel 16
```

Verify a published version's integrity:
```
syncpub verify TerrainTextures v42 --nas-root \\nas\sync --level 4
```

### 5.3 Internal Pipeline

```
parse args
  → resolve & validate inputs (paths, names, category)
  → check NAS reachable, writable
  → check reserved names
  → detect existing version (idempotent path or refuse)

scan source
  → enumerate files
  → compute file hashes (parallel, --parallel)
  → for ChunkedHugeFile: compute chunk hashes
  → build in-memory Manifest object

build draft
  → mkdir _draft/{bundleId}/{version}/
  → write archive (zip variant) OR copy raw file (ChunkedHugeFile)
  → on-disk verification: re-hash what was written, compare to manifest

finalize
  → write manifest.json into draft
  → Directory.Move(_draft/{bId}/{ver}, versions/{ver})

gate
  → write published.json.tmp
  → File.Move(.tmp → published.json)

optional notify
  → POST /api/bundles/{bId}/versions [?autoRegister=true]
  → on failure: log, exit with code reflecting notification failure but publish success

report
  → print bundle/version/groupHash/sizes
```

### 5.4 Defaults Per Category

| Category | `container` | `activation.mode` | `compression` | `chunkSize` |
|---|---|---|---|---|
| RuntimeAsset | zip | atomic-directory-swap | auto | n/a |
| Config | zip | atomic-directory-swap | deflate | n/a |
| Dataset | zip | atomic-directory-swap | deflate | n/a |
| ChunkedHugeFile | none | in-place | n/a | 64MB |

### 5.5 Compression Mode `auto`

When `--compression auto` (the default for RuntimeAsset):

- Files with extensions in the *already-compressed* list use `store` (no compression): `.zip .gz .7z .rar .png .jpg .jpeg .webp .dds .bc7 .bc3 .ktx2 .ogg .opus .mp3 .mp4 .webm .h264 .h265`
- All other files use `deflate` at `CompressionLevel.Optimal`

The list is configurable via a sidecar file `syncpub.compression.json` next to the source directory, or via `--compression-rules <file>`.

### 5.6 Exit Codes

| Code | Meaning |
|---|---|
| 0 | Success |
| 1 | Argument or input validation error |
| 2 | Source files unreadable |
| 3 | NAS unreachable or write-denied |
| 4 | Version already exists with different content |
| 5 | On-NAS verification failed (write corruption) |
| 6 | Atomic rename failed |
| 10 | Publish succeeded but master notification failed |
| 99 | Unhandled exception |

### 5.7 Logging

The CLI logs to stderr by default. `--log-file <path>` writes to a file in addition. Log format:

```
2026-05-17T12:00:00.123Z INFO  publish.start bundleId=TerrainTextures version=v42
2026-05-17T12:00:01.456Z INFO  scan.complete fileCount=1247 totalBytes=1073741824 elapsed=1.3s
2026-05-17T12:00:34.789Z INFO  pack.complete archiveSize=1073741824 sha256=7a2f...
2026-05-17T12:00:35.012Z INFO  gate.open bundleId=TerrainTextures version=v42
```

---

## 6. Code Sketches

### 6.1 Project Layout

```
SyncSystem.sln
  src/
    SyncSystem.Manifest/            (library)
      BundleManifest.cs
      ManifestBuilder.cs
      ManifestValidator.cs
      ManifestSerializer.cs
      HashFormat.cs
    SyncSystem.Publish/             (library)
      Publisher.cs
      DraftDirectory.cs
      GateWriter.cs
      NasPaths.cs
      CompressionPolicy.cs
    SyncSystem.Publish.Cli/         (exe, "syncpub")
      Program.cs
      Commands/
        PublishCommand.cs
        VerifyCommand.cs
        ListCommand.cs
        InfoCommand.cs
        CleanDraftsCommand.cs
        CleanOrphansCommand.cs
        NotifyOnlyCommand.cs
  test/
    SyncSystem.Manifest.Tests/
    SyncSystem.Publish.Tests/
    SyncSystem.Publish.Cli.Tests/
```

### 6.2 Core DTOs

```csharp
namespace SyncSystem.Manifest;

public sealed record BundleManifest
{
    public int ManifestVersion { get; init; } = 1;
    public required string BundleId { get; init; }
    public required string Version { get; init; }
    public required DataCategory DataCategory { get; init; }
    public required ContainerKind Container { get; init; }
    public required DateTimeOffset PublishedAt { get; init; }
    public required string GroupHash { get; init; }
    public required long TotalBytes { get; init; }
    public required int FileCount { get; init; }
    public required ActivationDirective Activation { get; init; }
    public string? Description { get; init; }
    public IReadOnlyDictionary<string, string>? CustomTags { get; init; }

    // Zip variant:
    public ArchiveInfo? Archive { get; init; }
    public IReadOnlyList<FileEntry>? Files { get; init; }

    // Raw variant:
    public FileInfo? File { get; init; }
    public IReadOnlyList<ChunkEntry>? Chunks { get; init; }
}

public enum DataCategory { RuntimeAsset, Config, Dataset, ChunkedHugeFile }
public enum ContainerKind { Zip, None }

public sealed record ActivationDirective(
    ActivationMode Mode,
    string? TargetPath = null);

public enum ActivationMode { AtomicDirectorySwap, InPlace, CooperativeHotSwap }

public sealed record ArchiveInfo(string Name, long Size, string Sha256);

public sealed record FileEntry(
    string RelativePath,
    long Size,
    string Hash,
    CompressionMode CompressionMode);

public enum CompressionMode { Store, Deflate }

public sealed record FileInfo(string Name, long Size);

public sealed record ChunkEntry(int Index, long Offset, int Size, string Sha256);
```

### 6.3 Manifest Validator

```csharp
namespace SyncSystem.Manifest;

public static class ManifestValidator
{
    private static readonly Regex IdRegex = new(@"^[A-Za-z0-9_.-]{1,128}$", RegexOptions.Compiled);
    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "_draft", "_publishing", "_trash", "_session.json", "published.json",
        "manifest.json", "manifests", "versions", "latest.json", "recordings", "bundles"
    };

    public static ValidationResult Validate(BundleManifest m)
    {
        var errors = new List<string>();

        if (m.ManifestVersion != 1)
            errors.Add($"Unsupported manifestVersion: {m.ManifestVersion}");

        if (!IsValidId(m.BundleId)) errors.Add($"Invalid bundleId: '{m.BundleId}'");
        if (!IsValidId(m.Version))  errors.Add($"Invalid version: '{m.Version}'");

        if (m.PublishedAt.Offset != TimeSpan.Zero)
            errors.Add("publishedAt must be UTC");

        ValidateHashFormat(m.GroupHash, "groupHash", errors);

        switch (m.Container)
        {
            case ContainerKind.Zip:
                ValidateZipVariant(m, errors);
                break;
            case ContainerKind.None:
                ValidateRawVariant(m, errors);
                break;
        }

        // Activation consistency
        if (m.Activation.Mode == ActivationMode.InPlace &&
            m.Container == ContainerKind.Zip)
            errors.Add("Activation mode 'in-place' is incompatible with zip container");

        return new ValidationResult(errors);
    }

    private static bool IsValidId(string id) =>
        IdRegex.IsMatch(id) && !id.StartsWith('.') && !ReservedNames.Contains(id);

    private static void ValidateHashFormat(string hash, string field, List<string> errors)
    {
        if (!hash.StartsWith("sha256:", StringComparison.Ordinal) || hash.Length != 7 + 64)
            errors.Add($"Invalid {field} format: must be 'sha256:' + 64 lowercase hex chars");
        // ... hex validation ...
    }

    private static void ValidateZipVariant(BundleManifest m, List<string> errors)
    {
        if (m.Archive is null)        errors.Add("Zip container requires 'archive' field");
        if (m.Files is null || m.Files.Count == 0)
            errors.Add("Zip container requires non-empty 'files' array");
        if (m.File is not null)       errors.Add("Zip container must not have 'file' field");
        if (m.Chunks is not null)     errors.Add("Zip container must not have 'chunks' field");

        if (m.Files is not null && m.Files.Count != m.FileCount)
            errors.Add($"fileCount ({m.FileCount}) != files.length ({m.Files.Count})");

        // Per-file validation
        if (m.Files is not null)
        {
            foreach (var f in m.Files)
            {
                if (f.RelativePath.Contains("..") || f.RelativePath.StartsWith('/'))
                    errors.Add($"Invalid relativePath: '{f.RelativePath}'");
                ValidateHashFormat(f.Hash, $"files[{f.RelativePath}].hash", errors);
            }
        }
    }

    private static void ValidateRawVariant(BundleManifest m, List<string> errors)
    {
        if (m.File is null)           errors.Add("Raw container requires 'file' field");
        if (m.Chunks is null || m.Chunks.Count == 0)
            errors.Add("Raw container requires non-empty 'chunks' array");
        if (m.Archive is not null)    errors.Add("Raw container must not have 'archive' field");
        if (m.Files is not null)      errors.Add("Raw container must not have 'files' field");
        if (m.FileCount != 1)         errors.Add("Raw container requires fileCount=1");

        // Chunks must be contiguous starting at offset 0
        if (m.Chunks is not null)
        {
            long expectedOffset = 0;
            for (int i = 0; i < m.Chunks.Count; i++)
            {
                var c = m.Chunks[i];
                if (c.Index != i) errors.Add($"Chunk index mismatch at position {i}: expected {i}, got {c.Index}");
                if (c.Offset != expectedOffset)
                    errors.Add($"Chunk {i} offset mismatch: expected {expectedOffset}, got {c.Offset}");
                if (c.Size <= 0) errors.Add($"Chunk {i} has non-positive size");
                ValidateHashFormat(c.Sha256, $"chunks[{i}].sha256", errors);
                expectedOffset += c.Size;
            }

            if (m.File is not null && expectedOffset != m.File.Size)
                errors.Add($"Chunks total ({expectedOffset}) != file.size ({m.File.Size})");
        }
    }
}

public sealed record ValidationResult(IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}
```

### 6.4 Manifest Builder

```csharp
namespace SyncSystem.Manifest;

public sealed class ManifestBuilder
{
    private readonly int _parallelHashWorkers;

    public ManifestBuilder(int parallelHashWorkers) => _parallelHashWorkers = parallelHashWorkers;

    public async Task<BundleManifest> BuildZipAsync(
        string bundleId,
        string version,
        DataCategory category,
        DirectoryInfo sourceDir,
        ActivationDirective activation,
        CompressionPolicy compression,
        string? description,
        IReadOnlyDictionary<string, string>? tags,
        CancellationToken ct)
    {
        var files = EnumerateFiles(sourceDir);
        var entries = await HashFilesAsync(files, sourceDir, compression, ct);
        var packed = await PackZipAsync(sourceDir, entries, ct);   // returns archive path + size + sha256

        return new BundleManifest
        {
            BundleId       = bundleId,
            Version        = version,
            DataCategory   = category,
            Container      = ContainerKind.Zip,
            PublishedAt    = DateTimeOffset.UtcNow,
            GroupHash      = packed.Sha256,
            TotalBytes     = packed.Size,
            FileCount      = entries.Count,
            Activation     = activation,
            Description    = description,
            CustomTags     = tags,
            Archive        = new ArchiveInfo(packed.Name, packed.Size, packed.Sha256),
            Files          = entries
        };
    }

    public async Task<BundleManifest> BuildRawAsync(
        string bundleId,
        string version,
        FileInfo sourceFile,
        ActivationDirective activation,
        int chunkSizeBytes,
        string? description,
        IReadOnlyDictionary<string, string>? tags,
        CancellationToken ct)
    {
        var chunks = await HashChunksAsync(sourceFile, chunkSizeBytes, ct);
        var groupHash = ComputeMerkleRoot(chunks);

        return new BundleManifest
        {
            BundleId       = bundleId,
            Version        = version,
            DataCategory   = DataCategory.ChunkedHugeFile,
            Container      = ContainerKind.None,
            PublishedAt    = DateTimeOffset.UtcNow,
            GroupHash      = groupHash,
            TotalBytes     = sourceFile.Length,
            FileCount      = 1,
            Activation     = activation,
            Description    = description,
            CustomTags     = tags,
            File           = new Manifest.FileInfo(sourceFile.Name, sourceFile.Length),
            Chunks         = chunks
        };
    }

    private static string ComputeMerkleRoot(IReadOnlyList<ChunkEntry> chunks)
    {
        using var sha = SHA256.Create();
        foreach (var c in chunks)
        {
            var bytes = HashFormat.HexToBytes(c.Sha256);   // 32 raw bytes
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return HashFormat.Format(sha.Hash!);
    }

    // EnumerateFiles, HashFilesAsync, PackZipAsync, HashChunksAsync: standard implementations.
    // Hash computation parallelized via Parallel.ForEachAsync with _parallelHashWorkers.
}
```

### 6.5 Deterministic Zip Packing

For idempotent re-publish (§4.4), the zip archive must be byte-identical for unchanged inputs. Achieved by:

- Files added to the zip in sorted order by `relativePath` (ordinal)
- File timestamps fixed to a constant (e.g. 2000-01-01T00:00:00Z)
- No global zip comment
- Stable ZIP central directory ordering
- Compression level fixed (`Optimal` for deflate)

In .NET 8, `ZipArchive` with explicit `ZipArchiveEntry.LastWriteTime` set and entries added in deterministic order is sufficient. The implementation uses a custom small wrapper.

### 6.6 Gate Writer

```csharp
namespace SyncSystem.Publish;

public sealed class GateWriter
{
    public async Task WriteAsync(string versionDir, BundleManifest manifest, CancellationToken ct)
    {
        var manifestPath = Path.Combine(versionDir, "manifest.json");
        var manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct);
        var manifestSha = HashFormat.Format(SHA256.HashData(manifestBytes));

        var gate = new
        {
            bundleId        = manifest.BundleId,
            version         = manifest.Version,
            publishedAt     = manifest.PublishedAt.ToString("O"),
            manifestSha256  = manifestSha
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(gate, ManifestSerializer.Options);
        var tmpPath  = Path.Combine(versionDir, "published.json.tmp");
        var finalPath = Path.Combine(versionDir, "published.json");

        await File.WriteAllBytesAsync(tmpPath, json, ct);

        // Atomic rename. If destination exists, fail (gate must not be overwritten silently).
        File.Move(tmpPath, finalPath, overwrite: false);
    }
}
```

### 6.7 Publisher (top-level orchestration)

```csharp
namespace SyncSystem.Publish;

public sealed class Publisher
{
    private readonly ManifestBuilder _builder;
    private readonly GateWriter _gateWriter;
    private readonly INasPaths _paths;
    private readonly ILogger<Publisher> _log;

    public async Task<PublishResult> PublishAsync(PublishRequest req, CancellationToken ct)
    {
        ManifestValidator.ValidateRequest(req).ThrowIfInvalid();

        // Detect existing version
        var versionDir = _paths.VersionDir(req.BundleId, req.Version);
        if (Directory.Exists(versionDir))
        {
            return await HandleExistingVersion(versionDir, req, ct);
        }

        // Build manifest from source
        var manifest = req.DataCategory == DataCategory.ChunkedHugeFile
            ? await _builder.BuildRawAsync(/* ... */, ct)
            : await _builder.BuildZipAsync(/* ... */, ct);

        ManifestValidator.Validate(manifest).ThrowIfInvalid();

        // Stage in _draft/
        var draftDir = _paths.DraftDir(req.BundleId, req.Version);
        await StageDraftAsync(draftDir, manifest, req, ct);
        await VerifyOnDiskAsync(draftDir, manifest, ct);

        // Atomic move draft → versions/
        Directory.Move(draftDir, versionDir);

        // Open the gate
        await _gateWriter.WriteAsync(versionDir, manifest, ct);

        _log.LogInformation("Gate open: {Bundle}/{Version} groupHash={Hash}",
            req.BundleId, req.Version, manifest.GroupHash);

        return new PublishResult(manifest, versionDir);
    }

    private async Task<PublishResult> HandleExistingVersion(string versionDir, PublishRequest req, CancellationToken ct)
    {
        var existing = await ReadManifestAsync(versionDir, ct);
        var fresh    = await BuildManifestAsync(req, ct);   // recompute from source

        if (existing.GroupHash == fresh.GroupHash)
        {
            _log.LogInformation("Version {Bundle}/{Version} already published, content identical — idempotent success",
                req.BundleId, req.Version);
            return new PublishResult(existing, versionDir, IdempotentReplay: true);
        }

        if (req.Force)
        {
            // _trash existing, retry
            await MoveToTrashAsync(versionDir, ct);
            return await PublishAsync(req, ct);
        }

        throw new VersionConflictException(req.BundleId, req.Version,
            existing.GroupHash, fresh.GroupHash);
    }
}

public sealed record PublishRequest(
    string BundleId,
    string Version,
    DataCategory DataCategory,
    ContainerKind Container,
    DirectoryInfo SourceDir,
    ActivationDirective Activation,
    CompressionPolicy Compression,
    int? ChunkSizeBytes,
    string? Description,
    IReadOnlyDictionary<string, string>? Tags,
    bool Force,
    int ParallelHashWorkers);

public sealed record PublishResult(
    BundleManifest Manifest,
    string VersionDirectory,
    bool IdempotentReplay = false);
```

### 6.8 CLI Entry Point

Built on `System.CommandLine` (a current standard for .NET CLI tooling). One sub-command per operation:

```csharp
// Program.cs
var root = new RootCommand("syncpub — sync system publish CLI");
root.Add(PublishCommand.Build());
root.Add(VerifyCommand.Build());
root.Add(ListCommand.Build());
root.Add(InfoCommand.Build());
root.Add(CleanDraftsCommand.Build());
root.Add(CleanOrphansCommand.Build());
root.Add(NotifyOnlyCommand.Build());
return await root.InvokeAsync(args);
```

Each command builds the appropriate Publisher / Verifier / etc., wires logging, and translates exceptions to exit codes per §5.6.

---

## 7. Validation: Schema and Semantic Rules

### 7.1 Schema Rules (mechanical, checked by validator)

- All required fields present
- All enums in allowed set
- All hashes match `^sha256:[0-9a-f]{64}$`
- `bundleId` and `version` match §2.6 rules
- `publishedAt` parses as ISO8601 with `Z` (UTC) suffix
- `manifestVersion == 1`

### 7.2 Cross-Field Semantic Rules

- `container == "zip"` ⟺ `archive` and `files` present, `file` and `chunks` absent
- `container == "none"` ⟺ `file` and `chunks` present, `archive` and `files` absent
- `files.length == fileCount` (zip)
- `fileCount == 1` (raw)
- Chunks contiguous from offset 0, sum of sizes == `file.size`
- `activation.mode == "in-place"` ⇒ `container == "none"` *(in-place activation only meaningful for raw files in this phase)*
- All `files[].relativePath` distinct
- No `relativePath` contains `..` or starts with `/`
- `groupHash == archive.sha256` (zip) or `groupHash == merkle(chunks)` (raw)

### 7.3 On-Disk Verification (verify command, level 4)

After reading manifest, re-hash every file (or every chunk for raw) and compare to recorded hashes. Failure = corruption.

For huge files, level 3 (chunk hashes only) is the default routine verification; level 6 (whole-file hash) is on-demand and not run by default.

---

## 8. Acceptance Tests

The acceptance criteria for Phase 1 are codified as automated tests.

### 8.1 Manifest Tests

| Test | Pass condition |
|---|---|
| Build manifest from a 100-file directory | Resulting manifest validates, `fileCount == 100`, hashes match recomputed hashes |
| Build manifest from a 0-file directory | Build fails with clear error |
| Build raw manifest from a 1 MB file with 64 KB chunks | Resulting manifest validates, 16 chunks, offsets and sizes correct, groupHash matches Merkle root |
| Round-trip serialize/deserialize | Output byte-identical to input |
| Validate a manifest with a `..` in relativePath | Validation fails with specific error |
| Validate a manifest with mismatched fileCount and files.length | Validation fails |
| Validate a manifest with non-contiguous chunks | Validation fails |

### 8.2 Publish Tests

| Test | Pass condition |
|---|---|
| Publish a small RuntimeAsset bundle to a temp NAS dir | `versions/v1/` exists, contains `bundle.zip`, `manifest.json`, `published.json`. Gate is the newest mtime in the dir. |
| Publish twice with same content | Second run reports idempotent success; on-disk state unchanged after second run |
| Publish twice with different content, same version | Second run fails with exit code 4 |
| Publish twice with different content, `--force` | First version moved to `_trash/`, new version published |
| Crash simulation: kill CLI between manifest write and gate write | Re-run succeeds; orphan version dir cleaned by `clean-orphans` |
| Crash simulation: kill CLI between zip write and manifest write | Re-run succeeds; stale draft cleaned by `clean-drafts` |
| Publish a ChunkedHugeFile manifest for a 1 GB file with 64 MB chunks | 16 chunks, all hash verified, in-place activation valid |
| Reserved name as bundleId (e.g. `_draft`) | Refused at argument parsing |

### 8.3 Verify Tests

| Test | Pass condition |
|---|---|
| Verify a clean published version, level 4 | All hashes match, exit 0 |
| Corrupt one byte in `bundle.zip`, verify | Exit non-zero, error names the file and the mismatched hash |
| Corrupt one byte in a chunk's range for a raw bundle, verify level 3 | Identifies exactly which chunk failed |
| Tamper with `manifest.json` after publish, verify | `published.json`'s `manifestSha256` mismatch reported |

### 8.4 List & Info Tests

| Test | Pass condition |
|---|---|
| List bundles in an empty NAS | Empty result, exit 0 |
| List after publishing 3 versions of 2 bundles | All 6 versions appear, grouped by bundle |
| Info on an existing version | Prints manifest summary with groupHash, fileCount, totalBytes, activation mode |
| Info on a non-existent version | Exit code 1 with clear error |

### 8.5 Concurrency Tests

| Test | Pass condition |
|---|---|
| Two `syncpub publish` instances writing different versions of the same bundle concurrently | Both succeed; both `versions/` dirs present; both gates open |
| Two `syncpub publish` instances writing the *same* version concurrently | One succeeds, one fails (lost race on directory move or gate write); failure is reported clearly |

---

## 9. Deferred Items (carry into later phases)

These appear in this design but their implementations are deferred:

- **Master notification** (`POST /api/bundles/{id}/versions`): CLI implements the call; master implementation is Phase 2.
- **`latest.json` update**: written by master, not the CLI. Phase 2 implements it.
- **Site config integration**: the CLI is stand-alone in Phase 1 — does not read site config. In later phases the master may invoke `syncpub` or the publisher library.
- **Cooperative-hot-swap defaults**: declared in manifests but not exercised until Phase 6.
- **Bundle registry pre-existence check**: in Phase 1 the CLI does not consult the master's registry; `--auto-register` is forwarded blindly. Once Phase 2 lands, the CLI can pre-validate.

---

## 10. Implementation Sequence

A suggested order within Phase 1, each step independently testable:

1. **DTOs and serializer** (`SyncSystem.Manifest` library). Round-trip tests pass.
2. **ManifestValidator**. Unit tests cover all rules in §2 and §7.
3. **ManifestBuilder — zip variant**. Build manifests from real directories; hash output is correct.
4. **ManifestBuilder — raw variant**. Build manifests from large files; chunking math correct.
5. **CompressionPolicy and deterministic zip packing**. Byte-identical re-pack of unchanged input.
6. **DraftDirectory + atomic move + GateWriter**. Acceptance test 8.2 row 1 passes.
7. **Publisher (top-level orchestration)**. Idempotency and conflict handling.
8. **CLI commands** built on top, one per command. Exit codes per §5.6.
9. **Verify command** and integrity tests (§8.3).
10. **Clean-drafts / clean-orphans** maintenance commands.
11. **Notify-only command and HTTP client** (stub master in tests).

After step 11, Phase 1 is complete and Phase 2 can begin building the master on top.
