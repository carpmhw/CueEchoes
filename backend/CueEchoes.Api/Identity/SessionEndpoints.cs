using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;

namespace CueEchoes.Api.Identity;

/// <summary>登入內容。帳號固定，因此只需要密碼。</summary>
public sealed record LoginRequest(string Password);

/// <summary>前端開啟時需要的狀態。防偽權杖屬於目前身分，登入與登出後都要重新取得。</summary>
public sealed record SessionState(bool Authenticated, string AntiforgeryToken);

/// <summary>工作階段的查詢、登入與登出。</summary>
public static class SessionEndpoints
{
    public const string LoginLimit = "login";

    /// <summary>只有查詢狀態與登入允許匿名。</summary>
    public static void MapSessionEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/session", (HttpContext context, IAntiforgery antiforgery) =>
            new SessionState(context.User.Identity!.IsAuthenticated, antiforgery.GetAndStoreTokens(context).RequestToken!)).AllowAnonymous();

        routes.MapPost("/api/session", async (LoginRequest request, SignInManager<IdentityUser> signIn) =>
        {
            var admin = (await signIn.UserManager.FindByNameAsync(AdminAccount.UserName))!;
            if (!await signIn.UserManager.CheckPasswordAsync(admin, request.Password))
                return Results.Problem(
                    statusCode: StatusCodes.Status401Unauthorized, title: "密碼不正確。",
                    extensions: new Dictionary<string, object?> { ["code"] = "invalid-password" });
            await signIn.SignInAsync(admin, isPersistent: false);
            return Results.NoContent();
        }).AllowAnonymous().RequireRateLimiting(LoginLimit);

        routes.MapDelete("/api/session", async (SignInManager<IdentityUser> signIn) =>
        {
            await signIn.SignOutAsync();
            return Results.NoContent();
        });
    }
}
