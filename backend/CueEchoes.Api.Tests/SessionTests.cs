using System.Net;

namespace CueEchoes.Api.Tests;

/// <summary>沒有有效工作階段時，受保護的操作一律在執行前被擋下。</summary>
public sealed class SessionTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await lab.DisposeAsync();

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
