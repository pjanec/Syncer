# Production Additions from Test Design
## Cross-Reference Index

*Companion to all System Design and Test Design documents*
*C# / .NET 8 · May 2026*

*Updated after the back-port pass: items marked **[Merged]** are now in the system design documents. Items marked **[Already covered]** were present under a different name. Items marked **[Test design mismatch]** are contradictions where the test design assumed a different shape than the system design has — these are notes for updating the test design later.*

---

## 1. Purpose and How to Use This Document

This document records production-facing requirements that surfaced during test design and tracks their integration with the system design documents. A back-port pass has merged most additions; the remaining items either don't apply or are flagged for follow-up.

### 1.1 Status Tags

- **[Merged]** — addition is now in the system design document(s) referenced
- **[Already covered]** — present in system design under a different name; cross-reference noted
- **[Test design mismatch]** — test design assumed a different shape than system design. Reconcile in test design, not system design.
- **[Deferred]** — small item not back-ported in the current pass

### 1.2 Reading Order

§2 covers cross-cutting concerns. §3.1 through §3.11 cover per-phase additions. §4 covers schema-version bumps. §5 enumerates the test-only items that are deliberately not back-ported because they have no production presence. §6 enumerates discrepancies that should be reconciled in test designs. §7 is the maintenance protocol.

---

## 2. Cross-Cutting Production Requirements

All eight cross-cutting items merged into Architecture §22 in the back-port pass.

| Item | Status | Location |
|---|---|---|
| `TimeProvider` injection for time-driven behaviour | **[Merged]** | Architecture §22.1 |
| Structured JSON logging | **[Merged]** | Architecture §22.2 |
| `LOG_FILE={path}` on stdout | **[Merged]** | Architecture §22.3 |
| `Testing.Enabled` compile-time gate | **[Merged]** | Architecture §22.4 |
| `INasReader` / `INasWriter` abstractions | **[Merged]** | Architecture §22.5 |
| Configurable scheduler poll intervals | **[Merged]** | Architecture §22.6 |
| Absolute paths in configuration | **[Merged]** | Architecture §22.7 |
| `IHostApplicationLifetime` graceful shutdown | **[Merged]** | Architecture §22.8 |

---

## 3. Per-Phase Production Additions

### 3.1 Phase 1 (Publish, NAS Layout, Manifest)

No production additions from test design. Phase 1's test design only introduced test-only injection points (`syncpub --fail-after=`) and framework bootstrap. The publish CLI, NAS layout, and manifest schema as defined in Phase 1 system design need no additions.

### 3.2 Phase 2 (Master Skeleton, Agent State Machine, Stub Transfer)

| Item | What it is | Status |
|---|---|---|
| Cross-cutting requirements cross-reference | Phase 2 calls out which Architecture §22 items first take effect here. | **[Merged]** Phase 2 §1.4 |
| Snapshot period configurable | Master's snapshot period via `Snapshot.IntervalSeconds`. Default 60 s production. | **[Already covered]** Phase 2 §2.1 already shows `"Snapshot": { "Path": "...", "IntervalSeconds": 60 }`. Test design naming was `PeriodSeconds`; reconcile in test design. |
| Master snapshot includes intent state | Snapshot persists in-flight intents for restart resumption. | **[Already covered]** Phase 2 §6.1 |
| Agent `BundleState` SQLite table | Per-bundle state persisted in `agent.db`. | **[Already covered]** Phase 2 §6.3 (table `BundleState`) |
| `IHostApplicationLifetime` shutdown handler | Both processes wire the lifetime protocol; `POST /api/test/shutdown` invokes it in tests. | **[Merged]** Phase 2 §1.4 (cross-ref to Architecture §22.8) |

### 3.3 Phase 3 (Site Config, Identity, Membership)

| Item | What it is | Status |
|---|---|---|
| `POST /api/bundles/rescan` | Operator-callable endpoint to make newly-published bundles visible mid-runtime. | **[Merged]** Phase 3 §6 (table + detailed section) |
| `AgentSlice` SQLite persistence | Agent persists received slice. | **[Already covered]** Phase 3 §7.2 |
| `Deregister` SignalR command | Master → agent on removal from config. | **[Already covered]** Phase 3 system design |
| `ConfigUpdate` SignalR command | Slice-diff-driven push. | **[Already covered]** Phase 3 §5.1 |

### 3.4 Phase 4 (DirectHttp, Master Cache, Zip Extract)

| Item | What it is | Status |
|---|---|---|
| `POST /api/cache/evict` operator endpoint | Recovery-only single-entry eviction (not GC). | **[Merged]** Phase 4 §3.5 |
| `POST /api/verify` operator endpoint | Re-verify Active bundle against manifest. | **[Merged]** Phase 4 §3.6 |
| `TransferState` SQLite table | Per-transfer progress for byte-range resume. | **[Already covered]** Phase 2 §6.3 has table `TransferJob` — same concept, different name. Test design should be renamed. |
| Master cache `_fill/`, `_trash/` layout | Atomic move; trash for evicted entries. | **[Already covered]** Phase 4 §2.2 |
| `.nas-reads.json` sidecar | Per-cache-entry `upstreamReadCount` counter; CAL invariant verifiable. | **[Merged]** Phase 4 §2.2 |
| Verifying state extracts + verifies in one pass | Single-pass replaces Phase 2's whole-zip hash. | **[Already covered]** Phase 4 §5 |
| Junction → `extracted/` subdir | Activation target is `versions/{id}/{ver}/extracted/`. | **[Already covered]** Phase 4 §5.3 |

### 3.5 Phase 5 (Segment Relays, Cascade)

| Item | What it is | Status |
|---|---|---|
| `GET /api/relays/status` | Operator-visible aggregated relay status. | **[Already covered]** Phase 5 §10.2 |
| `CacheWarm` SignalR command and intent | Pre-fills relay cache. | **[Already covered]** Phase 5 §5, §9.3 |
| Slice `DataSource` field | `{kind, url, relayAgentId?}`. | **[Already covered]** Phase 5 §2 |
| 2-second slice update throttle | Coalesces presence-driven pushes. | **[Already covered]** Phase 5 §2.3 |
| Relay cache layout (mirrors master) | Same `bundles/`, `_fill/`, `_trash/`. | **[Already covered]** Phase 5 §3.1 |
| `.upstream-reads.json` sidecar generalization | Phase 4's `.nas-reads.json` generalized with `upstreamKind` field. | **[Merged]** Phase 5 §3.1 |
| `IBundleSource` abstraction | Master uses `NasBundleSource`, relay uses `MasterBundleSource`. | **[Already covered]** Phase 5 §3.2 |

### 3.6 Phase 6 (Cooperative Safe-Window)

| Item | Status | Location |
|---|---|---|
| `PendingActivate` SQLite table | **[Already covered]** | Phase 6 §6.4 |
| `_windowFlags` ephemeral on master | **[Already covered]** | Phase 6 §3.3, §4.4 |
| One-way `SignalSafeWindow(true)` | **[Already covered]** | Phase 6 §7.1 |
| `signalSent` field in SafeWindowResponse | **[Already covered]** | Phase 6 §8.1 |
| `agentSwapEligible` / reason fields | **[Already covered]** | Phase 6 §8.1 |
| Empty-LN-set vacuous AND | **[Already covered]** | Phase 6 §5.1 |
| `GET /api/safe-window/pending` | **[Already covered]** | Phase 6 §8.2 |
| `GET /api/safe-window/status` | **[Already covered]** | Phase 6 §8.3 |

### 3.7 Phase 7 (Chunked Huge-File)

| Item | Status | Location |
|---|---|---|
| `ChunkState` SQLite table | **[Already covered]** | Phase 7 §6.1 |
| `ChunkedHugeFile` config section | **[Already covered]** | Phase 7 §8.1 |
| Engine selection by container | **[Already covered]** | Phase 7 §5.2 |
| `groupHash` as Merkle root | **[Already covered]** | Phase 7 §4.3 |
| Master is chunk-unaware | **[Already covered]** | Phase 7 §6.4 |
| Sparse pre-allocation on agent | **[Already covered]** | Phase 7 §3.5 |

### 3.8 Phase 8 (Recordings)

| Item | What it is | Status |
|---|---|---|
| Recording session model | Test design: "recording-{sessionId}" pseudo-bundle with bundle-shaped manifest. System design: per-LN `{logicalNodeId}.zip` files in `Recordings/{sessionId}/`. | **[Test design mismatch]** System design (§5.1) is canonical. |
| `finalizationMode` field | Test design `Normal`/`Forced`. | **[Already covered]** System design has `status: "Complete" \| "Partial"` in `_session.json` (§4.3) — same concept, different name. |
| `/api/recordings/start/append/finalize` endpoints | Test design's session-lifecycle endpoints. | **[Test design mismatch]** System design uses `POST /api/recordings` (declaration) + `PUT /content/recordings/{sid}/{ln}/chunks/{n}` (data plane). |
| Replay-as-deploy | Replay creates a Deploy intent. | **[Already covered]** Phase 8 §7 |
| In-progress recordings ephemeral | Master crash mid-session loses the session. | **[Already covered]** Phase 8 §5.3 |
| Agent recording-cache structure and GC | Local cache; LRU eviction. | **[Already covered]** Phase 8 §6.2, §9 |

### 3.9 Phase 9 (Two-Phase Commit, Sessions)

| Item | What it is | Status |
|---|---|---|
| Transaction concept + state machine | `Preparing → Ready → Committing → Complete` plus branches. | **[Already covered]** Phase 9 §3, §6 |
| Transaction state persisted | Restart-resumable. | **[Already covered]** Phase 9 §11.3 |
| `transactionId` linking on intents | Child intents reference parent. | **[Already covered]** Phase 9 §3.2 |
| `DeployRequest.failurePolicy` | `Independent` / `RollbackAll` / `OperatorIntervention`. | **[Already covered]** Phase 9 §4.1 |
| `GET /api/transactions[/{id}]` | Transaction observability. | **[Already covered]** Phase 9 §12.1 |
| Transaction operator-resolution | Test: `POST /api/transactions/{id}/resolve` with `Proceed`/`Cancel`. System: three endpoints (`DELETE`, `POST .../commit?force=true`, `POST .../rollback`). | **[Test design mismatch]** System design's three-endpoint approach is canonical. |
| Session-readiness gating | Test: `POST /api/sessions/start`. System: `GET /api/groups/{groupId}/readiness`. | **[Test design mismatch]** System design's polled-readiness model is canonical. Phase 9 §7. |
| Cooperative + RollbackAll rejection | Validated at deploy creation time. | **[Already covered]** Phase 9 §2.3, §8.3 |
| `requiredForSession` latest-version semantics | Only latest version's flag counts. | **[Already covered]** Phase 9 §7.2 |

### 3.10 Phase 10 (Fleet Sync Window)

| Item | What it is | Status |
|---|---|---|
| Site config `fleetSyncWindow` | Wall-clock window. | **[Already covered]** Phase 10 §9.1. Test design's `schedules[]` array + cron differs; test design should align. |
| Throttling mechanism | Test: `perSegmentStaggerSeconds` (time-based). System: `maxConcurrentPerSegment` (concurrency limit). | **[Test design mismatch]** System design's semaphore model is canonical. |
| Mutual exclusion mechanism | Test: `deferOnActiveSession` config flag (soft defer). System: 409-on-active-groups (strict gate). | **[Test design mismatch]** System design's strict-gate model is canonical (Phase 10 §7). |
| `GET /api/fleet-sync-mode` / `/preview` | Production observability. | **[Already covered]** Phase 10 §11.2, §11.3 |
| Window expiry semantics | New dispatches gated; in-flight continue. | **[Already covered]** Phase 10 §7.4 |

### 3.11 Phase 11 (Garbage Collection)

| Item | Status | Location |
|---|---|---|
| Three-scope GC architecture | **[Already covered]** | Phase 11 §2 |
| `POST /api/gc/preview` endpoint | **[Already covered]** | Phase 11 §6 |
| `POST /api/gc/run` endpoint | **[Already covered]** | Phase 11 §7 |
| Optional `previewId` binding on run | **[Merged]** | Phase 11 §7.1.1 |
| `GET /api/gc/status` | **[Already covered]** | Phase 11 §11 |
| Per-bundle `retentionCount` | **[Already covered]** | Phase 11 §5.1 |
| `requiredForSession` +1 retention bonus | **[Deferred]** Existing protections (latest, any Active, in-flight intents) already cover the case; +1 is belt-and-suspenders. Add if operational experience shows it's needed. |
| Active version unevictable on agents | **[Already covered]** | Phase 11 §3.1 |
| Master cache GC enabled by default | **[Already covered]** | Phase 11 §4.1 |
| `ChunkState` rows cleaned on eviction | **[Already covered]** | Phase 11 §9 |
| `_trash` retention | **[Already covered]** | Phase 11 §5.4, Phase 5 §7.4 |
| GC runs non-cancellable | **[Already covered]** | Phase 11 §7.4 |
| GC doesn't touch recordings | **[Already covered]** | Phase 11 §5.3 |

---

## 4. API Spec Summary Table Updates

| Item | Status |
|---|---|
| Added: `POST /api/bundles/rescan` | **[Merged]** API spec §15 |
| Added: `GET /api/transactions`, `GET /api/transactions/{id}`, `DELETE /api/transactions/{id}`, `POST .../commit`, `POST .../rollback` | **[Merged]** API spec §15 |
| Added: `GET /api/groups/{groupId}/readiness` | **[Merged]** API spec §15 |
| Added: `GET /api/fleet-sync-mode`, `GET /api/fleet-sync-mode/preview` | **[Merged]** API spec §15 |
| Added: `GET /api/safe-window/pending`, `GET /api/safe-window/status` | **[Merged]** API spec §15 |
| Added: `GET /api/relays/status`, `GET /api/cache/status` | **[Merged]** API spec §15 |
| Added: `POST /api/cache/evict`, `POST /api/verify` | **[Merged]** API spec §15 |
| Added: `GET /api/config`, `GET /api/gc/status` | **[Merged]** API spec §15 |

---

## 5. Test-Only Items (Excluded From Back-Port)

These items live in test designs only, gated by `Testing.Enabled`, physically absent from production binaries.

| Category | Examples |
|---|---|
| Test-only HTTP endpoints | `/api/test/health`, `/api/test/state/master`, `/api/test/state/agent`, `/api/test/diagnostic-bundle`, `/api/test/trace/intent/{id}`, `/api/test/time/set`, `/api/test/time/get`, `/api/test/inject/network-failure`, `/api/test/inject/network-recovery`, `/api/test/cache/evict`, `/api/test/force-snapshot`, `/api/test/shutdown` |
| Test-only injection middleware | `NetworkFailureRule` with all match types and patterns |
| Test-only config knobs | `Cache.NasReadDelayMs`, `Cache.UpstreamReadDelayMs`, fake-app polling interval, accelerated `MinCacheAgeMinutes`, shorter `TrashRetentionHours`, etc. |
| Test-only test helpers | `StrayProcessKiller`, `TestFsLayout`, `BundleFactory`, `SparseBundleFactory`, `RecordingDataGenerator`, all `Prepared*` helpers |
| Test-only process types | `FakeApp.dll`, test-only secondary Kestrel listener for `/api/test/*` |
| Test-only types in production binaries | `TestTimeProvider` subclass — conditionally registered when `Testing.Enabled` is true |
| Test-only data | `_artifacts/`, `nas-snapshot/`, diagnostic-bundle JSON files |

Production binaries (`dotnet publish -c Release` without `TESTING_ENABLED`) have none of these.

---

## 6. Open Items Requiring Test-Design Reconciliation

The back-port pass surfaced contradictions where the test design assumed a different shape than the system design. These needed updating **in the test designs**, not the system designs. **All seven reconciliations are now complete** — see the per-row references for where each was applied in the rewritten test designs.

| Test design item | System design has | Resolution direction | Status |
|---|---|---|---|
| `Snapshot.PeriodSeconds` config name | `Snapshot.IntervalSeconds` | Rename in Phase 2 test design. | **[Merged]** — Phase 2 test design renamed throughout to `IntervalSeconds`. |
| `TransferState` SQLite table name | `TransferJob` table exists (Phase 2 §6.3). | Rename in Phase 4 test design. | **[Merged]** — Phase 4 test design renamed throughout to `TransferJob`. |
| Phase 8 "recording-{sessionId}" pseudo-bundle and bundle-shaped manifest with `POST /api/recordings/start/append/finalize` endpoints | Per-LN `{logicalNodeId}.zip` files in `Recordings/{sessionId}/`; `POST /api/recordings` declaration + per-chunk PUT data plane; `_session.json` with `status: Complete/Partial`. | Rewrite Phase 8 test design to drive per-LN uploads via the documented data plane, assert on per-LN zips, check `_session.json` for `Partial` status (mapping test design's `Forced` finalizationMode). | **[Merged]** — Phase 8 test design fully rewritten. New model in §2.1–2.7; `DeclareRecordingAsync` driver in §4.1; per-LN end-to-end test in §7.1; finalize-with-Partial test in §7.2; locked decisions in §11 spell out the per-LN model and the `Complete`/`Partial` status mapping. |
| Phase 9 `POST /api/sessions/start` (session-readiness gate) | `GET /api/groups/{groupId}/readiness` (polled by external session manager) | Rewrite Phase 9 test design to poll readiness rather than calling a non-existent sessions/start endpoint. | **[Merged]** — Phase 9 test design rewritten to use the readiness-polling model. |
| Phase 9 `POST /api/transactions/{id}/resolve` with `{ resolution: "Proceed" \| "Cancel" }` | Three endpoints: `DELETE /api/transactions/{id}` (cancel), `POST /api/transactions/{id}/commit?force=true` (proceed despite missing), `POST /api/transactions/{id}/rollback` | Rewrite Phase 9 test design to call the specific endpoint per scenario. | **[Merged]** — Phase 9 test design rewritten to call the three canonical endpoints; see Phase 9 §6 and §11. |
| Phase 10 `perSegmentStaggerSeconds` (time-based stagger) | `maxConcurrentPerSegment` (semaphore concurrency limit) | Rewrite Phase 10 test design throttle tests to verify concurrency-count behaviour, not stagger timing. | **[Merged]** — Phase 10 test design §7.3 verifies semaphore concurrency-count behaviour; §9.3 and §11 describe the concurrency-limit model. |
| Phase 10 `deferOnActiveSession: true` config flag (soft defer) | 409-on-active-groups (strict mutual exclusion) | Rewrite Phase 10 test design mutual-exclusion tests to verify: `POST /api/fleet-sync-mode {enabled: true}` fails with 409 when any agent has `currentGroupId`; `POST /api/membership` fails with 409 when fleet sync is on. | **[Merged]** — Phase 10 test design §7.4 verifies strict 409 behaviour for both directions; §11 documents the strict-gate decision. |

Per §7's maintenance protocol these entries could now be removed entirely; they're retained with `[Merged]` tags so a reader of an older copy of this index can trace where each reconciliation went.

---

## 7. Maintenance Notes

This document is the canonical pointer to test-design-driven production additions and to remaining discrepancies. Three events terminate an entry:

1. **The item is back-ported.** Mark `[Merged]` with the system design section reference.
2. **The item is confirmed present elsewhere.** Mark `[Already covered]` with reference.
3. **The discrepancy is reconciled** by updating the test design. Remove from §6.

New entries are added here whenever future test design work surfaces production-facing requirements not in the system designs.
