using SyncSystem.Contracts;
using SyncSystem.Master.Models;
using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class IntentEndpoints
{
    public static void MapIntentEndpoints(this WebApplication app)
    {
        app.MapPost("/api/deploy", Deploy);
        app.MapGet("/api/intents", ListIntents);
        app.MapGet("/api/intents/{intentId}", GetIntent);
        app.MapDelete("/api/intents/{intentId}", CancelIntent);
        app.MapPost("/api/intents/{intentId}/retry", RetryIntent);
    }

    private static async Task<IResult> Deploy(
        DeployRequest req,
        IIntentRepository intentRepo,
        IIntentDispatcher dispatcher,
        IIdentityResolver resolver,
        IFleetState fleet,
        ISiteConfigStore siteConfig,
        IBundleRegistry bundleRegistry,
        IDeploymentTransactionService txService,
        TimeProvider time,
        ISnapshotWriter snapshot,
        CancellationToken ct)
    {
        if (req.Target is null)
            return Results.Problem("target is required.", statusCode: 400);

        // Phase 9 validation: cooperative-hot-swap + RollbackAll is incompatible
        if (req.RequireCoordination == true)
        {
            var failurePolicy = req.FailurePolicy ?? "RollbackAll";
            if (failurePolicy == "RollbackAll" && await bundleRegistry.ExistsAsync(req.BundleId, ct))
            {
                var bundleDef = await bundleRegistry.GetAsync(req.BundleId, ct);
                if (bundleDef.ActivationMode == "cooperative-hot-swap")
                    return Results.Problem(
                        "cooperative-hot-swap bundles cannot use RollbackAll failure policy.",
                        statusCode: 400);
            }
        }

        var resolution = resolver.ResolveTarget(req.Target);

        if (resolution.IsBadRequest)
            return Results.Problem(resolution.ErrorMessage ?? "Invalid target.", statusCode: 400);

        if (resolution.IsNotFound)
            return Results.NotFound(new { error = resolution.ErrorMessage });

        if (resolution.IsEmptySet)
            return Results.Accepted(value: new DeployResponse(new List<IntentSummary>()));

        var intents = new List<IntentSummary>();
        var createdIntents = new List<Intent>();
        var now = time.GetUtcNow();
        var baseIntentId = string.IsNullOrWhiteSpace(req.IntentId) ? Guid.NewGuid().ToString() : req.IntentId;

        // Phase 9: pre-compute transactionId if coordination required
        var transactionId = req.RequireCoordination == true ? "txn-" + Guid.NewGuid().ToString("N")[..16] : null;

        foreach (var agentId in resolution.AgentIds)
        {
            var intentId = resolution.AgentIds.Count == 1 ? baseIntentId : $"{baseIntentId}-{agentId}";
            var intent = new Intent
            {
                IntentId   = intentId,
                AgentId    = agentId,
                BundleId   = req.BundleId,
                Version    = req.Version,
                State      = "Pending",
                CreatedAt  = now,
                UpdatedAt  = now,
                TargetType = req.Target.Type,
                SourceGroupId = req.Target.GroupId,
                SourceCapability = req.Target.CapabilityFilter,
                TransactionId = transactionId,
            };
            intent.History.Add(new Models.HistoryEntry { At = now, State = "Pending" });

            try
            {
                await intentRepo.CreateAsync(intent, ct);
            }
            catch (ConflictException)
            {
                // skip duplicate (idempotent)
            }

            await dispatcher.DispatchStageAsync(intent, ct);

            createdIntents.Add(intent);
            intents.Add(new IntentSummary(intentId, agentId, req.BundleId, req.Version, intent.State, intent.CreatedAt, intent.Kind, transactionId));
        }

        // Phase 9: create transaction record if required
        DeploymentTransaction? transaction = null;
        if (req.RequireCoordination == true && createdIntents.Count > 0)
        {
            var failurePolicy = req.FailurePolicy == "OperatorIntervention"
                ? FailurePolicy.OperatorIntervention
                : FailurePolicy.RollbackAll;

            var scope = req.Target.GroupId ?? req.Target.Type;
            var requiredAgents = new HashSet<string>(resolution.AgentIds, StringComparer.OrdinalIgnoreCase);

            transaction = await txService.CreateAsync(
                req.BundleId, req.Version, scope, failurePolicy, requiredAgents, createdIntents, ct);

            // Override the transactionId with the one from the service (which may differ)
            // Actually we pre-computed it, but we use the service's returned ID for consistency
            transactionId = transaction.TransactionId;

            // Update all intents with the correct transaction ID
            foreach (var intent in createdIntents)
                intent.TransactionId = transactionId;
        }

        // Phase 5: create proactive CacheWarm intents for each relay that serves deployed agents
        var cfg = siteConfig.Current;
        var masterAgentId = cfg.Topology.Master.AgentId;
        var relayIdsToWarm = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var agentId in resolution.AgentIds)
        {
            var agentDef = cfg.Topology.Agents.FirstOrDefault(a =>
                a.AgentId.Equals(agentId, StringComparison.OrdinalIgnoreCase));
            if (agentDef is null || agentDef.IsMaster || agentDef.IsRelay) continue;

            var segment = cfg.Topology.Segments.FirstOrDefault(s =>
                s.SegmentId.Equals(agentDef.SegmentId, StringComparison.OrdinalIgnoreCase));
            if (segment?.RelayAgentId is not { Length: > 0 } relayId) continue;
            if (relayId.Equals(masterAgentId, StringComparison.OrdinalIgnoreCase)) continue;

            relayIdsToWarm.Add(relayId);
        }

        foreach (var relayId in relayIdsToWarm)
        {
            var warmId = $"{baseIntentId}-warm-{relayId}";
            var warmIntent = new Intent
            {
                IntentId  = warmId,
                Kind      = "CacheWarm",
                AgentId   = relayId,
                BundleId  = req.BundleId,
                Version   = req.Version,
                State     = "Queued",
                CreatedAt = now,
                UpdatedAt = now,
            };
            warmIntent.History.Add(new Models.HistoryEntry { At = now, State = "Queued" });

            try { await intentRepo.CreateAsync(warmIntent, ct); }
            catch (ConflictException) { /* idempotent */ }

            await dispatcher.DispatchCacheWarmAsync(warmIntent, ct);
            intents.Add(new IntentSummary(warmId, relayId, req.BundleId, req.Version, warmIntent.State, now, "CacheWarm"));
        }

        snapshot.MarkDirty();

        if (transaction is not null)
        {
            return Results.Accepted(value: new DeployResponse(
                intents,
                TransactionId: transaction.TransactionId,
                State: transaction.State.ToString(),
                ResolvedAgents: transaction.RequiredAgents.ToList(),
                CreatedAt: transaction.CreatedAt));
        }

        return Results.Accepted(value: new DeployResponse(intents));
    }

    private static async Task<IResult> ListIntents(
        IIntentRepository intentRepo,
        string? state = null,
        string? agentId = null,
        string? bundleId = null,
        int limit = 100,
        CancellationToken ct = default)
    {
        var intents = await intentRepo.ListAsync(state, agentId, bundleId, ct);
        var items = intents.Take(limit).Select(MapToSummary).ToList();
        return Results.Ok(new { items, total = intents.Count });
    }

    private static async Task<IResult> GetIntent(
        string intentId,
        IIntentRepository intentRepo,
        CancellationToken ct)
    {
        try
        {
            var intent = await intentRepo.GetAsync(intentId, ct);
            return Results.Ok(MapToDetail(intent));
        }
        catch (NotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> CancelIntent(
        string intentId,
        IIntentRepository intentRepo,
        IIntentDispatcher dispatcher,
        ISafeWindowCoordinator coordinator,
        CancellationToken ct)
    {
        try
        {
            var intent = await intentRepo.GetAsync(intentId, ct);
            if (intent.State is "Complete" or "Failed" or "Cancelled")
            {
                // CacheWarm intents completing is a normal no-op (best-effort)
                if (intent.Kind == "CacheWarm") return Results.Ok();
                return Results.Problem("Intent is already in a terminal state.", statusCode: 409);
            }

            var wasAwaitingSafeWindow = intent.State == "AwaitingSafeWindow";
            await intentRepo.UpdateStateAsync(intentId, "Cancelled", ct: ct);

            if (wasAwaitingSafeWindow)
            {
                // Remove agent from coordinator's awaiting set
                coordinator.NotifyNotAwaiting(intent.AgentId, intent.BundleId);
                // Send Cancel command to agent so it reverts to ReadyToActivate
                await dispatcher.DispatchCancelAsync(intent, ct);
            }

            return Results.Ok();
        }
        catch (NotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static async Task<IResult> RetryIntent(
        string intentId,
        IIntentRepository intentRepo,
        IIntentDispatcher dispatcher,
        CancellationToken ct)
    {
        try
        {
            var intent = await intentRepo.GetAsync(intentId, ct);
            if (intent.State is "Pending" or "Staging" or "Executing" or "Activating")
                return Results.Problem("Intent is not in a retriable state.", statusCode: 409);

            await intentRepo.UpdateStateAsync(intentId, "Pending", ct: ct);
            await dispatcher.DispatchStageAsync(intent, ct);
            return Results.Ok();
        }
        catch (NotFoundException)
        {
            return Results.NotFound();
        }
    }

    private static IntentSummary MapToSummary(Intent i) =>
        new(i.IntentId, i.AgentId, i.BundleId, i.Version, i.State, i.CreatedAt, i.Kind);

    private static IntentDetail MapToDetail(Intent i) =>
        new(i.IntentId, i.AgentId, i.BundleId, i.Version, i.State, i.CreatedAt, i.UpdatedAt,
            i.History.Select(h => new Contracts.HistoryEntry(h.At, h.State, h.Detail)).ToList());
}
