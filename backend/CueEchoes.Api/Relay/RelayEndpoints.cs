using System.Globalization;
using CueEchoes.Api.Ntfy;

namespace CueEchoes.Api.Relay;

/// <summary>
/// 轉送的目前狀態。Deployment 是 disabled、unavailable 或 listening；Paused 與 History 無法讀取時為 null。
/// Problem 是不能轉送的部署原因，ResumeProblem 是現在不能恢復的原因。Template 空白代表使用純文字。
/// </summary>
public sealed record RelayStatus(
    string Deployment, string? Problem, bool ReadOnly, bool? Paused, bool PauseSaved, string? ResumeProblem,
    string Path, string? Topic, string? Template, RelayHistory? History, RelayRefusals? Refusals);

/// <summary>轉送的管理端點，只在後台提供。沒有任何端點可以讀取憑證或變更部署設定。</summary>
public static class RelayEndpoints
{
    /// <summary>註冊端點。授權與防偽沿用全站流程。</summary>
    public static void MapRelayEndpoints(this IEndpointRouteBuilder routes)
    {
        var group = routes.MapGroup("/api/relay");
        group.MapGet("/status", async (RelayServer server, RelayStore store, IConfiguration configuration) =>
        {
            var problem = await FindProblemAsync(server, configuration);
            var stored = await store.ReadAsync();
            return new RelayStatus(
                server.Listening ? "listening" : server.Problem is null ? "disabled" : "unavailable", problem, store.ReadOnly,
                stored?.Paused, store.PauseSaved, FindResumeProblem(server, store, problem),
                CloudflareWebhook.Path, server.Options?.Topic, server.Options?.Template, stored?.History, server.ReadRefusals());
        });
        group.MapGet("/deliveries", async (HttpRequest request, RelayStore store) =>
        {
            var query = request.Query;
            var page = 1;
            RelayOutcome? outcome = (string?)query["result"] switch
            {
                "pending" => RelayOutcome.Pending, "accepted" => RelayOutcome.Accepted,
                "rejected" => RelayOutcome.Rejected, "unknown" => RelayOutcome.Unknown, _ => null,
            };
            var unresolved = query["result"] == "unresolved";
            if (query.Any(pair => pair.Value.Count != 1) || query.ContainsKey("result") && outcome is null && !unresolved
                // 上限只為了讓位移不會溢位，實際筆數遠低於此。
                || query.ContainsKey("page") && (!int.TryParse(query["page"], NumberStyles.None, CultureInfo.InvariantCulture, out page) || page is < 1 or > 1_000_000))
                return Results.BadRequest();
            return await store.ListAsync(outcome, unresolved, page) is { } result ? Results.Ok(result)
                : ChangeService.Refuse(new Refusal(503, "storage-unavailable", "無法讀取後台資料庫，請檢查資料卷後再試。"));
        });
        group.MapPost("/pause", async (HttpContext context, RelayServer server, RelayStore store) =>
            await store.SetPausedAsync(context.User.Identity!.Name!, server.Options?.Topic, paused: true)
                ? Results.NoContent()
                : ChangeService.Refuse(new Refusal(503, "storage-unavailable",
                    "暫停沒有存入資料庫。這次執行期間已經停止轉送，重新啟動前請先檢查資料卷，再暫停一次。")));
        group.MapPost("/resume", async (HttpContext context, RelayServer server, RelayStore store, IConfiguration configuration) =>
        {
            if (FindResumeProblem(server, store, await FindProblemAsync(server, configuration)) is { } problem)
                return ChangeService.Refuse(new Refusal(409, "relay-not-ready", problem));
            return await store.SetPausedAsync(context.User.Identity!.Name!, server.Options!.Topic, paused: false)
                ? Results.NoContent()
                : ChangeService.Refuse(new Refusal(503, "storage-unavailable", "無法寫入後台資料庫，沒有恢復轉送。請檢查資料卷後再試。"));
        });
    }

    /// <summary>啟動時的問題，或執行期間憑證失效的原因；每次重新讀取檔案。</summary>
    private static async Task<string?> FindProblemAsync(RelayServer server, IConfiguration configuration) =>
        server.Listening ? (await RelayOptions.ReadCredentialsAsync(configuration)).Problem : server.Problem;

    /// <summary>部署條件全部符合才能恢復。暫停沒有這些條件。</summary>
    private static string? FindResumeProblem(RelayServer server, RelayStore store, string? problem) =>
        problem ?? (!server.Listening ? "部署設定 Relay:Enabled 沒有開啟轉送。"
            : store.ReadOnly ? "後台目前以唯讀方式執行（部署設定 Writes:ReadOnly）。" : null);
}
