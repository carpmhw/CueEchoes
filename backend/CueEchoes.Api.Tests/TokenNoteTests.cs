using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Ntfy;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using static CueEchoes.Api.Tests.StubNtfyClient;

namespace CueEchoes.Api.Tests;

/// <summary>備註只存在後台，並以帳號與完整識別碼區分；無法確認目標時不保存。</summary>
public sealed class TokenNoteTests : IAsyncLifetime
{
    private const string Users = """
        [{"username":"boss","role":"admin"},
         {"username":"nas","role":"user","provisioned":true},
         {"username":"ups","role":"user"},
         {"username":"robot","role":"service"},
         {"username":"*","role":"anonymous","default_access":"deny-all"}]
        """;

    // 末四碼與用途都相同，只有完整識別碼或帳號能區分。
    private const string First = "tk_aaaaaaaaaaaaaaaaaaaaaaaaawxyz";
    private const string Second = "tk_bbbbbbbbbbbbbbbbbbbbbbbbbwxyz";

    private readonly StubNtfyClient ntfy = new() { Users = Reply(200, Users) };
    private readonly AdminLab lab;
    private Browser browser = null!;
    private string token = "";

    /// <summary>兩個帳號持有識別碼相同的 Token，用來驗證帳號也是鍵的一部分。寫入開關維持預設的關閉。</summary>
    public TokenNoteTests()
    {
        lab = new AdminLab { Ntfy = ntfy };
        ntfy.TokensByUser["nas"] = List(First);
        ntfy.TokensByUser["ups"] = List(First, Second);
    }

    /// <summary>登入後台。</summary>
    public async Task InitializeAsync() => await SignInAsync();

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 升級時保留既有資料並以帳號與識別碼為鍵()
    {
        await using var old = new AdminLab { Ntfy = ntfy };
        Directory.CreateDirectory(Path.GetDirectoryName(old.DatabasePath)!);
        await using (var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>().UseSqlite($"Data Source={old.DatabasePath}").Options))
            await db.Database.MigrateAsync("20261227013845_AddAuditReviews");
        old.ExecuteSql($"""
            INSERT INTO TopicNotes(Name, Description) VALUES('todo','待辦');
            INSERT INTO AuditEntries(TrackingId, Actor, Action, Username, StartedAt, Outcome) VALUES('AB','admin','legacy','ups',{old.Time.GetUtcNow().ToUnixTimeMilliseconds()},'Unknown');
            INSERT INTO AuditReviews(AuditEntryId, Decision, Reviewer, ReviewedAt) VALUES(1,'applied','admin',1);
            """);

        Assert.Null(await old.StartAsync());

        Assert.Equal("待辦", old.Scalar("SELECT Description FROM TopicNotes"));
        Assert.Equal("legacy", old.Scalar("SELECT Action FROM AuditEntries"));
        Assert.Equal("applied", old.Scalar("SELECT Decision FROM AuditReviews"));
        Assert.Equal(1L, old.Scalar("SELECT COUNT(*) FROM AspNetUsers"));
        const string insert = "INSERT INTO TokenNotes(Username, TokenId, Note) VALUES";
        old.ExecuteSql($"{insert}('ups','aa','一'),('nas','aa','二'),('ups','bb','三'),('UPS','aa','四')");
        Assert.Throws<SqliteException>(() => old.ExecuteSql($"{insert}('ups','aa','重複')"));
        Assert.Null(await old.StartAsync());
        Assert.Equal(4L, old.Scalar("SELECT COUNT(*) FROM TokenNotes"));
    }

    [Fact]
    public async Task 只有指定的一枚反映新增修改與清除且重新啟動後仍在()
    {
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("ups", First, "  客廳 NAS，2 月切換 ")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("ups", Second, "備援")).StatusCode);
        await SignInAsync();
        Assert.Equal([("nas", First, null), ("ups", First, "客廳 NAS，2 月切換"), ("ups", Second, "備援")], await NotesAsync());

        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("ups", First, "臥室 NAS")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("ups", Second, "   ")).StatusCode);
        // 重複清除仍算完成，結果相同。
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("ups", Second, "")).StatusCode);

        Assert.Equal([("nas", First, null), ("ups", First, "臥室 NAS"), ("ups", Second, null)], await NotesAsync());
        Assert.Equal(1L, lab.Scalar("SELECT COUNT(*) FROM TokenNotes"));
        Assert.Equal("same", (string?)(await InventoryAsync())["items"]![1]!["token"]!["label"]);
        Assert.Empty(ntfy.Writes);
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM AuditEntries"));
    }

    [Fact]
    public async Task 設定檔維護的項目也能加上本機備註()
    {
        ntfy.TokensByUser["nas"].Body![0]!["provisioned"] = true;

        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("nas", First, "設定檔那一枚")).StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 撤銷後不顯示孤立備註而新的Token不繼承()
    {
        await PutAsync("ups", First, "舊的");
        ntfy.TokensByUser["ups"] = List(Second);

        Assert.DoesNotContain(await NotesAsync(), n => n.Note is not null);
        // 查詢不可刪除資料：部分失敗時沒有列出的項目不代表已經撤銷。
        Assert.Equal(1L, lab.Scalar("SELECT COUNT(*) FROM TokenNotes"));
    }

    [Fact]
    public async Task 未登入或缺少防偽權杖時不查詢也不保存()
    {
        var path = $"/api/users/ups/tokens/{NtfyToken.Identify(First)}/note";
        var calls = ntfy.Calls;

        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("PUT", path, token, new { note = "x" })).StatusCode);
        var forged = await browser.SendAsync("PUT", path, body: new { note = "x" });

        await AssertRejectedAsync(HttpStatusCode.BadRequest, "antiforgery", forged);
        Assert.Equal(calls, ntfy.Calls);
        Assert.Empty(ntfy.TokenQueries);
    }

    [Theory]
    [InlineData("nas tk_secret-marker")]
    [InlineData("secret-marker\n第二行")]
    [InlineData("secret-marker\u0007")]
    [InlineData("secret-marker\n")]
    public async Task 不合法的內容在查詢上游前拒絕且不回顯(string note)
    {
        var response = await PutAsync("ups", First, note);

        Assert.DoesNotContain("secret-marker", await response.Content.ReadAsStringAsync());
        await AssertRejectedAsync(HttpStatusCode.BadRequest, "invalid-input", response);
        Assert.Empty(ntfy.TokenQueries);
        Assert.DoesNotContain("secret-marker", lab.Log.Text + lab.ReadDatabase());
    }

    [Fact]
    public async Task 長度以256字為界()
    {
        await AssertRejectedAsync(HttpStatusCode.BadRequest, "invalid-input", await PutAsync("ups", First, new string('長', 257)));

        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync("ups", First, new string('長', 256))).StatusCode);
        Assert.Equal(new string('長', 256), lab.Scalar("SELECT Note FROM TokenNotes"));
    }

    [Theory]
    [InlineData("boss", First)]
    [InlineData("robot", First)]
    [InlineData("gone", First)]
    [InlineData("*", First)]
    [InlineData("nas", Second)]
    [InlineData("ups", "tk_other")]
    public async Task 目標不是一般帳號現有的Token時不保存(string username, string secret)
    {
        await AssertRejectedAsync(HttpStatusCode.Conflict, "changed", await PutAsync(username, secret, "private-note"));
    }

    [Fact]
    public async Task 只有末四碼或大小寫不同的識別碼不算符合()
    {
        foreach (var id in new[] { "wxyz", NtfyToken.Identify(First).ToUpperInvariant() })
            await AssertRejectedAsync(HttpStatusCode.Conflict, "changed",
                await browser.SendAsync("PUT", $"/api/users/ups/tokens/{id}/note", token, new { note = "private-note" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 上游無法查證時不保存也不採用過去的結果(bool usersFail)
    {
        await InventoryAsync();
        if (usersFail)
            ntfy.Users = new ProbeResult(null, null, ReadState.Timeout);
        else
            ntfy.TokensByUser["ups"] = new ProbeResult(null, null, ReadState.Timeout);

        await AssertRejectedAsync(HttpStatusCode.ServiceUnavailable, "unverifiable", await PutAsync("ups", First, "private-note"));
    }

    /// <summary>上游格式的清單，用途全部相同。</summary>
    private static ProbeResult List(params string[] secrets) => Reply(200, new JsonArray([.. secrets.Select(s =>
    {
        var item = NewToken("same");
        item["token"] = s;
        return item;
    })]).ToJsonString());

    /// <summary>啟動並登入，重複呼叫代表重新啟動。</summary>
    private async Task SignInAsync()
    {
        browser = await lab.SignInAsync();
        token = await browser.GetTokenAsync();
    }

    /// <summary>以明文對應的識別碼儲存備註。</summary>
    private Task<HttpResponseMessage> PutAsync(string username, string secret, string note) =>
        browser.SendAsync("PUT", $"/api/users/{username}/tokens/{NtfyToken.Identify(secret)}/note", token, new { note });

    /// <summary>讀取盤點結果。</summary>
    private async Task<JsonNode> InventoryAsync() => (await browser.Http.GetFromJsonAsync<JsonNode>("/api/tokens"))!;

    /// <summary>盤點列出的備註，以明文代替識別碼方便比對。</summary>
    private async Task<IEnumerable<(string Username, string Secret, string? Note)>> NotesAsync() => (await InventoryAsync())["items"]!.AsArray().Select(i => (
        (string)i!["username"]!, new[] { First, Second }.Single(s => NtfyToken.Identify(s) == (string?)i["token"]!["id"]), (string?)i["note"]));

    /// <summary>確認被拒絕，而且沒有留下備註、稽核、日誌或上游變更。</summary>
    private async Task AssertRejectedAsync(HttpStatusCode status, string code, HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, (string?)JsonNode.Parse(body)!["code"]);
        Assert.DoesNotContain("private-note", body + lab.Log.Text);
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM TokenNotes"));
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM AuditEntries"));
        Assert.Empty(ntfy.Writes);
    }
}
