using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CueEchoes.Api.Audit;

namespace CueEchoes.Api.Ntfy;

/// <summary>建立 Token。ExpiresInDays 必須明確指定，null 代表不到期。Version 是畫面上看到的帳號版本。</summary>
public sealed record CreateTokenRequest(string Label, int? ExpiresInDays, string Version);

/// <summary>一個帳號的 Token 與能否管理。能力依該帳號的實際查詢結果判定。</summary>
public sealed record TokensView(NtfyUser? User, Reading<IReadOnlyList<NtfyToken>> Tokens, IReadOnlyList<Capability> Capabilities);

/// <summary>服務 Token 的查詢、建立與撤銷。明文只在建立當次回應，其餘都只有遮罩。</summary>
public static partial class TokenEndpoints
{
    /// <summary>上游每個帳號只保留 60 枚，超過時先刪除不到期的，會讓其他服務突然無法使用。</summary>
    public const int MaximumTokens = 60;

    /// <summary>註冊端點。上游不支援修改到期時間，因此沒有對應的路由，原因由能力清單說明。</summary>
    public static void MapTokenEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/users/{username}/tokens", async (string username, NtfyObserver ntfy, WriteSwitches switches) =>
        {
            var now = await ntfy.ObserveTokensAsync(username);
            return new TokensView(
                now.Users.LastValue?.FirstOrDefault(u => u.Username == username), now.Tokens,
                [.. switches.Apply(now.Capabilities).Where(c => c.Id.StartsWith("tokens.others."))]);
        });

        routes.MapPost("/api/users/{username}/tokens", (HttpContext context, string username, CreateTokenRequest request, ChangeService changes, INtfyAdminClient ntfy, TimeProvider time) =>
        {
            var label = request.Label.Trim();
            if (!LabelPattern().IsMatch(label))
                return ChangeEndpoints.Invalid("用途必須是 1 到 64 個字元，而且不能包含 Token。");
            if (request.ExpiresInDays is < 1 or > 3650)
                return ChangeEndpoints.Invalid("到期天數必須介於 1 到 3650。");
            string? secret = null;
            return changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                request.ExpiresInDays is null ? "tokens.others.create" : "tokens.others.create-expiring",
                _ => new AuditTarget(username, Token: label),
                now => ChangeEndpoints.CheckTarget(now, username, request.Version)
                    ?? (now.Tokens.LastValue!.Count >= MaximumTokens
                        ? new Refusal(StatusCodes.Status409Conflict, "token-limit", $"這個帳號已經有 {MaximumTokens} 枚 Token。再建立時 ntfy 會自動刪除其中一枚，請先撤銷不需要的。")
                        : null),
                async () =>
                {
                    var reply = await ntfy.CreateTokenAsync(username, label, request.ExpiresInDays is { } days ? time.GetUtcNow().AddDays(days) : null);
                    // 其他欄位異常時仍交出明文，否則會留下一枚沒有人持有的 Token；是否成功由讀回的清單決定。
                    if (reply is { Status: 200, Body: JsonObject body } && body["token"] is JsonValue value
                        && value.TryGetValue<string>(out var token) && NtfyAdminClient.TokenPattern().IsMatch(token))
                        secret = token;
                    return reply;
                },
                now => secret is not null && now.Tokens.State == ReadState.Ok && now.Tokens.LastValue!.Any(t => t.Id == NtfyToken.Identify(secret)))
            {
                Observe = observer => observer.ObserveTokensAsync(username, fresh: true),
                Verify = () => secret is not null ? "" : $"可能已經多出一枚用途為「{label}」的 Token。沒有收到明文就無法再取得，請在清單中撤銷後重新建立。",
                Secret = () => secret,
            });
        });

        routes.MapDelete("/api/users/{username}/tokens/{id}", (HttpContext context, string username, string id, ChangeService changes, INtfyAdminClient ntfy) =>
        {
            NtfyToken? target = null;
            return changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                "tokens.others.revoke",
                _ => new AuditTarget(username, Token: $"{target!.Masked} {target.Label}".TrimEnd()),
                now =>
                {
                    // 識別碼已經精確指定目標，權限規則變更不應擋下緊急撤銷，因此不比對帳號版本。
                    target = now.Tokens.LastValue!.FirstOrDefault(t => t.Id == id);
                    return ChangeEndpoints.CheckTarget(now, username, version: null)
                        ?? (target is null ? new Refusal(StatusCodes.Status409Conflict, "changed", "這枚 Token 已經不存在，請重新整理。")
                            : target.Provisioned ? ChangeEndpoints.Protected("這枚 Token 由 ntfy 的設定檔維護，請修改設定檔。")
                            : null);
                },
                () => ntfy.RevokeTokenAsync(username, target!.Value),
                now => now.Tokens.State == ReadState.Ok && now.Tokens.LastValue!.All(t => t.Id != id))
            {
                Observe = observer => observer.ObserveTokensAsync(username, fresh: true),
            });
        });
    }

    // 用途會存入稽核並顯示在清單，誤貼的明文不可留下。
    [GeneratedRegex(@"\A(?!.*tk_)[^\p{Cc}]{1,64}\z")]
    private static partial Regex LabelPattern();
}
