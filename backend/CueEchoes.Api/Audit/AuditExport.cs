using System.Text;
using System.Text.Json;

namespace CueEchoes.Api.Audit;

internal static class AuditExport
{
    private const int Limit = 5000;

    // 兩種格式共用明確欄位清單，避免日後增加事件欄位時一併匯出。
    internal static async Task<IResult> DownloadAsync(AuditLog audit, HttpRequest request)
    {
        var format = (string?)request.Query["format"];
        if (format is not ("csv" or "json") || AuditFilter.Parse(request.Query) is not { Before: null } filter)
            return Results.BadRequest();
        var entries = await audit.ReadAsync(filter, Limit + 1);
        if (entries.Count > Limit)
            return Results.BadRequest(new { code = "audit-limit", title = "超過 5,000 筆，請縮小查詢範圍。" });
        var rows = entries.Select(e => new
        {
            e.Id, e.TrackingId, e.Actor, e.Username, e.Topic, e.Permission, e.Action,
            e.StartedAt, e.CompletedAt, Outcome = e.Outcome.ToString().ToLowerInvariant(),
            e.Received, e.Unresolved, e.Review?.Decision, e.Review?.Reviewer, e.Review?.ReviewedAt, e.Markdown, e.HasIcon
        }).ToArray();
        if (format == "json")
            return Results.File(JsonSerializer.SerializeToUtf8Bytes(rows, JsonSerializerOptions.Web), "application/json; charset=utf-8", "audit.json");

        var csv = new StringBuilder();
        csv.AppendJoin(',', "id trackingId actor username topic permission action startedAt completedAt outcome received unresolved decision reviewer reviewedAt markdown hasIcon"
            .Split(' ').Select(Quote)).Append("\r\n");
        foreach (var row in rows)
        {
            string?[] fields = [row.Id.ToString(), row.TrackingId, row.Actor, row.Username, row.Topic, row.Permission,
                row.Action, row.StartedAt.ToString("O"), row.CompletedAt?.ToString("O"), row.Outcome,
                row.Received?.ToString().ToLowerInvariant(), row.Unresolved ? "true" : "false",
                row.Decision, row.Reviewer, row.ReviewedAt?.ToString("O"),
                row.Markdown?.ToString().ToLowerInvariant(), row.HasIcon?.ToString().ToLowerInvariant()];
            csv.AppendJoin(',', fields.Select(Quote)).Append("\r\n");
        }
        return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "audit.csv");
    }

    // CSV 引號只保護分隔符號，另加單引號才能讓試算表以文字開啟公式。
    private static string Quote(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "\"\"";
        var trimmed = value.AsSpan().TrimStart();
        var protect = char.IsControl(value[0]) || !trimmed.IsEmpty && "=+-@＝＋－＠".Contains(trimmed[0]);
        return "\"" + (protect ? "'" : "") + value.Replace("\"", "\"\"") + "\"";
    }
}
