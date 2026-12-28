using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using CueEchoes.Api.Monitoring;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

/// <summary>沒有密碼檔時，只有看得到啟動日誌的人能成為管理員，而且只有一次機會。</summary>
public sealed class AdminSetupTests : IAsyncLifetime
{
    private const string Path = "/api/session/setup";
    private const string Chosen = "  chosen first phrase  ";
    private readonly AdminLab lab = new();

    public Task InitializeAsync()
    {
        File.Delete(lab.PasswordFile);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 以設定碼建立管理員後直接登入且重啟後可用()
    {
        var code = await StartAsync();
        var browser = lab.Open();
        Assert.True(await SetupRequiredAsync(browser));

        var response = await SetUpAsync(browser, code, Chosen);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.Http.GetAsync("/api/probe")).StatusCode);
        Assert.False(await SetupRequiredAsync(browser));
        Assert.Equal(lab.Time.GetUtcNow().ToUnixTimeMilliseconds(), lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers"));
        Assert.Equal(1L, lab.Scalar("""
            SELECT count(*) FROM AuditEntries WHERE Action='admin.setup' AND Actor='admin' AND Username='admin'
              AND Outcome='Succeeded' AND CompletedAt IS NOT NULL
            """));

        Assert.Null(await lab.StartAsync());
        Assert.False(await SetupRequiredAsync(lab.Open()));
        Assert.Equal(HttpStatusCode.NoContent, (await lab.Open().LoginAsync(Chosen)).StatusCode);
    }

    [Fact]
    public async Task 設定碼只出現在啟動日誌且各處都沒有密碼()
    {
        var code = await StartAsync();
        var browser = lab.Open();
        var text = await (await SetUpAsync(browser, "WRNG-WRNG-WRNG", Chosen)).Content.ReadAsStringAsync();
        text += await (await SetUpAsync(browser, code, Chosen)).Content.ReadAsStringAsync();
        text += await browser.Http.GetStringAsync("/api/session") + await browser.Http.GetStringAsync("/api/audit");
        var metrics = new StringBuilder();
        lab.Services.GetRequiredService<RequestMetrics>().WriteTo(metrics);
        text += metrics.ToString() + lab.ReadDatabase();

        Assert.Single(lab.SetupCodes);
        Assert.Contains(Path, lab.Log.Text);
        Assert.DoesNotContain(code.Replace("-", ""), lab.Log.Text);
        Assert.DoesNotContain(Chosen.Trim(), lab.Log.Text);
        foreach (var secret in new[] { code, code.Replace("-", ""), Chosen.Trim() })
            Assert.False(text.Contains(secret), "回應、指標或資料庫含機密");
    }

    [Theory]
    [InlineData("lower")]
    [InlineData("plain")]
    [InlineData("spaced")]
    public async Task 設定碼不計較大小寫空白與連字號(string style)
    {
        var code = await StartAsync();
        var entered = style switch
        {
            "lower" => code.ToLowerInvariant(),
            "plain" => code.Replace("-", ""),
            _ => $"  {code.Replace('-', ' ')}\t",
        };

        Assert.Equal(HttpStatusCode.NoContent, (await SetUpAsync(lab.Open(), entered, Chosen)).StatusCode);
    }

    [Theory]
    [InlineData("AAAA-AAAA-AAAA", Chosen, "invalid-setup-code")]
    [InlineData("", Chosen, "invalid-setup-code")]
    [InlineData(null, "12345678901", "invalid-new-password")]
    [InlineData(null, "123456789012\n", "invalid-new-password")]
    [InlineData(null, "            ", "invalid-new-password")]
    public async Task 欄位錯誤時不建立帳號且設定碼仍可使用(string? entered, string password, string expected)
    {
        var code = await StartAsync();
        var browser = lab.Open();

        var response = await SetUpAsync(browser, entered ?? code, password);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(expected, await CodeAsync(response));
        await AssertNothingSavedAsync(browser);
        Assert.Equal(HttpStatusCode.NoContent, (await SetUpAsync(browser, code, Chosen)).StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"code\":null,\"password\":\"long enough phrase\"}")]
    [InlineData("{\"code\":\"a\",\"password\":\"long enough phrase\",\"username\":\"other\"}")]
    public async Task 內容不完整或含未知欄位時回傳400(string content)
    {
        await StartAsync();
        var browser = lab.Open();
        browser.Http.DefaultRequestHeaders.Add("X-CSRF-TOKEN", await browser.GetTokenAsync());

        var response = await browser.Http.PostAsync(Path, new StringContent(content, Encoding.UTF8, "application/json"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await AssertNothingSavedAsync(browser);
    }

    [Fact]
    public async Task 完成後再次提交不會改動密碼()
    {
        var code = await StartAsync();
        await SetUpAsync(lab.Open(), code, Chosen);

        var again = await SetUpAsync(lab.Open(), code, "another long phrase");

        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("setup-completed", await CodeAsync(again));
        Assert.Equal(HttpStatusCode.NoContent, (await lab.Open().LoginAsync(Chosen)).StatusCode);
    }

    [Fact]
    public async Task 以密碼檔建立管理員時不提供首次設定()
    {
        await File.WriteAllTextAsync(lab.PasswordFile, AdminLab.Password);
        Assert.Null(await lab.StartAsync());

        Assert.False(await SetupRequiredAsync(lab.Open()));
        Assert.Equal(HttpStatusCode.Conflict, (await SetUpAsync(lab.Open(), "AAAA-AAAA-AAAA", Chosen)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await lab.Open().LoginAsync(AdminLab.Password)).StatusCode);
    }

    [Fact]
    public async Task 同時提交時只有一個成功()
    {
        var code = await StartAsync();
        string[] passwords = ["first long phrase", "second long phrase"];
        var browsers = passwords.Select(_ => lab.Open()).ToArray();
        var tokens = await Task.WhenAll(browsers.Select(browser => browser.GetTokenAsync()));

        var responses = await Task.WhenAll(passwords.Select((password, i) => browsers[i].SendAsync("POST", Path, tokens[i], new { code, password })));

        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], responses.Select(r => r.StatusCode).Order());
        for (var i = 0; i < passwords.Length; i++)
            Assert.Equal(responses[i].IsSuccessStatusCode ? HttpStatusCode.NoContent : HttpStatusCode.Unauthorized,
                (await lab.Open().LoginAsync(passwords[i])).StatusCode);
        Assert.Equal(1L, lab.Scalar("SELECT count(*) FROM AuditEntries"));
    }

    [Fact]
    public async Task 第六次嘗試遭限流且不占用登入次數()
    {
        var code = await StartAsync();
        var browser = lab.Open();
        for (var i = 0; i < 5; i++)
            Assert.Equal(HttpStatusCode.BadRequest, (await SetUpAsync(browser, "AAAA-AAAA-AAAA", Chosen)).StatusCode);

        var limited = await SetUpAsync(browser, code, Chosen);

        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        await AssertNothingSavedAsync(browser);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.LoginAsync(Chosen)).StatusCode);
    }

    [Fact]
    public async Task 缺少防偽權杖或來源不符時拒絕()
    {
        lab.Settings["Access:AllowedSources"] = "private";
        var code = await StartAsync();
        // 不附防偽權杖，只改變連線來源，才能分辨是哪一道檢查拒絕。
        async Task<int> PostAsync(string source) => (await lab.SendRawAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse(source);
            (context.Request.Method, context.Request.Path, context.Request.Scheme) = ("POST", Path, "https");
            context.Request.ContentType = "application/json";
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(new JsonObject { ["code"] = code, ["password"] = Chosen }.ToJsonString()));
        })).Response.StatusCode;

        Assert.Equal(403, await PostAsync("8.8.8.8"));
        Assert.Equal(400, await PostAsync("192.168.1.20"));
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM AspNetUsers"));
    }

    [Fact]
    public async Task 尚未設定時登入說明原因且受保護的操作回傳401()
    {
        await StartAsync();
        var browser = lab.Open();

        var login = await browser.LoginAsync(Chosen);

        Assert.Equal(HttpStatusCode.Conflict, login.StatusCode);
        Assert.Equal("setup-required", await CodeAsync(login));
        await AssertNothingSavedAsync(browser);
    }

    [Theory]
    [InlineData("AspNetUsers")]
    [InlineData("AuditEntries")]
    public async Task 無法保存時全部回滾且可用原設定碼重試(string table)
    {
        var code = await StartAsync();
        var browser = lab.Open();
        lab.ExecuteSql($"CREATE TRIGGER deny BEFORE INSERT ON {table} BEGIN SELECT RAISE(ABORT,'deny'); END");

        var response = await SetUpAsync(browser, code, Chosen);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("storage-failed", await CodeAsync(response));
        await AssertNothingSavedAsync(browser);
        lab.ExecuteSql("DROP TRIGGER deny");
        Assert.Equal(HttpStatusCode.NoContent, (await SetUpAsync(browser, code, Chosen)).StatusCode);
        Assert.Equal(1L, lab.Scalar("SELECT count(*) FROM AspNetUsers"));
    }

    /// <summary>啟動並從日誌取得設定碼，與使用者的做法相同。</summary>
    private async Task<string> StartAsync()
    {
        Assert.Null(await lab.StartAsync());
        return Assert.Single(lab.SetupCodes);
    }

    /// <summary>依前端的流程先取得防偽權杖再送出。</summary>
    private static async Task<HttpResponseMessage> SetUpAsync(Browser browser, string code, string password) =>
        await browser.SendAsync("POST", Path, await browser.GetTokenAsync(), new { code, password });

    /// <summary>前端據此決定顯示首次設定頁或登入頁。</summary>
    private static async Task<bool> SetupRequiredAsync(Browser browser) =>
        (bool)(await browser.Http.GetFromJsonAsync<JsonNode>("/api/session"))!["setupRequired"]!;

    /// <summary>前端用來判斷原因的錯誤碼。</summary>
    private static async Task<string?> CodeAsync(HttpResponseMessage response) =>
        (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["code"];

    /// <summary>沒有帳號、沒有操作紀錄，也沒有登入。</summary>
    private async Task AssertNothingSavedAsync(Browser browser)
    {
        Assert.Equal(0L, lab.Scalar("SELECT (SELECT count(*) FROM AspNetUsers) + (SELECT count(*) FROM AuditEntries)"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.Http.GetAsync("/api/probe")).StatusCode);
    }
}
