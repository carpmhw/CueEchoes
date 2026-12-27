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

/// <summary>上游狀態與清單的唯讀查詢。</summary>
public static class OverviewEndpoints
{
    /// <summary>上游失敗時仍回 200 並附上狀態，前端才能顯示診斷與舊資料。</summary>
    public static void MapOverviewEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/status", async (NtfyObserver ntfy, IConfiguration configuration) =>
        {
            var now = await ntfy.ObserveAsync();
            return new StatusView(
                now.At, configuration["Ntfy:Url"], now.Users.State == ReadState.Ok && now.Access.State == ReadState.Ok,
                now.Health, now.Version, now.Users.Select(users => (int?)users.Count), now.Access.Select(access => (int?)access.Rules.Count));
        });
        routes.MapGet("/api/capabilities", async (NtfyObserver ntfy, WriteSwitches switches) => switches.Apply((await ntfy.ObserveAsync()).Capabilities));
        routes.MapGet("/api/accounts", async (NtfyObserver ntfy, WriteSwitches switches) =>
        {
            var now = await ntfy.ObserveAsync();
            return new AccountsView(now.Users, now.Access, switches.Apply(now.Capabilities), now.Version, now.At);
        });
        routes.MapGet("/api/users", async (NtfyObserver ntfy) => (await ntfy.ObserveAsync()).Users);
        routes.MapGet("/api/acl", async (NtfyObserver ntfy) => (await ntfy.ObserveAsync()).Access);
    }
}
