using System.Net;
using CueEchoes.Api.Ntfy;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;

namespace CueEchoes.Api.Tests;

/// <summary>以實際連線確認管理 Token 只送往部署指定的 ntfy，並能分辨各種連線失敗。</summary>
public sealed class UpstreamIsolationTests : IDisposable
{
    private const string Token = "tk_abcdefghijklmnopqrstuvwxyz012";

    private readonly string tokenFile = Path.GetTempFileName();
    private readonly FakeTimeProvider time = new();

    /// <summary>準備格式正確的 Token 檔，結尾換行與多數編輯器相同。</summary>
    public UpstreamIsolationTests() => File.WriteAllText(tokenFile, Token + "\n");

    /// <summary>刪除 Token 檔。</summary>
    public void Dispose() => File.Delete(tokenFile);

    [Fact]
    public async Task 只有管理查詢附上Token()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = Connect(ntfy.Url);

        Assert.Equal(200, (await client.GetHealthAsync()).Status);
        Assert.Equal(200, (await client.GetVersionAsync()).Status);
        Assert.Equal(200, (await client.GetUsersAsync()).Status);

        Assert.Equal([("/v1/health", null), ("/v1/version", $"Bearer {Token}"), ("/v1/users", $"Bearer {Token}")], ntfy.Requests);
    }

    [Fact]
    public async Task 查詢Token時帳號名稱會跳脫()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = Connect(ntfy.Url);

        await client.GetTokensAsync("a+b@home");

        // 網址中的 + 會被當成空白，沒有跳脫就會查到別的帳號。
        Assert.Equal("/v1/users/tokens?username=a%2Bb%40home", Assert.Single(ntfy.Requests).Path);
    }

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task 上游重新導向時終止且不連到新位置(int status)
    {
        await using var elsewhere = await FakeNtfy.StartAsync();
        await using var ntfy = await FakeNtfy.StartAsync();
        ntfy.Respond = context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.Location = elsewhere.Url + context.Request.Path;
            return Task.CompletedTask;
        };
        using var client = Connect(ntfy.Url);

        Assert.Equal(ReadState.Redirected, Judge("users.list", await client.GetUsersAsync()));
        Assert.Equal(ReadState.Redirected, Judge("health.read", await client.GetHealthAsync()));

        Assert.Empty(elsewhere.Requests);
    }

    [Fact]
    public async Task 主機設定了代理時仍直接連線()
    {
        await using var proxy = await FakeNtfy.StartAsync();
        await using var ntfy = await FakeNtfy.StartAsync();
        HttpClient.DefaultProxy = new WebProxy(proxy.Url);
        using var client = Connect(ntfy.Url);

        Assert.Equal(ReadState.Ok, Judge("users.list", await client.GetUsersAsync()));

        Assert.Empty(proxy.Requests);
    }

    [Fact]
    public async Task TLS憑證不受信任時不送出任何請求()
    {
        await using var ntfy = await FakeNtfy.StartAsync(secure: true);
        using var client = Connect(ntfy.Url);

        Assert.Equal(ReadState.InsecureConnection, Judge("users.list", await client.GetUsersAsync()));

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 上游沒有回應時五秒後放棄()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        // 標頭先到、內容遲遲不來，也必須計入同一個時限。
        ntfy.Respond = async context =>
        {
            await context.Response.WriteAsync("[");
            await context.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        };
        using var client = Connect(ntfy.Url);
        var started = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(ReadState.Timeout, Judge("users.list", await client.GetUsersAsync()));

        Assert.InRange(started.Elapsed.TotalSeconds, 4.5, 8);
    }

    [Fact]
    public async Task 連不上時與逾時分開說明()
    {
        var ntfy = await FakeNtfy.StartAsync();
        var url = ntfy.Url;
        await ntfy.DisposeAsync();
        using var client = Connect(url);

        Assert.Equal(ReadState.Unreachable, Judge("health.read", await client.GetHealthAsync()));
    }

    [Theory]
    [InlineData(401)]
    [InlineData(429)]
    public async Task 被拒絕的Token每分鐘最多再試一次_更換後立即使用(int status)
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        ntfy.Respond = context =>
        {
            context.Response.StatusCode = context.Request.Headers.Authorization == $"Bearer {Token}" ? status : 200;
            return context.Response.WriteAsync("[]");
        };
        using var client = Connect(ntfy.Url);

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(status, (await client.GetUsersAsync()).Status);
            Assert.Equal(status, (await client.GetVersionAsync()).Status);
        }
        Assert.Single(ntfy.Requests);

        time.Advance(TimeSpan.FromSeconds(61));
        await client.GetUsersAsync();
        await client.GetVersionAsync();
        Assert.Equal(2, ntfy.Requests.Count);

        File.WriteAllText(tokenFile, "tk_replacement_abcdefghijklmnopq");
        Assert.Equal(200, (await client.GetUsersAsync()).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("my-admin-password")]
    [InlineData("tk_first\ntk_second")]
    [InlineData("tk_tooshort")]
    public async Task Token檔內容不正確時不送出(string content)
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        File.WriteAllText(tokenFile, content);
        using var client = Connect(ntfy.Url);

        Assert.Equal(ReadState.MissingToken, Judge("users.list", await client.GetUsersAsync()));

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 沒有Token檔時仍可檢查健康()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        File.Delete(tokenFile);
        using var client = Connect(ntfy.Url);

        Assert.Equal(ReadState.MissingToken, Judge("users.list", await client.GetUsersAsync()));
        Assert.Equal(ReadState.Ok, Judge("health.read", await client.GetHealthAsync()));
    }

    [Fact]
    public async Task 回應不是JSON時視為格式錯誤()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        ntfy.Respond = context => context.Response.WriteAsync("<html>sign in</html>");
        using var client = Connect(ntfy.Url);

        Assert.Equal(ReadState.Malformed, Judge("users.list", await client.GetUsersAsync()));
    }

    [Theory]
    [InlineData(200, "text/html; charset=utf8", ReadState.Malformed)]
    [InlineData(502, "text/html; charset=big5", ReadState.UpstreamError)]
    public async Task 代理回傳無法辨識的字元集時仍能分類(int status, string contentType, ReadState expected)
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        ntfy.Respond = context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.ContentType = contentType;
            return context.Response.Body.WriteAsync(new byte[] { 0x3c, 0xa4, 0xa4 }).AsTask();
        };
        using var client = Connect(ntfy.Url);

        Assert.Equal(expected, Judge("users.list", await client.GetUsersAsync()));
    }

    [Fact]
    public async Task 沒有指定Token檔時視為缺少Token()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = new NtfyAdminClient(new ConfigurationBuilder().AddInMemoryCollection(
            new Dictionary<string, string?> { ["Ntfy:Url"] = ntfy.Url, ["Ntfy:TokenFile"] = "" }).Build(), time);

        Assert.Equal(ReadState.MissingToken, Judge("users.list", await client.GetUsersAsync()));
    }

    [Theory]
    [InlineData("ntfy:80")]
    [InlineData("ftp://ntfy")]
    [InlineData("https://admin:hunter2@ntfy")]
    [InlineData("https://ntfy/v1/users")]
    [InlineData("https://ntfy/?auth=hunter2")]
    [InlineData("https://ntfy/#x")]
    public async Task 位址不明確時拒絕啟動且不顯示原值(string url)
    {
        await using var lab = new AdminLab { Settings = { ["Ntfy:Url"] = url } };

        var problem = await lab.StartAsync();

        Assert.Contains("Ntfy:Url", problem);
        Assert.DoesNotContain("hunter2", problem);
    }

    [Fact]
    public async Task 每項變更只送往固定路徑且各送一次()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = Connect(ntfy.Url);

        await client.CreateUserAsync("ups", "new-password");
        await client.ChangePasswordAsync("ups", "new-password");
        await client.SetAccessAsync("ups", "todo", "read-only");
        await client.RemoveAccessAsync("ups", "todo");
        await client.DeleteUserAsync("ups");
        await client.CreateTokenAsync("ups", "nas", null);
        await client.CreateTokenAsync("ups", "nas", DateTimeOffset.FromUnixTimeSeconds(1800000000));
        await client.RevokeTokenAsync("ups", "tk_x");

        Assert.Equal(
            [
                """POST /v1/users {"username":"ups","password":"new-password"}""",
                """PUT /v1/users {"username":"ups","password":"new-password"}""",
                """PUT /v1/users/access {"username":"ups","topic":"todo","permission":"read-only"}""",
                """DELETE /v1/users/access {"username":"ups","topic":"todo"}""",
                """DELETE /v1/users {"username":"ups"}""",
                """POST /v1/users/tokens {"username":"ups","label":"nas","expires":0}""",
                """POST /v1/users/tokens {"username":"ups","label":"nas","expires":1800000000}""",
                """DELETE /v1/users/tokens {"username":"ups","token":"tk_x"}""",
            ],
            ntfy.Writes);
        Assert.All(ntfy.Requests, r => Assert.Equal($"Bearer {Token}", r.Authorization));
    }

    [Fact]
    public async Task 移除規則時主題空白不會送出()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = Connect(ntfy.Url);

        await Assert.ThrowsAsync<ArgumentException>(() => client.RemoveAccessAsync("ups", ""));

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 連線中途中斷時不會自動重送變更()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = Connect(ntfy.Url);
        ntfy.Respond = context => { context.Abort(); return Task.CompletedTask; };

        // .NET 只會重送沒有內容的請求，因此逐項確認每種變更都帶有內容。
        foreach (var send in new Func<Task<ProbeResult>>[]
        {
            () => client.CreateUserAsync("ups", "new-password"), () => client.ChangePasswordAsync("ups", "new-password"), () => client.DeleteUserAsync("ups"),
            () => client.SetAccessAsync("ups", "todo", "read-only"), () => client.RemoveAccessAsync("ups", "todo"),
            () => client.CreateTokenAsync("ups", "nas", null), () => client.RevokeTokenAsync("ups", "tk_x"),
        })
            Assert.Equal(ReadState.Interrupted, Judge("users.delete", await send()));

        Assert.Equal(7, ntfy.Writes.Count);
    }

    [Fact]
    public async Task 變更被拒絕不代表Token失效()
    {
        await using var ntfy = await FakeNtfy.StartAsync();
        using var client = Connect(ntfy.Url);
        ntfy.Respond = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        await client.DeleteUserAsync("boss");
        ntfy.Respond = FakeNtfy.RespondNormally;

        Assert.Equal(200, (await client.GetUsersAsync()).Status);
    }

    /// <summary>以指定位址建立用戶端。</summary>
    private NtfyAdminClient Connect(string url) => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Ntfy:Url"] = url, ["Ntfy:TokenFile"] = tokenFile }).Build(), time);

    /// <summary>依能力清單判定，與後台使用的規則相同。</summary>
    private static ReadState Judge(string operation, ProbeResult probe) => CapabilityEvaluator.Judge(CapabilityManifest.Load()[operation], probe).State;
}
