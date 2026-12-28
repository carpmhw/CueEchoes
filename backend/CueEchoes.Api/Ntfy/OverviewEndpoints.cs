using System.Reflection;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Ntfy;

/// <summary>總覽需要的狀態。Manageable 只在帳號與規則都完整取得時成立，其餘情況只提供診斷。</summary>
public sealed record StatusView(
    DateTimeOffset ObservedAt,
    string? Upstream,
    bool Manageable,
    Reading<bool?> Health,
    Reading<string> Version,
    Reading<int?> Users,
    Reading<int?> Rules);

/// <summary>
/// 帳號頁的全部資料，取自同一次查詢。分開讀取時可能拿到舊規則配上新版本，送出後就會覆寫他人的變更而沒有警告。
/// </summary>
public sealed record AccountsView(Reading<IReadOnlyList<NtfyUser>> Users, Reading<AccessList> Access,
    IReadOnlyList<Capability> Capabilities, Reading<string> UpstreamVersion, DateTimeOffset ObservedAt);

/// <summary>總覽的本機摘要。全部取自後台自己的資料，ntfy 離線時仍可使用。</summary>
public sealed record DashboardView(
    DateTimeOffset ObservedAt, int TopicCount, int UnresolvedCount, int Failed24h, IReadOnlyList<RecentAction> Recent,
    string? AppVersion, DateTimeOffset? CertificateExpiresAt, CertificateState CertificateState);

/// <summary>總覽的本機摘要，以及上游狀態與清單的唯讀查詢。</summary>
public static class OverviewEndpoints
{
    /// <summary>組件資訊的預設值無法識別版本，需另外區分建置時明確提供的值。</summary>
    public static string? DescribeVersion(string? informational, string? specified)
    {
        if (!string.IsNullOrEmpty(specified)) return specified;
        return informational is null or "" or "1.0.0" ? null : informational;
    }

    /// <summary>啟動時只讀一次組件版本；上游失敗時仍回 200 並附上狀態，供前端顯示診斷與舊資料。</summary>
    public static void MapOverviewEndpoints(this IEndpointRouteBuilder routes)
    {
        var assembly = typeof(OverviewEndpoints).Assembly;
        var version = DescribeVersion(
            assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            assembly.GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == "CueEchoesVersion")?.Value);
        routes.MapGet("/api/dashboard", async (AuditLog audit, AdminDbContext db, IConfiguration configuration, TimeProvider time) =>
        {
            var now = time.GetUtcNow();
            var summary = await audit.SummarizeAsync(now);
            var (state, expires) = ServerCertificate.ReadExpiry(configuration);
            return new DashboardView(now, await db.TopicNotes.CountAsync(), summary.UnresolvedCount, summary.Failed24h, summary.Recent, version, expires, state);
        });
        routes.MapGet("/api/status", async (NtfyObserver ntfy, IConfiguration configuration) =>
        {
            var now = await ntfy.ObserveAsync();
            return new StatusView(
                now.At, configuration["Ntfy:Url"], now.Users.State == ReadState.Ok && now.Access.State == ReadState.Ok,
                now.Health, now.Version, now.Users.Select(users => (int?)users.Count), now.Access.Select(access => (int?)access.Rules.Count));
        });
        routes.MapGet("/api/capabilities", async (NtfyObserver ntfy, WriteSwitches switches) => switches.ApplyToOverview((await ntfy.ObserveAsync()).Capabilities));
        routes.MapGet("/api/accounts", async (NtfyObserver ntfy, WriteSwitches switches) =>
        {
            var now = await ntfy.ObserveAsync();
            return new AccountsView(now.Users, now.Access, switches.Apply(now.Capabilities), now.Version, now.At);
        });
        routes.MapGet("/api/users", async (NtfyObserver ntfy) => (await ntfy.ObserveAsync()).Users);
        routes.MapGet("/api/acl", async (NtfyObserver ntfy) => (await ntfy.ObserveAsync()).Access);
    }
}
