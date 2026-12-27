using System.Data.Common;
using System.Security.Cryptography;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Audit;

/// <summary>異動的對象。Token 是遮罩後的識別或用途，不可放明文。</summary>
public sealed record AuditTarget(string Username, string? Topic = null, string? Permission = null, string? Token = null);

/// <summary>一頁紀錄，由新到舊。Next 是下一頁的起點，沒有更多時為 null。</summary>
public sealed record AuditPage(IReadOnlyList<AuditEntry> Entries, long? Next);

/// <summary>
/// 上游異動各自獨立寫入；本機改密的結案則須加入密碼交易。
/// </summary>
public sealed class AuditLog(IDbContextFactory<AdminDbContext> databases, IConfiguration configuration, TimeProvider time, ILogger<AuditLog> logger)
{
    public const int PageSize = 50;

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
        var entry = new AuditEntry
        {
            TrackingId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)),
            Actor = actor,
            Action = action,
            Username = target.Username,
            Topic = target.Topic,
            Permission = target.Permission,
            Token = target.Token,
            StartedAt = time.GetUtcNow(),
        };
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            // 離線命令不載入部署設定，交回正常服務依實際保留期限清理。
            if (prune)
                await RemoveExpiredAsync(db);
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
    /// 寫回結果，傳回是否成功。received 只用於測試通知。變更已經送出，因此失敗時不拋出例外，紀錄維持待處理並由畫面提醒核對。
    /// </summary>
    public async Task<bool> CompleteAsync(AuditEntry entry, AuditOutcome outcome, bool? received = null)
    {
        entry.Outcome = outcome;
        entry.Received = received;
        entry.CompletedAt = time.GetUtcNow();
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            db.AuditEntries.Update(entry);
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
    public async Task<AuditPage> ListAsync(long? before, bool unresolved)
    {
        await using var db = await databases.CreateDbContextAsync();
        await RemoveExpiredAsync(db);
        var query = db.AuditEntries.AsNoTracking();
        if (before is not null)
            query = query.Where(e => e.Id < before);
        if (unresolved)
            query = query.Where(e => e.Outcome == AuditOutcome.Pending || e.Outcome == AuditOutcome.Unknown);
        var entries = await query.OrderByDescending(e => e.Id).Take(PageSize + 1).ToListAsync();
        return entries.Count > PageSize
            ? new AuditPage(entries[..PageSize], entries[PageSize - 1].Id)
            : new AuditPage(entries, null);
    }

    /// <summary>刪除超過保留期限的紀錄。在讀寫時順便進行，不另外常駐背景工作。</summary>
    private async Task RemoveExpiredAsync(AdminDbContext db)
    {
        var limit = time.GetUtcNow() - retention;
        await db.AuditEntries.Where(e => e.StartedAt < limit).ExecuteDeleteAsync();
    }
}
