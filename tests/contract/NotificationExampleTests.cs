using System.Net;
using System.Net.Http.Json;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>以 examples/notifications 的資料核對三種情境：臨時安裝、原版內建與同名覆蓋。只使用當次建立的服務憑證。</summary>
[Trait("Category", "Lab")]
public sealed class NotificationExampleTests : IAsyncLifetime
{
    /// <summary>範例固定使用的主題。</summary>
    private const string Topic = "cueechoes-test";

    private static readonly string Folder = Path.Combine(LabBase.Root, "examples/notifications");

    private static readonly JsonObject[] Cases = [.. JsonNode.Parse(Read("cases.json"))!.AsArray().Select(item => item!.AsObject())];

    private static readonly JsonObject[] Valid = [.. Cases.Where(item => item["expected"]!["rejectBeforePublish"] is null)];

    private readonly string secrets = Directory.CreateTempSubdirectory("cueechoes-examples-").FullName;
    private NtfyLab lab = null!;
    private HttpClient service = null!;
    private HttpClient phone = null!;

    /// <summary>模擬正式服務的唯寫帳號，以及用來確認收件的唯讀帳號。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        lab.InstallTemplate("ce-cloudflare", File.ReadAllBytes(Path.Combine(Folder, "ce-cloudflare.yml")));
        service = lab.WithToken(await AddAccountAsync("example-service", "write-only"));
        phone = lab.WithToken(await AddAccountAsync("example-phone", "read-only"));
    }

    /// <summary>刪除憑證與隔離環境。</summary>
    public async Task DisposeAsync()
    {
        Directory.Delete(secrets, recursive: true);
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 有效範例由服務專用帳號直送並由訂閱者收到預期結果()
    {
        Assert.Equal((27, 20), (Cases.Length, Valid.Length));
        Assert.Equal(CueEchoes.Api.Ntfy.CapabilityManifest.Load().Baseline.Version, (string?)JsonNode.Parse(Read("evidence.json"))!["ntfy"]);
        var titles = new Dictionary<string, string>();
        foreach (var item in Valid)
        {
            var received = await PublishAsync((string?)item["template"], item["payload"]!.ToJsonString());
            AssertExpected(item, received);
            titles[(string)item["id"]!] = (string)received["title"]!;
        }
        // 每筆只產生一則通知。
        Assert.Equal(Valid.Length, (await ReadAsync()).Count);
        foreach (var (id, title) in titles.Where(pair => pair.Key.EndsWith("-firing")))
            Assert.True(title.StartsWith("🚨") && titles[id.Replace("-firing", "-resolved")].StartsWith("✅"), $"{id}：告警與恢復無法區分");
        Assert.Contains("NUT", titles["ups-nut-firing"]);
        Assert.Contains("SNMP", titles["ups-snmp-firing"]);
        // 沒有政策名稱時不留下分隔符號或 <no value>。
        Assert.Equal(("Cloudflare", "Cloudflare · Tunnel Health"), (titles["cloudflare-test"], titles["cloudflare-alert"]));

        // 服務只能寫入自己的主題，匿名與預設權限都不能代替它。
        Assert.Equal("403/40301", (await SendAsync(service, "GET", $"/{Topic}/json?poll=1")).Result);
        Assert.Equal("403/40301", (await LabHttp.PublishAsync(service, "lab-other")).Result);
        Assert.Equal("403/40301", (await LabHttp.PublishAsync(lab.Anonymous, Topic)).Result);
        Assert.Equal("403/40301", (await LabHttp.PublishAsync(lab.User, Topic)).Result);
        await lab.SaveReportAsync("notification-examples.jsonl");
    }

    [Theory]
    [InlineData("info", 3)]
    [InlineData("notice", 3)]
    [InlineData("warning", 4)]
    [InlineData("error", 5)]
    [InlineData("unknown", 3)]
    public async Task PVE的兩種Body展開後都保留特殊字元(string severity, int priority)
    {
        // 最後一行是 ntfy 的模板語法，只能原樣顯示，不能再執行一次。
        const string title = "工作 \"vm-101\" D:\\lab";
        const string message = "第一行\t中文 🙂\n路徑 C:\\temp\\new\r\n\"引號\" {{ .severity }}";
        var values = new Dictionary<string, string> { ["severity"] = severity, ["title"] = title, ["message"] = message };

        var root = await PublishAsync(null, Expand(Read("pve-root-body.json"), values));
        Assert.Equal(($"[PVE][{severity}] {title}", message, 4, "warning"), ((string?)root["title"], (string?)root["message"], (int)root["priority"]!, (string?)Assert.Single(root["tags"]!.AsArray())));

        var template = await PublishAsync("ce-proxmox", Expand(Read("pve-template-body.json"), values));
        // ntfy 套用模板後會把反斜線加 n 這兩個字元換成換行，路徑因此被拆開；根路徑不受影響。說明文件依此提醒。
        Assert.Equal(($"[PVE] {title}", message.Replace("\\n", "\n"), priority), ((string?)template["title"], (string?)template["message"], (int?)template["priority"] ?? 3));
        Assert.Null(template["tags"]);
    }

    [Fact]
    public async Task 原版沒有自訂模板時拒絕且同名檔案會覆蓋內建輸出()
    {
        var proxmox = Example("pve-error");
        var grafana = Example("grafana-firing");
        lab.RemoveTemplate("ce-proxmox");
        var refused = await SendAsync(service, "POST", $"/{Topic}?template=ce-proxmox", proxmox["payload"]);
        Assert.StartsWith("400", refused.Result);
        Assert.Empty(await ReadAsync());
        AssertExpected(grafana, await PublishAsync("grafana", grafana["payload"]!.ToJsonString()));

        // 後台的固定預估只認得原版輸出，同名覆蓋後以 ntfy 的實際結果為準。
        await using var console = await StartConsoleAsync();
        lab.InstallTemplate("grafana", "title: '自訂 {{ .title }}'\nmessage: '{{ .status }}'\npriority: '2'\n"u8.ToArray());
        var direct = await PublishAsync("grafana", grafana["payload"]!.ToJsonString());
        Assert.Equal(("自訂 [FIRING] 監控節點", "firing", 2), ((string?)direct["title"], (string?)direct["message"], (int)direct["priority"]!));
        // 與頁面相同，先讀取設定，後台確認上游版本後才提供預估。
        (await console.Browser.GetAsync("/api/test-notifications/settings")).EnsureSuccessStatusCode();
        var catalog = (await console.Browser.GetFromJsonAsync<JsonNode>("/api/test-notifications/templates"))!;
        var body = new { topic = Topic, revision = 0, templateId = "builtin-grafana", payload = catalog["examples"]!.AsArray().First(e => (string?)e!["templateId"] == "builtin-grafana")!["payload"] };
        var preview = await PostAsync(console, "/template/preview", body);
        Assert.Equal("🚨 節點", (string?)preview["estimate"]!["title"]);
        var result = await PostAsync(console, "/template", body);
        Assert.Equal(("自訂 節點", "firing", 2), ((string?)result["actual"]!["title"], (string?)result["actual"]!["message"], (int)result["actual"]!["priority"]!));

        lab.RemoveTemplate("grafana");
        AssertExpected(grafana, await PublishAsync("grafana", grafana["payload"]!.ToJsonString()));
    }

    [Fact]
    public async Task Cloudflare模板儲存草稿與預覽都不會安裝或發送()
    {
        lab.RemoveTemplate("ce-cloudflare");
        var item = Example("cloudflare-alert");
        await using var console = await StartConsoleAsync();
        var draft = await console.Browser.PostAsJsonAsync("/api/notification-templates",
            new { name = "ce-cloudflare", displayName = "", description = "", yaml = Read("ce-cloudflare.yml") });
        draft.EnsureSuccessStatusCode();
        var catalog = await PostAsync(console, "/templates", new { name = "ce-cloudflare", revision = 0 });
        var templateId = (string)catalog["items"]!.AsArray().Single(t => (string?)t!["name"] == "ce-cloudflare")!["id"]!;
        var body = new { topic = Topic, revision = 0, templateId, payload = item["payload"] };
        // with 不在本機預估的範圍，預覽只說明原因。
        Assert.Null((await PostAsync(console, "/template/preview", body))["estimate"]);
        Assert.StartsWith("400", (await SendAsync(service, "POST", $"/{Topic}?template=ce-cloudflare", item["payload"])).Result);
        Assert.Empty(await ReadAsync());

        // 由管理員安裝後，確認發送才會產生一則通知。
        lab.InstallTemplate("ce-cloudflare", File.ReadAllBytes(Path.Combine(Folder, "ce-cloudflare.yml")));
        Assert.True((bool)(await PostAsync(console, "/template", body))["received"]!);
        AssertExpected(item, Assert.Single(await ReadAsync())!.AsObject());
    }

    /// <summary>模擬 Cloudflare 的請求：沒有 User-Agent，另有 ntfy 不使用的 cf-webhook-auth。標頭直接取自說明文件。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cloudflare依說明直送且過長時截斷(bool installed)
    {
        var separator = installed ? "·" : "-";
        foreach (var (payload, title, message) in new[] {
            ((JsonNode)new JsonObject { ["text"] = "Hello World!" }, "Cloudflare", "Hello World!"),
            (Example("cloudflare-alert")["payload"]!, $"Cloudflare {separator} Tunnel Health", "Tunnel 合成測試：連線中斷。"),
            (new JsonObject { ["text"] = new string('a', 5000) }, "Cloudflare", new string('a', 3900)),
            // 3900 位元組剛好是 1300 個中文字；前面多一個字元時，最後一個字會被切斷。
            (new JsonObject { ["text"] = new string('測', 3000) }, "Cloudflare", new string('測', 1300)),
            (new JsonObject { ["text"] = "a" + new string('測', 3000) }, "Cloudflare", "a" + new string('測', 1299) + "\uFFFD") })
        {
            using var request = CloudflareRequest(installed, payload);
            Assert.Empty(request.Headers.UserAgent);
            using var response = await service.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var received = (await ReadAsync()).Last()!;
            Assert.Equal((title, message, 3), ((string?)received["title"], (string?)received["message"], (int?)received["priority"] ?? 3));
            Assert.Null(received["attachment"]);
            Assert.Null(received["tags"]);
        }
        Assert.Equal(5, (await ReadAsync()).Count);

        // 沒有帶 Token 時，cf-webhook-auth 不能代替它。
        using var anonymous = CloudflareRequest(installed, new JsonObject { ["text"] = "Hello World!" });
        using var refused = await lab.Anonymous.SendAsync(anonymous);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("40301", await refused.Content.ReadAsStringAsync());
        Assert.Equal(5, (await ReadAsync()).Count);
    }

    [Fact]
    public async Task 長本文空本文與無效JSON的結果與說明相同()
    {
        var content = Example("grafana-firing")["payload"]!.DeepClone();
        content["message"] = new string('字', 1000);
        // 內建模板以位元組截斷，2000 位元組是 666 個中文字加上不完整的一個。
        var text = (string)(await PublishAsync("grafana", content.ToJsonString()))["message"]!;
        Assert.Equal(666, text.Count(c => c == '字'));
        content["message"] = "";
        var empty = await PublishAsync("grafana", content.ToJsonString());
        Assert.Equal(("🚨 [FIRING] 監控節點", "triggered"), ((string?)empty["title"], (string?)empty["message"]));

        // 忘記 escape 時，換行會讓 JSON 無效；兩種路徑的錯誤碼不同，都不會留下通知。
        // ntfy 不看媒體類型；這裡用純文字，是因為測試紀錄器會先解析標示為 JSON 的內容。
        const string broken = "{\"title\":\"a\",\"message\":\"第一行\n第二行\"}";
        foreach (var (path, code) in new[] { ("/", "400/40024"), ($"/{Topic}?template=ce-proxmox", "400/40042") })
            Assert.Equal(code, (await SendAsync(service, "POST", path, new StringContent(broken))).Result);
        Assert.Equal(2, (await ReadAsync()).Count);
    }

    [Fact]
    public async Task 範例經後台試送與直送的結果相同()
    {
        await using var console = await StartConsoleAsync();
        var catalog = await PostAsync(console, "/templates", new { name = "ce-proxmox", revision = 0 });
        // 每個後台每分鐘最多五次，四種模板與根路徑剛好用完。
        foreach (var id in new[] { "pve-error", "ups-snmp-resolved", "github-opened", "alertmanager-resolved" })
        {
            var item = Example(id);
            var templateId = (string)catalog["items"]!.AsArray().Single(t => (string?)t!["name"] == (string?)item["template"])!["id"]!;
            var result = await PostAsync(console, "/template", new { topic = Topic, revision = 0, templateId, payload = item["payload"] });
            Assert.True((bool)result["received"]!, id);
            AssertExpected(item, (await ReadAsync()).Last()!.AsObject());
        }
        var root = Example("pve-root");
        var content = root["payload"]!;
        var custom = await PostAsync(console, "/custom", new { topic = Topic, revision = 0, title = content["title"], message = content["message"], priority = content["priority"], tags = content["tags"] });
        Assert.True((bool)custom["received"]!);
        AssertExpected(root, (await ReadAsync()).Last()!.AsObject());
        Assert.Equal(5, (await ReadAsync()).Count);

        var limited = await console.Browser.PostAsJsonAsync("/api/test-notifications", new { topic = Topic });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        Assert.NotNull(limited.Headers.RetryAfter);
        // 範例的內容不會留在稽核或日誌。
        // 匯出會把中文寫成 \uXXXX，還原後再比對，否則含中文的標題永遠找不到。
        var audit = JsonNode.Parse(await console.Browser.GetStringAsync("/api/audit/export?format=json"))!
            .ToJsonString(new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        Assert.Contains(Topic, audit);
        var title = (string?)Example("ups-snmp-resolved")["payload"]!["title"];
        Assert.Contains("UPS（SNMP）", title);
        // 日誌可能保留編碼後的內容，因此另外比對不受編碼影響的 SNMP。
        foreach (var text in new[] { "vm-101", title!, "SNMP", "node.example.com", "demo/issues/42" })
            Assert.False(audit.Contains(text) || console.Log.Contains(text), "稽核或日誌含有範例內容。");
    }

    [Fact]
    public async Task 格式與圖示經後台送出後由訂閱者收到相同內容()
    {
        await using var console = await StartConsoleAsync();
        foreach (var id in new[] { "pve-root-markdown", "grafana-root-markdown" })
        {
            var item = Example(id);
            var content = item["payload"]!.DeepClone();
            content["revision"] = 0;
            Assert.True((bool)(await PostAsync(console, "/custom", content))["received"]!, id);
            var received = (await ReadAsync()).Last()!.AsObject();
            AssertExpected(item, received);
            Assert.Equal((string?)item["payload"]!["message"], (string?)received["message"]);
        }

        // 模板的選項只來自試送表單，事件中的同名鍵沒有作用；非 ASCII 網址也要還原成原本的樣子。
        const string icon = "https://cdn.example.com/圖示.png?size=64";
        var payload = new { status = "firing", title = "節點", message = "**離線**", markdown = true, icon = "https://event.example.com/a.png" };
        foreach (var (options, type, expected) in new (object, string?, string?)[] {
            (new { topic = Topic, revision = 0, templateId = "builtin-grafana", payload }, null, null),
            (new { topic = Topic, revision = 0, templateId = "builtin-grafana", markdown = true, icon, payload }, "text/markdown", icon) })
        {
            Assert.True((bool)(await PostAsync(console, "/template", options))["received"]!);
            var received = (await ReadAsync()).Last()!;
            Assert.Equal(("🚨 節點", "**離線**", type, expected), ((string?)received["title"], (string?)received["message"], (string?)received["content_type"], (string?)received["icon"]));
        }
        Assert.Equal(4, (await ReadAsync()).Count);
    }

    /// <summary>
    /// ntfy 不會跳脫事件內的 Markdown 語法。專案的模板因此都不啟用 Markdown，發送端沒有加標頭時，這些符號只是普通文字；
    /// 發送端自行加上標頭後，同樣的內容就會成為連結。
    /// </summary>
    [Theory]
    [InlineData("ce-proxmox")]
    [InlineData("ce-cloudflare")]
    [InlineData("grafana")]
    public async Task 動態值中的Markdown語法原樣保留且模板維持純文字(string template)
    {
        const string text = "*星號* **粗** [連結](https://evil.example.com) `反引號` [方括號] <https://evil.example.com>";
        var payload = JsonSerializer.Serialize(new { severity = "info", status = "firing", title = text, message = text, text, policy_name = text });
        var received = await PublishAsync(template, payload);
        Assert.Contains(text, (string?)received["title"]);
        Assert.Equal(text, (string?)received["message"]);
        Assert.Null(received["content_type"]);

        using var request = new HttpRequestMessage(HttpMethod.Post, $"/{Topic}") { Content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json") };
        request.Headers.Add("X-Template", template);
        request.Headers.Add("X-Markdown", "true");
        request.Headers.Add("X-Icon", "https://cdn.example.com/icons/proxmox.png");
        (await service.SendAsync(request)).EnsureSuccessStatusCode();
        var marked = (await ReadAsync()).Last()!;
        Assert.Equal((text, "text/markdown", "https://cdn.example.com/icons/proxmox.png"), ((string?)marked["message"], (string?)marked["content_type"], (string?)marked["icon"]));
    }

    /// <summary>依說明組成請求。Authorization 由用戶端以當次的 Token 帶入，不使用文件中的占位文字。</summary>
    private static HttpRequestMessage CloudflareRequest(bool installed, JsonNode payload)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/{Topic}" + (installed ? "?template=ce-cloudflare" : ""))
        {
            Content = new StringContent(payload.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("cf-webhook-auth", "synthetic");
        var headers = PortainerGuide.Block("自訂標頭", language: "text", file: "../examples/notifications/cloudflare.md")
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split(": ", 2)).ToDictionary(pair => pair[0], pair => pair[1]);
        Assert.True(headers.Remove("Authorization"));
        foreach (var (name, value) in installed ? [] : headers)
            request.Headers.Add(name, value);
        return request;
    }

    /// <summary>讀取範例目錄的檔案。</summary>
    private static string Read(string name) => File.ReadAllText(Path.Combine(Folder, name));

    /// <summary>依識別碼取得範例。</summary>
    private static JsonObject Example(string id) => Cases.Single(item => (string?)item["id"] == id);

    /// <summary>
    /// 代替 PVE 展開 Body。escape 依官方說明把值轉成 JSON 字串的內容，其他變數原樣帶入；
    /// 這裡不執行 PVE，因此不能證明真機的結果。
    /// </summary>
    private static string Expand(string body, Dictionary<string, string> values)
    {
        var options = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var text = Regex.Replace(body, @"\{\{ (escape )?(\w+) \}\}", match =>
            match.Groups[1].Success ? JsonSerializer.Serialize(values[match.Groups[2].Value], options)[1..^1] : values[match.Groups[2].Value]);
        Assert.NotNull(JsonNode.Parse(text));
        return text;
    }

    /// <summary>核對標題、本文、優先度與標籤。失敗時只指出範例，不印出通知內容。</summary>
    private static void AssertExpected(JsonObject item, JsonObject received)
    {
        var (id, expected) = ((string)item["id"]!, item["expected"]!);
        Assert.True(((string?)received["title"])?.Contains((string)expected["titleIncludes"]!), $"{id}：標題不符");
        Assert.True(((string?)received["message"])?.Contains((string)expected["messageIncludes"]!), $"{id}：本文不符");
        Assert.True((((int?)received["priority"]) ?? 3) == ((int?)expected["priority"] ?? 3), $"{id}：優先度不符");
        Assert.True((received["tags"]?.ToJsonString() ?? "[]") == (item["payload"]!["tags"]?.ToJsonString() ?? "[]"), $"{id}：標籤不符");
        Assert.True((string?)received["content_type"] == ((bool?)item["payload"]!["markdown"] == true ? "text/markdown" : null), $"{id}：格式不符");
        Assert.True((string?)received["icon"] == (string?)item["payload"]!["icon"], $"{id}：圖示不符");
    }

    /// <summary>以服務的憑證送出一次，並由訂閱者依識別碼確認收到。template 是 null 時送到根路徑。</summary>
    private async Task<JsonObject> PublishAsync(string? template, string payload)
    {
        using var content = new StringContent(payload, System.Text.Encoding.UTF8, "application/json");
        var sent = await SendAsync(service, "POST", template is null ? "/" : $"/{Topic}?template={template}", content);
        Assert.Equal("200", sent.Result);
        return (await ReadAsync()).Single(item => (string?)item!["id"] == (string?)sent.Body!["id"])!.AsObject();
    }

    /// <summary>訂閱者能看到的所有訊息。</summary>
    private async Task<JsonArray> ReadAsync() => (await SendAsync(phone, "GET", $"/{Topic}/json?poll=1&since=all")).Body!.AsArray();

    /// <summary>建立只有單一權限的一般帳號，傳回它的 Token。</summary>
    private async Task<string> AddAccountAsync(string name, string permission)
    {
        await lab.AddUserByCliAsync(name, "user");
        await lab.RunCliAsync("access", name, Topic, permission);
        return await lab.AddTokenByCliAsync(name, name);
    }

    /// <summary>啟動可試送範例的後台。測試帳號與服務帳號分開，不共用憑證。</summary>
    private async Task<AdminConsole> StartConsoleAsync()
    {
        foreach (var (name, permission) in new[] { ("console-sender", "write-only"), ("console-receiver", "read-only") })
            File.WriteAllText(Path.Combine(secrets, name), await AddAccountAsync(name, permission));
        return await AdminConsole.StartAsync(lab, "--Writes:SendTest=true", "--TestNotifications:AllowCustom=true", "--TestNotifications:AllowTemplates=true",
            $"--TestNotifications:Topics:0={Topic}", $"--TestNotifications:PublisherTokenFile={Path.Combine(secrets, "console-sender")}",
            $"--TestNotifications:SubscriberTokenFile={Path.Combine(secrets, "console-receiver")}");
    }

    /// <summary>呼叫測試通知的端點並確認成功。</summary>
    private static async Task<JsonNode> PostAsync(AdminConsole console, string path, object body)
    {
        var response = await console.Browser.PostAsJsonAsync("/api/test-notifications" + path, body);
        Assert.True(response.IsSuccessStatusCode, $"{path} {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }
}
