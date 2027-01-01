using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace CueEchoes.Api.Tests;

public sealed class NotificationSetupTests : IAsyncLifetime
{
    private const string Root = "/api/test-notifications/setup";
    private readonly StubNtfyClient ntfy = new();
    private readonly AdminLab lab;
    private Browser browser = null!;
    private string csrf = "";

    // 將上游替身和金鑰環限於單一測試。
    public NotificationSetupTests()
    {
        lab = new AdminLab { Ntfy = ntfy };
        lab.Settings["DataProtection:Path"] = Path.Combine(Path.GetDirectoryName(lab.DatabasePath)!, "keys");
        lab.Settings["Ntfy:Url"] = "https://ntfy.invalid";
        foreach (var name in new[] { "CreateUser", "SetAccess", "CreateToken", "SendTest" })
            lab.Settings[$"Writes:{name}"] = "true";
    }

    // 每次重啟都取得新的工作階段及防偽權杖。
    public async Task InitializeAsync()
    {
        browser = await lab.SignInAsync();
        csrf = await browser.GetTokenAsync();
    }

    // 清除當次資料與金鑰。
    public async Task DisposeAsync() => await lab.DisposeAsync();

    // 共用合法輸入，個別案例只改動要測試的條件。
    private Task<HttpResponseMessage> Plan(string mode = "create", string sender = "sender", int? days = 30) =>
        browser.SendAsync("POST", Root + "/plan", csrf, new { mode, sender, receiver = "receiver", topics = new[] { "lab" }, days, revision = 0 });

    // 只在測試內保留回應，錯誤時不印出任何本文。
    private static async Task<JsonNode> Read(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    [Fact]
    public async Task 重播確認只建兩帳號兩條規則兩枚專用憑證()
    {
        var plan = await Read(await Plan());
        Assert.Empty(ntfy.Writes);
        Assert.Equal(6, plan["steps"]!.AsArray().Count);
        var body = new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() };
        var replies = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => browser.SendAsync("POST", Root + "/apply", csrf, body)));
        foreach (var reply in replies)
        {
            var job = await Read(reply);
            Assert.Equal("pending", (string?)job["state"]);
            Assert.All(job["steps"]!.AsArray(), step => Assert.NotNull(step!["trackingId"]));
            Assert.False(job.ToJsonString().Contains("secret", StringComparison.OrdinalIgnoreCase));
            foreach (var item in ntfy.Tokens.Body!.AsArray())
            {
                var value = (string)item!["token"]!;
                Assert.False((lab.ReadDatabase() + lab.Log.Text + job).Contains(value), "出現未遮罩憑證");
            }
        }
        Assert.Equal(6, ntfy.Writes.Count);
        Assert.Equal(["create sender", "create receiver", "set sender lab write-only", "set receiver lab read-only"], ntfy.Writes.Take(4));
        Assert.Equal(2, ntfy.Tokens.Body!.AsArray().Count);
    }

    [Fact]
    public async Task 相符帳號只需建立憑證且不可覆蓋衝突規則()
    {
        await ntfy.CreateUserAsync("sender", "");
        await ntfy.CreateUserAsync("receiver", "");
        await ntfy.SetAccessAsync("sender", "lab", "write-only");
        await ntfy.SetAccessAsync("receiver", "lab", "read-only");
        lab.Settings["Writes:CreateUser"] = lab.Settings["Writes:SetAccess"] = "false";
        await InitializeAsync();
        ntfy.Writes.Clear();
        var plan = await Read(await Plan("existing", days: null));
        Assert.Equal(2, plan["steps"]!.AsArray().Count);
        Assert.Empty(ntfy.Writes);
        await ntfy.SetAccessAsync("receiver", "la*", "read-write");
        Assert.False((await Plan("existing")).IsSuccessStatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", Root + "/apply", csrf,
            new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() })).StatusCode);
        Assert.Single(ntfy.Writes);
    }

    [Theory]
    [InlineData("boss", 1)]
    [InlineData("nas", 30)]
    [InlineData("receiver", 1)]
    [InlineData("sender", 0)]
    [InlineData("sender", 3651)]
    public async Task 拒絕重名或非法效期(string sender, int days)
    {
        Assert.Contains((await Plan(sender: sender, days: days)).StatusCode, new[] { HttpStatusCode.BadRequest, HttpStatusCode.Conflict });
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 過期計畫不寫入()
    {
        var plan = await Read(await Plan());
        lab.Time.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", Root + "/apply", csrf,
            new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() })).StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 讀回時出現額外規則不得覆寫()
    {
        var plan = await Read(await Plan());
        ntfy.OnWrite = () =>
        {
            if (ntfy.Writes.Count == 2)
                ntfy.Users.Body!.AsArray().Single(u => (string?)u!["username"] == "sender")!["grants"] =
                    JsonNode.Parse("""[{"topic":"lab","permission":"read-write"}]""");
        };
        var job = await Read(await browser.SendAsync("POST", Root + "/apply", csrf,
            new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() }));
        Assert.Equal(2, ntfy.Writes.Count);
        Assert.Equal("review", (string?)job["state"]);
    }

    [Fact]
    public async Task 其他分頁停用會讓候選失效()
    {
        var plan = await Read(await Plan());
        var job = await Read(await browser.SendAsync("POST", Root + "/apply", csrf,
            new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() }));
        await Read(await browser.SendAsync("PUT", "/api/test-notifications/settings", csrf, new { action = "disable", revision = 1 }));
        var progress = await Read(await browser.SendAsync("GET", Root + "/" + (string?)job["id"]));
        Assert.Equal("cancelled", (string?)progress["state"]);
        Assert.Equal(6, ntfy.Writes.Count);
    }

    [Fact]
    public async Task 既有帳號滿額時連規則都不建立()
    {
        await ntfy.CreateUserAsync("sender", "");
        await ntfy.CreateUserAsync("receiver", "");
        ntfy.Writes.Clear();
        ntfy.Tokens = StubNtfyClient.Reply(200, new JsonArray([.. Enumerable.Range(0, 60).Select(i => StubNtfyClient.NewToken($"service-{i}"))]).ToJsonString());
        Assert.Equal(HttpStatusCode.Conflict, (await Plan("existing", days: 3650)).StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 寫入密文失敗保留開始紀錄且重啟不能續送()
    {
        var plan = await Read(await Plan(days: 1));
        lab.ExecuteSql("CREATE TRIGGER fail BEFORE UPDATE ON BindingCredential BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        var body = new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() };
        var result = await Read(await browser.SendAsync("POST", Root + "/apply", csrf, body));
        Assert.Equal("review", (string?)result["state"]);
        await InitializeAsync();
        var path = Root + "/" + body.planId;
        var job = await Read(await browser.SendAsync("GET", path));
        Assert.Equal("review", (string?)job["state"]);
        Assert.NotNull(job["steps"]![4]!["trackingId"]);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", path + "/resume", csrf, new { revision = 1 })).StatusCode);
        Assert.Equal(5, ntfy.Writes.Count);
    }

    [Fact]
    public async Task 稽核無法寫入不建立作業也不送出()
    {
        var plan = await Read(await Plan());
        lab.ExecuteSql("DROP TABLE AuditEntries");
        var body = new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() };
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.SendAsync("POST", Root + "/apply", csrf, body)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync("GET", Root + "/" + body.planId)).StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 缺修訂或防偽不得改動設定()
    {
        const string path = "/api/test-notifications/settings";
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("GET", path)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("PUT", path, null, new { action = "disable", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("PUT", path, csrf, new { action = "disable" })).StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 第二枚結果未知時重啟仍須核對()
    {
        var plan = await Read(await Plan());
        ntfy.OnWrite = () =>
        {
            if (ntfy.Writes.Count == 6) ntfy.WriteReply = new(null, null);
        };
        var body = new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() };
        var job = await Read(await browser.SendAsync("POST", Root + "/apply", csrf, body));
        Assert.Equal("review", (string?)job["state"]);
        await InitializeAsync();
        var replay = await Read(await browser.SendAsync("POST", Root + "/apply", csrf, body));
        Assert.Equal("review", (string?)replay["state"]);
        Assert.Equal(6, ntfy.Writes.Count);
    }
}
