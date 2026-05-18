# Test-Design vs System-Design Consistency Audit — Findings

*Generated: 2026-05-18, mid-reconciliation session*
*Scope: endpoints, C# type names, enum values, JSON properties, config shapes; spot checks on file paths*

---

## 0. Summary

The audit found **far more discrepancies than the seven items §6 originally tracked.** Most are not "bugs" in any one document but signs that the test designs were written in parallel with the system designs and drifted in many small (and a few large) ways.

**Already fixed in this session:**
1. Phase 9 `DeployRequest` shape (added `RequireCoordination`, `Deadline`)
2. Phase 9 `FailurePolicy` enum (removed `Independent`)
3. Phase 9 `DeployResponse` shape
4. Phase 10 error-code-string assertions softened

**Outstanding findings below.** User policy chosen mid-session: *update system designs to formalize what test designs assume.*

---

## 1. Outstanding Findings — by Phase

### Phase 1 (Publish, NAS Layout, Manifest)

| Item | Test design | System design | Severity |
|---|---|---|---|
| `published.json` field `publishedBy` | Present, e.g. `"syncpub@buildhost-01"` | Not specified | Medium — operator-useful provenance |
| `published.json` field `publishUuid` | Present; used to name `_draft/{v}-{uuid}/` dirs | Mentioned in §6.x prose (concurrency control) but NOT in the manifest schema table | Medium — schema mismatch |

### Phase 2 (Master Skeleton, Agent State, Stub Transfer)

| Item | Test design | System design | Severity |
|---|---|---|---|
| `GET /api/fleet` (fleet snapshot) | Listed as an endpoint Phase 2 introduces | System has `GET /api/status` for the same purpose | High — endpoint name mismatch; tests will fail |
| `GET /api/snapshot` (operator-visible summary) | Listed as an endpoint Phase 2 introduces | Not defined anywhere | High — endpoint doesn't exist |

### Phase 3 (Site Config, Identity, Membership)

| Item | Test design | System design | Severity |
|---|---|---|---|
| `GET /api/membership/agents?groupId=X` (list agents in group) | Defined and tested | Not in Phase 3 system design or API spec | High — endpoint doesn't exist |

### Phase 9 (Two-Phase Commit) — partially fixed

| Item | Test design | System design | Severity |
|---|---|---|---|
| `TransactionState` values `AwaitingOperator`, `CommitFailed`, `PrepareFailed` | Used in `TransactionSummary.State` wire format and test assertions | Enum has only `Failed` for all three cases | High — granularity mismatch; tests will see `"Failed"` and miss-match on `"AwaitingOperator"` etc. |
| `TransactionState` value `Ready` | Used as wire value | Enum says `ReadyToCommit` (longer form) | Medium — likely just longer/shorter form, but tests assert on literal "Ready" |

### Phase 11 (Garbage Collection)

| Item | Test design | System design | Severity |
|---|---|---|---|
| `GET /api/gc/history` | Listed as an endpoint to test (returns recent runs) | Not defined; only `GET /api/gc/status` exists | High — endpoint doesn't exist |
| `GET /api/gc/runs/{runId}` | Listed as an endpoint to test (per-run detail) | Not defined | High — endpoint doesn't exist |
| GC schedule config: `cron: "0 4 * * *"` (cron expression) | Used as config | System has `scheduledTime: "06:00"` (HH:MM format) | High — different mechanism; would force a substantive system rework if formalized as cron |
| Nested `retention` config block (per-scope keepLastN, watermark, etc.) | Used | System has flat fields like `trashRetentionHours`, `scope` | High — shape mismatch |
| `deferOnFleetSync: true` / `deferOnActiveTransaction: true` config flags | Tests assert deferral behavior | System explicitly says "GC runs even during fleet sync window — the two are independent" (§9.x line ~520) | High — semantic disagreement, not just naming |
| `deferredFor: null \| {...}` status response field | Used in test assertions | Not in system response shape | Medium |
| `nextRunAt` in GC status response | Used | Not in system response shape | Low |

---

## 2. Categories of Test-Only Items (NOT discrepancies)

These appear in test designs but are correctly absent from system designs because they're test-framework concerns:

- All `/api/test/*` endpoints (gated by `Testing.Enabled`)
- `POST /api/fakeapp/shutdown` (fake-app process's own HTTP endpoint)
- `TestMasterClient`, `FakeAppHandle`, `TopologyBuilder` and related test infrastructure types
- `RecordingDataGenerator`, `BundleFactory`, `SparseBundleFactory`, `Prepared*` helpers
- `TestFsLayout`, `Phase{N}Workspace`, `GlobalSetup`
- Diagnostic-bundle response shapes (the `bundleStates`, `chunkStates`, `agentStates`, etc. — these are part of `/api/test/diagnostic-bundle` responses, test-only)
- Test-side wrapper records that deserialize production responses with different names (e.g., `TransactionSummary` wrapping a transaction wire JSON — wrapper class name doesn't need to match production internal class name)

---

## 3. What Was NOT Audited

The audit covered endpoints, C# type declarations, enum values, JSON property names (spot-check), and Phase 11 GC config shape. **The following remain unaudited:**

- File system paths exhaustively (only spot-checked Phase 8)
- State machine values for Phases 4 (CacheFillState) and Phase 8 (UploadIntentState) — spot-checked clean but not exhaustive
- Config field names for Phases 1–7 (only Phase 10 and Phase 11 audited)
- API request/response body shapes field-by-field (only Phase 9 DeployRequest and Phase 10 fleet-sync-mode audited)
- Cross-phase consistency (e.g., does Phase 5's CacheWarm intent shape match Phase 4's IntentKind enum?)
- SignalR hub method signatures (master-agent protocol)
- SQLite schema (only Phase 8 spot-checked clean)

---

## 4. Recommended Approach

Trying to fix all findings in one session won't get done well. Suggested triage:

**Tier 1 — fix now (small, high-leverage):**
- Phase 2: rename `GET /api/fleet` → `GET /api/status` in test design (1-letter fix; aligns with system)
- Phase 9: add `AwaitingOperator`, `CommitFailed`, `PrepareFailed` to system `TransactionState` enum + rename `Failed` to be more precise OR rename test design's wire values to use system's `Failed` + a separate `subState` field
- Phase 9: rename `Ready` → `ReadyToCommit` in test design (or add as alias in system)

**Tier 2 — system design additions (medium effort, real feature gaps):**
- Phase 1: add `publishedBy`, `publishUuid` to system's `published.json` schema
- Phase 2: add `GET /api/snapshot` endpoint to system design (or replace test's reference with the test-only `/api/test/state/master`)
- Phase 3: add `GET /api/membership/agents?groupId=X` endpoint to system design and API spec
- Phase 11: add `GET /api/gc/history` and `GET /api/gc/runs/{runId}` to system Phase 11

**Tier 3 — substantive structural choices (need design decisions, not mechanical fixes):**
- Phase 11 GC schedule format: pick `cron` (powerful, complex) OR `scheduledTime: HH:MM` (simple, current). Update the other side to match.
- Phase 11 GC config retention shape: nested per-scope (test) vs flat (system). Pick one canonical shape.
- Phase 11 GC deferral semantics: defer-during-fleet-sync (test) vs run-anyway (system). This is a real behavioral choice with operator implications.

**Tier 4 — accept and document expected drift:**
- Test-side wrapper DTOs (TransactionSummary etc.) with different names than production internal types — fine if they correctly deserialize wire formats
- Diagnostic-bundle response field names — fine as test-only

---

## 5. Files Modified in This Session (in `/mnt/user-data/outputs/`)

- `phase8_test_design.md` — full rewrite for per-LN zip model
- `phase9_test_design.md` — `Independent` removed, `RequireCoordination` added, `DeployResponse` aligned, plus the §6 reconciliation rewrites
- `phase10_test_design.md` — full reconciliation: concurrency limit, strict 409, window string format; this session also softened error code assertions
- `production_additions_from_test_design.md` — §6 all 7 rows marked `[Merged]`

These four files reflect the work completed and should be re-uploaded to the project to replace the originals. The Tier 1–3 fixes above would require updating ADDITIONAL files (system designs, more test designs) in further sessions.

---

## 6. Method Used (for reproducibility)

For each phase:
1. `grep -oE "(POST|GET|PUT|DELETE)\s+/api[a-zA-Z0-9/_{}-]+"` extracts endpoint paths from both files
2. `comm -23` finds endpoints in test but not in system
3. Same for `(class|record|enum|interface)\s+[A-Z][A-Za-z0-9_]+` extracting C# type names
4. Same for `"[a-z][a-zA-Z0-9_]+":` extracting lower-camelCase JSON property names
5. Manual inspection of suspicious patterns
6. Cross-check against `sync_system_api_spec.md` and `sync_system_architecture_v2.md` to catch endpoints defined cross-phase

False positives are common (test-side wrappers, diagnostic-bundle DTOs); true positives surface as endpoints in test-narrative prose or test-assertion strings that don't exist anywhere in system designs.
