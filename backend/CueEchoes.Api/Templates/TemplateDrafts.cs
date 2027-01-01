using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Ntfy;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Templates;

/// <summary>
/// 草稿的讀取與修改。每次修改都在同一個寫入交易內核對修訂、保存新內容並記錄稽核；
/// 稽核對象只有草稿識別碼與修訂，名稱、說明與原文都不寫入。
/// </summary>
public sealed class TemplateDrafts(AdminDbContext db, AuditLog audit, TimeProvider time)
{
    /// <summary>
    /// 組合草稿、對應與實測。只有目前修訂正是宣告安裝的修訂，而且實測晚於最近一次對應，才算目前的結果；
    /// 改過草稿或對應後一律回到尚未驗證。
    /// </summary>
    internal async Task<List<TemplateView>> ListAsync(string? id = null)
    {
        var templates = await db.NotificationTemplates.AsNoTracking().Where(t => id == null || t.Id == id).OrderBy(t => t.Name).ThenBy(t => t.UpdatedAt).ToListAsync();
        var names = await db.TemplateNames.AsNoTracking().ToDictionaryAsync(t => t.Id, t => t.Name);
        var tested = (await Describe(db.NotificationTemplateRevisions.Where(r => r.TestedAt != null && (id == null || r.TemplateId == id))).ToListAsync()).ToLookup(r => r.TemplateId);
        return [.. templates.Select(t =>
        {
            // 兩次讀取之間可能剛解除登錄，找不到名稱時視為已解除對應。
            var link = t.CatalogId is null || !names.TryGetValue(t.CatalogId, out var name) ? null : new TemplateLink(name, t.LinkedRevision!.Value, t.LinkedAt!.Value);
            var current = tested[t.Id].SingleOrDefault(r => r.Number == t.Revision && r.Number == link?.Revision && r.TestedAt >= link.LinkedAt);
            var status = current?.TestOutcome switch
            {
                null => "untested",
                AuditOutcome.Succeeded => current.TestReceived == true ? "verified" : "accepted",
                AuditOutcome.Failed => "failed",
                _ => "unknown",
            };
            var last = tested[t.Id].MaxBy(r => r.TestedAt);
            return new TemplateView(t.Id, t.Name, t.DisplayName, t.Description, t.Revision, t.UpdatedAt, t.ArchivedAt, link,
                last is null ? null : new(last.Number, last.TestedName!, last.TestedAt!.Value, last.TestOutcome!.Value, last.TestReceived == true), status);
        })];
    }

    /// <summary>讀取一份草稿與目前修訂的原文。</summary>
    internal async Task<IResult> FindAsync(string id) =>
        (await ListAsync(id)).SingleOrDefault() is { } view && await RevisionAsync(id, view.Revision) is { } revision
            ? Results.Ok(view with { Yaml = revision.Yaml }) : Missing();

    /// <summary>由新到舊列出修訂，不含原文：每份最多 32 KiB，比對時才個別讀取。</summary>
    internal async Task<IResult> HistoryAsync(string id)
    {
        var rows = await Describe(db.NotificationTemplateRevisions.Where(r => r.TemplateId == id).OrderByDescending(r => r.Number)).ToListAsync();
        return rows.Count == 0 ? Missing() : Results.Ok(rows);
    }

    /// <summary>讀取單一修訂。</summary>
    internal Task<NotificationTemplateRevision?> RevisionAsync(string id, int number) =>
        db.NotificationTemplateRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.TemplateId == id && r.Number == number);

    /// <summary>草稿或修訂不存在。</summary>
    internal static IResult Missing() => ChangeService.Refuse(new Refusal(404, "not-found", "找不到這份草稿或修訂，請重新整理。"));

    /// <summary>
    /// 新增草稿或追加修訂。id 為 null 時新增；restoredFrom 是回復的來源。所有寫入都經過這裡，格式檢查才不會遺漏。
    /// 內容沒有改變時不增加修訂，避免只按儲存就撤下實測結果。
    /// </summary>
    internal async Task<IResult> SaveAsync(string actor, string action, string? id, int revision, TemplateContent content, int? restoredFrom = null)
    {
        var problem =
            !IsLine(content.DisplayName, 100) ? ("displayName", "顯示名稱最多 100 個字元，而且不能換行。")
            : !IsLine(content.Description, 200) ? ("description", "說明最多 200 個字元，而且不能換行。")
            : !TemplateCatalog.IsAllowed(content.Name) || content.Name.Length > 64
                ? ("name", "名稱限英數、底線和連字號，最多 64 個字元，不含副檔名，也不能使用內建模板名稱或布林保留值。")
            : default((string Field, string Title)?);
        if (problem is { } invalid) return Invalid(invalid.Field, new(invalid.Title));
        if (TemplateFormat.Parse(content.Yaml, out var error) is not { } format) return Invalid("yaml", error!);

        await using var transaction = await db.Database.BeginTransactionAsync();
        NotificationTemplate? template = null;
        if (id != null)
        {
            (template, var refusal) = await OpenAsync(id, revision);
            if (refusal != null) return refusal;
            var current = await RevisionAsync(id, revision);
            if (current!.Yaml == format.Yaml && template!.Name == content.Name && template.DisplayName == content.DisplayName && template.Description == content.Description)
                return await FindAsync(id);
        }
        if (await db.NotificationTemplates.AnyAsync(t => t.Name == content.Name && t.ArchivedAt == null && t.Id != id))
            return restoredFrom is null
                ? Invalid("name", new("已有同名的草稿，沒有覆寫。請改用其他名稱。"), StatusCodes.Status409Conflict, "name-exists")
                : ChangeService.Refuse(new Refusal(409, "name-exists", "另一份草稿正在使用這個修訂當時的名稱，沒有回復。請匯出該修訂，再以其他名稱匯入。"));

        var now = time.GetUtcNow();
        if (template is null)
            db.NotificationTemplates.Add(template = new() { Id = Guid.NewGuid().ToString("N"), Name = content.Name, Revision = 0, UpdatedAt = now });
        (template.Name, template.DisplayName, template.Description, template.UpdatedAt) = (content.Name, content.DisplayName, content.Description, now);
        template.Revision++;
        db.NotificationTemplateRevisions.Add(new()
        {
            TemplateId = template.Id, Number = template.Revision, Name = content.Name, DisplayName = content.DisplayName, Description = content.Description,
            Yaml = format.Yaml, CreatedAt = now, RestoredFrom = restoredFrom,
        });
        return await CommitAsync(transaction, actor, action, template);
    }

    /// <summary>回復成新的修訂，原本的歷史都保留。</summary>
    internal async Task<IResult> RestoreAsync(string actor, string id, int revision, int from) =>
        await RevisionAsync(id, from) is { } source
            ? await SaveAsync(actor, "template.draft.restore", id, revision, new(source.Name, source.DisplayName, source.Description, source.Yaml), from)
            : Missing();

    /// <summary>封存並解除對應，不影響 ntfy 的檔案，也不移除測試通知目錄中的名稱。</summary>
    internal async Task<IResult> ArchiveAsync(string actor, string id, int revision)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (template, refusal) = await OpenAsync(id, revision);
        if (refusal != null) return refusal;
        template!.ArchivedAt = time.GetUtcNow();
        Unlink(template);
        return await CommitAsync(transaction, actor, "template.draft.archive", template);
    }

    /// <summary>
    /// 記錄管理員已經把目前修訂安裝到 ntfy，或解除這個宣告。只能對應到同名的登錄，
    /// 因為匯出的檔名就是草稿名稱；重複宣告代表重新安裝，先前的實測不再算數。
    /// </summary>
    internal async Task<IResult> LinkAsync(string actor, string id, int revision, bool installed)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        var (template, refusal) = await OpenAsync(id, revision);
        if (refusal != null) return refusal;
        if (installed)
        {
            if (await db.TemplateNames.SingleOrDefaultAsync(t => t.Name == template!.Name) is not { } catalog)
                return Invalid("name", new("請先到「測試通知」的自訂模板設定登錄同名模板。"));
            if (await db.NotificationTemplates.AnyAsync(t => t.CatalogId == catalog.Id && t.Id != id))
                return ChangeService.Refuse(new Refusal(409, "link-exists", "另一份草稿已經對應這個名稱，請先解除它的對應。"));
            (template!.CatalogId, template.LinkedRevision, template.LinkedAt) = (catalog.Id, template.Revision, time.GetUtcNow());
        }
        else
        {
            Unlink(template!);
        }
        return await CommitAsync(transaction, actor, installed ? "template.draft.link" : "template.draft.unlink", template!);
    }

    /// <summary>輸入錯誤，附上欄位與可用的行列。</summary>
    internal static IResult Invalid(string field, TemplateProblem problem, int status = StatusCodes.Status400BadRequest, string code = "invalid-input") =>
        Results.Problem(statusCode: status, title: problem.Title, extensions: new Dictionary<string, object?>
        {
            ["code"] = code, ["field"] = field, ["line"] = problem.Line, ["column"] = problem.Column,
        });

    /// <summary>清除對應，已保存的實測證據不受影響。</summary>
    private static void Unlink(NotificationTemplate template) => (template.CatalogId, template.LinkedRevision, template.LinkedAt) = (null, null, null);

    /// <summary>在寫入交易內取得可修改的草稿，修訂不符時不讓舊視窗覆寫。</summary>
    private async Task<(NotificationTemplate? Template, IResult? Refusal)> OpenAsync(string id, int revision)
    {
        var template = await db.NotificationTemplates.FindAsync(id);
        return template is null ? (null, Missing())
            : template.ArchivedAt != null ? (null, ChangeService.Refuse(new Refusal(409, "archived", "這份草稿已封存，只能查看、匯出或另存副本。")))
            : template.Revision != revision ? (null, ChangeService.Refuse(new Refusal(409, "conflict", "這份草稿已在其他視窗更新，沒有儲存。你的內容仍保留在這裡，請比對最新修訂或另存副本。")))
            : (template, null);
    }

    /// <summary>連同稽核一起提交，傳回最新狀態。</summary>
    private async Task<IResult> CommitAsync(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, string actor, string action, NotificationTemplate template)
    {
        audit.AddCompleted(db, actor, action, new($"{template.Id}#{template.Revision}"));
        await db.SaveChangesAsync();
        var result = await FindAsync(template.Id);
        await transaction.CommitAsync();
        return result;
    }

    /// <summary>單行文字；長度依 UTF-16 單位計算，與瀏覽器的 maxlength 相同。</summary>
    private static bool IsLine(string value, int maximum) => value.Length <= maximum && !value.Any(char.IsControl);

    /// <summary>不含原文的修訂資料。</summary>
    private static IQueryable<TemplateRevisionView> Describe(IQueryable<NotificationTemplateRevision> rows) => rows.Select(r => new TemplateRevisionView(
        r.TemplateId, r.Number, r.Name, r.DisplayName, r.Description, r.CreatedAt, r.RestoredFrom, r.TestedAt, r.TestedName, r.TestOutcome, r.TestReceived));
}
