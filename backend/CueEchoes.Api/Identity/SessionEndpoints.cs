using CueEchoes.Api.Audit;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Data.Common;

namespace CueEchoes.Api.Identity;

/// <summary>登入內容。帳號固定，因此只需要密碼。</summary>
public sealed record LoginRequest(string Password);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record PasswordRequest(string CurrentPassword, string NewPassword);

/// <summary>首次設定的內容。設定碼來自啟動日誌。</summary>
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
public sealed record SetupRequest(string Code, string Password);

/// <summary>
/// 前端開啟時需要的狀態。防偽權杖屬於目前身分，登入與登出後都要重新取得。
/// SetupRequired 代表還沒有管理員，必須先完成首次設定。TemplatesEnabled 決定是否顯示通知模板的入口。
/// </summary>
public sealed record SessionState(bool Authenticated, string AntiforgeryToken, bool SetupRequired, bool TemplatesEnabled);

/// <summary>工作階段的查詢、首次設定、登入與登出。</summary>
public static class SessionEndpoints
{
    public const string LoginLimit = "login";
    public const string PasswordLimit = "password";
    public const string SetupLimit = "setup";

    /// <summary>只有查詢狀態、首次設定與登入允許匿名。</summary>
    public static void MapSessionEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/session", (HttpContext context, IAntiforgery antiforgery, AdminSetup setup, IConfiguration configuration) =>
            new SessionState(context.User.Identity!.IsAuthenticated, antiforgery.GetAndStoreTokens(context).RequestToken!, setup.Required,
                Templates.TemplateEndpoints.IsEnabled(configuration))).AllowAnonymous();

        routes.MapGet("/api/session/security", (AdminDbContext db) => db.Users.Select(user => new
        {
            lastSuccessfulLoginAt = EF.Property<DateTimeOffset?>(user, "LastSuccessfulLoginAt"),
        }).SingleAsync());
        routes.MapPost("/api/session", LoginAsync).AllowAnonymous().RequireRateLimiting(LoginLimit)
            .AddEndpointFilter(SerializeCredentialsAsync);
        routes.MapPost("/api/session/setup", SetupAsync).AllowAnonymous().RequireRateLimiting(SetupLimit)
            .AddEndpointFilter(SerializeCredentialsAsync);
        routes.MapPost("/api/session/password", ChangePasswordAsync).RequireRateLimiting(PasswordLimit)
            .AddEndpointFilter(SerializeCredentialsAsync);

        routes.MapDelete("/api/session", async (SignInManager<IdentityUser> signIn) =>
        {
            await signIn.SignOutAsync();
            return Results.NoContent();
        });
    }

    /// <summary>保護從驗密或核對設定碼，到發票或全數撤銷的區間，其他端點不必排隊。</summary>
    private static async ValueTask<object?> SerializeCredentialsAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var gate = context.HttpContext.RequestServices.GetRequiredService<SessionStore>().Credentials;
        await gate.WaitAsync(context.HttpContext.RequestAborted);
        try
        {
            return await next(context);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>提交後先撤銷伺服器上的所有票證，避免用戶端中斷時仍可使用舊 Cookie。</summary>
    private static async Task<IResult> ChangePasswordAsync(PasswordRequest request, AdminPasswordService passwords,
        SessionStore sessions, SignInManager<IdentityUser> signIn)
    {
        var result = await passwords.ChangeAsync(request.CurrentPassword, request.NewPassword);
        if (result.Error is not null)
            return Results.Problem(statusCode: result.Error == "storage-failed" ? 503 : 400, title: "無法更換密碼。",
                extensions: new Dictionary<string, object?> { ["code"] = result.Error, ["trackingId"] = result.TrackingId });
        sessions.RevokeAll();
        await signIn.SignOutAsync();
        return Results.NoContent();
    }

    /// <summary>
    /// 建立唯一的管理員並直接登入。帳號、登入時間與操作紀錄一起提交，任一項失敗都不留下帳號，設定碼也仍然有效。
    /// 欄位錯誤比照登入失敗，不寫入操作紀錄，匿名請求才不能增加資料。
    /// </summary>
    private static async Task<IResult> SetupAsync(SetupRequest request, AdminSetup setup, SignInManager<IdentityUser> signIn,
        AdminDbContext db, AuditLog audit, TimeProvider time)
    {
        if (!setup.Required)
            return Results.Problem(statusCode: 409, title: "管理員已經建立，請直接登入。",
                extensions: new Dictionary<string, object?> { ["code"] = "setup-completed" });
        if (!setup.Matches(request.Code))
            return Results.Problem(statusCode: 400, title: "設定碼不正確，請使用最近一次啟動時日誌中的設定碼。",
                extensions: new Dictionary<string, object?> { ["code"] = "invalid-setup-code" });
        var issued = false;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var admin = new IdentityUser(AdminAccount.UserName);
            if (!AdminAccount.IsSingleLine(request.Password) || !(await signIn.UserManager.CreateAsync(admin, request.Password)).Succeeded)
                return Results.Problem(statusCode: 400, title: $"新密碼至少需要 {AdminAccount.MinimumPasswordLength} 個字元，且不含換行。",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-new-password" });
            db.Entry(admin).Property<DateTimeOffset?>("LastSuccessfulLoginAt").CurrentValue = time.GetUtcNow();
            audit.AddCompleted(db, AdminAccount.UserName, "admin.setup", new(AdminAccount.UserName));
            await db.SaveChangesAsync();
            await signIn.SignInAsync(admin, isPersistent: false);
            issued = true;
            await transaction.CommitAsync();
            setup.Complete();
            return Results.NoContent();
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            if (issued)
                await signIn.SignOutAsync();
            return Results.Problem(statusCode: 503, title: "無法建立管理員，請檢查後台資料庫後再試。",
                extensions: new Dictionary<string, object?> { ["code"] = "storage-failed" });
        }
    }

    /// <summary>發票失敗時回滾登入時間；提交失敗時撤回剛建立的票證。</summary>
    private static async Task<IResult> LoginAsync(LoginRequest request, AdminSetup setup, SignInManager<IdentityUser> signIn,
        AdminDbContext db, TimeProvider time)
    {
        if (setup.Required)
            return Results.Problem(statusCode: 409, title: "尚未建立管理員，請先完成首次設定。",
                extensions: new Dictionary<string, object?> { ["code"] = "setup-required" });
        var issued = false;
        try
        {
            var admin = (await signIn.UserManager.FindByNameAsync(AdminAccount.UserName))!;
            if (!await signIn.UserManager.CheckPasswordAsync(admin, request.Password))
                return Results.Problem(statusCode: 401, title: "密碼不正確。",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-password" });
            await using var transaction = await db.Database.BeginTransactionAsync();
            db.Entry(admin).Property<DateTimeOffset?>("LastSuccessfulLoginAt").CurrentValue = time.GetUtcNow();
            await db.SaveChangesAsync();
            await signIn.SignInAsync(admin, isPersistent: false);
            issued = true;
            await transaction.CommitAsync();
            return Results.NoContent();
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            if (issued)
                await signIn.SignOutAsync();
            return Results.Problem(statusCode: 503, title: "登入時間無法儲存。");
        }
    }
}
