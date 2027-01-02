using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Ntfy;
using CueEchoes.Api.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

/// <summary>模板草稿只存在後台。上游替身用來確認編輯、預覽與匯出都不連線。</summary>
public sealed class NotificationTemplateTests : IAsyncLifetime
{
    private const string Root = "/api/notification-templates";
    private const string Yaml = "title: '[PVE] {{ .title }}'\nmessage: '{{ .message }}'\n";

    private readonly StubNtfyClient ntfy = new();
    private readonly AdminLab lab;
    private Browser browser = null!;
    private string token = "";

    /// <summary>替身用來確認沒有上游呼叫。</summary>
    public NotificationTemplateTests() => lab = new AdminLab { Ntfy = ntfy };

    /// <summary>登入並取得權杖。</summary>
    public Task InitializeAsync() => SignInAsync();

    /// <summary>每一項都確認沒有連到 ntfy，再停止後台。</summary>
    public async Task DisposeAsync()
    {
        await lab.DisposeAsync();
        Assert.Equal(0, ntfy.Calls);
    }

    [Fact]
    public async Task 舊庫升級保留模板登錄且可降級再升級()
    {
        await using var db = await OpenDatabaseAsync();
        var migrator = db.GetService<IMigrator>();
        var admin = (await db.Users.SingleAsync()).Id;
        await migrator.MigrateAsync("20270101005715_AddTemplateCatalog");
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE name LIKE 'NotificationTemplate%'"));
        lab.ExecuteSql("INSERT INTO TemplateNames (Id, Name) VALUES ('kept', 'ce-proxmox')");

        await SignInAsync();

        Assert.Equal(2L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE type='table' AND name LIKE 'NotificationTemplate%'"));
        Assert.Equal("ce-proxmox", lab.Scalar("SELECT Name FROM TemplateNames WHERE Id='kept'"));
        Assert.Equal(admin, lab.Scalar("SELECT Id FROM AspNetUsers"));
        Assert.Equal("ce-proxmox", (string?)Assert.Single((await GetAsync(""))["registered"]!.AsArray())!["name"]);
    }

    [Fact]
    public async Task 查詢需要登入且重新啟動後仍可離線讀取歷史()
    {
        await SeedAsync();
        foreach (var path in new[] { "", "/seed", "/seed/revisions", "/seed/revisions/1" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("GET", Root + path)).StatusCode);

        await SignInAsync();

        var list = await GetAsync("");
        var item = Assert.Single(list["items"]!.AsArray())!;
        Assert.Equal(("ce-proxmox", 2, "untested"), ((string)item["name"]!, (int)item["revision"]!, (string)item["status"]!));
        Assert.Null(item["yaml"]);
        Assert.True((bool)list["editable"]!);
        Assert.Equal("message: new\n", (string?)(await GetAsync("/seed"))["yaml"]);
        var history = (await GetAsync("/seed/revisions")).AsArray();
        Assert.Equal([2, 1], history.Select(r => (int)r!["number"]!));
        Assert.All(history, r => Assert.Null(r!["yaml"]));
        Assert.Equal("message: old\n", (string?)(await GetAsync("/seed/revisions/1"))["yaml"]);
        foreach (var path in new[] { "/missing", "/missing/revisions", "/seed/revisions/9" })
            Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync("GET", Root + path)).StatusCode);
    }

    [Fact]
    public async Task 內建參考取自版控且與已登錄名稱分列()
    {
        lab.ExecuteSql("INSERT INTO TemplateNames (Id, Name) VALUES ('kept', 'own')");
        var list = await GetAsync("");

        var references = list["references"]!.AsArray();
        Assert.Equal(["alertmanager", "ce-cloudflare", "ce-proxmox", "github", "grafana"], references.Select(r => (string?)r!["name"]));
        Assert.Equal(["ntfy", "cueechoes", "cueechoes", "ntfy", "ntfy"], references.Select(r => (string?)r!["source"]));
        Assert.All(references, r => Assert.Contains("title:", (string?)r!["yaml"]));
        Assert.Equal("own", (string?)Assert.Single(list["registered"]!.AsArray())!["name"]);
        Assert.Empty(list["items"]!.AsArray());
    }

    [Theory]
    [InlineData("title: MARK\ntitle: b", 2, 1, "重複")]
    [InlineData("title: MARK\nurl: MARK", 2, 1, "只能使用")]
    [InlineData("title: a\n<<: {title: MARK}", 2, 1, "只能使用")]
    [InlineData("title: a\nmarkdown: 'true'", 2, 1, "X-Markdown")]
    [InlineData("markdown: true\ntitle: MARK", 1, 1, "X-Markdown")]
    [InlineData("title: a\nicon: https://MARK.example.com/a.png", 2, 1, "X-Icon")]
    [InlineData("title: a\ncontent_type: text/markdown", 2, 1, "只能使用")]
    [InlineData("title: 5", 1, 8, "引號")]
    [InlineData("title: a\nmessage: yes", 2, 10, "引號")]
    [InlineData("message: ~", 1, 10, "引號")]
    [InlineData("message:", 1, 9, "引號")]
    [InlineData("message: 2026-01-01", 1, 10, "引號")]
    [InlineData("message: 0x1F", 1, 10, "引號")]
    [InlineData("message: -1.5e3", 1, 10, "引號")]
    [InlineData("title: a\npriority: 6", 2, 11, "1 到 5")]
    [InlineData("title: a\npriority: 05", 2, 11, "1 到 5")]
    [InlineData("title: !!str MARK", 1, 8, "標籤")]
    [InlineData("title: !custom MARK", 1, 8, "標籤")]
    [InlineData("title: &MARK x", 1, 8, "錨點")]
    [InlineData("title: a\nmessage: *MARK", 2, 10, "別名")]
    [InlineData("&MARK\ntitle: a", 1, 1, "錨點")]
    [InlineData("title: a\n---\ntitle: MARK", 2, 1, "一份文件")]
    [InlineData("title: a\n---\n: [MARK", 2, 1, "一份文件")]
    [InlineData("title: {{ .MARK }}", 1, 8, "巢狀")]
    [InlineData("title: [MARK]", 1, 8, "巢狀")]
    [InlineData("? [MARK]\n: b", 1, 3, "只能使用")]
    [InlineData("- MARK", 1, 1, "欄位")]
    [InlineData("MARK", 1, 1, "欄位")]
    [InlineData("", 1, 1, "欄位")]
    [InlineData("# MARK", 1, 1, "欄位")]
    [InlineData("priority: '3'", 1, 1, "標題或本文")]
    [InlineData("title: ' '\nmessage: ''", 1, 1, "標題或本文")]
    [InlineData("title: a\nmessage: MARK\0\nurl: b", 2, 14, "控制字元")]
    [InlineData("title: 'MARK", 1, 8, "YAML 格式")]
    [InlineData("%YAML 1.2\n---\ntitle: MARK", 1, 1, "%")]
    [InlineData("title: MARK\n...\n%FOO MARK", 3, 1, "%")]
    [InlineData("\ttitle: MARK", 1, 1, "Tab")]
    [InlineData("message: |\n  \tMARK", 1, 10, "Tab")]
    [InlineData("message: >-\n\n  \tMARK", 1, 10, "Tab")]
    [InlineData("title: MARK\nmessage: \"\\uD83D\\uDE00\"", 2, 10, "直接輸入")]
    [InlineData("title: MARK\nmessage: a\uFFFE", 2, 11, "控制字元")]
    [InlineData("title: \"\\qMARK\"", 1, 8, "YAML 格式")]
    public async Task 格式錯誤指出行列且不回顯原文(string yaml, int line, int column, string hint)
    {
        // 驗證與所有寫入共用同一組規則。
        foreach (var (path, body) in new (string, object)[] { ("/validate", new { yaml }), ("", Draft(yaml: yaml)) })
        {
            var response = await browser.SendAsync("POST", Root + path, token, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var text = await response.Content.ReadAsStringAsync();
            Assert.DoesNotContain("MARK", text);
            var problem = JsonNode.Parse(text)!;
            Assert.Equal(("yaml", line, column), ((string?)problem["field"], (int)problem["line"]!, (int)problem["column"]!));
            Assert.Contains(hint, (string?)problem["title"]);
        }
        Assert.DoesNotContain("MARK", lab.Log.Text);
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM NotificationTemplates"));
    }

    [Theory]
    [InlineData("...\ntitle: MARK")]
    [InlineData("title: \"MARK\\uD83D\\u0041\"")]
    [InlineData("title: !!MARK]")]
    [InlineData("x: 1\n... \n%TAG ! \n")]
    public async Task 解析器的其他例外也視為格式錯誤(string yaml)
    {
        foreach (var (path, body) in new (string, object)[] { ("/validate", new { yaml }), ("", Draft(yaml: yaml)) })
        {
            var response = await browser.SendAsync("POST", Root + path, token, body);
            var text = await response.Content.ReadAsStringAsync();
            Assert.Equal((HttpStatusCode.BadRequest, "yaml"), (response.StatusCode, (string?)JsonNode.Parse(text)?["field"]));
            Assert.DoesNotContain("MARK", text);
        }
    }

    [Fact]
    public async Task 合法的Tab百分號與跳脫反斜線不誤擋()
    {
        foreach (var yaml in new[] { "message: |\n  第一行\n  \t縮排\n  100%\n", "message: |2\n  \t縮排\n", "title: \"\\\\uD83D 🙂\"\n", "title: '\\uD83D'\n" })
            Assert.Equal(yaml, (string?)(await PostAsync("", Draft("t" + Guid.NewGuid().ToString("N"), yaml)))["yaml"]);
    }

    [Fact]
    public async Task 補上引號後仍不超過大小限制()
    {
        static string Content(int length) => "priority: 5\ntitle: '" + new string('a', length - 21) + "'";
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Root, token, Draft(yaml: Content(32767)))).StatusCode);
        var saved = (string)(await PostAsync("", Draft(yaml: Content(32766))))["yaml"]!;
        Assert.Equal(32768, saved.Length);
        await PostAsync("", Draft("again", saved));
    }

    [Fact]
    public async Task 同時儲存同一修訂只有一個成功()
    {
        var id = (string)(await PostAsync("", Draft()))["id"]!;
        var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => browser.SendAsync("PUT", $"{Root}/{id}", token,
            new { revision = 1, name = "ce-proxmox", displayName = "", description = "", yaml = $"title: 第 {i} 份" })));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(2L, lab.Scalar("SELECT count(*) FROM NotificationTemplateRevisions"));
    }

    [Fact]
    public async Task 回復時舊名稱已被使用則說明其他作法()
    {
        var id = (string)(await PostAsync("", Draft()))["id"]!;
        await SendAsync("PUT", $"/{id}", new { revision = 1, name = "renamed", displayName = "", description = "", yaml = Yaml });
        await PostAsync("", Draft());
        var response = await browser.SendAsync("POST", $"{Root}/{id}/restore", token, new { revision = 2, from = 1 });
        var problem = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.Equal((HttpStatusCode.Conflict, null), (response.StatusCode, (string?)problem["field"]));
        Assert.Contains("匯出該修訂", (string?)problem["title"]);
    }

    [Fact]
    public async Task 過大過深與無效編碼在解析前或第一層就停止()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        foreach (var yaml in new[] { "title: " + new string('中', 10921), new string('[', 32000), string.Concat(Enumerable.Repeat("- ", 16000)) })
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Root + "/validate", token, new { yaml })).StatusCode);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), $"花了 {watch.Elapsed}");

        byte[] invalid = [.. "{\"yaml\":\"title: "u8, 0xFF, .. "\"}"u8];
        foreach (var content in new[] { new ByteArrayContent(invalid), new ByteArrayContent("{\"yaml\":\"title: \\ud800\"}"u8.ToArray()) })
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Root + "/validate") { Content = content, Headers = { { "X-CSRF-TOKEN", token } } };
            content.Headers.ContentType = new("application/json");
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.Http.SendAsync(request)).StatusCode);
        }
        await PostAsync("/validate", new { yaml = "title: '" + new string('a', 32768 - 9) + "'" });
    }

    [Theory]
    [InlineData("error", "5")]
    [InlineData("warning", "4")]
    [InlineData("info", "3")]
    public async Task 專案範例依嚴重度預覽優先度(string severity, string priority)
    {
        var yaml = (string)(await GetAsync(""))["references"]!.AsArray().Single(r => (string?)r!["name"] == "ce-proxmox")!["yaml"]!;
        var preview = await PreviewAsync(yaml, $$"""{"severity":"{{severity}}","title":"備份提醒","message":"請檢查測試工作。"}""");
        Assert.Equal(("complete", "[PVE] 備份提醒", "請檢查測試工作。", priority),
            ((string?)preview["state"], (string?)preview["title"], (string?)preview["message"], (string?)preview["priority"]));
    }

    [Fact]
    public async Task Cloudflare範例通過檢查但要以ntfy實測結果為準()
    {
        var yaml = (string)(await GetAsync(""))["references"]!.AsArray().Single(r => (string?)r!["name"] == "ce-cloudflare")!["yaml"]!;
        var preview = await PreviewAsync(yaml, """{"text":"Hello World!","policy_name":"Tunnel Health"}""");
        // with 不在本機預覽的範圍，不猜測輸出。
        Assert.Equal("unsupported", (string?)preview["state"]);
    }

    [Theory]
    [InlineData("{{ .a.b }}", """{"a":{"b":"巢狀"}}""", "巢狀")]
    [InlineData("{{.n}}|{{ .f }}|{{ .t }}", """{"n":42,"f":36.50,"t":true}""", "42|36.5|true")]
    [InlineData("{{ .none }}|{{ .null }}|{{ .none.deep }}", """{"null":null}""", "<no value>|<no value>|<no value>")]
    [InlineData("{{ if eq .none \"x\" }}a{{ else }}b{{ end }}", "{}", "b")]
    [InlineData("{{if eq .x \"a\\\"}}\"}}{{ if eq .y \"1\" }}內{{ end }}外{{ end }}", """{"x":"a\"}}","y":"1"}""", "內外")]
    [InlineData(" a\\nb<b>{{ .x }}</b>} ", """{"x":"<script>"}""", "a\nb<b><script></b>}")]
    [InlineData("{{ .x }}", """{"x":"c\\nd"}""", "c\nd")]
    public async Task 有限語法依ntfy規則輸出純文字(string template, string payload, string expected)
    {
        var preview = await PreviewAsync(Quote(template), payload);
        Assert.Equal(("complete", expected), ((string?)preview["state"], (string?)preview["message"]));
        Assert.Null(preview["title"]);
    }

    [Theory]
    [InlineData("{{ .x | title }}")]
    [InlineData("{{- .x }}")]
    [InlineData("{{ . }}")]
    [InlineData("{{ range .x }}{{ end }}")]
    [InlineData("{{ if .x }}{{ end }}")]
    [InlineData("{{ if eq .x .y }}{{ end }}")]
    [InlineData("{{ if eq .x \"a\" }}")]
    [InlineData("{{ if eq .x \"\\u0061\" }}{{ end }}")]
    [InlineData("{{ end }}")]
    [InlineData("{{ else }}")]
    [InlineData("{{ if eq .x \"a\" }}{{ else }}{{ else }}{{ end }}")]
    [InlineData("{{ if eq .x \"a\" }}{{ else }}{{ else if eq .x \"b\" }}{{ end }}")]
    [InlineData("{{ .x")]
    [InlineData("{{ env \"HOME\" }}")]
    [InlineData("{{ call .x }}")]
    [InlineData("{{/* c */}}")]
    public async Task 其他語法保留原文但標示無法預覽(string template)
    {
        foreach (var payload in new[] { null, """{"x":"a"}""" })
        {
            var preview = await PreviewAsync(Quote(template), payload);
            Assert.Equal("unsupported", (string?)preview["state"]);
            Assert.Null(preview["message"]);
            Assert.Contains("本文", (string?)preview["reason"]);
        }
        Assert.Equal(Quote(template), (string?)(await PostAsync("", Draft(yaml: Quote(template))))["yaml"]);
    }

    [Theory]
    [InlineData("{{ .a.b }}", """{"a":null}""")]
    [InlineData("{{ .a.b }}", """{"a":"文字"}""")]
    [InlineData("{{ if eq .n \"1\" }}{{ end }}", """{"n":1}""")]
    public async Task ntfy會執行失敗的資料不顯示結果(string template, string payload) =>
        Assert.Equal("failed", (string?)(await PreviewAsync(Quote(template), payload))["state"]);

    [Theory]
    [InlineData("""{"x":{"a":1}}""")]
    [InlineData("""{"x":[1]}""")]
    [InlineData("""{"x":1234567}""")]
    [InlineData("""{"x":1e400}""")]
    public async Task 輸出格式不確定的值不猜測(string payload) =>
        Assert.Equal("unsupported", (string?)(await PreviewAsync(Quote("{{ .x }}"), payload))["state"]);

    [Fact]
    public async Task 優先度無效時說明ntfy不會接受()
    {
        foreach (var (priority, state) in new[] { ("9", "failed"), ("urgent", "complete"), ("{{ .x }}", "failed"), ("''", "complete") })
            Assert.Equal(state, (string?)(await PreviewAsync($"title: a\npriority: {(priority == "''" ? "''" : $"'{priority}'")}", """{"x":"很高"}"""))["state"]);
        Assert.Equal("5", (string?)(await PreviewAsync("title: a\npriority: max", "{}"))["priority"]);
        Assert.Equal("3", (string?)(await PreviewAsync("title: a", "{}"))["priority"]);
    }

    [Fact]
    public async Task 超過節點深度輸出或時間即停止且仍可儲存()
    {
        static string Nest(int depth) => string.Concat(Enumerable.Repeat("{{ if eq .x \"a\" }}", depth)) + "b" + string.Concat(Enumerable.Repeat("{{ end }}", depth));
        var big = $$"""{"x":"{{new string('a', 3300)}}"}""";
        Assert.Equal("complete", (string?)(await PreviewAsync(Quote(string.Concat(Enumerable.Repeat("{{ .x }}", 512))), """{"x":"a"}"""))["state"]);
        Assert.Equal("complete", (string?)(await PreviewAsync(Quote(Nest(16)), """{"x":"a"}"""))["state"]);
        Assert.Equal("complete", (string?)(await PreviewAsync(Quote(string.Concat(Enumerable.Repeat("{{ .x }}", 9))), big))["state"]);
        foreach (var (template, payload) in new[] { (string.Concat(Enumerable.Repeat("{{ .x }}", 513)), """{"x":"a"}"""), (Nest(17), """{"x":"a"}"""), (string.Concat(Enumerable.Repeat("{{ .x }}", 10)), big) })
        {
            var preview = await PreviewAsync(Quote(template), payload);
            Assert.Equal("stopped", (string?)preview["state"]);
            Assert.Null(preview["message"]);
            await PostAsync("", Draft("t" + Guid.NewGuid().ToString("N"), Quote(template)));
        }
        lab.Time.AutoAdvanceAmount = TimeSpan.FromMilliseconds(60);
        Assert.Equal("stopped", (string?)(await PreviewAsync(Quote("{{ .x }}{{ .x }}{{ .x }}"), """{"x":"a"}"""))["state"]);
        lab.Time.AutoAdvanceAmount = TimeSpan.Zero;
    }

    [Theory]
    [InlineData("[]", null)]
    [InlineData("{\n\"a\":1,\n\"a\":MARK}", 3)]
    [InlineData("{\"a\":1,\"a\":2}", null)]
    [InlineData("", 1)]
    [InlineData("deep", 1)]
    [InlineData("large", null)]
    public async Task 範例資料沿用試送限制並指出行列(string payload, int? line)
    {
        payload = payload switch { "deep" => "{\"a\":" + new string('[', 16) + new string(']', 16) + "}", "large" => $"{{\"a\":\"{new string('x', 32761)}\"}}", _ => payload };
        var response = await browser.SendAsync("POST", Root + "/validate", token, new { yaml = "title: a", payload });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("MARK", text);
        Assert.Equal(("payload", line), ((string?)JsonNode.Parse(text)!["field"], (int?)JsonNode.Parse(text)!["line"]));
    }

    [Fact]
    public async Task 整數優先度轉為字串其餘原文不變()
    {
        const string yaml = "---\n# 說明\ntitle: \"🙂 \\\"引號\\\"\"\nmessage: |\n  第一行\n\n  {{ .x | title }}\npriority: 5 # 最高\n...\n";
        var created = await PostAsync("", Draft(yaml: "\ufeff" + yaml));
        Assert.Equal(yaml.Replace("5 #", "'5' #"), (string?)created["yaml"]);
    }

    [Fact]
    public async Task 建立更新與衝突保留歷史並只稽核識別碼()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", Root, token, Draft())).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Root, null, Draft())).StatusCode);
        var created = await PostAsync("", Draft(yaml: "title: CE_DRAFT_TEXT"));
        var id = (string)created["id"]!;
        Assert.Equal((1, "untested"), ((int)created["revision"]!, (string)created["status"]!));

        var updated = await SendAsync("PUT", $"/{id}", new { revision = 1, name = "renamed", displayName = "CE_DRAFT_LABEL", description = "說明", yaml = "title: new" });
        Assert.Equal((2, "renamed", "title: new"), ((int)updated["revision"]!, (string)updated["name"]!, (string)updated["yaml"]!));
        // 內容相同時不增加修訂，避免只按儲存就撤下實測結果。
        Assert.Equal(2, (int)(await SendAsync("PUT", $"/{id}", new { revision = 2, name = "renamed", displayName = "CE_DRAFT_LABEL", description = "說明", yaml = "title: new" }))["revision"]!);

        var stale = await browser.SendAsync("PUT", $"{Root}/{id}", token, new { revision = 1, name = "late", displayName = "", description = "", yaml = "title: late" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("conflict", (string?)(await stale.Content.ReadFromJsonAsync<JsonNode>())!["code"]);
        Assert.Equal("title: new", (string?)(await GetAsync($"/{id}"))["yaml"]);

        var restored = await PostAsync($"/{id}/restore", new { revision = 2, from = 1 });
        Assert.Equal((3, "title: CE_DRAFT_TEXT", "ce-proxmox"), ((int)restored["revision"]!, (string)restored["yaml"]!, (string)restored["name"]!));
        var history = (await GetAsync($"/{id}/revisions")).AsArray();
        Assert.Equal([(3, 1), (2, null), (1, null)], history.Select(r => ((int)r!["number"]!, (int?)r["restoredFrom"])));
        Assert.Equal("title: new", (string?)(await GetAsync($"/{id}/revisions/2"))["yaml"]);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync("POST", $"{Root}/{id}/restore", token, new { revision = 3, from = 9 })).StatusCode);

        Assert.Equal($"template.draft.create {id}#1,template.draft.update {id}#2,template.draft.restore {id}#3",
            lab.Scalar("SELECT group_concat(Action || ' ' || Username) FROM AuditEntries WHERE Action LIKE 'template.draft.%' AND Outcome='Succeeded'"));
        foreach (var format in new[] { "json", "csv" })
            Assert.DoesNotContain("CE_DRAFT", await browser.Http.GetStringAsync($"/api/audit/export?format={format}"));
        Assert.DoesNotContain("CE_DRAFT", lab.Log.Text);
    }

    [Fact]
    public async Task 名稱不合規則或重複時拒絕且不覆寫()
    {
        await PostAsync("", Draft("taken", "title: original"));
        foreach (var name in new[] { "taken", "grafana", "yes", "TRUE", "0", "", "a.yml", "../a", "a/b", "a\\b", "a b", "中", "a\n", new string('a', 65) })
        {
            var response = await browser.SendAsync("POST", Root, token, Draft(name));
            Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, name);
            Assert.Equal("name", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["field"]);
        }
        foreach (var body in new object[] { new { name = "a", displayName = new string('a', 101), description = "", yaml = Yaml }, new { name = "a", displayName = "a\nb", description = "", yaml = Yaml },
            new { name = "a", displayName = "", description = new string('a', 201), yaml = Yaml }, new { name = "a", displayName = "", description = "", yaml = Yaml, path = "/etc" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", Root, token, body)).StatusCode);
        Assert.Equal("title: original", lab.Scalar("SELECT Yaml FROM NotificationTemplateRevisions"));
    }

    [Fact]
    public async Task 封存後唯讀並釋出名稱()
    {
        var id = (string)(await PostAsync("", Draft()))["id"]!;
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", $"{Root}/{id}/archive", token, new { revision = 0 })).StatusCode);
        Assert.NotNull((await PostAsync($"/{id}/archive", new { revision = 1 }))["archivedAt"]);
        foreach (var (method, path, body) in new (string, string, object)[] { ("PUT", "", new { revision = 1, name = "x", displayName = "", description = "", yaml = Yaml }),
            ("POST", "/restore", new { revision = 1, from = 1 }), ("POST", "/archive", new { revision = 1 }), ("POST", "/link", new { revision = 1 }) })
            Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync(method, $"{Root}/{id}{path}", token, body)).StatusCode);
        Assert.Equal(Yaml, (string?)(await GetAsync($"/{id}"))["yaml"]);
        Assert.NotEqual(id, (string?)(await PostAsync("", Draft()))["id"]);
        Assert.Equal(2, (await GetAsync(""))["items"]!.AsArray().Count);
    }

    [Fact]
    public async Task 對應只接受已登錄的同名模板且改變後重新計算()
    {
        var id = (string)(await PostAsync("", Draft()))["id"]!;
        var missing = await browser.SendAsync("POST", $"{Root}/{id}/link", token, new { revision = 1 });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Contains("登錄", (string?)(await missing.Content.ReadFromJsonAsync<JsonNode>())!["title"]);
        var catalog = (await (await browser.SendAsync("POST", "/api/test-notifications/templates", token, new { revision = 0, name = "ce-proxmox" })).Content.ReadFromJsonAsync<JsonNode>())!;
        var catalogId = (string)catalog["items"]!.AsArray().Single(t => (string?)t!["name"] == "ce-proxmox")!["id"]!;
        var linked = await PostAsync($"/{id}/link", new { revision = 1 });
        Assert.Equal(("ce-proxmox", 1), ((string?)linked["link"]!["name"], (int)linked["link"]!["revision"]!));

        // 改名後原本的對應仍指向已安裝的名稱，另一份同名草稿不能搶走。
        await SendAsync("PUT", $"/{id}", new { revision = 1, name = "renamed", displayName = "", description = "", yaml = Yaml });
        var other = (string)(await PostAsync("", Draft()))["id"]!;
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", $"{Root}/{other}/link", token, new { revision = 1 })).StatusCode);
        Assert.Null((await SendAsync("DELETE", $"/{id}/link", new { revision = 2 }))["link"]);
        await PostAsync($"/{other}/link", new { revision = 1 });

        var removed = await browser.SendAsync("DELETE", $"/api/test-notifications/templates/{catalogId}", token, new { revision = 1 });
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Null((await GetAsync($"/{other}"))["link"]);
        Assert.Equal(3L, lab.Scalar("SELECT count(*) FROM AuditEntries WHERE Action IN ('template.draft.link','template.draft.unlink')"));
    }

    [Fact]
    public async Task 範例資料不寫入資料庫日誌或稽核()
    {
        await PreviewAsync(Yaml, """{"title":"CE_SAMPLE_JSON","message":"x"}""");
        Assert.DoesNotContain("CE_SAMPLE_JSON", lab.ReadDatabase());
        Assert.DoesNotContain("CE_SAMPLE_JSON", lab.Log.Text);
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM AuditEntries WHERE Action LIKE 'template.%'"));
    }

    [Fact]
    public async Task 資料庫無法寫入時整筆回滾並說明()
    {
        lab.ExecuteSql("CREATE TRIGGER block BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'blocked'); END");
        var response = await browser.SendAsync("POST", Root, token, Draft());
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("storage-unavailable", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["code"]);
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM NotificationTemplates"));
    }

    [Fact]
    public async Task 停用編輯後保留草稿與匯出()
    {
        var id = (string)(await PostAsync("", Draft()))["id"]!;
        lab.Settings["NotificationTemplates:Enabled"] = "false";
        await SignInAsync();
        Assert.False((bool)(await browser.Http.GetFromJsonAsync<JsonNode>("/api/session"))!["templatesEnabled"]!);
        Assert.False((bool)(await GetAsync(""))["editable"]!);
        foreach (var (path, body) in new (string, object)[] { ("", Draft("other")), ("/validate", new { yaml = Yaml }), ($"/{id}/archive", new { revision = 1 }) })
            Assert.Equal(HttpStatusCode.Forbidden, (await browser.SendAsync("POST", Root + path, token, body)).StatusCode);
        Assert.Equal(Yaml, await browser.Http.GetStringAsync($"{Root}/{id}/revisions/1/export"));
    }

    [Fact]
    public async Task 匯出重匯保留中文引號與多行且檔名只用草稿名稱()
    {
        const string yaml = "title: \"中文 \\\"引號\\\"\"\nmessage: |\n  第一行 '單引號'\n\n  {{ .x | trunc 20 }}\npriority: '4'\n";
        var imported = await PostAsync("", new { name = "round-trip", displayName = "顯示名稱", description = "描述", yaml, imported = true });
        var response = await browser.Http.GetAsync($"{Root}/{imported["id"]}/revisions/1/export");
        Assert.Equal("application/yaml", response.Content.Headers.ContentType!.MediaType);
        Assert.Equal("round-trip.yml", response.Content.Headers.ContentDisposition!.FileName);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(yaml), bytes);
        var again = await PostAsync("", new { name = "copy", displayName = "", description = "", yaml = System.Text.Encoding.UTF8.GetString(bytes), imported = true });
        Assert.Equal(yaml, (string?)again["yaml"]);
        await SendAsync("PUT", $"/{imported["id"]}", new { revision = 1, name = "later", displayName = "", description = "", yaml = "title: later" });
        Assert.Equal(yaml, await browser.Http.GetStringAsync($"{Root}/{imported["id"]}/revisions/1/export"));
        Assert.Equal(HttpStatusCode.NotFound, (await browser.Http.GetAsync($"{Root}/{imported["id"]}/revisions/8/export")).StatusCode);
        Assert.Equal(2L, lab.Scalar("SELECT count(*) FROM AuditEntries WHERE Action='template.draft.import'"));
    }

    [Fact]
    public async Task 每個參考都能以不同名稱複製()
    {
        foreach (var reference in (await GetAsync(""))["references"]!.AsArray())
            Assert.Equal((string?)reference!["yaml"], (string?)(await PostAsync("", Draft("my-" + reference["name"], (string)reference["yaml"]!)))["yaml"]);
    }

    /// <summary>以單引號字串包住模板語法，只測語法而不受 YAML 跳脫影響。</summary>
    private static string Quote(string template) => $"message: '{template.Replace("'", "''")}'";

    /// <summary>建立草稿的內容。</summary>
    private static object Draft(string name = "ce-proxmox", string yaml = Yaml) => new { name, displayName = "", description = "", yaml };

    /// <summary>驗證並取得預覽；沒有範例資料時只判斷語法。</summary>
    private async Task<JsonNode> PreviewAsync(string yaml, string? payload) => (await PostAsync("/validate", new { yaml, payload }))["preview"]!;

    /// <summary>送出預期成功的新增或操作。</summary>
    private Task<JsonNode> PostAsync(string path, object body) => SendAsync("POST", path, body);

    /// <summary>送出預期成功的請求，失敗時只列出狀態與後台說明。</summary>
    private async Task<JsonNode> SendAsync(string method, string path, object body)
    {
        var response = await browser.SendAsync(method, Root + path, token, body);
        Assert.True(response.IsSuccessStatusCode, $"{method} {path} {(int)response.StatusCode} {(response.IsSuccessStatusCode ? "" : await response.Content.ReadAsStringAsync())}");
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    /// <summary>建立兩個修訂的草稿，供查詢測試使用。</summary>
    private async Task SeedAsync()
    {
        await using var db = await OpenDatabaseAsync();
        var now = lab.Time.GetUtcNow();
        db.NotificationTemplates.Add(new() { Id = "seed", Name = "ce-proxmox", Revision = 2, UpdatedAt = now });
        db.NotificationTemplateRevisions.AddRange(
            new() { TemplateId = "seed", Number = 1, Name = "ce-proxmox", DisplayName = "", Description = "", Yaml = "message: old\n", CreatedAt = now },
            new() { TemplateId = "seed", Number = 2, Name = "ce-proxmox", DisplayName = "", Description = "", Yaml = "message: new\n", CreatedAt = now });
        await db.SaveChangesAsync();
    }

    /// <summary>取得獨立的資料庫連線。</summary>
    private Task<AdminDbContext> OpenDatabaseAsync() =>
        lab.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();

    /// <summary>啟動或重新啟動後登入。</summary>
    private async Task SignInAsync()
    {
        browser = await lab.SignInAsync();
        token = await browser.GetTokenAsync();
    }

    /// <summary>讀取成功的查詢。</summary>
    private async Task<JsonNode> GetAsync(string path) => (await browser.Http.GetFromJsonAsync<JsonNode>(Root + path))!;
}
