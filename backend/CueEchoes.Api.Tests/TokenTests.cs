using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using static CueEchoes.Api.Tests.StubNtfyClient;

namespace CueEchoes.Api.Tests;

/// <summary>確認 Token 明文只在建立當次出現，且只能管理一般帳號指定的那一枚。</summary>
public sealed class TokenTests : IAsyncLifetime
{
    private const string Users = """
        [{"username":"boss","role":"admin"},
         {"username":"nas","role":"user","provisioned":true},
         {"username":"ups","role":"user"},
         {"username":"robot","role":"service"},
         {"username":"*","role":"anonymous","default_access":"deny-all"}]
        """;

    private readonly StubNtfyClient ntfy = new() { Users = Reply(200, Users) };
    private readonly AdminLab lab;
    private Browser browser = null!;
    private string token = "";

    /// <summary>開放建立與撤銷，帳號原有兩枚 Token。</summary>
    public TokenTests()
    {
        lab = new AdminLab { Ntfy = ntfy, Settings = { ["Writes:CreateToken"] = "true", ["Writes:RevokeToken"] = "true" } };
        ntfy.Tokens = Reply(200, new JsonArray(NewToken("nas-backup", 1900000000), NewToken("")).ToJsonString());
    }

    /// <summary>登入後台。</summary>
    public async Task InitializeAsync() => await SignInAsync();

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 清單每筆只含六個允許欄位且不回傳明文()
    {
        var managed = ntfy.Tokens.Body![1]!.AsObject();
        managed["provisioned"] = true;
        managed.Remove("last_access");
        var secrets = Secrets();
        var response = await browser.SendAsync("GET", "/api/users/ups/tokens");
        var text = await response.Content.ReadAsStringAsync();
        var items = JsonNode.Parse(text)!["tokens"]!["lastValue"]!.AsArray();

        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.False(secrets.Any(text.Contains), "清單含有明文。");
        Assert.Equal(2, items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i]!.AsObject();
            Assert.Equal(["expiresAt", "id", "label", "lastAccessAt", "masked", "provisioned"], item.Select(p => p.Key).Order());
            Assert.Equal($"tk_…{secrets[i][^4..]}", (string?)item["masked"]);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secrets[i]))), (string?)item["id"]);
        }
        Assert.False((bool)items[0]!["provisioned"]!);
        Assert.True((bool)items[1]!["provisioned"]!);
        Assert.Equal("nas-backup", (string?)items[0]!["label"]);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900000000), (DateTimeOffset)items[0]!["expiresAt"]!);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1766640000), (DateTimeOffset)items[0]!["lastAccessAt"]!);
        Assert.Null(items[1]!["expiresAt"]);
        Assert.Null(items[1]!["lastAccessAt"]);
        Assert.Equal(["ups"], ntfy.TokenQueries);
    }

    [Theory]
    [InlineData(null, "tokens.others.create")]
    [InlineData(1, "tokens.others.create-expiring")]
    [InlineData(30, "tokens.others.create-expiring")]
    [InlineData(3650, "tokens.others.create-expiring")]
    public async Task 建立時只有當次回應含明文(int? days, string operation)
    {
        var response = await CreateAsync("ups", " grafana ", days);
        var result = await ReadAsync(response);
        var secret = (string)result["secret"]!;

        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal("succeeded", (string?)result["outcome"]);
        Assert.Contains(secret, Secrets());
        var expires = days is null ? 0 : lab.Time.GetUtcNow().AddDays(days.Value).ToUnixTimeSeconds();
        Assert.Equal([$"token ups grafana {expires}"], ntfy.Writes);

        var audit = await browser.Http.GetStringAsync("/api/audit");
        var entry = JsonNode.Parse(audit)!["entries"]![0]!;
        Assert.Equal((operation, "ups", "grafana", "succeeded"),
            ((string?)entry["action"], (string?)entry["username"], (string?)entry["token"], (string?)entry["outcome"]));
        // 只比對是否出現，失敗訊息才不會印出明文。
        var list = await browser.Http.GetStringAsync("/api/users/ups/tokens");
        Assert.False(new[] { audit, list, lab.ReadDatabase(), lab.Log.Text }.Any(text => Secrets().Any(text.Contains)), "建立之後仍找得到明文。");
    }

    [Fact]
    public async Task 撤銷只影響指定的一枚並以遮罩留下紀錄()
    {
        var secrets = Secrets();

        var result = await ReadAsync(await RevokeAsync("ups", NtfyToken.Identify(secrets[0])));

        Assert.Equal("succeeded", (string?)result["outcome"]);
        Assert.Null(result["secret"]);
        Assert.Equal([$"revoke ups {secrets[0]}"], ntfy.Writes);
        Assert.Equal([secrets[1]], Secrets());
        var entry = (await GetAsync("/api/audit"))["entries"]![0]!;
        Assert.Equal(("tokens.others.revoke", $"tk_…{secrets[0][^4..]} nas-backup"), ((string?)entry["action"], (string?)entry["token"]));
        Assert.False(secrets.Any((lab.ReadDatabase() + lab.Log.Text).Contains), "撤銷後仍找得到明文。");
    }

    [Theory]
    [InlineData("boss", "主機上以指令")]
    [InlineData("robot", "無法判別")]
    [InlineData("gone", "沒有這個帳號")]
    [InlineData("*", "沒有這個帳號")]
    public async Task 不能管理的對象不查詢也不變更(string username, string reason)
    {
        var view = await GetAsync($"/api/users/{username}/tokens");
        Assert.Contains(reason, (string?)view["tokens"]!["reason"]);
        Assert.Null(view["tokens"]!["lastValue"]);
        Assert.All(view["capabilities"]!.AsArray(), c => Assert.False((bool)c!["enabled"]!));

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await CreateAsync(username, "x", null, "any"));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await RevokeAsync(username, NtfyToken.Identify(Secrets()[0])));

        Assert.Empty(ntfy.TokenQueries);
    }

    [Fact]
    public async Task 設定檔維護的帳號可以查看但不能變更()
    {
        Assert.Equal(2, (await GetAsync("/api/users/nas/tokens"))["tokens"]!["lastValue"]!.AsArray().Count);

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "protected", await CreateAsync("nas", "x", null));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "protected", await RevokeAsync("nas", NtfyToken.Identify(Secrets()[0])));
    }

    [Fact]
    public async Task 一般帳號中由設定檔維護的Token不能撤銷()
    {
        var managed = NewToken("nas-backup");
        managed["provisioned"] = true;
        ntfy.Tokens = Reply(200, new JsonArray(managed).ToJsonString());

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "protected", await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0])));
    }

    [Theory]
    [InlineData(404)]
    [InlineData(403)]
    [InlineData(500)]
    public async Task 上游只有個人端點時停用並提供人工步驟(int status)
    {
        var id = NtfyToken.Identify(Secrets()[0]);
        ntfy.Tokens = Reply(status, """{"code":40401}""");

        var view = await GetAsync("/api/users/ups/tokens");

        Assert.Null(view["tokens"]!["lastValue"]);
        Assert.All(view["capabilities"]!.AsArray(), c =>
        {
            Assert.False((bool)c!["enabled"]!);
            Assert.Equal("cli-token", (string?)c["manual"]);
            Assert.False(string.IsNullOrEmpty((string?)c["reason"]));
        });
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await CreateAsync("ups", "x", null));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await RevokeAsync("ups", id));
    }

    [Fact]
    public async Task 部署沒有開放時可以查看但不能變更()
    {
        lab.Settings.Remove("Writes:CreateToken");
        lab.Settings.Remove("Writes:RevokeToken");
        await SignInAsync();

        var capabilities = (await GetAsync("/api/users/ups/tokens"))["capabilities"]!.AsArray();

        Assert.Equal(["tokens.others.list"], capabilities.Where(c => (bool)c!["enabled"]!).Select(c => (string)c!["id"]!));
        Assert.Contains("Writes:RevokeToken", (string?)capabilities.Single(c => (string?)c!["id"] == "tokens.others.revoke")!["reason"]);
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await CreateAsync("ups", "x", null));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await CreateAsync("ups", "x", 30));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0])));
    }

    [Fact]
    public async Task 唯讀總開關優先於個別開放的項目()
    {
        lab.Settings["Writes:ReadOnly"] = "true";
        await SignInAsync();

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await CreateAsync("ups", "x", null));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0])));
    }

    [Fact]
    public async Task 上游版本未經驗證時可以查看但不能變更()
    {
        ntfy.Version = Reply(200, """{"version":"2.40.0","commit":"abcdef0","date":""}""");

        Assert.Equal("ok", (string?)(await GetAsync("/api/users/ups/tokens"))["tokens"]!["state"]);
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await CreateAsync("ups", "x", null));
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0])));
    }

    [Fact]
    public async Task 達到上限時不建立以免刪除其他服務的Token()
    {
        ntfy.Tokens = Reply(200, new JsonArray([.. Enumerable.Range(0, 60).Select(i => NewToken($"service-{i}"))]).ToJsonString());

        await AssertRefusedAsync(HttpStatusCode.Conflict, "token-limit", await CreateAsync("ups", "x", null));

        ntfy.Tokens = Reply(200, new JsonArray([.. Enumerable.Range(0, 59).Select(i => NewToken($"service-{i}"))]).ToJsonString());
        Assert.Equal("succeeded", (string?)(await ReadAsync(await CreateAsync("ups", "x", null)))["outcome"]);
    }

    [Fact]
    public async Task 回應遺失時不重送也不從清單取回明文()
    {
        ntfy.WriteReply = new ProbeResult(null, null, ReadState.Timeout);

        var result = await ReadAsync(await CreateAsync("ups", "grafana", null));

        Assert.Equal("unknown", (string?)result["outcome"]);
        Assert.Null(result["secret"]);
        Assert.Contains("用途為「grafana」", (string?)result["message"]);
        Assert.Single(ntfy.Writes);
        Assert.Equal(3, Secrets().Length);
        Assert.False(Secrets().Any(result.ToJsonString().Contains), "結果含有明文。");
    }

    [Fact]
    public async Task 已收到明文但無法讀回時仍交出明文()
    {
        ntfy.OnWrite = ntfy.Disconnect;

        var result = await ReadAsync(await CreateAsync("ups", "grafana", null));

        Assert.Equal("unknown", (string?)result["outcome"]);
        Assert.StartsWith("tk_", (string?)result["secret"]);
        Assert.DoesNotContain("沒有收到明文", (string?)result["message"]);
    }

    [Theory]
    [InlineData("token", "\"tk_x\"")]
    [InlineData("token", "\"\"")]
    [InlineData("expires", "1.5")]
    [InlineData("expires", "999999999999999")]
    [InlineData("expires", "-1")]
    [InlineData("last_access", "1.5")]
    [InlineData("last_access", "999999999999999")]
    public async Task 清單內容異常時停用而且不遺失剛建立的明文(string field, string value)
    {
        var broken = Reply(200, new JsonArray(NewToken("nas-backup")).ToJsonString());
        broken.Body![0]![field] = JsonNode.Parse(value);
        ntfy.OnWrite = () => ntfy.Tokens = broken;

        var result = await ReadAsync(await CreateAsync("ups", "grafana", null));
        Assert.Equal("unknown", (string?)result["outcome"]);
        Assert.StartsWith("tk_", (string?)result["secret"]);

        var view = await GetAsync("/api/users/ups/tokens");
        Assert.Equal("malformed", (string?)view["tokens"]!["state"]);
        Assert.Null(view["tokens"]!["lastValue"]);
        Assert.All(view["capabilities"]!.AsArray(), c => Assert.False((bool)c!["enabled"]!));
    }

    [Fact]
    public async Task 用途含有明文時清單與稽核都會遮罩()
    {
        // 其他工具建立的用途不受後台檢查，可能誤貼另一枚仍有效的 Token。
        var leaked = (string)NewToken("")["token"]!;
        ntfy.Tokens = Reply(200, new JsonArray(NewToken($"nas {leaked}")).ToJsonString());

        var list = await browser.Http.GetStringAsync("/api/users/ups/tokens");
        await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0]));
        var audit = await browser.Http.GetStringAsync("/api/audit");

        Assert.False(new[] { list, audit, lab.ReadDatabase(), lab.Log.Text }.Any(text => text.Contains(leaked)), "用途中的明文沒有遮罩。");
        Assert.Equal("nas tk_…", (string?)JsonNode.Parse(list)!["tokens"]!["lastValue"]![0]!["label"]);
        Assert.Contains("nas tk_…", (string?)JsonNode.Parse(audit)!["entries"]![0]!["token"]);
        foreach (var path in new[] { "/api/audit/1", "/api/audit/export?format=json", "/api/audit/export?format=csv" })
            Assert.False((await browser.Http.GetStringAsync(path)).Contains(leaked), "稽核回應含有明文。");
    }

    [Theory]
    [InlineData("{\"username\":\"ups\",\"token\":\"tk_abcdefghijklmnopqrstuvwxyz012\"}", "tk_abcdefghijklmnopqrstuvwxyz012")]
    [InlineData("{\"username\":\"ups\",\"token\":\"\",\"expires\":0}", null)]
    [InlineData("{\"username\":\"ups\",\"token\":1,\"expires\":0}", null)]
    [InlineData("[]", null)]
    public async Task 建立的回應異常時只交出格式正確的明文(string body, string? secret)
    {
        ntfy.CreatedBody = body;

        var result = await ReadAsync(await CreateAsync("ups", "grafana", null));

        Assert.Equal("unknown", (string?)result["outcome"]);
        Assert.Equal(secret, (string?)result["secret"]);
        Assert.Equal(secret is null, ((string)result["message"]!).Contains("沒有收到明文"));
    }

    [Fact]
    public async Task 撤銷逾時且清單讀不到時視為未知()
    {
        ntfy.Applies = false;
        ntfy.OnWrite = () => ntfy.Tokens = new ProbeResult(null, null, ReadState.Timeout);

        Assert.Equal("unknown", (string?)(await ReadAsync(await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0]))))["outcome"]);
        Assert.Single(ntfy.Writes);
    }

    [Theory]
    [InlineData(true, "succeeded")]
    [InlineData(false, "unknown")]
    public async Task 撤銷以重新讀取的清單為準(bool applies, string expected)
    {
        ntfy.Applies = applies;

        Assert.Equal(expected, (string?)(await ReadAsync(await RevokeAsync("ups", NtfyToken.Identify(Secrets()[0]))))["outcome"]);
        Assert.Single(ntfy.Writes);
    }

    [Fact]
    public async Task 目標已不存在或帳號已變更時不送出()
    {
        await AssertRefusedAsync(HttpStatusCode.Conflict, "changed", await RevokeAsync("ups", NtfyToken.Identify("tk_other")));
        await AssertRefusedAsync(HttpStatusCode.Conflict, "changed", await CreateAsync("ups", "x", null, "outdated"));
    }

    [Theory]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData("a\nb", null)]
    [InlineData("tk_abcdefghijklmnopqrstuvwxyz012", null)]
    [InlineData("nas tk_abc", null)]
    [InlineData("nas", 0)]
    [InlineData("nas", -1)]
    [InlineData("nas", 3651)]
    public async Task 用途或天數不符規則時不查詢上游(string label, int? days)
    {
        await AssertRefusedAsync(HttpStatusCode.BadRequest, "invalid-input", await CreateAsync("ups", label, days, "x"));
        Assert.Equal(0, ntfy.Calls);
    }

    [Fact]
    public async Task 沒有指定到期方式時不建立()
    {
        // 不到期是需要明確選擇的決定，漏傳欄位不可當成不到期。
        var response = await browser.SendAsync("POST", "/api/users/ups/tokens", token, new { label = "nas", version = await GetVersionAsync("ups") });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 未登入時看不到清單()
    {
        var response = await lab.Open().SendAsync("GET", "/api/users/ups/tokens");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        // 登入後的回應另外會由 Cookie 驗證加上這個標頭，未登入時才看得出是後台自己設定的。
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Empty(ntfy.TokenQueries);
    }

    [Fact]
    public async Task 總覽不查詢Token並說明何時檢查()
    {
        var capabilities = (await GetAsync("/api/capabilities")).AsArray();

        Assert.Empty(ntfy.TokenQueries);
        Assert.Contains("要開啟該帳號的 Token 頁才會檢查", (string?)capabilities.Single(c => (string?)c!["id"] == "tokens.others.create")!["reason"]);
    }

    /// <summary>上游目前所有的明文。</summary>
    private string[] Secrets() => [.. ntfy.Tokens.Body!.AsArray().Select(t => (string)t!["token"]!)];

    /// <summary>啟動並登入，重複呼叫代表重新啟動。</summary>
    private async Task SignInAsync()
    {
        browser = await lab.SignInAsync();
        token = await browser.GetTokenAsync();
    }

    /// <summary>建立 Token。未指定 version 時使用目前的版本。</summary>
    private async Task<HttpResponseMessage> CreateAsync(string username, string label, int? days, string? version = null) =>
        await browser.SendAsync("POST", $"/api/users/{username}/tokens", token, new { label, expiresInDays = days, version = version ?? await GetVersionAsync(username) });

    /// <summary>撤銷指定識別碼的 Token。</summary>
    private Task<HttpResponseMessage> RevokeAsync(string username, string id) => browser.SendAsync("DELETE", $"/api/users/{username}/tokens/{id}", token);

    /// <summary>目前的帳號版本。</summary>
    private async Task<string> GetVersionAsync(string username) =>
        (string)(await GetAsync("/api/users"))["lastValue"]!.AsArray().Single(u => (string?)u!["username"] == username)!["version"]!;

    /// <summary>讀取 JSON。</summary>
    private async Task<JsonNode> GetAsync(string path) => (await browser.Http.GetFromJsonAsync<JsonNode>(path))!;

    /// <summary>變更已送出時一律回 200，結果在內容中。</summary>
    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    /// <summary>確認被拒絕，而且沒有送出變更或留下紀錄。</summary>
    private async Task AssertRefusedAsync(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["code"]);
        Assert.Empty(ntfy.Writes);
        Assert.Empty((await GetAsync("/api/audit"))["entries"]!.AsArray());
    }
}
