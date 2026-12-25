using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CueEchoes.Api.Tests;

/// <summary>真正監聽回環埠的假 ntfy，用來驗證重新導向、TLS 與逾時這類只有實際連線才會發生的情況。</summary>
public sealed class FakeNtfy : IAsyncDisposable
{
    public const string Users = """
        [{"username":"boss","role":"admin"},
         {"username":"nas","role":"user","provisioned":true,"grants":[{"topic":"nas_*","permission":"write-only","provisioned":true},{"topic":"todo","permission":"read-write"}]},
         {"username":"*","role":"anonymous","default_access":"deny-all","grants":[{"topic":"up*","permission":"write-only"}]}]
        """;

    private readonly WebApplication app;

    /// <summary>只能經 StartAsync 建立，確保取得的位址已經可以連線。</summary>
    private FakeNtfy(WebApplication app) => this.app = app;

    /// <summary>收到的請求路徑與 Authorization 標頭。</summary>
    public ConcurrentQueue<(string Path, string? Authorization)> Requests { get; } = [];

    /// <summary>回應方式，預設為正常的 v2.39.0。</summary>
    public Func<HttpContext, Task> Respond { get; set; } = RespondNormally;

    public string Url => app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();

    /// <summary>啟動假服務；secure 時使用沒有受信任簽發者的憑證。</summary>
    public static async Task<FakeNtfy> StartAsync(bool secure = false)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrelHttpsConfiguration().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
        {
            if (secure)
                listen.UseHttps(SelfSigned());
        }));
        var fake = new FakeNtfy(builder.Build());
        fake.app.Run(context =>
        {
            fake.Requests.Enqueue((context.Request.Path, context.Request.Headers.Authorization));
            return fake.Respond(context);
        });
        await fake.app.StartAsync();
        return fake;
    }

    /// <summary>依路徑回應實測版本的格式。</summary>
    public static Task RespondNormally(HttpContext context) => context.Response.WriteAsync(context.Request.Path.Value switch
    {
        "/v1/health" => """{"healthy":true,"role":"active"}""",
        "/v1/version" => """{"version":"2.39.0","commit":"052c966","date":""}""",
        "/v1/users" => Users,
        _ => throw new InvalidOperationException("後台呼叫了預期外的路徑。"),
    });

    /// <summary>停止監聽。</summary>
    public async ValueTask DisposeAsync() => await app.DisposeAsync();

    /// <summary>臨時的自簽憑證，不寫入磁碟。</summary>
    private static X509Certificate2 SelfSigned()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
    }
}

/// <summary>直接指定各項探測結果的替身，用來驗證降級與舊資料。</summary>
public sealed class StubNtfyClient : INtfyAdminClient
{
    public ProbeResult Health { get; set; } = Reply(200, """{"healthy":true}""");

    public ProbeResult Version { get; set; } = Reply(200, """{"version":"2.39.0","commit":"052c966","date":""}""");

    public ProbeResult Users { get; set; } = Reply(200, FakeNtfy.Users);

    public int Calls { get; private set; }

    /// <summary>建立有回應的結果。</summary>
    public static ProbeResult Reply(int status, string? body) => new(status, body is null ? null : JsonNode.Parse(body));

    /// <summary>三項都得不到回應。</summary>
    public void Disconnect() => Health = Version = Users = new ProbeResult(null, null);

    /// <inheritdoc />
    public Task<ProbeResult> GetHealthAsync() => Task.FromResult(Health);

    /// <inheritdoc />
    public Task<ProbeResult> GetVersionAsync() => Task.FromResult(Version);

    /// <summary>每次觀測固定查詢一次帳號，因此以它計算觀測次數。</summary>
    public Task<ProbeResult> GetUsersAsync()
    {
        Calls++;
        return Task.FromResult(Users);
    }
}
