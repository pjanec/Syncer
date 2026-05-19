# Sync System — Task Tracker
**Task Details:** [TASK-DETAIL.md](TASK-DETAIL.md)

---

## Phase 1: Schema, NAS Layout, and Publish Gate
**Design:** [phase1_design.md](phase1_design.md) | **Test Design:** [phase1_test_design.md](phase1_test_design.md)
**Goal:** Deliver the static, offline side of the system — manifest schema, NAS directory layout, publish gate protocol, `syncpub` CLI, manifest validator, test framework foundation, and all Phase 1 integration tests.

- [x] **SYN-P1-001** Solution and Project Bootstrap → [details](TASK-DETAIL.md#syn-p1-001-solution-and-project-bootstrap)
- [x] **SYN-P1-002** Bundle Manifest Schema → [details](TASK-DETAIL.md#syn-p1-002-bundle-manifest-schema)
- [x] **SYN-P1-003** NAS Directory Layout → [details](TASK-DETAIL.md#syn-p1-003-nas-directory-layout)
- [x] **SYN-P1-004** Publish Gate Protocol → [details](TASK-DETAIL.md#syn-p1-004-publish-gate-protocol)
- [x] **SYN-P1-005** `syncpub` CLI Tool → [details](TASK-DETAIL.md#syn-p1-005-syncpub-cli-tool)
- [x] **SYN-P1-006** Manifest Validator → [details](TASK-DETAIL.md#syn-p1-006-manifest-validator)
- [x] **SYN-P1-007** Test Framework Foundation → [details](TASK-DETAIL.md#syn-p1-007-test-framework-foundation)
- [x] **SYN-P1-008** Phase 1 Integration Tests → [details](TASK-DETAIL.md#syn-p1-008-phase-1-integration-tests)

---

## Phase 2: Master Skeleton, Agent State Machine, Stub Transfer
**Design:** [phase2_design.md](phase2_design.md) | **Test Design:** [phase2_test_design.md](phase2_test_design.md)
**Goal:** Deliver the first two living processes — the ASP.NET Core master (SignalR hub, REST API, data-plane HTTP, JSON snapshot) and the Windows-service agent (SignalR client, SQLite state machine, stub transfer, atomic activation) — plus the operator monitoring page and an end-to-end happy-path deploy flow, underpinned by the Phase 2 test framework additions and integration test suite.

- [x] **SYN-P2-001** Master Process Skeleton → [details](TASK-DETAIL.md#syn-p2-001-master-process-skeleton)
- [x] **SYN-P2-002** Agent Registration and Presence → [details](TASK-DETAIL.md#syn-p2-002-agent-registration-and-presence)
- [x] **SYN-P2-003** Bundle Registry REST API → [details](TASK-DETAIL.md#syn-p2-003-bundle-registry-rest-api)
- [x] **SYN-P2-004** Deploy Intent REST API → [details](TASK-DETAIL.md#syn-p2-004-deploy-intent-rest-api)
- [x] **SYN-P2-005** Agent State Machine → [details](TASK-DETAIL.md#syn-p2-005-agent-state-machine)
- [x] **SYN-P2-006** Stub Transfer Engine → [details](TASK-DETAIL.md#syn-p2-006-stub-transfer-engine)
- [x] **SYN-P2-007** Atomic Activation → [details](TASK-DETAIL.md#syn-p2-007-atomic-activation)
- [x] **SYN-P2-008** Master In-Memory State with JSON Snapshots → [details](TASK-DETAIL.md#syn-p2-008-master-in-memory-state-with-json-snapshots)
- [x] **SYN-P2-009** Operator Monitoring Page → [details](TASK-DETAIL.md#syn-p2-009-operator-monitoring-page)
- [x] **SYN-P2-010** Test Framework Phase 2 Additions → [details](TASK-DETAIL.md#syn-p2-010-test-framework-phase-2-additions)
- [x] **SYN-P2-011** Phase 2 Integration Tests → [details](TASK-DETAIL.md#syn-p2-011-phase-2-integration-tests)

---

## Phase 3: Site Configuration, Identity Mapping, Group Membership
**Design:** [phase3_design.md](phase3_design.md) | **Test Design:** [phase3_test_design.md](phase3_test_design.md)
**Goal:** Deliver the topology layer — canonical `site-config.json` on master, per-agent slice computation and `ConfigUpdate` push, two-tier identity mapping (`agentId` ↔ `logicalNodeIds`), extended deploy targeting (Fleet/Agent/LogicalNode/Group/Capability), group membership with auto-deploy on join, `bundles.ensured` enforcement, segment-grouped operator UI, and the complete Phase 3 test framework additions and integration test suite.

- [x] **SYN-P3-001** Site-Config Schema and Loading → [details](TASK-DETAIL.md#syn-p3-001-site-config-schema-and-loading)
- [x] **SYN-P3-002** Per-Agent Slice Computation and ConfigUpdate Push → [details](TASK-DETAIL.md#syn-p3-002-per-agent-slice-computation-and-configupdate-push)
- [x] **SYN-P3-003** Two-Tier Identity Mapping → [details](TASK-DETAIL.md#syn-p3-003-two-tier-identity-mapping)
- [x] **SYN-P3-004** Extended Deploy Targeting → [details](TASK-DETAIL.md#syn-p3-004-extended-deploy-targeting)
- [x] **SYN-P3-005** Group Membership → [details](TASK-DETAIL.md#syn-p3-005-group-membership)
- [x] **SYN-P3-006** `bundles.ensured` Mechanism → [details](TASK-DETAIL.md#syn-p3-006-bundlesensured-mechanism)
- [x] **SYN-P3-007** Operator UI Topology View → [details](TASK-DETAIL.md#syn-p3-007-operator-ui-topology-view)
- [x] **SYN-P3-008** Test Framework Phase 3 Additions → [details](TASK-DETAIL.md#syn-p3-008-test-framework-phase-3-additions)
- [x] **SYN-P3-009** Phase 3 Integration Tests → [details](TASK-DETAIL.md#syn-p3-009-phase-3-integration-tests)

---

## Phase 4: DirectHttp Transfer, Master Pull Cache, Zip Extraction
**Design:** [phase4_design.md](phase4_design.md) | **Test Design:** [phase4_test_design.md](phase4_test_design.md)
**Goal:** Deliver the real DirectHttp transfer engine (byte-range resume, retry policy), the master pull cache (on-disk sentinel atomicity, fill coalescing, byte-range serving), stream-extract-verify pipeline (per-file SHA-256 in single pass), failure injection middleware for testing, and the complete Phase 4 integration test suite demonstrating the CAL property (N agents → 1 NAS read).

- [x] **SYN-P4-001** Master Pull Cache — On-Disk Structure and Sentinel Atomicity → [details](TASK-DETAIL.md#syn-p4-001-master-pull-cache--on-disk-structure-and-sentinel-atomicity)
- [x] **SYN-P4-002** Concurrent Request Coalescing on Master → [details](TASK-DETAIL.md#syn-p4-002-concurrent-request-coalescing-on-master)
- [x] **SYN-P4-003** Master Data-Plane Byte-Range Serving from Cache → [details](TASK-DETAIL.md#syn-p4-003-master-data-plane-byte-range-serving-from-cache)
- [x] **SYN-P4-004** DirectHttp Transfer Engine on Agent → [details](TASK-DETAIL.md#syn-p4-004-directhttp-transfer-engine-on-agent)
- [x] **SYN-P4-005** Stream-Extract-Verify Pipeline on Agent → [details](TASK-DETAIL.md#syn-p4-005-stream-extract-verify-pipeline-on-agent)
- [x] **SYN-P4-006** NAS→Cache Fill Pipeline on Master → [details](TASK-DETAIL.md#syn-p4-006-nascache-fill-pipeline-on-master)
- [x] **SYN-P4-007** Failure Injection Middleware (Test-Only) → [details](TASK-DETAIL.md#syn-p4-007-failure-injection-middleware-test-only)
- [x] **SYN-P4-008** Test Framework Phase 4 Additions → [details](TASK-DETAIL.md#syn-p4-008-test-framework-phase-4-additions)
- [x] **SYN-P4-009** Phase 4 Integration Tests → [details](TASK-DETAIL.md#syn-p4-009-phase-4-integration-tests)
- [x] **SYN-P4-010** Verify Command and Endpoint → [details](TASK-DETAIL.md#syn-p4-010-verify-command-and-endpoint)


---

## Phase 5: Cascading via Segment Relays
**Design:** [phase5_design.md](phase5_design.md) | **Test Design:** [phase5_test_design.md](phase5_test_design.md)
**Goal:** Deliver the full relay cascade layer — relay role activation (agent with `isRelay:true` starts data-plane Kestrel listener and relay pull cache), cascade fill path (relay pulls from master via `MasterBundleSource`; non-relay agents pull from relay; NAS sees exactly 1 SMB session), presence-aware slice computation (`dataSource.url` points to segment relay when `Online`, falls back to master when `Unreachable`; `ConfigUpdate` fires on relay presence change with 2-second coalescing), proactive relay cache warming (`CacheWarm` command dispatched to relay in parallel with agent `Stage` commands), relay cache disk-watermark LRU GC, CAL validation helpers and operational runbook, and the complete Phase 5 test framework additions and integration test suite.

- [x] **SYN-P5-001** Relay Data-Plane HTTP Listener → [details](TASK-DETAIL.md#syn-p5-001-relay-data-plane-http-listener)
- [x] **SYN-P5-002** Relay Pull Cache → [details](TASK-DETAIL.md#syn-p5-002-relay-pull-cache)
- [x] **SYN-P5-003** Presence-Aware Slice Computation → [details](TASK-DETAIL.md#syn-p5-003-presence-aware-slice-computation)
- [x] **SYN-P5-004** Cascade Fill Path → [details](TASK-DETAIL.md#syn-p5-004-cascade-fill-path)
- [x] **SYN-P5-005** Proactive Relay Cache Warming → [details](TASK-DETAIL.md#syn-p5-005-proactive-relay-cache-warming)
- [x] **SYN-P5-006** Relay Cache Disk-Watermark LRU GC → [details](TASK-DETAIL.md#syn-p5-006-relay-cache-disk-watermark-lru-gc)
- [x] **SYN-P5-007** CAL Validation → [details](TASK-DETAIL.md#syn-p5-007-cal-validation)
- [x] **SYN-P5-008** Test Framework Phase 5 Additions → [details](TASK-DETAIL.md#syn-p5-008-test-framework-phase-5-additions)
- [x] **SYN-P5-009** Phase 5 Integration Tests → [details](TASK-DETAIL.md#syn-p5-009-phase-5-integration-tests)
- [x] **SYN-P5-010** Relay Status Aggregator → [details](TASK-DETAIL.md#syn-p5-010-relay-status-aggregator)

---

## Phase 6: Cooperative Safe-Window Activation
**Design:** [phase6_design.md](phase6_design.md) | **Test Design:** [phase6_test_design.md](phase6_test_design.md)
**Goal:** Deliver the cooperative safe-window activation mechanism — the new `AwaitingSafeWindow` agent state, `POST /api/safe-window` endpoint, AND-fan-in semantics on master (all logical nodes mapped to an agent must report `windowOpen: true` before `SignalSafeWindow` fires), `SignalSafeWindow` SignalR push, `GET /api/safe-window/pending` app discovery endpoint, `GET /api/safe-window/status` operator endpoint, restart-durable intent survival, operator UI safe-window panel, the `FakeApp` process (new process type simulating the consuming app), and the complete Phase 6 test framework additions and integration test suite.

- [ ] **SYN-P6-001** AwaitingSafeWindow State in Agent State Machine → [details](TASK-DETAIL.md#syn-p6-001-awaitingsafewindow-state-in-agent-state-machine)
- [ ] **SYN-P6-002** POST /api/safe-window Endpoint → [details](TASK-DETAIL.md#syn-p6-002-post-apisafe-window-endpoint)
- [ ] **SYN-P6-003** AND Fan-In Semantics on Master → [details](TASK-DETAIL.md#syn-p6-003-and-fan-in-semantics-on-master)
- [ ] **SYN-P6-004** SignalSafeWindow SignalR Push (Master → Agent) → [details](TASK-DETAIL.md#syn-p6-004-signalsafewindow-signalr-push-master--agent)
- [ ] **SYN-P6-005** GET /api/safe-window/pending Endpoint → [details](TASK-DETAIL.md#syn-p6-005-get-apisafe-windowpending-endpoint)
- [ ] **SYN-P6-006** Safe-Window Intent Survival Across Restarts → [details](TASK-DETAIL.md#syn-p6-006-safe-window-intent-survival-across-restarts)
- [ ] **SYN-P6-007** Operator UI Safe-Window Panel → [details](TASK-DETAIL.md#syn-p6-007-operator-ui-safe-window-panel)
- [ ] **SYN-P6-008** FakeApp Process → [details](TASK-DETAIL.md#syn-p6-008-fakeapp-process)
- [ ] **SYN-P6-009** Test Framework Phase 6 Additions → [details](TASK-DETAIL.md#syn-p6-009-test-framework-phase-6-additions)
- [ ] **SYN-P6-010** Phase 6 Integration Tests → [details](TASK-DETAIL.md#syn-p6-010-phase-6-integration-tests)
- [ ] **SYN-P6-011** AwaitingSafeWindow Staleness Checker → [details](TASK-DETAIL.md#syn-p6-011-awaitingsafewindow-staleness-checker)

---

## Phase 7: Chunked Huge-File Transfer
**Design:** [phase7_design.md](phase7_design.md) | **Test Design:** [phase7_test_design.md](phase7_test_design.md)
**Goal:** Deliver the `ChunkedHugeFileEngine` on the agent (parallel chunk downloads via `SemaphoreSlim`, per-task `FileStream` at chunk offsets, configurable parallelism default 4), `ChunkState` SQLite table (per-chunk verification state, survives restart, schema migration from Phase 2), per-chunk SHA-256 streaming verification, resume from last verified chunk (verified chunks never re-downloaded), final Merkle-root check (groupHash gate before Staged), chunk retry policy with operator-message warning on exhaustion, `SparseBundleFactory` test helper (`FSCTL_SET_SPARSE` for huge declared-size files at near-zero actual disk cost), and the complete Phase 7 test framework additions and integration test suite.

- [ ] **SYN-P7-001** ChunkedHugeFileEngine on Agent → [details](TASK-DETAIL.md#syn-p7-001-chunkedhugefileengine-on-agent)
- [ ] **SYN-P7-002** ChunkState SQLite Table → [details](TASK-DETAIL.md#syn-p7-002-chunkstate-sqlite-table)
- [ ] **SYN-P7-003** Per-Chunk Download and Verification → [details](TASK-DETAIL.md#syn-p7-003-per-chunk-download-and-verification)
- [ ] **SYN-P7-004** Resume from Last Verified Chunk → [details](TASK-DETAIL.md#syn-p7-004-resume-from-last-verified-chunk)
- [ ] **SYN-P7-005** Final Merkle-Root Check → [details](TASK-DETAIL.md#syn-p7-005-final-merkle-root-check)
- [ ] **SYN-P7-006** Chunk Retry and Corruption Handling → [details](TASK-DETAIL.md#syn-p7-006-chunk-retry-and-corruption-handling)
- [ ] **SYN-P7-007** SparseBundleFactory Test Helper → [details](TASK-DETAIL.md#syn-p7-007-sparsebundlefactory-test-helper)
- [ ] **SYN-P7-008** Test Framework Phase 7 Additions → [details](TASK-DETAIL.md#syn-p7-008-test-framework-phase-7-additions)
- [ ] **SYN-P7-009** Phase 7 Integration Tests → [details](TASK-DETAIL.md#syn-p7-009-phase-7-integration-tests)
- [ ] **SYN-P7-010** Basic POST /api/cache/evict Endpoint → [details](TASK-DETAIL.md#syn-p7-010-basic-post-apicacheevict-endpoint)

---

## Phase 8: Recordings Upload, Session Lifecycle, Replay
**Design:** [phase8_design.md](phase8_design.md) | **Test Design:** [phase8_test_design.md](phase8_test_design.md)
**Goal:** Deliver the first upward data-flow in the system — per-node recording zip staging on the agent, chunked upload (64 MB chunks, per-chunk SHA-256, resume across restarts) from node directly to master (no relay), master receive and NAS persist, session lifecycle (auto-create, per-node status tracking, finalize with `_session.json`), session listing and deletion with `EvictSession` broadcast, replay flow (agent downloads from master, extracts locally), node-local LRU GC for extracted recordings, and the complete Phase 8 test framework additions and integration test suite.

- [ ] **SYN-P8-001** Agent Recording Zip Staging → [details](TASK-DETAIL.md#syn-p8-001-agent-recording-zip-staging)
- [ ] **SYN-P8-002** Chunked Recording Upload → [details](TASK-DETAIL.md#syn-p8-002-chunked-recording-upload)
- [ ] **SYN-P8-003** Master Recording Receive and NAS Staging → [details](TASK-DETAIL.md#syn-p8-003-master-recording-receive-and-nas-staging)
- [ ] **SYN-P8-004** Session Lifecycle on Master → [details](TASK-DETAIL.md#syn-p8-004-session-lifecycle-on-master)
- [ ] **SYN-P8-005** Session Listing and Deletion → [details](TASK-DETAIL.md#syn-p8-005-session-listing-and-deletion)
- [ ] **SYN-P8-006** Replay Flow → [details](TASK-DETAIL.md#syn-p8-006-replay-flow)
- [ ] **SYN-P8-007** Node-Local LRU GC for Recordings → [details](TASK-DETAIL.md#syn-p8-007-node-local-lru-gc-for-recordings)
- [ ] **SYN-P8-008** Upload Resume Across Restarts → [details](TASK-DETAIL.md#syn-p8-008-upload-resume-across-restarts)
- [ ] **SYN-P8-009** Test Framework Phase 8 Additions → [details](TASK-DETAIL.md#syn-p8-009-test-framework-phase-8-additions)
- [ ] **SYN-P8-010** Phase 8 Integration Tests → [details](TASK-DETAIL.md#syn-p8-010-phase-8-integration-tests)
- [ ] **SYN-P8-011** Operator UI Sessions Panel → [details](TASK-DETAIL.md#syn-p8-011-operator-ui-sessions-panel)

---

## Phase 9: Coordinated Deployment (Two-Phase Commit) and Session-Ready Gating
**Design:** [phase9_design.md](phase9_design.md) | **Test Design:** [phase9_test_design.md](phase9_test_design.md)
**Goal:** Deliver the two-phase commit coordinator — `DeploymentTransaction` aggregate (one bundle, one version, many agents; `Pending→Preparing→ReadyToCommit→Committing→Complete` lifecycle with `PrepareFailed`/`AwaitingOperator`/`CommitFailed`/`RollingBack`/`RolledBack`/`Cancelled` branches), parallel Prepare dispatch that waits for all agents to reach `ReadyToActivate`, simultaneous `Activate` dispatch when all prepared, configurable failure policy (`RollbackAll` or `OperatorIntervention`), agent-side `Rollback` command (repoints junction to previous version per Phase 4 retention), session-ready gating (`GET /api/groups/{groupId}/readiness`), full transaction REST API (`/api/transactions`), and the complete Phase 9 test framework additions and integration test suite.

- [ ] **SYN-P9-001** DeploymentTransaction Aggregate → [details](TASK-DETAIL.md#syn-p9-001-deploymenttransaction-aggregate)
- [ ] **SYN-P9-002** Prepare Phase Dispatch → [details](TASK-DETAIL.md#syn-p9-002-prepare-phase-dispatch)
- [ ] **SYN-P9-003** ReadyToActivate Agent State → [details](TASK-DETAIL.md#syn-p9-003-readytoactivate-agent-state)
- [ ] **SYN-P9-004** Simultaneous Activate Dispatch → [details](TASK-DETAIL.md#syn-p9-004-simultaneous-activate-dispatch)
- [ ] **SYN-P9-005** RollbackAll Failure Policy → [details](TASK-DETAIL.md#syn-p9-005-rollbackall-failure-policy)
- [ ] **SYN-P9-006** OperatorIntervention Failure Policy → [details](TASK-DETAIL.md#syn-p9-006-operatorintervention-failure-policy)
- [ ] **SYN-P9-007** Rollback Mechanism on Agent → [details](TASK-DETAIL.md#syn-p9-007-rollback-mechanism-on-agent)
- [ ] **SYN-P9-008** Session-Ready Gating → [details](TASK-DETAIL.md#syn-p9-008-session-ready-gating)
- [ ] **SYN-P9-009** Transaction REST API → [details](TASK-DETAIL.md#syn-p9-009-transaction-rest-api)
- [ ] **SYN-P9-010** Test Framework Phase 9 Additions → [details](TASK-DETAIL.md#syn-p9-010-test-framework-phase-9-additions)
- [ ] **SYN-P9-011** Phase 9 Integration Tests → [details](TASK-DETAIL.md#syn-p9-011-phase-9-integration-tests)
- [ ] **SYN-P9-012** Operator UI Transactions Panel → [details](TASK-DETAIL.md#syn-p9-012-operator-ui-transactions-panel)

---

## Phase 10: Fleet Sync Window Scheduler
**Design:** [phase10_design.md](phase10_design.md) | **Test Design:** [phase10_test_design.md](phase10_test_design.md)
**Goal:** Deliver the `FleetSyncMode` global gate (boolean master state, thread-safe `IFleetSyncModeService`, persisted in snapshot schema v5), `GET /api/fleet-sync-mode` and `POST /api/fleet-sync-mode` endpoints, `FleetSyncScheduler` hosted service reading `operational.fleetSyncWindow` from site config, `TimeProvider` injection and compile-gated `POST /api/test/time/set` / `GET /api/test/time` endpoints for time-controllable tests, auto-deploy scan on gate enable (`FleetSyncDispatcher` creating Background-priority Deploy intents for agents missing latest Fleet/Capability-scoped bundle versions), `SegmentDispatchQueue` with per-segment `SemaphoreSlim` concurrency limits and relay pre-warming via `CacheWarm`, bidirectional mutual exclusion with group membership (both 409 directions), window-end behaviour (`stopAtWindowEnd` flag, Pending intents survive by default), operator UI fleet sync banner and progress pane, and the complete Phase 10 test framework additions and integration test suite.

- [ ] **SYN-P10-001** FleetSyncMode Gate State → [details](TASK-DETAIL.md#syn-p10-001-fleetsyncrmode-gate-state)
- [ ] **SYN-P10-002** POST /api/fleet-sync-mode Toggle Endpoint → [details](TASK-DETAIL.md#syn-p10-002-post-apifleet-sync-mode-toggle-endpoint)
- [ ] **SYN-P10-003** Scheduled Window Trigger → [details](TASK-DETAIL.md#syn-p10-003-scheduled-window-trigger)
- [ ] **SYN-P10-004** TimeProvider Injection for Time-Controllable Tests → [details](TASK-DETAIL.md#syn-p10-004-timeprovider-injection-for-time-controllable-tests)
- [ ] **SYN-P10-005** Auto-Deploy on Gate Enable → [details](TASK-DETAIL.md#syn-p10-005-auto-deploy-on-gate-enable)
- [ ] **SYN-P10-006** Throttled Cross-Segment Dispatch → [details](TASK-DETAIL.md#syn-p10-006-throttled-cross-segment-dispatch)
- [ ] **SYN-P10-007** Mutual Exclusion With Sessions → [details](TASK-DETAIL.md#syn-p10-007-mutual-exclusion-with-sessions)
- [ ] **SYN-P10-008** Window-End Behaviour → [details](TASK-DETAIL.md#syn-p10-008-window-end-behaviour)
- [ ] **SYN-P10-009** Operator UI Fleet Sync Panel → [details](TASK-DETAIL.md#syn-p10-009-operator-ui-fleet-sync-panel)
- [ ] **SYN-P10-010** Test Framework Phase 10 Additions → [details](TASK-DETAIL.md#syn-p10-010-test-framework-phase-10-additions)
- [ ] **SYN-P10-011** Phase 10 Integration Tests → [details](TASK-DETAIL.md#syn-p10-011-phase-10-integration-tests)

---

## Phase 11: Garbage Collection *(FINAL PHASE)*
**Design:** [phase11_design.md](phase11_design.md) | **Test Design:** [phase11_test_design.md](phase11_test_design.md)
**Goal:** Deliver the complete GC story across all three scopes — node-local bundle-version GC on each agent (continuous disk-watermark LRU + master `RunGc` command), master cache GC enabled by default (Phase 5's gated code becomes default-on), NAS GC with per-bundle retention count and safety floors (Active/non-terminal versions and in-flight intents always protected), dry-run preview API (`POST /api/gc/preview`), run API (`POST /api/gc/run` tracked as `Gc` intent), daily scheduled trigger using Phase 10's `TimeProvider`, manual cache eviction endpoint (`POST /api/cache/evict`), ChunkState row cleanup, `_staging` orphan cleanup, and the complete Phase 11 test framework additions and integration test suite. Recordings NAS GC is explicitly out of scope.

- [ ] **SYN-P11-001** Node-Local Bundle-Version GC → [details](TASK-DETAIL.md#syn-p11-001-node-local-bundle-version-gc)
- [ ] **SYN-P11-002** Master Cache GC Enabled → [details](TASK-DETAIL.md#syn-p11-002-master-cache-gc-enabled)
- [ ] **SYN-P11-003** NAS GC Implementation → [details](TASK-DETAIL.md#syn-p11-003-nas-gc-implementation)
- [ ] **SYN-P11-004** GC Safety Floor Computation → [details](TASK-DETAIL.md#syn-p11-004-gc-safety-floor-computation)
- [ ] **SYN-P11-005** POST /api/gc/preview Dry-Run API → [details](TASK-DETAIL.md#syn-p11-005-post-apigcpreview-dry-run-api)
- [ ] **SYN-P11-006** POST /api/gc/run API → [details](TASK-DETAIL.md#syn-p11-006-post-apigcrun-api)
- [ ] **SYN-P11-007** Scheduled GC Trigger → [details](TASK-DETAIL.md#syn-p11-007-scheduled-gc-trigger)
- [ ] **SYN-P11-008** Manual Cache Eviction Endpoint → [details](TASK-DETAIL.md#syn-p11-008-manual-cache-eviction-endpoint)
- [ ] **SYN-P11-009** ChunkState and _staging Orphan Cleanup → [details](TASK-DETAIL.md#syn-p11-009-chunkstate-and-_staging-orphan-cleanup)
- [ ] **SYN-P11-010** Test Framework Phase 11 Additions → [details](TASK-DETAIL.md#syn-p11-010-test-framework-phase-11-additions)
- [ ] **SYN-P11-011** Phase 11 Integration Tests → [details](TASK-DETAIL.md#syn-p11-011-phase-11-integration-tests)
- [ ] **SYN-P11-012** Operator UI Maintenance Tab → [details](TASK-DETAIL.md#syn-p11-012-operator-ui-maintenance-tab)
