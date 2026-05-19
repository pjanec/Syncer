using SyncSystem.Master.Models;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class RecordingsEndpoints
{
    public static void MapRecordingsEndpoints(this WebApplication app)
    {
        // POST /api/recordings — declare a recording upload for one node
        app.MapPost("/api/recordings", async (DeclareRecordingRequest req, ISessionService sessionService,
            IIntentRepository intentRepo, IIntentDispatcher dispatcher,
            ISiteConfigStore siteConfig, IFleetState fleet, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.SessionId))
                return Results.BadRequest("sessionId required");
            if (req.LogicalNodeId <= 0)
                return Results.BadRequest("logicalNodeId required");

            // Find the agent hosting this logicalNodeId
            var topo = siteConfig.Current?.Topology;
            if (topo is null)
                return Results.Problem("Topology not loaded", statusCode: 503);

            var agentEntry = topo.Agents.FirstOrDefault(a => a.LogicalNodeIds.Contains(req.LogicalNodeId));
            if (agentEntry is null)
                return Results.BadRequest($"No agent found for logicalNodeId={req.LogicalNodeId}");

            var agentId = agentEntry.AgentId;

            // GetOrCreate session
            await sessionService.GetOrCreateAsync(req.SessionId, ct);

            // Create intent
            var intentId = $"rec-{req.SessionId}-{req.LogicalNodeId}-{Guid.NewGuid():N}";
            var totalChunks = 0; // will be computed by agent from actual zip
            var intent = new Intent
            {
                IntentId = intentId,
                AgentId = agentId,
                BundleId = "",
                Version = "",
                State = "Pending",
                Kind = "RecordingUpload",
                SessionId = req.SessionId,
                LogicalNodeId = req.LogicalNodeId,
                DeclaredFiles = req.Files,
                TotalChunks = totalChunks,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            };

            await intentRepo.CreateAsync(intent, ct);
            await sessionService.AddUploadIntentAsync(req.SessionId, req.LogicalNodeId, intentId, ct);
            await dispatcher.DispatchRecordingUploadAsync(intent, ct);

            return Results.Accepted(value: new { intentId, sessionId = req.SessionId, logicalNodeId = req.LogicalNodeId });
        });

        // POST /api/sessions/{sessionId}/finalize
        app.MapPost("/api/sessions/{sessionId}/finalize", async (
            string sessionId,
            HttpRequest request,
            ISessionService sessionService,
            CancellationToken ct) =>
        {
            var force = request.Query.ContainsKey("force") &&
                        (request.Query["force"] == "true" || request.Query["force"] == "1");
            FinalizeSessionBody? body = null;
            if (request.HasJsonContentType())
            {
                try { body = await request.ReadFromJsonAsync<FinalizeSessionBody>(ct); }
                catch { /* malformed body — treat as no body */ }
            }
            var result = await sessionService.FinalizeAsync(sessionId, force, body?.ExpectedNodes, ct);
            return result switch
            {
                { NotFound: true } => Results.NotFound(),
                { Conflict: true } => Results.Conflict(new
                {
                    missingNodes = result.MissingNodes,
                    pendingIntents = result.PendingIntents
                }),
                _ => Results.Ok(new
                {
                    status      = result.Status.ToString(),
                    finalizedAt = result.FinalizedAt,
                    missingNodes = result.MissingNodes
                })
            };
        });

        // GET /api/sessions — list sessions with optional cursor pagination and status filter
        app.MapGet("/api/sessions", async (int? limit, string? cursor, string? status, ISessionService sessionService, CancellationToken ct) =>
        {
            var all = await sessionService.ListAsync(ct);
            var pageSize = Math.Clamp(limit ?? 50, 1, 200);

            // Optional status filter
            if (!string.IsNullOrWhiteSpace(status))
            {
                var statusLower = status.Trim().ToLowerInvariant();
                all = all.Where(s => s.Status.ToString().ToLowerInvariant() == statusLower).ToList();
            }

            // Apply cursor: skip sessions until we find cursor sessionId
            if (!string.IsNullOrWhiteSpace(cursor))
            {
                var idx = all.FindIndex(s => s.SessionId == cursor);
                if (idx >= 0)
                    all = all.Skip(idx + 1).ToList();
            }

            var items = all.Take(pageSize).Select(s => ToDto(s)).ToList();
            var nextCursor = items.Count == pageSize && all.Count > pageSize
                ? all.Skip(pageSize).FirstOrDefault()?.SessionId
                : null;

            return Results.Ok(new { items, nextCursor });
        });

        // GET /api/sessions/{sessionId}
        app.MapGet("/api/sessions/{sessionId}", async (string sessionId, ISessionService sessionService, CancellationToken ct) =>
        {
            var session = await sessionService.GetAsync(sessionId, ct);
            return session is null ? Results.NotFound() : Results.Ok(ToDto(session));
        });

        // DELETE /api/sessions/{sessionId}
        app.MapDelete("/api/sessions/{sessionId}", async (string sessionId, ISessionService sessionService,
            IIntentRepository intentRepo, IIntentDispatcher dispatcher, ISiteConfigStore siteConfig,
            IConfiguration cfg, CancellationToken ct) =>
        {
            var session = await sessionService.GetAsync(sessionId, ct);
            if (session is null) return Results.NotFound();

            // Reject if any uploads in-flight
            if (session.UploadIntents.Any(u => u.State == "Pending"))
                return Results.Conflict(new { error = "Session has pending uploads" });

            // Move NAS directory to trash
            var nasRoot = cfg["Recordings:NasRoot"] ?? cfg["Nas:LocalPath"] ?? cfg["Nas:Root"] ?? "";
            if (!string.IsNullOrWhiteSpace(nasRoot))
            {
                var sessionDir = Path.Combine(nasRoot, "Recordings", sessionId);
                if (Directory.Exists(sessionDir))
                {
                    var trashRoot = Path.Combine(nasRoot, "Recordings", "_trash");
                    Directory.CreateDirectory(trashRoot);
                    var trashDest = Path.Combine(trashRoot, $"{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}-{sessionId}");
                    Directory.Move(sessionDir, trashDest);
                }
            }

            await sessionService.DeleteAsync(sessionId, ct);

            // Broadcast EvictSession to all agents
            var topo = siteConfig.Current?.Topology;
            if (topo is not null)
            {
                foreach (var agentEntry in topo.Agents)
                {
                    var evictId = $"evict-{sessionId}-{agentEntry.AgentId}-{Guid.NewGuid():N}";
                    var evictIntent = new Intent
                    {
                        IntentId = evictId,
                        AgentId = agentEntry.AgentId,
                        BundleId = "",
                        Version = "",
                        State = "Pending",
                        Kind = "EvictSession",
                        SessionId = sessionId,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    };
                    try
                    {
                        await intentRepo.CreateAsync(evictIntent, ct);
                        await dispatcher.DispatchEvictSessionAsync(evictIntent, ct);
                    }
                    catch { /* non-fatal if agent offline */ }
                }
            }

            return Results.NoContent();
        });

        // POST /api/recordings/replay — replay a session to specific nodes
        app.MapPost("/api/recordings/replay", async (ReplayRequest req, ISessionService sessionService,
            IIntentRepository intentRepo, IIntentDispatcher dispatcher, ISiteConfigStore siteConfig, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(req.SessionId))
                return Results.BadRequest("sessionId required");

            var session = await sessionService.GetAsync(req.SessionId, ct);
            if (session is null) return Results.NotFound();

            var topo = siteConfig.Current?.Topology;
            if (topo is null) return Results.Problem("Topology not loaded", statusCode: 503);

            var dispatched = new List<object>();
            foreach (var logicalNodeId in req.LogicalNodeIds ?? Array.Empty<int>())
            {
                var agentEntry = topo.Agents.FirstOrDefault(a => a.LogicalNodeIds.Contains(logicalNodeId));
                if (agentEntry is null) continue;

                var intentId = $"replay-{req.SessionId}-{logicalNodeId}-{Guid.NewGuid():N}";
                var intent = new Intent
                {
                    IntentId = intentId,
                    AgentId = agentEntry.AgentId,
                    BundleId = "",
                    Version = "",
                    State = "Pending",
                    Kind = "RecordingDownload",
                    SessionId = req.SessionId,
                    LogicalNodeId = logicalNodeId,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                };

                await intentRepo.CreateAsync(intent, ct);
                await dispatcher.DispatchRecordingDownloadAsync(intent, ct);
                dispatched.Add(new { intentId, logicalNodeId });
            }

            return Results.Accepted(value: new { sessionId = req.SessionId, dispatched });
        });
    }

    private static object ToDto(SyncSystem.Master.Models.RecordingSession s) => new
    {
        sessionId = s.SessionId,
        status = s.Status.ToString(),
        createdAt = s.CreatedAt,
        updatedAt = s.UpdatedAt,
        uploadIntents = s.UploadIntents.Select(u => new
        {
            logicalNodeId = u.LogicalNodeId,
            intentId = u.IntentId,
            state = u.State,
        }).ToList(),
    };

    private sealed record DeclareRecordingRequest(
        string SessionId,
        int LogicalNodeId,
        IReadOnlyList<SyncSystem.Contracts.DeclaredFileMeta>? Files);

    private sealed record ReplayRequest(
        string SessionId,
        IReadOnlyList<int>? LogicalNodeIds);

    public sealed record FinalizeSessionBody(IReadOnlyList<int>? ExpectedNodes = null);
}
