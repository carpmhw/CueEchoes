using System.Net.Security;
using System.Text;

namespace CueEchoes.Api.Tests;

/// <summary>管理端與轉送入口都使用真正的連線，確認只由實際的埠決定功能，標頭無法改變。</summary>
public sealed class RelayIsolationTests : IAsyncLifetime
{
    private const string Forged = "X-Forwarded-Port: {0}\r\nX-Forwarded-Host: {1}\r\nX-Forwarded-Proto: https\r\nX-Forwarded-For: 127.0.0.1\r\n";

    private readonly int adminPort = RelayLab.FindFreePort();
    private RelayLab lab = null!;

    /// <summary>管理端以自簽憑證提供 HTTPS，與 compose.https.yaml 相同。</summary>
    public async Task InitializeAsync()
    {
        lab = await RelayLab.CreateAsync(real: true);
        var folder = Path.Combine(Path.GetDirectoryName(lab.Admin.PasswordFile)!, "https");
        lab.Admin.Settings["SelfSignedCertificate:Path"] = $"{folder}/cueechoes.crt";
        lab.Admin.Settings["SelfSignedCertificate:Names"] = "127.0.0.1";
        lab.Admin.Settings["Kestrel:Endpoints:Https:Url"] = $"https://127.0.0.1:{adminPort}";
        lab.Admin.Settings["Kestrel:Endpoints:Https:Certificate:Path"] = $"{folder}/cueechoes.crt";
        lab.Admin.Settings["Kestrel:Endpoints:Https:Certificate:KeyPath"] = $"{folder}/cueechoes.key";
        Assert.Null(await lab.Admin.StartAsync());
    }

    /// <summary>停止後台與替身。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData("/")]
    [InlineData("/index.html")]
    [InlineData("/login")]
    [InlineData("/relay")]
    [InlineData("/api")]
    [InlineData("/api/session")]
    [InlineData("/api/relay/status")]
    [InlineData("/healthz")]
    [InlineData("/metrics")]
    [InlineData("/assets/index.js")]
    [InlineData("/v1/webhooks")]
    [InlineData("/v1/webhooks/cloudflare/")]
    [InlineData("/v1/webhooks/Cloudflare")]
    [InlineData("/v1/webhooks/%63loudflare")]
    [InlineData("/v1/webhooks/x/../cloudflare")]
    [InlineData("//v1/webhooks/cloudflare")]
    public async Task 轉送入口不提供其他功能(string path)
    {
        var forged = string.Format(Forged, adminPort, "ntfy-admin.example.com") + $"Cookie: __Host-cueechoes=x\r\ncf-webhook-auth: {lab.Secret}\r\n";
        foreach (var method in new[] { "GET", "POST" })
        {
            var response = await lab.SendAsync(method, path, forged + "Content-Type: application/json\r\n", Encoding.UTF8.GetBytes(RelayLab.Minimal));

            Assert.Equal(404, response.Status);
            Assert.DoesNotContain("Set-Cookie", response.Headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Location", response.Headers, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CueEchoes", response.Body);
        }
        Assert.Equal(0, lab.Published);
    }

    [Theory]
    [InlineData("GET", "/v1/webhooks/cloudflare")]
    [InlineData("POST", "/v1/webhooks/cloudflare")]
    [InlineData("POST", "/v1/webhooks/cloudflare?x=1")]
    [InlineData("POST", "/v1/webhooks")]
    public async Task 管理端不處理Webhook(string method, string target)
    {
        var forged = string.Format(Forged, lab.Port, "hooks.example.com") + $"cf-webhook-auth: {lab.Secret}\r\nContent-Type: application/json\r\n";
        var response = await SendToAdminAsync(method, target, forged, Encoding.UTF8.GetBytes(RelayLab.Minimal));

        Assert.Equal(404, response.Status);
        Assert.DoesNotContain("<title>", response.Body);
        Assert.DoesNotContain("Set-Cookie", response.Headers, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, lab.Published);
    }

    [Fact]
    public async Task 啟用轉送不改變管理端與健康檢查()
    {
        Assert.Equal(200, (await SendToAdminAsync("GET", "/healthz", "", [])).Status);
        Assert.Equal(401, (await SendToAdminAsync("GET", "/api/accounts", $"cf-webhook-auth: {lab.Secret}\r\n", [])).Status);
        Assert.Contains("<title>CueEchoes</title>", (await SendToAdminAsync("GET", "/", "", [])).Body);
    }

    [Fact]
    public async Task 與管理埠相同時只停用轉送()
    {
        lab.Admin.Settings["Relay:Port"] = $"{adminPort}";

        Assert.Null(await lab.Admin.StartAsync());

        Assert.Contains("Relay:Port", lab.Admin.Log.Text);
        Assert.Equal(200, (await SendToAdminAsync("GET", "/healthz", "", [])).Status);
    }

    /// <summary>以 HTTPS 送到管理端。自簽憑證不是這裡的驗證重點，因此接受。</summary>
    private Task<RawResponse> SendToAdminAsync(string method, string target, string headers, byte[] body) => RawResponse.SendAsync(
        adminPort, $"{method} {target} HTTP/1.1\r\nHost: hooks.example.com\r\nConnection: close\r\n{headers}Content-Length: {body.Length}\r\n\r\n", body,
        async stream =>
        {
            var secure = new SslStream(stream, false, (_, _, _, _) => true);
            await secure.AuthenticateAsClientAsync("127.0.0.1");
            return secure;
        });
}
