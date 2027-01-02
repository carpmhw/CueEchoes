using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

/// <summary>確認後台只接受經由受信代理的 HTTPS，以及部署需要的健康檢查與金鑰目錄。</summary>
public sealed class DeploymentTests : IAsyncLifetime
{
    private const string Proxy = "10.1.0.5";

    private readonly AdminLab lab = new();

    /// <summary>由各測試自行啟動，才能先調整設定。</summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData(null, "10.1.0.5", "https", 400)]
    [InlineData("10.1.0.5/32", "10.1.0.5", "https", 200)]
    [InlineData("10.1.0.5/32", "::ffff:10.1.0.5", "https", 200)]
    [InlineData("10.1.0.5/32", "10.1.0.5", "http", 400)]
    [InlineData("10.1.0.5/32", "10.1.0.5", null, 400)]
    [InlineData("10.1.0.5/32", "10.1.0.6", "https", 400)]
    [InlineData("10.1.0.5/32", "127.0.0.1", "https", 400)]
    public async Task 只有受信代理轉送的HTTPS可以使用(string? trusted, string source, string? scheme, int expected)
    {
        if (trusted is not null)
            lab.Settings["Proxy:TrustedSources:0"] = trusted;
        Assert.Null(await lab.StartAsync());

        foreach (var path in new[] { "/api/session", "/", "/login" })
        {
            var response = await SendAsync("GET", path, source, "192.168.1.20", scheme);
            Assert.Equal(expected, response.Response.StatusCode);
            if (expected == 400)
            {
                Assert.Equal(0, response.Response.Headers.SetCookie.Count);
                Assert.Equal("https-required", (string?)JsonNode.Parse(await ReadAsync(response))!["code"]);
            }
        }
    }

    [Fact]
    public async Task 登入限流依代理回報的來源分開計算()
    {
        lab.Settings["Proxy:TrustedSources:0"] = $"{Proxy}/32";
        Assert.Null(await lab.StartAsync());

        for (var i = 0; i < 5; i++)
            Assert.Equal(401, await LoginAsync("192.168.1.20", "wrong password"));
        Assert.Equal(429, await LoginAsync("192.168.1.20", AdminLab.Password));
        // 用戶端自己填的來源排在前面，只採用代理加上的最後一個。
        Assert.Equal(429, await LoginAsync("192.168.1.99, 192.168.1.20", AdminLab.Password));
        Assert.Equal(204, await LoginAsync("192.168.1.21", AdminLab.Password));
    }

    [Fact]
    public async Task 格式錯誤的請求不會把標頭寫進日誌()
    {
        // 測試伺服器不解析原始位元組，必須使用真正的連線。
        await using var real = new AdminLab { RealServer = true };
        real.Settings["Kestrel:Endpoints:Http:Url"] = "http://127.0.0.1:0";
        Assert.Null(await real.StartAsync());
        using var client = new TcpClient();
        var address = real.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        await client.ConnectAsync(IPAddress.Loopback, new Uri(address).Port);

        // 名稱與冒號之間有空白時，錯誤訊息會附上整行標頭；其他錯誤不一定會。
        await client.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: x\r\nCookie : zqmarker-cookie\r\n\r\n"u8.ToArray());

        Assert.StartsWith("HTTP/1.1 400", await new StreamReader(client.GetStream()).ReadToEndAsync());
        Assert.DoesNotContain("zqmarker", real.Log.Text);
    }

    [Fact]
    public async Task 偽造主機與轉送埠不能繞過來源限制()
    {
        lab.Settings["Access:AllowedSources"] = "private";
        Assert.Null(await lab.StartAsync());

        foreach (var path in new[] { "/", "/api/session", "/healthz" })
        {
            var response = await lab.SendRawAsync(context =>
            {
                Prepare(context, "GET", path, "203.0.113.9", "192.168.1.20", "https");
                context.Request.Host = new HostString("hooks.example.com");
                context.Request.Headers["X-Forwarded-Host"] = "hooks.example.com";
                context.Request.Headers["X-Forwarded-Port"] = "8088";
            });
            Assert.Equal(403, response.Response.StatusCode);
            Assert.Equal(0, response.Response.Headers.SetCookie.Count);
        }
    }

    [Theory]
    [InlineData("nginx")]
    [InlineData("0.0.0.0/0")]
    [InlineData("203.0.113.5/32")]
    public async Task 受信代理不是內網範圍時拒絕啟動(string trusted)
    {
        lab.Settings["Proxy:TrustedSources:0"] = trusted;

        Assert.Contains("Proxy:TrustedSources", (await Assert.ThrowsAsync<InvalidOperationException>(lab.StartAsync)).Message);
    }

    [Fact]
    public async Task 健康檢查不需要HTTPS且資料庫無法使用時失敗()
    {
        Assert.Null(await lab.StartAsync());
        Assert.Equal(200, (await SendAsync("GET", "/healthz", "127.0.0.1", null, null)).Response.StatusCode);

        lab.ExecuteSql("DROP TABLE AspNetUsers");

        var failed = await SendAsync("GET", "/healthz", "127.0.0.1", null, null);
        Assert.Equal(503, failed.Response.StatusCode);
        Assert.Equal("", await ReadAsync(failed));
    }

    [Fact]
    public async Task 金鑰存放在指定目錄且重新啟動後沿用()
    {
        var keys = Path.Combine(Path.GetDirectoryName(lab.PasswordFile)!, "keys");
        lab.Settings["DataProtection:Path"] = keys;
        Assert.Null(await lab.StartAsync());
        var before = lab.Open();
        var token = await before.GetTokenAsync();
        var key = Assert.Single(Directory.GetFiles(keys));

        Assert.Null(await lab.StartAsync());

        // 以重新啟動前的 Cookie 與權杖登入。
        var after = lab.Open();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/session")
        {
            Content = System.Net.Http.Json.JsonContent.Create(new { password = AdminLab.Password }),
            Headers = { { "X-CSRF-TOKEN", token }, { "Cookie", before.CookieHeader } },
        };
        Assert.Equal(HttpStatusCode.NoContent, (await after.Http.SendAsync(request)).StatusCode);
        Assert.Equal(key, Assert.Single(Directory.GetFiles(keys)));
    }

    /// <summary>經由代理登入，傳回狀態碼。</summary>
    private async Task<int> LoginAsync(string client, string password)
    {
        var session = await SendAsync("GET", "/api/session", Proxy, client, "https");
        var token = (string)JsonNode.Parse(await ReadAsync(session))!["antiforgeryToken"]!;
        var cookie = session.Response.Headers.SetCookie.Single()!.Split(';')[0];
        return (await lab.SendRawAsync(context =>
        {
            Prepare(context, "POST", "/api/session", Proxy, client, "https");
            context.Request.Headers.Cookie = cookie;
            context.Request.Headers["X-CSRF-TOKEN"] = token;
            context.Request.ContentType = "application/json";
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
            context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(new JsonObject { ["password"] = password }.ToJsonString()));
        })).Response.StatusCode;
    }

    /// <summary>以指定的連線來源與轉送標頭送出請求。</summary>
    private Task<HttpContext> SendAsync(string method, string path, string source, string? client, string? scheme) =>
        lab.SendRawAsync(context => Prepare(context, method, path, source, client, scheme));

    /// <summary>後台看到的一律是 HTTP，與容器內相同。</summary>
    private static void Prepare(HttpContext context, string method, string path, string source, string? client, string? scheme)
    {
        context.Connection.RemoteIpAddress = IPAddress.Parse(source);
        (context.Request.Method, context.Request.Path, context.Request.Scheme, context.Request.Host) = (method, path, "http", new HostString("ntfy-admin.example.com"));
        if (client is not null)
            context.Request.Headers["X-Forwarded-For"] = client;
        if (scheme is not null)
            context.Request.Headers["X-Forwarded-Proto"] = scheme;
    }

    /// <summary>測試伺服器直接送出時預設標示為沒有內容，端點就不會讀取。</summary>
    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    /// <summary>讀取回應內容。</summary>
    private static async Task<string> ReadAsync(HttpContext context) => await new StreamReader(context.Response.Body).ReadToEndAsync();
}
