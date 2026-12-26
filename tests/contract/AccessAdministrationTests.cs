using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CueEchoes.Api;
using CueEchoes.ContractTests.Lab;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>執行完整的後台並連到隔離的 ntfy，從後台操作，再以帳號本身的身分確認實際權限。</summary>
[Trait("Category", "Lab")]
public sealed class AccessAdministrationTests : IAsyncLifetime
{
    private readonly string directory = Directory.CreateTempSubdirectory("cueechoes-contract-").FullName;
    private readonly CapturedLog log = new();
    private NtfyLab lab = null!;
    private WebApplication app = null!;
    private HttpClient browser = null!;

    /// <summary>啟動隔離的 ntfy 與後台並登入。Cookie 限定 HTTPS，因此使用臨時自簽憑證。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        var password = lab.NewPassword();
        File.WriteAllText(Path.Combine(directory, "password"), password);
        File.WriteAllText(Path.Combine(directory, "token"), await lab.AddTokenByCliAsync(NtfyLab.AdminName, "cueechoes"));
        var builder = AdminHost.CreateBuilder([
            $"--Database:Path={Path.Combine(directory, "data", "admin.db")}", $"--Admin:PasswordFile={Path.Combine(directory, "password")}",
            $"--Ntfy:Url={lab.Origin}", $"--Ntfy:TokenFile={Path.Combine(directory, "token")}",
            "--Writes:CreateUser=true", "--Writes:ResetPassword=true", "--Writes:DeleteUser=true", "--Writes:SetAccess=true", "--Writes:RemoveAccess=true",
            "--Writes:CreateToken=true", "--Writes:RevokeToken=true"]);
        builder.Logging.ClearProviders().AddProvider(log).AddFilter<CapturedLog>(null, LogLevel.Trace);
        using var key = RSA.Create(2048);
        var certificate = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        app = AdminHost.Build(builder);
        Assert.Null(await app.InitializeAsync());
        await app.StartAsync();

        browser = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
        {
            BaseAddress = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
        };
        await RefreshTokenAsync();
        (await browser.PostAsJsonAsync("/api/session", new { password })).EnsureSuccessStatusCode();
        await RefreshTokenAsync();
    }

    /// <summary>停止後台，刪除暫存資料與隔離環境。</summary>
    public async Task DisposeAsync()
    {
        browser.Dispose();
        await app.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 建立帳號並授予唯寫後移除_收發權限隨之改變()
    {
        const string name = "grafana-test";
        const string topic = "lab-alerts";
        var (password, replacement) = (lab.NewPassword(), lab.NewPassword());
        var client = lab.Login(name, password);

        await ExpectAsync("succeeded", "POST", "/api/users", new { username = name, password });
        Assert.Equal("403/40301", (await PublishAsync(client, topic)).Result);

        await ExpectAsync("succeeded", "PUT", "/api/acl", new { username = name, topic, permission = "write-only", version = await GetVersionAsync(name) });
        Assert.Equal("200", (await PublishAsync(client, topic)).Result);
        Assert.Equal("403/40301", (await SendAsync(client, "GET", $"/{topic}/json?poll=1")).Result);

        await ExpectAsync("succeeded", "DELETE", "/api/acl", new { username = name, topic, version = await GetVersionAsync(name) });
        Assert.Equal("403/40301", (await PublishAsync(client, topic)).Result);

        await ExpectAsync("succeeded", "POST", $"/api/users/{name}/password", new { password = replacement, version = await GetVersionAsync(name) });
        Assert.Equal("401/40101", (await SendAsync(client, "GET", "/v1/account")).Result);
        Assert.Equal("200", (await SendAsync(lab.Login(name, replacement), "GET", "/v1/account")).Result);

        await ExpectAsync("succeeded", "DELETE", $"/api/users/{name}", new { confirmation = name, version = await GetVersionAsync(name) });
        Assert.Equal("401/40101", (await SendAsync(lab.Login(name, replacement), "GET", "/v1/account")).Result);

        var audit = (await browser.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]!.AsArray();
        Assert.Equal(["users.delete", "users.password", "acl.remove", "acl.set", "users.create"], audit.Select(e => (string)e!["action"]!));
        Assert.All(audit, e => Assert.Equal("succeeded", (string?)e!["outcome"]));
        await lab.SaveReportAsync("access.jsonl");
    }

    [Fact]
    public async Task 受保護的項目與他人已變更的規則都不會改動()
    {
        var before = await ReadUsersAsync();
        await ExpectAsync("protected", "DELETE", $"/api/users/{NtfyLab.AdminName}", new { confirmation = NtfyLab.AdminName, version = await GetVersionAsync(NtfyLab.AdminName) });
        await ExpectAsync("protected", "DELETE", "/api/acl", new { username = NtfyLab.ManagedName, topic = NtfyLab.ManagedTopic, version = await GetVersionAsync(NtfyLab.ManagedName) });
        Assert.Equal(before, await ReadUsersAsync());

        var seen = await GetVersionAsync(NtfyLab.UserName);
        await lab.RunCliAsync("access", NtfyLab.UserName, "lab-alerts", "read-only");
        var changed = await ReadUsersAsync();
        await ExpectAsync("changed", "PUT", "/api/acl", new { username = NtfyLab.UserName, topic = "lab-alerts", permission = "read-write", version = seen });
        Assert.Equal(changed, await ReadUsersAsync());
    }

    [Fact]
    public async Task 建立兩枚Token後撤銷其中一枚_另一枚仍可發布()
    {
        const string name = "grafana-test";
        const string topic = "lab-alerts";
        await ExpectAsync("succeeded", "POST", "/api/users", new { username = name, password = lab.NewPassword() });
        await ExpectAsync("succeeded", "PUT", "/api/acl", new { username = name, topic, permission = "write-only", version = await GetVersionAsync(name) });
        var version = await GetVersionAsync(name);
        var retired = (string)(await ExpectAsync("succeeded", "POST", $"/api/users/{name}/tokens", new { label = "舊的", expiresInDays = (int?)null, version }))["secret"]!;
        var kept = (string)(await ExpectAsync("succeeded", "POST", $"/api/users/{name}/tokens", new { label = "新的", expiresInDays = 30, version }))["secret"]!;
        // 建立連線時會登記明文，之後的日誌與報告檢查才涵蓋得到。
        var (retiredClient, keptClient) = (lab.WithToken(retired), lab.WithToken(kept));
        Assert.Equal("200", (await PublishAsync(retiredClient, topic)).Result);
        Assert.Equal("200", (await PublishAsync(keptClient, topic)).Result);

        var text = await browser.GetStringAsync($"/api/users/{name}/tokens");
        Assert.False(text.Contains(retired) || text.Contains(kept), "清單含有明文。");
        var tokens = JsonNode.Parse(text)!["tokens"]!["lastValue"]!.AsArray();
        Assert.Null(tokens.Single(t => (string?)t!["label"] == "舊的")!["expiresAt"]);
        Assert.InRange((DateTimeOffset)tokens.Single(t => (string?)t!["label"] == "新的")!["expiresAt"]!, DateTimeOffset.UtcNow.AddDays(29.9), DateTimeOffset.UtcNow.AddDays(30));

        await ExpectAsync("succeeded", "DELETE", $"/api/users/{name}/tokens/{tokens.Single(t => (string?)t!["label"] == "舊的")!["id"]}");

        Assert.Equal("401/40101", (await PublishAsync(retiredClient, topic)).Result);
        Assert.Equal("200", (await PublishAsync(keptClient, topic)).Result);
        var audit = await browser.GetStringAsync("/api/audit");
        Assert.False(audit.Contains(retired) || audit.Contains(kept), "稽核含有明文。");
        // 先確認有收到建立 Token 的請求日誌，否則沒有明文並不代表安全。
        Assert.True(log.Text.Contains($"/api/users/{name}/tokens"), "沒有收到請求日誌。");
        Assert.False(log.Text.Contains(retired) || log.Text.Contains(kept), "後台日誌含有明文。");
        await lab.SaveReportAsync("tokens.jsonl");
    }

    [Fact]
    public async Task 管理員與設定檔帳號的Token不能從後台變更()
    {
        await ExpectAsync("operation-disabled", "POST", $"/api/users/{NtfyLab.AdminName}/tokens", new { label = "x", expiresInDays = 1, version = "x" });
        await ExpectAsync("protected", "POST", $"/api/users/{NtfyLab.ManagedName}/tokens", new { label = "x", expiresInDays = 1, version = await GetVersionAsync(NtfyLab.ManagedName) });
        var managed = (await browser.GetFromJsonAsync<JsonNode>($"/api/users/{NtfyLab.ManagedName}/tokens"))!["tokens"]!["lastValue"]!.AsArray();
        Assert.True((bool)Assert.Single(managed)!["provisioned"]!);
        await ExpectAsync("protected", "DELETE", $"/api/users/{NtfyLab.ManagedName}/tokens/{managed[0]!["id"]}");

        Assert.Equal("200", (await SendAsync(lab.WithToken(lab.ManagedToken), "GET", "/v1/account")).Result);
    }

    /// <summary>送出變更，核對結果並傳回內容；被拒絕時核對原因代碼。</summary>
    private async Task<JsonNode> ExpectAsync(string expected, string method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body is null ? null : JsonContent.Create(body) };
        var response = (await (await browser.SendAsync(request)).Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.Equal(expected, (string?)(response["outcome"] ?? response["code"]));
        return response;
    }

    /// <summary>取得畫面會看到的帳號版本。先等共用時間過去，避免讀到變更前的內容。</summary>
    private async Task<string> GetVersionAsync(string username)
    {
        await Task.Delay(TimeSpan.FromSeconds(2.1));
        return (string)(await browser.GetFromJsonAsync<JsonNode>("/api/users"))!["lastValue"]!.AsArray().Single(u => (string?)u!["username"] == username)!["version"]!;
    }

    /// <summary>直接從 ntfy 讀取的完整帳號與規則。</summary>
    private async Task<string> ReadUsersAsync() => (await SendAsync(lab.Admin, "GET", "/v1/users")).Body!.ToJsonString();

    /// <summary>取得目前身分的防偽權杖。</summary>
    private async Task RefreshTokenAsync()
    {
        var token = (string)(await browser.GetFromJsonAsync<JsonNode>("/api/session"))!["antiforgeryToken"]!;
        browser.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        browser.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
    }
}

/// <summary>收集後台所有層級的日誌，包含連線元件的內容。</summary>
internal sealed class CapturedLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> lines = [];

    public string Text => string.Join('\n', lines);

    /// <summary>所有類別共用同一份紀錄。</summary>
    public ILogger CreateLogger(string categoryName) => this;

    /// <summary>不區分範圍。</summary>
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <summary>不在這裡篩選。</summary>
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <summary>連同例外內容一起保存。</summary>
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        lines.Enqueue($"{formatter(state, exception)} {exception}");

    /// <summary>沒有需要釋放的資源。</summary>
    public void Dispose()
    {
    }
}
