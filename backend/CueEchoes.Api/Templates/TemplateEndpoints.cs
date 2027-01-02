using System.Data.Common;
using System.Reflection;
using System.Text;
using System.Text.Json.Serialization;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Ntfy;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Templates;

/// <summary>唯讀的參考模板。Source 為 ntfy 代表已核對版本的內建模板，cueechoes 是本專案的範例。</summary>
public sealed record TemplateReference(string Name, string Source, string Yaml);

/// <summary>管理員宣告安裝的修訂。</summary>
public sealed record TemplateLink(string Name, int Revision, DateTimeOffset LinkedAt);

/// <summary>最近一次實測。Revision 是當時宣告已安裝的修訂，不一定是目前的草稿。</summary>
public sealed record TemplateTest(int Revision, string Name, DateTimeOffset At, AuditOutcome Outcome, bool Received);

/// <summary>一份草稿。Status 只描述目前修訂；較早修訂的實測留在 Test，不會沿用。</summary>
public sealed record TemplateView(
    string Id, string Name, string DisplayName, string Description, int Revision, DateTimeOffset UpdatedAt, DateTimeOffset? ArchivedAt,
    TemplateLink? Link, TemplateTest? Test, string Status,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Yaml = null);

/// <summary>修訂的中繼資料與當時的實測證據。</summary>
public sealed record TemplateRevisionView(
    string TemplateId, int Number, string Name, string DisplayName, string Description, DateTimeOffset CreatedAt,
    int? RestoredFrom, DateTimeOffset? TestedAt, string? TestedName, AuditOutcome? TestOutcome, bool? TestReceived);

/// <summary>要保存的內容。</summary>
internal sealed record TemplateContent(string Name, string DisplayName, string Description, string Yaml);

/// <summary>新增或更新草稿。多出的欄位一律拒絕，來源路徑與範例資料不會被接受後忽略。Imported 只影響稽核的動作名稱。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplateDraftRequest(string Name, string DisplayName, string Description, string Yaml, int Revision = 0, bool Imported = false);

/// <summary>對既有草稿的操作。From 只用於回復。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplateActionRequest(int Revision, int From = 0);

/// <summary>驗證與預覽。範例資料只用於這次計算，不保存。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplateCheckRequest(string Yaml, string? Payload = null);

/// <summary>模板草稿的端點。只讀寫後台資料庫，任何一項都不會呼叫 ntfy。</summary>
public static class TemplateEndpoints
{
    /// <summary>兩份 32 KiB 內容經 JSON 跳脫後仍放得下。</summary>
    private const int MaximumRequestBytes = 256 * 1024;

    /// <summary>ntfy v2.41.0 的內建模板與專案範例，原文隨版本打包，不在執行時取得。</summary>
    private static readonly TemplateReference[] References = [.. ((string[])["alertmanager", "ce-cloudflare", "ce-proxmox", "github", "grafana"])
        .Select(name =>
        {
            using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream($"template-{name}.yml")!);
            return new TemplateReference(name, name.StartsWith("ce-") ? "cueechoes" : "ntfy", reader.ReadToEnd());
        })];

    /// <summary>是否開放編輯與前端入口。預設開放，因為草稿不影響 ntfy；停用後仍可讀取與匯出。</summary>
    internal static bool IsEnabled(IConfiguration configuration) => configuration.GetValue("NotificationTemplates:Enabled", true);

    /// <summary>註冊端點。授權與防偽沿用全站流程；設定值有誤時在啟動階段就失敗。</summary>
    public static void MapTemplateEndpoints(this IEndpointRouteBuilder routes)
    {
        var enabled = IsEnabled(routes.ServiceProvider.GetRequiredService<IConfiguration>());
        var group = routes.MapGroup("/api/notification-templates").WithMetadata(new RequestSizeLimitAttribute(MaximumRequestBytes));
        group.MapGet("", async (TemplateDrafts drafts, AdminDbContext db) => new
        {
            editable = enabled,
            references = References,
            items = await drafts.ListAsync(),
            registered = await db.TemplateNames.AsNoTracking().OrderBy(t => t.Name).ToListAsync(),
        });
        group.MapGet("/{id}", (string id, TemplateDrafts drafts) => drafts.FindAsync(id));
        group.MapGet("/{id}/revisions", (string id, TemplateDrafts drafts) => drafts.HistoryAsync(id));
        group.MapGet("/{id}/revisions/{number:int}", async (string id, int number, TemplateDrafts drafts) =>
            await drafts.RevisionAsync(id, number) is { } revision ? Results.Ok(revision) : TemplateDrafts.Missing());
        // 檔名只用當時驗證過的名稱，不採用匯入來源的檔名。
        group.MapGet("/{id}/revisions/{number:int}/export", async (string id, int number, TemplateDrafts drafts) =>
            await drafts.RevisionAsync(id, number) is { } revision
                ? Results.File(Encoding.UTF8.GetBytes(revision.Yaml), "application/yaml", $"{revision.Name}.yml") : TemplateDrafts.Missing());

        var edit = group.MapGroup("").AddEndpointFilter(async (context, next) =>
        {
            if (!enabled)
                return ChangeService.Refuse(new Refusal(403, "operation-disabled", "部署設定 NotificationTemplates:Enabled 已停用模板編輯，仍可查看與匯出。"));
            try
            {
                return await next(context);
            }
            catch (Exception error) when (error is DbException or DbUpdateException)
            {
                // 例外可能帶有資料庫細節，只回報固定說明；交易沒有提交，內容仍在編輯中的頁面。
                return ChangeService.Refuse(new Refusal(503, "storage-unavailable", "無法寫入後台資料庫，沒有儲存。請檢查資料卷後再試。"));
            }
        });
        edit.MapPost("/validate", (TemplateCheckRequest request, TimeProvider time) =>
        {
            if (TemplateFormat.Parse(request.Yaml, out var problem) is not { } format) return TemplateDrafts.Invalid("yaml", problem!);
            var data = request.Payload is null ? null : TemplatePreview.ParseData(request.Payload, out problem);
            return problem != null ? TemplateDrafts.Invalid("payload", problem) : Results.Ok(new { preview = TemplatePreview.Render(format, data, time) });
        });
        edit.MapPost("", (HttpContext c, TemplateDraftRequest request, TemplateDrafts drafts) =>
            drafts.SaveAsync(Actor(c), request.Imported ? "template.draft.import" : "template.draft.create", null, 0, Content(request)));
        edit.MapPut("/{id}", (HttpContext c, string id, TemplateDraftRequest request, TemplateDrafts drafts) =>
            drafts.SaveAsync(Actor(c), "template.draft.update", id, request.Revision, Content(request)));
        edit.MapPost("/{id}/restore", (HttpContext c, string id, TemplateActionRequest request, TemplateDrafts drafts) =>
            drafts.RestoreAsync(Actor(c), id, request.Revision, request.From));
        edit.MapPost("/{id}/archive", (HttpContext c, string id, TemplateActionRequest request, TemplateDrafts drafts) =>
            drafts.ArchiveAsync(Actor(c), id, request.Revision));
        edit.MapPost("/{id}/link", (HttpContext c, string id, TemplateActionRequest request, TemplateDrafts drafts) =>
            drafts.LinkAsync(Actor(c), id, request.Revision, true));
        edit.MapDelete("/{id}/link", (HttpContext c, string id, [FromBody] TemplateActionRequest request, TemplateDrafts drafts) =>
            drafts.LinkAsync(Actor(c), id, request.Revision, false));
    }

    /// <summary>目前登入的管理員，供稽核記錄。</summary>
    private static string Actor(HttpContext context) => context.User.Identity!.Name!;

    /// <summary>取出要保存的內容，名稱以外的文字去除前後空白。</summary>
    private static TemplateContent Content(TemplateDraftRequest request) => new(request.Name, request.DisplayName.Trim(), request.Description.Trim(), request.Yaml);
}
