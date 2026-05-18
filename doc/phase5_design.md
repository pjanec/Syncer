# Phase 5 Detailed Design
## Cascading via Segment Relays

*Companion to Architecture Design Document Revision 2, API Specification, Phases 1–4 Designs*
*Targets `Phase 5` from §21 of the architecture doc*
*C# / .NET 8 · ASP.NET Core · May 2026*

---

## 1. Phase Scope

### 1.1 What Phase 5 Adds On Top of Phase 4

Phase 4 introduced the real `DirectHttp` engine and the master's pull cache, with all agents pulling directly from the master. Phase 5 makes the cascade real: each segment gets a designated relay that pulls from the master and serves nodes in its segment.

Deliverables:

1. **Relay role activation** — agents flagged `isRelay: true` in site config start a data-plane HTTP listener and run their own pull cache, structurally identical to the master's.
2. **Cascade fill path** — relays pull from master; non-relay agents in non-master segments pull from their segment's relay. Master is still the only SMB client to the NAS.
3. **Presence-aware slice computation** — agent slices include `dataSource.url` that points to the segment's relay when the relay is `Online`, falling back to the master when the relay is `Unreachable`. ConfigUpdate fires on presence changes.
4. **Proactive cache warming** — when the master dispatches Stage commands to agents in a non-master segment, it also sends a `CacheWarm` command to the segment's relay, in parallel. Eliminates the first-agent-waits-double-latency penalty.
5. **Relay cache GC** — disk-watermark-driven LRU eviction running on relays. The same code is wired but disabled on the master until Phase 11.
6. **CAL validation procedure** — operational checklist confirming that the NAS sees exactly one SMB session under load and that nodes never speak SMB.

### 1.2 Explicitly Deferred

| Concern | Deferred to |
|---|---|
| Cooperative safe-window activation | Phase 6 |
| Chunked huge-file transfer with parallel chunks | Phase 7 |
| Recordings | Phase 8 |
| Two-phase commit, automated rollback | Phase 9 |
| Fleet sync window scheduler | Phase 10 |
| Master pull-cache GC, agent local GC, NAS GC, dry-run API | Phase 11 |
| Two relays per segment, cross-segment failover | not planned |

The cache GC built in this phase runs only on relays. The same cache coordinator code is used by the master, but the master's eviction policy is "keep everything" until Phase 11.

### 1.3 Definition of Done

After Phase 5 an operator can:

- Designate `REL-A1` as the relay for segment `seg-A` in site config, run `POST /api/config/reload`, and see `REL-A1` start serving content
- Issue a fleet deploy targeting 100 agents across 5 segments; the NAS sees exactly 1 SMB session throughout, each inter-segment link transfers each bundle once, each relay caches and serves to ~20 local agents in parallel
- Take a relay down mid-deploy; affected segment's agents transparently fall back to direct master pull (slice updated within a few seconds); bring relay back up; agents migrate back to relay-pull on the next deploy
- Fill a relay's cache past its disk watermark; LRU eviction frees space; in-flight serves never get cut off
- Run the CAL validation script and see all four assertions pass

---

## 2. Topology Activation

### 2.1 Site Config Additions

Per-agent `dataPlaneUrl` is required for any agent with `isRelay: true`. Validation enforces:

```json
{
  "agentId":       "REL-A1",
  "hostname":      "relay-a.local",
  "segmentId":     "seg-A",
  "capabilities":  ["relay"],
  "isRelay":       true,
  "isMaster":      false,
  "dataPlaneUrl":  "http://relay-a.local:8080",
  "logicalNodeIds": []
}
```

For the master agent, `dataPlaneUrl` is already declared in `topology.master.dataPlaneUrl`. Phase 5 adds the rule: if the master's segment has no other relay (i.e. `segments[].relayAgentId == topology.master.agentId`), the master acts as its segment's relay using its own `dataPlaneUrl`.

Validation rules added in Phase 5:

| Rule | Failure |
|---|---|
| Every `segments[].relayAgentId` references an agent with `isRelay: true` OR `isMaster: true` | 400 |
| Every agent with `isRelay: true` has a non-empty `dataPlaneUrl` | 400 |
| `dataPlaneUrl` parses as an absolute HTTP URL | 400 |
| Each segment has exactly one designated relay | 400 |
| An agent is not both `isRelay` and `isMaster` (mutually exclusive in this design) | 400 |

### 2.2 Slice Becomes Presence-Aware

In Phase 3 the slice's `dataSource.url` was statically `master.dataPlaneUrl`. In Phase 5 it depends on:

1. Whether this agent is itself the master or a relay
2. The current presence (`Online` vs `Unreachable`) of the segment's designated relay

Computation:

```
ComputeDataSource(agent):
  if agent.isMaster or agent.isRelay:
    return ("Master", master.dataPlaneUrl)              // always pull from master
  segment = config.segments[agent.segmentId]
  relayAgent = config.agents[segment.relayAgentId]
  if relayAgent.agentId == master.agentId:
    return ("Master", master.dataPlaneUrl)              // master serves its own segment
  relayPresence = fleet.GetPresence(relayAgent.agentId)
  if relayPresence == Online:
    return ("Relay", relayAgent.dataPlaneUrl)
  else:
    return ("Master", master.dataPlaneUrl)              // failover
```

Slice diffs are computed against the previous slice. If `dataSource.url` changed, a `ConfigUpdate` is pushed to that agent.

### 2.3 New ConfigUpdate Triggers

In Phase 3, `ConfigUpdate` fired only on site-config reload. In Phase 5 it also fires on:

- Relay agent connects (`OnConnectedAsync`) → slices for non-relay agents in its segment recompute; affected agents receive ConfigUpdate
- Relay agent disconnects (`OnDisconnectedAsync`) → same recomputation; slices flip back to master
- Master agent's `FleetState.UpdatePresence` raises an event picked up by the `ConfigPushService` from Phase 3

The service throttles: presence changes within a 2-second window are coalesced. A relay flapping (rapid up/down) doesn't generate a storm of slice updates.

### 2.4 What the Agent Does With dataSource.url

The agent's transfer engine reads `dataSource.url` at the moment of each transfer attempt:

```
sourceBase = agentSlice.DataSource.Url           // resolved fresh per attempt
manifestUrl = $"{sourceBase}/content/bundles/{bundleId}/{version}/manifest.json"
archiveUrl  = $"{sourceBase}/content/bundles/{bundleId}/{version}/bundle.zip"
```

The `Stage` command no longer carries `SourceUrl`. This is a small but real change to the SignalR contract — see §9.1.

### 2.5 Bootstrap Order

If the master starts before any relays connect, slices for all agents temporarily route to master (relay is `Unreachable`). As each relay comes online and registers, the master:

1. Marks relay `Online`
2. Recomputes slices for non-relay agents in the relay's segment
3. Pushes ConfigUpdate to each affected online agent

For an offline agent (in any segment), the next `Register` carries the current (correct) slice. No catch-up logic needed.

---

## 3. Master → Relay → Node Flow

### 3.1 Fill Cascade

```
First agent in segment-A requests bundle.zip:
  agent.GET http://relay-a.local:8080/content/bundles/X/v42/bundle.zip
    └─ relay's CacheCoordinator: NotCached
       └─ fill via IUpstreamReader (HTTP from master):
          relay.GET http://master.local:8080/content/bundles/X/v42/bundle.zip
            └─ master's CacheCoordinator: NotCached
               └─ fill via INasReader (SMB or local FS):
                  master copies bundle from NAS into master's cache
                  master atomic-renames _fill → bundles/X/v42/
            └─ master serves byte stream to relay
          relay receives byte stream, writes to relay's _fill/X/v42/
          relay atomic-renames to bundles/X/v42/
       └─ relay serves byte stream to agent

Subsequent agents in segment-A:
  agent.GET http://relay-a.local:8080/content/bundles/X/v42/bundle.zip
    └─ relay's CacheCoordinator: Cached
    └─ stream served from relay's local file
```

The relay's cache structure is identical to the master's (§2.2 of Phase 4):

```
{RelayCacheRoot}/
  bundles/{bundleId}/{version}/         present iff fully cached
    manifest.json
    bundle.zip                          (or raw filename)
    .upstream-reads.json                sidecar: { upstreamKind: "Master", upstreamReadCount: N }
  _fill/{bundleId}/{version}/           in-progress, atomic-renamed on complete
  _trash/{timestamp}-{id}-{version}/    evicted entries kept briefly
```

The sidecar file generalizes Phase 4's `.nas-reads.json`. With Phase 5 introducing cascade, the master cache and relay caches both maintain the same sidecar shape, distinguished by the `upstreamKind` field:

- Master cache: `upstreamKind: "Nas"`, written by `NasBundleSource` after a successful fill
- Relay cache: `upstreamKind: "Master"`, written by `MasterBundleSource` after a successful fill

Both files are named `.upstream-reads.json` going forward — the Phase 4 name `.nas-reads.json` is retained as a synonym for backwards compatibility during the Phase 5 implementation; new files should use the generalized name. The `upstreamReadCount` counter behaves identically in both: incremented atomically per successful fill, persisted alongside content, survives restart.

CAL invariant verification in Phase 5 examines master cache sidecars for `upstreamKind: "Nas"` and `upstreamReadCount` close to 1 — confirming the master fills from NAS once per cache entry. Relay sidecars are inspected to confirm `upstreamKind: "Master"` for every relay-cached bundle, which is the architectural property that no machine other than the master talks SMB to NAS.

### 3.2 Bundle Source Abstraction

The cache coordinator is shared between master and relay. The source differs:

```csharp
public interface IBundleSource
{
    string ManifestUrl(string bundleId, string version);          // for logging
    Task CopyManifestAsync(string bundleId, string version, string dstPath, CancellationToken ct);
    Task CopyArchiveAsync(string bundleId, string version, string archiveName, string dstPath,
                          IProgress<long>? progress, CancellationToken ct);
    Task CopyRawAsync(string bundleId, string version, string fileName, string dstPath,
                      IProgress<long>? progress, CancellationToken ct);
}

public sealed class NasBundleSource : IBundleSource { /* master uses this; SMB or local FS */ }
public sealed class MasterBundleSource : IBundleSource { /* relay uses this; HTTP GET from master */ }
```

`NasBundleSource` is the Phase 4 `INasReader` adapted to the new interface. `MasterBundleSource` is new in Phase 5 and uses the same `HttpClient` as the agent's `DirectHttpEngine`, with the same byte-range resume behaviour.

### 3.3 Concurrent Fill Coalescing — Still Works

Each cache coordinator (master's, relay's) maintains its own `(bundleId, version) → CacheEntryHandle` map. The Phase 4 coalescing semantics carry forward without change:

- 10 agents request the same uncached version from relay-A simultaneously
- relay-A's coordinator: one fill task; all 10 await it
- That fill task issues exactly one GET to the master
- Master's coordinator: one fill task; relay-A's request awaits it
- Master's fill: exactly one SMB read

End-to-end: 1 NAS read, 1 master→relay HTTP transfer, 10 relay→agent HTTP transfers, 0 redundant fetches.

### 3.4 In-Flight Coalescing Across Master and Relay

A subtler case: relay-A is in the middle of pulling from master when relay-B (different segment) also starts pulling the same bundle from master. Both relays issue GETs to the master.

Master's coordinator coalesces: one fill task across both relays. Both await the same task. NAS still sees only one SMB read.

The coalescing works regardless of how many layers of pulling exist (NAS → master → relay → relay-of-relay → agent if such a topology existed). Each layer's coordinator collapses concurrent requests for the same key.

---

## 4. Relay Agent Process

### 4.1 Process Shape

The relay agent runs the same executable as a regular agent, distinguished by its slice's `isRelay: true` flag. On slice apply, the agent starts or stops the data-plane HTTP listener as a hosted service.

```
SyncAgent  (Windows Service, .NET 8)
  Generic Host
    SyncAgentWorker            owns the SignalR connection
    StateMachineRunner         drives per-bundle state machine
    SnapshotReporter           periodic ReportStatus

    [new in Phase 5, conditional]
    RelayDataPlaneHost         hosted service, started iff isRelay=true in slice
      Kestrel listener on dataPlaneUrl's port
      RelayCacheCoordinator    (IBundleSource = MasterBundleSource)
      Endpoint: GET /content/bundles/{bundleId}/{version}/{*path}
      Endpoint: GET /api/cache/status (informational, same as master's)

  Local state
    agent.db                   SQLite (Phase 2)
    versions/, staging/, active/   (Phases 2, 4)
    [new in Phase 5, only on relay agents]
    relay-cache/               separate from versions/; serves to segment
      bundles/
      _fill/
      _trash/
```

The relay's `versions/` directory holds bundles the relay machine itself uses locally (typically empty — a relay has no app workload). The `relay-cache/` directory holds bundles the relay serves to its segment.

The two directories are deliberately separate. If a relay does happen to be using a bundle locally, the same bundle gets a second copy in `relay-cache/`. Acceptable in Phase 5 — Phase 11 GC may add cross-tree deduplication later.

### 4.2 Slice-Driven Listener Lifecycle

```csharp
public sealed class RelayDataPlaneHost : BackgroundService
{
    private readonly IAgentSliceManager _slice;
    private readonly IServiceProvider _services;
    private WebApplication? _runningHost;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        _slice.SliceChanged += async (_, args) => await ReconcileAsync(args.NewSlice, ct);
        await ReconcileAsync(_slice.Current, ct);
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
    }

    private async Task ReconcileAsync(AgentSlice slice, CancellationToken ct)
    {
        var shouldRun = slice.IsRelay && Uri.TryCreate(slice.DataPlaneUrl, UriKind.Absolute, out _);

        if (shouldRun && _runningHost is null)
        {
            _runningHost = BuildHost(slice.DataPlaneUrl!);
            await _runningHost.StartAsync(ct);
            _log.LogInformation("Relay data plane started on {Url}", slice.DataPlaneUrl);
        }
        else if (!shouldRun && _runningHost is not null)
        {
            await _runningHost.StopAsync(ct);
            _runningHost = null;
            _log.LogInformation("Relay data plane stopped");
        }
        // url change while running: stop + restart
        else if (shouldRun && _runningHost is not null && CurrentUrl != slice.DataPlaneUrl)
        {
            await _runningHost.StopAsync(ct);
            _runningHost = BuildHost(slice.DataPlaneUrl!);
            await _runningHost.StartAsync(ct);
        }
    }
}
```

Note: when `isRelay` is the agent's own flag in its slice, the agent itself becomes a relay. This is set at site-config time and rarely changes.

### 4.3 Listener Configuration

Port is derived from `dataPlaneUrl`. The relay binds to all interfaces (`0.0.0.0:{port}`) by default. If finer control is needed, an explicit binding setting can be added to `agent.json`:

```json
{
  "Relay": {
    "BindAddress": "0.0.0.0",
    "MaxConcurrentFills": 2
  }
}
```

`MaxConcurrentFills` is the per-relay analogue of the master's setting. Default 2 (smaller than master's 4 because a single relay typically pulls fewer distinct bundles than the master).

---

## 5. Proactive Cache Warming

### 5.1 The Problem

Lazy fill alone forces the first agent in each segment to wait through two cache fills (master's + relay's). For a 10 GB bundle over a 1 Gbps inter-segment link, that's ~80 seconds before the first byte reaches the first agent. The next 19 agents see warm cache and complete quickly.

For Phase 5, proactive warming sends a hint to the relay at the same moment the agent Stage commands go out, so by the time agents request bytes, the relay's fill is well underway (often complete).

### 5.2 Mechanism: `CacheWarm` Command

A new `CommandAction` value. The command tells a relay to ensure a bundle version is cached. It does not transition any state on the relay agent — it's purely a cache operation:

```csharp
public enum CommandAction
{
    Stage,
    Activate,
    Cancel,
    Verify,
    CacheWarm                     // new in Phase 5; sent to relays only
}
```

Command shape:

```json
{
  "commandId":   "warm-...",
  "action":      "CacheWarm",
  "bundleId":    "TerrainTextures",
  "version":     "v42"
}
```

The relay handler treats the command as an instruction to call `relayCache.EnsureCachedAsync(bundleId, version)`. On completion, the relay sends `AckCommand(commandId, Complete)`. On fill failure, `Failed` with detail.

### 5.3 When the Master Sends Warm Commands

When a Deploy intent resolves to a set of agents:

```
foreach agent in resolvedAgents:
  if agent.segment == master.segment:
    // master is the relay for this segment; cache fills naturally via agent request
    skip
  else:
    relayId = config.segments[agent.segment].relayAgentId
    pendingWarms.Add(relayId)

foreach relayId in pendingWarms.Distinct():
  intent = CreateIntent(kind: CacheWarm, agentId: relayId, bundleId, version)
  Dispatch(intent)                                // parallel with Stage dispatches
```

The CacheWarm intents are sent in parallel with the Stage intents. Agents and their segment's relay race to start the fill — but the relay almost always wins because:

- The relay's CacheWarm command produces an immediate fill kickoff
- The agent's Stage command goes through `Queued → Transferring → starts HTTP`, which has a small startup latency
- And even if the agent's request arrives at the relay before the relay's fill starts, the relay's coordinator coalesces them onto the same fill task — no harm done

### 5.4 Operator Visibility

`GET /api/intents` includes CacheWarm intents alongside Deploy intents. They show up in the operator UI as a separate "kind". Useful for diagnosing why a particular segment is slow (warm fill stalled).

CacheWarm intents are short-lived — they complete as soon as the relay's cache has the bundle. They don't transition node-agent state. Failure of a CacheWarm doesn't prevent agent Stage from succeeding (the agent's request will fall back to master via failover if the relay can't serve).

---

## 6. Failover and Recovery

### 6.1 Relay Goes Offline

```
master detects relay-A disconnect via SignalR OnDisconnectedAsync
  → FleetState.MarkUnreachable("REL-A1")
  → presence event fires
  → ConfigPushService recomputes slices for agents in seg-A
  → slices change: dataSource.url shifts from relay's URL to master's URL
  → ConfigUpdate pushed to each agent in seg-A
```

Throttle: presence changes within 2 seconds are coalesced into one slice push. Avoids churn when a relay briefly blips.

### 6.2 In-Flight Transfer When Slice Changes

Agent's transfer engine is in the middle of pulling from the (now-offline) relay:

- The HTTP connection drops (relay process died) or hangs (network partition)
- `IOException` or timeout fires; engine returns `TransferResult(Success: false, ...)`
- State machine: `Transferring → TransferFailed → Queued` after backoff
- On retry, agent reads its slice fresh; sees new `dataSource.url` pointing to master
- Retry succeeds against master

The agent never needs special "failover" logic. The slice update + the natural retry loop handle it.

### 6.3 Resume Across Failover

The Phase 4 byte-range resume works across the failover:

- Agent had downloaded 600 MB from relay before the relay went offline
- `BytesDownloaded = 600 MB` recorded in SQLite
- On retry against master, agent sends `Range: bytes=600000000-`
- Master serves from its cache, supports byte ranges, completes the download

The staged-file content from before failover is reused. No re-download of the first 600 MB.

### 6.4 Relay Comes Back Online

```
relay-A reconnects via SignalR
  → master FleetState marks Online
  → ConfigPushService recomputes slices for seg-A agents
  → slices flip back: dataSource.url goes from master back to relay
  → ConfigUpdate pushed to seg-A agents
```

In-flight transfers continue against master (no preemption). The next new transfer in seg-A uses the relay again. Lazy re-warming: the relay's cache may be cold; the first new request triggers fill.

### 6.5 Cache State After Relay Restart

A relay restart with intact `relay-cache/` directory keeps all cached bundles. The cache coordinator's startup scan rebuilds the in-memory entry handles from on-disk presence:

- For every `bundles/{bundleId}/{version}/` directory, mark `Cached`
- Delete any `_fill/{bundleId}/{version}/` (leftover from crash)
- Delete `_trash/*` older than `TrashRetentionHours`

The relay rejoins SignalR, gets a slice with the same role, and starts serving without re-pulling anything that was already cached.

### 6.6 Master Restart

Behaviour from Phase 4 unchanged for the master's own cache. New for Phase 5: relays see the master disconnect. While master is down:

- Relays can still serve already-cached bundles to nodes (relay's cache is a local file system, not dependent on master being up)
- Relays cannot fill new bundles (upstream gone)
- Nodes pulling cached bundles succeed; pulling uncached bundles fails on the relay

When master comes back, relays' SignalR connections re-establish. Pending Stage and CacheWarm commands replay through `Register`'s `ReplayedCommands` field. Operation resumes.

---

## 7. Relay Cache GC

### 7.1 Eviction Policy

When a fill completes, the relay's coordinator checks total disk usage in the cache:

```
if cacheBytes > targetBytes (= MaxCacheGB * 1GB * 0.9):
  evictLruUntilUnder(targetBytes - safetyMargin)
```

LRU is tracked by `CacheEntry.LastAccessedAt`, updated on every successful serve (range or full).

Skip rules — never evict an entry where any of these hold:

- `State != Cached` (Filling entries already protected by their fill lock)
- `ActiveReadCount > 0` (track via refcount during serves; decremented on response complete)
- Entry was first cached less than `MinCacheAgeMinutes` ago (default 5 minutes — protects against just-now-warmed entries being evicted under tight watermarks)

### 7.2 Active Read Refcount

A small wrapper around the file response stream:

```csharp
public sealed class CountingFileResult : IResult
{
    private readonly string _path;
    private readonly CacheEntryHandle _handle;

    public async Task ExecuteAsync(HttpContext ctx)
    {
        Interlocked.Increment(ref _handle.ActiveReads);
        try
        {
            await Results.File(_path, "application/octet-stream",
                enableRangeProcessing: true).ExecuteAsync(ctx);
        }
        finally
        {
            Interlocked.Decrement(ref _handle.ActiveReads);
            _handle.LastAccessedAt = DateTimeOffset.UtcNow;
        }
    }
}
```

This is a Phase 5 addition to the data-plane endpoint.

### 7.3 Eviction Process

```csharp
private async Task EvictIfOversizedAsync()
{
    var candidates = _entries.Values
        .Where(e => e.State == CacheFillState.Cached
                 && e.ActiveReads == 0
                 && DateTimeOffset.UtcNow - e.CompletedAt > _options.MinCacheAge)
        .OrderBy(e => e.LastAccessedAt)
        .ToList();

    var currentBytes = ComputeCurrentDiskUsage();
    foreach (var entry in candidates)
    {
        if (currentBytes <= _options.TargetBytes) break;

        var bundleDir = Path.Combine(_options.Root, "bundles", entry.BundleId, entry.Version);
        var trashDir = Path.Combine(_options.Root, "_trash",
            $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{entry.BundleId}-{entry.Version}");

        Directory.Move(bundleDir, trashDir);                  // atomic rename, makes entry invisible
        _entries.TryRemove((entry.BundleId, entry.Version), out _);
        currentBytes -= entry.TotalBytes;

        _log.LogInformation("Evicted {Bundle}/{Version} ({Bytes} bytes)",
            entry.BundleId, entry.Version, entry.TotalBytes);
    }

    if (currentBytes > _options.TargetBytes)
    {
        _messages.Enqueue(OperatorMessage.Warning(
            "Cache eviction insufficient",
            $"Cache still {currentBytes} bytes after eviction; consider increasing MaxCacheGB."));
    }
}
```

### 7.4 Trash Cleanup

A periodic hosted service sweeps `_trash/` every hour:

```csharp
foreach (var dir in Directory.GetDirectories(trashRoot))
{
    var age = DateTimeOffset.UtcNow - Directory.GetCreationTimeUtc(dir);
    if (age > _options.TrashRetentionHours)
        Directory.Delete(dir, recursive: true);
}
```

Trash retention is configurable (default 24h). The window gives an operator time to recover an erroneously-evicted bundle by manually moving it back from `_trash/` to `bundles/`.

### 7.5 Where Eviction Runs

| Layer | GC enabled in Phase 5? |
|---|---|
| Relay's `relay-cache/` | Yes |
| Master's `cache/` | Code present; enabled only if `Cache.GcEnabled: true` in `appsettings.json` (default false) |
| Agent's `versions/` | No — Phase 11 |
| NAS | No — Phase 11 |

The master's cache GC is identical code, gated by a config flag. Phase 11 turns it on by default and adds the dry-run / run API.

### 7.6 Configuration

```json
{
  "Cache": {
    "Root":                "C:/ProgramData/SyncAgent/relay-cache",
    "MaxCacheGB":          200,
    "WatermarkPercent":    90,
    "MinCacheAgeMinutes":  5,
    "TrashRetentionHours": 24,
    "GcEnabled":           true
  }
}
```

For the master, the same options live under `appsettings.json`'s `Cache:` section. The `GcEnabled` flag is the difference (false on master in Phase 5, true on relays).

---

## 8. CAL Validation

### 8.1 What CAL Validation Means

Windows CAL counts. The design's central topological claim is:

- **At most 1 SMB session to the NAS** (the master's, persistent), regardless of fleet size or activity
- **0 SMB sessions from any relay or node to anywhere**
- **All inter-machine bundle transport is HTTP**

Phase 5 includes a validation procedure to confirm this empirically before declaring the system production-ready.

### 8.2 Procedure

Run during a representative load (e.g. a fleet deploy of a 10 GB bundle to 100 agents across 5 segments):

#### Test 1 — NAS SMB session count

On the NAS host (Windows file server), run:

```powershell
Get-SmbSession | Where-Object { $_.ClientUserName -like '*master*' } | Measure-Object
```

**Expected**: exactly 1 session from the master service account, throughout the deploy. The session count should not grow with fleet size.

If the NAS is a COTS appliance, use its administrative interface to verify connection count (or use `Get-SmbSession` on a Windows machine acting as a SMB client probe).

#### Test 2 — No SMB sessions from nodes

On a sample of regular agent machines (5–10 across all segments), run:

```powershell
Get-SmbConnection | Where-Object { $_.ServerName -like '*nas*' }
```

**Expected**: empty result. No SMB connections to the NAS from any node.

#### Test 3 — No SMB sessions from relays

On every relay machine, same command:

```powershell
Get-SmbConnection | Where-Object { $_.ServerName -like '*nas*' }
```

**Expected**: empty result. Relays speak HTTP to the master, never SMB to the NAS.

#### Test 4 — HTTP traffic shape

On the master host, observe Kestrel access logs during the deploy. Verify:

- GET requests to `/content/bundles/...` from relay IPs only (during cascade)
- Direct GET requests from node IPs only when their relay is `Unreachable` (failover case)

On each relay host, observe its Kestrel access logs:

- GET requests to `/content/bundles/...` from node IPs in the relay's segment

#### Test 5 — Cache hit ratio

Use `GET /api/cache/status` on master and each relay. After the deploy:

- Master cache: should contain the deployed bundle, fetched once from NAS
- Each relay cache: should contain the deployed bundle, fetched once from master
- All cache entries should show `State: Cached`

### 8.3 Operational Acceptance Sign-Off

The system passes Phase 5 CAL validation when:

| Assertion | Pass criterion |
|---|---|
| NAS SMB session count under load | exactly 1 |
| Node→NAS SMB connections | 0 across all sampled nodes |
| Relay→NAS SMB connections | 0 across all relays |
| Master→relay HTTP traffic | Visible during deploy, sized roughly = bundle size × number of segments |
| Relay→node HTTP traffic | Visible during deploy, sized roughly = bundle size × nodes-per-segment |

Document the numbers in an operator runbook entry. Re-run after any topology change.

### 8.4 What If Validation Fails

Most common cause: a relay or node is misconfigured to access the NAS directly (e.g. an old SMB mapping left in place from manual testing). Run `net use` on the offending machine and remove stale mappings.

A subtler cause: the master service running under an account that also has interactive sessions on the NAS share. Disable interactive logins for the master service account.

---

## 9. SignalR and Persistence Changes

### 9.1 `Stage` Command Loses `SourceUrl`

```csharp
public sealed record Command(
    string CommandId,
    CommandAction Action,
    string? BundleId,
    string? Version);
    // SourceUrl removed in Phase 5; agent uses slice
```

The agent looks up its slice each transfer attempt:

```csharp
var sourceBase = _slice.Current.DataSource.Url;
var manifestUrl = $"{sourceBase}/content/bundles/{cmd.BundleId}/{cmd.Version}/manifest.json";
```

If `dataSource.url` is empty or invalid (uncommon — slice should always carry one), the agent reports the Stage intent `Failed` with detail "no valid dataSource in slice".

### 9.2 New `CacheWarm` Command Action

Per §5.2. The relay agent's StateMachineRunner gains a handler:

```csharp
case CommandAction.CacheWarm:
    await HandleCacheWarmAsync(cmd, ct);
    break;

private async Task HandleCacheWarmAsync(Command cmd, CancellationToken ct)
{
    try
    {
        await _relayCache.EnsureCachedAsync(cmd.BundleId!, cmd.Version!, ct);
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Complete, null));
    }
    catch (Exception ex)
    {
        await _hub.AckAsync(new CommandAck(cmd.CommandId, AckResult.Failed, ex.Message));
    }
    await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
}
```

Note that `CacheWarm` does not interact with the `BundleState` table — it operates on the cache, not on the agent's per-bundle state.

### 9.3 Intent Kind Expansion

`Intent.Kind` gains `CacheWarm`:

```csharp
public enum IntentKind { Deploy, Activate, Cancel, Verify, CacheWarm }
```

CacheWarm intents are first-class: persisted in the master snapshot, visible via `GET /api/intents`, can be cancelled by operator (which is rarely useful but supported).

### 9.4 Snapshot Schema Bump

`master-state.json` schemaVersion goes from Phase 3's 2 to 3, adding `CacheWarm` to the legal `intents[].kind` values. Migration: silent — old snapshots load fine.

---

## 10. Operator UI Updates

### 10.1 New Information

The Phase 3 UI showed agents grouped by segment. Phase 5 adds, per segment:

- The relay's identity and presence
- The relay's data-plane URL
- The relay's cache size (from `GET /api/cache/status` on the relay)
- Number of cached bundles
- Any CacheWarm intents in flight

### 10.2 New Endpoint Aggregation

The operator UI polls `GET /api/status` (existing) plus a new `GET /api/relays/status`:

```json
{
  "relays": [
    {
      "agentId":        "REL-A1",
      "segmentId":      "seg-A",
      "dataPlaneUrl":   "http://relay-a.local:8080",
      "presence":       "Online",
      "cache": {
        "diskFreeGB":    73,
        "diskTotalGB":   200,
        "entryCount":    4,
        "totalCachedGB": 117
      },
      "currentFills": [
        { "bundleId": "TerrainTextures", "version": "v42", "bytesPulled": 854624256, "bytesTotal": 1073741824 }
      ]
    }
  ]
}
```

The master collects this by querying each relay's `/api/cache/status` endpoint over HTTP, periodically (every 10 seconds), and caches the results. The operator UI gets the cached collection.

If a relay's status query fails, its entry shows `presence: "Unreachable"` and the cache fields are null.

---

## 11. Acceptance Tests

### 11.1 Topology Activation

| Test | Pass condition |
|---|---|
| Designate `REL-A1` as relay in site config; reload | `REL-A1`'s slice has `isRelay: true`; HTTP listener starts on declared port |
| Reload changing relay's `dataPlaneUrl` | Relay's listener stops on old port, starts on new port |
| Reload with `isRelay: false` for previously-relay agent | Listener stops; cache files left in place |
| Reload with two relays for one segment | 400 validation error; old config still in effect |

### 11.2 Slice and Failover

| Test | Pass condition |
|---|---|
| Agent in seg-A with relay online | Slice's `dataSource.url == relay-a.local:8080` |
| Agent in seg-A with relay offline | Slice's `dataSource.url == master.local:8080` |
| Relay flips Online → Offline | Affected agents receive ConfigUpdate within 5 seconds |
| Relay flaps (Online → Offline → Online within 1 second) | Coalesced into 0 or 1 ConfigUpdate per affected agent |
| Agent in master's own segment | Slice's `dataSource.url == master.local:8080` always |

### 11.3 Cascade Fill

| Test | Pass condition |
|---|---|
| First agent in seg-A requests bundle | NAS sees 1 SMB read; master cache fills; relay cache fills; agent receives bytes |
| 20 agents in seg-A request same bundle simultaneously | NAS sees 1 SMB read; relay cache fills once; 20 agents served from relay's cache |
| Two relays request same bundle from master simultaneously | NAS sees 1 SMB read; master cache fills once; both relays receive bytes |
| Agent's request to relay arrives while relay's fill is in flight | Agent's request awaits fill; receives bytes after fill completes |

### 11.4 Proactive Warming

| Test | Pass condition |
|---|---|
| Deploy to 20 agents in 1 non-master segment | CacheWarm intent sent to that segment's relay; relay cache fills; first agent's request hits warm cache |
| Deploy to 100 agents across 5 segments | 4 CacheWarm intents (one per non-master segment); all relays warm in parallel; first agent in each segment sees warm cache |
| Deploy where CacheWarm fails on one relay (e.g. master temporarily unreachable from relay) | Other segments' deploys continue; affected segment's agents fall back to master via slice failover |

### 11.5 Cache GC

| Test | Pass condition |
|---|---|
| Fill relay cache past `WatermarkPercent` | LRU eviction runs; cache size returns to under target |
| Eviction never evicts entry with `ActiveReads > 0` | While 10 agents are downloading bundle X, evicting X is skipped |
| `MinCacheAge` protects just-warmed entries | Recently filled entries (under 5 min old) skipped in eviction |
| Trash retention | Entries in `_trash/` older than `TrashRetentionHours` deleted |
| Recovery from `_trash/` | Operator manually moves a directory from `_trash/` back to `bundles/`; subsequent requests serve from it |

### 11.6 CAL Validation

| Test | Pass condition |
|---|---|
| `Get-SmbSession` on NAS during deploy | Exactly 1 session from master |
| `Get-SmbConnection` on sample of nodes | Empty result |
| `Get-SmbConnection` on each relay | Empty result |
| Kestrel access logs on relay show only intra-segment node IPs | Verified |

---

## 12. Implementation Sequence

1. **`IBundleSource` abstraction**. Extract Phase 4's NAS reader behind the new interface. Master uses `NasBundleSource`.
2. **`MasterBundleSource`** — HTTP GET from master, with byte-range resume internally. Tests using a stub master.
3. **Make `CacheCoordinator` source-agnostic**. Refactor to take `IBundleSource` in the constructor. Existing master tests still pass.
4. **Site-config validation additions** (§2.1). Tests for invalid topology.
5. **Slice computation with presence** (§2.2). Tests for online/offline cases, master-segment, master-co-located.
6. **Presence change → slice diff → ConfigUpdate**. Tests via simulated relay connect/disconnect.
7. **`RelayDataPlaneHost` hosted service** — slice-driven Kestrel start/stop. Tests by mutating slice in process.
8. **Cache endpoint on relay** — reuses master's `MapGet /content/...` shape with relay's coordinator. Tests with real HTTP.
9. **`CacheWarm` command and intent kind**. Tests for dispatch, ack, persistence.
10. **Master sends CacheWarm in `POST /api/deploy`** when intent resolves to non-master-segment agents. Tests verify CacheWarm dispatch alongside Stage dispatches.
11. **`CountingFileResult`** for active-read refcount during serves. Tests verify refcount increments/decrements correctly.
12. **LRU eviction in `CacheCoordinator`** with skip rules. Unit tests under tight watermark.
13. **Trash cleanup hosted service**. Test with old directories.
14. **`GET /api/cache/status` on relay**, identical to master's. Smoke test.
15. **Master's `GET /api/relays/status`** aggregator. Tests with mocked relay responses.
16. **Operator UI update** — per-segment relay panel.
17. **End-to-end Phase 5 acceptance tests** (§11).
18. **CAL validation procedure** (§8.2) executed by operator with documentation captured in runbook.

After step 18, Phase 5 is complete. Phase 6 (cooperative safe-window) builds on top without further topology changes.

---

## 13. Open Questions for Implementation

A few decisions to lock before coding:

- **Master cache GC enable flag in Phase 5**: I've put the code behind `Cache.GcEnabled` (default false on master, true on relays). Tell me if you'd rather enable it on master too in Phase 5 — same code, same behaviour, no real downside other than the master needing tuned `MaxCacheGB`. My default is "wait for Phase 11 and the dry-run API."

- **CacheWarm intent visibility**: I've made CacheWarm a first-class intent kind, visible in `/api/intents` and the operator UI alongside Deploy intents. Some operators may find the UI noisier this way; alternative is to make CacheWarm an internal master-side state not exposed as intents. My default is "expose it" — debugging beats tidiness.

- **`MinCacheAgeMinutes` default of 5**: protects against thrashing under tight watermarks. Set lower (1 minute) for very high churn; higher (15 min) for stable workloads. Reasonable default? Tell me.

- **Relay cache deduplication with `versions/`**: when a relay is using a bundle locally AND serving it, two copies on disk. I've left it as-is; tell me if you'd want a symlink-based dedup. My default is "accept the duplication, revisit if disk becomes painful."

- **Failover detection latency**: I've throttled presence-change-driven ConfigUpdate to a 2-second coalescing window. Faster (instant) means more churn during flapping; slower (10s) means longer time before agents migrate to master after a relay dies. 2s is a defensible default; flag if you'd prefer different.

- **CacheWarm cancellation**: an operator can `DELETE /api/intents/{warmIntentId}` to cancel a CacheWarm. The relay's cache fill is cancelled and the fill state goes to NotCached. Agents requesting the bundle from that relay will trigger a fresh fill. Confirm acceptable.

These are minor; flag preferences and the build can proceed.
