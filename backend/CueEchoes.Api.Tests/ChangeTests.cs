using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using static CueEchoes.Api.Tests.StubNtfyClient;

namespace CueEchoes.Api.Tests;

/// <summary>確認變更前的保護、只送出一次，以及結果與稽核一致。</summary>
public sealed class ChangeTests : IAsyncLifetime
{
    private const string Secret = "a-new-secret-password";

    private const string Users = """
        [{"username":"boss","role":"admin"},
         {"username":"nas","role":"user","provisioned":true,"grants":[{"topic":"nas_disk","permission":"write-only","provisioned":true}]},
         {"username":"ups","role":"user","grants":[{"topic":"todo","permission":"read-only"},{"topic":"power","permission":"write-only","provisioned":true}]},
         {"username":"robot","role":"service"},
         {"username":"*","role":"anonymous","default_access":"deny-all","grants":[{"topic":"news","permission":"read-only"}]}]
        """;

    private static readonly string[] Switches = ["CreateUser", "ResetPassword", "DeleteUser", "SetAccess", "RemoveAccess"];

    private readonly StubNtfyClient ntfy = new() { Users = Reply(200, Users) };
    private readonly AdminLab lab;
    private Browser browser = null!;
    private string token = "";

    /// <summary>開放所有操作；預設關閉的情況另外測試。</summary>
    public ChangeTests()
    {
        lab = new AdminLab { Ntfy = ntfy };
        foreach (var name in Switches)
            lab.Settings[$"Writes:{name}"] = "true";
    }

    /// <summary>登入後台。</summary>
    public async Task InitializeAsync() => await SignInAsync();

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    /// <summary>每項操作對一般帳號的有效請求，以及上游應收到的內容。</summary>
    public static TheoryData<string, string, string?, string?, string> Operations => new()
    {
        { "users.create", "backup", null, null, "create backup" },
        { "users.password", "ups", null, null, "password ups" },
        { "users.delete", "ups", null, null, "delete ups" },
        { "acl.set", "ups", "todo", "write-only", "set ups todo write-only" },
        { "acl.set", "ups", "new-topic", "deny-all", "set ups new-topic deny-all" },
        { "acl.remove", "ups", "todo", null, "remove ups todo" },
    };

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task 變更成功時只送出一次並留下紀錄(string operation, string username, string? topic, string? permission, string expected)
    {
        var result = await ReadAsync(await ChangeAsync(operation, username, topic, permission));

        Assert.Equal("succeeded", (string?)result["outcome"]);
        Assert.True((bool)result["auditSaved"]!);
        Assert.Equal([expected], ntfy.Writes);
        var entry = Assert.Single(await ListAuditAsync())!;
        Assert.Equal(
            (operation, username, topic, permission, "succeeded", "admin", (string?)result["trackingId"]),
            ((string?)entry["action"], (string?)entry["username"], (string?)entry["topic"], (string?)entry["permission"],
                (string?)entry["outcome"], (string?)entry["actor"], (string?)entry["trackingId"]));
        Assert.EndsWith("+00:00", (string?)entry["startedAt"]);
        Assert.NotNull(entry["completedAt"]);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task 部署沒有開放時停用且不送出(string operation, string username, string? topic, string? permission, string _)
    {
        lab.Settings.Clear();
        lab.Settings["Ntfy:Url"] = "";
        await SignInAsync();

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await ChangeAsync(operation, username, topic, permission));

        var capability = (await GetAsync("/api/capabilities")).AsArray().Single(c => (string?)c!["id"] == operation)!;
        Assert.False((bool)capability["enabled"]!);
        Assert.Contains("Writes:", (string?)capability["reason"]);
    }

    [Fact]
    public async Task 唯讀總開關停用所有寫入()
    {
        lab.Settings["Writes:ReadOnly"] = "true";
        await SignInAsync();

        var capabilities = (await browser.Http.GetFromJsonAsync<JsonArray>("/api/capabilities"))!;

        Assert.DoesNotContain(capabilities, c => (string?)c!["kind"] == "write" && (bool)c["enabled"]!);
        Assert.Contains("Writes:ReadOnly", (string?)capabilities.Single(c => (string?)c!["id"] == "users.create")!["reason"]);
        Assert.Contains(capabilities, c => (string?)c!["kind"] == "read" && (bool)c["enabled"]!);
    }

    [Fact]
    public async Task 部署沒有開放的寫入操作不標示為可用()
    {
        var capabilities = (await GetAsync("/api/capabilities")).AsArray();

        Assert.Equal(["users.create", "users.password", "users.delete", "acl.set", "acl.remove"],
            capabilities.Where(c => (string?)c!["kind"] == "write" && (bool)c["enabled"]!).Select(c => (string)c!["id"]!));
        Assert.Contains("Writes:SendTest", (string?)capabilities.Single(c => (string?)c!["id"] == "message.publish")!["reason"]);
        // 上游本身不支援時保留原本的原因，否則管理員會以為改部署設定就能開放。
        Assert.Contains("CLI", (string?)capabilities.Single(c => (string?)c!["id"] == "users.role")!["reason"]);
    }

    [Fact]
    public async Task 上游版本未驗證時即使部署開放也停用()
    {
        ntfy.Version = Reply(200, """{"version":"2.40.0","commit":"87a5e53","date":""}""");

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await ChangeAsync("acl.set", "ups", "todo", "deny-all"));
    }

    [Fact]
    public async Task 開關設定值有誤時拒絕啟動()
    {
        lab.Settings["Writes:DeleteUser"] = "yes please";

        await Assert.ThrowsAsync<InvalidOperationException>(lab.StartAsync);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("999999")]
    public async Task 稽核保留天數有誤時拒絕啟動(string days)
    {
        lab.Settings["Audit:RetentionDays"] = days;

        await Assert.ThrowsAsync<InvalidOperationException>(lab.StartAsync);
    }

    [Fact]
    public async Task 資料庫被鎖定時很快就放棄且不送出()
    {
        var version = await GetVersionAsync("ups");
        var started = System.Diagnostics.Stopwatch.StartNew();
        using (lab.LockDatabase())
            Assert.Equal(HttpStatusCode.ServiceUnavailable, (await ChangeAsync("users.delete", "ups", version: version)).StatusCode);

        Assert.InRange(started.Elapsed.TotalSeconds, 0, 10);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 帳號頁的規則與版本來自同一次查詢()
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().Http.GetAsync("/api/accounts")).StatusCode);
        var page = await GetAsync("/api/accounts");

        Assert.Equal(1, ntfy.Calls);
        Assert.Equal("2.41.0", (string?)page["upstreamVersion"]?["lastValue"]);
        Assert.Equal("ok", (string?)page["upstreamVersion"]?["state"]);
        Assert.Equal((string?)page["observedAt"], (string?)page["upstreamVersion"]!["lastSuccessAt"]);
        Assert.Equal((string?)page["observedAt"], (string?)page["users"]!["lastSuccessAt"]);
        Assert.Equal((string?)page["users"]!["lastSuccessAt"], (string?)page["access"]!["lastSuccessAt"]);
        Assert.Equal(await GetVersionAsync("ups"), (string?)page["users"]!["lastValue"]!.AsArray().Single(u => (string?)u!["username"] == "ups")!["version"]);
        Assert.True((bool)page["capabilities"]!.AsArray().Single(c => (string?)c!["id"] == "acl.set")!["enabled"]!);

        lab.Time.Advance(TimeSpan.FromSeconds(3));
        ntfy.Version = Reply(200, """{"version":"2.40.0","commit":"87a5e53","date":""}""");
        var unverified = await GetAsync("/api/accounts");
        Assert.Equal("unverified", (string?)unverified["upstreamVersion"]!["state"]);
        ntfy.Disconnect();
        lab.Time.Advance(TimeSpan.FromSeconds(3));
        var stale = await GetAsync("/api/accounts");
        Assert.NotEqual("ok", (string?)stale["upstreamVersion"]!["state"]);
        Assert.Equal("2.40.0", (string?)stale["upstreamVersion"]!["lastValue"]);
        Assert.Equal((string?)unverified["observedAt"], (string?)stale["upstreamVersion"]!["lastSuccessAt"]);
        Assert.NotEqual((string?)unverified["observedAt"], (string?)stale["observedAt"]);
    }

    /// <summary>送出後 ntfy 的內容變成這樣時，不能算成功。</summary>
    public static TheoryData<string, string, string, string> Surprises => new()
    {
        // 只有帳號或只有規則讀得到。後者的規則是舊資料，看起來卻像已生效。
        { "acl.set", "ups", "\"username\":\"boss\",\"role\":\"admin\"", "\"username\":\"boss\"" },
        { "acl.set", "ups", "\"topic\":\"news\",", "" },
        // 帳號被他人刪除，規則自然也不見了。
        { "acl.remove", "ups", "\"username\":\"ups\"", "\"username\":\"someone-else\"" },
        // 同名帳號存在，但不是這次要建立的一般帳號。
        { "users.create", "backup", "\"username\":\"backup\",\"role\":\"user\"", "\"username\":\"backup\",\"role\":\"admin\"" },
    };

    [Theory]
    [MemberData(nameof(Surprises))]
    public async Task 讀回內容不足以證明生效時視為未知(string operation, string username, string found, string replacement)
    {
        ntfy.OnWrite = () =>
        {
            var body = ntfy.Users.Body!.ToJsonString();
            Assert.Contains(found, body);
            ntfy.Users = Reply(200, body.Replace(found, replacement));
        };

        var result = await ReadAsync(await ChangeAsync(operation, username, operation == "users.create" ? null : "todo", operation == "acl.set" ? "read-only" : null));

        Assert.Equal("unknown", (string?)result["outcome"]);
    }

    [Theory]
    [InlineData("users.password", "boss", null, null)]
    [InlineData("users.delete", "boss", null, null)]
    [InlineData("acl.set", "boss", "todo", "deny-all")]
    [InlineData("users.password", "nas", null, null)]
    [InlineData("users.delete", "nas", null, null)]
    [InlineData("acl.set", "nas", "todo", "deny-all")]
    [InlineData("acl.remove", "nas", "nas_disk", null)]
    [InlineData("acl.set", "ups", "power", "deny-all")]
    [InlineData("acl.remove", "ups", "power", null)]
    [InlineData("users.password", "robot", null, null)]
    [InlineData("users.delete", "robot", null, null)]
    [InlineData("acl.set", "robot", "todo", "deny-all")]
    [InlineData("acl.set", "*", "news", "deny-all")]
    [InlineData("acl.remove", "*", "news", null)]
    [InlineData("users.delete", "*", null, null)]
    public async Task 管理員與設定檔項目以及無法判別的對象不可變更(string operation, string username, string? topic, string? permission)
    {
        await AssertRefusedAsync(HttpStatusCode.Forbidden, "protected", await ChangeAsync(operation, username, topic, permission));
    }

    [Fact]
    public async Task 帳號資料讀不到時不以舊資料判斷是否受保護()
    {
        await GetAsync("/api/users");
        ntfy.Users = new ProbeResult(null, null, ReadState.Timeout);

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await ChangeAsync("users.delete", "ups", version: "anything"));
    }

    [Fact]
    public async Task 規則可讀但角色不明時不變更規則()
    {
        var version = await GetVersionAsync("ups");
        ntfy.Users = Reply(200, Users.Replace("\"username\":\"boss\",\"role\":\"admin\"", "\"username\":\"boss\""));

        await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", await ChangeAsync("acl.set", "ups", "todo", "deny-all", version));
    }

    [Fact]
    public async Task 角色不能從後台變更並說明原因()
    {
        var response = await browser.SendAsync("PATCH", "/api/users/ups", token, new { role = "admin" });

        Assert.Contains("CLI", await AssertRefusedAsync(HttpStatusCode.Forbidden, "operation-disabled", response));
    }

    [Theory]
    [InlineData("users.create", "ups", null, null)]
    [InlineData("users.password", "gone", null, null)]
    [InlineData("users.delete", "gone", null, null)]
    [InlineData("acl.set", "gone", "todo", "deny-all")]
    [InlineData("acl.remove", "ups", "never-set", null)]
    public async Task 對象與畫面不同時要求重新整理(string operation, string username, string? topic, string? permission)
    {
        // 上游對不存在的帳號重設密碼會直接建立，移除不存在的規則也回成功，都必須在送出前擋下。
        await AssertRefusedAsync(HttpStatusCode.Conflict, "changed", await ChangeAsync(operation, username, topic, permission));
    }

    [Theory]
    [InlineData("acl.set")]
    [InlineData("acl.remove")]
    [InlineData("users.delete")]
    [InlineData("users.password")]
    public async Task 另一個工作階段已變更時回報衝突且不覆寫(string operation)
    {
        var seen = await GetVersionAsync("ups");
        var other = lab.Open();
        await other.LoginAsync(AdminLab.Password);
        var first = await other.SendAsync("PUT", "/api/acl", await other.GetTokenAsync(), new { username = "ups", topic = "todo", permission = "read-write", version = seen });
        Assert.Equal("succeeded", (string?)(await ReadAsync(first))["outcome"]);

        var second = await ChangeAsync(operation, "ups", "todo", "deny-all", seen);

        await AssertRefusedAsync(HttpStatusCode.Conflict, "changed", second, writes: 1);
        Assert.Equal(["set ups todo read-write"], ntfy.Writes);
    }

    [Fact]
    public async Task 同時送出的相同變更只有一次會執行()
    {
        var seen = await GetVersionAsync("ups");

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => ChangeAsync("acl.set", "ups", "todo", "deny-all", seen)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Single(ntfy.Writes);
    }

    [Fact]
    public async Task 剛查詢過也會重新讀取最新資料()
    {
        var seen = await GetVersionAsync("ups");
        // 兩秒內一般查詢會共用結果，變更前的檢查不可以。
        ntfy.Users = Reply(200, Users.Replace("read-only\"},{", "read-write\"},{"));

        await AssertRefusedAsync(HttpStatusCode.Conflict, "changed", await ChangeAsync("users.delete", "ups", version: seen));
    }

    [Fact]
    public async Task 稽核無法儲存時不送出變更()
    {
        lab.ExecuteSql("CREATE TRIGGER fail BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT, 'disk full'); END");

        await AssertRefusedAsync(HttpStatusCode.ServiceUnavailable, "audit-unavailable", await ChangeAsync("users.delete", "ups"));
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task 送出前已有待處理紀錄(string operation, string username, string? topic, string? permission, string _)
    {
        // 結果寫回失敗，等同程式在送出後中斷，紀錄會停在送出前的狀態。
        ntfy.OnWrite = () => lab.ExecuteSql("CREATE TRIGGER fail BEFORE UPDATE ON AuditEntries BEGIN SELECT RAISE(ABORT, 'disk full'); END");

        var result = await ReadAsync(await ChangeAsync(operation, username, topic, permission));

        Assert.Equal("succeeded", (string?)result["outcome"]);
        Assert.False((bool)result["auditSaved"]!);
        Assert.Empty(await ListAuditAsync("?unresolved=true"));
        Assert.Equal("pending", (string?)Assert.Single(await ListAuditAsync("?outcome=pending"))!["outcome"]);
        Assert.Single(ntfy.Writes);
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task 逾時且無法讀回時顯示未知並只送出一次(string operation, string username, string? topic, string? permission, string expected)
    {
        ntfy.WriteReply = new ProbeResult(null, null, ReadState.Timeout);
        ntfy.OnWrite = ntfy.Disconnect;

        var result = await ReadAsync(await ChangeAsync(operation, username, topic, permission));

        Assert.Equal("unknown", (string?)result["outcome"]);
        Assert.Equal([expected], ntfy.Writes);
        Assert.Equal((string?)result["trackingId"], (string?)Assert.Single(await ListAuditAsync("?unresolved=true"))!["trackingId"]);
    }

    [Fact]
    public async Task 設定成原本的權限時不以舊資料當作已生效()
    {
        ntfy.WriteReply = new ProbeResult(null, null, ReadState.Timeout);
        ntfy.OnWrite = ntfy.Disconnect;

        Assert.Equal("unknown", (string?)(await ReadAsync(await ChangeAsync("acl.set", "ups", "todo", "read-only")))["outcome"]);
    }

    /// <summary>上游的回應、實際是否生效，以及應回報的結果。</summary>
    public static TheoryData<int?, ReadState, bool, string> Replies => new()
    {
        { null, ReadState.Timeout, true, "succeeded" },
        { null, ReadState.Timeout, false, "unknown" },
        { null, ReadState.Interrupted, true, "succeeded" },
        { null, ReadState.Interrupted, false, "unknown" },
        { 500, ReadState.Ok, true, "succeeded" },
        { 502, ReadState.Ok, false, "unknown" },
        // 上游說成功但讀回不符，不可直接相信。
        { 200, ReadState.Ok, false, "unknown" },
        { null, ReadState.Unreachable, false, "failed" },
        { null, ReadState.InsecureConnection, false, "failed" },
        { null, ReadState.MissingToken, false, "failed" },
        { 307, ReadState.Ok, false, "failed" },
        { 401, ReadState.Ok, false, "failed" },
        { 409, ReadState.Ok, false, "failed" },
    };

    [Theory]
    [MemberData(nameof(Replies))]
    public async Task 依回應與讀回結果區分成功失敗與未知(int? status, ReadState failure, bool applies, string expected)
    {
        foreach (var (operation, username, topic, permission) in new[]
        {
            ("users.create", "backup", null, null), ("acl.set", "ups", "todo", "deny-all"), ("acl.remove", "ups", "todo", null), ("users.delete", "ups", null, null),
        })
        {
            ntfy.Users = Reply(200, Users);
            ntfy.Applies = applies;
            ntfy.WriteReply = status is null ? new ProbeResult(null, null, failure) : Reply(status.Value, """{"success":true}""");

            var result = await ReadAsync(await ChangeAsync(operation, username, topic, permission));

            Assert.Equal((operation, expected), (operation, (string?)result["outcome"]));
        }
        Assert.Equal(4, ntfy.Writes.Count);
        Assert.All(await ListAuditAsync(), entry => Assert.Equal(expected, (string?)entry!["outcome"]));
    }

    [Theory]
    [InlineData(200, "succeeded")]
    [InlineData(500, "unknown")]
    [InlineData(403, "failed")]
    [InlineData(null, "unknown")]
    public async Task 密碼無法讀回時只依上游回應判斷(int? status, string expected)
    {
        ntfy.WriteReply = status is null ? new ProbeResult(null, null, ReadState.Timeout) : Reply(status.Value, """{"success":true}""");

        Assert.Equal(expected, (string?)(await ReadAsync(await ChangeAsync("users.password", "ups")))["outcome"]);
    }

    [Theory]
    [InlineData("users.create", "名稱", null, null)]
    [InlineData("users.create", "*", null, null)]
    [InlineData("users.create", "a\n", null, null)]
    [InlineData("users.create", "", null, null)]
    [InlineData("users.create", ".", null, null)]
    [InlineData("users.create", "..", null, null)]
    [InlineData("acl.set", "ups", "todo*", "read-only")]
    [InlineData("acl.set", "ups", "*", "read-only")]
    [InlineData("acl.set", "ups", "", "read-only")]
    [InlineData("acl.set", "ups", "todo\n", "read-only")]
    [InlineData("acl.set", "ups", "todo", "everything")]
    [InlineData("acl.remove", "ups", "", null)]
    [InlineData("acl.remove", "ups", "to*", null)]
    public async Task 輸入不符規則時不查詢上游(string operation, string username, string? topic, string? permission)
    {
        var response = await ChangeAsync(operation, username, topic, permission, version: "x");

        await AssertRefusedAsync(HttpStatusCode.BadRequest, "invalid-input", response);
        Assert.Equal(0, ntfy.Calls);
    }

    [Theory]
    [InlineData("eleven-char")]
    [InlineData("一二三四五六七八九十一二三四五六七八九十一二三四五")]
    public async Task 密碼長度不符時不送出(string password)
    {
        await AssertRefusedAsync(HttpStatusCode.BadRequest, "invalid-input",
            await browser.SendAsync("POST", "/api/users", token, new { username = "backup", password }));
        await AssertRefusedAsync(HttpStatusCode.BadRequest, "invalid-input",
            await browser.SendAsync("POST", "/api/users/ups/password", token, new { password, version = await GetVersionAsync("ups") }));
    }

    [Fact]
    public async Task 移除規則缺少主題時不送出()
    {
        var response = await browser.SendAsync("DELETE", "/api/acl", token, new { username = "ups", version = await GetVersionAsync("ups") });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 刪除時必須再次輸入相同名稱()
    {
        var version = await GetVersionAsync("ups");

        foreach (var confirmation in new[] { "", "UPS", "nas" })
            await AssertRefusedAsync(HttpStatusCode.BadRequest, "invalid-input",
                await browser.SendAsync("DELETE", "/api/users/ups", token, new { confirmation, version }));
    }

    [Fact]
    public async Task 沒有登入或防偽權杖時不送出()
    {
        var body = new { username = "ups", topic = "todo", permission = "deny-all", version = await GetVersionAsync("ups") };
        var stranger = lab.Open();

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("PUT", "/api/acl", body: body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.SendAsync("PUT", "/api/acl", await stranger.GetTokenAsync(), body)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await stranger.SendAsync("GET", "/api/audit")).StatusCode);

        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 密碼不會出現在稽核資料庫與日誌()
    {
        await ChangeAsync("users.create", "backup");
        await ChangeAsync("users.password", "ups");
        ntfy.WriteReply = Reply(400, $$"""{"code":40001,"error":"{{Secret}}"}""");
        await ChangeAsync("users.password", "ups");

        // 只比對是否出現，失敗訊息才不會印出整份內容。
        Assert.False(lab.ReadDatabase().Contains(Secret), "資料庫含有密碼。");
        Assert.False(lab.Log.Text.Contains(Secret), "日誌含有密碼。");
        Assert.True(lab.ReadDatabase().Contains("users.password"), "應讀得到稽核內容。");
        Assert.Equal(["action", "actor", "completedAt", "hasIcon", "id", "markdown", "outcome", "permission", "received", "review", "startedAt", "token", "topic", "trackingId", "unresolved", "username"],
            (await ListAuditAsync())[0]!.AsObject().Select(p => p.Key).Order());
    }

    [Fact]
    public async Task 稽核由新到舊分頁且不重複()
    {
        for (var i = 0; i < 51; i++)
            await ChangeAsync("users.password", "ups");

        var first = await GetAsync("/api/audit");
        await ChangeAsync("users.password", "ups");
        var second = await GetAsync($"/api/audit?before={first["next"]}");

        long[] ids = [.. first["entries"]!.AsArray().Concat(second["entries"]!.AsArray()).Select(e => (long)e!["id"]!)];
        Assert.Equal(50, first["entries"]!.AsArray().Count);
        Assert.Equal(51, ids.Distinct().Count());
        Assert.Equal(ids.OrderDescending(), ids);
        Assert.Null(second["next"]);
    }

    [Fact]
    public async Task 剛好一頁時沒有下一頁()
    {
        for (var i = 0; i < 50; i++)
            await ChangeAsync("users.password", "ups");

        Assert.Null((await GetAsync("/api/audit"))["next"]);
    }

    [Fact]
    public async Task 稽核預設保留九十天且重新啟動後仍在()
    {
        await ChangeAsync("users.password", "ups");
        lab.Time.Advance(TimeSpan.FromDays(89));
        await SignInAsync();
        await ChangeAsync("users.password", "ups");
        Assert.Equal(2, (await ListAuditAsync()).Count);

        lab.Time.Advance(TimeSpan.FromDays(2));
        await SignInAsync();

        Assert.Single(await ListAuditAsync());
    }

    /// <summary>啟動並登入，重複呼叫代表重新啟動。</summary>
    private async Task SignInAsync()
    {
        browser = await lab.SignInAsync();
        token = await browser.GetTokenAsync();
    }

    /// <summary>依操作代號送出請求。未指定 version 時使用目前的版本，代表畫面剛重新整理。</summary>
    private async Task<HttpResponseMessage> ChangeAsync(string operation, string username, string? topic = null, string? permission = null, string? version = null)
    {
        if (operation != "users.create")
            version ??= await GetVersionAsync(username);
        return operation switch
        {
            "users.create" => await browser.SendAsync("POST", "/api/users", token, new { username, password = Secret }),
            "users.password" => await browser.SendAsync("POST", $"/api/users/{username}/password", token, new { password = Secret, version }),
            "users.delete" => await browser.SendAsync("DELETE", $"/api/users/{username}", token, new { confirmation = username, version }),
            "acl.set" => await browser.SendAsync("PUT", "/api/acl", token, new { username, topic, permission, version }),
            "acl.remove" => await browser.SendAsync("DELETE", "/api/acl", token, new { username, topic, version }),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    /// <summary>目前的帳號版本；不存在的帳號以任意文字代替，讓檢查進行到帳號是否存在。先略過共用時間，取得的才是現況。</summary>
    private async Task<string> GetVersionAsync(string username)
    {
        lab.Time.Advance(TimeSpan.FromSeconds(2));
        return (string?)(await GetAsync("/api/users"))["lastValue"]?.AsArray().SingleOrDefault(u => (string?)u!["username"] == username)?["version"] ?? "none";
    }

    /// <summary>讀取 JSON。</summary>
    private async Task<JsonNode> GetAsync(string path) => (await browser.Http.GetFromJsonAsync<JsonNode>(path))!;

    /// <summary>讀取一頁稽核紀錄。</summary>
    private async Task<JsonArray> ListAuditAsync(string query = "") => (await GetAsync("/api/audit" + query))["entries"]!.AsArray();

    /// <summary>變更已送出時一律回 200，結果在內容中。</summary>
    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    /// <summary>確認被拒絕，而且沒有多送出變更或留下紀錄。傳回給使用者的說明。</summary>
    private async Task<string> AssertRefusedAsync(HttpStatusCode status, string code, HttpResponseMessage response, int writes = 0)
    {
        Assert.Equal(status, response.StatusCode);
        var problem = (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        Assert.Equal(code, (string?)problem["code"]);
        Assert.Equal(writes, ntfy.Writes.Count);
        Assert.Equal(writes, (await ListAuditAsync()).Count);
        return (string)problem["title"]!;
    }
}
