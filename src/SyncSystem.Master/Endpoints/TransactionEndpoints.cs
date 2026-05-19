using SyncSystem.Master.Services;

namespace SyncSystem.Master.Endpoints;

public static class TransactionEndpoints
{
    public static void MapTransactionEndpoints(this WebApplication app)
    {
        app.MapGet("/api/transactions", ListTransactions);
        app.MapGet("/api/transactions/{transactionId}", GetTransaction);
        app.MapDelete("/api/transactions/{transactionId}", CancelTransaction);
        app.MapPost("/api/transactions/{transactionId}/commit", ForceCommitTransaction);
        app.MapPost("/api/transactions/{transactionId}/rollback", RollbackTransaction);
        app.MapGet("/api/groups/{groupId}/readiness", GetGroupReadiness);
    }

    private static async Task<IResult> ListTransactions(
        IDeploymentTransactionService txService,
        string? state = null,
        string? bundleId = null,
        CancellationToken ct = default)
    {
        var list = bundleId is not null
            ? await txService.ListByBundleAsync(bundleId, ct)
            : await txService.ListAsync(ct);

        if (state is not null)
            list = list.Where(t => t.State.ToString() == state).ToList();

        return Results.Ok(list);
    }

    private static async Task<IResult> GetTransaction(
        string transactionId,
        IDeploymentTransactionService txService,
        CancellationToken ct)
    {
        var tx = await txService.GetAsync(transactionId, ct);
        if (tx is null) return Results.NotFound(new { error = $"Transaction '{transactionId}' not found." });
        return Results.Ok(tx);
    }

    private static async Task<IResult> CancelTransaction(
        string transactionId,
        IDeploymentTransactionService txService,
        bool rollback = false,
        CancellationToken ct = default)
    {
        try
        {
            await txService.CancelAsync(transactionId, rollback, ct);
            return Results.NoContent();
        }
        catch (NotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (ConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> ForceCommitTransaction(
        string transactionId,
        IDeploymentTransactionService txService,
        CancellationToken ct)
    {
        try
        {
            await txService.ForceCommitAsync(transactionId, ct);
            return Results.Accepted();
        }
        catch (NotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (ConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> RollbackTransaction(
        string transactionId,
        IDeploymentTransactionService txService,
        CancellationToken ct)
    {
        try
        {
            await txService.RollbackAsync(transactionId, ct);
            return Results.Accepted();
        }
        catch (NotFoundException ex)
        {
            return Results.NotFound(new { error = ex.Message });
        }
        catch (ConflictException ex)
        {
            return Results.Conflict(new { error = ex.Message });
        }
    }

    private static async Task<IResult> GetGroupReadiness(
        string groupId,
        ISessionReadinessService readiness,
        CancellationToken ct)
    {
        var result = await readiness.ComputeReadinessAsync(groupId, ct);
        return Results.Ok(result);
    }
}
