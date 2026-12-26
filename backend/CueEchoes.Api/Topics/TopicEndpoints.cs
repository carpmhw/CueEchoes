using System.Text.RegularExpressions;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Topics;

/// <summary>登錄或修改時送出的說明。</summary>
public sealed record TopicNoteRequest(string Description);

/// <summary>本機主題說明的維護。只寫入後台資料庫，不會呼叫 ntfy。</summary>
public static partial class TopicEndpoints
{
    public const int MaximumDescriptionLength = 200;

    /// <summary>名稱規則與 ntfy 相同，因此不接受萬用字元；萬用樣式屬於權限規則，不是主題。</summary>
    public static void MapTopicEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/topics", (AdminDbContext db) => db.TopicNotes.AsNoTracking().OrderBy(t => t.Name).ToListAsync());

        routes.MapPut("/api/topics/{name}", async (string name, TopicNoteRequest request, AdminDbContext db) =>
        {
            var description = request.Description.Trim();
            if (!NamePattern().IsMatch(name) || description.Length is 0 or > MaximumDescriptionLength)
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest, title: "主題名稱或說明不符合規則。",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-topic" });
            if (await db.TopicNotes.FindAsync(name) is { } existing)
                existing.Description = description;
            else
                db.TopicNotes.Add(new TopicNote { Name = name, Description = description });
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        routes.MapDelete("/api/topics/{name}", async (string name, AdminDbContext db) =>
        {
            await db.TopicNotes.Where(t => t.Name == name).ExecuteDeleteAsync();
            return Results.NoContent();
        });
    }

    [GeneratedRegex(@"\A[-_A-Za-z0-9]{1,64}\z")]
    private static partial Regex NamePattern();
}
