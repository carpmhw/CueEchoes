using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace CueEchoes.Api.Tests;

/// <summary>收件規則：先限流，再核對路徑、方法、查詢與 Secret，最後才解析內容。拒絕時一律沒有上游請求。</summary>
public sealed class RelayRequestTests : IAsyncLifetime
{
    private RelayLab lab = null!;

    /// <summary>由各測試調整設定後再啟動。</summary>
    public async Task InitializeAsync() => lab = await RelayLab.CreateAsync();

    /// <summary>停止後台與替身。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 路徑方法與查詢依序檢查()
    {
        await lab.StartAsync();
        var auth = $"cf-webhook-auth: {lab.Secret}\r\nContent-Type: application/json\r\n";
        var body = Encoding.UTF8.GetBytes(RelayLab.Minimal);

        Assert.Equal(404, (await lab.SendAsync("GET", "/other?x=1", auth)).Status);
        foreach (var method in new[] { "GET", "HEAD", "PUT", "DELETE", "OPTIONS" })
        {
            var response = await lab.SendAsync(method, RelayLab.Path + "?x=1", auth);
            Assert.Equal(405, response.Status);
            Assert.Contains("Allow: POST", response.Headers);
        }
        // 查詢字串連空白都不接受，避免有人把憑證放進網址。
        foreach (var query in new[] { "?", "?x=1", "?cf-webhook-auth=secret" })
            Assert.Equal(400, (await lab.SendAsync("POST", RelayLab.Path + query, auth, body)).Status);
        // 查詢先於驗證，沒有憑證時結果相同。
        Assert.Equal(400, (await lab.SendAsync("POST", RelayLab.Path + "?x=1")).Status);
        Assert.Equal(0, lab.Published);
        Assert.Equal(200, (await lab.SendAsync("POST", RelayLab.Path, auth, body)).Status);
    }

    [Theory]
    [InlineData("")]
    [InlineData("cf-webhook-auth:\r\n")]
    [InlineData("cf-webhook-auth:   \r\n")]
    [InlineData("cf-webhook-auth: wrong\r\n")]
    [InlineData("cf-webhook-auth: {secret}x\r\n")]
    [InlineData("cf-webhook-auth: {secret}, {secret}\r\n")]
    [InlineData("cf-webhook-auth: {secret}\r\ncf-webhook-auth: {secret}\r\n")]
    [InlineData("cf-webhook-auth: wrong\r\ncf-webhook-auth: {secret}\r\n")]
    [InlineData("Authorization: Bearer {secret}\r\n")]
    [InlineData("Authorization: Bearer {token}\r\ncf-webhook-auth: {token}\r\n")]
    public async Task 沒有唯一正確的Secret時統一拒絕(string header)
    {
        await lab.StartAsync();

        header = header.Replace("{secret}", lab.Secret).Replace("{token}", lab.Token);
        // 內容有誤、類型不符或超過上限時，沒有通過驗證的人也看不出差別。
        foreach (var (type, body) in new[] { ("application/json", RelayLab.Minimal), ("application/json", "{"), ("text/plain", "x") })
        {
            var response = await lab.SendAsync("POST", RelayLab.Path, $"{header}Content-Type: {type}\r\n", Encoding.UTF8.GetBytes(body));
            Assert.Equal((403, ""), (response.Status, response.Body));
        }
        Assert.Equal(0, lab.Published);
        Assert.Empty(lab.ReadDeliveries());
    }

    [Fact]
    public async Task 輪替Secret後立即採用新值()
    {
        await lab.StartAsync();
        Assert.Equal(200, (await lab.PostAsync()).Status);
        var next = RelayLab.NewSecret();
        lab.Admin.WriteSecret("relay-secret", next);

        Assert.Equal(403, (await lab.PostAsync()).Status);
        Assert.Equal(200, (await lab.SendAsync("POST", RelayLab.Path, $"CF-Webhook-Auth: {next}\r\nContent-Type: application/json\r\n", Encoding.UTF8.GetBytes(RelayLab.Minimal))).Status);
    }

    [Fact]
    public async Task 來源配額只計算通過驗證的事件()
    {
        lab.Admin.Settings["Relay:GlobalPerMinute"] = "6000";
        await lab.StartAsync();
        for (var i = 0; i < 70; i++)
            Assert.Equal(403, (await lab.SendAsync("POST", RelayLab.Path, "cf-webhook-auth: wrong\r\n")).Status);

        for (var i = 0; i < 60; i++)
            Assert.Equal(200, (await lab.PostAsync()).Status);
        lab.Admin.Time.Advance(TimeSpan.FromSeconds(20));
        var limited = await lab.PostAsync();

        Assert.Equal(429, limited.Status);
        Assert.Contains("Retry-After: 40", limited.Headers);
        Assert.Equal(60, lab.Published);
        lab.Admin.Time.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(200, (await lab.PostAsync()).Status);
    }

    [Fact]
    public async Task 全域流量在驗證前限制且可以調整()
    {
        lab.Admin.Settings["Relay:GlobalPerMinute"] = "3";
        lab.Admin.Settings["Relay:SourcePerMinute"] = "1";
        await lab.StartAsync();
        Assert.Equal(200, (await lab.PostAsync()).Status);
        Assert.Equal(429, (await lab.PostAsync()).Status);
        Assert.Equal(404, (await lab.SendAsync("GET", "/")).Status);

        foreach (var response in new[] { await lab.SendAsync("GET", "/"), await lab.PostAsync() })
        {
            Assert.Equal(429, response.Status);
            Assert.Contains("Retry-After: 60", response.Headers);
        }
        Assert.Equal(1, lab.Published);
        lab.Admin.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(200, (await lab.PostAsync()).Status);
    }

    [Theory]
    [InlineData(null, 4)]
    [InlineData("2", 2)]
    public async Task 超過並行上限時立即拒絕而不排隊(string? setting, int expected)
    {
        lab.Admin.Settings["Relay:TimeoutSeconds"] = "30";
        if (setting is not null)
            lab.Admin.Settings["Relay:MaxConcurrent"] = setting;
        var release = new TaskCompletionSource();
        lab.Ntfy.Respond = async context =>
        {
            await release.Task;
            await RelayLab.AcceptAsync(context);
        };
        await lab.StartAsync();
        var sending = Enumerable.Range(0, expected).Select(_ => lab.PostAsync()).ToArray();
        while (lab.Published < expected)
            await Task.Delay(10);

        var extra = await lab.PostAsync();

        Assert.Equal(429, extra.Status);
        Assert.Contains("Retry-After: 1", extra.Headers);
        Assert.Equal(expected, lab.Published);
        release.SetResult();
        Assert.All(await Task.WhenAll(sending), response => Assert.Equal(200, response.Status));
        Assert.Equal(200, (await lab.PostAsync()).Status);
    }

    [Theory]
    [InlineData(65536, 200)]
    [InlineData(65537, 413)]
    public async Task 內容上限對固定長度與分塊都有效(int length, int expected)
    {
        await lab.StartAsync();
        var body = """{"text":"a","data":""" + '"' + new string('x', length - 22) + "\"}";
        Assert.Equal(length, body.Length);

        Assert.Equal(expected, (await lab.PostAsync(body)).Status);
        var chunked = string.Concat(body.Chunk(7000).Select(chunk => $"{chunk.Length:x}\r\n{new string(chunk)}\r\n")) + "0\r\n\r\n";
        Assert.Equal(expected, (await RawResponse.SendAsync(lab.Port,
            $"POST {RelayLab.Path} HTTP/1.1\r\nHost: hooks.example.com\r\nConnection: close\r\ncf-webhook-auth: {lab.Secret}\r\nContent-Type: application/json\r\nTransfer-Encoding: chunked\r\n\r\n",
            Encoding.ASCII.GetBytes(chunked))).Status);

        Assert.Equal(expected == 200 ? 2 : 0, lab.Published);
    }

    [Theory]
    [InlineData("application/json", "", 200)]
    [InlineData("application/json; charset=utf-8", "", 200)]
    [InlineData("application/json;charset=\"UTF-8\"", "", 200)]
    [InlineData("application/json", "Content-Encoding: identity\r\n", 200)]
    [InlineData("application/json; charset=big5", "", 415)]
    [InlineData("application/json; charset=utf-16", "", 415)]
    [InlineData("text/plain", "", 415)]
    [InlineData("application/x-www-form-urlencoded", "", 415)]
    [InlineData("application/vnd.cloudflare+json", "", 415)]
    [InlineData("", "", 415)]
    [InlineData("application/json", "Content-Encoding: gzip\r\n", 415)]
    [InlineData("application/json", "Content-Encoding: identity, br\r\n", 415)]
    public async Task 只接受未壓縮的UTF8_JSON(string type, string headers, int expected)
    {
        await lab.StartAsync();

        Assert.Equal(expected, (await lab.PostAsync(headers: headers, contentType: type)).Status);
        Assert.Equal(expected == 200 ? 1 : 0, lab.Published);
    }

    [Theory]
    [InlineData("""{"text":"Hello World!"}""")]
    [InlineData("""{"text":"a","policy_name":null}""")]
    [InlineData("""{"text":"a","policy_name":"Tunnel Health","data":{"severity":"CRITICAL"},"ts":1700000000,"account_id":"x"}""")]
    [InlineData(""" {"data":{"text":1,"text":2},"text":"a","other":[1],"other":2} """)]
    public async Task 接受最小與正式格式(string body)
    {
        await lab.StartAsync();

        Assert.Equal(200, (await lab.PostAsync(body)).Status);
        Assert.Equal(1, lab.Published);
    }

    [Theory]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Text":"a"}""")]
    [InlineData("""{"text":"a"}{"text":"b"}""")]
    [InlineData("""{"text":"a",}""")]
    [InlineData("""{"text":"a"/*x*/}""")]
    [InlineData("""{"text":null}""")]
    [InlineData("""{"text":1}""")]
    [InlineData("""{"text":{"a":1}}""")]
    [InlineData("""{"text":""}""")]
    [InlineData("""{"text":" \n\t"}""")]
    [InlineData("""{"text":"\u0000\u0007"}""")]
    [InlineData("""{"text":"a","text":"b"}""")]
    [InlineData("""{"text":"a","\u0074ext":"b"}""")]
    [InlineData("""{"text":"a","policy_name":"b","policy_name":"b"}""")]
    [InlineData("""{"text":"a","policy_name":1}""")]
    [InlineData("""{"text":"\ud800"}""")]
    [InlineData("""{"text":"a","policy_name":"\udc00"}""")]
    [InlineData("""{"text":"a","\ud800":1}""")]
    public async Task 格式不符時拒絕(string body)
    {
        await lab.StartAsync();

        Assert.Equal(400, (await lab.PostAsync(body)).Status);
        Assert.Equal(0, lab.Published);
        Assert.Empty(lab.ReadDeliveries());
    }

    [Fact]
    public async Task 深度與編碼在忽略的欄位也要檢查()
    {
        await lab.StartAsync();
        // 最外層物件算第一層。
        static string Nested(int depth) => """{"text":"a","data":""" + new string('[', depth - 1) + new string(']', depth - 1) + "}";

        Assert.Equal(200, (await lab.PostAsync(Nested(16))).Status);
        Assert.Equal(400, (await lab.PostAsync(Nested(17))).Status);
        var invalid = (byte[])[.. """{"text":"a","data":" """u8, 0xff, .. "\"}"u8];
        Assert.Equal(400, (await lab.SendAsync("POST", RelayLab.Path, $"cf-webhook-auth: {lab.Secret}\r\nContent-Type: application/json\r\n", invalid)).Status);
        Assert.Equal(1, lab.Published);
    }

    [Theory]
    [InlineData(null, "Cloudflare")]
    [InlineData("  ", "Cloudflare")]
    [InlineData("\n\u0007", "Cloudflare")]
    [InlineData("Tunnel Health", "Cloudflare · Tunnel Health")]
    [InlineData(" Tunnel\r\nHealth\u0000 ", "Cloudflare · Tunnel Health")]
    [InlineData("通道狀態 🚨", "Cloudflare · 通道狀態 🚨")]
    public async Task 標題移除控制字元並省略空白的政策名稱(string? policy, string expected)
    {
        await lab.StartAsync();

        Assert.Equal(200, (await lab.PostAsync(new JsonObject { ["text"] = "內容 🚨\r\n第二行\u0000", ["policy_name"] = policy }.ToJsonString())).Status);

        var sent = ReadWrite();
        Assert.Equal(["topic", "title", "message", "priority"], sent.Select(field => field.Key));
        Assert.Equal(("cloudflare", expected, "內容 🚨\n第二行", 3), ((string)sent["topic"]!, (string)sent["title"]!, (string)sent["message"]!, (int)sent["priority"]!));
    }

    [Theory]
    [InlineData("a", "")]
    [InlineData("中", "")]
    [InlineData("🚨", "a")]
    [InlineData("\"", "")]
    [InlineData("\\", "中")]
    [InlineData("\n", "a")]
    [InlineData("\u2028", "a")]
    public async Task 超長內容完整截斷並標記(string unit, string prefix)
    {
        foreach (var template in new[] { "", "ce-cloudflare" })
        {
            lab.Admin.Settings["Relay:Cloudflare:Template"] = template;
            await lab.StartAsync();
            lab.Ntfy.Writes.Clear();
            var body = new JsonObject { ["text"] = prefix + string.Concat(Enumerable.Repeat(unit, 5000)), ["policy_name"] = string.Concat(Enumerable.Repeat("政策🚨", 200)) };

            Assert.Equal(200, (await lab.PostAsync(body.ToJsonString(new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))).Status);

            var raw = lab.Ntfy.Writes.Single().Split(' ', 3)[2];
            var sent = JsonNode.Parse(raw)!;
            var message = (string)(sent["message"] ?? sent["text"])!;
            Assert.EndsWith("…（已截斷）", message);
            // 接近上限才算沒有截掉太多；ntfy 以位元組計算，超過就會變成附件。
            Assert.InRange(Encoding.UTF8.GetByteCount(raw), 4096 - 24, 4096);
            Assert.DoesNotContain('\uFFFD', raw);
            Assert.Equal("", message[prefix.Length..^"…（已截斷）".Length].Replace(unit, ""));
            var title = (string?)sent["title"] ?? "Cloudflare · " + sent["policy_name"];
            Assert.InRange(Encoding.UTF8.GetByteCount(title), 240, 256);
            Assert.DoesNotContain('\uFFFD', title);
        }
    }

    [Fact]
    public async Task 來路欄位與標頭不影響目的地與憑證()
    {
        IHeaderDictionary? headers = null;
        lab.Ntfy.Respond = context =>
        {
            headers = new HeaderDictionary(context.Request.Headers.ToDictionary());
            return RelayLab.AcceptAsync(context);
        };
        await lab.StartAsync();

        var response = await lab.PostAsync("""
            {"text":"a","topic":"other","title":"x","priority":5,"tags":["x"],"url":"https://evil.invalid","click":"https://evil.invalid",
             "attach":"https://evil.invalid/a","icon":"https://evil.invalid/i","actions":[{"action":"http","url":"https://evil.invalid"}],"email":"a@example.com","delay":"1h"}
            """, "Authorization: Bearer evil\r\nCookie: a=b\r\nX-Topic: other\r\nX-Title: x\r\nPriority: 5\r\nX-Template: 1\r\nIcon: x\r\nAttach: x\r\nX-Forwarded-For: 1.2.3.4\r\nX-Forwarded-Host: evil.invalid\r\n");

        Assert.Equal(200, response.Status);
        Assert.Equal([("/", $"Bearer {lab.Token}")], lab.Ntfy.Requests);
        Assert.Equal(["Authorization", "Content-Length", "Content-Type", "Host"], headers!.Keys.Order());
        Assert.True(JsonNode.DeepEquals(ReadWrite(), new JsonObject { ["topic"] = "cloudflare", ["title"] = "Cloudflare", ["message"] = "a", ["priority"] = 3 }));
    }

    [Fact]
    public async Task 命名模板只送校驗過的欄位()
    {
        lab.Admin.Settings["Relay:Cloudflare:Template"] = "ce-cloudflare";
        lab.Admin.Settings["Relay:Cloudflare:Topic"] = "edge";
        await lab.StartAsync();

        await lab.PostAsync("""{"text":"a","policy_name":"P","topic":"x","priority":5}""", "X-Template: 1\r\n");
        await lab.PostAsync();

        Assert.Equal([("/edge?template=ce-cloudflare", $"Bearer {lab.Token}"), ("/edge?template=ce-cloudflare", $"Bearer {lab.Token}")], lab.Ntfy.Requests);
        Assert.Equal(["""POST /edge {"text":"a","policy_name":"P"}""", """POST /edge {"text":"Hello World!"}"""], lab.Ntfy.Writes);
    }

    /// <summary>唯一一次發布的內容。</summary>
    private JsonObject ReadWrite() => JsonNode.Parse(lab.Ntfy.Writes.Single().Split(' ', 3)[2])!.AsObject();
}
