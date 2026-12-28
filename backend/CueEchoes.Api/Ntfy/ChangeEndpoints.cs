using System.Text;
using System.Text.RegularExpressions;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using Microsoft.AspNetCore.Mvc;

namespace CueEchoes.Api.Ntfy;

/// <summary>建立一般帳號。沒有角色欄位，上游也不允許經網路建立管理員。</summary>
public sealed record CreateUserRequest(string Username, string Password);

/// <summary>重設密碼。Version 是畫面上看到的帳號版本。</summary>
public sealed record ResetPasswordRequest(string Password, string Version);

/// <summary>刪除帳號。Confirmation 必須再次輸入帳號名稱。</summary>
public sealed record DeleteUserRequest(string Confirmation, string Version);

/// <summary>設定一個帳號對一個主題的權限。</summary>
public sealed record SetAccessRequest(string Username, string Topic, string Permission, string Version);

/// <summary>移除一個帳號對一個主題的規則。</summary>
public sealed record RemoveAccessRequest(string Username, string Topic, string Version);

/// <summary>帳號與權限的異動。每項都經過 ChangeService，這裡只描述各自的輸入規則與成功條件。</summary>
public static partial class ChangeEndpoints
{
    private static readonly string[] Permissions = ["read-only", "write-only", "read-write", "deny-all"];

    /// <summary>註冊異動端點。</summary>
    public static void MapChangeEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapPost("/api/users", (HttpContext context, CreateUserRequest request, ChangeService changes, INtfyAdminClient ntfy) =>
            !UsernamePattern().IsMatch(request.Username)
                ? Invalid("帳號名稱只能使用英文字母、數字與 - _ . + @，最多 64 個字元，也不能是 . 或 ..。")
            : DescribeInvalidPassword(request.Password) is { } problem
                ? Invalid(problem)
            : changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                "users.create", _ => new AuditTarget(request.Username),
                now => FindUser(now, request.Username) is null
                    ? null
                    : new Refusal(StatusCodes.Status409Conflict, "changed", "已經有同名的帳號，請重新整理後查看。"),
                () => ntfy.CreateUserAsync(request.Username, request.Password),
                now => FindUser(now, request.Username) is { Role: "user" })));

        routes.MapPost("/api/users/{username}/password", (HttpContext context, string username, ResetPasswordRequest request, ChangeService changes, INtfyAdminClient ntfy) =>
            DescribeInvalidPassword(request.Password) is { } problem
                ? Invalid(problem)
            : changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                "users.password", _ => new AuditTarget(username),
                now => CheckTarget(now, username, request.Version),
                () => ntfy.ChangePasswordAsync(username, request.Password),
                // 密碼不能讀回；用新密碼試登入會消耗失敗額度，因此只依上游回應判斷。
                Applied: null) { Verify = () => "密碼不能讀回，請用新密碼登入 ntfy 確認。" }));

        routes.MapDelete("/api/users/{username}", (HttpContext context, string username, [FromBody] DeleteUserRequest request, ChangeService changes, INtfyAdminClient ntfy) =>
            request.Confirmation != username
                ? Invalid("輸入的名稱與要刪除的帳號不同，沒有刪除。")
            : changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                "users.delete", _ => new AuditTarget(username),
                now => CheckTarget(now, username, request.Version),
                () => ntfy.DeleteUserAsync(username),
                now => FindUser(now, username) is null)));

        // 上游的網路 API 一律拒絕變更角色，因此沒有送出的程式，只回報原因；人工步驟由能力清單提供。
        routes.MapPatch("/api/users/{username}", async (NtfyObserver ntfy) => ChangeService.Refuse(new Refusal(
            StatusCodes.Status403Forbidden, "operation-disabled", (await ntfy.ObserveAsync()).Capabilities.Single(c => c.Id == "users.role").Reason!)));

        routes.MapPut("/api/acl", (HttpContext context, SetAccessRequest request, ChangeService changes, INtfyAdminClient ntfy) =>
            DescribeInvalidTopic(request.Topic) is { } problem
                ? Invalid(problem)
            : !Permissions.Contains(request.Permission)
                ? Invalid("權限只能是唯讀、唯寫、讀寫或拒絕。")
            : changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                "acl.set", _ => new AuditTarget(request.Username, request.Topic, request.Permission),
                now => CheckTarget(now, request.Username, request.Version) ?? CheckRule(FindRule(now, request.Username, request.Topic)),
                () => ntfy.SetAccessAsync(request.Username, request.Topic, request.Permission),
                now => FindRule(now, request.Username, request.Topic)?.Permission == request.Permission)));

        routes.MapDelete("/api/acl", (HttpContext context, [FromBody] RemoveAccessRequest request, ChangeService changes, INtfyAdminClient ntfy) =>
            DescribeInvalidTopic(request.Topic) is { } problem
                ? Invalid(problem)
            : changes.ExecuteAsync(context.User.Identity!.Name!, new Change(
                "acl.remove", _ => new AuditTarget(request.Username, request.Topic),
                now => CheckTarget(now, request.Username, request.Version)
                    ?? (FindRule(now, request.Username, request.Topic) is { } rule
                        ? CheckRule(rule)
                        : new Refusal(StatusCodes.Status409Conflict, "changed", "這條規則已經不存在，請重新整理。")),
                () => ntfy.RemoveAccessAsync(request.Username, request.Topic),
                // 規則不存在時上游也回成功，因此一定要讀回確認；帳號本身也必須還在。
                now => FindUser(now, request.Username) is not null && FindRule(now, request.Username, request.Topic) is null)));
    }

    /// <summary>
    /// 只允許修改一般且非設定檔維護的帳號，並要求與畫面看到的一致。
    /// 能讀取帳號清單的 Token 必定屬於管理員，因此保護所有管理員就包含後台連線帳號與最後一位管理員。
    /// version 為 null 時不比對，用於另有方式確認對象的操作。
    /// </summary>
    internal static Refusal? CheckTarget(Observation now, string username, string? version)
    {
        if (username == "*")
            return Protected("所有人的規則只能查看，不能從後台修改。");
        return FindUser(now, username) switch
        {
            null => new Refusal(StatusCodes.Status409Conflict, "changed", "這個帳號已經不存在，請重新整理。"),
            { Role: "admin" } => Protected("管理員帳號受保護，包含後台連線使用的帳號，只能在 ntfy 主機上以指令修改。"),
            { Role: not "user" } => Protected("無法判別這個帳號的角色，因此不允許修改。"),
            { Provisioned: true } => Protected("這個帳號由 ntfy 的設定檔維護，請修改設定檔。"),
            var user when version is not null && user.Version != version => new Refusal(
                StatusCodes.Status409Conflict, "changed", "這個帳號或它的規則在你查看之後已經變更，沒有覆寫。請重新整理後再試。"),
            _ => null,
        };
    }

    /// <summary>上游允許覆寫設定檔維護的規則，但重新啟動後又會還原，因此在這裡擋下。</summary>
    private static Refusal? CheckRule(AccessRule? rule) => rule is { Provisioned: true } ? Protected("這條規則由 ntfy 的設定檔維護，請修改設定檔。") : null;

    /// <summary>受保護的對象。</summary>
    internal static Refusal Protected(string message) => new(StatusCodes.Status403Forbidden, "protected", message);

    /// <summary>輸入不符合規則，尚未連線到上游。</summary>
    internal static Task<IResult> Invalid(string message) =>
        Task.FromResult(ChangeService.Refuse(new Refusal(StatusCodes.Status400BadRequest, "invalid-input", message)));

    /// <summary>依名稱尋找帳號，大小寫視為不同。</summary>
    private static NtfyUser? FindUser(Observation now, string username) => now.Users.LastValue!.FirstOrDefault(u => u.Username == username);

    /// <summary>尋找帳號自己對該主題的規則，不包含會套用到它的萬用規則。</summary>
    private static AccessRule? FindRule(Observation now, string username, string topic) =>
        now.Access.LastValue!.Rules.FirstOrDefault(r => r.Username == username && r.Topic == topic);

    /// <summary>上限來自 bcrypt：超過 72 位元組時上游無法處理。</summary>
    private static string? DescribeInvalidPassword(string password) =>
        password.Length < AdminAccount.MinimumPasswordLength || Encoding.UTF8.GetByteCount(password) > 72
            ? $"密碼至少 {AdminAccount.MinimumPasswordLength} 個字元，最多 72 個位元組（中文字每個占 3 個）。"
            : null;

    /// <summary>萬用樣式會影響看不到的其他主題，第一版只能查看。</summary>
    private static string? DescribeInvalidTopic(string topic) =>
        topic.Contains('*') ? "萬用規則只能查看，請指定單一主題。"
        : TopicPattern().IsMatch(topic) ? null
        : "主題名稱只能使用英文字母、數字、- 與 _，最多 64 個字元。";

    // 名為 . 或 .. 的帳號放進網址會被當成目錄而消失，建立後就無法再從後台管理。
    [GeneratedRegex(@"\A(?!\.{1,2}\z)[-_.+@A-Za-z0-9]{1,64}\z")]
    internal static partial Regex UsernamePattern();

    [GeneratedRegex(@"\A[-_A-Za-z0-9]{1,64}\z")]
    internal static partial Regex TopicPattern();
}
