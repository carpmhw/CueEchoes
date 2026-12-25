namespace CueEchoes.Api.Audit;

/// <summary>稽核查詢。只提供讀取，不能從後台修改或刪除紀錄。</summary>
public static class AuditEndpoints
{
    /// <summary>unresolved 只列出結果未知或中途中斷、需要人工核對的項目。</summary>
    public static void MapAuditEndpoints(this IEndpointRouteBuilder routes) =>
        routes.MapGet("/api/audit", (AuditLog audit, long? before, bool unresolved = false) => audit.ListAsync(before, unresolved));
}
