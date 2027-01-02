using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace CueEchoes.Api.Tests;

/// <summary>管理端的狀態、暫停、恢復與投遞紀錄。</summary>
public sealed class RelayEndpointTests : IAsyncLifetime
{
    private RelayLab lab = null!;
    private Browser browser = null!;
    private string token = "";

    /// <summary>由各測試調整設定後再登入。</summary>
    public async Task InitializeAsync() => lab = await RelayLab.CreateAsync();

    /// <summary>停止後台與替身。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 未登入或缺少防偽權杖時不能讀寫()
    {
        await SignInAsync();
        var anonymous = lab.Admin.Open();
        foreach (var path in new[] { "status", "deliveries" })
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync("GET", $"/api/relay/{path}")).StatusCode);
        foreach (var path in new[] { "pause", "resume" })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.SendAsync("POST", $"/api/relay/{path}", await anonymous.GetTokenAsync())).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", $"/api/relay/{path}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync("GET", $"/api/relay/{path}")).StatusCode);
        }
        Assert.Equal(0L, lab.Admin.Scalar("SELECT count(*) FROM RelayStates"));
        Assert.Equal(503, (await lab.PostAsync()).Status);
    }

    [Fact]
    public async Task 確認後恢復並可再次暫停且都有稽核()
    {
        await SignInAsync();
        var initial = await ReadStatusAsync();
        Assert.Equal(("listening", true, null, null, false), ((string?)initial["deployment"], (bool)initial["paused"]!, (string?)initial["problem"], (string?)initial["resumeProblem"], (bool)initial["readOnly"]!));
        Assert.Equal((RelayLab.Path, "cloudflare", ""), ((string?)initial["path"], (string?)initial["topic"], (string?)initial["template"]));

        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("resume")).StatusCode);
        Assert.False((bool)(await ReadStatusAsync())["paused"]!);
        Assert.Equal(200, (await lab.PostAsync()).Status);

        // 暫停不需要 ntfy 或有效的憑證。
        await lab.Ntfy.DisposeAsync();
        File.Delete(lab.Admin.Settings["Relay:Cloudflare:PublisherTokenFile"]);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("pause")).StatusCode);
        Assert.True((bool)(await ReadStatusAsync())["paused"]!);
        Assert.Equal(503, (await lab.PostAsync()).Status);

        var audit = (await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]!.AsArray();
        Assert.Equal([("relay.pause", "cloudflare", "succeeded"), ("relay.resume", "cloudflare", "succeeded")],
            audit.Select(entry => ((string)entry!["action"]!, (string)entry["topic"]!, (string)entry["outcome"]!)));
    }

    [Theory]
    [InlineData("Relay:Enabled", "false", "disabled", "Relay:Enabled")]
    [InlineData("Relay:Cloudflare:Topic", "a*", "unavailable", "Relay:Cloudflare:Topic")]
    [InlineData("Relay:Cloudflare:SecretFile", "/nonexistent/relay", "unavailable", "Relay:Cloudflare:SecretFile")]
    [InlineData("Writes:ReadOnly", "true", "listening", "Writes:ReadOnly")]
    public async Task 部署條件不符時不能恢復但可以暫停(string key, string value, string deployment, string reason)
    {
        lab.Admin.Settings[key] = value;
        await SignInAsync();

        var status = await ReadStatusAsync();
        Assert.Equal(deployment, (string?)status["deployment"]);
        Assert.Contains(reason, (string?)status["resumeProblem"]);
        if (deployment == "unavailable")
            Assert.Contains(reason, (string?)status["problem"]);
        Assert.DoesNotContain("/nonexistent", status.ToJsonString());

        var refused = await PostAsync("resume");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        var problem = (await refused.Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.Equal("relay-not-ready", (string?)problem["code"]);
        Assert.Contains(reason, (string?)problem["title"]);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("pause")).StatusCode);
        Assert.Equal(1L, lab.Admin.Scalar("SELECT Paused FROM RelayStates"));
    }

    [Fact]
    public async Task 執行中憑證失效時顯示原因且不能恢復()
    {
        await SignInAsync();
        File.Delete(lab.Admin.Settings["Relay:Cloudflare:PublisherTokenFile"]);

        var status = await ReadStatusAsync();

        Assert.Equal("listening", (string?)status["deployment"]);
        Assert.Contains("Relay:Cloudflare:PublisherTokenFile", (string?)status["problem"]);
        Assert.Equal(HttpStatusCode.Conflict, (await PostAsync("resume")).StatusCode);
    }

    [Fact]
    public async Task 恢復的稽核無法寫入時整筆取消()
    {
        await SignInAsync();
        RefuseAudit();

        var response = await PostAsync("resume");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("storage-unavailable", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["code"]);
        Assert.Equal(0L, lab.Admin.Scalar("SELECT count(*) FROM RelayStates"));
        Assert.Equal(503, (await lab.PostAsync()).Status);
    }

    [Fact]
    public async Task 暫停無法保存時回報失敗但本次執行期間停止發布()
    {
        await SignInAsync();
        await PostAsync("resume");
        RefuseAudit();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await PostAsync("pause")).StatusCode);

        Assert.Equal(0L, lab.Admin.Scalar("SELECT Paused FROM RelayStates"));
        Assert.Equal(503, (await lab.PostAsync()).Status);
        var status = await ReadStatusAsync();
        Assert.Equal((true, false), ((bool)status["paused"]!, (bool)status["pauseSaved"]!));

        lab.Admin.ExecuteSql("DROP TRIGGER refuse");
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("pause")).StatusCode);
        Assert.True((bool)(await ReadStatusAsync())["pauseSaved"]!);
        Assert.Equal(HttpStatusCode.NoContent, (await PostAsync("resume")).StatusCode);
        Assert.Equal(200, (await lab.PostAsync()).Status);
    }

    [Fact]
    public async Task 無法讀取資料庫時標示未知而不是空白()
    {
        await SignInAsync();
        lab.Admin.ExecuteSql("DROP TABLE RelayStates; DROP TABLE RelayDeliveries");

        var status = await ReadStatusAsync();

        Assert.Null(status["paused"]);
        Assert.Null(status["history"]);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await browser.SendAsync("GET", "/api/relay/deliveries")).StatusCode);
    }

    [Fact]
    public async Task 狀態分開顯示最近成功與最後失敗()
    {
        await SignInAsync();
        await PostAsync("resume");
        var empty = (await ReadStatusAsync())["history"]!;
        Assert.Equal((null, null, 0), (empty["lastAccepted"], empty["lastFailure"], (int)empty["unresolved"]!));

        await lab.PostAsync();
        lab.Admin.Time.Advance(TimeSpan.FromSeconds(1));
        lab.Ntfy.Respond = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
        var refused = JsonNode.Parse((await lab.PostAsync()).Body)!;

        var history = (await ReadStatusAsync())["history"]!;
        Assert.Equal(("accepted", 200), ((string?)history["lastAccepted"]!["outcome"], (int)history["lastAccepted"]!["upstreamStatus"]!));
        Assert.EndsWith("+00:00", (string?)history["lastAccepted"]!["startedAt"]);
        Assert.Equal(("rejected", 403, (string?)refused["trackingId"]),
            ((string?)history["lastFailure"]!["outcome"], (int)history["lastFailure"]!["upstreamStatus"]!, (string?)history["lastFailure"]!["trackingId"]));
        // 最近的成功與失敗和清單是同一筆。
        var items = (await ReadDeliveriesAsync())["items"]!.AsArray();
        Assert.Equal([history["lastFailure"]!.ToJsonString(), history["lastAccepted"]!.ToJsonString()], items.Select(item => item!.ToJsonString()));
        Assert.Equal(["durationMs", "messageId", "outcome", "source", "startedAt", "topic", "trackingId", "unresolved", "upstreamStatus"],
            items[0]!.AsObject().Select(field => field.Key).Order());
    }

    [Fact]
    public async Task 入口拒絕只累計次數與觀測起點()
    {
        var started = lab.Admin.Time.GetUtcNow();
        await SignInAsync();
        lab.Admin.Time.Advance(TimeSpan.FromMinutes(1));
        await lab.SendAsync("GET", "/zqmarker");
        await lab.SendAsync("GET", RelayLab.Path);
        await lab.SendAsync("POST", RelayLab.Path + "?zqmarker");
        await lab.SendAsync("POST", RelayLab.Path, "cf-webhook-auth: zqmarker\r\n");
        await lab.SendAsync("POST", RelayLab.Path, "cf-webhook-auth: zqmarker\r\n");
        await lab.PostAsync();
        await PostAsync("resume");
        await lab.PostAsync("{");
        await lab.PostAsync(contentType: "text/plain");
        await lab.PostAsync(new string('x', 65537));
        await lab.PostAsync();

        var refusals = (await ReadStatusAsync())["refusals"]!;

        Assert.Equal(started, DateTimeOffset.Parse((string)refusals["since"]!), TimeSpan.FromSeconds(1));
        Assert.Equal("""{"400":2,"403":2,"404":1,"405":1,"413":1,"415":1,"429":0,"503":1}""", refusals["counts"]!.ToJsonString());
        Assert.Equal(1L, lab.Admin.Scalar("SELECT count(*) FROM RelayDeliveries"));
        Assert.DoesNotContain("zqmarker", lab.Admin.Log.Text + lab.Admin.ReadDatabase());
    }

    [Fact]
    public async Task 投遞紀錄由新到舊分頁並可依結果篩選()
    {
        await SignInAsync();
        Seed(120, "Accepted", TimeSpan.FromDays(1));
        Seed(2, "Rejected", TimeSpan.FromHours(3));
        Seed(1, "Unknown", TimeSpan.FromHours(2));
        Seed(1, "Pending", TimeSpan.FromHours(1));
        Seed(1, "Pending", TimeSpan.Zero);

        var first = await ReadDeliveriesAsync();
        Assert.Equal((50, 125, 1, 14), (first["items"]!.AsArray().Count, (int)first["total"]!, (int)first["page"]!, (int)first["retentionDays"]!));
        Assert.Equal([("pending", false), ("pending", true), ("unknown", true), ("rejected", false)],
            first["items"]!.AsArray().Take(4).Select(item => ((string)item!["outcome"]!, (bool)item["unresolved"]!)));
        var all = new List<string>();
        for (var page = 1; page <= 4; page++)
            all.AddRange((await ReadDeliveriesAsync($"?page={page}"))["items"]!.AsArray().Select(item => (string)item!["trackingId"]!));
        Assert.Equal((125, 125), (all.Count, all.Distinct().Count()));

        foreach (var (result, expected) in new[] { ("accepted", 120), ("rejected", 2), ("unknown", 1), ("pending", 2), ("unresolved", 2) })
            Assert.Equal(expected, (int)(await ReadDeliveriesAsync($"?result={result}"))["total"]!);
        Assert.Equal(2, (int)(await ReadStatusAsync())["history"]!["unresolved"]!);
        foreach (var query in new[] { "?result=x", "?result=", "?page=0", "?page=-1", "?page=x", "?page=1&page=2", "?result=accepted&result=unknown" })
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("GET", "/api/relay/deliveries" + query)).StatusCode);
    }

    [Fact]
    public async Task 已結案紀錄依期限或筆數先到先清且保留未決()
    {
        await SignInAsync();
        await PostAsync("resume");
        Seed(3, "Accepted", TimeSpan.FromDays(14) + TimeSpan.FromSeconds(1));
        Seed(3, "Rejected", TimeSpan.FromDays(14) + TimeSpan.FromSeconds(1));
        Seed(2, "Unknown", TimeSpan.FromDays(400));
        Seed(1, "Pending", TimeSpan.FromDays(400));
        Seed(1, "Accepted", TimeSpan.FromDays(14) - TimeSpan.FromMinutes(1));

        // 過期的成功不能在狀態中出現，即使還沒有清理。
        Assert.Equal(DateTimeOffset.Parse((string)(await ReadStatusAsync())["history"]!["lastAccepted"]!["startedAt"]!), lab.Admin.Time.GetUtcNow() - TimeSpan.FromDays(14), TimeSpan.FromMinutes(2));
        Assert.Equal(4, (int)(await ReadDeliveriesAsync())["total"]!);
        Assert.Equal(4L, lab.Admin.Scalar("SELECT count(*) FROM RelayDeliveries"));

        Seed(10_005, "Accepted", TimeSpan.FromHours(1));
        await lab.PostAsync();

        Assert.Equal(10_000L, lab.Admin.Scalar("SELECT count(*) FROM RelayDeliveries WHERE Outcome = 'Accepted'"));
        Assert.Equal(3L, lab.Admin.Scalar("SELECT count(*) FROM RelayDeliveries WHERE Outcome <> 'Accepted'"));
        // 刪除的是最舊的。
        Assert.Equal("abcDEF123456", lab.Admin.Scalar("SELECT MessageId FROM RelayDeliveries ORDER BY StartedAt DESC LIMIT 1"));
        Assert.Equal(0L, lab.Admin.Scalar($"SELECT count(*) FROM RelayDeliveries WHERE Outcome = 'Accepted' AND StartedAt < {(lab.Admin.Time.GetUtcNow() - TimeSpan.FromDays(1)).ToUnixTimeMilliseconds()}"));
    }

    [Fact]
    public async Task 管理端回應與稽核沒有憑證及檔案位置()
    {
        await SignInAsync();
        await PostAsync("resume");
        await lab.PostAsync("""{"text":"zqmarker-text","policy_name":"zqmarker-policy"}""");

        var text = (await ReadStatusAsync()).ToJsonString() + (await ReadDeliveriesAsync()).ToJsonString()
            + await browser.Http.GetStringAsync("/api/audit") + lab.Admin.Log.Text + lab.Admin.ReadDatabase();

        foreach (var secret in new[] { lab.Secret, lab.Token, "zqmarker", "relay-secret", "relay-token" })
            Assert.DoesNotContain(secret, (await ReadStatusAsync()).ToJsonString() + (secret.StartsWith("relay-") ? "" : text));
    }

    /// <summary>直接寫入過去的紀錄，時間各差一毫秒。</summary>
    private void Seed(int count, string outcome, TimeSpan age)
    {
        var start = (lab.Admin.Time.GetUtcNow() - age).ToUnixTimeMilliseconds();
        lab.Admin.ExecuteSql($"""
            WITH RECURSIVE n(i) AS (SELECT 0 UNION ALL SELECT i + 1 FROM n WHERE i + 1 < {count})
            INSERT INTO RelayDeliveries (TrackingId, Source, Topic, StartedAt, Outcome) SELECT hex(randomblob(6)), 'cloudflare', 'cloudflare', {start} - i, '{outcome}' FROM n
            """);
    }

    /// <summary>讓稽核無法寫入，用來確認狀態一起取消。</summary>
    private void RefuseAudit() => lab.Admin.ExecuteSql("CREATE TRIGGER refuse BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'refused'); END");

    /// <summary>啟動並登入。</summary>
    private async Task SignInAsync()
    {
        browser = await lab.Admin.SignInAsync();
        token = await browser.GetTokenAsync();
    }

    /// <summary>暫停或恢復。</summary>
    private Task<HttpResponseMessage> PostAsync(string action) => browser.SendAsync("POST", $"/api/relay/{action}", token);

    /// <summary>目前狀態。</summary>
    private async Task<JsonNode> ReadStatusAsync() => (await browser.Http.GetFromJsonAsync<JsonNode>("/api/relay/status"))!;

    /// <summary>一頁投遞紀錄。</summary>
    private async Task<JsonNode> ReadDeliveriesAsync(string query = "") => (await browser.Http.GetFromJsonAsync<JsonNode>("/api/relay/deliveries" + query))!;
}
