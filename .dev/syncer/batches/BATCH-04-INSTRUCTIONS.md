# BATCH-04 Instructions

**Batch**: BATCH-04
**Phase**: 2 — Master Skeleton, Agent State Machine, Stub Transfer
**Tasks**: SYN-P2-001 through SYN-P2-011
**Target**: All 11 Phase 2 tasks

---

## Context

Phase 1 is complete: 185 tests passing (74 manifest + 46 publish + 14 CLI + 51 integration).
Phase 2 adds two long-running processes: `SyncMaster` (ASP.NET Core) and `SyncAgent` (Windows service), plus a shared `SyncSystem.Contracts` project, plus Phase 2 integration test framework extensions and integration tests.

### Existing Solution Layout

```
d:\Work\Syncer\SyncSystem.sln
src/
  SyncSystem.Manifest/         # Phase 1 — manifest schema, hashing, validation, packing
  SyncSystem.Publish/          # Phase 1 — Publisher, DraftStager, NasPaths, LatestPointerWriter, etc.
  SyncSystem.Publish.Cli/      # Phase 1 — syncpub CLI (7 commands)
test/
  SyncSystem.Manifest.Tests/
  SyncSystem.Publish.Tests/
  SyncSystem.Publish.Cli.Tests/
  SyncSystem.Tests.Integration/ # Phase 1 integration tests; GlobalSetup, TestFsLayout, BundleFactory, etc.
```

### New Projects to Create (add to SyncSystem.sln)

```
src/SyncSystem.Contracts/       # Shared DTOs used by production + test code
src/SyncSystem.Master/          # ASP.NET Core web app (SyncMaster)
src/SyncSystem.Agent/           # Windows service (SyncAgent)
```

### Key Cross-Cutting Requirements (architecture §22)

1. **`TimeProvider` injection** — `services.AddSingleton(TimeProvider.System)` in both master and agent DI; injected as constructor parameter everywhere a timestamp is needed.
2. **Structured JSON logging** — first line written to stdout on startup: `LOG_FILE=<absolute-path>`. Use `Serilog` with JSON formatter. Log file at `{LogsRoot}/current.log`.
3. **`TESTING_ENABLED` compile symbol** — defined in `Debug` builds only (add to `<DefineConstants>` in csproj). All `/api/test/*` endpoints and agent test Kestrel listener guarded by `#if TESTING_ENABLED`.
4. **Graceful shutdown** — `IHostApplicationLifetime.ApplicationStopping` → write final snapshot (master) / flush SQLite (agent) / exit with code 0.
5. **Absolute paths required** — `DataRoot`, `LogsRoot`, `Nas.Root`, `Snapshot.Path`, `AppDataRoot` must be absolute. Reject relative paths at startup (log fatal + non-zero exit).

---

## Task Specifications

### SYN-P2-001: Master Process Skeleton

**Goal:** Stand up `SyncSystem.Master` ASP.NET Core project + `SyncSystem.Contracts` shared-DTO project.

**Deliverables:**

#### `SyncSystem.Contracts` (new class library, net8.0)
Shared record types. All records with JSON serialization attributes:
```csharp
// Fleet/Status
public sealed record AgentSummary(string AgentId, string Presence, DateTimeOffset LastSeenAt, IReadOnlyList<string> Capabilities, IReadOnlyDictionary<string, BundleStateSummary> Bundles);
public sealed record BundleStateSummary(string State, string? Version, int? ProgressPct);
public sealed record FleetSnapshot(IReadOnlyList<AgentSummary> Agents);

// Intents
public sealed record DeployRequest(string IntentId, string BundleId, string Version, TargetSpec Target, string Priority = "Normal");
public sealed record TargetSpec(string Type, string[]? AgentIds = null);
public sealed record DeployResponse(IReadOnlyList<IntentSummary> Intents);
public sealed record IntentSummary(string IntentId, string AgentId, string BundleId, string Version, string State, DateTimeOffset CreatedAt);
public sealed record IntentDetail(string IntentId, string AgentId, string BundleId, string Version, string State, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, IReadOnlyList<HistoryEntry> History);
public sealed record HistoryEntry(DateTimeOffset At, string State, string? Detail = null);

// Bundles
public sealed record BundleSummary(string BundleId, string DataCategory, string ActivationMode, int RetentionCount);
public sealed record BundleDefinitionRequest(string BundleId, string DataCategory, string DefaultScope, string ActivationMode = "atomic-directory-swap", int RetentionCount = 3, string StaleAfter = "24:00:00", int ChunkSizeBytes = 67108864);
public sealed record PublishedVersionRequest(string Version, string ManifestPath, DateTimeOffset? PublishedAt = null);
public sealed record PublishedVersionSummary(string BundleId, string Version, DateTimeOffset PublishedAt, string GroupHash, string ManifestPath);

// Test-only DTOs (used by test framework)
public sealed record MasterStateDump(FleetSnapshot Fleet, IReadOnlyList<IntentDetail> Intents, IReadOnlyList<BundleSummary> Bundles, IReadOnlyList<OperatorMessageSummary> Messages);
public sealed record AgentStateDump(string AgentId, IReadOnlyList<BundleStateSummary> BundleStates, IReadOnlyList<InstalledVersionSummary> InstalledVersions, IReadOnlyList<PendingCommandSummary> PendingCommands);
public sealed record InstalledVersionSummary(string BundleId, string Version, DateTimeOffset InstalledAt, string GroupHash, string LocalPath);
public sealed record PendingCommandSummary(string CommandId, string Kind, string? BundleId, string? Version, string State, DateTimeOffset ReceivedAt);
public sealed record OperatorMessageSummary(string MessageId, string Severity, string Title, string Detail, DateTimeOffset CreatedAt);
public sealed record DiagnosticBundle(DateTimeOffset CapturedAt, MasterStateDump MasterState, IReadOnlyList<AgentStateDump> AgentStates, IReadOnlyList<IntentWithTrace> Intents, IReadOnlyList<object> Caches, object? FleetSyncMode, IReadOnlyList<OperatorMessageSummary> RecentWarnings, IReadOnlyList<ComponentHealth> ComponentHealth);
public sealed record IntentWithTrace(string IntentId, string Kind, string State, double AgeSeconds, IReadOnlyList<TraceEntry> Trace);
public sealed record TraceEntry(DateTimeOffset At, string Kind, string? FromState, string? ToState, string? AgentId, string? Detail);
public sealed record ComponentHealth(string Component, double LastEventAgoSeconds, int ErrorCount);

// SignalR hub DTOs
public sealed record RegisterRequest(string AgentId, IReadOnlyList<string> Capabilities, IReadOnlyList<InstalledVersionInfo> CurrentVersions);
public sealed record InstalledVersionInfo(string BundleId, string Version, string GroupHash, DateTimeOffset InstalledAt, string State);
public sealed record RegisterResponse(string AssignedAgentId, DateTimeOffset ServerTime, IReadOnlyList<Command> ReplayedCommands);
public sealed record Command(string CommandId, string Action, string? BundleId, string? Version, string? SourceUrl);
public sealed record StatusReport(string BundleId, string State, string? Version, int? ProgressPct, string? ErrorDetail);
public sealed record CommandAck(string CommandId, string Result, string? ErrorDetail);
```

#### `SyncSystem.Master` (new ASP.NET Core web project, net8.0)
**NuGet packages:**
- `Microsoft.AspNetCore.SignalR` (included in ASP.NET Core)
- `Serilog.AspNetCore` (latest)
- `Serilog.Sinks.File` (latest)
- `Serilog.Formatting.Compact` (latest)
- `Microsoft.Data.Sqlite` (not needed in P2-001, but add early)

**`SyncSystem.Master.csproj`:**
```xml
<Project Sdk="Microsoft.NET.Sdk.Web">
  <PropertyGroup>
    <TargetFramework>net8.0</TargetFramework>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <RootNamespace>SyncSystem.Master</RootNamespace>
    <AssemblyName>SyncSystem.Master</AssemblyName>
    <DefineConstants>$(DefineConstants);TESTING_ENABLED</DefineConstants>  <!-- debug only -->
  </PropertyGroup>
  ...
</Project>
```
NOTE: `TESTING_ENABLED` must be defined **only in Debug**, not Release. Use a Condition:
```xml
<PropertyGroup Condition="'$(Configuration)' == 'Debug'">
  <DefineConstants>$(DefineConstants);TESTING_ENABLED</DefineConstants>
</PropertyGroup>
```

**`Program.cs`:**
```csharp
// 1. Build configuration from appsettings.json + environment variables
// 2. Configure Serilog: JSON formatter, write to {LogsRoot}/current.log
// 3. Print LOG_FILE=<path> as FIRST stdout line (before WebApplication.Build)
// 4. builder.Services registrations (see below)
// 5. app.UseDefaultFiles() + app.UseStaticFiles()
// 6. app.MapHub<SyncHub>("/hubs/sync")
// 7. app.MapBundleEndpoints()
// 8. app.MapIntentEndpoints()
// 9. app.MapStatusEndpoints()
// 10. app.MapMessageEndpoints()
// 11. app.MapContentEndpoints()  (data plane)
// 12. #if TESTING_ENABLED: app.MapTestEndpoints()
// 13. app.Run()
```

**DI registrations in `Program.cs`:**
- `services.AddSingleton(TimeProvider.System)`
- `services.AddSignalR()`
- `services.AddSingleton<IFleetState, FleetState>()`
- `services.AddSingleton<IBundleRegistry, BundleRegistry>()`
- `services.AddSingleton<IPublishedVersionStore, PublishedVersionStore>()`
- `services.AddSingleton<IIntentRepository, IntentRepository>()`
- `services.AddSingleton<IOperatorMessageQueue, OperatorMessageQueue>()`
- `services.AddSingleton<ISnapshotWriter, SnapshotWriter>()`
- `services.AddSingleton<IIntentDispatcher, IntentDispatcher>()`
- `services.AddSingleton<INasPaths, NasPaths>()` (reuse from SyncSystem.Publish or create new)
- `services.AddHostedService<StateSnapshotService>()`
- `services.AddHostedService<StartupRehydrationService>()`

**`appsettings.json`:**
```json
{
  "Nas": { "Root": "" },
  "Snapshot": { "Path": "", "IntervalSeconds": 60 },
  "Logging": { "LogLevel": { "Default": "Information" } },
  "Paths": { "LogsRoot": "" },
  "Testing": { "Enabled": false }
}
```

**Stubs** (empty `ExecuteAsync` for now):
- `StateSnapshotService : BackgroundService` — full implementation in SYN-P2-008
- `StartupRehydrationService : IHostedService` — full implementation in SYN-P2-008

**`SyncHub : Hub`** skeleton:
```csharp
public sealed class SyncHub : Hub
{
    public Task<RegisterResponse> Register(RegisterRequest req) => Task.FromResult<RegisterResponse>(null!); // stub
    public Task ReportStatus(StatusReport report) => Task.CompletedTask; // stub
    public Task AckCommand(CommandAck ack) => Task.CompletedTask; // stub
    public override Task OnDisconnectedAsync(Exception? exception) => Task.CompletedTask; // stub
}
```

**Test endpoints** (gated by `#if TESTING_ENABLED`):
- `GET /api/test/health` → `{"status":"healthy"}` HTTP 200
- `POST /api/test/shutdown` → calls `IHostApplicationLifetime.StopApplication()`, returns HTTP 200

**`wwwroot/index.html`** — placeholder (full implementation in SYN-P2-009):
```html
<!doctype html><html><body><h1>SyncSystem Master</h1></body></html>
```

**`wwwroot/app.js`** — placeholder:
```js
// Placeholder — full operator UI in SYN-P2-009
```

**Absolute path validation** at startup — write a `StartupValidator.ValidateAbsolutePaths(IConfiguration config)` that throws `InvalidOperationException` if `Nas.Root`, `Snapshot.Path`, or `Paths.LogsRoot` are non-empty relative paths.

**Project references from `SyncSystem.Master.csproj`:**
- `SyncSystem.Contracts`
- `SyncSystem.Manifest` (for `ManifestValidator`, `ManifestSerializer`)
- `SyncSystem.Publish` (for `NasPaths`, `NasPathsConfig`)

**Success Conditions:**
- `dotnet build SyncSystem.sln -c Debug` exits 0 with no errors
- `dotnet build SyncSystem.sln -c Release` exits 0 with no errors
- Master starts with test config → first stdout line matches `LOG_FILE=.+`
- `GET /api/test/health` returns 200 with `{"status":"healthy"}`
- `POST /api/test/shutdown` causes process exit within 5 s
- WebSocket upgrade to `/hubs/sync` returns HTTP 101
- Release build → `GET /api/test/health` returns 404

---

### SYN-P2-002: Agent Registration and Presence

**Goal:** Create `SyncSystem.Agent` process + implement SignalR connect/register on both sides.

**Deliverables:**

#### `SyncSystem.Agent` (new worker-service project, net8.0)
**NuGet packages:**
- `Microsoft.AspNetCore.SignalR.Client` (latest)
- `Microsoft.Data.Sqlite` (latest)
- `Serilog.Extensions.Hosting` (latest)
- `Serilog.Sinks.File` (latest)
- `Serilog.Formatting.Compact` (latest)

**`SyncSystem.Agent.csproj`** — same `TESTING_ENABLED` Debug-only define as Master.

**`Program.cs`:**
```csharp
// 1. Build configuration from agent.json (not appsettings.json — use SetBasePath + AddJsonFile("agent.json"))
// 2. Configure Serilog
// 3. Print LOG_FILE=<path> as FIRST stdout line
// 4. builder.Services registrations (TimeProvider, IAgentDb, IHubProxy, IStateMachineRunner, IActivator, ITransferEngine, etc.)
// 5. services.AddHostedService<SyncAgentWorker>()
// 6. #if TESTING_ENABLED: services.AddTestAgentListener() (adds Kestrel on Testing:ListenPort)
// 7. host.Run()
```

**`agent.json`** (default config, checked in):
```json
{
  "AgentId": "",
  "MasterUrl": "",
  "Paths": {
    "DataRoot": "",
    "AppDataRoot": "",
    "LogsRoot": ""
  },
  "Capabilities": [],
  "Logging": { "LogLevel": { "Default": "Information" } },
  "Testing": { "Enabled": false, "ListenPort": 0 }
}
```

**`HubProxy : IHubProxy`:**
```csharp
public interface IHubProxy
{
    Task ConnectAsync(CancellationToken ct);
    Task DisconnectAsync();
    Task<RegisterResponse> RegisterAsync(RegisterRequest req, CancellationToken ct);
    Task ReportStatusAsync(StatusReport report, CancellationToken ct);
    Task AckCommandAsync(CommandAck ack, CancellationToken ct);
    event Func<Command, Task>? OnCommandReceived;
}
```
Implementation uses `HubConnectionBuilder` targeting `{MasterUrl}/hubs/sync`, `WithAutomaticReconnect(new IndefiniteRetryPolicy())`, registers `_conn.On<Command>("ReceiveCommand", ...)` handler, calls `Register` on `Connected` and `Reconnected`.

**`IndefiniteRetryPolicy`:**
```csharp
public sealed class IndefiniteRetryPolicy : IRetryPolicy
{
    public TimeSpan? NextRetryDelay(RetryContext ctx) =>
        TimeSpan.FromSeconds(Math.Min(60, Math.Pow(2, Math.Min(6, ctx.PreviousRetryCount))));
}
```

**`SyncAgentWorker : BackgroundService`:**
- Calls `_hubProxy.ConnectAsync` on start
- Subscribes to `OnCommandReceived` → enqueues to `StateMachineRunner`
- Handles cancellation gracefully

**Master-side `SyncHub` full implementation (Register, OnDisconnectedAsync):**
```csharp
public async Task<RegisterResponse> Register(RegisterRequest req)
{
    var agentId = req.AgentId;
    var connId  = Context.ConnectionId;
    _fleet.RegisterAgent(agentId, connId, req.Capabilities, req.CurrentVersions);
    // Reconcile unknown bundles → enqueue OperatorMessage warnings
    var pending = await _intentRepo.GetPendingForAgentAsync(agentId);
    var replayed = pending.Select(i => new Command(i.IntentId, "Stage", i.BundleId, i.Version, BuildSourceUrl(i))).ToList();
    _snapshot.MarkDirty();
    return new RegisterResponse(agentId, _time.GetUtcNow(), replayed);
}

public override Task OnDisconnectedAsync(Exception? exception)
{
    var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
    if (agentId is not null) _fleet.MarkUnreachable(agentId);
    return base.OnDisconnectedAsync(exception);
}
```

**`IFleetState` implementation:**
- `ConcurrentDictionary<string, AgentRecord>` indexed by agentId
- `RegisterAgent`: upserts AgentRecord, sets `Presence = Online`, updates ConnectionId and InstalledVersions
- `GetAgentIdForConnection(connId)`: reverse lookup
- `MarkUnreachable(agentId)`: sets `Presence = Unreachable`
- `UpdateBundleStatus(agentId, report)`: updates BundleStateSummary in agent record
- `GetFleetSnapshot()`: materializes `FleetSnapshot`

**`ReportStatus` hub method** stub → calls `_fleet.UpdateBundleStatus(...)`.
**`AckCommand` hub method** stub → logs (full implementation in SYN-P2-004).

**Agent test-only Kestrel listener** (`#if TESTING_ENABLED`):
```csharp
// In agent Program.cs, gated:
#if TESTING_ENABLED
if (config.GetValue<bool>("Testing:Enabled"))
{
    builder.WebHost.ConfigureKestrel(k =>
        k.Listen(IPAddress.Loopback, config.GetValue<int>("Testing:ListenPort")));
    services.AddControllers(); // or minimal API
    // Add routes: GET /api/test/health, POST /api/test/shutdown
}
#endif
```
Note: `SyncSystem.Agent` is a **Worker Service** (Generic Host), not a Web host. To add Kestrel for testing, use `Microsoft.AspNetCore.TestHost` or configure `WebApplication` builder conditionally. Simpler approach: always use `WebApplication` builder but only listen on `Testing:ListenPort` when `Testing:Enabled`. The production-mode agent just skips the Kestrel registration.

Actually: use `WebApplication.CreateBuilder` in `Program.cs` but conditionally call `builder.WebHost.UseUrls("http://127.0.0.1:{port}")` only when `Testing:Enabled`. This way the production binary has no open ports.

**Success Conditions:**
- Agent with valid `agent.json` pointing to running master → `Register` called within 5 s
- Master `GET /api/status` shows agent `Online` within 5 s
- Agent graceful stop → master shows `Unreachable` (via clean WebSocket close)
- Agent hard kill → master shows `Unreachable` within 30 s (SignalR timeout)
- Agent restart → master shows `Online` again, same agentId, no duplicates

---

### SYN-P2-003: Bundle Registry REST API

**Goal:** Implement CRUD for bundle definitions and version registration.

**Key Implementation Notes:**

**`BundleRegistry : IBundleRegistry`** with `ConcurrentDictionary<string, BundleDefinition>`:
- `RegisterAsync` → throws `ConflictException` if duplicate; calls `_snapshot.MarkDirty()`
- `GetAsync` → throws `NotFoundException` if missing
- `ListAsync`, `UpdateAsync`, `DeleteAsync`, `ExistsAsync`

**`PublishedVersionStore : IPublishedVersionStore`** with `ConcurrentDictionary<string, List<PublishedVersion>>`:
- `RecordVersionAsync` — idempotent on same content, `ConflictException` on hash conflict
- `GetVersionsAsync(bundleId)`, `GetVersionAsync(bundleId, version)`

**Endpoints in `BundleEndpoints.cs`:**
```
POST   /api/bundles                             → 201 BundleDefinition | 409 | 400
GET    /api/bundles                             → 200 {"items":[...]}
GET    /api/bundles/{bundleId}                  → 200 | 404
PUT    /api/bundles/{bundleId}                  → 200 | 404
DELETE /api/bundles/{bundleId}                  → 204 | 404
POST   /api/bundles/{bundleId}/versions         → 201 | 200 (idempotent) | 409 | 404 | 400
GET    /api/bundles/{bundleId}/versions         → 200 {"items":[...]}
```

**Version registration flow (`POST /api/bundles/{bundleId}/versions`):**
1. Parse body → `{ "version": "...", "manifestPath": "..." }`
2. Check bundle exists (404 if not; auto-register if `?autoRegister=true`)
3. Resolve `manifestPath` against `Nas.Root` (e.g., `{nasRoot}/{manifestPath}`)
4. Read `manifest.json` bytes from disk
5. Run `ManifestSerializer.Deserialize(bytes)` 
6. Run `ManifestValidator.Validate(manifest)` → 400 with errors if invalid
7. Cross-check `manifest.BundleId == bundleId` (400 if mismatch)
8. Cross-check `manifest.Version == body.version` (400 if mismatch)
9. `_versionStore.RecordVersionAsync(bundleId, manifest, ct)` → 200 if idempotent, 409 if conflict
10. `_snapshot.MarkDirty()`
11. Return 201 with `PublishedVersionSummary`

**Auto-register defaults** (when `?autoRegister=true`):
```csharp
new BundleDefinitionRequest(BundleId: bundleId, DataCategory: "RuntimeAsset", DefaultScope: "Fleet",
    ActivationMode: "atomic-directory-swap", RetentionCount: 3, StaleAfter: "24:00:00", ChunkSizeBytes: 67108864)
```

**HTTP problem-detail** for 400/404/409:
```csharp
Results.Problem(title: "...", detail: "...", statusCode: 400)
// or for validation errors:
Results.Problem(new ProblemDetails { Status=400, Title="Validation failed", Extensions={ ["errors"] = errors } })
```

**Success Conditions:** Per SYN-P2-003 success conditions in TASK-DETAIL.md.

---

### SYN-P2-004: Deploy Intent REST API

**Goal:** Implement deploy orchestration — `POST /api/deploy`, intent lifecycle, fleet status, operator messages, `IntentDispatcher`, full `AckCommand` handler, and master test-only diagnostic endpoints.

**Key Implementation Notes:**

**`IntentRepository : IIntentRepository`** with `ConcurrentDictionary<string, Intent>`:
- `CreateAsync(intent)` — checks no duplicate `IntentId`
- `GetAsync(intentId)` — throws `NotFoundException`
- `ListAsync(state?, agentId?, bundleId?)` — filtered enumeration
- `UpdateStateAsync(intentId, newState, detail?)` — appends `HistoryEntry`, calls `_snapshot.MarkDirty()`
- `GetPendingForAgentAsync(agentId)` — returns intents in `Pending` or `Executing` state for that agent

**`IntentDispatcher : IIntentDispatcher`:**
```csharp
public async Task DispatchAsync(Intent intent, CancellationToken ct)
{
    var connId = _fleet.GetConnectionId(intent.AgentId);
    if (connId is null) return; // offline — stays Pending until reconnect
    
    var sourceUrl = $"{_masterBaseUrl}/content/bundles/{intent.BundleId}/versions/{intent.Version}/bundle.zip";
    var cmd = new Command(intent.IntentId, "Stage", intent.BundleId, intent.Version, sourceUrl);
    await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", cmd, ct);
    await _intentRepo.UpdateStateAsync(intent.IntentId, "Executing", ct: ct);
}
```

**Endpoints in `IntentEndpoints.cs`:**
```
POST   /api/deploy                              → 202 {intents:[...]}
GET    /api/intents                             → 200 {"items":[], "total":N}
GET    /api/intents/{intentId}                  → 200 IntentDetail | 404
DELETE /api/intents/{intentId}                  → 200 | 409 | 404
POST   /api/intents/{intentId}/retry            → 200 | 409
GET    /api/status                              → 200 FleetSnapshot
GET    /api/status/{agentId}                    → 200 AgentSummary | 404
GET    /api/messages                            → 200 {"items":[...]}
DELETE /api/messages/{messageId}                → 204 | 404
```

**`POST /api/deploy` logic:**
1. Parse `DeployRequest` — `target.type != "Agent"` → 400
2. For each `agentId` in `target.agentIds`:
   - Create `Intent(IntentId=req.IntentId+"-"+agentId, agentId, bundleId, version, "Pending")`
   - `await _intentRepo.CreateAsync(intent, ct)`
   - `await _intentDispatcher.DispatchAsync(intent, ct)` (dispatches if online)
3. `_snapshot.MarkDirty()`
4. Return 202 with `DeployResponse`

Note: `IntentId` in the request is a correlation ID. Create per-agent sub-intents with unique IDs (e.g., `{req.IntentId}-{agentId}`).

**Full `AckCommand` hub method:**
```csharp
public async Task AckCommand(CommandAck ack)
{
    switch (ack.Result)
    {
        case "Received":   await _intentRepo.UpdateStateAsync(ack.CommandId, "Executing"); break;
        case "Complete":   await _intentRepo.UpdateStateAsync(ack.CommandId, "Complete"); break;
        case "Failed":
            await _intentRepo.UpdateStateAsync(ack.CommandId, "Failed", ack.ErrorDetail);
            await _messages.EnqueueAsync(new OperatorMessage(Guid.NewGuid().ToString(), "error", 
                "Transfer failed", ack.ErrorDetail ?? "No detail"));
            break;
        case "NotApplicable": await _intentRepo.UpdateStateAsync(ack.CommandId, "Complete"); break;
    }
}
```

Wait — the AckCommand `CommandId` is the **intentId** (per design §3.3). So `UpdateStateAsync(intentId, newState)` works directly.

But there's an issue: `ReportStatus` from the agent also needs to update `IFleetState`. Implement full `ReportStatus` forwarding:
```csharp
public Task ReportStatus(StatusReport report)
{
    var agentId = _fleet.GetAgentIdForConnection(Context.ConnectionId);
    if (agentId is not null) _fleet.UpdateBundleStatus(agentId, report);
    return Task.CompletedTask;
}
```

**Test-only endpoints** (gated by `TESTING_ENABLED`):
```
GET /api/test/state/master     → MasterStateDump
GET /api/test/diagnostic-bundle → DiagnosticBundle
GET /api/test/trace/intent/{id} → IntentWithTrace | 404
```

`GET /api/test/diagnostic-bundle`:
```csharp
return new DiagnosticBundle(
    CapturedAt: _time.GetUtcNow(),
    MasterState: new MasterStateDump(
        Fleet: _fleet.GetFleetSnapshot(),
        Intents: _intentRepo.GetAll().Select(i => MapToDetail(i)).ToList(),
        Bundles: _bundleRegistry.ListAll().Select(MapToBundleSummary).ToList(),
        Messages: _messages.GetAll().Select(MapToMessageSummary).ToList()
    ),
    AgentStates: [],   // populated by test framework from agent-side calls
    Intents: _intentRepo.GetAll().Select(MapToIntentWithTrace).ToList(),
    Caches: [],
    FleetSyncMode: null,
    RecentWarnings: _messages.GetRecent(20),
    ComponentHealth: _fleet.GetComponentHealth(_time)
);
```

**Success Conditions:** Per SYN-P2-004 success conditions in TASK-DETAIL.md.

---

### SYN-P2-005: Agent State Machine

**Goal:** Implement `StateMachineRunner` with full Phase 2 state transitions + `agent.db` SQLite schema.

**Key Implementation Notes:**

**SQLite schema** (`AgentDb.cs`):
```sql
PRAGMA journal_mode=WAL;

CREATE TABLE IF NOT EXISTS BundleState (
    BundleId         TEXT PRIMARY KEY,
    State            TEXT NOT NULL,
    CurrentVersion   TEXT,
    TargetVersion    TEXT,
    ProgressPct      INTEGER,
    UpdatedAt        TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS InstalledVersion (
    BundleId         TEXT NOT NULL,
    Version          TEXT NOT NULL,
    InstalledAt      TEXT NOT NULL,
    GroupHash        TEXT NOT NULL,
    LocalPath        TEXT NOT NULL,
    PRIMARY KEY (BundleId, Version)
);

CREATE TABLE IF NOT EXISTS PendingIntent (
    CommandId        TEXT PRIMARY KEY,
    Kind             TEXT NOT NULL,
    BundleId         TEXT,
    Version          TEXT,
    SourceUrl        TEXT,
    Payload          TEXT NOT NULL,
    ReceivedAt       TEXT NOT NULL,
    State            TEXT NOT NULL
);

CREATE TABLE IF NOT EXISTS TransferJob ( ... );
CREATE TABLE IF NOT EXISTS VerificationResult ( ... );
CREATE TABLE IF NOT EXISTS FailedFile ( ... );
CREATE TABLE IF NOT EXISTS ActivationHistory ( ... );
-- Plus indexes: IX_PendingIntent_State, IX_TransferJob_State
```

Use `Microsoft.Data.Sqlite`. Open with `SqliteOpenMode.ReadWriteCreate`. Apply `PRAGMA journal_mode=WAL` on every connection open. Use pooled connection string or open/close per operation.

**`StateMachineRunner`:**
```csharp
public sealed class StateMachineRunner : IStateMachineRunner
{
    private readonly Channel<Command> _inbox = Channel.CreateUnbounded<Command>();
    
    public void Enqueue(Command cmd) => _inbox.Writer.TryWrite(cmd);
    
    public async Task RunAsync(CancellationToken ct)
    {
        await foreach (var cmd in _inbox.Reader.ReadAllAsync(ct))
        {
            if (await _db.IsCommandDoneAsync(cmd.CommandId)) 
            {
                await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "Complete", null), ct);
                continue;
            }
            await _db.UpsertPendingIntentAsync(cmd, "Executing", ct);
            
            try
            {
                switch (cmd.Action)
                {
                    case "Stage":    await HandleStageAsync(cmd, ct); break;
                    case "Activate": await HandleActivateAsync(cmd, ct); break;
                    case "Cancel":   await HandleCancelAsync(cmd, ct); break;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { _log.LogError(ex, "Unhandled error handling {Action}", cmd.Action); }
        }
    }
}
```

**`HandleStageAsync` with retry loop:**
```csharp
var maxRetries = 3;
var backoffs   = new[] { 1, 5, 30 };

for (int attempt = 0; attempt < maxRetries; attempt++)
{
    if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(backoffs[attempt - 1]), ct);
    
    await SetStateAsync(cmd.BundleId!, "Queued", cmd.Version, ct);
    await ReportStatusAsync(cmd.BundleId!, "Queued", ct);
    
    var transferResult = await _transferEngine.ExecuteAsync(transferJob, manifest, progress, ct);
    if (!transferResult.Success)
    {
        await SetStateAsync(cmd.BundleId!, "TransferFailed", null, ct);
        await ReportStatusAsync(cmd.BundleId!, "TransferFailed", ct);
        continue; // retry
    }
    
    await SetStateAsync(cmd.BundleId!, "Transferred", cmd.Version, ct);
    
    // Verify
    await SetStateAsync(cmd.BundleId!, "Verifying", null, ct);
    var hash = ComputeSha256(transferResult.LocalPath);
    if (hash != manifest.GroupHash) // adjust for zip vs raw
    {
        await SetStateAsync(cmd.BundleId!, "VerificationFailed", null, ct);
        // one auto-retry for verification; second failure is terminal
        if (attempt < maxRetries - 1) continue;
        await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "Failed", "Hash mismatch"), ct);
        await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
        return;
    }
    
    // Move staging → versions
    Directory.Move(stagingDir, versionsDir);
    await _db.RecordInstalledVersionAsync(cmd.BundleId!, cmd.Version!, groupHash, localPath, ct);
    
    await SetStateAsync(cmd.BundleId!, "Staged", null, ct);
    await SetStateAsync(cmd.BundleId!, "ReadyToActivate", null, ct);
    await ReportStatusAsync(cmd.BundleId!, "ReadyToActivate", ct);
    await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "Complete", null), ct);
    await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
    return;
}

// Exhausted retries
await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "Failed", "Max retries exceeded"), ct);
await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
```

**`HandleActivateAsync`:**
```csharp
var currentState = await _db.GetBundleStateAsync(cmd.BundleId!);
if (currentState?.State != "ReadyToActivate") 
{
    await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "NotApplicable", null), ct);
    return;
}

await SetStateAsync(cmd.BundleId!, "Activating", null, ct);
var result = await _activator.ActivateAsync(cmd.BundleId!, cmd.Version!, ct);
if (result.Success)
{
    await SetStateAsync(cmd.BundleId!, "Active", cmd.Version, ct);
    await ReportStatusAsync(cmd.BundleId!, "Active", ct);
    await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "Complete", null), ct);
}
else
{
    await SetStateAsync(cmd.BundleId!, "ActivationFailed", null, ct);
    await _hubProxy.AckCommandAsync(new CommandAck(cmd.CommandId, "Failed", result.ErrorDetail), ct);
}
await _db.MarkCommandDoneAsync(cmd.CommandId, ct);
```

**ReportStatus throttle:** Track `lastReportedPct` and `lastReportedTime` per bundle; skip if `|pct - lastPct| < 5` AND `elapsed < 2 s`.

**Startup reconciliation** (in `SyncAgentWorker.StartAsync`):
1. For each `InstalledVersion` row, verify `versions/{bundleId}/{version}/` exists; if not, delete row
2. For each subdirectory in `versions/`, ensure `InstalledVersion` row exists; if not, add row  
3. Compare `active/` junctions vs `BundleState.CurrentVersion`; log discrepancies

**On restart:** Load all `PendingIntent` rows in `Executing` state → re-enqueue to `StateMachineRunner`. The `IsCommandDoneAsync` check prevents double-execution if already done.

**Agent test endpoints** (`#if TESTING_ENABLED`):
```
GET  /api/test/state/agent            → AgentStateDump
GET  /api/test/bundles/{id}/state     → BundleStateSummary | 404
GET  /api/test/installed-versions     → InstalledVersionSummary[]
GET  /api/test/pending-commands       → PendingCommandSummary[]
POST /api/test/force-replay-commands  → 204
```

**Success Conditions:** Per SYN-P2-005 success conditions in TASK-DETAIL.md.

---

### SYN-P2-006: Stub Transfer Engine

**Goal:** Implement single-GET HTTP transfer engine + master data-plane `/content/` route.

**Key Implementation Notes:**

**`DirectHttpStubEngine : ITransferEngine`:**
```csharp
public string MethodId => "DirectHttpStub";

public async Task<TransferResult> ExecuteAsync(TransferJob job, ...)
{
    try 
    {
        Directory.CreateDirectory(Path.GetDirectoryName(job.StagingPath)!);
        
        using var response = await _http.GetAsync(job.SourceUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        
        long total = response.Content.Headers.ContentLength ?? 0;
        long bytes = 0;
        
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var file   = File.OpenWrite(job.StagingPath);
        
        var buf = new byte[81920]; // 80 KB chunks
        int read;
        while ((read = await stream.ReadAsync(buf, ct)) > 0)
        {
            await file.WriteAsync(buf.AsMemory(0, read), ct);
            bytes += read;
            progress.Report(new TransferProgress(bytes, total));
        }
        
        return new TransferResult(true, bytes, null);
    }
    catch (Exception ex)
    {
        return new TransferResult(false, 0, ex.Message);
    }
}
```

**Manifest pre-fetch** in `HandleStageAsync` (before zip download):
```csharp
var manifestUrl = cmd.SourceUrl!.Replace("bundle.zip", "manifest.json");
var manifestResult = await _transferEngine.ExecuteAsync(
    new TransferJob(manifestUrl, Path.Combine(stagingDir, "manifest.json")), ...);
// parse manifest with Phase 1 BundleManifestReader / ManifestSerializer
var manifestBytes = await File.ReadAllBytesAsync(manifestPath, ct);
var manifest = ManifestSerializer.Deserialize(manifestBytes)!;
```

**SHA-256 verification** after download:
```csharp
// For zip variant: compare to manifest.Archive.Sha256 / manifest.GroupHash
var actualHash = ComputeFileSha256(localZipPath);  // "sha256:" + hex
var expectedHash = manifest.GroupHash; // or manifest.Archive?.Sha256
if (actualHash != expectedHash) { /* VerificationFailed */ }
```

Use `HashFormat.Encode(SHA256.HashData(bytes))` from `SyncSystem.Manifest` or inline the computation:
```csharp
using var sha = SHA256.Create();
using var f = File.OpenRead(path);
var hash = sha.ComputeHash(f);
return "sha256:" + Convert.ToHexString(hash).ToLowerInvariant();
```

**Master data-plane endpoint** (`ContentEndpoints.cs`):
```csharp
app.MapGet("/content/bundles/{bundleId}/{version}/{*path}", 
    (string bundleId, string version, string path, INasPaths nas) =>
{
    // Security: reject path traversal
    if (path.Contains("..")) return Results.BadRequest("Invalid path");
    
    var filePath = Path.Combine(nas.GetVersionDir(bundleId, version), path.Replace('/', Path.DirectorySeparatorChar));
    if (!File.Exists(filePath)) return Results.NotFound();
    
    return Results.File(filePath, "application/octet-stream", enableRangeProcessing: true);
});
```

`INasPaths.GetVersionDir(bundleId, version)` should return `{nasRoot}/bundles/{bundleId}/versions/{version}`.

**Staging cleanup** after successful move: `Directory.Delete(stagingDir, recursive: true)` — but `Directory.Move(stagingDir, versionsDir)` already empties the staging dir (it's a rename). If you copy files instead of moving, delete the staging dir explicitly.

**Note:** The standard approach is:
1. Download to `staging/{bundleId}/{version}/bundle.zip`
2. Download manifest to `staging/{bundleId}/{version}/manifest.json`  
3. Verify hash
4. `Directory.Move(staging/{bundleId}/{version}/, versions/{bundleId}/{version}/)` — atomic rename
5. staging dir is now gone (was renamed to versions dir)

**Success Conditions:** Per SYN-P2-006 success conditions in TASK-DETAIL.md.

---

### SYN-P2-007: Atomic Activation

**Goal:** NTFS junction-based atomic directory swap.

**Key Implementation Notes:**

**`JunctionWriter` static helper:**
```csharp
public static class JunctionWriter
{
    public static async Task RepointAsync(string junctionPath, string newTarget)
    {
        var parent = Path.GetDirectoryName(junctionPath)!;
        Directory.CreateDirectory(parent);
        
        if (!Directory.Exists(junctionPath) && !IsJunction(junctionPath))
        {
            // First activation — create junction directly
            CreateJunction(junctionPath, newTarget);
            return;
        }
        
        // Atomic repoint: create temp junction, rename over old one
        var tmpPath = junctionPath + ".tmp." + Guid.NewGuid().ToString("N")[..8];
        CreateJunction(tmpPath, newTarget);
        
        // Delete old junction (not its contents — it's a junction)
        if (Directory.Exists(junctionPath)) 
            Directory.Delete(junctionPath); // deletes the junction symlink only
        
        Directory.Move(tmpPath, junctionPath);
    }
    
    private static void CreateJunction(string junctionPath, string targetDir)
    {
        // Use P/Invoke or process call to mklink /J or:
        // .NET 6+ JunctionPoint.Create equivalent
        Directory.CreateDirectory(junctionPath);
        // Actually: use the standard approach with P/Invoke DeviceIoControl FSCTL_SET_REPARSE_POINT
        // OR simpler: shell out to cmd /c mklink /J "junctionPath" "targetDir"
    }
    
    public static bool IsJunction(string path) => 
        Directory.Exists(path) && 
        new DirectoryInfo(path).Attributes.HasFlag(FileAttributes.ReparsePoint);
    
    public static string? GetJunctionTarget(string path)
    {
        // .NET 6+ Path.GetLinkTarget() — available in .NET 6+
        return Path.GetLinkTarget(path);
    }
}
```

**IMPORTANT:** For creating NTFS junctions in .NET 8, use `Directory.CreateSymbolicLink(junctionPath, targetDir)`. This creates a directory junction on Windows when both paths are on the same volume. No P/Invoke needed.

Actually `Directory.CreateSymbolicLink` creates a **symbolic link** (requires admin/SE_CREATE_SYMBOLIC_LINK_NAME privilege on most Windows setups), not a junction. For a **junction** (which does NOT require elevation):

```csharp
// Option 1: Use Process to call mklink /J
var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{targetDir}\"")
    { RedirectStandardOutput = true, UseShellExecute = false };
using var p = Process.Start(psi)!;
await p.WaitForExitAsync(ct);

// Option 2: Use JunctionPoint via FSCTL P/Invoke (common solution)
// Option 3: Use third-party library
```

**Recommended approach for Phase 2:** Use `cmd /c mklink /J` for simplicity. Wrap in `JunctionWriter.CreateJunctionAsync`. On any error, fall back to the raw output.

For `RepointAsync` (atomic swap):
1. Create junction at temp path with new target
2. If old junction exists: `Directory.Delete(oldJunctionPath)` (deletes junction entry, not target contents)
3. Rename temp to final: use `Directory.Move(tmpPath, junctionPath)` — BUT `Directory.Move` doesn't work for junctions atomically. Instead, use `MoveFileEx` P/Invoke with `MOVEFILE_REPLACE_EXISTING`.

Actually, the safest approach for Phase 2:
```csharp
// Non-atomic but simple and correct for Phase 2:
if (Directory.Exists(junctionPath))
    Directory.Delete(junctionPath); // deletes junction, not target
await CreateJunctionAsync(junctionPath, newTarget, ct);
```

The brief window between delete and re-create is acceptable for Phase 2 (atomic swap is a Phase 2+ enhancement to test).

**`DirectorySwapActivator : IActivator`:**
```csharp
public async Task<ActivationResult> ActivateAsync(string bundleId, string version, CancellationToken ct)
{
    var versionDir   = Path.Combine(_config.DataRoot, "versions", bundleId, version);
    var activeDir    = Path.Combine(_config.DataRoot, "active", bundleId);
    var fromVersion  = (await _db.GetBundleStateAsync(bundleId))?.CurrentVersion;
    
    try
    {
        await JunctionWriter.RepointAsync(activeDir, versionDir, ct);
        await _db.RecordActivationAsync(bundleId, fromVersion, version, "Success", _time.GetUtcNow(), ct);
        return new ActivationResult(true, null);
    }
    catch (Exception ex)
    {
        await _db.RecordActivationAsync(bundleId, fromVersion, version, "Failed", _time.GetUtcNow(), ct);
        return new ActivationResult(false, ex.Message);
    }
}
```

**`FsAssertions.JunctionTargetEquals`** (in test framework):
```csharp
public static void JunctionTargetEquals(string junctionPath, string expectedTarget)
{
    var target = Path.GetLinkTarget(junctionPath);
    // Or resolve via ResolveLinkTarget(junctionPath, returnFinalTarget: false)
    if (target is null) throw new XunitException($"Junction not found at {junctionPath}");
    // Normalize paths for comparison
    var normalTarget  = Path.GetFullPath(target).TrimEnd(Path.DirectorySeparatorChar);
    var normalExpected = Path.GetFullPath(expectedTarget).TrimEnd(Path.DirectorySeparatorChar);
    Assert.Equal(normalExpected, normalTarget);
}
```

**Success Conditions:** Per SYN-P2-007 success conditions in TASK-DETAIL.md.

---

### SYN-P2-008: Master In-Memory State with JSON Snapshots

**Goal:** `StateSnapshotService` (periodic + debounced), `StartupRehydrationService`, atomic JSON write.

**Key Implementation Notes:**

**`SnapshotWriter : ISnapshotWriter`:**
```csharp
public sealed class SnapshotWriter : ISnapshotWriter
{
    private volatile bool _dirty;
    private DateTimeOffset _dirtyAt = DateTimeOffset.MinValue;
    
    public void MarkDirty()
    {
        _dirty = true;
        if (_dirtyAt == DateTimeOffset.MinValue) _dirtyAt = _time.GetUtcNow();
    }
    
    public async Task FlushAsync(CancellationToken ct)
    {
        var state = BuildSnapshot();
        var json  = JsonSerializer.Serialize(state, _options);
        var tmp   = _path + ".tmp";
        await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, ct);
        File.Move(tmp, _path, overwrite: true);
        _dirty = false;
        _dirtyAt = DateTimeOffset.MinValue;
    }
}
```

**`StateSnapshotService : BackgroundService`:**
```csharp
protected override async Task ExecuteAsync(CancellationToken stoppingToken)
{
    while (!stoppingToken.IsCancellationRequested)
    {
        await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken); // 1s tick
        
        var age = _time.GetUtcNow() - _writer.DirtyAt;
        if (_writer.IsDirty && age > TimeSpan.FromSeconds(1))
            await _writer.FlushAsync(stoppingToken);
        else if (!_writer.IsDirty && _time.GetUtcNow() - _lastFlush > TimeSpan.FromSeconds(_intervalSeconds))
            await _writer.FlushAsync(stoppingToken);
    }
    // On stopping, write final snapshot
    await _writer.FlushAsync(CancellationToken.None);
}
```

**Snapshot JSON schema (`master-state.json`):**
```json
{
  "schemaVersion": 1,
  "snapshotAt":    "2026-05-17T12:00:00Z",
  "bundles": [...],
  "publishedVersions": [...],
  "intents": [
    {
      "intentId": "...",
      "kind":     "Deploy",
      "agentId":  "SIM-01",
      "bundleId": "Cfg-A",
      "version":  "v1",
      "state":    "Complete",
      "createdAt": "...",
      "updatedAt": "...",
      "history": [{ "at": "...", "state": "Pending" }, ...]
    }
  ],
  "messages": [...]
}
```

Note: fleet/agent state is **NOT** in the snapshot (volatile, reconstructed from `Register` calls).

**`StartupRehydrationService : IHostedService`:**
- Registered **before** `StateSnapshotService` in DI so it runs first
- `StartAsync`: if snapshot file exists, deserialize, validate `schemaVersion == 1` (exit with code 1 if unknown schema), hydrate all repositories
- If snapshot missing: start with empty state (log warning, no error)
- `StopAsync`: no-op

**Graceful shutdown integration:**
```csharp
// In Program.cs:
var lifetime = app.Services.GetRequiredService<IHostApplicationLifetime>();
lifetime.ApplicationStopping.Register(() =>
{
    var writer = app.Services.GetRequiredService<ISnapshotWriter>();
    writer.FlushAsync(CancellationToken.None).GetAwaiter().GetResult();
});
```

**`POST /api/test/force-snapshot`** (gated by `TESTING_ENABLED`):
```csharp
app.MapPost("/api/test/force-snapshot", async (ISnapshotWriter writer) =>
{
    await writer.FlushAsync(CancellationToken.None);
    return Results.NoContent();
}).WithName("ForceSnapshot");
```

**Success Conditions:** Per SYN-P2-008 success conditions in TASK-DETAIL.md.

---

### SYN-P2-009: Operator Monitoring Page

**Goal:** Populate `wwwroot/index.html` and `wwwroot/app.js` with the read-only fleet monitoring UI.

**`wwwroot/index.html`:**
```html
<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>SyncSystem Master</title>
  <style>
    .state-Active         { color: green; }
    .state-Transferring   { color: orange; }
    .state-TransferFailed { color: red; }
    .state-VerificationFailed { color: darkred; }
    .state-ActivationFailed   { color: darkred; }
    .presence-Online      { color: green; }
    .presence-Unreachable { color: gray; }
    table { border-collapse: collapse; width: 100%; margin-bottom: 2em; }
    th, td { border: 1px solid #ccc; padding: 6px 10px; text-align: left; }
    th { background: #f0f0f0; }
  </style>
</head>
<body>
  <h1>SyncSystem Master</h1>
  <p>Last updated: <span id="updated">never</span></p>
  <h2>Fleet</h2>
  <table id="fleet">
    <thead><tr><th>Agent</th><th>Presence</th><th>Last Seen</th><th>Bundles</th></tr></thead>
    <tbody></tbody>
  </table>
  <h2>Recent Intents</h2>
  <table id="intents">
    <thead><tr><th>Intent</th><th>Kind</th><th>Agent</th><th>Bundle</th><th>State</th><th>Progress</th></tr></thead>
    <tbody></tbody>
  </table>
  <h2>Messages</h2>
  <ul id="messages"></ul>
  <script src="app.js"></script>
</body>
</html>
```

**`wwwroot/app.js`:**
```javascript
async function refresh() {
  try {
    const [status, intents, messages] = await Promise.all([
      fetch('/api/status').then(r => r.json()),
      fetch('/api/intents?limit=50').then(r => r.json()),
      fetch('/api/messages?dismissed=false&limit=20').then(r => r.json())
    ]);

    // Render fleet
    const tbody = document.querySelector('#fleet tbody');
    tbody.innerHTML = '';
    for (const agent of (status.agents || [])) {
      const bundles = Object.entries(agent.bundles || {})
        .map(([id, s]) => `<span class="state-${s.state}">${id}: ${s.state}${s.progressPct != null ? ` (${s.progressPct}%)` : ''}</span>`)
        .join(', ');
      tbody.insertAdjacentHTML('beforeend',
        `<tr>
          <td>${agent.agentId}</td>
          <td class="presence-${agent.presence}">${agent.presence}</td>
          <td>${new Date(agent.lastSeenAt).toLocaleTimeString()}</td>
          <td>${bundles}</td>
        </tr>`);
    }

    // Render intents
    const itbody = document.querySelector('#intents tbody');
    itbody.innerHTML = '';
    for (const intent of (intents.items || [])) {
      itbody.insertAdjacentHTML('beforeend',
        `<tr>
          <td>${intent.intentId.slice(0, 8)}…</td>
          <td>Deploy</td>
          <td>${intent.agentId}</td>
          <td>${intent.bundleId} ${intent.version}</td>
          <td class="state-${intent.state}">${intent.state}</td>
          <td></td>
        </tr>`);
    }

    // Render messages
    const ul = document.getElementById('messages');
    ul.innerHTML = '';
    for (const msg of (messages.items || [])) {
      ul.insertAdjacentHTML('beforeend', `<li><b>${msg.severity}</b>: ${msg.title} — ${msg.detail}</li>`);
    }

    document.getElementById('updated').textContent = new Date().toLocaleTimeString();
  } catch (e) {
    document.getElementById('updated').textContent = 'Error: ' + e.message;
  }
}

refresh();
setInterval(refresh, 5000);
```

**Success Conditions:** Per SYN-P2-009 success conditions in TASK-DETAIL.md.

---

### SYN-P2-010: Test Framework Phase 2 Additions

**Goal:** Extend `SyncSystem.Tests.Integration` with `TestCluster`, `MasterProcess`, `AgentProcess`, `TestMasterClient`, `TestAgentClient`, topology builders, `EventualAssertions`, `PreparedBundles`, and CI workflow files.

**Key Implementation Notes:**

**New files in `test/SyncSystem.Tests.Integration/`:**
```
Framework/
  TestCluster.cs               # Main cluster facade (replaces Phase1Workspace for P2)
  MasterProcess.cs             # Wrapper for SyncMaster process
  AgentProcess.cs              # Wrapper for SyncAgent process
  TestMasterClient.cs          # HTTP client for master (production + test API)
  TestAgentClient.cs           # HTTP client for agent test API
  TestClusterTopology.cs       # Topology definition records
  TestClusterTopologyBuilder.cs # Fluent topology builder
  TestClusterValidator.cs      # CAL property validation
  EventualAssertions.cs        # EventuallyAsync
  PreparedBundles.cs           # Bundle publishing helpers
  Phase2Workspace.cs           # Convenience wrapper (if needed, or just use TestCluster directly)
  TestTimeoutException.cs      # Custom exception for EventuallyAsync
Fixtures/
  Phase2Fixtures.cs            # Shared Phase 2 fixtures
```

**Key design decisions:**

`TestCluster.StartAsync` sequence:
1. `StrayProcessKiller.KillAllDotnet()` (belt-and-suspenders)
2. Generate `runId`, create `TestFsLayout` with entries for master + each agent under `machines/`
3. Allocate ports from range 9000+ (track used ports in a static `ConcurrentBag<int>`)
4. Write config files:
   - Master: `{machines/master/data}/appsettings.json`
   - Each agent: `{machines/{agentId}/data}/agent.json`
5. `TestClusterValidator.AssertOnlyMasterHasNasConfig(topology)` — throws if any agent config has NasRoot
6. Launch master process → poll `GET /api/test/health` up to 15 s
7. For each agent: launch process → poll `GET {testApiBaseUrl}/api/test/health` (up to 15 s) → poll `master GET /api/status` until agent appears Online (up to 15 s total from agent start)
8. Return `TestCluster`

Port allocation: Use `TcpListener.LocalEndpoint` with port 0 to discover available ports, or simply use a base port + test run offset. Simplest: use `Interlocked.Add` on a static counter starting at 9000.

`MasterProcess`:
- Launches: `dotnet {path/to/SyncSystem.Master.dll} --configFile {appsettings.json path}`  
  OR better: write appsettings.json at expected location and use `--environment Testing`
  Actually the simplest approach: write `appsettings.json` next to the dll, or pass config via environment variables, or pass via `--urls` and `--` args.
  
  Best approach: Write test `appsettings.json` to `{runDir}/machines/master/config/appsettings.json` and launch with:
  ```
  dotnet {masterDllPath} --configFile {appsettings.json}
  ```
  Or use `ASPNETCORE_ENVIRONMENT=Testing` + write to the standard location.
  
  Actually, simplest: Set `DOTNET_` env vars to override config values, or write an `appsettings.Testing.json` to the binary folder before each test. But the cleanest: pass `--configFile` as a custom CLI arg if master supports it.
  
  **Recommended:** Launch master with env vars via `ProcessStartInfo.Environment`:
  ```csharp
  new ProcessStartInfo("dotnet", $"\"{masterDllPath}\"")
  {
      WorkingDirectory = workDir,
      Environment = {
          ["Nas__Root"] = nasRoot,
          ["Snapshot__Path"] = snapshotPath,
          ["Snapshot__IntervalSeconds"] = "5",
          ["Paths__LogsRoot"] = logsRoot,
          ["Testing__Enabled"] = "true",
          // Kestrel URL:
          ["ASPNETCORE_URLS"] = $"http://127.0.0.1:{masterPort}",
      }
  }
  ```

- Parse `LOG_FILE=` from first stdout line: capture stdout line by line; first line matching `^LOG_FILE=(.+)$`
- `StopAsync`: `POST /api/test/shutdown`, wait for process exit up to 5 s, then Kill
- `Kill`: `process.Kill(entireProcessTree: true)`
- `RestartAsync`: await StopAsync then StartAsync

`AgentProcess`:
- Launches: `dotnet {agentDllPath}` with env vars:
  ```
  AgentId = "SIM-01"
  MasterUrl = "http://127.0.0.1:{masterPort}"
  Paths__DataRoot = {agentDataRoot}
  Paths__AppDataRoot = {agentAppDataRoot}
  Paths__LogsRoot = {agentLogsRoot}
  Testing__Enabled = "true"
  Testing__ListenPort = "{testApiPort}"
  ASPNETCORE_URLS = "http://127.0.0.1:{testApiPort}"
  ```
- Health check: `GET {testApiBaseUrl}/api/test/health` → 200
- Online check: `GET {masterBaseUrl}/api/status` → `agents[].presence == "Online"` for this agentId
- StopAsync via `POST {testApiBaseUrl}/api/test/shutdown`

`EventualAssertions.EventuallyAsync`:
```csharp
public static async Task EventuallyAsync(
    Func<Task<bool>> condition,
    TimeSpan? timeout = null,
    TimeSpan? pollInterval = null,
    string? description = null,
    Func<Task<DiagnosticBundle?>>? onTimeoutCapture = null,
    CancellationToken ct = default)
{
    var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
    var poll     = pollInterval ?? TimeSpan.FromMilliseconds(200);
    
    while (DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
    {
        if (await condition()) return;
        await Task.Delay(poll, ct);
    }
    
    DiagnosticBundle? bundle = null;
    if (onTimeoutCapture is not null)
        bundle = await onTimeoutCapture();
    
    throw new TestTimeoutException(description ?? "Condition not met within timeout", bundle);
}
```

`PreparedBundles`:
```csharp
public static async Task<PreparedBundle> ThreeJsonFilesAsync(TestCluster cluster, string bundleId, string version)
{
    // 1. Create source dir using BundleFactory
    var src = BundleFactory.CreateSource(cluster.Fs, "prep_" + bundleId, new Dictionary<string, byte[]> {
        ["config.json"] = Encoding.UTF8.GetBytes("{\"key\":\"value1\"}"),
        ["data.json"]   = Encoding.UTF8.GetBytes("{\"items\":[1,2,3]}"),
        ["meta.json"]   = Encoding.UTF8.GetBytes("{\"version\":\"" + version + "\"}"),
    });
    
    // 2. Publish via syncpub CLI (Phase 1 PublishCli)
    var nasRoot = cluster.Fs.NasRoot;
    var pubResult = await PublishCli.RunAsync(new PublishRequest(src, bundleId, version) { NasRoot = nasRoot });
    Assert.Equal(0, pubResult.ExitCode);
    
    // 3. Register bundle with master (POST /api/bundles + POST /api/bundles/{id}/versions)
    await cluster.MasterClient.RegisterBundleAsync(bundleId);
    await cluster.MasterClient.RegisterVersionAsync(bundleId, version);
    
    // 4. Read GroupHash from NAS manifest
    var manifest = BundleManifestReader.ReadManifestFromNas(nasRoot, bundleId, version);
    
    return new PreparedBundle(bundleId, version, manifest.GroupHash, src, 
        Path.Combine(nasRoot, "bundles", bundleId, "versions", version));
}
```

**`TestFsLayout` extension** — add `AgentDataRoot(agentId)`, `AgentLogsRoot(agentId)`, `AgentAppDataRoot(agentId)` methods that return `{RunRoot}/machines/{agentId}/data`, `{RunRoot}/machines/{agentId}/logs`, `{RunRoot}/machines/{agentId}/app-data`.

**Finding binary paths** — determine at test runtime using `AppContext.BaseDirectory` to find test dll, then navigate relative to solution root or use a known pattern:
```csharp
// In TestCluster or MasterProcess:
private static string FindMasterDll()
{
    // Navigate from test bin dir to solution root, then to master bin
    var testDir = AppContext.BaseDirectory; // e.g., .../test/SyncSystem.Tests.Integration/bin/Debug/net8.0/
    var solutionRoot = FindSolutionRoot(testDir);
    return Path.Combine(solutionRoot, "src", "SyncSystem.Master", "bin", "Debug", "net8.0", "SyncSystem.Master.dll");
}

private static string FindSolutionRoot(string startDir)
{
    var dir = new DirectoryInfo(startDir);
    while (dir != null)
    {
        if (dir.GetFiles("*.sln").Any()) return dir.FullName;
        dir = dir.Parent;
    }
    throw new InvalidOperationException("Could not find solution root from " + startDir);
}
```

**Artifact capture on failure**: Use xUnit `ITestOutputHelper` for logging; capture artifacts in `DisposeAsync` by checking if the test's `ITestResultState` indicates failure. In xUnit v2, use `TestContext.Current` from the `Xunit.Extensions.AssemblyFixture` or the standard xUnit approach of catching exceptions. Simplest: always capture and write artifacts, then delete them if test passes. Or: set a flag via `TestCluster.MarkFailed()` called from a custom `[TestCleanup]` or by the test itself.

Actually for xUnit v2, the cleanest approach: always write diagnostic bundle on dispose, but only keep artifacts if `process.ExitCode != 0` (i.e., test failed). Since we can't detect test failure in `DisposeAsync` directly in xUnit v2, store artifacts always and rely on `KeepArtifacts` flag. The test can call `cluster.KeepArtifacts = true` after an assertion failure... but that doesn't work well. 

Simpler approach: Always preserve artifacts. The `TestFsLayout.DeleteAsync` in `Phase1Workspace` already deletes the run directory. For `TestCluster`, add a `bool PreserveArtifacts` property (default false for basic tests, set to true via topology setting). Integration tests that care about artifact capture can set `PreserveArtifacts = true`.

Or: Override and write the diagnostic bundle in DisposeAsync unconditionally to `{ArtifactsRoot}/{testName}-{ts}/`, but only if the test threw an exception. Pass the `ITestOutputHelper` and use a `TestFailureDetector` wrapper.

For Phase 2, the simplest approach that makes tests pass: just try to capture in DisposeAsync if the test name is available (from ITestOutputHelper), write to `_artifacts/`, move on.

**`StrayProcessKiller` update** — add `SyncMaster` and `SyncAgent` to the list of process names to kill.

**`.github/workflows/phase2-tests.yml`:**
```yaml
name: Phase 2 Tests
on: [push, pull_request]
jobs:
  test:
    runs-on: windows-latest
    timeout-minutes: 15
    steps:
      - uses: actions/checkout@v4
      - uses: actions/setup-dotnet@v4
        with:
          dotnet-version: '8.0.x'
      - name: Kill stray processes
        run: |
          Get-Process -Name dotnet, syncpub, SyncMaster, SyncAgent -ErrorAction SilentlyContinue | Stop-Process -Force
        shell: pwsh
      - name: Run Phase 1+2 tests
        run: .\scripts\run-tests.ps1 -Phase 1-2
        shell: pwsh
      - name: Upload test results
        if: always()
        uses: actions/upload-artifact@v4
        with:
          name: test-results
          path: '**/*.trx'
      - name: Upload test artifacts on failure
        if: failure()
        uses: actions/upload-artifact@v4
        with:
          name: test-artifacts
          path: '$env:TEMP\SyncSystem.Tests\_artifacts'
```

**`scripts/run-tests.ps1` update** — handle `-Phase 2` and `-Phase 1-2` parameters.

**Success Conditions:** Per SYN-P2-010 success conditions in TASK-DETAIL.md.

---

### SYN-P2-011: Phase 2 Integration Tests

**Goal:** Write all Phase 2 integration test cases in `Phase2IntegrationTests.cs`.

**Key Implementation Notes:**

All tests in `SyncSystem.Tests.Integration`, decorated `[Trait("Phase", "2")]`.

**File:** `test/SyncSystem.Tests.Integration/Phase2IntegrationTests.cs`

```csharp
[Trait("Phase", "2")]
public sealed class Phase2IntegrationTests
{
    private readonly ITestOutputHelper _output;
    public Phase2IntegrationTests(ITestOutputHelper output) => _output = output;
    
    // §6.1 Cluster Startup
    [Fact] public async Task Cluster_MinimalTopology_StartsAndStops() { ... }
    [Fact] public async Task Cluster_FailsToStart_PortInUse_NoZombies() { ... }
    [Fact] public async Task Cluster_Dispose_LeavesNoZombieProcesses() { ... }
    [Fact] public async Task Cluster_MasterPlusAgents5_AllOnline() { ... }
    
    // §6.2 SignalR Registration
    [Fact] public async Task Agent_RegistersOnStartup() { ... }
    [Fact] public async Task Agent_GracefulStop_BecomesUnreachable() { ... }
    [Fact] public async Task Agent_Reconnects_AfterRestart() { ... }
    [Fact] public async Task Agent_HardKill_BecomesUnreachableWithinTimeout() { ... }
    [Fact] public async Task MultipleAgents_RegisterSimultaneously() { ... }
    
    // §6.3 Basic Deploy
    [Fact] public async Task Deploy_SingleAgent_ReachesActive() { ... }
    [Fact] public async Task Deploy_ManifestDownloadedCorrectly() { ... }
    [Fact] public async Task Deploy_BundleZipHashMatches() { ... }
    [Fact] public async Task Deploy_ActiveJunctionPointsToVersionDir() { ... }
    [Fact] public async Task Deploy_FiveAgents_AllReachActive() { ... }
    
    // §6.4 State Machine
    [Fact] public async Task StateMachine_KeyMilestonesInOrder() { ... }
    [Fact] public async Task StateMachine_TraceEntriesMonotonicallyNonDecreasing() { ... }
    [Fact] public async Task StateMachine_TransferringObservable() { ... }
    [Fact] public async Task StateMachine_SqliteBundleStateActive() { ... }
    
    // §6.5 Snapshot
    [Fact] public async Task Snapshot_FileExistsAfterInterval() { ... }
    [Fact] public async Task Snapshot_ContainsIntentAfterDeploy() { ... }
    [Fact] public async Task Snapshot_ForceSnapshotEndpoint_UpdatesMtime() { ... }
    [Fact] public async Task Snapshot_SchemaVersionIsOne() { ... }
    [Fact] public async Task Snapshot_GracefulShutdown_WritesSnapshot() { ... }
    
    // §6.6 Restart Resilience
    [Fact] public async Task Master_Restart_PreservesCompletedDeployment() { ... }
    [Fact] public async Task Master_CrashRestart_AgentReplaysState() { ... }
    [Fact] public async Task Agent_GracefulRestart_BundleRemainsActive() { ... }
    [Fact] public async Task Agent_HardCrash_MidTransfer_RecoversAfterRestart() { ... }
    
    // §6.7 Test API
    [Fact] public async Task TestApi_MasterState_ReturnsFullState() { ... }
    [Fact] public async Task TestApi_AgentState_ReturnsPerBundleStates() { ... }
    [Fact] public async Task TestApi_DiagnosticBundle_AllSectionsPopulated() { ... }
    [Fact] public async Task TestApi_IntentTrace_MultipleEntriesChronological() { ... }
    [Fact] public async Task TestApi_Health_Returns200_BothProcesses() { ... }
    
    // §6.8 Diagnostic Capture
    [Fact] public async Task DiagnosticCapture_IntentionalTimeout_ArtifactsPresent() { ... }
    [Fact] public async Task DiagnosticCapture_BundleJsonParseable() { ... }
    [Fact] public async Task DiagnosticCapture_FailureSummaryPresent() { ... }
}
```

**Pattern for deploy tests:**
```csharp
[Fact]
public async Task Deploy_SingleAgent_ReachesActive()
{
    var topo = TestClusterTopologyBuilder.Minimal();
    await using var cluster = await TestCluster.StartAsync(topo, _output);
    
    var bundle = await PreparedBundles.ThreeJsonFilesAsync(cluster, "Cfg-A", "v1");
    
    var resp = await cluster.MasterClient.DeployAsync(new DeployRequest(
        IntentId: Guid.NewGuid().ToString(),
        BundleId: bundle.BundleId,
        Version:  bundle.Version,
        Target:   new TargetSpec("Agent", AgentIds: ["SIM-01"])));
    
    Assert.Equal(202, resp.StatusCode); // or check response directly
    
    await cluster.EventuallyAsync(
        async () =>
        {
            var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
            return state?.State == "Active" && state.CurrentVersion == bundle.Version;
        },
        description: "agent reaches Active for " + bundle.BundleId);
    
    var agentDataRoot = cluster.Fs.AgentDataRoot("SIM-01");
    var versionDir = Path.Combine(agentDataRoot, "versions", bundle.BundleId, bundle.Version);
    FsAssertions.DirectoryExists(versionDir);
    FsAssertions.FileExists(Path.Combine(versionDir, "manifest.json"));
    FsAssertions.FileExists(Path.Combine(versionDir, "bundle.zip"));
    
    var junctionPath = Path.Combine(agentDataRoot, "active", bundle.BundleId);
    FsAssertions.JunctionTargetEquals(junctionPath, versionDir);
}
```

**For restart tests:**
```csharp
[Fact]
public async Task Master_Restart_PreservesCompletedDeployment()
{
    var topo = TestClusterTopologyBuilder.Minimal()
        with { SnapshotIntervalSeconds = 1 }; // fast snapshot
    await using var cluster = await TestCluster.StartAsync(topo, _output);
    
    var bundle = await PreparedBundles.SingleSmallFileAsync(cluster, "Persist-A", "v1");
    await DeployAndWaitActive(cluster, bundle, "SIM-01");
    
    // Force snapshot, then restart master
    await cluster.MasterClient.ForceSnapshotAsync();
    await cluster.Master.RestartAsync(CancellationToken.None);
    
    // Agent should re-register and intent should be Complete
    await cluster.EventuallyAsync(
        async () => (await cluster.AgentClient("SIM-01").HealthAsync()),
        description: "agent reconnects after master restart");
    
    var intent = await cluster.MasterClient.GetIntentsAsync();
    Assert.Contains(intent, i => i.BundleId == bundle.BundleId && i.State == "Complete");
}
```

**Important:** All tests must use `EventuallyAsync` — no `Task.Delay`-based waits. Use `cluster.EventuallyAsync` which pre-wires diagnostic capture.

**Success Conditions:** Per SYN-P2-011 success conditions in TASK-DETAIL.md.

---

## Deliverables Summary

| Task | New/Modified | Description |
|------|-------------|-------------|
| SYN-P2-001 | NEW | `SyncSystem.Contracts` + `SyncSystem.Master` skeleton |
| SYN-P2-002 | NEW | `SyncSystem.Agent` + SignalR register/presence |
| SYN-P2-003 | MOD Master | Bundle registry REST API |
| SYN-P2-004 | MOD Master | Deploy intent REST API + dispatcher |
| SYN-P2-005 | MOD Agent | State machine + SQLite |
| SYN-P2-006 | MOD Both | Stub transfer + data-plane route |
| SYN-P2-007 | MOD Agent | NTFS junction activation |
| SYN-P2-008 | MOD Master | JSON snapshot service |
| SYN-P2-009 | MOD Master | Operator UI (wwwroot) |
| SYN-P2-010 | MOD Tests | Phase 2 test framework |
| SYN-P2-011 | MOD Tests | Phase 2 integration tests |

## Required Additions to SyncSystem.sln

```
src/SyncSystem.Contracts/SyncSystem.Contracts.csproj
src/SyncSystem.Master/SyncSystem.Master.csproj
src/SyncSystem.Agent/SyncSystem.Agent.csproj
```

All three must be added to the solution with `dotnet sln add`.

## NuGet Packages Required

### SyncSystem.Master
- `Serilog.AspNetCore` (latest stable)
- `Serilog.Sinks.File`
- `Serilog.Formatting.Compact`
- `Microsoft.AspNetCore.SignalR` (included in ASP.NET Core 8)
- `Microsoft.Data.Sqlite` (not needed P2-001 but add for later tasks)

### SyncSystem.Agent
- `Microsoft.AspNetCore.SignalR.Client`
- `Microsoft.Data.Sqlite`
- `Serilog.Extensions.Hosting`
- `Serilog.Sinks.File`
- `Serilog.Formatting.Compact`

### SyncSystem.Tests.Integration (additions)
- No new packages needed; `SyncSystem.Contracts` reference added

### SyncSystem.Contracts
- No NuGet dependencies (pure record types with System.Text.Json attributes)

## Critical Notes

1. **`TESTING_ENABLED` compile symbol** — MUST be Debug-only. Use:
   ```xml
   <PropertyGroup Condition="'$(Configuration)' == 'Debug'">
     <DefineConstants>$(DefineConstants);TESTING_ENABLED</DefineConstants>
   </PropertyGroup>
   ```

2. **Agent config file** — Agent uses `agent.json` (NOT `appsettings.json`). Use:
   ```csharp
   builder.Configuration.SetBasePath(AppContext.BaseDirectory).AddJsonFile("agent.json", optional: true);
   ```
   Test framework passes config via environment variables.

3. **NTFS junction creation** — Use `cmd /c mklink /J "{junction}" "{target}"` for simplicity. Test with `Path.GetLinkTarget(junctionPath)` to verify.

4. **`LOG_FILE=` line** — Must be the ABSOLUTE FIRST line on stdout. Write it before calling `app.Run()` or `host.Run()`.

5. **Master `INasPaths`** — Master needs its own `NasPaths` implementation (or reuse from `SyncSystem.Publish`) to build `{nasRoot}/bundles/{bundleId}/versions/{version}/` paths. The data-plane route uses this to serve files.

6. **`Activate` command dispatch** — In Phase 2, the master sends both `Stage` AND `Activate` commands. `Stage` is sent by `IntentDispatcher`. `Activate` should be sent automatically when the agent reports `ReadyToActivate` state (or the master polls and dispatches). Design choice: master sends `Activate` when agent reports `ReadyToActivate` via `ReportStatus`. Implement in `SyncHub.ReportStatus`:
   ```csharp
   if (report.State == "ReadyToActivate")
   {
       var intent = await _intentRepo.GetByAgentAndBundleAsync(agentId, report.BundleId!, ct);
       if (intent != null)
       {
           var activateCmd = new Command(intent.IntentId + "-activate", "Activate", report.BundleId, report.Version, null);
           var connId = _fleet.GetConnectionId(agentId);
           if (connId != null)
               await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", activateCmd, ct);
       }
   }
   ```
   
   Actually: re-read the design. From phase2_design.md §10.1:
   > "For online agents, master dispatches Stage command immediately. When agent reaches ReadyToActivate and AcksCommand with Complete for Stage, master dispatches Activate."
   
   So the flow is:
   - Master dispatches `Stage` command with `CommandId = intentId`
   - Agent works through to `ReadyToActivate`, then sends `AckCommand(intentId, "Complete")`
   - Master receives ack, transitions intent to... but wait, Stage Complete should trigger Activate dispatch
   
   Revised `AckCommand` handler:
   ```csharp
   case "Complete":
       await _intentRepo.UpdateStateAsync(ack.CommandId, "StagingComplete");
       // If the intent has a pending activation phase, dispatch Activate
       var intent = await _intentRepo.GetAsync(ack.CommandId);
       if (intent.Phase == "Stage")  // or check current state
       {
           var activateCmd = new Command(ack.CommandId, "Activate", intent.BundleId, intent.Version, null);
           var connId = _fleet.GetConnectionId(intent.AgentId);
           if (connId != null)
               await _hubContext.Clients.Client(connId).SendAsync("ReceiveCommand", activateCmd, ct);
           await _intentRepo.UpdateStateAsync(ack.CommandId, "Activating");
       }
       break;
   ```
   
   But this requires tracking "phase" per intent. Simpler approach for Phase 2:
   - When `AckCommand(intentId, Complete)` arrives and the intent is in `Executing` (i.e., Stage just completed), automatically dispatch `Activate` command with `CommandId = intentId + "-act"`
   - When `AckCommand(intentId + "-act", Complete)` arrives, mark intent as `Complete`
   
   Or even simpler: **bundle Stage + Activate into a single intent flow**:
   - `POST /api/deploy` creates intent with `Phase = "Pending"`
   - `IntentDispatcher.DispatchAsync` sends `Stage` command with `CommandId = intentId`
   - When `AckCommand(intentId, Complete)` arrives, dispatcher sends `Activate` with `CommandId = intentId` (same ID, but action is Activate)
   - Agent is idempotent on CommandId: checks current state — if already `ReadyToActivate`, proceeds with Activate
   
   Actually, command IDs should be unique per action. Use `intentId + ":stage"` and `intentId + ":activate"`. Simplest for Phase 2: just use the `intentId` for Stage, and `intentId` for Activate (agent checks current bundle state to determine action). This requires the agent to not just look up by CommandId but also check its bundle state.
   
   **Recommended for Phase 2 simplicity:**
   - All commands for an intent use the `intentId` as `CommandId`
   - The `Action` field tells the agent what to do
   - For Stage → Activate pipeline: master tracks state in `Intent.State`:
     - `Pending` → dispatch Stage command
     - `Staging` (= agent working on Stage)
     - `StagedOnAgent` (= agent acked Stage complete) → dispatch Activate
     - `Activating` (= agent working on Activate)
     - `Complete` (= agent acked Activate complete)
   - `AckCommand` transitions:
     - `intentId, Complete` when intent is `Staging` → set `StagedOnAgent`, dispatch `Activate(intentId, "Activate", ...)`
     - `intentId, Complete` when intent is `Activating` → set `Complete`
     - `intentId, Failed` → set `Failed`, enqueue operator message
     - `intentId, Received` → set `Staging` (if was Executing for Stage) or `Activating` (if was executing Activate)

   Actually, re-reading phase2_test_design.md §7.2:
   ```
   var resp = await cluster.MasterClient.DeployAsync(new DeployRequest(
       IntentId:        Guid.NewGuid().ToString(),
       ...));
   
   await cluster.EventuallyAsync(
       async () => {
           var state = await cluster.AgentClient("SIM-01").GetBundleStateAsync(bundle.BundleId);
           return state?.State == "Active" && state.CurrentVersion == bundle.Version;
       }, ...);
   ```
   
   This shows `POST /api/deploy` → agent eventually reaches `Active`. The master must orchestrate Stage + Activate automatically. The test doesn't manually dispatch Activate.

   **Final approach:** Implement two-phase orchestration in `AckCommand`:
   - Store "sub-intent phase" in the intent record: `StageCommandId` and `ActivateCommandId`
   - When agent acks `StageCommandId` as `Complete`: dispatch `Activate` with a new `CommandId = Guid.NewGuid()`; store as `ActivateCommandId`; update intent state to `Activating`
   - When agent acks `ActivateCommandId` as `Complete`: update intent state to `Complete`
   
   For Phase 2, intent might have:
   ```csharp
   record Intent(
       string IntentId,
       string AgentId, 
       string BundleId,
       string Version,
       string State,          // Pending, Executing, StagedOnAgent, Activating, Complete, Failed, Cancelled
       string? StageCommandId,
       string? ActivateCommandId,
       DateTimeOffset CreatedAt,
       DateTimeOffset UpdatedAt,
       List<HistoryEntry> History
   )
   ```
   
   This is the cleanest design. Implement it this way.

7. **`GET /api/intents` response format** — The `IntentDetail` returned should show the human-readable states (Pending, Executing, Complete, etc.), not internal sub-states.

8. **Phase 1 tests must still pass** — Don't break any Phase 1 test. The integration test framework changes must be backward-compatible.

9. **`IFleetState.GetConnectionId(agentId)`** — Needed by `IntentDispatcher` and `SyncHub.ReportStatus`. Add to the interface.

10. **Agent binary paths** — The test framework needs to find the compiled binary. The master binary is at `{solutionRoot}/src/SyncSystem.Master/bin/Debug/net8.0/SyncSystem.Master.dll` and agent at `{solutionRoot}/src/SyncSystem.Agent/bin/Debug/net8.0/SyncSystem.Agent.dll`. Use the `FindSolutionRoot` pattern described above.

## Test Count Expectation

Phase 2 should add approximately **35-40 new integration tests** (from Phase2IntegrationTests.cs) on top of the existing 185, bringing the total to ~220-225 tests.

## Work Order

Implement tasks in this order (dependency chain):
1. SYN-P2-001 (Contracts + Master skeleton)
2. SYN-P2-002 (Agent + SignalR register)
3. SYN-P2-003 (Bundle registry REST)
4. SYN-P2-004 (Intent/deploy REST + AckCommand)
5. SYN-P2-005 (Agent state machine + SQLite)
6. SYN-P2-006 (Stub transfer + data-plane route)
7. SYN-P2-007 (Atomic activation)
8. SYN-P2-008 (Snapshot service)
9. SYN-P2-009 (Operator UI)
10. SYN-P2-010 (Test framework Phase 2 additions)
11. SYN-P2-011 (Phase 2 integration tests)

## Report Requirements

Create `.dev/syncer/reports/BATCH-04-REPORT.md` with:
- Tasks completed
- Files created/modified
- Test results: `dotnet test SyncSystem.sln -c Debug --logger "console;verbosity=minimal"`
- Any issues encountered and how resolved
- Any P1/P2/P3 issues found
