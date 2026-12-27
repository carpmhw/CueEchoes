using System.Text.Json.Serialization;

namespace CueEchoes.Api.Audit;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ReviewRequest(string Decision);

/// <summary>原始事件只供查閱。</summary>
public static class AuditEndpoints
{
    /// <summary>unresolved 只列出結果未知或中途中斷、需要人工核對的項目。</summary>
    public static void MapAuditEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/audit/export", AuditExport.DownloadAsync);
        routes.MapGet("/api/audit", async (AuditLog audit, HttpRequest request) =>
            AuditFilter.Parse(request.Query) is { } filter
                ? Results.Ok(await audit.ListAsync(filter)) : Results.BadRequest());
        routes.MapGet("/api/audit/{id:long}", async (AuditLog audit, long id) =>
            (await audit.ReadAsync(null, 1, id)).SingleOrDefault() is { } entry
                ? Results.Ok(entry) : Results.NotFound());
        routes.MapPost("/api/audit/{id:long}/review", (AuditLog audit, long id, ReviewRequest body, HttpContext context) =>
            body.Decision is "applied" or "notApplied"
                ? audit.ReviewAsync(id, body.Decision, context.User.Identity!.Name!)
                : Task.FromResult(Results.BadRequest()));
    }
}
