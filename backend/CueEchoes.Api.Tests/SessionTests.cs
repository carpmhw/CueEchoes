using System.Net;
using System.Net.Http.Json;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

/// <summary>沒有有效工作階段時，受保護的操作一律在執行前被擋下。</summary>
public sealed class SessionTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 改密撤銷複製票證與尚在展延的裝置()
    {
        var first = await lab.SignInAsync();
        var second = lab.Open();
        await second.LoginAsync(AdminLab.Password);
        var copy = lab.Open();
        copy.Cookies.SetCookies(new Uri("https://localhost"), first.CookieHeader.Replace("; ", ","));
        var previous = lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers");
        lab.Time.Advance(TimeSpan.FromMinutes(10));
        var token = await first.GetTokenAsync();
        const string path = "/api/session/password";
        const string newPassword = "different phrase";
        await first.SendAsync("POST", path, token, new { currentPassword = "wrong", newPassword });
        Assert.Equal(HttpStatusCode.OK, (await first.Http.GetAsync("/api/session/security")).StatusCode);
        var slow = second.Http.GetAsync("/api/slow");
        await lab.SlowStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var result = await first.SendAsync("POST", path, token, new { currentPassword = AdminLab.Password, newPassword });
        lab.SlowRelease.SetResult();
        await slow;
        Assert.Equal(HttpStatusCode.NoContent, result.StatusCode);
        Assert.Equal(previous, lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers"));
        foreach (var device in new[] { first, second, copy })
            await AssertRejectedAsync(device);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.LoginAsync(AdminLab.Password)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await first.LoginAsync(newPassword)).StatusCode);
    }

    [Fact]
    public async Task 已驗密但未發票的登入不能跨越改密()
    {
        var hasher = new DelayedHasher();
        lab.Configure = services => services.AddSingleton<IPasswordHasher<IdentityUser>>(hasher);
        var first = await lab.SignInAsync();
        var other = lab.Open();
        var token = await first.GetTokenAsync();
        hasher.DelayNext = true;
        var login = other.LoginAsync(AdminLab.Password);
        await hasher.Verified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var change = first.SendAsync("POST", "/api/session/password", token,
            new { currentPassword = AdminLab.Password, newPassword = "another phrase" });
        await Task.WhenAny(change, Task.Delay(1000));
        hasher.Resume.SetResult();
        Assert.Equal(HttpStatusCode.NoContent, (await login).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await change).StatusCode);
        await AssertRejectedAsync(other);
    }

    private sealed class DelayedHasher : PasswordHasher<IdentityUser>
    {
        public volatile bool DelayNext;
        public TaskCompletionSource Verified { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new();

        /// <summary>只暫停第一個驗密，讓另一請求可嘗試在發票前改密。</summary>
        public override PasswordVerificationResult VerifyHashedPassword(IdentityUser user, string hash, string password)
        {
            var result = base.VerifyHashedPassword(user, hash, password);
            if (DelayNext)
            {
                DelayNext = false;
                Verified.SetResult();
                Resume.Task.Wait(TimeSpan.FromSeconds(5));
            }
            return result;
        }
    }

    [Fact]
    public async Task 只有成功登入更新時間且匿名無法讀取()
    {
        var first = await lab.SignInAsync();
        var second = lab.Open();
        const string path = "/api/session/security";
        Assert.Equal(HttpStatusCode.Unauthorized, (await second.Http.GetAsync(path)).StatusCode);
        Assert.DoesNotContain("lastSuccessfulLoginAt", await second.Http.GetStringAsync("/api/session"));
        var initial = lab.Time.GetUtcNow().ToUnixTimeMilliseconds();
        lab.Time.Advance(TimeSpan.FromMinutes(20));
        await second.LoginAsync("wrong");
        var response = await first.Http.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var at = (await response.Content.ReadFromJsonAsync<Dictionary<string, DateTimeOffset>>())!["lastSuccessfulLoginAt"];
        Assert.Equal(TimeSpan.Zero, at.Offset);
        Assert.Equal(initial, at.ToUnixTimeMilliseconds());
        Assert.Equal(HttpStatusCode.NoContent, (await second.LoginAsync(AdminLab.Password)).StatusCode);
        var latest = lab.Time.GetUtcNow().ToUnixTimeMilliseconds();
        Assert.Equal(latest, (await first.Http.GetFromJsonAsync<Dictionary<string, DateTimeOffset>>(path))!["lastSuccessfulLoginAt"].ToUnixTimeMilliseconds());
        Assert.Null(await lab.StartAsync());
        Assert.Equal(latest, lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers"));
    }

    [Fact]
    public async Task 登入時間無法儲存時不得發票()
    {
        Assert.Null(await lab.StartAsync());
        lab.ExecuteSql("CREATE TRIGGER deny BEFORE UPDATE ON AspNetUsers BEGIN SELECT RAISE(ABORT,'deny'); END");
        var browser = lab.Open();
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.LoginAsync(AdminLab.Password)).StatusCode);
        await AssertRejectedAsync(browser);
        Assert.Equal(DBNull.Value, lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers"));
    }

    [Fact]
    public async Task 升級既有資料不推測登入時間()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(lab.DatabasePath)!);
        await using (var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>()
            .UseSqlite($"Data Source={lab.DatabasePath}").Options))
            await db.Database.MigrateAsync("20261226043933_AddAuditReceived");
        lab.ExecuteSql($"""
            INSERT INTO AspNetUsers(Id,UserName,NormalizedUserName,EmailConfirmed,PhoneNumberConfirmed,TwoFactorEnabled,LockoutEnabled,AccessFailedCount)
              VALUES('original','admin','ADMIN',0,0,0,0,0);
            INSERT INTO TopicNotes(Name,Description) VALUES('alerts','通知');
            INSERT INTO AuditEntries(TrackingId,Actor,Action,Username,StartedAt,Outcome)
              VALUES('old','admin','users.password','test',{lab.Time.GetUtcNow().ToUnixTimeMilliseconds()},'Succeeded');
            """);
        Assert.Null(await lab.StartAsync());
        Assert.Null(await lab.StartAsync());
        Assert.Equal("original", lab.Scalar("SELECT Id FROM AspNetUsers"));
        Assert.Equal("通知", lab.Scalar("SELECT Description FROM TopicNotes"));
        Assert.Equal("old", lab.Scalar("SELECT TrackingId FROM AuditEntries"));
        Assert.Equal(1L, lab.Scalar("SELECT count(*) FROM pragma_table_info('AspNetUsers') WHERE name='LastSuccessfulLoginAt'"));
        Assert.Equal(DBNull.Value, lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers"));
    }

    [Fact]
    public async Task ntfy無法連線時仍可登入且缺少防偽權杖的操作不執行()
    {
        // 9 是 discard 埠，測試主機不會有服務監聽。
        lab.Settings["Ntfy:Url"] = "http://127.0.0.1:9";
        var browser = await lab.SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", "/api/probe")).StatusCode);
        Assert.Equal(0, lab.Operations);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync("POST", "/api/probe", await browser.GetTokenAsync())).StatusCode);
        Assert.Equal(1, lab.Operations);
    }

    [Fact]
    public async Task 登入後可執行受保護的操作()
    {
        var browser = await lab.SignInAsync();

        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync("GET", "/api/probe")).StatusCode);
        Assert.Equal(1, lab.Operations);
    }

    [Fact]
    public async Task 匿名直呼受保護API回傳401()
    {
        Assert.Null(await lab.StartAsync());

        await AssertRejectedAsync(lab.Open());
    }

    [Fact]
    public async Task 登出後連同先前複製的Cookie一起失效()
    {
        var browser = await lab.SignInAsync();
        var copied = browser.CookieHeader;

        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync("DELETE", "/api/session", await browser.GetTokenAsync())).StatusCode);

        await AssertRejectedAsync(browser);
        var thief = lab.Open();
        thief.Cookies.SetCookies(new Uri("https://localhost"), copied.Replace("; ", ","));
        Assert.Equal(copied, thief.CookieHeader);
        await AssertRejectedAsync(thief);
    }

    [Fact]
    public async Task 登出時仍在執行的請求完成後不會讓工作階段復活()
    {
        var browser = await lab.SignInAsync();
        var copied = browser.CookieHeader;
        var token = await browser.GetTokenAsync();
        var slow = browser.SendAsync("GET", "/api/slow");
        await lab.SlowStarted.Task;

        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync("DELETE", "/api/session", token)).StatusCode);
        lab.SlowRelease.SetResult();
        await slow;

        var thief = lab.Open();
        thief.Cookies.SetCookies(new Uri("https://localhost"), copied.Replace("; ", ","));
        await AssertRejectedAsync(thief);
        await AssertRejectedAsync(browser);
    }

    [Fact]
    public async Task 登出不影響另一個裝置的工作階段()
    {
        var browser = await lab.SignInAsync();
        var phone = lab.Open();
        await phone.LoginAsync(AdminLab.Password);

        await browser.SendAsync("DELETE", "/api/session", await browser.GetTokenAsync());

        Assert.Equal(HttpStatusCode.OK, (await phone.SendAsync("GET", "/api/probe")).StatusCode);
    }

    [Fact]
    public async Task 從最後一次操作起算閒置三十分鐘後失效()
    {
        var browser = await lab.SignInAsync();
        // 第 10 分鐘的操作要能延長期限；框架預設要過半才展延，會提早登出。
        foreach (var minutes in (int[])[10, 29, 29])
        {
            lab.Time.Advance(TimeSpan.FromMinutes(minutes));
            Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync("GET", "/api/probe")).StatusCode);
        }
        var done = lab.Operations;

        lab.Time.Advance(TimeSpan.FromMinutes(31));

        await AssertRejectedAsync(browser, done);
    }

    [Fact]
    public async Task Cookie只能經HTTPS同站傳送且指令碼讀不到()
    {
        Assert.Null(await lab.StartAsync());
        var browser = lab.Open();
        var issued = await browser.SendAsync("GET", "/api/session");
        var login = await browser.LoginAsync(AdminLab.Password);

        var cookies = issued.Headers.GetValues("Set-Cookie").Concat(login.Headers.GetValues("Set-Cookie")).ToArray();
        Assert.Equal(2, cookies.Length);
        Assert.All(cookies, cookie =>
        {
            Assert.StartsWith("__Host-", cookie);
            Assert.Contains("; secure", cookie);
            Assert.Contains("; httponly", cookie);
            Assert.Contains("; samesite=strict", cookie);
        });
    }

    [Fact]
    public async Task 連續嘗試登入會被限流且限流期間正確密碼也不受理()
    {
        Assert.Null(await lab.StartAsync());
        var browser = lab.Open();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.LoginAsync("wrong password")).StatusCode);

        var limited = await browser.LoginAsync(AdminLab.Password);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        await AssertRejectedAsync(browser);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"password\":null}")]
    [InlineData("not json")]
    public async Task 登入內容不完整時回傳400(string content)
    {
        Assert.Null(await lab.StartAsync());
        var browser = lab.Open();
        browser.Http.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await browser.GetTokenAsync());

        var response = await browser.Http.PostAsync("/api/session", new StringContent(content, System.Text.Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task 日誌不含密碼與工作階段Cookie()
    {
        var browser = await lab.SignInAsync();
        await lab.Open().LoginAsync("wrong password");

        Assert.Contains("/api/session", lab.Log.Text);
        Assert.DoesNotContain(AdminLab.Password, lab.Log.Text);
        Assert.DoesNotContain("wrong password", lab.Log.Text);
        Assert.All(browser.CookieHeader.Split("; "), cookie => Assert.False(lab.Log.Text.Contains(cookie.Split('=', 2)[1]), "日誌出現 Cookie 內容。"));
    }

    /// <summary>讀取與變更都回 401，且沒有執行到操作。</summary>
    private async Task AssertRejectedAsync(Browser browser, int operations = 0)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync("GET", "/api/probe")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync("POST", "/api/probe", await browser.GetTokenAsync())).StatusCode);
        Assert.Equal(operations, lab.Operations);
    }
}
