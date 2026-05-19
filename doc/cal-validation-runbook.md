# CAL Validation Runbook

## Overview

**CAL (Cache Amplification Limit)** is the core invariant of the SyncSystem cascade architecture:

> Each layer in the cascade must read from its upstream exactly once per bundle/version, regardless of how many agents in its segment request the same content.

This runbook describes how to validate CAL in production and how to investigate violations.

---

## §8.1: CAL Invariant Definition

For a deployment of bundle `B@V` across `N` segments each with relay `R_i`:

| Layer           | UpstreamReadCount | Expected |
|----------------|-------------------|----------|
| Master          | NAS reads         | == 1     |
| Relay R_i       | Master reads      | == 1     |
| Work agents     | Relay reads       | (any)    |

**Violation conditions:**
- `master.UpstreamReadCount > 1` — master read NAS more than once (coalescing bug in master)
- `relay.UpstreamReadCount > 1` — relay read master more than once (coalescing bug in relay)
- `relay.NasRoot` is set — relay is pulling from NAS directly (topology misconfiguration)

---

## §8.2: Automated Validation (CI)

The `CalValidation` static class in `test/SyncSystem.Tests.Integration/Framework/CalValidation.cs` provides:

```csharp
// Assert master NAS read count == 1
CalValidation.AssertNasSeenOnce(masterCache, bundleId, version);

// Assert relay upstream read count == 1
CalValidation.AssertRelaySeenMasterOnce(relayCache, bundleId, version);

// Assert no relay has NasRoot set
CalValidation.AssertNoNasRootOnRelay(cluster);

// Assert all CacheWarm intents completed
CalValidation.AssertCacheWarmIntentsComplete(warmIntents, expectedCount);

// Full validation (all of the above, plus logs)
await CalValidation.ValidateCalInvariantAsync(cluster, output, bundleId, version, relayIds);
```

### When to run:
- After every cascade integration test (`Cascade_*` tests automatically call these assertions)
- In CI gate on any change to `CacheCoordinator`, `MasterBundleSource`, or `NasBundleSource`
- After topology changes (new segments, relay promotions)

---

## §8.3: Manual Validation Procedure

### Step 1: Deploy and observe

```bash
# Deploy bundle B version V to all agents
curl -X POST http://<master>/api/deploy \
  -H "Content-Type: application/json" \
  -d '{"intentId":"manual-001","bundleId":"B","version":"V","target":{"type":"Fleet"}}'

# Wait for all agents Active
# Watch intent list
watch -n2 'curl -s http://<master>/api/intents | jq ".items[] | {id:.intentId,state:.state,agent:.agentId}"'
```

### Step 2: Check master cache read counts

```bash
curl -s http://<master>/api/test/state/cache | \
  jq '.entries[] | select(.bundleId == "B" and .version == "V") | {upstreamReadCount, state}'
```

**Expected output:**
```json
{
  "upstreamReadCount": 1,
  "state": "Cached"
}
```

### Step 3: Check relay cache read counts

For each relay R_i with data plane URL `http://<relay-i>`:

```bash
curl -s http://<relay-i>/api/cache/status | \
  jq '.entries[] | select(.bundleId == "B" and .version == "V") | {upstreamReadCount, state}'
```

**Expected output:**
```json
{
  "upstreamReadCount": 1,
  "state": "Cached"
}
```

### Step 4: Check relay configuration (no NAS access)

```bash
# Via master relay-status aggregator (SYN-P5-010)
curl -s http://<master>/api/relays/status | jq '.relays[] | {agentId, dataPlaneUrl}'

# Then on each relay, verify no NAS env var
# (In production, check the relay's systemd unit or container env)
```

---

## §8.4: Investigating CAL Violations

### Violation: `master.UpstreamReadCount > 1`

**Cause:** Multiple concurrent requests for the same bundle/version bypassed the fill-coalescing lock in `CacheCoordinator`.

**Investigation:**
1. Check master logs for `[CacheCoordinator] Starting fill` entries — there should be exactly one per bundle/version
2. Search for `NasBundleSource` concurrent activations: `grep "NasRead" <master-log>`
3. Verify `_fillSlots` semaphore in `CacheCoordinator.EnsureCachedAsync` is working

**Fix:** Ensure `_fillSemaphore` is per-key (not global) and `TaskCompletionSource` wait pattern is respected.

### Violation: `relay.UpstreamReadCount > 1`

**Cause:** Multiple agents in the relay's segment triggered simultaneous upstream fills to master.

**Investigation:**
1. Check relay logs for `[MasterBundleSource] Reading` entries
2. Verify relay `CacheCoordinator` coalescing is active
3. Check if `UpstreamReadDelayMs` test injection was left enabled

**Fix:** Same as master: coalescing in relay's `CacheCoordinator`.

### Violation: relay has `NasRoot` configured

**Cause:** Relay agent was misconfigured — it was given `Paths:NasRoot` instead of `MasterUrl`.

**Investigation:**
1. Check relay's env vars: `systemctl show <relay-service> --property=Environment`
2. Confirm `IsRelay=true` is set
3. Confirm `IBundleSource` resolves to `MasterBundleSource`, not `NasBundleSource`

**Fix:** Remove `Paths:NasRoot` from relay config; ensure relay DI registration uses `MasterBundleSource`.

---

## §8.5: CacheWarm Intent Validation

After a `Deploy` to agents in non-master segments, the master should have created one `CacheWarm` intent per unique relay.

```bash
# List all CacheWarm intents
curl -s http://<master>/api/intents | \
  jq '.items[] | select(.kind == "CacheWarm") | {intentId, state, agentId}'
```

**Expected:**
- One intent per relay involved in the deployment
- All intents in state `Complete` within ~30 seconds of deploy

If any `CacheWarm` intent is stuck in `Queued`:
- Relay may be offline — check `GET /api/relays/status`
- Once relay reconnects, re-dispatch will occur on next relay registration

---

## §8.6: Relay Status Aggregator

Use `GET /api/relays/status` to see a real-time view of all relay caches:

```bash
curl -s http://<master>/api/relays/status | jq .
```

**Response:**
```json
{
  "relays": [
    {
      "agentId": "REL-A",
      "segmentId": "seg-A",
      "presenceState": "Online",
      "dataPlaneUrl": "http://relay-a:5200",
      "cacheEntries": [...],
      "totalSizeBytes": 1073741824,
      "lastPolledAt": "2024-01-15T10:30:00Z",
      "lastError": null
    }
  ]
}
```

Poll interval is configured via `Relay:StatusPollIntervalSeconds` (default: 30s).
