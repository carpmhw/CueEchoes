using System.Buffers.Text;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>
/// 以真正的 ntfy 核對 Webhook 轉送：專用帳號只能寫入固定主題，訂閱者用另一個唯讀帳號確認收件。
/// 事件由測試模擬，不能證明 Cloudflare 或手機的結果。
/// </summary>
[Trait("Category", "Lab")]
public sealed class RelayTests : IAsyncLifetime
{
    private const string Topic = "cloudflare";
    private static readonly string Folder = Path.Combine(LabBase.Root, "examples/notifications");

    /// <summary>範例中 Cloudflare 送來的事件，含有轉送時不採用的欄位。</summary>
    private static readonly string Formal = File.ReadAllText(Path.Combine(Folder, "cloudflare-webhook.json"));
    private static readonly byte[] Template = File.ReadAllBytes(Path.Combine(Folder, "ce-cloudflare.yml"));

    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("cueechoes-relay-");
    private readonly string secret = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
    private readonly int port = LabBase.FindFreePort();
    private readonly HttpClient source = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
    private NtfyLab lab = null!;
    private AdminConsole? console;
    private HttpClient publisher = null!;
    private HttpClient phone = null!;
    private string token = "";

    /// <summary>依手冊建立 svc-cloudflare 與模擬手機的帳號。指定位址，停機後才能在同一個埠恢復。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync($"http://127.0.0.1:{LabBase.FindFreePort()}");
        foreach (var (name, permission) in new[] { ("svc-cloudflare", "write-only"), ("phone", "read-only") })
        {
            await lab.AddUserByCliAsync(name, "user");
            await lab.RunCliAsync("access", name, Topic, permission);
        }
        token = await lab.AddTokenByCliAsync("svc-cloudflare", "relay");
        publisher = lab.WithToken(token);
        phone = lab.WithToken(await lab.AddTokenByCliAsync("phone", "phone"));
    }

    /// <summary>停止後台並刪除隔離環境。</summary>
    public async Task DisposeAsync()
    {
        source.Dispose();
        if (console is not null)
            await console.DisposeAsync();
        folder.Delete(recursive: true);
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 專用帳號只能寫入固定主題()
    {
        Assert.Equal("200", (await PublishAsync(publisher, Topic)).Result);
        Assert.Equal("403/40301", (await SendAsync(publisher, "GET", $"/{Topic}/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(publisher, "cloudflare-other")).Result);
        Assert.Equal("403/40301", (await SendAsync(publisher, "GET", "/cloudflare-other/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Anonymous, Topic)).Result);
        Assert.Equal("403/40301", (await SendAsync(lab.Anonymous, "GET", $"/{Topic}/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(phone, Topic)).Result);
        Assert.Single(await ReadAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("ce-cloudflare")]
    public async Task 兩種模式都由訂閱者收到預期的通知(string template)
    {
        lab.InstallTemplate("ce-cloudflare", Template);
        await StartAsync(template);

        Assert.Equal(200, (await PostAsync("""{"text":"Hello World!"}""")).Status);
        Assert.Equal(200, (await PostAsync(Formal)).Status);

        var received = await ReadAsync();
        Assert.Equal([("Cloudflare", "Hello World!"), ("Cloudflare · Tunnel Health", "Tunnel 合成測試：連線中斷。")],
            received.Select(message => ((string)message!["title"]!, (string)message["message"]!)));
        Assert.All(received, message => Assert.Equal(3, (int?)message!["priority"] ?? 3));
        // 管理端記下的識別碼就是訂閱者收到的那一則。
        Assert.Equal(received.Select(message => (string?)message!["id"]).Reverse(), (await ReadDeliveriesAsync()).Select(item => (string?)item!["messageId"]));
    }

    [Theory]
    [InlineData("")]
    [InlineData("ce-cloudflare")]
    public async Task 超長內容截斷後仍是一般訊息(string template)
    {
        lab.InstallTemplate("ce-cloudflare", Template);
        await StartAsync(template);

        // 單一位元組的文字展開後最長，跳脫字元則是送出的 JSON 最長。
        var units = new[] { "a", "通道中斷", "🚨", "\"\\\t", "通道🚨\"\\" };
        foreach (var unit in units)
            Assert.Equal(200, (await PostAsync(new JsonObject { ["text"] = string.Concat(Enumerable.Repeat(unit, 5000 / unit.Length)), ["policy_name"] = new string('策', 300) }.ToJsonString())).Status);

        var received = await ReadAsync();
        Assert.Equal(units.Length, received.Count);
        foreach (var (message, unit) in received.Select(message => message!.AsObject()).Zip(units))
        {
            Assert.Null(message["attachment"]);
            Assert.Equal(Topic, (string?)message["topic"]);
            Assert.StartsWith(unit, (string?)message["message"]);
            Assert.EndsWith("…（已截斷）", (string?)message["message"]);
            Assert.StartsWith("Cloudflare · 策", (string?)message["title"]);
        }
        Assert.Equal(received.Select(message => (string?)message!["id"]).Reverse(), (await ReadDeliveriesAsync()).Select(item => (string?)item!["messageId"]));
    }

    [Fact]
    public async Task 模板放大內容而超過上限時拒絕且不改送()
    {
        lab.InstallTemplate("ce-cloudflare", Encoding.UTF8.GetBytes("message: '固定說明：{{ .text }}'\n"));
        await StartAsync("ce-cloudflare");

        // 短訊息成功，不能推定長訊息也可以。
        Assert.Equal(200, (await PostAsync("""{"text":"Hello World!"}""")).Status);
        Assert.Equal(502, (await PostAsync(new JsonObject { ["text"] = new string('a', 5000) }.ToJsonString())).Status);

        Assert.Equal(["固定說明：Hello World!"], (await ReadAsync()).Select(message => (string?)message!["message"]));
        Assert.Equal([("rejected", 400), ("accepted", 200)], (await ReadDeliveriesAsync()).Select(item => ((string)item!["outcome"]!, (int)item["upstreamStatus"]!)));
    }

    [Fact]
    public async Task 模板不存在時回報拒絕而不改用純文字()
    {
        await StartAsync("ce-cloudflare");

        Assert.Equal(502, (await PostAsync(Formal)).Status);

        Assert.Empty(await ReadAsync());
        var item = Assert.Single(await ReadDeliveriesAsync())!;
        Assert.Equal(("rejected", 400), ((string?)item["outcome"], (int?)item["upstreamStatus"]));
    }

    [Fact]
    public async Task 權限或Token失效時可以從管理端分辨()
    {
        await StartAsync("");
        await lab.RunCliAsync("access", "--reset", "svc-cloudflare", Topic);
        Assert.Equal(502, (await PostAsync(Formal)).Status);
        await lab.RunCliAsync("token", "remove", "svc-cloudflare", token);
        Assert.Equal(502, (await PostAsync(Formal)).Status);

        Assert.Equal([("rejected", 401), ("rejected", 403)], (await ReadDeliveriesAsync()).Select(item => ((string)item!["outcome"]!, (int)item["upstreamStatus"]!)));
        Assert.Empty(await ReadAsync());
    }

    [Fact]
    public async Task ntfy停機期間結果未知且恢復後不補送()
    {
        await StartAsync("");
        await lab.StopNtfyAsync();
        Assert.Equal(502, (await PostAsync("""{"text":"停機期間"}""")).Status);

        await lab.StartNtfyAsync();
        Assert.Equal(200, (await PostAsync("""{"text":"恢復之後"}""")).Status);

        Assert.Equal(["accepted", "unknown"], (await ReadDeliveriesAsync()).Select(item => (string?)item!["outcome"]));
        Assert.Equal(["恢復之後"], (await ReadAsync()).Select(message => (string?)message!["message"]));
    }

    [Fact]
    public async Task 拒絕的請求不會到達ntfy且各處沒有憑證()
    {
        await StartAsync("");
        Assert.Equal(403, (await PostAsync(Formal, "wrong")).Status);
        Assert.Equal(400, (await PostAsync("{}")).Status);
        (await console!.Browser.PostAsync("/api/relay/pause", null)).EnsureSuccessStatusCode();
        Assert.Equal(503, (await PostAsync(Formal)).Status);

        Assert.Empty(await ReadAsync());
        Assert.Empty(await ReadDeliveriesAsync());
        var text = console.Log + await console.Browser.GetStringAsync("/api/relay/status") + await console.Browser.GetStringAsync("/api/audit");
        foreach (var hidden in new[] { secret, token, "合成測試" })
            Assert.False(text.Contains(hidden), "日誌或管理端回應含有憑證或事件內容。");
        await lab.SaveReportAsync("relay.jsonl");
    }

    /// <summary>啟動後台並以管理員身分恢復收件。</summary>
    private async Task StartAsync(string template)
    {
        File.WriteAllText(Path.Combine(folder.FullName, "secret"), secret + "\n");
        File.WriteAllText(Path.Combine(folder.FullName, "token"), token + "\n");
        console = await AdminConsole.StartAsync(lab, "--Relay:Enabled=true", $"--Relay:Port={port}", $"--Relay:Cloudflare:Template={template}",
            $"--Relay:Cloudflare:SecretFile={folder.FullName}/secret", $"--Relay:Cloudflare:PublisherTokenFile={folder.FullName}/token");
        Assert.Equal(503, (await PostAsync(Formal)).Status);
        (await console.Browser.PostAsync("/api/relay/resume", null)).EnsureSuccessStatusCode();
    }

    /// <summary>代替 Cloudflare 送出一次事件。</summary>
    private async Task<(int Status, string Body)> PostAsync(string body, string? authorization = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/v1/webhooks/cloudflare")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
            Headers = { { "cf-webhook-auth", authorization ?? secret } },
        };
        using var response = await source.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
    }

    /// <summary>訂閱者能看到的所有訊息，由舊到新。</summary>
    private async Task<JsonArray> ReadAsync() => (await SendAsync(phone, "GET", $"/{Topic}/json?poll=1&since=all")).Body!.AsArray();

    /// <summary>管理端的投遞紀錄，由新到舊。</summary>
    private async Task<JsonArray> ReadDeliveriesAsync() => (await console!.Browser.GetFromJsonAsync<JsonNode>("/api/relay/deliveries"))!["items"]!.AsArray();
}
