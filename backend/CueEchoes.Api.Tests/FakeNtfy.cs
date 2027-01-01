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

    /// <summary>收到的變更，格式為「方法 路徑 內容」。</summary>
    public ConcurrentQueue<string> Writes { get; } = [];

    /// <summary>回應方式，預設為正常的 v2.41.0。</summary>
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
        fake.app.Run(async context =>
        {
            fake.Requests.Enqueue((context.Request.Path + context.Request.QueryString, context.Request.Headers.Authorization));
            if (context.Request.Method != "GET")
            {
                context.Items["body"] = await new StreamReader(context.Request.Body).ReadToEndAsync();
                fake.Writes.Enqueue($"{context.Request.Method} {context.Request.Path} {context.Items["body"]}");
            }
            await fake.Respond(context);
        });
        await fake.app.StartAsync();
        return fake;
    }

    /// <summary>依路徑回應實測版本的格式。</summary>
    public static Task RespondNormally(HttpContext context) => context.Response.WriteAsync(context.Request.Path.Value switch
    {
        _ when context.Request.Method != "GET" => """{"success":true}""",
        "/v1/health" => """{"healthy":true,"role":"active"}""",
        "/v1/version" => """{"version":"2.41.0","commit":"87a5e53","date":""}""",
        "/v1/users" => Users,
        "/v1/users/tokens" => "[]",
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

    public ProbeResult Version { get; set; } = Reply(200, """{"version":"2.41.0","commit":"87a5e53","date":""}""");

    public ProbeResult Users { get; set; } = Reply(200, FakeNtfy.Users);

    public int Calls { get; private set; }

    /// <summary>依序查詢過 Token 的帳號。</summary>
    public List<string> TokenQueries { get; } = [];

    /// <summary>建立 Token 時改用的回應，null 時正常回應。</summary>
    public string? CreatedBody { get; set; }

    /// <summary>沒有個別指定的帳號都回傳這份 Token 清單。</summary>
    public ProbeResult Tokens { get; set; } = Reply(200, "[]");

    /// <summary>個別帳號的 Token 查詢結果，用來模擬只有部分帳號失敗。</summary>
    public Dictionary<string, ProbeResult> TokensByUser { get; } = [];

    /// <summary>收到 Token 查詢之後、回應之前發生的事。</summary>
    public Action OnTokenQuery { get; set; } = () => { };

    /// <summary>收到的變更，不含密碼。</summary>
    public List<string> Writes { get; } = [];

    /// <summary>變更的回應。</summary>
    public ProbeResult WriteReply { get; set; } = Reply(200, """{"success":true}""");

    /// <summary>變更是否真的生效，與回應分開指定才能模擬「逾時但其實已完成」。</summary>
    public bool Applies { get; set; } = true;

    /// <summary>收到變更之後、回應之前發生的事。</summary>
    public Action OnWrite { get; set; } = () => { };

    /// <summary>建立有回應的結果。</summary>
    public static ProbeResult Reply(int status, string? body) => new(status, body is null ? null : JsonNode.Parse(body));

    /// <summary>三項都得不到回應。</summary>
    public void Disconnect() => Health = Version = Users = Tokens = new ProbeResult(null, null);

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

    /// <inheritdoc />
    public Task<ProbeResult> CreateUserAsync(string username, string password) => WriteAsync($"create {username}", users =>
        users.Add(new JsonObject { ["username"] = username, ["role"] = "user" }));

    /// <inheritdoc />
    public Task<ProbeResult> ChangePasswordAsync(string username, string password) => WriteAsync($"password {username}", _ => { });

    /// <inheritdoc />
    public Task<ProbeResult> DeleteUserAsync(string username) => WriteAsync($"delete {username}", users => users.Remove(Find(users, username)));

    /// <inheritdoc />
    public Task<ProbeResult> SetAccessAsync(string username, string topic, string permission) => WriteAsync($"set {username} {topic} {permission}", users =>
    {
        var user = Find(users, username);
        user["grants"] = new JsonArray([.. Others(user, topic), new JsonObject { ["topic"] = topic, ["permission"] = permission }]);
    });

    /// <inheritdoc />
    public Task<ProbeResult> RemoveAccessAsync(string username, string topic) => WriteAsync($"remove {username} {topic}", users =>
        Find(users, username)["grants"] = new JsonArray([.. Others(Find(users, username), topic)]));

    /// <inheritdoc />
    public Task<ProbeResult> GetTokensAsync(string username)
    {
        TokenQueries.Add(username);
        OnTokenQuery();
        return Task.FromResult(TokensByUser.GetValueOrDefault(username, Tokens));
    }

    /// <summary>成功時回應含明文，與上游相同。</summary>
    public async Task<ProbeResult> CreateTokenAsync(string username, string label, DateTimeOffset? expires)
    {
        var token = NewToken(label, expires?.ToUnixTimeSeconds() ?? 0);
        token["username"] = username;
        var reply = await WriteAsync($"token {username} {label} {expires?.ToUnixTimeSeconds() ?? 0}", _ =>
            Tokens = Reply(200, new JsonArray([.. Tokens.Body!.AsArray().Select(t => t!.DeepClone()), token.DeepClone()]).ToJsonString()));
        return reply.Status == 200 && reply.Body is JsonObject ? CreatedBody is null ? new ProbeResult(200, token) : Reply(200, CreatedBody) : reply;
    }

    /// <summary>記錄收到的明文，用來確認指定的是正確的一枚。</summary>
    public Task<ProbeResult> RevokeTokenAsync(string username, string token) => WriteAsync($"revoke {username} {token}", _ =>
        Tokens = Reply(200, new JsonArray([.. Tokens.Body!.AsArray().Where(t => (string?)t!["token"] != token).Select(t => t!.DeepClone())]).ToJsonString()));

    /// <summary>格式與上游相同的隨機 Token。</summary>
    public static JsonObject NewToken(string label, long expires = 0) => new()
    {
        ["username"] = "ups", ["token"] = "tk_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 29),
        ["label"] = label, ["expires"] = expires, ["last_access"] = 1766640000,
    };

    /// <summary>尋找一個帳號。</summary>
    private static JsonNode Find(JsonArray users, string username) => users.Single(u => (string?)u!["username"] == username)!;

    /// <summary>該帳號在其他主題的規則。</summary>
    private static IEnumerable<JsonNode?> Others(JsonNode user, string topic) =>
        (user["grants"]?.AsArray() ?? []).Where(g => (string?)g!["topic"] != topic).Select(g => g!.DeepClone());

    /// <summary>記錄變更，並依設定決定是否反映在帳號清單。</summary>
    private Task<ProbeResult> WriteAsync(string description, Action<JsonArray> apply)
    {
        Writes.Add(description);
        if (Applies)
        {
            var users = Users.Body!.DeepClone().AsArray();
            apply(users);
            Users = new ProbeResult(200, users);
        }
        OnWrite();
        return Task.FromResult(WriteReply);
    }
}
