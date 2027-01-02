using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>從完整的後台對真實 ntfy 發送測試通知。發送與接收帳號依操作說明以官方 CLI 建立。</summary>
[Trait("Category", "Lab")]
public sealed class TestNotificationTests : IAsyncLifetime
{
    private const string Sender = "cueechoes-sender";
    private const string Receiver = "cueechoes-receiver";

    private static readonly string[] Topics = ["lab-alerts", "lab-home", "lab-nas", "lab-ups"];

    private readonly string secrets = Directory.CreateTempSubdirectory("cueechoes-probe-").FullName;
    private NtfyLab lab = null!;
    private AdminConsole console = null!;
    private string senderToken = "";
    private string receiverToken = "";

    /// <summary>建立唯寫與唯讀帳號，再啟動後台。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        senderToken = await AddAccountAsync(Sender, "write-only");
        receiverToken = await AddAccountAsync(Receiver, "read-only");
        File.WriteAllText(Path.Combine(secrets, "sender"), senderToken);
        File.WriteAllText(Path.Combine(secrets, "receiver"), receiverToken);
        console = await AdminConsole.StartAsync(lab, [
            "--TestNotifications:AllowTemplates=true",
            "--Writes:SendTest=true", "--TestNotifications:AllowCustom=true", .. Topics.Select((topic, i) => $"--TestNotifications:Topics:{i}={topic}"),
            $"--TestNotifications:PublisherTokenFile={Path.Combine(secrets, "sender")}", $"--TestNotifications:SubscriberTokenFile={Path.Combine(secrets, "receiver")}"]);
    }

    /// <summary>停止後台，刪除憑證與隔離環境。</summary>
    public async Task DisposeAsync()
    {
        await console.DisposeAsync();
        Directory.Delete(secrets, recursive: true);
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 命名模板四款輸出及同識別碼收件()
    {
        const string path = "/api/test-notifications/template";
        var register = await console.Browser.PostAsJsonAsync(path + "s", new { name = "ce-proxmox", revision = 0 });
        register.EnsureSuccessStatusCode();
        var items = (await register.Content.ReadFromJsonAsync<JsonNode>())!["items"]!.AsArray();
        var custom = (string)items.Single(t => (string?)t!["name"] == "ce-proxmox")!["id"]!;
        (string Id, object Payload, string Title, string Message, int Priority)[] cases = [.. BuiltinCases, (custom, new { title = "備份", message = "失敗", severity = "error" }, "[PVE] 備份", "失敗", 5)];
        await VerifyTemplatesAsync(cases);
        Assert.True((await console.Browser.GetFromJsonAsync<JsonNode>("/api/test-notifications/settings"))!["canTemplate"]?.GetValue<bool>());
    }

    [Fact]
    public async Task 匯出重匯的草稿安裝後通過四款命名模板流程()
    {
        const string drafts = "/api/notification-templates";
        const string yaml = "# 說明\ntitle: \"[NAS] {{ .title }} \\\"引號\\\"\"\nmessage: |\n  第一行 {{ .message }}\n\n  '第三行'\npriority: '{{ if eq .severity \"error\" }}5{{ else }}3{{ end }}'\n";
        async Task<JsonNode> PostAsync(string path, object body)
        {
            var response = await console.Browser.PostAsJsonAsync(path, body);
            Assert.True(response.IsSuccessStatusCode, $"{path} {(int)response.StatusCode}");
            return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        }
        var first = await PostAsync(drafts, new { name = "first", displayName = "", description = "", yaml, imported = true });
        var exported = await console.Browser.GetByteArrayAsync($"{drafts}/{first["id"]}/revisions/1/export");
        var draft = $"{drafts}/{(await PostAsync(drafts, new { name = "ce-export", displayName = "", description = "", yaml = System.Text.Encoding.UTF8.GetString(exported), imported = true }))["id"]}";
        var file = await console.Browser.GetByteArrayAsync($"{draft}/revisions/1/export");
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(yaml), file);

        lab.InstallTemplate("ce-export", file);
        var catalog = await PostAsync("/api/test-notifications/templates", new { name = "ce-export", revision = 0 });
        await PostAsync(draft + "/link", new { revision = 1 });
        var payload = new { title = "備份", message = "失敗", severity = "error" };
        await VerifyTemplatesAsync([.. BuiltinCases[1..], ((string)catalog["items"]!.AsArray().Single(t => (string?)t!["name"] == "ce-export")!["id"]!, payload, "[NAS] 備份 \"引號\"", "第一行 失敗\n\n'第三行'", 5)]);

        Assert.Equal("verified", (string?)(await console.Browser.GetFromJsonAsync<JsonNode>(draft))!["status"]);
        Assert.DoesNotContain("引號", await console.Browser.GetStringAsync("/api/audit/export?format=json"));
        // 修改草稿後，上游檔案沒有改變，也不再顯示為已驗證。
        var changed = await console.Browser.PutAsJsonAsync(draft, new { name = "ce-export", displayName = "", description = "", yaml = "title: 尚未安裝", revision = 1 });
        Assert.Equal("untested", (string?)(await changed.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["status"]);
        Assert.Equal(1, (int)(await console.Browser.GetFromJsonAsync<JsonNode>(draft))!["test"]!["revision"]!);
    }

    [Fact]
    public async Task 本機預覽與實際輸出一致()
    {
        static string Message(string template) => $"message: '{template.Replace("'", "''")}'";
        var proxmox = File.ReadAllText(Path.Combine(LabBase.Root, "examples/notifications/ce-proxmox.yml"));
        (string Yaml, string Payload, string State)[] cases = [
            .. new[] { "error", "warning", "info" }.Select(severity => (proxmox, $$"""{"severity":"{{severity}}","title":"備份提醒","message":"請檢查測試工作。"}""", "complete")),
            (Message("{{ .none }}|{{ .null }}|{{ .none.deep }}|{{.a.b}}"), """{"null":null,"a":{"b":"巢狀"}}""", "complete"),
            (Message("{{ .a }}|{{ .b }}|{{ .c }}|{{ .d }}|{{ .e }}|{{ .f }}|{{ .t }}"), """{"a":42,"b":36.50,"c":0.0001,"d":999999.5,"e":-3,"f":0,"t":true}""", "complete"),
            (Message("{{ if eq .none \"x\" }}a{{ else if eq .null \"x\" }}b{{ else }}c{{ end }}"), """{"null":null}""", "complete"),
            (Message("{{ if eq .x \"a\\\"}}\\\\\\t\" }}{{ if eq .y \"1\" }}內{{ end }}外{{ end }}"), """{"x":"a\"}}\\\t","y":"1"}""", "complete"),
            (Message("  前\\n<b>{{ .x }}</b> } 🙂 "), """{"x":"<script>\\n尾"}""", "complete"),
            ("title: 只有標題\r\n", "{}", "complete"),
            ("message: |\n  第一行\n  \t縮排\n  100%\n", "{}", "complete"),
            ("message: |2\n  \t縮排\n", "{}", "complete"),
            ("title: >-\r\n  折行\r\n  {{ .x }}\r\nmessage: \"第一行\\n第二行\"\r\n", """{"x":"值"}""", "complete"),
            .. new[] { "min", "low", "default", "HIGH", "max", "urgent", "''", "1", "{{ .p }}" }.Select(p => ($"title: a\npriority: {(p == "''" ? p : $"'{p}'")}", """{"p":"2"}""", "complete")),
            ("title: a\npriority: 5", "{}", "complete"),
            ("title: a\npriority: '9'", "{}", "failed"),
            ("title: a\npriority: '{{ .p }}'", """{"p":"很高"}""", "failed"),
            (Message("{{ .a.b }}"), """{"a":null}""", "failed"),
            (Message("{{ .a.b }}"), """{"a":"文字"}""", "failed"),
            (Message("{{ if eq .n \"1\" }}{{ end }}"), """{"n":1}""", "failed"),
        ];
        foreach (var (yaml, payload, state) in cases)
        {
            var checkedDraft = await console.Browser.PostAsJsonAsync("/api/notification-templates", new { name = "case-" + Guid.NewGuid().ToString("N"), displayName = "", description = "", yaml });
            var draft = (await checkedDraft.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!;
            var response = await console.Browser.PostAsJsonAsync("/api/notification-templates/validate", new { yaml = (string?)draft["yaml"], payload });
            var preview = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["preview"]!;
            Assert.True(state == (string?)preview["state"], $"{yaml} {payload}：{preview}");

            lab.InstallTemplate("ce-preview", await console.Browser.GetByteArrayAsync($"/api/notification-templates/{draft["id"]}/revisions/1/export"));
            // 範例提供的網址格式也在這裡一併確認。
            using var actual = await lab.Admin.PostAsync("/lab-preview?template=ce-preview", new StringContent(payload));
            var body = (await actual.Content.ReadFromJsonAsync<JsonNode>())!;
            Assert.True(actual.IsSuccessStatusCode == (state == "complete"), $"{yaml} {payload}：{body}");
            if (state != "complete") continue;
            // ntfy 以固定文字代替空白本文。
            var expected = ((string?)preview["title"] ?? "", (string?)preview["message"] is { Length: > 0 } text ? text : "triggered", int.Parse((string)preview["priority"]!));
            var result = ((string?)body["title"] ?? "", (string?)body["message"], (int?)body["priority"] ?? 3);
            Assert.True(expected == result, $"{yaml} {payload}\n預覽 {expected}\n實際 {result}");
        }

        // ntfy 無法解析的寫法，本機也要先擋下，不能標示為格式正確。
        string[] rejected = ["%YAML 1.2\n---\ntitle: a", "%FOO bar\n---\ntitle: a", "title: \"\\uD83D\\uDE00\"", "message: |\n  \t縮排", "\ttitle: a", "title: a\uFFFE", "title: a\uFFFF",
            "message: |\n  a\n\t\n  b", "title: a\nmessage: *x"];
        foreach (var yaml in rejected)
        {
            lab.InstallTemplate("ce-preview", System.Text.Encoding.UTF8.GetBytes(yaml));
            using var actual = await lab.Admin.PostAsync("/lab-preview?template=ce-preview", new StringContent("{}"));
            var response = await console.Browser.PostAsJsonAsync("/api/notification-templates/validate", new { yaml });
            Assert.True((actual.IsSuccessStatusCode, response.StatusCode) == (false, HttpStatusCode.BadRequest), $"{yaml}：ntfy {(int)actual.StatusCode}，本機 {(int)response.StatusCode}");
        }

        // 超過預設訊息大小時 ntfy 會拒絕，預覽另外提醒。
        foreach (var (field, size) in new[] { ("title", 4096), ("title", 4097), ("message", 4096), ("message", 4097) })
        {
            var yaml = field + ": '{{ .x }}'";
            lab.InstallTemplate("ce-preview", System.Text.Encoding.UTF8.GetBytes(yaml));
            var payload = $$"""{"x":"{{new string('a', size)}}"}""";
            using var actual = await lab.Admin.PostAsync("/lab-preview?template=ce-preview", new StringContent(payload));
            var response = await console.Browser.PostAsJsonAsync("/api/notification-templates/validate", new { yaml, payload });
            var preview = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["preview"]!;
            Assert.Equal((size == 4096, size == 4096), (actual.IsSuccessStatusCode, preview["reason"] == null));
        }
    }

    /// <summary>內建模板的固定事件與預期輸出。</summary>
    private static readonly (string Id, object Payload, string Title, string Message, int Priority)[] BuiltinCases = [
        ("builtin-grafana", new { status = "firing", title = "節點", message = "離線" }, "🚨 節點", "離線", 3),
        ("builtin-grafana", new { status = "resolved", title = "節點", message = "恢復" }, "✅ 節點", "恢復", 3),
        ("builtin-github", new { action = "opened", issue = new { number = 7, title = "task", user = new { html_url = "author" }, html_url = "link" }, repository = new { html_url = "repo" } },
            "🐛 Issue opened: #7 task", "Opened by: author\nRepository: repo\nIssue link: link", 3),
        ("builtin-alertmanager", new { status = "firing", receiver = "ops", alerts = new[] { new { labels = new { alertname = "disk", instance = "nas", severity = "high" }, startsAt = "now", generatorURL = "source", annotations = new { summary = "full" } } } },
            "🚨 Alert: disk", "Status: Firing\nReceiver: ops\nAlert: disk\nInstance: nas\nSeverity: high\nStarts at: now\n\nSummary: full\nSource: source", 3),
    ];

    /// <summary>逐一試送並確認收件、輸出與優先度。每個後台每分鐘最多五次，一次最多傳入五筆。</summary>
    private async Task VerifyTemplatesAsync((string Id, object Payload, string Title, string Message, int Priority)[] cases)
    {
        const string path = "/api/test-notifications/template";
        var ids = new HashSet<string>();
        foreach (var (id, payload, title, message, priority) in cases)
        {
            var response = await console.Browser.PostAsJsonAsync(path, new { topic = Topics[0], revision = 0, templateId = id, payload });
            response.EnsureSuccessStatusCode();
            var result = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
            Assert.True((bool)result["received"]!, id);
            var events = (await SendAsync(lab.Admin, "GET", $"/{Topics[0]}/json?poll=1&since=all")).Body!.AsArray();
            var last = events.Last()!;
            Assert.True(ids.Add((string)last["id"]!));
            Assert.True((string?)last["title"] == title, id + " 標題");
            Assert.True((string?)last["message"] == message, id + " 本文");
            Assert.Equal(priority, (int?)last["priority"] ?? 3);
        }
    }

    [Fact]
    public async Task 格式與圖示的四種組合都由訂閱事件證實()
    {
        const string path = "/api/test-notifications/custom";
        const string icon = "https://cdn.example.com/圖示.png?size=64&v=2";
        const string message = "**備份成功** 🙂\n\n- 主機：`pve01`\n\n```\n  縮排 *不變*\n```\n[說明](https://example.com)";
        var received = new List<(string Id, string Topic, string Message, string? Type, string? Icon)>();
        foreach (var (markdown, address) in new (bool, string)[] { (false, ""), (true, ""), (false, icon), (true, icon) })
        {
            // 大寫的協定名稱由後台改成小寫，否則 ntfy 會拒絕。
            var input = new { topic = Topics[0], revision = 0, title = "*標題*", message, markdown, icon = address.Replace("https", "HTTPS") };
            var response = await console.Browser.PostAsJsonAsync(path, input);
            var result = (await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!;
            Assert.Equal(("accepted", true), ((string?)result["published"], (bool)result["received"]!));

            var events = (await SendAsync(lab.Admin, "GET", $"/{Topics[0]}/json?poll=1&since=all")).Body!.AsArray();
            Assert.Equal(received.Count + 1, events.Count);
            var last = events.Last()!;
            Assert.Equal("*標題*", (string?)last["title"]);
            received.Add(((string)last["id"]!, (string)last["topic"]!, (string)last["message"]!, (string?)last["content_type"], (string?)last["icon"]));
        }
        Assert.Equal(4, received.Select(r => r.Id).Distinct().Count());
        Assert.All(received, r => Assert.Equal((Topics[0], message), (r.Topic, r.Message)));
        Assert.Equal([(null, null), ("text/markdown", null), (null, icon), ("text/markdown", icon)], received.Select(r => (r.Type, r.Icon)));

        var audit = await console.Browser.GetStringAsync("/api/audit/export?format=json");
        Assert.DoesNotContain("cdn.example.com", audit + console.Log);
        Assert.Equal([(true, true), (false, true), (true, false), (false, false)],
            JsonNode.Parse(audit)!.AsArray().Select(r => ((bool)r!["markdown"]!, (bool)r["hasIcon"]!)));
    }

    [Fact]
    public async Task 自訂通知完整四千零九十六位元組不轉附件()
    {
        const string path = "/api/test-notifications/custom";
        var topic = Topics[0];
        var title = "中文";
        var priority = 5;
        string[] tags = ["backup", "ok"];
        var message = new string('中', 1300) + "\n🙂";
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { topic, title, message, priority, tags }, options).Length;
        message += new string('a', 4096 - size);
        var response = await console.Browser.PostAsJsonAsync(path, new { topic, revision = 0, title, message, priority, tags });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.Equal("accepted", (string?)result["published"]);
        Assert.True((bool)result["received"]!);
        var events = (await SendAsync(lab.Admin, "GET", $"/{topic}/json?poll=1&since=all")).Body!.AsArray();
        Assert.Single(events.Select(_ => true));
        var item = events[0]!;
        Assert.True(item["attachment"] == null && (string?)item["message"] == message && (string?)item["title"] == title);
        Assert.Equal(priority, (int)item["priority"]!);
        Assert.True(tags.SequenceEqual(item["tags"]!.AsArray().Select(x => (string?)x)));
        Assert.Equal(HttpStatusCode.BadRequest, (await console.Browser.PostAsJsonAsync(path,
            new { topic, revision = 0, title, message = message + "a", priority, tags })).StatusCode);
    }

    [Fact]
    public async Task 精靈只啟用已驗證版本並可明確切回檔案()
    {
        const string root = "/api/test-notifications";
        var port = MonitoringLab.FindFreePort();
        await using var managed = await AdminConsole.StartAsync(lab,
            $"--Metrics:Listen=127.0.0.1:{port}", "--Metrics:AllowedSources:0=127.0.0.1/32",
            "--Writes:SendTest=true", "--Writes:CreateUser=true", "--Writes:SetAccess=true", "--Writes:CreateToken=true", "--TestNotifications:AllowCustom=true",
            $"--DataProtection:Path={Path.Combine(secrets, "keys")}", "--TestNotifications:Topics:0=lab-alerts",
            "--TestNotifications:Topics:1=lab-home",
            $"--TestNotifications:PublisherTokenFile={Path.Combine(secrets, "sender")}", $"--TestNotifications:SubscriberTokenFile={Path.Combine(secrets, "receiver")}");
        var browser = managed.Browser;
        // 避免任何錯誤報告印出上游或後台的回應本文。
        async Task<JsonNode> Post(string route, object body)
        {
            var response = await browser.PostAsJsonAsync(root + route, body);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        }
        var input = new { mode = "create", sender = "wizard-send", receiver = "wizard-read", topics = new[] { "lab-alerts" }, days = 30, revision = 0 };
        var plan = await Post("/setup/plan", input);
        Assert.Equal(6, plan["steps"]!.AsArray().Count);
        var id = (string)plan["id"]!;
        var job = await Post("/setup/apply", new { planId = id, revision = 0, requestId = Guid.NewGuid() });
        Assert.Equal("pending", (string?)job["state"]);
        Assert.False(job.ToJsonString().Contains("protectedValue", StringComparison.OrdinalIgnoreCase));
        var prefix = "/setup/" + id;
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsJsonAsync(root + prefix + "/activate", new { revision = 1 })).StatusCode);
        var verified = await Post(prefix + "/verify", new { revision = 1, topic = "lab-alerts" });
        Assert.True((bool)verified["received"]!);
        Assert.Single((await SendAsync(lab.Admin, "GET", "/lab-alerts/json?poll=1&since=all")).Body!.AsArray());
        await Post(prefix + "/activate", new { revision = 2 });
        Assert.True((bool)(await Post("", new { topic = "lab-alerts" }))["received"]!);
        var marker = Guid.NewGuid().ToString("N");
        var custom = await Post("/custom", new { topic = "lab-alerts", revision = 3, message = marker, title = "中文", priority = 1, tags = new[] { "ok" } });
        Assert.True((bool)custom["received"]!);
        var rotate = await Post("/rotate", new { revision = 3, days = 10 });
        Assert.Equal(2, rotate["steps"]!.AsArray().Count);
        var next = (string)rotate["id"]!;
        await Post("/setup/apply", new { planId = next, revision = 3, requestId = Guid.NewGuid() });
        await Post($"/setup/{next}/verify", new { revision = 4, topic = "lab-alerts" });
        await Post($"/setup/{next}/activate", new { revision = 5 });
        var tokens = await browser.GetFromJsonAsync<JsonNode>("/api/users/wizard-send/tokens");
        Assert.Equal(2, tokens!["tokens"]!["lastValue"]!.AsArray().Count);
        using var direct = new HttpClient(new HttpClientHandler { UseProxy = false });
        var surfaces = new Dictionary<string, string>
        {
            ["設定"] = await browser.GetStringAsync(root + "/settings"),
            ["作業"] = await browser.GetStringAsync(root + "/setup/" + next) + job + plan + verified + rotate,
            ["後台日誌"] = managed.Log,
            ["稽核"] = await browser.GetStringAsync("/api/audit"),
            ["JSON"] = await browser.GetStringAsync("/api/audit/export?format=json"),
            ["CSV"] = await browser.GetStringAsync("/api/audit/export?format=csv"),
            ["指標"] = await direct.GetStringAsync($"http://127.0.0.1:{port}/metrics"),
        };
        foreach (var user in new[] { "wizard-send", "wizard-read" })
        {
            var issued = await lab.Admin.GetFromJsonAsync<JsonArray>($"/v1/users/tokens?username={user}");
            Assert.Equal(2, issued!.Count);
            foreach (var item in issued)
            foreach (var surface in surfaces)
                Assert.False(surface.Value.Contains((string)item!["token"]!), $"{surface.Key}：未通過遮罩檢查");
        }
        foreach (var surface in surfaces)
            Assert.False(surface.Value.Contains(marker), $"{surface.Key}：本文遮罩未通過");
        Assert.Equal(HttpStatusCode.OK, (await browser.PutAsJsonAsync(root + "/settings", new { action = "disable", revision = 6 })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PostAsJsonAsync(root, new { topic = "lab-alerts" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.PutAsJsonAsync(root + "/settings", new { action = "files", revision = 7 })).StatusCode);
        Assert.True((bool)(await Post("", new { topic = "lab-home" }))["received"]!);
    }

    [Fact]
    public async Task 還原後唯讀核對已撤銷憑證且不回退()
    {
        const string root = "/api/test-notifications";
        var password = lab.NewPassword();
        var db = Path.Combine(secrets, "test.db");
        var keys = Path.Combine(secrets, "keys");
        string[] options = [$"--Database:Path={db}", $"--DataProtection:Path={keys}", "--Writes:SendTest=true",
            "--Writes:CreateToken=true", "--Writes:RevokeToken=true"];
        await using (var first = await AdminConsole.StartWithPasswordAsync(lab, password, options))
        {
            var browser = first.Browser;
            var plan = await browser.PostAsJsonAsync(root + "/setup/plan", new
            {
                mode = "existing", sender = Sender, receiver = Receiver, topics = Topics.Take(2), days = 3650, revision = 0,
            });
            var id = (string)(await plan.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["id"]!;
            var prefix = root + "/setup/" + id;
            (await browser.PostAsJsonAsync(root + "/setup/apply", new { planId = id, revision = 0, requestId = Guid.NewGuid() })).EnsureSuccessStatusCode();
            (await browser.PostAsJsonAsync(prefix + "/verify", new { topic = Topics[0], revision = 1 })).EnsureSuccessStatusCode();
            await lab.RunCliAsync("access", Receiver, Topics[1], "deny");
            Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsJsonAsync(prefix + "/verify", new { topic = Topics[1], revision = 2 })).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsJsonAsync(prefix + "/activate", new { revision = 2 })).StatusCode);
            await lab.RunCliAsync("access", Receiver, Topics[1], "read-only");
            (await browser.PostAsJsonAsync(prefix + "/verify", new { topic = Topics[1], revision = 2 })).EnsureSuccessStatusCode();
            (await browser.PostAsJsonAsync(prefix + "/activate", new { revision = 3 })).EnsureSuccessStatusCode();
        }
        File.Copy(db, db + ".backup");
        Directory.Move(keys, keys + "-saved");
        Directory.CreateDirectory(keys);
        foreach (var file in Directory.GetFiles(keys + "-saved")) File.Copy(file, Path.Combine(keys, Path.GetFileName(file)));
        await using (var restarted = await AdminConsole.StartWithPasswordAsync(lab, password, options))
        {
            var browser = restarted.Browser;
            var send = await browser.PostAsJsonAsync(root, new { topic = Topics[1] });
            Assert.True((bool)(await send.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["received"]!);
            (await browser.PutAsJsonAsync(root + "/settings", new { action = "remove", topic = Topics[1], revision = 4 })).EnsureSuccessStatusCode();
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync(root, new { topic = Topics[1] })).StatusCode);
            var tokens = await browser.GetFromJsonAsync<JsonNode>($"/api/users/{Sender}/tokens");
            var issued = tokens!["tokens"]!["lastValue"]!.AsArray().Single(t => ((string)t!["label"]!).StartsWith("CueEchoes-"));
            (await browser.DeleteAsync($"/api/users/{Sender}/tokens/{(string)issued!["id"]!}")).EnsureSuccessStatusCode();
        }
        File.Copy(db + ".backup", db, true);
        await using var restored = await AdminConsole.StartWithPasswordAsync(lab, password, [.. options, "--Writes:ReadOnly=true"]);
        var view = await restored.Browser.GetFromJsonAsync<JsonNode>(root + "/settings");
        Assert.Equal("review", (string?)view!["state"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await restored.Browser.PostAsJsonAsync(root, new { topic = Topics[0] })).StatusCode);
        Assert.Single((await SendAsync(lab.Admin, "GET", $"/{Topics[0]}/json?poll=1&since=all")).Body!.AsArray());
    }

    [Fact]
    public async Task 選用現有收發帳號不需要建立帳號或變更規則()
    {
        await using var managed = await AdminConsole.StartAsync(lab, "--Writes:SendTest=true", "--Writes:CreateToken=true",
            $"--DataProtection:Path={Path.Combine(secrets, "keys")}");
        var browser = managed.Browser;
        const string root = "/api/test-notifications/setup";
        var response = await browser.PostAsJsonAsync(root + "/plan", new
        {
            mode = "existing", sender = Sender, receiver = Receiver, topics = Topics, days = (int?)null, revision = 0,
        });
        var plan = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>();
        Assert.Equal(2, plan!["steps"]!.AsArray().Count);
        var applied = await browser.PostAsJsonAsync(root + "/apply", new { planId = (string?)plan["id"], revision = 0, requestId = Guid.NewGuid() });
        Assert.Equal("pending", (string?)(await applied.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["state"]);
        Assert.True((bool)(await SendTestAsync(Topics[0]))["received"]!);
    }

    [Fact]
    public async Task 四個主題都能確認接受與收件且帳號沒有其他權限()
    {
        foreach (var topic in Topics)
        {
            var result = await SendTestAsync(topic);

            Assert.Equal(("accepted", true, null), ((string?)result["published"], (bool)result["received"]!, (string?)result["receiveReason"]));
            var stored = Assert.Single((await SendAsync(lab.Admin, "GET", $"/{topic}/json?poll=1&since=all")).Body!.AsArray())!;
            Assert.Equal(("CueEchoes 測試通知", $"測試碼 {result["trackingId"]}"), ((string?)stored["title"], (string?)stored["message"]));
        }

        // 兩個帳號各只有一種權限，都不能管理 ntfy。
        var (sender, receiver) = (lab.WithToken(senderToken), lab.WithToken(receiverToken));
        Assert.Equal("403/40301", (await SendAsync(sender, "GET", "/lab-alerts/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(sender, "todo")).Result);
        Assert.Equal("403/40301", (await PublishAsync(receiver, "lab-alerts")).Result);
        foreach (var client in new[] { sender, receiver })
            Assert.StartsWith("401", (await SendAsync(client, "GET", "/v1/users")).Result);

        var audit = await console.Browser.GetStringAsync("/api/audit");
        Assert.All(JsonNode.Parse(audit)!["entries"]!.AsArray(), e => Assert.Equal((Sender, "succeeded", true), ((string?)e!["username"], (string?)e["outcome"], (bool)e["received"]!)));
        Assert.True(console.Log.Contains("/api/test-notifications"), "沒有收到請求日誌。");
        Assert.False(new[] { audit, console.Log }.Any(text => text.Contains(senderToken) || text.Contains(receiverToken)), "稽核或日誌含有明文。");
        await lab.SaveReportAsync("test-notifications.jsonl");
    }

    [Fact]
    public async Task 沒有發布權限時被拒絕且不留下訊息()
    {
        await lab.RunCliAsync("access", Sender, "lab-ups", "deny");

        var result = await SendTestAsync("lab-ups");

        Assert.Equal(("rejected", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("HTTP 403", (string?)result["publishReason"]);
        Assert.Empty((await SendAsync(lab.Admin, "GET", "/lab-ups/json?poll=1&since=all")).Body!.AsArray());
    }

    [Fact]
    public async Task 接收帳號沒有權限時只確認接受()
    {
        await lab.RunCliAsync("access", Receiver, "lab-ups", "deny");

        var result = await SendTestAsync("lab-ups");

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("HTTP 403", (string?)result["receiveReason"]);
    }

    [Fact]
    public async Task 誤用管理員Token時不發布()
    {
        File.WriteAllText(Path.Combine(secrets, "sender"), await lab.AddTokenByCliAsync(NtfyLab.AdminName, "mistake"));

        var response = await console.Browser.PostAsJsonAsync("/api/test-notifications", new { topic = "lab-alerts" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("屬於管理員", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["title"]);
        Assert.Empty((await SendAsync(lab.Admin, "GET", "/lab-alerts/json?poll=1&since=all")).Body!.AsArray());
    }

    /// <summary>建立一般帳號，授予四個主題的單一權限並建立 Token。</summary>
    private async Task<string> AddAccountAsync(string name, string permission)
    {
        await lab.AddUserByCliAsync(name, "user");
        foreach (var topic in Topics)
            await lab.RunCliAsync("access", name, topic, permission);
        return await lab.AddTokenByCliAsync(name, "cueechoes-test");
    }

    /// <summary>從後台送出一次測試。</summary>
    private async Task<JsonNode> SendTestAsync(string topic)
    {
        var response = await console.Browser.PostAsJsonAsync("/api/test-notifications", new { topic });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }
}
