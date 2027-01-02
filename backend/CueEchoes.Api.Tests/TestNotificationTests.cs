using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Ntfy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

/// <summary>以真正的連線確認測試通知只送固定內容，且只有當次測試碼相符才算收到。</summary>
public sealed class TestNotificationTests : IAsyncLifetime
{
    private const string AdminToken = "tk_admin000000000000000000000000";
    private const string PublisherToken = "tk_publisher00000000000000000000";
    private const string SubscriberToken = "tk_subscriber0000000000000000000";

    private static readonly string[] Topics = ["lab-alerts", "lab-home", "lab-nas", "lab-ups"];

    private readonly AdminLab lab = new();

    /// <summary>所有訂閱與其主題。和 ntfy 相同，每則訊息會送給該主題的所有訂閱者。</summary>
    private readonly ConcurrentQueue<(string Path, Channel<string> Lines)> subscriptions = [];

    /// <summary>後台已經中斷的訂閱數。</summary>
    private int closed;

    /// <summary>收到的發布內容。</summary>
    private readonly List<JsonNode> published = [];

    private FakeNtfy ntfy = null!;
    private Browser browser = null!;
    private string token = "";

    /// <summary>發布後要推送給訂閱者的內容，預設是原樣送達。</summary>
    private Func<JsonNode, IEnumerable<string>> deliver = message => [Event(message)];

    /// <summary>各路徑要改用的回應。</summary>
    private readonly Dictionary<string, Func<HttpContext, Task>> overrides = [];

    public static TheoryData<string> AllTopics => [.. Topics];

    private const string Custom = "/api/test-notifications/custom";
    private const string Templates = "/api/test-notifications/templates";
    private const string Template = "/api/test-notifications/template";

    [Fact]
    public async Task 模板名稱先解碼再比對保留值()
    {
        foreach (var (name, expected) in new[] { ("\\u0079es", HttpStatusCode.BadRequest), ("\\u0063e-proxmox", HttpStatusCode.OK) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Templates)
            {
                Content = new StringContent($$"""{"revision":0,"name":"{{name}}"}""", System.Text.Encoding.UTF8, "application/json"),
                Headers = { { "X-CSRF-TOKEN", token } }
            };
            Assert.Equal(expected, (await browser.Http.SendAsync(request)).StatusCode);
        }
    }

    [Theory]
    [InlineData(400, 40047, "找不到")]
    [InlineData(400, 40043, "語法")]
    [InlineData(400, 40045, "必要欄位")]
    [InlineData(400, 40055, "執行逾時")]
    [InlineData(400, 40041, "過大")]
    [InlineData(401, 0, "憑證")]
    [InlineData(403, 0, "權限")]
    [InlineData(429, 0, "稍後")]
    [InlineData(500, 0, "追蹤碼")]
    [InlineData(0, 0, "逾時")]
    public async Task 模板錯誤有安全指引且不重送(int status, int code, string hint)
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        const string marker = "CE_TEMPLATE_PRIVATE_INPUT";
        var calls = 0;
        overrides["/lab-alerts"] = async c =>
        {
            calls++;
            if (status == 0) { await Task.Delay(Timeout.Infinite, c.RequestAborted).ContinueWith(_ => { }); return; }
            c.Response.StatusCode = status;
            await c.Response.WriteAsJsonAsync(new { code, error = marker });
        };
        var response = await ReadAsync(await browser.SendAsync("POST", Template, token,
            new { topic = Topics[0], revision = 0, templateId = "builtin-grafana", payload = new { message = marker } }));
        Assert.Equal(status is 500 or 0 ? "unknown" : "rejected", (string?)response["published"]);
        Assert.False((bool)response["received"]!);
        Assert.False(response.ToJsonString().Contains(marker) || lab.ReadDatabase().Contains(marker) || lab.Log.Text.Contains(marker));
        Assert.True(((string?)response["publishReason"])?.Contains(hint));
        Assert.Equal(1, calls);
        Assert.Empty(published);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("different")]
    [InlineData("same")]
    [InlineData("offline")]
    [InlineData("busy")]
    [InlineData("malformed")]
    public async Task 模板實測與收件分列且只採信當次識別碼(string scenario)
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        if (scenario == "offline") overrides["/lab-alerts/json"] = c => { c.Response.StatusCode = 403; return Task.CompletedTask; };
        var calls = 0;
        overrides["/lab-alerts"] = async c =>
        {
            calls++;
            var reply = new { id = scenario == "missing" ? "" : $"id{calls}", time = 1, topic = Topics[0], @event = "message",
                title = "override", message = "CE_TEMPLATE_OUTPUT", priority = scenario == "malformed" ? 9 : 4, tags = new[] { "disk" } };
            if (scenario == "busy")
                foreach (var (_, lines) in subscriptions)
                    for (var n = 0; n < 64; n++)
                        lines.Writer.TryWrite(System.Text.Json.JsonSerializer.Serialize(reply with { id = $"other{n}" }));
            foreach (var (_, lines) in subscriptions)
                lines.Writer.TryWrite(System.Text.Json.JsonSerializer.Serialize(reply with { id = scenario == "different" && calls == 2 ? "id1" : reply.id }));
            if (scenario == "busy") await Task.Delay(150);
            await c.Response.WriteAsJsonAsync(reply);
        };
        for (var i = 1; i <= 2; i++)
        {
            var result = await FinishAsync(browser.SendAsync("POST", Template, token,
                new { topic = Topics[0], revision = 0, templateId = "builtin-grafana", payload = new { } }));
            var body = await ReadAsync(result);
            Assert.Equal(scenario is "same" or "busy" or "malformed" || scenario == "different" && i == 1, (bool)body["received"]!);
            if (scenario == "malformed") Assert.True(body["actual"]?["priority"] == null);
            Assert.Equal(scenario == "missing" ? "unknown" : "accepted", (string?)body["published"]);
            Assert.Equal(scenario != "missing", (string?)body["actual"]?["message"] == "CE_TEMPLATE_OUTPUT");
        }
        Assert.False(lab.ReadDatabase().Contains("CE_TEMPLATE_OUTPUT") || lab.Log.Text.Contains("CE_TEMPLATE_OUTPUT"));
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task 模板本機預估只用已觀測版本與符合的輸入()
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        await browser.Http.GetAsync("/api/test-notifications/settings");
        var catalog = await ReadAsync(await browser.Http.GetAsync(Templates));
        ntfy.Requests.Clear();
        var examples = catalog["examples"]!.AsArray();
        Assert.Equal(4, examples.Count);
        foreach (var example in examples)
        {
            var templateId = (string)example!["templateId"]!;
            var input = new { topic = Topics[0], revision = 0, templateId, payload = example["payload"] };
            var preview = await ReadAsync(await browser.SendAsync("POST", Template + "/preview", token, input));
            Assert.True(preview["estimate"]?["message"] != null);
            input.payload!["unrelated"] = true;
            var summary = await ReadAsync(await browser.SendAsync("POST", Template + "/preview", token, input));
            Assert.True(summary["estimate"] == null && summary["reason"] != null);
        }
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 模板預設停用不影響基本與自訂()
    {
        Assert.False(CapabilityEvaluator.SupportsTemplates(CapabilityManifest.Load() with { Templates = null }));
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync("POST", Template, token, new { })).StatusCode);
        Assert.Empty(ntfy.Requests);
        await ReadAsync(await PostAsync(new { topic = Topics[0] }));
        await ReadAsync(await browser.SendAsync("POST", Custom, token, new { topic = Topics[0], revision = 0, message = "ok" }));
        Assert.Equal(2, published.Count);
    }

    [Fact]
    public async Task 模板拒絕錯誤物件及越權且預覽零上游()
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        const string prefix = """{"topic":"lab-alerts","revision":0,"templateId":"builtin-github","payload":""";
        foreach (var path in new[] { Template, Template + "/preview" })
        {
            foreach (var json in new[] { prefix + "[]}", prefix + "{\"a\":[{\"x\":1,\"x\":2}]}}", prefix.Replace("lab-alerts", "outside") + "{}}",
                prefix + "{\"a\":" + new string('[', 16) + new string(']', 16) + "}}",
                prefix + "{\"a\":\"" + new string('x', 32761) + "\"}}", prefix + "{}," + "\"topic\":\"lab-alerts\"}",
                prefix + "{\n!}", prefix + "{}" + new string(' ', 65536) + "}", prefix + "{\"x\":\"\\ud800\"}}" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, path)
                {
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
                    Headers = { { "X-CSRF-TOKEN", token } }
                };
                var response = await browser.Http.SendAsync(request);
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                if (json.Contains('!')) Assert.Equal(2, (int)(await response.Content.ReadFromJsonAsync<JsonNode>())!["line"]!);
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path, token,
                new { topic = Topics[0], revision = 0, templateId = "github", payload = new { } })).StatusCode);
        }
        await ReadAsync(await browser.SendAsync("POST", Template + "/preview", token,
            new { topic = Topics[0], revision = 0, templateId = "builtin-github", payload = new { a = new string('x', 32760) } }));
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 模板只用發送身分在核准路徑送原物件()
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        var payload = new { topic = "outside", url = "https://example.invalid", nested = new[] { new { template = "1" } } };
        var calls = 0;
        overrides["/lab-alerts"] = async c =>
        {
            calls++;
            Assert.Equal("POST", c.Request.Method);
            Assert.False(c.Request.QueryString.HasValue);
            Assert.Equal("github", Assert.Single(c.Request.Headers["X-Template"]));
            Assert.True(c.Request.Headers.Authorization == $"Bearer {PublisherToken}");
            Assert.StartsWith("application/json", c.Request.ContentType);
            Assert.True(JsonNode.DeepEquals(JsonNode.Parse((string)c.Items["body"]!), System.Text.Json.JsonSerializer.SerializeToNode(payload)));
            const string result = """{"id":"abc","time":1,"event":"message","topic":"lab-alerts","message":"ok"}""";
            foreach (var (_, lines) in subscriptions) lines.Writer.TryWrite(result);
            await c.Response.WriteAsync(result);
        };
        var response = await ReadAsync(await browser.SendAsync("POST", Template, token,
            new { topic = Topics[0], revision = 0, templateId = "builtin-github", payload }));
        Assert.True((bool)response["received"]!);
        Assert.Equal(1, calls);
        Assert.Empty(published);
    }

    [Fact]
    public async Task 實測綁定宣告已安裝的修訂且改過後不沿用()
    {
        const string drafts = "/api/notification-templates";
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        object Content(int revision, string message) => new { revision, name = "ce-proxmox", displayName = "", description = "", yaml = $"message: {message}" };
        var catalog = await ReadAsync(await browser.SendAsync("POST", Templates, token, new { name = "ce-proxmox", revision = 0 }));
        var templateId = (string)catalog["items"]!.AsArray().Single(i => (string?)i!["name"] == "ce-proxmox")!["id"]!;
        var path = $"{drafts}/{(await ReadAsync(await browser.SendAsync("POST", drafts, token, Content(0, "first"))))["id"]}";
        var (code, deliver) = (200, true);
        overrides["/lab-alerts"] = async c =>
        {
            Assert.Equal("ce-proxmox", Assert.Single(c.Request.Headers["X-Template"]));
            c.Response.StatusCode = code;
            const string reply = """{"id":"abc","time":1,"event":"message","topic":"lab-alerts","message":"ok"}""";
            if (deliver) foreach (var (_, lines) in subscriptions) lines.Writer.TryWrite(reply);
            await c.Response.WriteAsync(code == 200 ? reply : """{"code":40045,"http":400,"error":"template"}""");
        };
        async Task<(string, int?, string?)> ProbeAsync(string id)
        {
            lab.Time.Advance(TimeSpan.FromSeconds(61));
            await ReadAsync(await FinishAsync(browser.SendAsync("POST", Template, token, new { topic = Topics[0], revision = 0, templateId = id, payload = new { } })));
            return await StateAsync();
        }
        async Task<(string, int?, string?)> StateAsync()
        {
            var view = await ReadAsync(await browser.Http.GetAsync(path));
            return ((string)view["status"]!, (int?)view["test"]?["revision"], (string?)view["test"]?["outcome"]);
        }

        // 沒有宣告安裝時，無從得知測到的是哪個修訂。
        Assert.Equal(("untested", null, null), await ProbeAsync(templateId));
        await ReadAsync(await browser.SendAsync("POST", path + "/link", token, new { revision = 1 }));
        Assert.Equal(("verified", 1, "succeeded"), await ProbeAsync(templateId));

        // 改過草稿但還沒安裝：不論是否再測一次，結果都屬於舊修訂。
        await ReadAsync(await browser.SendAsync("PUT", path, token, Content(1, "second")));
        Assert.Equal(("untested", 1, "succeeded"), await StateAsync());
        Assert.Equal(("untested", 1, "succeeded"), await ProbeAsync(templateId));

        lab.Time.Advance(TimeSpan.FromSeconds(1));
        await ReadAsync(await browser.SendAsync("POST", path + "/link", token, new { revision = 2 }));
        Assert.Equal("untested", (await StateAsync()).Item1);
        code = 400;
        Assert.Equal(("failed", 2, "failed"), await ProbeAsync(templateId));
        // 權限與流量問題和模板無關，不取代既有的結果。
        foreach (var unrelated in new[] { 403, 429 })
        {
            code = unrelated;
            Assert.Equal(("failed", 2, "failed"), await ProbeAsync(templateId));
        }
        (code, deliver) = (200, false);
        Assert.Equal(("accepted", 2, "succeeded"), await ProbeAsync(templateId));
        var history = await ReadAsync(await browser.Http.GetAsync(path + "/revisions"));
        Assert.Equal([(2, false), (1, true)], history.AsArray().Select(r => ((int)r!["number"]!, (bool)r["testReceived"]!)));

        // 解除對應後證據仍在，但不再代表目前的草稿。
        await ReadAsync(await browser.SendAsync("DELETE", path + "/link", token, new { revision = 2 }));
        Assert.Equal(("untested", 2, "succeeded"), await StateAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 重疊的實測以較晚開始的為準且不算進之後的安裝(bool reinstall)
    {
        const string drafts = "/api/notification-templates";
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        var catalog = await ReadAsync(await browser.SendAsync("POST", Templates, token, new { name = "ce-proxmox", revision = 0 }));
        var templateId = (string)catalog["items"]!.AsArray().Single(i => (string?)i!["name"] == "ce-proxmox")!["id"]!;
        var path = $"{drafts}/{(await ReadAsync(await browser.SendAsync("POST", drafts, token, new { name = "ce-proxmox", displayName = "", description = "", yaml = "title: a" })))["id"]}";
        await ReadAsync(await browser.SendAsync("POST", path + "/link", token, new { revision = 1 }));
        var (started, release) = (new TaskCompletionSource(), new TaskCompletionSource());
        var calls = 0;
        overrides["/lab-alerts"] = async c =>
        {
            var first = ++calls == 1;
            if (first)
            {
                started.SetResult();
                await release.Task;
                c.Response.StatusCode = 400;
                await c.Response.WriteAsync("""{"code":40045,"http":400}""");
                return;
            }
            const string reply = """{"id":"abc","time":1,"event":"message","topic":"lab-alerts","message":"ok"}""";
            foreach (var (_, lines) in subscriptions) lines.Writer.TryWrite(reply);
            await c.Response.WriteAsync(reply);
        };
        var input = new { topic = Topics[0], revision = 0, templateId, payload = new { } };
        var slow = browser.SendAsync("POST", Template, token, input);
        await started.Task;
        lab.Time.Advance(TimeSpan.FromSeconds(1));
        if (reinstall) await ReadAsync(await browser.SendAsync("POST", path + "/link", token, new { revision = 1 }));
        else Assert.True((bool)(await ReadAsync(await browser.SendAsync("POST", Template, token, input)))["received"]!);
        release.SetResult();
        Assert.Equal("rejected", (string?)(await ReadAsync(await slow))["published"]);

        var view = await ReadAsync(await browser.Http.GetAsync(path));
        Assert.Equal(reinstall ? "untested" : "verified", (string?)view["status"]);
        Assert.Equal(reinstall, view["test"] == null);
    }

    [Fact]
    public async Task 模板目錄登入防偽與名稱限制不會授予主題()
    {
        var item = new { name = "ce-proxmox", revision = 0 };
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("GET", Templates)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Templates, null, item)).StatusCode);
        foreach (var name in new[] { "1", "0", "YeS", "no", "True", "FALSE", "foo.yml", "../x", "a\\b", "a\n", "壹", "", "github", "x y" })
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Templates, token, new { name, revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Templates, token, new { item.name, item.revision, topic = "outside" })).StatusCode);
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 模板目錄重啟保留且異動和稽核一起提交()
    {
        var item = new { name = "ce-proxmox", revision = 0 };
        var initial = await ReadAsync(await browser.Http.GetAsync(Templates));
        Assert.Equal(3, initial["items"]!.AsArray().Count);
        var created = await ReadAsync(await browser.SendAsync("POST", Templates, token, item));
        Assert.Equal(1, (int)created["revision"]!);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", Templates, token, item)).StatusCode);
        await SignInAsync();
        var saved = await ReadAsync(await browser.Http.GetAsync(Templates));
        Assert.True(JsonNode.DeepEquals(created, saved));
        var id = (string)saved["items"]!.AsArray().Single(i => (string?)i!["name"] == item.name)!["id"]!;
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("DELETE", $"{Templates}/{id}", null, new { revision = 1 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("DELETE", $"{Templates}/{id}", token, new { revision = 0 })).StatusCode);
        var removed = await ReadAsync(await browser.SendAsync("DELETE", $"{Templates}/{id}", token, new { revision = 1 }));
        Assert.Equal(2, (int)removed["revision"]!);
        Assert.True(JsonNode.DeepEquals(initial["items"], removed["items"]));
        Assert.Equal(2L, lab.Scalar("SELECT count(*) FROM AuditEntries WHERE Action LIKE 'template.catalog.%' AND Outcome='Succeeded'"));
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 等待訂閱時另一分頁停用即中止自訂發布()
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SeedLocalAsync();
        overrides["/lab-alerts/json"] = async c =>
        {
            var response = await browser.SendAsync("PUT", "/api/test-notifications/settings", token, new { revision = 0, action = "disable" });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await c.Response.WriteAsync("{\"event\":\"open\"}\n");
        };
        var result = await browser.SendAsync("POST", Custom, token, new { topic = Topics[0], revision = 0, message = "a" });
        Assert.Equal(HttpStatusCode.Conflict, result.StatusCode);
        Assert.Empty(published);
    }

    [Fact]
    public async Task 無法解碼的代理字元回輸入錯誤()
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, Custom + "/preview")
        {
            Content = new StringContent("{\"topic\":\"lab-alerts\",\"revision\":0,\"message\":\"\\ud800\"}", System.Text.Encoding.UTF8, "application/json"),
            Headers = { { "X-CSRF-TOKEN", token } },
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Http.SendAsync(request)).StatusCode);
        Assert.Empty(ntfy.Requests);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 自訂稽核只記模式且結案失敗保留追蹤碼(bool local)
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        if (local) await SeedLocalAsync();
        else await SignInAsync();
        var old = await SendAsync(Topics[0]);
        var marker = Guid.NewGuid().ToString("N");
        var body = new { topic = Topics[0], revision = 0, message = marker };
        var result = await ReadAsync(await browser.SendAsync("POST", Custom, token, body));
        var list = await browser.Http.GetStringAsync($"/api/audit?trackingId={result["trackingId"]}");
        Assert.Contains("message.publish.custom", list);
        var id = JsonNode.Parse(list)!["entries"]![0]!["id"];
        foreach (var path in new[] { $"/api/audit/{id}", "/api/audit/export?format=json", "/api/audit/export?format=csv", "/api/audit?action=message.publish.custom" })
        {
            var content = await browser.Http.GetStringAsync(path);
            Assert.True(content.Contains("message.publish.custom") && !content.Contains(marker));
        }
        lab.ExecuteSql("CREATE TRIGGER fail BEFORE UPDATE ON AuditEntries BEGIN SELECT RAISE(ABORT,'blocked'); END");
        var failed = await ReadAsync(await browser.SendAsync("POST", Custom, token, body));
        Assert.False((bool)failed["auditSaved"]!);
        Assert.NotNull(failed["trackingId"]);
        lab.ExecuteSql("CREATE TRIGGER deny BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT,'blocked'); END");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.SendAsync("POST", Custom, token, body)).StatusCode);
        Assert.Equal(3, published.Count);
        lab.ExecuteSql("DROP TRIGGER deny; DROP TRIGGER fail;");
        foreach (var surface in new[] { lab.ReadDatabase(), lab.Log.Text, list, result.ToJsonString(), failed.ToJsonString() })
            Assert.False(surface.Contains(marker), "稽核遮罩未通過");
        lab.Settings["TestNotifications:AllowCustom"] = "false";
        await SignInAsync();
        Assert.Contains("message.publish.custom", await browser.Http.GetStringAsync($"/api/audit?trackingId={result["trackingId"]}"));
        Assert.Contains("message.publish", await browser.Http.GetStringAsync($"/api/audit?trackingId={old["trackingId"]}"));
        Assert.True((bool)(await SendAsync(Topics[0]))["received"]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 自訂與模板的兩種來源都要登入防偽及核准主題(bool local)
    {
        lab.Settings["TestNotifications:AllowCustom"] = lab.Settings["TestNotifications:AllowTemplates"] = "true";
        if (local) await SeedLocalAsync();
        else await SignInAsync();
        foreach (var suffix in new[] { "", "/preview" })
        foreach (var (path, body) in new (string, Func<string, object>)[] {
            (Custom, topic => new { topic, revision = 0, message = "a" }),
            (Template, topic => new { topic, revision = 0, templateId = "builtin-grafana", payload = new { } }) })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", path + suffix, token, body(Topics[0]))).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path + suffix, null, body(Topics[0]))).StatusCode);
            var refused = await browser.SendAsync("POST", path + suffix, token, body("outside"));
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Equal("topic", (string?)(await refused.Content.ReadFromJsonAsync<JsonNode>())!["field"]);
        }
        Assert.Empty(ntfy.Requests);
        Assert.Empty(published);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 自訂預覽不扣次且實送共用滾動配額(bool local)
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        if (local) await SeedLocalAsync();
        else await SignInAsync();
        var body = new { topic = Topics[0], revision = 0, message = "a" };
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(new { body.topic, title = "a" })).StatusCode);
        foreach (var path in new[] { Custom, Custom + "/preview" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", path, token, body)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path, null, body)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", path, token, body with { revision = 1 })).StatusCode);
        }
        for (var i = 0; i < 20; i++)
            await ReadAsync(await browser.SendAsync("POST", Custom + "/preview", token, body));
        Assert.Empty(ntfy.Requests);
        Assert.Empty((await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]!.AsArray());
        var basic = await SendAsync(Topics[0]);
        Assert.Equal("CueEchoes 測試通知", (string?)published[0]["title"]);
        Assert.Equal($"測試碼 {basic["trackingId"]}", (string?)published[0]["message"]);
        for (var i = 1; i < 5; i++)
            await ReadAsync(i % 2 == 0 ? await PostAsync(new { body.topic }) : await browser.SendAsync("POST", Custom, token, body));
        lab.Time.Advance(TimeSpan.FromSeconds(59));
        var sixth = await browser.SendAsync("POST", Custom, token, body);
        Assert.Equal(HttpStatusCode.TooManyRequests, sixth.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(1), sixth.Headers.RetryAfter?.Delta);
        Assert.Equal(5, published.Count);
        lab.Time.Advance(TimeSpan.FromSeconds(1));
        await ReadAsync(await browser.SendAsync("POST", Custom, token, body));
        lab.Settings["Writes:ReadOnly"] = "true";
        await SignInAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync("POST", Custom, token, body)).StatusCode);
        Assert.Empty(ntfy.Requests);
    }

    [Theory]
    [InlineData("early", false)]
    [InlineData("noise", false)]
    [InlineData("missing", false)]
    [InlineData("wrong", false)]
    [InlineData("disconnect", false)]
    [InlineData("reject", false)]
    [InlineData("timeout", false)]
    [InlineData("early", true)]
    [InlineData("noise", true)]
    [InlineData("missing", true)]
    [InlineData("wrong", true)]
    [InlineData("disconnect", true)]
    [InlineData("reject", true)]
    [InlineData("timeout", true)]
    public async Task 自訂只認本次發布的同題訊息識別碼(string scenario, bool local)
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        if (local) await SeedLocalAsync();
        else await SignInAsync();
        deliver = m => [
            Event(m).Replace("\"x\"", "\"other\""),
            Event(m).Replace("lab-alerts", "other"),
            Event(m).Replace("\"event\":\"message\"", "\"event\":\"open\""),
            Event(m).Replace("\"event\":\"message\"", "\"event\":\"keepalive\""),
            .. scenario is "noise" or "disconnect" ? Array.Empty<string>() : new[] { Event(m) },
        ];
        overrides["/"] = async c =>
        {
            if (scenario == "disconnect") subscriptions.Single().Lines.Writer.TryComplete();
            if (scenario == "reject") { c.Response.StatusCode = 403; return; }
            if (scenario == "timeout") { await Task.Delay(Timeout.Infinite, c.RequestAborted).ContinueWith(_ => { }); return; }
            await Task.Delay(60);
            await c.Response.WriteAsJsonAsync(new { id = scenario == "missing" ? "" : "x", time = 1, @event = "message",
                topic = scenario == "wrong" ? "other" : Topics[0], message = "a" });
        };
        var start = lab.Time.GetUtcNow();
        var result = await ReadAsync(await FinishAsync(browser.SendAsync("POST", Custom, token,
            new { topic = Topics[0], revision = 0, message = "a" })));
        Assert.Equal(scenario == "early", (bool)result["received"]!);
        Assert.Single(published);
        Assert.Null(published[0]["revision"]);
        if (scenario == "noise") Assert.InRange((lab.Time.GetUtcNow() - start).TotalSeconds, 10, 16);
        if (scenario == "disconnect") Assert.Contains("中斷", (string?)result["receiveReason"]);
        if (scenario == "timeout") Assert.Equal("unknown", (string?)result["published"]);
        if (scenario != "disconnect") Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref closed) == 1, 5000));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 未開放或欄位未知只禁止自訂(bool unknown)
    {
        if (unknown)
        {
            lab.Settings["TestNotifications:AllowCustom"] = "true";
            var baseline = CapabilityManifest.Load();
            lab.Configure = services => services.AddSingleton(baseline with
            {
                Operations = [.. baseline.Operations.Select(o => o.Id == "message.publish" ? o with { Request = ["topic", "message"] } : o)],
            });
            await SignInAsync();
        }
        var response = await browser.SendAsync("POST", Custom, token, new { topic = Topics[0], revision = 0, message = "a" });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(ntfy.Requests);
        Assert.True((bool)(await SendAsync(Topics[0]))["received"]!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 自訂預覽正規化且兩端點拒絕非法欄位時不連線(bool local)
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        if (local) await SeedLocalAsync();
        else await SignInAsync();
        foreach (var priority in new[] { 1, 5 })
        {
            var view = await ReadAsync(await browser.SendAsync("POST", Custom + "/preview", token,
                new { topic = Topics[0], revision = 0, title = "中文", message = "行一\r\n🙂", priority, tags = new[] { " a ", "a", "b" } }));
            Assert.Equal(priority, (int)view["priority"]!);
            Assert.Equal("行一\n🙂", (string?)view["message"]);
            Assert.Equal(["a", "b"], view["tags"]!.AsArray().Select(x => (string?)x));
        }
        var basic = await ReadAsync(await browser.SendAsync("POST", Custom + "/preview", token,
            new { topic = Topics[0], revision = 0, message = "a", tags = Array.Empty<string>() }));
        Assert.Equal(3, (int)basic["priority"]!);
        Assert.Empty(basic["tags"]!.AsArray());
        foreach (var suffix in new[] { "", "/preview" })
        foreach (var extra in new[] { "\"priority\":0", "\"priority\":6", "\"priority\":1.5", "\"priority\":\"3\"",
            "\"tags\":[1]", "\"tags\":[\"a,b\"]", "\"tags\":[\"a\\n\"]", "\"tags\":[\""+new string('中',11)+"\"]",
            "\"tags\":[\"1\",\"2\",\"3\",\"4\",\"5\",\"6\",\"7\",\"8\",\"9\"]", "\"title\":\"\\t\"",
            "\"title\":\""+new string('中',86)+"\"", "\"attach\":true", "\"headers\":{}", "\"actions\":[]",
            "\"topic\":\"lab-alerts\"", "\"message\":\"b\"", "\"click\":null", "\"title\":null" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Custom + suffix)
            {
                Content = new StringContent("{\"topic\":\"lab-alerts\",\"revision\":0,\"message\":\"a\"," + extra + "}", System.Text.Encoding.UTF8, "application/json"),
                Headers = { { "X-CSRF-TOKEN", token } },
            };
            var response = await browser.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.NotNull((await response.Content.ReadFromJsonAsync<JsonNode>())!["field"]);
        }
        foreach (var message in new[] { "", " ", "a\0", new string('中', 1366), new string('"', 4096) })
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Custom, token,
                new { topic = Topics[0], revision = 0, message })).StatusCode);
        Assert.Empty(ntfy.Requests);
    }

    private const string Icon = "https://cdn.example.com/icon.png?size=64&v=2";

    /// <summary>以原始 JSON 送出自訂通知，才能測試重複鍵與省略的欄位。</summary>
    private async Task<HttpResponseMessage> PostRawAsync(string path, string json)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
            Headers = { { "X-CSRF-TOKEN", token } },
        };
        return await browser.Http.SendAsync(request);
    }

    [Theory]
    [InlineData("", "")]
    [InlineData(",\"markdown\":false,\"icon\":\"\"", "")]
    [InlineData(",\"icon\":\"  \"", "")]
    [InlineData(",\"markdown\":true", ",\"markdown\":true")]
    [InlineData(",\"icon\":\" " + Icon + " \"", ",\"icon\":\"" + Icon + "\"")]
    [InlineData(",\"icon\":\"" + Icon + "\",\"markdown\":true", ",\"markdown\":true,\"icon\":\"" + Icon + "\"")]
    public async Task 格式與圖示只在啟用時加入上游內容(string options, string expected)
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        var (body, type) = ("", "");
        string[] headers = [];
        overrides["/"] = async c =>
        {
            (body, type, headers) = ((string)c.Items["body"]!, c.Request.ContentType!, [.. c.Request.Headers.Keys.Order()]);
            await c.Response.WriteAsync("""{"id":"x","time":1,"event":"message","topic":"lab-alerts","message":"m"}""");
        };
        const string text = """**粗體** *斜體* 🙂\n  ```\n  a `b`\n  ```""";
        var json = $$"""{"topic":"lab-alerts","revision":0,"title":"*標題*","message":"{{text}}"{{options}}}""";

        var preview = await ReadAsync(await PostRawAsync(Custom + "/preview", json));
        var result = await ReadAsync(await PostRawAsync(Custom, json));

        // 既有的編碼方式會跳脫 Emoji，位元組上限也依此計算。
        var wire = text.Replace("🙂", "\\uD83D\\uDE42");
        Assert.Equal($$"""{"topic":"lab-alerts","title":"*標題*","message":"{{wire}}","priority":3,"tags":[]{{expected}}}""", body);
        Assert.Equal("application/json; charset=utf-8", type);
        Assert.Equal(["Authorization", "Content-Type", "Host", "traceparent", "Transfer-Encoding"], headers);
        // 預覽與上游內容一致，使用者確認的就是送出的內容。
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(body), preview));
        Assert.Equal("accepted", (string?)result["published"]);
        Assert.Single(published);
    }

    [Fact]
    public async Task 圖示網址與前端使用相同測例()
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        foreach (var item in JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "iconUrls.json")))!.AsArray())
        {
            var response = await browser.SendAsync("POST", Custom + "/preview", token,
                new { topic = Topics[0], revision = 0, message = "a", icon = (string)item!["input"]! });
            var body = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
            var expected = (string?)item["icon"];
            Assert.True((expected is null ? HttpStatusCode.BadRequest : HttpStatusCode.OK, expected is null ? "icon" : null, expected)
                == (response.StatusCode, (string?)body["field"], (string?)body["icon"]), item.ToJsonString());
        }
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 兩端點拒絕錯誤的格式與圖示且不連線到圖片來源()
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        using var images = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        images.Start();
        var local = $"https://127.0.0.1:{((IPEndPoint)images.LocalEndpoint).Port}/a.png";
        foreach (var suffix in new[] { "", "/preview" })
        {
            foreach (var (extra, field) in new[] {
                ("\"markdown\":null", "markdown"), ("\"markdown\":\"true\"", "markdown"), ("\"markdown\":1", "markdown"),
                ("\"markdown\":true,\"markdown\":true", "body"), ("\"Markdown\":true", "body"),
                ("\"icon\":null", "icon"), ("\"icon\":1", "icon"), ("\"icon\":[]", "icon"), ("\"icon\":\"\",\"icon\":\"\"", "body"),
                ("\"icon\":\"http://cdn.example.com/a.png\"", "icon"), ("\"icon\":\"https://a:b@cdn.example.com/a.png\"", "icon"),
                ("\"icon\":\"https:///a.png\"", "icon"), ("\"icon\":\"https://cdn.example.com/a\\u0000.png\"", "icon") })
            {
                var response = await PostRawAsync(Custom + suffix, $$"""{"topic":"lab-alerts","revision":0,"message":"a",{{extra}}}""");
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                var problem = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
                Assert.Equal(field, (string?)problem["field"]);
                Assert.Equal(field == "icon", ((string?)problem["title"])!.Contains("https://"));
                Assert.DoesNotContain("example.com", problem.ToJsonString());
            }
        }
        Assert.Empty(ntfy.Requests);

        var accepted = new { topic = Topics[0], revision = 0, message = "a", icon = local };
        await ReadAsync(await browser.SendAsync("POST", Custom + "/preview", token, accepted));
        await ReadAsync(await browser.SendAsync("POST", Custom, token, accepted));
        Assert.Single(published);
        Assert.False(images.Pending());
    }

    [Fact]
    public async Task 含圖示與跳脫的完整內容以四千零九十六位元組為界()
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        const string text = "**繁中** 🙂\n```\n\"a\\b\"\n```\n";
        var options = new System.Text.Json.JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { topic = Topics[0], title = "", message = text, priority = 3, tags = Array.Empty<string>(), markdown = true, icon = Icon }, options).Length;
        foreach (var (extra, status) in new[] { (0, HttpStatusCode.OK), (1, HttpStatusCode.BadRequest) })
        foreach (var suffix in new[] { "/preview", "" })
        {
            var response = await browser.SendAsync("POST", Custom + suffix, token,
                new { topic = Topics[0], revision = 0, message = text + new string('a', 4096 - size + extra), markdown = true, icon = Icon });
            Assert.Equal(status, response.StatusCode);
            if (extra == 1) Assert.Equal("message", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["field"]);
        }
        Assert.Single(published);
    }

    [Theory]
    [InlineData("succeeded")]
    [InlineData("failed")]
    [InlineData("unknown")]
    public async Task 稽核只記格式與有無圖示(string outcome)
    {
        lab.Settings["TestNotifications:AllowCustom"] = "true";
        await SignInAsync();
        var marker = Guid.NewGuid().ToString("N");
        overrides["/"] = async c =>
        {
            if (outcome == "failed") c.Response.StatusCode = 403;
            if (outcome == "unknown") c.Response.StatusCode = 502;
            await c.Response.WriteAsync(outcome == "succeeded" ? """{"id":"x","time":1,"event":"message","topic":"lab-alerts","message":"m"}""" : "{}");
        };
        var surfaces = new List<string>();
        foreach (var (markdown, icon) in new (bool, string)[] { (true, $"https://{marker}.example.com/a.png"), (false, "") })
        {
            var result = await ReadAsync(await FinishAsync(browser.SendAsync("POST", Custom, token,
                new { topic = Topics[0], revision = 0, title = marker, message = marker, markdown, icon })));
            surfaces.Add(result.ToJsonString());
            var list = await browser.Http.GetFromJsonAsync<JsonNode>($"/api/audit?trackingId={result["trackingId"]}");
            var entry = Assert.Single(list!["entries"]!.AsArray())!;
            Assert.Equal((outcome, markdown, icon != ""), ((string?)entry["outcome"], (bool?)entry["markdown"], (bool?)entry["hasIcon"]));
            surfaces.Add(await browser.Http.GetStringAsync($"/api/audit/{entry["id"]}"));
        }
        await FinishAsync(PostAsync(new { topic = Topics[0] }));
        var json = await browser.Http.GetStringAsync("/api/audit/export?format=json");
        var csv = await browser.Http.GetStringAsync("/api/audit/export?format=csv");
        // 基本通知沒有這兩個選項，不記成關閉。
        Assert.Equal([(null, null), (false, false), (true, true)], JsonNode.Parse(json)!.AsArray().Select(r => ((bool?)r!["markdown"], (bool?)r["hasIcon"])));
        Assert.Equal(["\"markdown\",\"hasIcon\"", "\"\",\"\"", "\"false\",\"false\"", "\"true\",\"true\""],
            csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Select(line => string.Join(',', line.Split(',')[^2..])));
        foreach (var surface in surfaces.Concat([json, csv, lab.ReadDatabase(), lab.Log.Text]))
            Assert.False(surface.Contains(marker), "找得到通知內容或圖示網址");
    }

    [Fact]
    public async Task 舊稽核升級後格式與圖示維持未知()
    {
        await using var db = await lab.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20270101221701_AddRelay");
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM pragma_table_info('AuditEntries') WHERE name IN ('Markdown','HasIcon')"));
        var now = lab.Time.GetUtcNow().ToUnixTimeMilliseconds();
        lab.ExecuteSql($"INSERT INTO AuditEntries(Id,TrackingId,Actor,Action,Username,Topic,StartedAt,CompletedAt,Outcome,Received) VALUES(1,'OLD','admin','message.publish.custom','sender','lab-alerts',{now},{now},'Succeeded',1)");
        await migrator.MigrateAsync();

        var entry = (await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit/1"))!;
        Assert.Equal(("OLD", "succeeded", true), ((string?)entry["trackingId"], (string?)entry["outcome"], (bool?)entry["received"]));
        Assert.True(entry.AsObject().ContainsKey("markdown") && entry["markdown"] is null && entry["hasIcon"] is null);
        // 舊版程式不認得新欄位，寫入時省略也要成功。
        lab.ExecuteSql($"INSERT INTO AuditEntries(TrackingId,Actor,Action,Username,StartedAt,Outcome) VALUES('BACK','admin','message.publish','sender',{now},'Pending')");
        Assert.Equal(2L, lab.Scalar("SELECT count(*) FROM AuditEntries WHERE Markdown IS NULL AND HasIcon IS NULL"));
    }

    private const string TemplatePayload = """{"status":"firing","title":"節點", "message":"1.0","markdown":false,"icon":"https://event.example.com/a.png","X-Icon":"b"}""";

    /// <summary>組合模板請求，選項放在事件之外。</summary>
    private static string TemplateJson(string options, string payload = TemplatePayload) =>
        $$"""{"topic":"lab-alerts","revision":0,"templateId":"builtin-grafana"{{options}},"payload":{{payload}}}""";

    [Theory]
    [InlineData("", null, null)]
    [InlineData(",\"markdown\":false,\"icon\":\" \"", null, null)]
    [InlineData(",\"markdown\":true", "true", null)]
    [InlineData(",\"icon\":\" " + Icon + " \"", null, Icon)]
    [InlineData(",\"markdown\":true,\"icon\":\"" + Icon + "\"", "true", Icon)]
    public async Task 模板的格式與圖示只以固定標頭送出(string options, string? markdown, string? icon)
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        var (body, headers) = ("", new Dictionary<string, string>());
        var calls = 0;
        overrides["/lab-alerts"] = async c =>
        {
            calls++;
            (body, headers) = ((string)c.Items["body"]!, c.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString()));
            await c.Response.WriteAsync("""{"id":"abc","time":1,"event":"message","topic":"lab-alerts","message":"ok"}""");
        };
        var preview = await ReadAsync(await PostRawAsync(Template + "/preview", TemplateJson(options)));
        Assert.Equal((markdown != null, icon), ((bool)preview["markdown"]!, (string?)preview["icon"]));
        Assert.Equal(0, calls);

        var result = await ReadAsync(await FinishAsync(PostRawAsync(Template, TemplateJson(options))));
        Assert.Equal(1, calls);
        // 事件逐字保留，內含的同名鍵不會成為標頭。
        Assert.Equal(TemplatePayload, body);
        Assert.Equal((markdown, icon, "grafana"), (headers.GetValueOrDefault("X-Markdown"), headers.GetValueOrDefault("X-Icon"), headers["X-Template"]));
        string[] added = [.. markdown is null ? Array.Empty<string>() : ["X-Markdown"], .. icon is null ? Array.Empty<string>() : ["X-Icon"]];
        Assert.Equal(new[] { "Authorization", "Content-Type", "Host", "traceparent", "Content-Length", "X-Template" }.Concat(added).Order(), headers.Keys.Order());

        var entry = (await browser.Http.GetFromJsonAsync<JsonNode>($"/api/audit?trackingId={result["trackingId"]}"))!["entries"]![0]!;
        Assert.Equal((markdown != null, icon != null), ((bool?)entry["markdown"], (bool?)entry["hasIcon"]));
        foreach (var surface in new[] { result.ToJsonString(), lab.ReadDatabase(), lab.Log.Text })
            Assert.False(surface.Contains("cdn.example.com") || surface.Contains("event.example.com"), "找得到圖示網址");
    }

    [Fact]
    public async Task 模板的圖示沿用相同測例且非ASCII網址編碼後送出()
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        foreach (var item in JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "iconUrls.json")))!.AsArray())
        {
            var response = await browser.SendAsync("POST", Template + "/preview", token,
                new { topic = Topics[0], revision = 0, templateId = "builtin-grafana", payload = new { }, icon = (string)item!["input"]! });
            var body = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
            var expected = (string?)item["icon"];
            Assert.True((expected is null ? HttpStatusCode.BadRequest : HttpStatusCode.OK, expected is null ? "icon" : null, expected)
                == (response.StatusCode, (string?)body["field"], (string?)body["icon"]), item.ToJsonString());
        }
        Assert.Empty(ntfy.Requests);

        var sent = "";
        overrides["/lab-alerts"] = async c =>
        {
            sent = c.Request.Headers["X-Icon"].ToString();
            await c.Response.WriteAsync("""{"id":"abc","time":1,"event":"message","topic":"lab-alerts","message":"ok"}""");
        };
        const string icon = "https://例え.example.com/圖.png";
        await ReadAsync(await FinishAsync(PostRawAsync(Template, TemplateJson($",\"icon\":\"{icon}\""))));
        Assert.Equal($"=?UTF-8?B?{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(icon))}?=", sent);
    }

    [Fact]
    public async Task 模板選項錯型或未經實測時兩端點都拒絕()
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        await SignInAsync();
        foreach (var suffix in new[] { "", "/preview" })
        foreach (var (options, field) in new[] {
            (",\"markdown\":null", "markdown"), (",\"markdown\":\"true\"", "markdown"), (",\"markdown\":1", "markdown"),
            (",\"icon\":null", "icon"), (",\"icon\":1", "icon"), (",\"icon\":\"http://cdn.example.com/a.png\"", "icon"),
            (",\"markdown\":true,\"markdown\":true", "payload"), (",\"Markdown\":true", "payload"), (",\"X-Icon\":\"a\"", "payload"), (",\"click\":\"a\"", "payload") })
        {
            var response = await PostRawAsync(Template + suffix, TemplateJson(options));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
            Assert.Equal(field, (string?)problem["field"]);
            Assert.DoesNotContain("example.com", problem.ToJsonString());
        }
        Assert.Equal(["markdown", "icon"], (await ReadAsync(await browser.Http.GetAsync(Templates)))["options"]!.AsArray().Select(o => (string)o!));
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 未經實測的選項停用時仍可試送模板()
    {
        lab.Settings["TestNotifications:AllowTemplates"] = "true";
        var baseline = CapabilityManifest.Load();
        lab.Configure = services => services.AddSingleton(baseline with
        {
            Templates = baseline.Templates! with { OptionHeaders = new Dictionary<string, string> { ["markdown"] = "X-Markdown" } },
        });
        await SignInAsync();
        Assert.Equal(["markdown"], (await ReadAsync(await browser.Http.GetAsync(Templates)))["options"]!.AsArray().Select(o => (string)o!));
        foreach (var suffix in new[] { "", "/preview" })
        {
            var response = await PostRawAsync(Template + suffix, TemplateJson($",\"icon\":\"{Icon}\""));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var problem = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
            Assert.Equal("icon", (string?)problem["field"]);
            Assert.Contains("尚未確認", (string?)problem["title"]);
        }
        Assert.Empty(ntfy.Requests);
        overrides["/lab-alerts"] = c => c.Response.WriteAsync("""{"id":"abc","time":1,"event":"message","topic":"lab-alerts","message":"ok"}""");
        var result = await ReadAsync(await FinishAsync(PostRawAsync(Template, TemplateJson(",\"markdown\":true"))));
        Assert.Equal("accepted", (string?)result["published"]);
        // 停用的選項沒有紀錄可言，不記成關閉。
        var entry = (await browser.Http.GetFromJsonAsync<JsonNode>($"/api/audit?trackingId={result["trackingId"]}"))!["entries"]![0]!;
        Assert.Equal((true, null), ((bool?)entry["markdown"], (bool?)entry["hasIcon"]));
    }

    /// <summary>設定四個測試主題、兩個一般帳號並登入。</summary>
    public async Task InitializeAsync()
    {
        ntfy = await FakeNtfy.StartAsync();
        ntfy.Respond = RespondAsync;
        lab.Settings["Ntfy:Url"] = ntfy.Url;
        lab.Settings["Ntfy:TokenFile"] = lab.WriteSecret("ntfy", AdminToken);
        lab.Settings["TestNotifications:PublisherTokenFile"] = lab.WriteSecret("publisher", PublisherToken);
        lab.Settings["TestNotifications:SubscriberTokenFile"] = lab.WriteSecret("subscriber", SubscriberToken);
        for (var i = 0; i < Topics.Length; i++)
            lab.Settings[$"TestNotifications:Topics:{i}"] = Topics[i];
        lab.Settings["Writes:SendTest"] = "true";
        await SignInAsync();
    }

    /// <summary>停止後台與替身。</summary>
    public async Task DisposeAsync()
    {
        foreach (var (_, lines) in subscriptions)
            lines.Writer.TryComplete();
        await lab.DisposeAsync();
        await ntfy.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(AllTopics))]
    public async Task 接收端收到相符的測試碼才確認送達(string topic)
    {
        var result = await SendAsync(topic);

        Assert.Equal((topic, "accepted", true), ((string?)result["topic"], (string?)result["published"], (bool)result["received"]!));
        var code = (string)result["trackingId"]!;
        var message = Assert.Single(published);
        Assert.Equal(["message", "title", "topic"], message.AsObject().Select(p => p.Key).Order());
        Assert.Equal("CueEchoes 測試通知", (string?)message["title"]);
        Assert.Equal((topic, $"測試碼 {code}"), ((string?)message["topic"], (string?)message["message"]));

        // 先訂閱再發布，兩者各用自己的憑證，管理 Token 不參與收發。
        var probes = ntfy.Requests.Where(r => r.Path is "/" || r.Path.EndsWith("/json")).ToArray();
        Assert.Equal([($"/{topic}/json", $"Bearer {SubscriberToken}"), ("/", $"Bearer {PublisherToken}")], probes);
    }

    [Theory]
    [MemberData(nameof(AllTopics))]
    public async Task 收到錯誤的測試碼時不確認送達(string topic)
    {
        deliver = message =>
        [
            Event(new JsonObject { ["topic"] = topic, ["message"] = "測試碼 000000000000" }),
            // 內容含有測試碼但不完全相同，或來自其他主題，都不是當次送出的那一則。
            Event(new JsonObject { ["topic"] = topic, ["message"] = $"轉寄：{message["message"]}" }),
            Event(new JsonObject { ["topic"] = "other", ["message"] = (string?)message["message"] }),
            """{"event":"keepalive"}""", "[]", "not json", """{"event":"message","event":"message"}""", """{"event":1}""",
        ];

        var result = await SendAsync(topic, wait: true);

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("測試碼都不相符", (string?)result["receiveReason"]);
    }

    [Theory]
    [MemberData(nameof(AllTopics))]
    public async Task 等待逾時不確認送達(string topic)
    {
        deliver = _ => [];

        var result = await SendAsync(topic, wait: true);

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("10 秒內沒有收到", (string?)result["receiveReason"]);
        Assert.Equal(("succeeded", false), await ReadAuditAsync());
        // 訂閱不會自行結束，沒有中斷就會一直佔用 ntfy 的連線。
        Assert.True(SpinWait.SpinUntil(() => Volatile.Read(ref closed) == 1, TimeSpan.FromSeconds(5)), "訂閱沒有中斷。");
    }

    [Fact]
    public async Task 訂閱被拒絕但內容停住時仍會放棄並發布()
    {
        overrides["/lab-alerts/json"] = async context =>
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsync("{");
            await context.Response.Body.FlushAsync();
            await Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });
        };

        var result = await SendAsync("lab-alerts").WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("逾時", (string?)result["receiveReason"]);
    }

    [Fact]
    public async Task 沒有確認訂閱開始時不等待收件()
    {
        overrides["/lab-alerts/json"] = context => context.Response.WriteAsync("""{"event":"keepalive"}""" + "\n");

        var result = await SendAsync("lab-alerts");

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("沒有確認訂閱", (string?)result["receiveReason"]);
    }

    [Theory]
    [MemberData(nameof(AllTopics))]
    public async Task 上游離線時視為沒有送出(string topic)
    {
        overrides["/"] = overrides[$"/{topic}/json"] = context => { context.Abort(); return Task.CompletedTask; };
        await GetViewAsync();
        await ntfy.DisposeAsync();

        // 剛查過的狀態仍可使用，因此會走到發送帳號的檢查才發現離線。
        var response = await PostAsync(new { topic });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("無法連線", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["title"]);
        Assert.Empty(published);
        Assert.Empty((await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]!.AsArray());
    }

    [Fact]
    public async Task 四個主題發布逾時且沒有收到時結果都是未知且不重送()
    {
        // 逾時以實際時間計算，四個主題同時進行。
        deliver = _ => [];
        overrides["/"] = context => Task.Delay(Timeout.Infinite, context.RequestAborted).ContinueWith(_ => { });

        var sending = Topics.Select(topic => PostAsync(new { topic })).ToArray();
        await Task.WhenAny(Task.WhenAll(sending), Task.Delay(TimeSpan.FromSeconds(6)));
        var results = await Task.WhenAll((await FinishAsync(Task.WhenAll(sending))).Select(ReadAsync));

        Assert.All(results, result =>
        {
            Assert.Equal(("unknown", false), ((string?)result["published"], (bool)result["received"]!));
            Assert.Contains("逾時", (string?)result["publishReason"]);
        });
        Assert.Equal(Topics, published.Select(m => (string?)m["topic"]).Order());
        Assert.Equal(("unknown", false), await ReadAuditAsync());
    }

    [Fact]
    public async Task 沒有收到發布回應但接收端收到時可以確認已接受()
    {
        overrides["/"] = context => { context.Abort(); return Task.CompletedTask; };

        var result = await SendAsync("lab-alerts");

        Assert.Equal(("accepted", true), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("接收端已經收到", (string?)result["publishReason"]);
        Assert.Single(published);
        Assert.Equal(("succeeded", true), await ReadAuditAsync());
    }

    [Theory]
    [InlineData("{\"topic\":\"todo\"}")]
    [InlineData("{\"topic\":\"LAB-ALERTS\"}")]
    [InlineData("{\"topic\":\"lab-alerts,todo\"}")]
    [InlineData("{\"topic\":\"\"}")]
    [InlineData("{\"topic\":null}")]
    [InlineData("{}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"message\":\"自訂內容\"}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"title\":\"標題\"}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"click\":\"https://example.com\"}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"attach\":\"https://example.com/a.png\"}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"actions\":[]}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"markdown\":true}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"icon\":\"https://example.com/a.png\"}")]
    [InlineData("{\"topic\":\"lab-alerts\",\"url\":\"http://169.254.169.254\"}")]
    [InlineData("[]")]
    public async Task 非清單主題或額外欄位都拒絕且不連到上游(string body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/test-notifications")
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            Headers = { { "X-CSRF-TOKEN", token } },
        };

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.Http.SendAsync(request)).StatusCode);

        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 一分鐘內第六次回429且不發布()
    {
        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await PostAsync(new { topic = "lab-alerts" })).StatusCode);
            lab.Time.Advance(TimeSpan.FromSeconds(10));
        }

        // 第一次在 50 秒前，還要等 10 秒。登出後重新登入也不會重新計算。
        await browser.SendAsync("DELETE", "/api/session", token);
        await LogInAsync();
        var sixth = await PostAsync(new { topic = "lab-home" });
        Assert.Equal(HttpStatusCode.TooManyRequests, sixth.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(10), sixth.Headers.RetryAfter!.Delta);
        Assert.Equal(5, published.Count);

        lab.Time.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(new { topic = "lab-home" })).StatusCode);
        // 只空出一次額度，不會在整分鐘時全部恢復。
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(new { topic = "lab-home" })).StatusCode);
        Assert.Equal(6, published.Count);
    }

    [Fact]
    public async Task 同時送出六次也只發布五次()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => PostAsync(new { topic = "lab-alerts" })));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.TooManyRequests);
        Assert.Equal(5, published.Count);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid")]
    [InlineData("rejected")]
    [InlineData("admin")]
    [InlineData("denied")]
    public async Task 接收端不能使用時仍發布但說明沒有驗證送達(string problem)
    {
        var expected = problem switch
        {
            "missing" or "invalid" => "TestNotifications:SubscriberTokenFile",
            "rejected" => "HTTP 401",
            "admin" => "屬於管理員",
            _ => "HTTP 403",
        };
        if (problem == "missing")
            lab.Settings["TestNotifications:SubscriberTokenFile"] = "";
        if (problem == "invalid")
            lab.WriteSecret("subscriber", "not a token");
        if (problem == "rejected")
            lab.WriteSecret("subscriber", "tk_revoked0000000000000000000000");
        if (problem == "admin")
            lab.WriteSecret("subscriber", AdminToken);
        if (problem == "denied")
            overrides["/lab-alerts/json"] = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        await SignInAsync();

        var result = await SendAsync("lab-alerts");

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains(expected, (string?)result["receiveReason"]);
        Assert.Single(published);
    }

    [Theory]
    [InlineData("missing", "TestNotifications:PublisherTokenFile")]
    [InlineData("rejected", "HTTP 401")]
    [InlineData("admin", "屬於管理員")]
    public async Task 發送帳號不符要求時不發布(string problem, string expected)
    {
        lab.WriteSecret("publisher", problem switch { "missing" => "", "rejected" => "tk_revoked0000000000000000000000", _ => AdminToken });

        var response = await PostAsync(new { topic = "lab-alerts" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains(expected, (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["title"]);
        Assert.Empty(published);
    }

    [Fact]
    public async Task 更換收發檔案後不必等拒絕冷卻或重新啟動()
    {
        lab.WriteSecret("publisher", $"tk_{Guid.NewGuid():N}"[..32]);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(new { topic = Topics[0] })).StatusCode);
        Assert.Empty(published);

        lab.WriteSecret("publisher", PublisherToken);
        lab.WriteSecret("subscriber", $"tk_{Guid.NewGuid():N}"[..32]);
        var first = await SendAsync(Topics[0]);
        Assert.Equal("accepted", (string?)first["published"]);
        Assert.False((bool)first["received"]!);

        lab.WriteSecret("subscriber", SubscriberToken);
        var second = await SendAsync(Topics[0]);
        Assert.True((bool)second["received"]!);
        Assert.Equal(2, published.Count);
        Assert.Equal("CueEchoes 測試通知", (string?)published[1]["title"]);
        Assert.Equal($"測試碼 {second["trackingId"]}", (string?)published[1]["message"]);
    }

    [Fact]
    public async Task 被拒絕的測試憑證一分鐘內不再送出()
    {
        lab.WriteSecret("publisher", "tk_revoked0000000000000000000000");

        await PostAsync(new { topic = "lab-alerts" });
        await PostAsync(new { topic = "lab-alerts" });

        // ntfy 對每個位址只容許約 30 次驗證失敗，用完會影響同一台主機的其他服務。
        Assert.Single(ntfy.Requests, r => r.Authorization == "Bearer tk_revoked0000000000000000000000");
        // 管理 Token 分開計算，不受影響。
        Assert.Equal(200, (int)(await browser.SendAsync("GET", "/api/status")).StatusCode);
    }

    [Fact]
    public async Task 發布被拒絕時不等待收件()
    {
        overrides["/"] = context => { context.Response.StatusCode = 403; return context.Response.WriteAsync("""{"code":40301}"""); };

        var result = await SendAsync("lab-alerts");

        Assert.Equal(("rejected", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("HTTP 403", (string?)result["publishReason"]);
        Assert.Equal(("failed", false), await ReadAuditAsync());
    }

    [Fact]
    public async Task 等待期間接收端斷線時說明原因()
    {
        deliver = _ => { subscriptions.Single().Lines.Writer.Complete(); return []; };

        var result = await SendAsync("lab-alerts");

        Assert.False((bool)result["received"]!);
        Assert.Contains("中斷", (string?)result["receiveReason"]);
    }

    [Fact]
    public async Task 稽核寫不進去時不發布()
    {
        lab.ExecuteSql("DROP TABLE AuditEntries");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync(new { topic = "lab-alerts" })).StatusCode);

        Assert.Empty(published);
    }

    [Fact]
    public async Task 稽核只有發送帳號主題與結果且各處都沒有憑證()
    {
        var result = await SendAsync("lab-alerts");
        var audit = await browser.Http.GetStringAsync("/api/audit");
        var entry = JsonNode.Parse(audit)!["entries"]![0]!;

        Assert.Equal(("message.publish", "probe-sender", "lab-alerts", "succeeded", (string?)result["trackingId"], true),
            ((string?)entry["action"], (string?)entry["username"], (string?)entry["topic"], (string?)entry["outcome"], (string?)entry["trackingId"], (bool)entry["received"]!));
        // 帳號資料的回應含有明文 Token，因此也檢查替身回傳的那一枚。
        foreach (var secret in new[] { AdminToken, PublisherToken, SubscriberToken, "tk_listed00000000000000000000000" })
            Assert.False(new[] { audit, result.ToJsonString(), lab.ReadDatabase(), lab.Log.Text }.Any(text => text.Contains(secret)), "找得到明文憑證。");
        Assert.DoesNotContain("測試碼 ", lab.ReadDatabase());
        foreach (var path in new[] { "/api/audit/1", "/api/audit/export?format=json", "/api/audit/export?format=csv" })
        {
            var content = await browser.Http.GetStringAsync(path);
            Assert.False(new[] { AdminToken, PublisherToken, SubscriberToken, "測試碼 " }.Any(content.Contains), "稽核回應含有憑證或本文。");
        }
    }

    [Theory]
    [InlineData("Writes:SendTest", "Writes:SendTest")]
    [InlineData("TestNotifications:Topics", "TestNotifications:Topics")]
    [InlineData("version", "版本")]
    public async Task 沒有開放或無法驗證上游時停用並說明原因(string problem, string reason)
    {
        if (problem == "version")
            overrides["/v1/version"] = context => context.Response.WriteAsync("""{"version":"2.40.0","commit":"87a5e53","date":""}""");
        foreach (var key in lab.Settings.Keys.Where(k => k.StartsWith(problem)).ToArray())
            lab.Settings.Remove(key);
        await SignInAsync();

        Assert.Contains(reason, (string?)(await GetViewAsync())["disabledReason"]);

        var response = await PostAsync(new { topic = "lab-alerts" });
        Assert.Equal(problem == "TestNotifications:Topics" ? HttpStatusCode.BadRequest : HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(published);
    }

    [Fact]
    public async Task 綁定資料表可升降級且不改動既有帳號或呼叫上游()
    {
        await using var db = await lab.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();
        var migrator = db.GetService<IMigrator>();
        var admin = (await db.Users.SingleAsync()).Id;
        await migrator.MigrateAsync("20261227110905_AddTopicCatalog");
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE name='TemplateNames'"));
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE name='NotificationSettings'"));
        await migrator.MigrateAsync();
        Assert.Equal(1L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE name='TemplateNames'"));
        Assert.Equal(1L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE name='NotificationSettings'"));
        Assert.Equal(admin, (await db.Users.AsNoTracking().SingleAsync()).Id);
        Assert.Empty(ntfy.Requests);
    }

    [Fact]
    public async Task 候選等待收件不鎖帳號且和基本試送共用配額()
    {
        lab.Settings["DataProtection:Path"] = Path.Combine(Path.GetDirectoryName(lab.DatabasePath)!, "keys");
        lab.Settings["Writes:CreateUser"] = "true";
        await SignInAsync();
        var keys = lab.Services.GetRequiredService<IDataProtectionProvider>();
        var origin = new Uri(ntfy.Url).GetLeftPart(UriPartial.Authority);
        var job = new NotificationBinding
        {
            Id = Guid.NewGuid(), Origin = origin, Actor = "admin", RequestId = "pending", Fingerprint = "", State = "pending",
            Topics = [new() { Topic = Topics[0] }],
        };
        foreach (var (role, user, value) in new[] { ("publisher", "probe-sender", PublisherToken), ("subscriber", "probe-receiver", SubscriberToken) })
            job.Credentials.Add(new()
            {
                Role = role, Username = user, TokenId = NtfyToken.Identify(value),
                ProtectedValue = keys.CreateProtector("CueEchoes.TestNotifications.v1", origin, role, user).Protect(value),
            });
        await using var db = await lab.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();
        db.NotificationBindings.Add(job);
        db.NotificationSettings.Add(new() { Source = "files", Candidate = job.Id, Enabled = true });
        await db.SaveChangesAsync();
        overrides["/v1/users"] = context => context.Response.WriteAsync(context.Request.Method == "POST" ? """{"success":true}""" : """
            [{"username":"probe-sender","role":"user","grants":[{"topic":"lab-alerts","permission":"write-only"}]},
             {"username":"probe-receiver","role":"user","grants":[{"topic":"lab-alerts","permission":"read-only"}]},
             {"username":"*","role":"anonymous","default_access":"deny-all"}]
            """);
        for (var i = 0; i < 4; i++) await SendAsync(Topics[0]);
        var sent = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        deliver = message => { sent.SetResult(message); return []; };
        var path = $"/api/test-notifications/setup/{job.Id}";
        var verify = browser.SendAsync("POST", path + "/verify", token, new { topic = Topics[0], revision = 0 });
        await Task.WhenAny(verify, sent.Task).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(verify.IsCompleted);
        var management = await browser.SendAsync("POST", "/api/users", token,
            new { username = "separate", password = Guid.NewGuid().ToString("N") }).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(HttpStatusCode.OK, management.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostAsync(new { topic = Topics[0] })).StatusCode);
        foreach (var (_, lines) in subscriptions) lines.Writer.TryWrite(Event(await sent.Task));
        Assert.True((bool)(await ReadAsync(await verify))["received"]!);
        Assert.Equal(5, published.Count);
        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync("POST", path + "/cancel", token, new { revision = 1 })).StatusCode);
        Assert.Equal("files", (string?)(await ReadAsync(await browser.SendAsync("GET", "/api/test-notifications/settings")))["source"]);
    }

    // 使用相同替身帳號建立已啟用的本機來源，讓兩種模式共用驗收案例。
    private async Task<Guid> SeedLocalAsync()
    {
        lab.Settings["DataProtection:Path"] = Path.Combine(Path.GetDirectoryName(lab.DatabasePath)!, "keys");
        await SignInAsync();
        var keys = lab.Services.GetRequiredService<IDataProtectionProvider>();
        var origin = new Uri(ntfy.Url).GetLeftPart(UriPartial.Authority);
        var binding = new NotificationBinding
        {
            Id = Guid.NewGuid(), Origin = origin, Actor = "admin", RequestId = "seed", Fingerprint = "", State = "active",
            Topics = [new() { Topic = Topics[0], VerifiedAt = lab.Time.GetUtcNow() }, new() { Topic = "outside", VerifiedAt = lab.Time.GetUtcNow() }],
        };
        foreach (var (role, user, value) in new[] { ("publisher", "probe-sender", PublisherToken), ("subscriber", "probe-receiver", SubscriberToken) })
            binding.Credentials.Add(new BindingCredential
            {
                Role = role, Username = user, TokenId = NtfyToken.Identify(value),
                ProtectedValue = keys.CreateProtector("CueEchoes.TestNotifications.v1", origin, role, user).Protect(value),
            });
        await using var db = await lab.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();
        db.NotificationBindings.Add(binding);
        db.NotificationSettings.Add(new() { Source = "local", Active = binding.Id, Enabled = true });
        await db.SaveChangesAsync();
        return binding.Id;
    }

    [Fact]
    public async Task 本機綁定只用部署交集而且金鑰遺失或改站不回退()
    {
        var id = await SeedLocalAsync();
        await using var db = await lab.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();
        var binding = await db.NotificationBindings.Include(b => b.Credentials).SingleAsync(b => b.Id == id);
        var origin = binding.Origin;
        Assert.Equal(Topics[0], (string?)Assert.Single((await GetViewAsync())["topics"]!.AsArray()));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(new { topic = "outside" })).StatusCode);
        lab.WriteSecret("publisher", "");
        Assert.True((bool)(await SendAsync(Topics[0]))["received"]!);
        lab.WriteSecret("publisher", PublisherToken);
        var sender = binding.Credentials.Single(c => c.Role == "publisher");
        var saved = sender.ProtectedValue;
        sender.ProtectedValue = binding.Credentials.Single(c => c.Role == "subscriber").ProtectedValue;
        await db.SaveChangesAsync();
        Assert.False((await PostAsync(new { topic = Topics[0] })).IsSuccessStatusCode);
        sender.ProtectedValue = saved;
        binding.Origin = "https://other.invalid";
        await db.SaveChangesAsync();
        Assert.False((await PostAsync(new { topic = Topics[0] })).IsSuccessStatusCode);
        binding.Origin = origin;
        await db.SaveChangesAsync();
        lab.Settings["DataProtection:Path"] += "-new";
        await SignInAsync();
        Assert.False((await PostAsync(new { topic = Topics[0] })).IsSuccessStatusCode);
        Assert.Single(published);
        var settings = await ReadAsync(await browser.SendAsync("GET", "/api/test-notifications/settings"));
        Assert.Equal("review", (string?)settings["state"]);
        foreach (var content in new[] { lab.Log.Text, lab.ReadDatabase(), settings.ToJsonString() })
            Assert.False(content.Contains(PublisherToken) || content.Contains(SubscriberToken), "發現未遮罩的測試憑證");
    }

    [Fact]
    public async Task 升級保留檔案來源且主題依大小寫精確去重()
    {
        lab.Settings["TestNotifications:Topics:1"] = Topics[0];
        lab.Settings["TestNotifications:Topics:2"] = "Lab-alerts";
        await SignInAsync();
        var settings = await ReadAsync(await browser.SendAsync("GET", "/api/test-notifications/settings"));
        Assert.Equal("files", (string?)settings["source"]);
        Assert.Equal(new[] { "lab-alerts", "Lab-alerts", "lab-ups" }, settings["topics"]!.AsArray().Select(t => (string)t!));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(new { topic = "LAB-ALERTS" })).StatusCode);
        Assert.Empty(published);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("readonly")]
    [InlineData("closed")]
    [InlineData("offline")]
    [InlineData("version")]
    public async Task 精靈未設定時不開放任意試送且列出限制(string mode)
    {
        for (var i = 0; i < Topics.Length; i++)
            lab.Settings.Remove($"TestNotifications:Topics:{i}");
        if (mode == "readonly") lab.Settings["Writes:ReadOnly"] = "true";
        if (mode == "closed") lab.Settings["Writes:SendTest"] = "false";
        if (mode == "offline") lab.Settings["Ntfy:Url"] = "";
        if (mode == "version") overrides["/v1/version"] = c => c.Response.WriteAsync("""{"version":"2.40.0","commit":"87a5e53"}""");
        await SignInAsync();
        var settings = await ReadAsync(await browser.SendAsync("GET", "/api/test-notifications/settings"));
        Assert.Equal("unset", (string?)settings["source"]);
        Assert.Equal(mode == "none", (bool)settings["canVerify"]!);
        Assert.NotNull(settings["restrictions"]!["tokens.others.create"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(new { topic = Topics[0] })).StatusCode);
        Assert.Empty(published);
    }

    [Fact]
    public async Task 查詢只傳回可選的主題()
    {
        var view = await GetViewAsync();

        Assert.Equal(["disabledReason", "topics"], view.AsObject().Select(p => p.Key).Order());
        Assert.Equal(Topics, view["topics"]!.AsArray().Select(t => (string)t!));
        Assert.Null(view["disabledReason"]);
    }

    [Theory]
    [InlineData("lab-*")]
    [InlineData("lab/json")]
    [InlineData("")]
    public async Task 測試主題設定有誤時拒絕啟動(string topic)
    {
        lab.Settings["TestNotifications:Topics:0"] = topic;

        Assert.Contains("TestNotifications:Topics", (await Assert.ThrowsAsync<InvalidOperationException>(lab.StartAsync)).Message);
    }

    [Fact]
    public async Task 基本試送只用測試帳號且唯讀時不發布()
    {
        await SendAsync("lab-alerts", wait: true);
        var root = Assert.Single(ntfy.Requests, r => r.Path == "/");
        Assert.True(root.Authorization == $"Bearer {PublisherToken}");
        Assert.Single(published);

        lab.Settings["Writes:ReadOnly"] = "true";
        await SignInAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(new { topic = "lab-alerts" })).StatusCode);
        Assert.Single(published);
        Assert.DoesNotContain(ntfy.Requests, r => r.Path == "/");
    }

    [Fact]
    public async Task 未登入或沒有防偽權杖時不發布()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("GET", "/api/test-notifications")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", "/api/test-notifications", token, new { topic = "lab-alerts" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", "/api/test-notifications", null, new { topic = "lab-alerts" })).StatusCode);
        Assert.Empty(ntfy.Requests);
    }

    /// <summary>ntfy 推送的一則訊息。</summary>
    private static string Event(JsonNode message) =>
        new JsonObject { ["id"] = "x", ["event"] = "message", ["topic"] = (string?)message["topic"], ["message"] = (string?)message["message"] }.ToJsonString();

    /// <summary>依憑證與路徑回應，訂閱會保持連線直到後台離開。</summary>
    private async Task RespondAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!;
        if (path == "/")
        {
            var message = JsonNode.Parse((string)context.Items["body"]!)!;
            lock (published)
                published.Add(message);
            foreach (var line in deliver(message))
                foreach (var (_, lines) in subscriptions.Where(s => s.Path == $"/{message["topic"]}/json"))
                    lines.Writer.TryWrite(line);
        }
        if (overrides.TryGetValue(path, out var respond))
        {
            await respond(context);
            return;
        }
        if (path == "/v1/account")
        {
            var (name, role) = (string?)context.Request.Headers.Authorization switch
            {
                $"Bearer {PublisherToken}" => ("probe-sender", "user"),
                $"Bearer {SubscriberToken}" => ("probe-receiver", "user"),
                $"Bearer {AdminToken}" => ("boss", "admin"),
                _ => ("", ""),
            };
            context.Response.StatusCode = role == "" ? 401 : 200;
            await context.Response.WriteAsync($$"""{"username":"{{name}}","role":"{{role}}","tokens":[{"token":"tk_listed00000000000000000000000"}]}""");
        }
        else if (path.EndsWith("/json"))
        {
            var lines = Channel.CreateUnbounded<string>();
            subscriptions.Enqueue((path, lines));
            await context.Response.WriteAsync("""{"id":"o","event":"open"}""" + "\n");
            await context.Response.Body.FlushAsync();
            try
            {
                await foreach (var line in lines.Reader.ReadAllAsync(context.RequestAborted))
                {
                    await context.Response.WriteAsync(line + "\n");
                    await context.Response.Body.FlushAsync();
                }
            }
            catch (OperationCanceledException)
            {
                Interlocked.Increment(ref closed);
            }
        }
        else if (path == "/")
            await context.Response.WriteAsync("""{"id":"x","time":1,"event":"message","topic":"t","message":"m"}""");
        else
            await FakeNtfy.RespondNormally(context);
    }

    /// <summary>啟動並登入，重複呼叫代表重新啟動；清除啟動期間的請求。</summary>
    private async Task SignInAsync()
    {
        Assert.Null(await lab.StartAsync());
        await LogInAsync();
        ntfy.Requests.Clear();
    }

    /// <summary>以新的瀏覽器登入。</summary>
    private async Task LogInAsync()
    {
        browser = lab.Open();
        Assert.Equal(HttpStatusCode.NoContent, (await browser.LoginAsync(AdminLab.Password)).StatusCode);
        token = await browser.GetTokenAsync();
    }

    /// <summary>送出要求。</summary>
    private Task<HttpResponseMessage> PostAsync(object body) => browser.SendAsync("POST", "/api/test-notifications", token, body);

    /// <summary>送出並取得結果。wait 時持續推進時間，直到等待收件的期限過去。</summary>
    private async Task<JsonNode> SendAsync(string topic, bool wait = false)
    {
        var sending = PostAsync(new { topic });
        while (wait && !sending.IsCompleted && published.Count == 0)
            await Task.Delay(10);
        return await ReadAsync(wait ? await FinishAsync(sending) : await sending);
    }

    /// <summary>推進可控制的時間直到完成。</summary>
    private async Task<T> FinishAsync<T>(Task<T> pending)
    {
        while (!pending.IsCompleted)
        {
            // 先讓已經推送的訊息被讀取，再推進時間。
            await Task.Delay(50);
            lab.Time.Advance(TimeSpan.FromSeconds(1));
        }
        return await pending;
    }

    /// <summary>送出後一律回 200，結果在內容中。</summary>
    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    /// <summary>可選的主題與停用原因。</summary>
    private async Task<JsonNode> GetViewAsync() => (await browser.Http.GetFromJsonAsync<JsonNode>("/api/test-notifications"))!;

    /// <summary>最近一筆稽核的結果與收件狀態。</summary>
    private async Task<(string?, bool?)> ReadAuditAsync()
    {
        var entry = (await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]![0]!;
        return ((string?)entry["outcome"], (bool?)entry["received"]);
    }
}
