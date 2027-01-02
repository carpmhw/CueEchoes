using System.Data.Common;
using System.Security.Cryptography;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Audit;

/// <summary>異動的對象。Token 是遮罩後的識別或用途，不可放明文。Markdown 與 HasIcon 只用於可以指定格式與圖示的通知，不可放網址。</summary>
public sealed record AuditTarget(
    string Username, string? Topic = null, string? Permission = null, string? Token = null, bool? Markdown = null, bool? HasIcon = null);

/// <summary>一頁紀錄，由新到舊。Next 是下一頁的起點，沒有更多時為 null。</summary>
public sealed record AuditPage(IReadOnlyList<AuditEntry> Entries, long? Next, int RetentionDays);

/// <summary>總覽列出的一筆操作，只夠辨識與前往紀錄；操作者、對象與 Token 用途留在操作紀錄頁。</summary>
public sealed record RecentAction(string Action, DateTimeOffset StartedAt, AuditOutcome Outcome, string TrackingId);

/// <summary>總覽使用的操作紀錄摘要。</summary>
public sealed record AuditSummary(int UnresolvedCount, int Failed24h, IReadOnlyList<RecentAction> Recent);

/// <summary>
/// 上游異動各自獨立寫入；本機改密的結案則須加入密碼交易。
/// </summary>
public sealed class AuditLog(IDbContextFactory<AdminDbContext> databases, IConfiguration configuration, TimeProvider time, ILogger<AuditLog> logger)
{
    public const int PageSize = 50;

    // SQLite 寫入交易先取得寫鎖，讓第二位核對者看到前一筆已提交的結論。
    public async Task<IResult> ReviewAsync(long id, string decision, string reviewer)
    {
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var now = time.GetUtcNow();
            var eligible = await Rows(db, now).Where(r => r.Entry.Id == id)
                .Select(r => (bool?)r.Unresolved).SingleOrDefaultAsync();
            if (eligible == null) return Results.NotFound();
            if (eligible == false) return Results.Conflict();
            var review = new AuditReview { AuditEntryId = id, Decision = decision, Reviewer = reviewer, ReviewedAt = now };
            db.AuditReviews.Add(review);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return Results.Created($"/api/audit/{id}", review);
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            logger.LogError("無法保存事件 {Id} 的核對結論。", id);
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>讓本機密碼與結案一起提交，失敗由交易擁有者回滾。</summary>
    public async Task CompletePasswordAsync(AdminDbContext db, AuditEntry entry, AuditOutcome outcome)
    {
        entry.Outcome = outcome;
        entry.CompletedAt = time.GetUtcNow();
        db.AuditEntries.Update(entry);
        await db.SaveChangesAsync();
    }

    private readonly TimeSpan retention = configuration.GetValue("Audit:RetentionDays", 90) is >= 1 and <= 3650 and var days
        ? TimeSpan.FromDays(days)
        : throw new InvalidOperationException("Audit:RetentionDays 必須介於 1 到 3650 天。");

    /// <summary>
    /// 記錄即將進行的異動。傳回 null 代表沒有存成功，呼叫端不可送出變更。
    /// </summary>
    public async Task<AuditEntry?> BeginAsync(string actor, string action, AuditTarget target, bool prune = true)
    {
        var entry = Create(actor, action, target);
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            // 離線命令不載入部署設定，交回正常服務依實際保留期限清理。
            if (prune)
                await RemoveExpiredAsync(db, entry.StartedAt);
            db.AuditEntries.Add(entry);
            await db.SaveChangesAsync();
            return entry;
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            logger.LogError(error, "無法寫入稽核紀錄，已停止這次異動。");
            return null;
        }
    }

    /// <summary>
    /// 記錄已完成的本機操作，由呼叫端的交易一起提交。沒有送往上游的步驟，失敗時整筆回滾即可，不需要先保存待處理事件。
    /// </summary>
    public void AddCompleted(AdminDbContext db, string actor, string action, AuditTarget target)
    {
        var entry = Create(actor, action, target);
        entry.Outcome = AuditOutcome.Succeeded;
        entry.CompletedAt = entry.StartedAt;
        db.AuditEntries.Add(entry);
    }

    /// <summary>建立尚無結果的紀錄，並配發對照用的追蹤碼。</summary>
    private AuditEntry Create(string actor, string action, AuditTarget target) => new()
    {
        TrackingId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)),
        Actor = actor,
        Action = action,
        Username = target.Username,
        Topic = target.Topic,
        Permission = target.Permission,
        Token = target.Token,
        Markdown = target.Markdown,
        HasIcon = target.HasIcon,
        StartedAt = time.GetUtcNow(),
    };

    /// <summary>
    /// 寫回結果，傳回是否成功。received 只用於測試通知。變更已經送出，因此失敗時不拋出例外，紀錄維持待處理並由畫面提醒核對。
    /// templateId 是實測的登錄模板，結果同時記到發送前就已宣告安裝的草稿修訂，兩者不會只存成一半；
    /// 較晚開始的實測已經有結果時，不讓較早的覆蓋。
    /// </summary>
    public async Task<bool> CompleteAsync(AuditEntry entry, AuditOutcome outcome, bool? received = null, string? templateId = null)
    {
        entry.Outcome = outcome;
        entry.Received = received;
        entry.CompletedAt = time.GetUtcNow();
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            db.AuditEntries.Update(entry);
            if (templateId != null && await (from t in db.NotificationTemplates
                    where t.CatalogId == templateId && t.LinkedAt <= entry.StartedAt
                    join n in db.TemplateNames on t.CatalogId equals n.Id
                    join r in db.NotificationTemplateRevisions on new { TemplateId = t.Id, Number = t.LinkedRevision } equals new { r.TemplateId, Number = (int?)r.Number }
                    where r.TestedAt == null || r.TestedAt <= entry.StartedAt
                    select new { Revision = r, n.Name }).SingleOrDefaultAsync() is { } tested)
                (tested.Revision.TestedAt, tested.Revision.TestedName, tested.Revision.TestOutcome, tested.Revision.TestReceived) =
                    (entry.StartedAt, tested.Name, outcome, received);
            await db.SaveChangesAsync();
            return true;
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            logger.LogError(error, "異動 {TrackingId} 的結果沒有存入稽核紀錄。", entry.TrackingId);
            return false;
        }
    }

    /// <summary>
    /// 由新到舊分頁。以編號而不是頁碼接續，查看期間有新紀錄也不會重複或遺漏。
    /// </summary>
    public async Task<AuditPage> ListAsync(AuditFilter filter)
    {
        var entries = await ReadAsync(filter, PageSize + 1);
        return entries.Count > PageSize
            ? new AuditPage(entries[..PageSize], entries[PageSize - 1].Id, retention.Days)
            : new AuditPage(entries, null, retention.Days);
    }

    // 保留期與核對資訊在同一查詢中判斷，避免逐筆查資料庫。
    private IQueryable<Row> Rows(AdminDbContext db, DateTimeOffset now) =>
        from e in db.AuditEntries.AsNoTracking()
        where e.StartedAt >= now - retention
        join r in db.AuditReviews.AsNoTracking() on e.Id equals r.AuditEntryId into reviews
        from review in reviews.DefaultIfEmpty()
        select new Row
        {
            Entry = e, Review = review,
            Unresolved = review == null && (e.Outcome == AuditOutcome.Unknown ||
                e.Outcome == AuditOutcome.Pending && e.StartedAt <= now.AddSeconds(-60))
        };

    private sealed class Row
    {
        public required AuditEntry Entry { get; init; }
        public AuditReview? Review { get; init; }
        public bool Unresolved { get; init; }
    }

    // 總覽必須計入後續頁面，並可與同一時間的清單比對。
    public async Task<int> CountUnresolvedAsync(DateTimeOffset now)
    {
        await using var db = await databases.CreateDbContextAsync();
        return await Rows(db, now).CountAsync(r => r.Unresolved);
    }

    /// <summary>由資料庫計數，不從第一頁估算。沿用清單的保留期判準但不順便清理，開啟總覽不會寫入。</summary>
    public async Task<AuditSummary> SummarizeAsync(DateTimeOffset now)
    {
        await using var db = await databases.CreateDbContextAsync();
        var since = now.AddHours(-24);
        return new AuditSummary(
            await CountUnresolvedAsync(now),
            await Rows(db, now).CountAsync(r => r.Entry.Outcome == AuditOutcome.Failed && r.Entry.StartedAt >= since && r.Entry.StartedAt <= now),
            await Rows(db, now).OrderByDescending(r => r.Entry.Id).Take(5)
                .Select(r => new RecentAction(r.Entry.Action, r.Entry.StartedAt, r.Entry.Outcome, r.Entry.TrackingId)).ToListAsync());
    }

    // 先篩選再限制筆數，詳情以主鍵定位，不假設追蹤碼唯一。
    public async Task<List<AuditEntry>> ReadAsync(AuditFilter? filter, int limit, long? id = null)
    {
        await using var db = await databases.CreateDbContextAsync();
        var now = time.GetUtcNow();
        await RemoveExpiredAsync(db, now);
        var query = Rows(db, now);
        if (id != null) query = query.Where(r => r.Entry.Id == id);
        if (filter is { } f)
        {
            if (f.From != null) query = query.Where(r => r.Entry.StartedAt >= f.From);
            if (f.Until != null) query = query.Where(r => r.Entry.StartedAt < f.Until);
            if (f.Account != null) query = query.Where(r => r.Entry.Actor == f.Account || r.Entry.Username == f.Account);
            if (f.Topic != null) query = query.Where(r => r.Entry.Topic == f.Topic);
            if (f.Action != null) query = query.Where(r => r.Entry.Action == f.Action);
            if (f.Outcome != null) query = query.Where(r => r.Entry.Outcome == f.Outcome);
            if (f.TrackingId != null) query = query.Where(r => r.Entry.TrackingId.ToUpper() == f.TrackingId);
            if (f.Unresolved) query = query.Where(r => r.Unresolved);
            if (f.Before != null) query = query.Where(r => r.Entry.Id < f.Before);
        }
        var rows = await query.OrderByDescending(r => r.Entry.Id).Take(limit).ToListAsync();
        foreach (var row in rows)
        {
            row.Entry.Review = row.Review;
            row.Entry.Unresolved = row.Unresolved;
        }
        return rows.Select(r => r.Entry).ToList();
    }

    /// <summary>刪除超過保留期限的紀錄。在讀寫時順便進行，不另外常駐背景工作。</summary>
    private async Task RemoveExpiredAsync(AdminDbContext db, DateTimeOffset now)
    {
        var limit = now - retention;
        await db.AuditEntries.Where(e => e.StartedAt < limit).ExecuteDeleteAsync();
    }
}
