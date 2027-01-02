using System.Text.Json;
using System.Text.RegularExpressions;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Ntfy;

public sealed record TemplateName(string Id, string Name);
public sealed class TemplateCatalogState
{
    public int Id { get; init; }
    public long Revision { get; set; }
}

internal static class TemplateCatalog
{
    // 僅比對已由隔離實例驗證的固定事件，不執行使用者提供的模板。
    internal static readonly TemplateExample[] Examples = [
        new("builtin-grafana", "告警", new { status = "firing", title = "節點", message = "離線" }, "🚨 節點", "離線"),
        new("builtin-grafana", "恢復", new { status = "resolved", title = "節點", message = "恢復" }, "✅ 節點", "恢復"),
        new("builtin-github", "新增議題", new { action = "opened", issue = new { number = 7, title = "task", user = new { html_url = "author" }, html_url = "link" }, repository = new { html_url = "repo" } },
            "🐛 Issue opened: #7 task", "Opened by: author\nRepository: repo\nIssue link: link"),
        new("builtin-alertmanager", "磁碟告警", new { status = "firing", receiver = "ops", alerts = new[] { new { labels = new { alertname = "disk", instance = "nas", severity = "high" }, startsAt = "now", generatorURL = "source", annotations = new { summary = "full" } } } },
            "🚨 Alert: disk", "Status: Firing\nReceiver: ops\nAlert: disk\nInstance: nas\nSeverity: high\nStarts at: now\n\nSummary: full\nSource: source")
    ];

    private static readonly TemplateName[] Builtins = [
        new("builtin-github", "github"), new("builtin-grafana", "grafana"), new("builtin-alertmanager", "alertmanager")
    ];
    private static readonly string[] Reserved = ["1", "0", "yes", "no", "true", "false"];

    // 本機登錄不需要上游連線，也不涉及主題或憑證異動。
    internal static void MapCatalog(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/test-notifications/templates");
        group.MapGet("", ViewAsync);
        group.MapPost("", (HttpContext c, JsonElement body, AdminDbContext db, AuditLog audit, CapabilityManifest manifest) =>
            ChangeAsync(c, body, null, db, audit, manifest));
        group.MapDelete("/{id}", (HttpContext c, string id, [FromBody] JsonElement body, AdminDbContext db, AuditLog audit, CapabilityManifest manifest) =>
            ChangeAsync(c, body, id, db, audit, manifest));
    }

    // 讀取同一份快照，避免將舊目錄配上新修訂。
    private static async Task<IResult> ViewAsync(AdminDbContext db, CapabilityManifest manifest)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var state = await db.TemplateCatalog.SingleAsync();
        var result = await ListAsync(db, state, manifest);
        await transaction.CommitAsync();
        return result;
    }

    // 內建 ID 跨重啟固定；解除再登錄的自訂名稱不可沿用舊 ID。
    private static async Task<IResult> ListAsync(AdminDbContext db, TemplateCatalogState state, CapabilityManifest manifest) =>
        Results.Ok(new { state.Revision, items = Builtins.Concat(await db.TemplateNames.OrderBy(t => t.Name).ToArrayAsync()),
            examples = Examples.Select(e => new { e.TemplateId, e.Label, e.Payload }),
            options = CapabilityEvaluator.TemplateOptions(manifest) });

    // 登錄與草稿共用的檔名規則：不含路徑或副檔名，不覆蓋內建模板，也不會啟動行內模式。
    internal static bool IsAllowed(string name) => Regex.IsMatch(name, @"\A[A-Za-z0-9_-]+\z")
        && !Reserved.Contains(name, StringComparer.OrdinalIgnoreCase) && !Builtins.Any(t => t.Name == name);

    // 只有目錄決定上游名稱，不接受外部字串直接作為標頭。
    internal static async Task<TemplateName?> ResolveAsync(AdminDbContext db, string id) =>
        Builtins.FirstOrDefault(t => t.Id == id) ?? await db.TemplateNames.FindAsync(id);

    // SQLite 寫入交易將修訂比對、名稱和稽核一起提交；稽核只使用系統產生的識別碼。
    private static async Task<IResult> ChangeAsync(HttpContext c, JsonElement body, string? id, AdminDbContext db, AuditLog audit, CapabilityManifest manifest)
    {
        var invalid = Results.BadRequest(new { code = "invalid-input", title = "請提供有效修訂與不重複的模板名稱，限英數、底線和連字號，不能使用布林保留值。" });
        if (body.ValueKind != JsonValueKind.Object || body.EnumerateObject().Count() != (id == null ? 2 : 1) ||
            !body.TryGetProperty("revision", out var r) || r.ValueKind != JsonValueKind.Number || !r.TryGetInt64(out var revision))
            return invalid;
        await using var transaction = await db.Database.BeginTransactionAsync();
        var state = await db.TemplateCatalog.SingleAsync();
        if (state.Revision != revision) return Results.Conflict(new { code = "conflict", title = "模板目錄已變更，請重新整理。" });
        TemplateName item;
        if (id == null)
        {
            if (!body.TryGetProperty("name", out var value) || value.ValueKind != JsonValueKind.String) return invalid;
            string name;
            try { name = value.GetString()!; }
            catch (InvalidOperationException) { return invalid; }
            if (!IsAllowed(name) || await db.TemplateNames.AnyAsync(t => t.Name == name)) return invalid;
            item = new(Guid.NewGuid().ToString("N"), name);
            db.TemplateNames.Add(item);
        }
        else
        {
            if (await db.TemplateNames.FindAsync(id) is not { } stored) return invalid;
            item = stored;
            db.TemplateNames.Remove(item);
        }
        state.Revision++;
        audit.AddCompleted(db, c.User.Identity!.Name!, id == null ? "template.catalog.add" : "template.catalog.remove", new(item.Id));
        await db.SaveChangesAsync();
        var result = await ListAsync(db, state, manifest);
        await transaction.CommitAsync();
        return result;
    }
}

internal sealed record TemplateExample(string TemplateId, string Label, object Payload, string Title, string Message);
