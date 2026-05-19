using SyncSystem.Master.Models;
using SyncSystem.Master.Services;
using SyncSystem.Contracts;

namespace SyncSystem.Master.Endpoints;

public static class MessageEndpoints
{
    public static void MapMessageEndpoints(this WebApplication app)
    {
        app.MapGet("/api/messages", ListMessages);
        app.MapDelete("/api/messages/{messageId}", DismissMessage);
    }

    private static async Task<IResult> ListMessages(
        IOperatorMessageQueue messages,
        bool? dismissed = false,
        int limit = 50,
        CancellationToken ct = default)
    {
        var all = await messages.GetAllAsync(ct);
        return Results.Ok(new { items = all.Take(limit).Select(m =>
            new OperatorMessageSummary(m.MessageId, m.Severity, m.Title, m.Detail, m.CreatedAt)).ToList() });
    }

    private static async Task<IResult> DismissMessage(
        string messageId,
        IOperatorMessageQueue messages,
        CancellationToken ct)
    {
        var ok = await messages.DismissAsync(messageId, ct);
        if (!ok) return Results.NotFound();
        return Results.NoContent();
    }
}
