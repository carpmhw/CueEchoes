using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using static CueEchoes.Api.Tests.StubNtfyClient;

namespace CueEchoes.Api.Tests;

/// <summary>確認各種上游狀況都能分辨，且取不到的資料不會被當成零或空清單。</summary>
public sealed class OverviewTests : IAsyncLifetime
{
    private readonly StubNtfyClient ntfy = new();
    private readonly AdminLab lab;
    private Browser browser = null!;

    /// <summary>以替身取代真正的上游連線。</summary>
    public OverviewTests() => lab = new AdminLab { Ntfy = ntfy };

    /// <summary>登入後台。</summary>
    public async Task InitializeAsync() => browser = await lab.SignInAsync();

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData("/api/status")]
    [InlineData("/api/capabilities")]
    [InlineData("/api/users")]
    [InlineData("/api/acl")]
    [InlineData("/api/topics")]
    public async Task 未登入時不查詢上游(string path)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("GET", path)).StatusCode);
        Assert.Equal(0, ntfy.Calls);
    }

    [Fact]
    public async Task 全部正常時才標示唯讀管理可用()
    {
        var status = await GetAsync("/api/status");

        Assert.True((bool)status["manageable"]!);
        Assert.Equal("2.39.0", (string?)status["version"]!["lastValue"]);
        Assert.All(["health", "version", "users", "rules"], name => Assert.Equal("ok", (string?)status[name]!["state"]));
        // 匿名權限不是帳號，不計入帳號數，但它的規則仍要列出。
        Assert.Equal(2, (int)status["users"]!["lastValue"]!);
        Assert.Equal(3, (int)status["rules"]!["lastValue"]!);
    }

    [Fact]
    public async Task 清單保留萬用樣式原文與規則所屬帳號()
    {
        var access = (await GetAsync("/api/acl"))["lastValue"]!;
        var users = (await GetAsync("/api/users"))["lastValue"]!.AsArray();

        Assert.Equal("deny-all", (string?)access["defaultAccess"]);
        Assert.Equal(
            [("nas", "nas_*", "write-only", true), ("nas", "todo", "read-write", false), ("*", "up*", "write-only", false)],
            access["rules"]!.AsArray().Select(r => ((string)r!["username"]!, (string)r["topic"]!, (string)r["permission"]!, (bool)r["provisioned"]!)));
        Assert.Equal([("boss", "admin", false), ("nas", "user", true)],
            users.Select(u => ((string)u!["username"]!, (string)u["role"]!, (bool)u["provisioned"]!)));
    }

    [Theory]
    [InlineData("""[{"username":"nas","role":"user","grants":[{"topic":"todo"}]},{"username":"*","role":"anonymous","default_access":"deny-all"}]""")]
    [InlineData("""[{"username":"nas","role":"user"},{"username":"*","role":"anonymous"}]""")]
    public async Task 規則不完整時數量無法取得且不算完整唯讀版(string body)
    {
        ntfy.Users = Reply(200, body);

        var status = await GetAsync("/api/status");

        Assert.False((bool)status["manageable"]!);
        Assert.Equal("ok", (string?)status["health"]!["state"]);
        Assert.Equal(1, (int)status["users"]!["lastValue"]!);
        Assert.Equal("malformed", (string?)status["rules"]!["state"]);
        Assert.Null(status["rules"]!["lastValue"]);
        Assert.False(string.IsNullOrEmpty((string?)status["rules"]!["reason"]));
        Assert.Null((await GetAsync("/api/acl"))["lastValue"]);
    }

    [Fact]
    public async Task 格式不符的欄位只列出一次()
    {
        ntfy.Users = Reply(200, """[{"name":"nas","role":"user"}]""");

        Assert.Equal("帳號清單回應格式與實測版本不符：[].username。", (string?)(await GetAsync("/api/users"))["reason"]);
    }

    [Fact]
    public async Task 真正沒有規則時是空清單而不是無法取得()
    {
        ntfy.Users = Reply(200, """[{"username":"boss","role":"admin"},{"username":"*","role":"anonymous","default_access":"read-write"}]""");

        var access = await GetAsync("/api/acl");

        Assert.Equal("ok", (string?)access["state"]);
        Assert.Empty(access["lastValue"]!["rules"]!.AsArray());
        Assert.Equal(0, (int)(await GetAsync("/api/status"))["rules"]!["lastValue"]!);
    }

    [Fact]
    public async Task 離線後保留舊資料並標示當時的時間()
    {
        var before = await GetAsync("/api/status");
        lab.Time.Advance(TimeSpan.FromMinutes(5));
        ntfy.Disconnect();

        var status = await GetAsync("/api/status");
        var users = await GetAsync("/api/users");

        Assert.False((bool)status["manageable"]!);
        Assert.NotEqual((DateTimeOffset)before["observedAt"]!, (DateTimeOffset)status["observedAt"]!);
        Assert.All([status["health"]!, status["users"]!, status["rules"]!, users], item =>
        {
            Assert.Equal("unreachable", (string?)item["state"]);
            Assert.Equal((DateTimeOffset)before["observedAt"]!, (DateTimeOffset)item["lastSuccessAt"]!);
        });
        Assert.Equal(2, users["lastValue"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(429, "throttled")]
    [InlineData(500, "upstreamError")]
    public async Task 健康正常但管理查詢失敗時只提供診斷(int code, string state)
    {
        ntfy.Users = ntfy.Version = Reply(code, """{"code":1}""");

        var status = await GetAsync("/api/status");

        Assert.False((bool)status["manageable"]!);
        Assert.Equal("ok", (string?)status["health"]!["state"]);
        Assert.All(["version", "users", "rules"], name =>
        {
            Assert.Equal(state, (string?)status[name]!["state"]);
            Assert.Null(status[name]!["lastValue"]);
        });
    }

    [Fact]
    public async Task ntfy自己回報異常時不當成離線()
    {
        ntfy.Health = Reply(503, """{"healthy":false,"role":"active"}""");

        Assert.Equal("unhealthy", (string?)(await GetAsync("/api/status"))["health"]!["state"]);
    }

    [Fact]
    public async Task 版本未驗證時停用寫入但仍可唯讀()
    {
        ntfy.Version = Reply(200, """{"version":"2.40.0","commit":"abcdef0"}""");

        var status = await GetAsync("/api/status");
        var capabilities = (await GetAsync("/api/capabilities")).AsArray();

        Assert.True((bool)status["manageable"]!);
        Assert.Equal("unverified", (string?)status["version"]!["state"]);
        Assert.Equal("2.40.0", (string?)status["version"]!["lastValue"]);
        Assert.All(capabilities.Where(c => (string?)c!["kind"] == "write"), c => Assert.False((bool)c!["enabled"]!));
        Assert.True((bool)capabilities.Single(c => (string?)c!["id"] == "users.list")!["enabled"]!);
    }

    [Fact]
    public async Task 停用的能力附上原因_上游不支援的另附人工步驟()
    {
        var capabilities = (await GetAsync("/api/capabilities")).AsArray();

        Assert.All(capabilities.Where(c => !(bool)c!["enabled"]!), c => Assert.False(string.IsNullOrEmpty((string?)c!["reason"])));
        Assert.Equal("cli-角色", (string?)capabilities.Single(c => (string?)c!["id"] == "users.role")!["manual"]);
        // 這期沒有查詢 Token，不能因為清單寫著支援就當成可用。
        Assert.False((bool)capabilities.Single(c => (string?)c!["id"] == "tokens.others.list")!["enabled"]!);
    }

    [Fact]
    public async Task 同一頁的多個請求共用一次查詢()
    {
        await Task.WhenAll(new[] { "/api/status", "/api/capabilities", "/api/users", "/api/acl" }.Select(GetAsync));
        Assert.Equal(1, ntfy.Calls);

        lab.Time.Advance(TimeSpan.FromSeconds(3));
        await GetAsync("/api/status");
        Assert.Equal(2, ntfy.Calls);
    }

    [Fact]
    public async Task 沒有設定上游時仍可登入並說明原因()
    {
        await using var bare = new AdminLab();
        var admin = await bare.SignInAsync();

        var status = (await admin.Http.GetFromJsonAsync<JsonNode>("/api/status"))!;

        Assert.False((bool)status["manageable"]!);
        Assert.Equal("notConfigured", (string?)status["health"]!["state"]);
    }

    [Fact]
    public async Task 經過整個後台後Token不在回應也不在日誌()
    {
        const string token = "tk_abcdefghijklmnopqrstuvwxyz012";
        await using var upstream = await FakeNtfy.StartAsync();
        var file = Path.GetTempFileName();
        File.WriteAllText(file, token);
        await using var real = new AdminLab { Settings = { ["Ntfy:Url"] = upstream.Url, ["Ntfy:TokenFile"] = file } };
        var admin = await real.SignInAsync();

        foreach (var path in (string[])["/api/status", "/api/capabilities", "/api/users", "/api/acl"])
            Assert.DoesNotContain(token, await admin.Http.GetStringAsync(path));

        Assert.Contains(upstream.Requests, r => r.Authorization == $"Bearer {token}");
        Assert.DoesNotContain(token, real.Log.Text);
        File.Delete(file);
    }

    /// <summary>以登入後的身分讀取。</summary>
    private async Task<JsonNode> GetAsync(string path) => (await browser.Http.GetFromJsonAsync<JsonNode>(path))!;
}
