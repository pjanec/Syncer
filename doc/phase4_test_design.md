# Phase 4 Test Design
## DirectHttp Engine, Master Pull Cache, Zip Extraction

*Companion to Test Framework Architecture, Phases 1–4 System Designs, Phase 1–3 Test Designs*
*C# / .NET 8 · xUnit · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 4 Tests Cover

Phase 4 replaces Phase 2's stub transfer with the real **DirectHttp engine** (byte-range capable, resume-on-interruption) and introduces the **master pull cache** with fill coalescing. It also formalises the zip extraction step: a bundle is no longer "downloaded and left as a zip in versions/" — it's extracted into an `extracted/` subdirectory whose contents the app actually reads through the `active/` junction.

These are the first phase's tests that systematically exercise the system under network failure, concurrent load, and content corruption. The framework's failure-injection middleware (architecture §13) lights up here. Phase 4 is also where the **CAL property** becomes observable in tests for the first time: when N agents pull the same bundle simultaneously, the master must read from NAS exactly once. Phase 5 layers relays on top; Phase 4 verifies the master-as-NAS-gateway invariant in isolation.

Phase 4 test deliverables:

1. **Failure-injection middleware on the master** — `POST /api/test/inject/network-failure` rules drop / delay / corrupt responses matching a pattern. Phase 4 uses drop and delay; Phase 7 will add corruption.
2. **`/api/test/state/cache`** — observable cache state on the master (entries with state, sizes, fill source, NAS read count).
3. **Per-cache-entry `nasReadCount`** — the canonical CAL invariant: a successfully cached entry has `nasReadCount == 1` regardless of how many agents pulled from it.
4. **`GET /api/test/state/agent` enriched** — agent's staging-file size, byte-range resume state visible.
5. **Phase 4 test cases** — DirectHttp transfer with byte-range resume across network failure and master restart, cache fill coalescing under concurrent agent load, zip extraction and per-file hash verification, junction repoints to `extracted/`, cache state survives master restart.

### 1.2 What's Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Relays and cascade | Phase 5 |
| Slice's `dataSource.url` presence-aware failover | Phase 5 |
| Cooperative safe-window | Phase 6 |
| Chunked huge-file transfer | Phase 7 |
| Master cache LRU eviction | Phase 11 (cache code is in place; Phase 4's `Cache.GcEnabled` default is false for master) |
| Recordings | Phase 8 |
| Two-phase commit | Phase 9 |
| Fleet sync mode | Phase 10 |

### 1.3 Definition of "Tests Pass"

After Phase 4 the CI/CD pipeline runs `.\scripts\run-tests.ps1 -Phase 1-4` and:

- Exit code 0
- All Phase 1, 2, 3, and 4 tests pass deterministically across 10 consecutive runs
- Total wall-clock under 7 minutes on a developer laptop
- Earlier phases continue passing
- The CAL invariant test (10 agents → 1 NAS read) passes reliably across the runs

---

## 2. What's Under Test

### 2.1 The DirectHttp Transfer Engine

Replaces Phase 2's stub. Agent-side behavior:

- Issues `HEAD` to detect resumable transfer support and total size (or relies on `GET` with `Range` and parses `Content-Range`)
- Streams response into `staging/{bundleId}/{version}/bundle.zip` while computing SHA-256
- On `IOException` or `HttpRequestException` mid-transfer:
  - Records `BytesDownloaded` in `agent.db` (SQLite `TransferJob` table)
  - Backoff (5 s, 30 s, 2 min — exponential, capped)
  - Retries with `Range: bytes={BytesDownloaded}-`
  - Master responds with `206 Partial Content`, agent appends to existing staging file
  - Streaming hash continues from where it left off (hash state persisted alongside `BytesDownloaded`)
- After full transfer:
  - Computes final SHA-256
  - Compares to manifest's `archive.sha256` (== `groupHash` for zip variant)
  - Mismatch → `VerificationFailed`, retry from scratch
  - Match → state advances to `Transferred`
- Max retries: 5 with the documented backoff; after that, `TransferFailed` (terminal-with-operator-retry)

Master-side behavior:

- Serves `GET /content/bundles/{id}/{v}/manifest.json` and `/bundle.zip` from the master's pull cache
- Supports `Range` request header; responds `206 Partial Content` with `Content-Range`
- If cache miss: triggers fill from NAS (§2.2)

### 2.2 The Master Pull Cache

Master maintains a local cache:

```
{master.DataRoot}/cache/
  bundles/{bundleId}/{version}/        ← entry present iff fully filled
    manifest.json
    bundle.zip
  _fill/{bundleId}/{version}/          ← in-progress fills
  _trash/                              ← evicted entries (Phase 11 GC; empty in Phase 4)
```

**Fill coalescing**: a `CacheCoordinator` holds per-(bundleId, version) state. When a request arrives for an uncached entry:

```
state machine:
  NotCached → Filling → Cached
                    ↘
                     Failed (transient; retried on next request)

if NotCached:
  start fill task: copy from NAS to _fill/{id}/{v}/, then Directory.Move to bundles/
  state = Filling
if Filling:
  await the existing fill task (do not start another)
if Cached:
  serve from bundles/{id}/{v}/
```

Critical invariant for Phase 4 testing: regardless of how many concurrent agents request the same uncached entry, the master reads from NAS exactly once. This is the **CAL property** at the cache layer, the foundation Phase 5 builds on for the relay cascade.

**Persistence across master restart**: the cache's contents on disk persist. On master startup, the coordinator scans `bundles/` and populates its in-memory map with `Cached` entries. Any leftover `_fill/` directories are deleted (representing fills that didn't complete cleanly).

**Per-entry `nasReadCount`**: master tracks reads from NAS per cache entry. Recorded in the cache's metadata sidecar file (`{cache}/bundles/{id}/{v}/.nas-reads.json`) and visible via `GET /api/test/state/cache`.

### 2.3 Zip Extraction with Per-File Verification

When the agent's state machine reaches `Verifying`:

```
agent.ExtractAndVerify:
  open staging/{id}/{v}/bundle.zip
  for each entry in zip:
    if entry's logical path matches manifest.files[i]:
      stream entry into extracted/{path}
      compute SHA-256 during stream
      compare to manifest.files[i].sha256
      mismatch → VerificationFailed
  after all entries:
    state = Staged
  move staging/{id}/{v}/extracted/ to versions/{id}/{v}/extracted/  (atomic Directory.Move)
  state = ReadyToActivate
```

The extraction happens *once*, streaming each entry through both the file output and the hash computation. No re-read after extraction.

Tampered zips (whether master cache corruption, NAS corruption, or in-transit damage that somehow passed the archive-level hash) are caught here per-file.

### 2.4 Junction Repoints to `extracted/`

Phase 2's junction pointed to the version directory (containing `bundle.zip`). Phase 4's junction points to the `extracted/` subdirectory:

```
versions/{bundleId}/{version}/
  manifest.json
  bundle.zip
  extracted/
    config/app.json
    config/feat.json
    templates/x.tmpl

active/{bundleId}  → NTFS junction → versions/{bundleId}/{ActiveVersion}/extracted
```

The consuming app reads `active/{bundleId}/config/app.json` and sees the extracted file content directly. Activation (`Activating → Active`) is now just the junction-repoint operation — milliseconds, atomic.

### 2.5 State Machine in Phase 4

```
                ┌────────┐
                │ Queued │
                └───┬────┘
                    ▼
            ┌──────────────┐
            │ Transferring │ ←─── byte-range resume on network failure
            └──────┬───────┘
                   ▼
            ┌─────────────┐
            │ Transferred │     archive.sha256 verified during streaming
            └──────┬──────┘
                   ▼
            ┌──────────┐
            │ Verifying │     stream-extract + per-file hash verify
            └──────┬───┘
                   ▼
            ┌────────┐
            │ Staged │       extracted/ moved into versions/{id}/{v}/
            └────┬───┘
                 ▼
       ┌─────────────────┐
       │ ReadyToActivate │
       └────────┬────────┘
                ▼ (on Activate command)
         ┌────────────┐
         │ Activating │     junction repoint
         └────┬───────┘
              ▼
          ┌────────┐
          │ Active │
          └────────┘
```

Failure side-branches: `TransferFailed`, `VerificationFailed`, `ActivationFailed` (all terminal-with-operator-retry).

---

## 3. Topology

Same shapes as Phase 3 — no relays yet. Phase 4 uses heavier multi-agent topologies to exercise concurrent load against the master cache:

| Topology | Used by |
|---|---|
| `Minimal` | Single-agent happy-path, byte-range resume, zip extraction |
| `MasterPlusAgents(N)` with N in {5, 10} | Cache fill coalescing, CAL invariant |
| `MultiLogicalNode` | Reused from Phase 3 (no new behavior in Phase 4) |

Bundles for Phase 4 tests are slightly larger than Phase 1-3 — small enough to keep tests fast (typically tens of KB to a few MB) but large enough that:

- Streaming hashing produces multiple reads/writes (not a single buffer)
- Network-failure injection has a window to fire mid-transfer
- The cache fill is observable (not instantaneous on local FS)

For coalescing tests, the framework's `Cache.NasReadDelayMs` setting (a test-only knob) adds a configurable delay to each NAS read so concurrent agent requests reliably pile up during the fill. Default is 0 (no delay); coalescing tests set it to 500 ms — enough to guarantee multiple agents arrive at the master during the fill.

---

## 4. Framework Pieces Introduced in Phase 4

### 4.1 Network Failure Injection Middleware

Per architecture §13, registered on the master's HTTP pipeline when `Testing.Enabled` is true. Compile-gated.

```csharp
public sealed class NetworkFailureRule
{
    public string RuleId { get; init; } = Guid.NewGuid().ToString();
    public string PathPattern { get; init; }        // glob-style: "/content/bundles/*/v1/bundle.zip"
    public NetworkFailureAction Action { get; init; }
    public int? AfterBytes { get; init; }            // drop/delay after this many bytes streamed
    public int? DelayMs { get; init; }
    public int? Status { get; init; }                // when Action == ReturnStatus
    public int? MatchCount { get; init; }            // null = match forever; N = match first N requests
}

public enum NetworkFailureAction
{
    Drop,             // close connection mid-stream (or before response if AfterBytes is null)
    Delay,            // wait DelayMs before responding (or per-byte)
    ReturnStatus      // return HTTP Status code (typically 500, 503)
}
```

Test API surface:

```
POST /api/test/inject/network-failure   { rule body }       → 200 { ruleId }
POST /api/test/inject/network-recovery  { ruleId }          → 200
GET  /api/test/inject/network-failure                       → list of active rules
DELETE /api/test/inject/network-failure                     → clears all rules
```

Wrapped in `TestMasterClient`:

```csharp
public sealed class TestMasterClient
{
    public Task<NetworkFailureRule> InjectNetworkFailureAsync(
        NetworkFailureRule rule, CancellationToken ct = default);
    public Task RemoveNetworkFailureAsync(string ruleId, CancellationToken ct = default);
    public Task ClearAllNetworkFailuresAsync(CancellationToken ct = default);
}
```

Rules apply to incoming HTTP requests on the master's data-plane endpoints (`/content/...`). The middleware sits ahead of the cache and the production routing — it intercepts before the cache coordinator sees the request, simulating "the byte stream was interrupted between master and agent."

Each `TestCluster.DisposeAsync` clears all rules (defensive cleanup).

### 4.2 Cache State Endpoint

```
GET /api/test/state/cache
→ {
    "entries": [
      {
        "bundleId":      "Cfg-A",
        "version":       "v1",
        "state":         "Cached",                      // Cached | Filling | NotCached
        "sizeBytes":     12345,
        "filledFromNas": "2026-05-18T12:34:56Z",
        "nasReadCount":  1,
        "activeReads":   0,
        "lastAccessed":  "2026-05-18T12:35:10Z"
      }
    ],
    "totalEntries":     1,
    "totalSizeBytes":   12345,
    "trashEntries":     0
  }
```

Strongly typed in `TestMasterClient.GetCacheStateAsync()`. The `nasReadCount` is the canonical assertion target for CAL tests.

### 4.3 NAS Read Counter

Master tracks NAS reads per cache entry. Implementation: when the `CacheCoordinator` triggers a fill, it increments the entry's counter. The counter is persisted alongside the cache content (`{cache}/bundles/{id}/{v}/.nas-reads.json`) so it survives master restarts. The counter is *cumulative across master lifetimes* — useful for "the master never re-reads NAS for this version" guarantees that should hold across operational events.

Tests inspect via `GET /api/test/state/cache`. The invariant for a successfully-completed fill: `nasReadCount == 1`.

For Phase 4 tests where a deliberately-induced fill failure leads to retry, the counter may increment to 2 or more. The invariant tests assert specific counts based on the scenario.

### 4.4 Cache Fill Delay Knob

For deterministic coalescing tests, the master's `appsettings.json` supports a test-only config knob:

```json
"Cache": {
  "Root": "...",
  "NasReadDelayMs": 500,         // test-only; default 0
  "GcEnabled": false             // Phase 4 default; Phase 11 changes
}
```

When `NasReadDelayMs > 0`, the cache's NAS read path inserts that delay before returning bytes. The framework writes this to the generated `appsettings.json` for coalescing tests. Compile-gated — production binaries ignore the setting.

### 4.5 Agent Transfer State Endpoint

`GET /api/test/state/agent` (Phase 2 endpoint) gains a `transfers` array:

```json
{
  "bundleStates": [ ... ],
  "slice":        { ... },
  "transfers": [
    {
      "bundleId":         "Cfg-A",
      "version":          "v1",
      "stagingPath":      "C:/.../staging/Cfg-A/v1/bundle.zip",
      "totalBytes":       100000,
      "bytesDownloaded":  60000,
      "attempts":         2,
      "lastError":        "Connection closed at byte 35000",
      "lastErrorAt":      "2026-05-18T12:34:50Z"
    }
  ]
}
```

`bytesDownloaded` is read from agent's `TransferJob` SQLite table. Tests use this to verify byte-range resume behavior — assert that on retry, `bytesDownloaded > 0` and the staging file size matches.

### 4.6 `TestMasterClient` Extensions

```csharp
public sealed class TestMasterClient
{
    // ... existing methods ...

    // Phase 4 additions
    public Task<CacheStateDump> GetCacheStateAsync(CancellationToken ct = default);
    public Task<NetworkFailureRule> InjectNetworkFailureAsync(
        NetworkFailureRule rule, CancellationToken ct = default);
    public Task RemoveNetworkFailureAsync(string ruleId, CancellationToken ct = default);
    public Task ClearAllNetworkFailuresAsync(CancellationToken ct = default);
    public Task ForceCacheRescanAsync(CancellationToken ct = default);  // useful after manual cache mutations
}
```

### 4.7 Test Helpers for Common Patterns

```csharp
public static class TransferAssertions
{
    public static async Task AssertNasReadCountAsync(
        TestCluster cluster, string bundleId, string version, int expected);

    public static async Task AssertCacheStateAsync(
        TestCluster cluster, string bundleId, string version, string expectedState);

    public static async Task AssertJunctionPointsToExtractedAsync(
        TestCluster cluster, string agentId, string bundleId, string version);
}
```

These wrap common assertion patterns and produce structured failure messages including the relevant state dump on failure.

---

## 5. Test Fixtures

### 5.1 Bundle Fixtures

Phase 1's fixtures continue. Phase 4 also uses:

- **`MediumZip`** — 5 files totaling ~500 KB. Large enough that streaming is observable; small enough to be fast.
- **`OneMegabyteZip`** — single file of ~1 MB. Used for byte-range resume tests; gives enough bytes to interrupt mid-stream.

### 5.2 Pre-Published Bundles With Larger Content

```csharp
public static class PreparedBundles
{
    // ... existing methods ...

    public static Task<PreparedBundle> MediumZipAsync(
        TestCluster cluster, string bundleId, string version, BundleScopeSpec? scope = null);

    public static Task<PreparedBundle> OneMegabyteZipAsync(
        TestCluster cluster, string bundleId, string version, BundleScopeSpec? scope = null);
}
```

The `PreparedBundle` record gains `Files` (the in-memory representation of what was packed) so tests can verify per-file extraction against original content without re-reading the source directory.

---

## 6. Test Scenarios

### 6.1 Happy-Path Transfer

| Scenario | Assertion summary |
|---|---|
| Single agent, single bundle, happy path | All state transitions occur; bundle reaches Active; cache state shows 1 entry, `nasReadCount == 1` |
| Bundle extracted correctly | `extracted/` subdirectory exists under `versions/{id}/{v}/`; per-file content matches `PreparedBundle.Files`; per-file SHA-256s match manifest |
| Junction points to extracted/ | `active/{id}` junction target is `versions/{id}/{v}/extracted/` |
| App-visible files | Reading through junction (`active/{id}/{file-path}`) returns original content |
| Manifest preserved in version dir | `versions/{id}/{v}/manifest.json` matches NAS copy |

### 6.2 Master Cache Fill Coalescing (CAL Invariant)

| Scenario | Topology | Assertion |
|---|---|---|
| 5 agents deploy same bundle simultaneously | `MasterPlusAgents(5)` with `NasReadDelayMs=500` | All 5 reach Active; cache entry's `nasReadCount == 1`; all 5 served from cache |
| 10 agents deploy same bundle simultaneously | `MasterPlusAgents(10)` with `NasReadDelayMs=500` | All 10 reach Active; `nasReadCount == 1` |
| Two different bundles deployed simultaneously | `MasterPlusAgents(5)`, 2 separate bundles | Both bundles cached; each `nasReadCount == 1` |
| Second deploy after first complete (cache hit) | Deploy Bundle-A to SIM-01; then deploy Bundle-A to SIM-02 | `nasReadCount` stays at 1; SIM-02 served from cache |

### 6.3 Byte-Range Resume — Network Failure

| Scenario | Setup | Assertion |
|---|---|---|
| Drop connection after 50% bytes | Inject `Drop` rule with `AfterBytes: 500000, MatchCount: 1` for 1 MB bundle | Agent reaches `Transferring`; connection drops at ~500 KB; agent retries with `Range: bytes=500000-`; reaches Active |
| Multiple drops during single transfer | `Drop` rule with `MatchCount: 3, AfterBytes: 200000` | Agent retries 3 times; each retry resumes from where last drop occurred; eventually reaches Active |
| Persistent network failure | `Drop` rule with `MatchCount: null` (forever) | Agent retries 5 times; eventually reports `TransferFailed`; intent visible as failed |
| Recovery after rule removed | Inject `Drop`, wait for first failure, remove rule, retry intent | Operator-retry causes re-attempt; agent succeeds, reaches Active |

### 6.4 Master Restart Mid-Transfer

| Scenario | Setup | Assertion |
|---|---|---|
| Master restart during transfer | Deploy starts, master restarted while agent is in `Transferring` | Agent's connection drops; agent retries; after master back, agent resumes from last `bytesDownloaded`; reaches Active |
| Master cache survives restart | Bundle cached at master, master restart, verify cache state | After restart, cache entry still present with same `nasReadCount`; subsequent agent deploys don't re-read NAS |
| Master cache `_fill/` cleanup | Inject delay, start deploy, kill master mid-fill, restart | `_fill/{id}/{v}/` directory cleared on startup; subsequent fill starts fresh |

### 6.5 Verification Failure (Tampered Content)

| Scenario | Setup | Assertion |
|---|---|---|
| Inject corruption: master serves a byte-flipped zip | Inject `ReturnStatus` rule replaced by a corrupted-content rule (replays first 10 bytes flipped); deploy | Agent's whole-file SHA-256 doesn't match; agent retries; if rule persists, eventually `TransferFailed` |
| Manifest references non-existent file | Hand-craft a manifest with an extra `files[]` entry whose name isn't in the zip | Extraction reaches the missing entry; `VerificationFailed` |
| Manifest has wrong SHA-256 for one file | Hand-craft manifest with one file's hash flipped | During extraction, that file's computed hash doesn't match; `VerificationFailed`; partial extraction NOT visible (staging is atomic-moved only on full success) |

The "corrupted-content" injection is not yet implemented in Phase 4 — it's a Phase 7 addition for chunk-level corruption tests. Phase 4 tests for verification failure use the hand-crafted-manifest path (write the manifest directly without invoking syncpub, or modify a published manifest).

### 6.6 Junction and Extraction Behavior

| Scenario | Assertion |
|---|---|
| Per-file SHA-256 verified | All files in `extracted/` have correct content |
| Extraction does not happen pre-Staged | While agent is in `Verifying`, `extracted/` is in staging path, NOT yet in `versions/` |
| Staging atomically moved to versions | After `Staged`, `extracted/` is under `versions/`; staging path is gone |
| Junction recreated on every Activate | If junction exists pointing to old version, repoint is atomic; verify target after |
| Verify command (`POST /api/verify`) re-checks extracted files | Smoke test; after deploy, run verify, all files still match |

### 6.7 Concurrent Multi-Bundle Deploys

| Scenario | Assertion |
|---|---|
| Deploy 3 bundles to 5 agents | All 15 (agent, bundle) pairs reach Active; cache has 3 entries; each `nasReadCount == 1`; no cross-contamination |
| Deploy same bundle, different versions | Both versions cached separately; each `nasReadCount == 1` |
| Cache state visible during fill | Mid-fill, `GET /api/test/state/cache` shows the entry as `Filling`; after, as `Cached` |

### 6.8 Network Failure Combined With Cache Coalescing

| Scenario | Setup | Assertion |
|---|---|---|
| 5 agents deploy, first agent's connection drops mid-transfer | `Drop` rule with `MatchCount: 1, AfterBytes: 200000` | First agent retries; other 4 served from cache once fill completes; all 5 reach Active; `nasReadCount == 1` (the fill from NAS happened once even though many transfers occurred) |

This is the most interesting Phase 4 test: it verifies that NAS reads are not just coalesced across simultaneous requests but stay coalesced even when individual agent-to-master transfers fail and retry. The cache is the source of truth once filled, regardless of agent-side retry storms.

---

## 7. Assertion Patterns

### 7.1 CAL Invariant Test

```csharp
[Fact]
[Trait("Phase", "4")]
public async Task Cache_FillCoalescing_TenAgentsOneNasRead()
{
    var topo = TestClusterTopologyBuilder.MasterPlusAgents(10)
        .WithMasterConfig(c => c.Cache.NasReadDelayMs = 500);   // ensure overlap
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.MediumZipAsync(cluster, "Cfg-A", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Fleet"),
        Priority: "Normal"));

    await cluster.EventuallyAsync(async () =>
        {
            foreach (var agent in cluster.Agents)
            {
                var s = await cluster.AgentClient(agent.AgentId).GetBundleStateAsync(bundle.BundleId);
                if (s?.State != "Active") return false;
            }
            return true;
        },
        timeout: TimeSpan.FromSeconds(60),
        description: "all 10 agents reach Active");

    var cacheState = await cluster.MasterClient.GetCacheStateAsync();
    var entry = cacheState.Entries.Single(e => e.BundleId == bundle.BundleId);
    Assert.Equal("Cached", entry.State);
    Assert.Equal(1,        entry.NasReadCount);   // ← the invariant
}
```

This is the single most important Phase 4 test. The `NasReadDelayMs=500` config knob makes the assertion robust: even on a fast SSD, agents arrive at the master during the fill, exercising the coalescing path. Without the delay, the test might pass through "agents all hit the cache after fill completes" which is a different code path — also correct, but less stringent.

### 7.2 Byte-Range Resume Test

```csharp
[Fact]
[Trait("Phase", "4")]
public async Task Transfer_NetworkDropMidStream_ResumesViaByteRange()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.OneMegabyteZipAsync(cluster, "Cfg-B", "v1");

    // Inject: drop after 500 KB, only once
    await cluster.MasterClient.InjectNetworkFailureAsync(new NetworkFailureRule
    {
        PathPattern = $"/content/bundles/{bundle.BundleId}/{bundle.Version}/bundle.zip",
        Action      = NetworkFailureAction.Drop,
        AfterBytes  = 500_000,
        MatchCount  = 1
    });

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Fleet"),
        Priority: "Normal"));

    // Observe the partial transfer at ~500 KB
    await cluster.EventuallyAsync(async () =>
        {
            var state = await cluster.AgentClient("SIM-01").GetStateAsync();
            var transfer = state.Transfers.SingleOrDefault(t => t.BundleId == bundle.BundleId);
            return transfer is { BytesDownloaded: > 400_000 };
        },
        description: "agent observed mid-transfer with partial bytes");

    // Eventually reaches Active (resume worked)
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromSeconds(60),
        description: "agent recovers via byte-range and reaches Active");

    // Verify the retry recorded an attempt count > 1
    var finalState = await cluster.AgentClient("SIM-01").GetStateAsync();
    var transferDetail = finalState.Transfers.SingleOrDefault(t => t.BundleId == bundle.BundleId);
    if (transferDetail is not null)
    {
        Assert.True(transferDetail.Attempts >= 2);
    }
    // Note: after success, transfer entry may have been cleared; absence is OK
}
```

### 7.3 Zip Extraction Verification

```csharp
[Fact]
[Trait("Phase", "4")]
public async Task Extraction_PerFileContentMatchesOriginal()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.MediumZipAsync(cluster, "Cfg-C", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Fleet"),
        Priority: "Normal"));

    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        description: "deploy reaches Active");

    // Filesystem assertions
    var extractedDir = cluster.Fs.AgentExtractedDir("SIM-01", bundle.BundleId, bundle.Version);
    FsAssertions.DirectoryExists(extractedDir);

    foreach (var (relativePath, expectedContent) in bundle.Files)
    {
        var extractedPath = Path.Combine(extractedDir, relativePath);
        FsAssertions.FileExists(extractedPath);
        FsAssertions.FileContentEquals(extractedPath, expectedContent);
    }

    // Junction assertion
    await TransferAssertions.AssertJunctionPointsToExtractedAsync(
        cluster, "SIM-01", bundle.BundleId, bundle.Version);

    // App visibility: reading through the junction shows the same content
    var junctionPath = cluster.Fs.AgentActiveJunction("SIM-01", bundle.BundleId);
    foreach (var (relativePath, expectedContent) in bundle.Files)
    {
        var pathViaJunction = Path.Combine(junctionPath, relativePath);
        FsAssertions.FileContentEquals(pathViaJunction, expectedContent);
    }
}
```

### 7.4 Master Restart Mid-Transfer

```csharp
[Fact]
[Trait("Phase", "4")]
public async Task Master_RestartMidTransfer_AgentResumesAcrossRestart()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        .WithMasterConfig(c => c.Cache.NasReadDelayMs = 1000);   // slow fill, observable mid-transfer
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.OneMegabyteZipAsync(cluster, "Cfg-D", "v1");

    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Wait until agent is actively transferring
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Transferring",
        timeout: TimeSpan.FromSeconds(5),
        description: "agent enters Transferring");

    // Capture current bytes downloaded
    var midState = await cluster.AgentClient("SIM-01").GetStateAsync();
    var bytesBeforeRestart = midState.Transfers.Single(t => t.BundleId == bundle.BundleId).BytesDownloaded;
    Assert.True(bytesBeforeRestart > 0, "expected some bytes downloaded before restart");

    // Restart master
    await cluster.Master.RestartAsync(CancellationToken.None);

    // Wait for agent to reach Active
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "Active",
        timeout: TimeSpan.FromSeconds(90),
        description: "agent reaches Active after master restart");

    // Cache state on master should show the entry (filled from NAS exactly once, even across restart)
    var cacheState = await cluster.MasterClient.GetCacheStateAsync();
    var entry = cacheState.Entries.Single(e => e.BundleId == bundle.BundleId);
    Assert.Equal("Cached", entry.State);
    Assert.Equal(1,        entry.NasReadCount);
}
```

### 7.5 Verification Failure Test

```csharp
[Fact]
[Trait("Phase", "4")]
public async Task Extraction_TamperedManifest_ReportsVerificationFailed()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);

    var bundle = await PreparedBundles.MediumZipAsync(cluster, "Cfg-E", "v1");

    // Tamper with manifest on NAS: flip one file's SHA-256
    var manifestPath = cluster.Fs.NasManifestPath(bundle.BundleId, bundle.Version);
    var manifest = BundleManifestReader.Read(manifestPath);
    var tamperedFile = manifest.Files![0] with { Sha256 = "sha256:" + new string('0', 64) };
    var tamperedManifest = manifest with { Files = new[] { tamperedFile }.Concat(manifest.Files.Skip(1)).ToArray() };
    await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(tamperedManifest));

    // Trigger rescan so master re-reads the (now tampered) manifest
    await cluster.MasterClient.RescanBundlesAsync();

    // Deploy
    await cluster.MasterClient.DeployAsync(new DeployRequest(
        Guid.NewGuid().ToString(), bundle.BundleId, bundle.Version,
        new TargetSpec("Fleet"), "Normal"));

    // Agent should reach VerificationFailed
    await cluster.EventuallyAsync(async () =>
        (await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId))?.State == "VerificationFailed",
        timeout: TimeSpan.FromSeconds(30),
        description: "agent detects tampered file and reports VerificationFailed");

    // The bundle should NOT be visible under versions/ (atomic move never happened)
    var versionDir = cluster.Fs.AgentVersionDir("SIM-01", bundle.BundleId, bundle.Version);
    FsAssertions.DirectoryDoesNotExist(versionDir);
}
```

---

## 8. Logging and Diagnostics

### 8.1 Cache State in Diagnostic Bundle

The diagnostic bundle (Phase 3 §8.3) gains `caches[]` — the master's cache state at the moment of capture. Already documented in architecture §18.1 but unused until Phase 4. An AI agent debugging "why did the transfer fail" or "why did the agent never reach Active" sees the cache state alongside intent traces and agent states.

### 8.2 Network Failure Rules in Diagnostic Bundle

Active network-failure rules at the moment of capture are also included in the diagnostic bundle:

```json
{
  ...
  "activeNetworkFailureRules": [
    { "ruleId": "...", "pathPattern": "...", "action": "Drop", "afterBytes": 500000, "matchCount": 1 }
  ]
}
```

A test that fails because it forgot to clean up a rule (or because cleanup didn't happen) will show the lingering rule in the diagnostic bundle.

### 8.3 Failure-Capture: Master Cache Dump

When a test fails, the failure-capture hook now also copies the master's cache directory (the bundles/ subtree only, not _fill or _trash) to artifacts:

```
{TestRoot}/_artifacts/{testName}-{ts}/
  diagnostic-bundle.json
  site-config.json
  master-cache/
    bundles/Cfg-A/v1/
      manifest.json
      bundle.zip
      .nas-reads.json
  machines/...
```

This lets an AI agent inspect what the cache actually had at the moment of failure — corrupted bytes? Wrong manifest? — without re-running the test.

### 8.4 Transfer State in Agent Failure Capture

For each agent's preserved log directory, the framework also copies `agent.db` (the SQLite database). This includes the `TransferJob` table — for a test that failed during a transfer, the resume offset and attempt counts are recoverable post-mortem.

The SQLite copy uses `VACUUM INTO` to produce a clean snapshot file. Cheap; safe to read with read-only tools.

---

## 9. CI/CD Integration

### 9.1 Phase 4 Workflow

```yaml
# .github/workflows/phase4-tests.yml
name: Phase 4 Integration Tests

on:
  push:
    branches: [main, develop]
  pull_request:

jobs:
  phase4:
    runs-on: windows-latest
    timeout-minutes: 20

    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with: { dotnet-version: '8.0.x' }

      - name: Pre-job stray-process kill
        shell: pwsh
        run: |
          $names = @("dotnet", "syncpub", "SyncMaster", "SyncAgent", "FakeApp")
          foreach ($name in $names) {
            Get-Process -Name $name -ErrorAction SilentlyContinue |
              Where-Object { $_.Id -ne $PID } |
              Stop-Process -Force -ErrorAction SilentlyContinue
          }

      - name: Run Phase 1-4 tests
        shell: pwsh
        run: .\scripts\run-tests.ps1 -Phase 1-4

      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: phase4-test-results
          path: '**/*.trx'

      - name: Upload failure artifacts
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: phase4-failure-artifacts
          path: ${{ env.TEMP }}/SyncSystem.Tests/_artifacts/
```

### 9.2 Local Developer Usage

```pwsh
# Phase 4 only:
.\scripts\run-tests.ps1 -Phase 4

# Regression (Phase 1-4):
.\scripts\run-tests.ps1 -Phase 1-4
```

Timeout budget: Phase 4 suite ~5 minutes, Phase 1-4 combined ~7 minutes.

### 9.3 Resource Bounds

Phase 4's largest topology is `MasterPlusAgents(10)` = 11 processes. ~1.5 GB resident. Within standard runner limits.

---

## 10. Implementation Sequence

1. **DTOs**: `NetworkFailureRule`, `NetworkFailureAction`, `CacheStateDump`, `CacheEntry`, `TransferDetail`. Round-trip serialization tests.

2. **Network failure middleware** in master's pipeline, gated by `Testing.Enabled`. Unit tests on rule matching, the three actions, MatchCount.

3. **`POST /api/test/inject/network-failure` endpoint** + `TestMasterClient.InjectNetworkFailureAsync`. Smoke test: inject a Drop rule, GET `/content/...`, verify connection dropped.

4. **`GET /api/test/state/cache` endpoint** returning current coordinator state. Test against a master with no entries.

5. **`Cache.NasReadDelayMs` config knob** — read in cache coordinator's NAS read path. Compile-gated. Test that a small delay shows up in transfer wall time.

6. **Per-entry `nasReadCount`** + `.nas-reads.json` sidecar. Tests for increment on fill, persistence across restart.

7. **`TransferJob` SQLite table on agent** (already present from Phase 2) — stores `BundleId`, `Version`, `BytesDownloaded`, `Attempts`, `LastError`. Phase 4 tests verify the resume offset is correctly read and the staging file size matches.

8. **DirectHttp engine** — initial implementation without resume. Tests: single transfer, observes bytes downloading.

9. **Byte-range support on master** — `Range` request header → `206 Partial Content`. Unit tests.

10. **Resume logic on agent** — on `IOException`, record `BytesDownloaded`, retry with `Range`. Tests via the network-failure middleware.

11. **Cache `CacheCoordinator`** — per-(id, version) state machine, fill coalescing. Unit tests at the coordinator level (without HTTP).

12. **Master cache integrated with `/content/...` endpoint** — request routes through coordinator. End-to-end test: 5 agents same bundle, `nasReadCount == 1`.

13. **Zip extraction logic on agent** — stream-extract + per-file hash. Unit tests with hand-crafted zips, both valid and tampered.

14. **`Staging → extracted/`** path; atomic move to `versions/{id}/{v}/`. Tests.

15. **Junction repoint to extracted/** — `Activating → Active` becomes the repoint operation. Tests.

16. **`Verifying` state extended** to do extraction + verification. Tests for the state transition timing.

17. **First end-to-end Phase 4 test**: §7.3 zip extraction. Establishes the new junction semantic.

18. **CAL invariant test**: §7.1 cache fill coalescing.

19. **Byte-range resume test**: §7.2.

20. **Master restart mid-transfer test**: §7.4.

21. **Verification-failure test**: §7.5 with tampered manifest.

22. **Failure-capture extensions**: cache directory copy, agent.db copy via VACUUM INTO.

23. **Diagnostic bundle enrichment**: cache states, active network-failure rules.

24. **Phase 4 workflow YAML** committed.

After step 24, Phase 4 testing is complete. Phase 5 builds on this for the cascade.

---

## 11. Locked Decisions

**Network failure injection has three actions**: Drop, Delay, ReturnStatus. Phase 4 tests use Drop heavily, Delay occasionally; ReturnStatus is rare in Phase 4 (used more in Phase 5 for relay-unavailable tests). Phase 7 will add a fourth, Corrupt, for chunk-level bit-flipping.

**Network failure rules are master-side only in Phase 4.** Agents don't have a failure-injection surface — their network behaviour is exercised by failures injected on the master they're connecting to. Phase 5 will add per-relay failure injection (relays inherit the same middleware).

**`Cache.NasReadDelayMs` is the canonical knob for coalescing tests.** Default 0 in production, 500 ms in coalescing tests, 1 s in the slow-fill restart test. Compile-gated; absent from production binaries.

**`nasReadCount` is cumulative across master lifetimes**, persisted in `.nas-reads.json` sidecar. A cache entry that's been Cached since installation never re-reads NAS, so the count stays 1 forever — strong invariant for CAL tests.

**Verification-failure tests use hand-crafted tampering**, not network-injection corruption. Phase 4 tests the verification path by mutating the published manifest directly, then triggering a rescan. Phase 7's chunk-corruption tests are different (corruption of bytes in transit, not metadata tampering).

**Junction repoints to `extracted/`** — Phase 2's pointing-to-version-dir is retired. Tests assert the new target. Phase 2 tests that asserted the old semantic are updated as part of Phase 4 implementation.

**Activation is junction-repoint only.** Atomic, milliseconds. Phase 4 does not introduce the cooperative-hot-swap branch (Phase 6).

**Cache entries persist across master restart** via on-disk presence. The coordinator rebuilds its in-memory state by scanning `bundles/` at startup. `_fill/` directories from interrupted fills are deleted at startup. Tests verify both.

**`POST /api/verify` re-checks extracted files**, not just the archive. Phase 4 adds this verb to the production API (operator can manually re-verify an Active bundle). Test §6.6 exercises it.

**Master cache GC remains disabled in Phase 4** (`Cache.GcEnabled: false`). The code is in place from Phase 5 design but Phase 4 doesn't enable it. Phase 11 turns it on by default. Tests don't exercise GC paths.

**Failure-capture adds the master cache and agent SQLite to artifacts.** Cache directory copy is the `bundles/` subtree only (excludes `_fill/`, `_trash/`). Agent SQLite copy uses `VACUUM INTO` for a clean read-only snapshot. Total artifact size for a typical Phase 4 failure: < 5 MB.

**Phase 4 tests do not exercise GC.** All cache and version retention behavior in Phase 4 is "keep everything." Phase 11 introduces retention policies and the GC test design.
