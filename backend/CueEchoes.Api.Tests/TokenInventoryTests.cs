using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using static CueEchoes.Api.Tests.StubNtfyClient;

namespace CueEchoes.Api.Tests;

/// <summary>確認跨帳號盤點只查一般帳號，而且沒有查到的部分不會被當成沒有 Token。</summary>
public sealed class TokenInventoryTests : IAsyncLifetime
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

    /// <summary>兩個一般帳號各有不同的 Token，其中一枚由設定檔維護。</summary>
    public TokenInventoryTests()
    {
        lab = new AdminLab { Ntfy = ntfy };
        var managed = NewToken("backup");
        managed["provisioned"] = true;
        managed.Remove("last_access");
        ntfy.TokensByUser["nas"] = List(managed);
        ntfy.TokensByUser["ups"] = List(NewToken("grafana", 1900000000), NewToken(""));
    }

    /// <summary>登入後台。</summary>
    public async Task InitializeAsync() => browser = await lab.SignInAsync();

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 未登入時不查詢上游()
    {
        var response = await lab.Open().SendAsync("GET", "/api/tokens");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(0, ntfy.Calls);
        Assert.Empty(ntfy.TokenQueries);
    }

    [Fact]
    public async Task 只查一般帳號且每戶一次並保留六欄遮罩()
    {
        var response = await browser.SendAsync("GET", "/api/tokens");
        var text = await response.Content.ReadAsStringAsync();
        var view = JsonNode.Parse(text)!;
        var items = view["items"]!.AsArray();

        Assert.True(response.Headers.CacheControl!.NoStore);
        Assert.Equal(["nas", "ups"], ntfy.TokenQueries);
        Assert.Equal(1, ntfy.Calls);
        Assert.Equal(["asOf", "checkedAccounts", "failures", "items", "reason", "state", "totalAccounts"], view.AsObject().Select(p => p.Key).Order());
        Assert.Equal(("complete", 2, 2), ((string)view["state"]!, (int)view["totalAccounts"]!, (int)view["checkedAccounts"]!));
        Assert.Null(view["reason"]);
        Assert.Empty(view["failures"]!.AsArray());
        Assert.Equal(lab.Time.GetUtcNow(), (DateTimeOffset)view["asOf"]!);
        Assert.Equal(TimeSpan.Zero, ((DateTimeOffset)view["asOf"]!).Offset);

        Assert.Equal([("nas", "backup"), ("ups", "grafana"), ("ups", "")], items.Select(i => ((string)i!["username"]!, (string)i["token"]!["label"]!)));
        Assert.All(items, item =>
        {
            Assert.Equal(["note", "token", "username"], item!.AsObject().Select(p => p.Key).Order());
            Assert.Null(item["note"]);
            Assert.Equal(["expiresAt", "id", "label", "lastAccessAt", "masked", "provisioned"], item["token"]!.AsObject().Select(p => p.Key).Order());
        });
        Assert.True((bool)items[0]!["token"]!["provisioned"]!);
        Assert.Null(items[0]!["token"]!["lastAccessAt"]);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1900000000), (DateTimeOffset)items[1]!["token"]!["expiresAt"]!);
        // 只比對是否出現，失敗訊息才不會印出明文。
        Assert.False(Secrets().Any((text + lab.Log.Text + lab.ReadDatabase()).Contains), "盤點後找得到明文。");
        Assert.Equal(Secrets().Select(s => ($"tk_…{s[^4..]}", NtfyToken.Identify(s))), items.Select(i => ((string)i!["token"]!["masked"]!, (string)i["token"]!["id"]!)));
    }

    [Fact]
    public async Task 用途誤含明文時遮罩()
    {
        var leaked = (string)NewToken("")["token"]!;
        ntfy.TokensByUser["ups"] = List(NewToken($"nas {leaked}"));

        var text = await browser.Http.GetStringAsync("/api/tokens");

        Assert.False((text + lab.Log.Text).Contains(leaked), "用途中的明文沒有遮罩。");
        Assert.Equal("nas tk_…", (string?)JsonNode.Parse(text)!["items"]![1]!["token"]!["label"]);
    }

    [Fact]
    public async Task 沒有一般帳號時是完整的零枚()
    {
        ntfy.Users = Reply(200, """[{"username":"boss","role":"admin"},{"username":"*","role":"anonymous","default_access":"deny-all"}]""");

        var view = await GetAsync();

        Assert.Equal(("complete", 0, 0), ((string)view["state"]!, (int)view["totalAccounts"]!, (int)view["checkedAccounts"]!));
        Assert.Empty(view["items"]!.AsArray());
        Assert.Empty(ntfy.TokenQueries);
    }

    [Theory]
    [InlineData(null, "timeout")]
    [InlineData(404, "upstreamError")]
    [InlineData(200, "malformed")]
    public async Task 部分帳號失敗時保留成功的並說明原因(int? status, string state)
    {
        ntfy.TokensByUser["nas"] = status is null ? new ProbeResult(null, null, ReadState.Timeout) : Reply(status.Value, """[{"token":"tk_x"}]""");

        var view = await GetAsync();

        Assert.Equal(("partial", 2, 1), ((string)view["state"]!, (int)view["totalAccounts"]!, (int)view["checkedAccounts"]!));
        Assert.Equal(["ups", "ups"], view["items"]!.AsArray().Select(i => (string)i!["username"]!));
        var failure = Assert.Single(view["failures"]!.AsArray())!;
        Assert.Equal(["manual", "reason", "state", "username"], failure.AsObject().Select(p => p.Key).Order());
        Assert.Equal(("nas", state, "cli-token"), ((string)failure["username"]!, (string)failure["state"]!, (string)failure["manual"]!));
        Assert.False(string.IsNullOrEmpty((string?)failure["reason"]));
    }

    [Fact]
    public async Task 所有帳號都失敗時無法判定而不是零枚()
    {
        ntfy.TokensByUser.Clear();
        ntfy.Tokens = Reply(500, null);

        var view = await GetAsync();

        Assert.Equal(("unavailable", 2, 0), ((string)view["state"]!, (int)view["totalAccounts"]!, (int)view["checkedAccounts"]!));
        Assert.Equal(["nas", "ups"], view["failures"]!.AsArray().Select(f => (string)f!["username"]!));
        Assert.Empty(view["items"]!.AsArray());
        Assert.False(string.IsNullOrEmpty((string?)view["reason"]));
    }

    [Fact]
    public async Task 帳號來源失效時不沿用過去成功的資料()
    {
        await GetAsync();
        ntfy.TokenQueries.Clear();
        ntfy.Users = new ProbeResult(null, null);

        // 沒有推進時間：兩秒內共用的帳號清單也不可採用。
        var view = await GetAsync();

        Assert.Equal("unavailable", (string?)view["state"]);
        Assert.Null(view["totalAccounts"]);
        Assert.Equal(0, (int)view["checkedAccounts"]!);
        Assert.Empty(view["items"]!.AsArray());
        Assert.Empty(view["failures"]!.AsArray());
        Assert.Contains("無法連線到 ntfy", (string?)view["reason"]);
        Assert.Empty(ntfy.TokenQueries);
    }

    [Fact]
    public async Task 瀏覽器中途離開後不再查詢其餘帳號()
    {
        using var leaving = new CancellationTokenSource();
        ntfy.OnTokenQuery = leaving.Cancel;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => browser.Http.GetAsync("/api/tokens", leaving.Token));
        // 停止後台會等待處理中的請求結束，之後的次數才是最終結果。
        await lab.StopAsync();

        Assert.Equal(["nas"], ntfy.TokenQueries);
    }

    [Fact]
    public async Task 總覽與能力清單不查詢Token()
    {
        foreach (var path in new[] { "/api/status", "/api/capabilities", "/api/accounts" })
            (await browser.Http.GetAsync(path)).EnsureSuccessStatusCode();

        Assert.Empty(ntfy.TokenQueries);
    }

    /// <summary>上游格式的清單回應。</summary>
    private static ProbeResult List(params JsonNode[] tokens) => Reply(200, new JsonArray(tokens).ToJsonString());

    /// <summary>依盤點順序列出上游所有的明文。</summary>
    private string[] Secrets() => [.. new[] { "nas", "ups" }.SelectMany(u => ntfy.TokensByUser[u].Body!.AsArray()).Select(t => (string)t!["token"]!)];

    /// <summary>讀取盤點結果。</summary>
    private async Task<JsonNode> GetAsync() => (await browser.Http.GetFromJsonAsync<JsonNode>("/api/tokens"))!;
}
