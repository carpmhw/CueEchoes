using System.Data.Common;
using System.Linq.Expressions;
using System.Security.Cryptography;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Relay;

/// <summary>一次投遞的結果。Pending 過了處理時間仍未更新，就和 Unknown 一樣需要依追蹤碼到 ntfy 核對。</summary>
public enum RelayOutcome { Pending, Accepted, Rejected, Unknown }

/// <summary>管理員的暫停開關，只有一筆。沒有資料代表從未確認過，視為暫停。</summary>
public sealed class RelayState
{
    public int Id { get; init; } = 1;

    public bool Paused { get; set; }
}

/// <summary>一次投遞的紀錄。欄位刻意只有這些：不保存事件內容、標題、標頭、憑證或上游的錯誤文字。</summary>
public sealed class RelayDelivery
{
    public long Id { get; init; }

    public required string TrackingId { get; init; }

    public required string Source { get; init; }

    public required string Topic { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public RelayOutcome Outcome { get; set; }

    /// <summary>ntfy 的 HTTP 狀態，沒有收到回應時為 null。</summary>
    public int? UpstreamStatus { get; set; }

    public long? DurationMs { get; set; }

    public string? MessageId { get; set; }
}

/// <summary>管理端看到的一筆投遞。Unresolved 代表結果不明，要依追蹤碼與時間到 ntfy 核對。</summary>
public sealed record RelayDeliveryView(
    string TrackingId, string Source, string Topic, DateTimeOffset StartedAt, RelayOutcome Outcome, int? UpstreamStatus, long? DurationMs, string? MessageId, bool Unresolved);

/// <summary>一頁投遞紀錄，由新到舊。</summary>
public sealed record RelayDeliveryPage(IReadOnlyList<RelayDeliveryView> Items, int Total, int Page, int PageSize, int RetentionDays);

/// <summary>狀態頁的投遞摘要，三項來自同一次讀取。</summary>
public sealed record RelayHistory(RelayDeliveryView? LastAccepted, RelayDeliveryView? LastFailure, int Unresolved);

/// <summary>暫停狀態與投遞紀錄的存取。無法確認可以發布時一律視為不可以。</summary>
public sealed class RelayStore(
    IDbContextFactory<AdminDbContext> databases, IConfiguration configuration, AuditLog audit, TimeProvider time, ILogger<RelayStore> logger)
{
    public const int PageSize = 50;
    public const int RetentionDays = 14;

    /// <summary>已結案紀錄的上限，與保留天數先到先清。</summary>
    private const int MaximumClosed = 10_000;

    /// <summary>超過最長的等候時間仍是待處理，代表結果沒有寫回。</summary>
    private static readonly TimeSpan Processing = TimeSpan.FromMinutes(1);

    /// <summary>暫停沒有存入資料庫時，至少在這次執行期間停止發布。</summary>
    private volatile bool stopped;

    /// <summary>部署以唯讀執行時不發布，也不能恢復。</summary>
    public bool ReadOnly { get; } = configuration.GetValue<bool>("Writes:ReadOnly");

    /// <summary>暫停是否已經存入資料庫。</summary>
    public bool PauseSaved => !stopped;

    /// <summary>目前能否發布。用來在解析內容前提早拒絕，送出前 BeginAsync 會再確認一次。</summary>
    public async Task<bool> IsOpenAsync()
    {
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            return await IsOpenAsync(db);
        }
        catch (DbException error)
        {
            logger.LogError(error, "無法讀取 Webhook 轉送的暫停狀態，已拒絕發布。");
            return false;
        }
    }

    /// <summary>
    /// 確認可以發布並存下待處理紀錄，兩者在同一個寫入交易，暫停完成後就不會再有新的發布。
    /// 傳回 null 代表不可以送出。
    /// </summary>
    public async Task<RelayDelivery?> BeginAsync(string topic)
    {
        var delivery = new RelayDelivery
        {
            TrackingId = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)), Source = "cloudflare", Topic = topic, StartedAt = time.GetUtcNow(),
        };
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            if (!await IsOpenAsync(db))
                return null;
            db.RelayDeliveries.Add(delivery);
            await db.SaveChangesAsync();
            await transaction.CommitAsync();
            return delivery;
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            logger.LogError(error, "無法寫入 Webhook 轉送紀錄，沒有發布。");
            return null;
        }
    }

    /// <summary>寫回結果。訊息已經送出，因此失敗時只發出告警，紀錄維持待處理供人工核對，不重送。</summary>
    public async Task CompleteAsync(RelayDelivery delivery)
    {
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.RelayDeliveries.Update(delivery);
            await db.SaveChangesAsync();
            await PruneAsync(db);
            await transaction.CommitAsync();
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            logger.LogError(error, "轉送 {TrackingId} 的結果沒有存入紀錄，實際結果是 {Outcome}，請到 ntfy 核對。", delivery.TrackingId, delivery.Outcome);
        }
    }

    /// <summary>
    /// 切換暫停並寫入稽核，兩者一起提交，傳回是否已保存。暫停先在記憶體生效，資料庫無法寫入時也會停止發布。
    /// </summary>
    public async Task<bool> SetPausedAsync(string actor, string? topic, bool paused)
    {
        if (paused)
            stopped = true;
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            if (await db.RelayStates.SingleOrDefaultAsync() is not { } state)
                db.RelayStates.Add(state = new RelayState());
            state.Paused = paused;
            audit.AddCompleted(db, actor, paused ? "relay.pause" : "relay.resume", new("cloudflare", topic));
            await db.SaveChangesAsync();
            stopped = false;
            return true;
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            logger.LogError(error, "無法保存 Webhook 轉送的暫停狀態。");
            return false;
        }
    }

    /// <summary>暫停狀態與投遞摘要。無法讀取時傳回 null，由畫面標示未知；這時也不會發布。</summary>
    public async Task<(bool Paused, RelayHistory History)?> ReadAsync()
    {
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            // 不順便清理，開啟頁面不會寫入；過期的紀錄以條件排除，結果與清理後的清單相同。
            var (now, rows) = (time.GetUtcNow(), NewestFirst(db));
            var limit = now.AddDays(-RetentionDays);
            var accepted = await rows.FirstOrDefaultAsync(d => d.Outcome == RelayOutcome.Accepted && d.StartedAt >= limit);
            var failure = await rows.FirstOrDefaultAsync(d => d.Outcome == RelayOutcome.Unknown || d.Outcome == RelayOutcome.Rejected && d.StartedAt >= limit);
            return (stopped || !await db.RelayStates.AnyAsync(state => !state.Paused), new(
                accepted is null ? null : View(accepted, now), failure is null ? null : View(failure, now), await rows.CountAsync(IsUnresolved(now))));
        }
        catch (DbException error)
        {
            logger.LogError(error, "無法讀取 Webhook 轉送的狀態。");
            return null;
        }
    }

    /// <summary>依結果篩選並分頁，讀取時順便清理。無法使用資料庫時傳回 null。</summary>
    public async Task<RelayDeliveryPage?> ListAsync(RelayOutcome? outcome, bool unresolved, int page)
    {
        try
        {
            await using var db = await databases.CreateDbContextAsync();
            await PruneAsync(db);
            var (now, rows) = (time.GetUtcNow(), NewestFirst(db));
            if (outcome is not null)
                rows = rows.Where(d => d.Outcome == outcome);
            if (unresolved)
                rows = rows.Where(IsUnresolved(now));
            var items = await rows.Skip((page - 1) * PageSize).Take(PageSize).ToListAsync();
            return new([.. items.Select(d => View(d, now))], await rows.CountAsync(), page, PageSize, RetentionDays);
        }
        catch (DbException error)
        {
            logger.LogError(error, "無法讀取 Webhook 轉送紀錄。");
            return null;
        }
    }

    /// <summary>以開始時間排序，同一毫秒內依寫入順序。</summary>
    private static IQueryable<RelayDelivery> NewestFirst(AdminDbContext db) =>
        db.RelayDeliveries.AsNoTracking().OrderByDescending(d => d.StartedAt).ThenByDescending(d => d.Id);

    /// <summary>結果不明，或早該完成卻仍是待處理。供資料庫篩選與單筆判斷共用。</summary>
    private static Expression<Func<RelayDelivery, bool>> IsUnresolved(DateTimeOffset now)
    {
        var overdue = now - Processing;
        return d => d.Outcome == RelayOutcome.Unknown || d.Outcome == RelayOutcome.Pending && d.StartedAt <= overdue;
    }

    /// <summary>轉成管理端的格式，不含資料庫編號。</summary>
    private static RelayDeliveryView View(RelayDelivery d, DateTimeOffset now) => new(
        d.TrackingId, d.Source, d.Topic, d.StartedAt, d.Outcome, d.UpstreamStatus, d.DurationMs, d.MessageId, IsUnresolved(now).Compile(preferInterpretation: true)(d));

    /// <summary>先刪除逾期的已結案紀錄，再限制剩下的筆數；待處理與未知不計入，也不刪除。</summary>
    private async Task PruneAsync(AdminDbContext db)
    {
        var limit = time.GetUtcNow().AddDays(-RetentionDays);
        var closed = db.RelayDeliveries.Where(d => d.Outcome == RelayOutcome.Accepted || d.Outcome == RelayOutcome.Rejected);
        await closed.Where(d => d.StartedAt < limit).ExecuteDeleteAsync();
        await closed.OrderByDescending(d => d.StartedAt).ThenByDescending(d => d.Id).Skip(MaximumClosed).ExecuteDeleteAsync();
    }

    /// <summary>唯讀部署、暫停或從未確認時都不可以發布。</summary>
    private async Task<bool> IsOpenAsync(AdminDbContext db) =>
        !stopped && !ReadOnly && await db.RelayStates.AsNoTracking().AnyAsync(state => !state.Paused);
}
