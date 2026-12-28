using System.Text.RegularExpressions;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Ntfy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Topics;

/// <summary>
/// 登錄或修改時送出的內容。只有用途必填：舊版請求不含其他欄位，省略或 null 代表不變更，
/// 空字串與空陣列才是清空。
/// </summary>
public sealed record TopicNoteRequest(
    string Description, string? ServiceName = null, string? Category = null, string?[]? Tags = null,
    string? Environment = null, string? Importance = null, string?[]? Publishers = null, string?[]? Subscribers = null);

/// <summary>本機主題目錄的維護。只寫入後台資料庫，不會呼叫 ntfy。</summary>
public static partial class TopicEndpoints
{
    public const int MaximumDescriptionLength = 200;

    private const string AccountRule = "最多 50 個，只能使用英文字母、數字與 - _ . + @，每個最多 64 個字元，也不能是 . 或 ..。";

    /// <summary>名稱規則與 ntfy 相同，因此不接受萬用字元；萬用樣式屬於權限規則，不是主題。</summary>
    public static void MapTopicEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/topics", (AdminDbContext db) => db.TopicNotes.AsNoTracking().OrderBy(t => t.Name).ToListAsync());

        // 新增與復原不得覆寫同名資料；舊版 PUT 仍可建立或局部更新。
        routes.MapMethods("/api/topics/{name}", ["POST", "PUT"], async (HttpRequest http, string name, TopicNoteRequest request, AdminDbContext db) =>
        {
            var description = request.Description.Trim();
            var serviceName = request.ServiceName?.Trim();
            var category = request.Category?.Trim();
            var environment = request.Environment?.Trim();
            var importance = request.Importance?.Trim();
            var tags = TrimAll(request.Tags);
            var publishers = TrimAll(request.Publishers);
            var subscribers = TrimAll(request.Subscribers);

            // 全部檢查完才寫入，任何一欄無效都不會留下部分變更。
            var problem =
                !NamePattern().IsMatch(name) ? "主題名稱只能使用英文字母、數字、- 與 _，最多 64 個字元。"
                : description.Length is 0 or > MaximumDescriptionLength ? $"用途說明必須是 1 到 {MaximumDescriptionLength} 個字元。"
                : !IsLine(serviceName, 100) ? "服務名稱最多 100 個字元，而且不能換行。"
                : !IsLine(category, 50) ? "分類最多 50 個字元，而且不能換行。"
                : !IsLine(environment, 50) ? "環境最多 50 個字元，而且不能換行。"
                : importance is not (null or "" or "low" or "normal" or "high") ? "重要度只能是低、一般、高或未指定。"
                : tags?.Length > 20 || tags?.All(t => t.Length > 0 && IsLine(t, 32)) == false ? "標籤最多 20 個，每個 1 到 32 個字元，而且不能包含換行或定位字元。"
                : !AreAccounts(publishers) ? $"發送帳號{AccountRule}"
                : !AreAccounts(subscribers) ? $"訂閱帳號{AccountRule}"
                : null;
            if (problem is not null)
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest, title: problem,
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-topic" });

            var create = HttpMethods.IsPost(http.Method);
            var topic = create ? null : await db.TopicNotes.FindAsync(name);
            if (topic is null)
                db.TopicNotes.Add(topic = new TopicNote { Name = name, Description = description });
            topic.Description = description;
            topic.ServiceName = serviceName ?? topic.ServiceName;
            topic.Category = category ?? topic.Category;
            topic.Environment = environment ?? topic.Environment;
            topic.Importance = importance ?? topic.Importance;
            topic.Tags = tags?.Distinct().ToArray() ?? topic.Tags;
            topic.Publishers = publishers?.Distinct().ToArray() ?? topic.Publishers;
            topic.Subscribers = subscribers?.Distinct().ToArray() ?? topic.Subscribers;
            try
            {
                await db.SaveChangesAsync();
            }
            // 只將 SQLite 主鍵衝突視為重名，避免把其他儲存錯誤誤報成已登錄。
            catch (DbUpdateException error) when (create && error.InnerException is SqliteException { SqliteExtendedErrorCode: 1555 })
            {
                return Results.Problem(statusCode: 409, title: "主題已經登錄過，請重新整理清單後再編輯。",
                    extensions: new Dictionary<string, object?> { ["code"] = "topic-exists" });
            }
            return create ? Results.Created($"/api/topics/{name}", (object?)null) : Results.NoContent();
        });

        routes.MapDelete("/api/topics/{name}", async (string name, AdminDbContext db) =>
        {
            await db.TopicNotes.Where(t => t.Name == name).ExecuteDeleteAsync();
            return Results.NoContent();
        });
    }

    /// <summary>先去除空白再檢查與去重。清單中的 null 不會被解析階段擋下，在這裡視為空項一併拒絕。</summary>
    private static string[]? TrimAll(string?[]? values) => values?.Select(value => value?.Trim() ?? "").ToArray();

    /// <summary>單行文字；長度依 UTF-16 單位計算，與瀏覽器的 maxlength 相同。</summary>
    private static bool IsLine(string? value, int maximum) => value is null || value.Length <= maximum && !value.Any(char.IsControl);

    /// <summary>只檢查格式，不查詢 ntfy：帳號可以先登錄再建立。</summary>
    private static bool AreAccounts(string[]? values) => values is null || values.Length <= 50 && values.All(ChangeEndpoints.UsernamePattern().IsMatch);

    [GeneratedRegex(@"\A[-_A-Za-z0-9]{1,64}\z")]
    private static partial Regex NamePattern();
}
