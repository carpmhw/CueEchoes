using System.Text.Json.Serialization;
using CueEchoes.Api.Identity;

namespace CueEchoes.Api.Ntfy;

/// <summary>只能選擇主題。內容由後台產生；多出任何欄位都拒絕，避免日後被當成轉發工具。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TestNotificationRequest(string Topic);

/// <summary>可以選擇的測試主題，以及不能發送的原因。</summary>
public sealed record TestNotificationView(IReadOnlyList<string> Topics, string? DisabledReason);

/// <summary>測試通知的端點。</summary>
public static class TestNotificationEndpoints
{
    /// <summary>註冊端點。不接受取消：瀏覽器中途離開時仍要寫回結果。</summary>
    public static void MapTestNotificationEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapCatalog();
        routes.MapPost("/api/test-notifications/template/preview", (HttpContext c, AdminDbContext db, TestNotificationService tests) =>
            tests.TemplateAsync(c, db, true));
        routes.MapPost("/api/test-notifications/template", (HttpContext c, AdminDbContext db, TestNotificationService tests) =>
            tests.TemplateAsync(c, db, false));
        routes.MapGet("/api/test-notifications", (TestNotificationService tests) => tests.ViewAsync());
        routes.MapGet("/api/test-notifications/settings", SettingsAsync);
        routes.MapPost("/api/test-notifications/custom/preview", (HttpContext c, System.Text.Json.JsonElement body, TestNotificationService tests) =>
            tests.CustomAsync(c, body, true));
        routes.MapPost("/api/test-notifications/custom", (HttpContext c, System.Text.Json.JsonElement body, TestNotificationService tests) =>
            tests.CustomAsync(c, body, false));
        var setup = routes.MapGroup("/api/test-notifications/setup");
        setup.MapPost("/plan", (HttpContext c, SetupInput input, NotificationSetup service, AdminDbContext db) =>
            service.PlanAsync(c.User.Identity!.Name!, input, db));
        setup.MapPost("/apply", (HttpContext c, SetupConfirmation input, NotificationSetup service, AdminDbContext db) =>
            service.ApplyAsync(c.User.Identity!.Name!, input, db));
        setup.MapGet("/{id:guid}", (Guid id, HttpContext c, AdminDbContext db) =>
            NotificationSetup.ProgressAsync(id, c.User.Identity!.Name!, db));
        setup.MapPost("/{id:guid}/{action}", (Guid id, string action, HttpContext c, BindingAction input,
            NotificationSetup service, AdminDbContext db, TestNotificationService tests) =>
            service.UpdateAsync(c, db, tests, input, id, action));
        routes.MapPut("/api/test-notifications/settings", (HttpContext c, BindingAction input,
            NotificationSetup service, AdminDbContext db, TestNotificationService tests) =>
            service.UpdateAsync(c, db, tests, input, null, input.Action));
        routes.MapPost("/api/test-notifications/rotate", (HttpContext c, RotationInput input, NotificationSetup service, AdminDbContext db) =>
            service.RotateAsync(c.User.Identity!.Name!, input, db));
        routes.MapPost("/api/test-notifications", (HttpContext context, TestNotificationRequest request, TestNotificationService tests) =>
            tests.SendAsync(context, request.Topic));
    }

    // 只投影可顯示的中繼資料；未查詢個別帳號時不把 Token 能力誤判為已通過。
    private static async Task<IResult> SettingsAsync(NotificationSources sources, NtfyObserver ntfy, WriteSwitches switches,
        TestNotificationService tests)
    {
        var current = await sources.CurrentAsync();
        var s = current.Settings;
        var now = await ntfy.ObserveAsync();
        var restrictions = switches.ApplyToOverview(now.Capabilities)
            .Where(c => c.Id is "users.create" or "acl.set" or "tokens.others.create" or "tokens.others.revoke" or "message.publish")
            .ToDictionary(c => c.Id, c => switches.DescribeClosed(c.Id) ?? (c.Id.StartsWith("tokens.") ? null : c.Reason));
        var problem = current.Problem;
        // 還原後即使能解密，憑證可能早已撤銷；唯讀部署也能核對。
        if (problem == null && current.Active is { } active && sources.Open(active) is { } pair)
        {
            var sender = await tests.FindOwnerAsync(pair.Publisher, "發送");
            var receiver = await tests.FindOwnerAsync(pair.Subscriber, "接收");
            problem = sender.Problem ?? receiver.Problem;
        }
        var state = s.Source == "unset" ? "unset" : !s.Enabled ? "disabled"
            : problem != null ? "review" : s.Source == "files" ? "files" : "active";
        return Results.Ok(new
        {
            s.Source, s.Revision, s.Enabled, s.Candidate, state, current.Topics, problem, sources.Deployed, sources.HasKeys,
            canVerify = restrictions["message.publish"] is null, restrictions,
            canCustom = tests.AllowsCustom && restrictions["message.publish"] is null && problem is null,
            canTemplate = tests.AllowsTemplates && restrictions["message.publish"] is null && problem is null,
            version = now.Version, health = now.Health,
            accounts = now.Users.State == ReadState.Ok ? now.Users.LastValue : null,
            credentials = current.Active?.Credentials.Select(c => new { c.Username, c.Role, c.Masked, c.ExpiresAt }),
            verifiedAt = current.Active?.Topics.Max(t => t.VerifiedAt),
        });
    }
}
