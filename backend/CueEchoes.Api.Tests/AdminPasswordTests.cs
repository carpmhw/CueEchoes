using System.Net;
using CueEchoes.Api.Monitoring;
using CueEchoes.Api.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

public sealed class AdminPasswordTests
{
    private const string Next = "  different password  ";
    private const string Path = "/api/session/password";
    private static readonly object Change = new { currentPassword = AdminLab.Password, newPassword = Next };

    [Fact]
    public async Task 只允許登入及有效防偽且不受上游影響()
    {
        await using var lab = new AdminLab();
        lab.Settings["Writes:ReadOnly"] = "true";
        var browser = await lab.SignInAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", Path, body: Change)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Path, body: Change)).StatusCode);
        var token = await browser.GetTokenAsync();
        var cookies = browser.CookieHeader;
        var hash = (string)lab.Scalar("SELECT PasswordHash FROM AspNetUsers")!;
        var wrong = await browser.SendAsync("POST", Path, token, new { currentPassword = "incorrect-secret", newPassword = Next });
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var text = await wrong.Content.ReadAsStringAsync();
        Assert.Contains("invalid-current-password", text);
        text += await browser.Http.GetStringAsync("/api/audit");
        var changed = await browser.SendAsync("POST", Path, token, Change);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        Assert.DoesNotContain("__Host-cueechoes=", browser.CookieHeader);
        var metrics = new System.Text.StringBuilder();
        lab.Services.GetRequiredService<RequestMetrics>().WriteTo(metrics);
        text += metrics.ToString() + lab.Log.Text + await changed.Content.ReadAsStringAsync();
        foreach (var secret in new[] { hash, AdminLab.Password, Next.Trim(), "incorrect-secret", token }
            .Concat(cookies.Split("; ").Select(c => c.Split('=', 2)[1])))
            Assert.False(text.Contains(secret), "診斷或回應含機密");
        Assert.Equal(2L, lab.Scalar("SELECT count(*) FROM AuditEntries"));
    }

    [Fact]
    public async Task 第六次改密遭限流仍可登入()
    {
        await using var lab = new AdminLab();
        var browser = await lab.SignInAsync();
        var token = await browser.GetTokenAsync();
        for (var i = 0; i < 5; i++)
        {
            var invalid = await browser.SendAsync("POST", Path, token, new { currentPassword = AdminLab.Password, newPassword = "short" });
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
            Assert.Contains("invalid-new-password", await invalid.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.SendAsync("POST", Path, token, Change)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await lab.Open().LoginAsync(AdminLab.Password)).StatusCode);
    }

    [Fact]
    public async Task 無法結案時回傳可核對的追蹤碼()
    {
        await using var lab = new AdminLab();
        var browser = await lab.SignInAsync();
        lab.ExecuteSql("CREATE TRIGGER deny BEFORE UPDATE ON AuditEntries BEGIN SELECT RAISE(ABORT,'deny'); END");
        var response = await browser.SendAsync("POST", Path, await browser.GetTokenAsync(), Change);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains((string)lab.Scalar("SELECT TrackingId FROM AuditEntries")!, await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/probe")).StatusCode);
    }

    [Theory]
    [InlineData("bad", Next, "invalid-current-password")]
    [InlineData(AdminLab.Password, "12345678901", "invalid-new-password")]
    [InlineData(AdminLab.Password, "123456789012\n", "invalid-new-password")]
    [InlineData(AdminLab.Password, "12345\r6789012", "invalid-new-password")]
    [InlineData(AdminLab.Password, AdminLab.Password, "invalid-new-password")]
    [InlineData(AdminLab.Password, Next, null)]
    public async Task 保留空白並記錄驗證結果(string current, string password, string? expected)
    {
        await using var lab = new AdminLab();
        Assert.Null(await lab.StartAsync());
        await using var scope = lab.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<AdminPasswordService>();
        var result = await service.ChangeAsync(current, password);
        Assert.Equal(expected, result.Error);
        Assert.Equal(result.TrackingId, lab.Scalar("SELECT TrackingId FROM AuditEntries"));
        Assert.Equal(expected is null ? "Succeeded" : "Failed", lab.Scalar(
            "SELECT Outcome FROM AuditEntries WHERE Actor='admin' AND Username='admin' AND Action='admin.password.change'"));
        Assert.DoesNotContain(password, lab.ReadDatabase());
        Assert.Equal(HttpStatusCode.NoContent, (await lab.Open().LoginAsync(expected is null ? password : AdminLab.Password)).StatusCode);
        if (expected is null)
            Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().LoginAsync(password.Trim())).StatusCode);
    }

    [Theory]
    [InlineData("INSERT")]
    [InlineData("UPDATE")]
    public async Task 稽核失敗時密碼雜湊不變(string operation)
    {
        await using var lab = new AdminLab();
        Assert.Null(await lab.StartAsync());
        var hash = lab.Scalar("SELECT PasswordHash FROM AspNetUsers");
        lab.ExecuteSql($"CREATE TRIGGER deny BEFORE {operation} ON AuditEntries BEGIN SELECT RAISE(ABORT,'deny'); END");
        await using var scope = lab.Services.CreateAsyncScope();
        var result = await scope.ServiceProvider.GetRequiredService<AdminPasswordService>().ChangeAsync(AdminLab.Password, Next);
        Assert.Equal("storage-failed", result.Error);
        Assert.Equal(operation == "UPDATE", result.TrackingId is not null);
        Assert.Equal(result.TrackingId, lab.Scalar("SELECT TrackingId FROM AuditEntries WHERE Outcome='Pending'"));
        Assert.True(Equals(hash, lab.Scalar("SELECT PasswordHash FROM AspNetUsers")));
    }
}
