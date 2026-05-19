# Technical Debt Tracker

| ID | Source | Description | Priority | Target Batch | Status |
|----|--------|-------------|----------|--------------|--------|
| D-001 | BATCH-01 | `NasPathsTests` missing UNC path coverage (`\\server\share` style) | P2 | BATCH-02 | RESOLVED |
| D-002 | BATCH-01 | `BundleFileInfo.cs` empty stub file should be deleted | P3 | BATCH-02 | RESOLVED |
| D-003 | BATCH-01 | `DraftStager.CommitAsync` lacks `NasVolumeChecker` guard (cross-volume non-atomic risk) | P3 | BATCH-02 | RESOLVED |
| D-004 | BATCH-02 | `DraftPublishedWritten` injection point fires before `GateWriter.WriteAsync`, should fire after `.tmp` write inside GateWriter | P2 | BATCH-03 | OPEN |
| D-005 | BATCH-02 | CLI smoke tests missing stderr `ERROR [code=N]:` format verification for exit-1/2/3/4 paths | P2 | BATCH-03 | OPEN |
| D-006 | BATCH-03 | `Concurrency_SameBundle_TenConcurrentSameContent_AllSucceed` can be flaky under system load (10 concurrent OS processes race on Directory.Move) | P2 | BATCH-04 | OPEN |
| D-007 | BATCH-12C | Phase 8 restart/resume tests missing: `AgentRestart_MidUpload`, `AgentRestart_DuringPreparing`, `MasterRestart_MidUpload`, `MasterRestart_BetweenLastChunkAndComplete` — prod code handles these; tests need recording-specific upload delay config | P2 | Future | OPEN |
| D-008 | BATCH-12C | `RecordingGC_EvictSession_IgnoresActiveReads` — operator DELETE bypasses `ActiveReads` guard; test not written | P3 | Future | OPEN |
| D-009 | BATCH-12C | P8T021 content verification is zip-non-empty only; true byte-for-byte requires test endpoint exposing agent extracted directory path | P3 | Future | OPEN |
| D-010 | BATCH-14 | `FleetSyncModeService.DisableAsync` accepts `stopAtWindowEnd` flag but does not cancel Pending fleet-sync intents — cancellation logic not implemented | P2 | Future | OPEN |
| D-011 | BATCH-14 | Missing Phase 10 test coverage: cross-midnight window, master restart mid-window, relay pre-warm CacheWarm, `stopAtWindowEnd` cancellation, site-config hot-reload during active fleet sync | P2 | Future | OPEN |
| D-012 | BATCH-14 | P10T016 is a stub — `ScheduledOffAt` propagation to agent slice not asserted (field only populated via scheduler, not operator toggle) | P3 | Future | OPEN |
| D-013 | BATCH-14 | `FleetSyncDispatcher` IntentId uses timestamp milliseconds — risk of collision if dispatcher runs multiple items within same ms | P3 | Future | OPEN |

Legend:
- P1 = Critical (never enters tracker; always becomes Corrective Task 0 in next batch)
- P2 = Should fix (tracked here, assigned target batch)
- P3 = Nice to have (tracked here, best-effort)
- Status: OPEN / RESOLVED (do not delete resolved rows)
