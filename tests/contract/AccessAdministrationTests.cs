using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>執行完整的後台並連到隔離的 ntfy，從後台操作，再以帳號本身的身分確認實際權限。</summary>
[Trait("Category", "Lab")]
public sealed class AccessAdministrationTests : IAsyncLifetime
{
    private NtfyLab lab = null!;
    private AdminConsole console = null!;
    private HttpClient browser = null!;

    /// <summary>啟動隔離的 ntfy 與後台並登入，開放所有管理操作。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        console = await AdminConsole.StartAsync(lab,
            "--Writes:CreateUser=true", "--Writes:ResetPassword=true", "--Writes:DeleteUser=true", "--Writes:SetAccess=true", "--Writes:RemoveAccess=true",
            "--Writes:CreateToken=true", "--Writes:RevokeToken=true");
        browser = console.Browser;
    }

    /// <summary>停止後台並刪除隔離環境。</summary>
    public async Task DisposeAsync()
    {
        await console.DisposeAsync();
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
        Assert.True(console.Log.Contains($"/api/users/{name}/tokens"), "沒有收到請求日誌。");
        Assert.False(console.Log.Contains(retired) || console.Log.Contains(kept), "後台日誌含有明文。");
        await lab.SaveReportAsync("tokens.jsonl");
    }

    [Fact]
    public async Task 換發時新舊都能發布_撤舊後只有舊的失效且盤點與備註隨之更新()
    {
        const string name = "grafana-test";
        const string topic = "lab-alerts";
        await ExpectAsync("succeeded", "POST", "/api/users", new { username = name, password = lab.NewPassword() });
        await ExpectAsync("succeeded", "PUT", "/api/acl", new { username = name, topic, permission = "write-only", version = await GetVersionAsync(name) });
        var version = await GetVersionAsync(name);
        // 三枚用途相同，只有識別碼能區分要撤銷的對象。
        var clients = new Dictionary<string, HttpClient>();
        var secrets = new List<string>();
        foreach (var (key, days) in new (string, int?)[] { ("old", 5), ("other", null), ("new", 30) })
        {
            var secret = (string)(await ExpectAsync("succeeded", "POST", $"/api/users/{name}/tokens", new { label = "grafana", expiresInDays = days, version }))["secret"]!;
            secrets.Add(secret);
            clients[key] = lab.WithToken(secret);
        }
        var old = NtfyToken.Identify(secrets[0]);
        using (var request = new HttpRequestMessage(HttpMethod.Put, $"/api/users/{name}/tokens/{old}/note") { Content = JsonContent.Create(new { note = "客廳的 NAS" }) })
            Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync(request)).StatusCode);

        var text = await browser.GetStringAsync("/api/tokens");
        var inventory = JsonNode.Parse(text)!;
        Assert.False(secrets.Any(text.Contains), "盤點含有明文。");
        Assert.Equal("complete", (string?)inventory["state"]);
        Assert.DoesNotContain(inventory["items"]!.AsArray(), i => (string?)i!["username"] == NtfyLab.AdminName);
        Assert.Contains(inventory["items"]!.AsArray(), i => (string?)i!["username"] == NtfyLab.ManagedName && (bool)i["token"]!["provisioned"]!);
        Assert.Equal([old], inventory["items"]!.AsArray().Where(i => i!["note"] is not null).Select(i => (string)i!["token"]!["id"]!));

        foreach (var client in clients.Values)
            Assert.Equal("200", (await PublishAsync(client, topic)).Result);

        await ExpectAsync("succeeded", "DELETE", $"/api/users/{name}/tokens/{old}");

        Assert.Equal("401/40101", (await PublishAsync(clients["old"], topic)).Result);
        Assert.Equal("200", (await PublishAsync(clients["new"], topic)).Result);
        Assert.Equal("200", (await PublishAsync(clients["other"], topic)).Result);
        var left = (await browser.GetFromJsonAsync<JsonNode>("/api/tokens"))!["items"]!.AsArray().Where(i => (string?)i!["username"] == name).ToList();
        Assert.Equal(secrets.Skip(1).Select(NtfyToken.Identify).Order(), left.Select(i => (string)i!["token"]!["id"]!).Order());
        Assert.All(left, i => Assert.Null(i!["note"]));
        Assert.False(secrets.Any(console.Log.Contains), "後台日誌含有明文。");
        Assert.DoesNotContain("客廳的 NAS", console.Log + await browser.GetStringAsync("/api/audit"));
        await lab.SaveReportAsync("rotation.jsonl");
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
}
