using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Tests;

/// <summary>主題說明只存在後台，維護時不會呼叫 ntfy。</summary>
public sealed class TopicTests : IAsyncLifetime
{
    private readonly StubNtfyClient ntfy = new();
    private readonly AdminLab lab;
    private Browser browser = null!;
    private string token = "";

    /// <summary>替身用來確認沒有上游呼叫。</summary>
    public TopicTests() => lab = new AdminLab { Ntfy = ntfy };

    /// <summary>登入並取得權杖。</summary>
    public async Task InitializeAsync()
    {
        browser = await lab.SignInAsync();
        token = await browser.GetTokenAsync();
    }

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 新增不能覆寫同名主題且保留舊版更新()
    {
        var body = new { description = "原用途", serviceName = "Mail" };
        const string path = "/api/topics/lab";
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", path, token, body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path, body: body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path, token, new { description = " " })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync("POST", path, token, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await browser.SendAsync("POST", path, token, new { description = "覆寫" })).StatusCode);
        Assert.Equal("原用途", (string?)Assert.Single(await ListAsync())!["description"]);
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("lab", "新用途"));
        var item = Assert.Single(await ListAsync())!;
        Assert.Equal("新用途", (string?)item["description"]);
        Assert.Equal("Mail", (string?)item["serviceName"]);
        Assert.Equal(HttpStatusCode.Created, (await browser.SendAsync("POST", "/api/topics/Lab", token, body)).StatusCode);
        Assert.Equal(2, (await ListAsync()).Count);
    }

    [Fact]
    public async Task 登錄修改與刪除後重新啟動仍正確()
    {
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("todo", "待辦"));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("Todo", "大小寫不同是另一個主題"));
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("todo", "  待辦提醒 "));
        Assert.Equal(HttpStatusCode.NoContent, (await browser.SendAsync("DELETE", "/api/topics/Todo", token)).StatusCode);

        browser = await lab.SignInAsync();

        var topic = Assert.Single(await ListAsync())!;
        Assert.Equal(("todo", "待辦提醒"), ((string)topic["name"]!, (string)topic["description"]!));
        Assert.Equal(0, ntfy.Calls);
    }

    [Theory]
    [InlineData("up*", "萬用樣式不是主題")]
    [InlineData("a%20b", "空白")]
    [InlineData("todo%0A", "換行")]
    [InlineData("todo", "   ")]
    [InlineData("todo", null)]
    public async Task 名稱或說明不符規則時不保存(string name, string? description)
    {
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(name, description));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync(new string('a', 65), "太長"));
        Assert.Equal(HttpStatusCode.BadRequest, await PutAsync("todo", new string('長', 201)));

        Assert.Empty(await ListAsync());
    }

    [Fact]
    public async Task 缺少防偽權杖時不變更()
    {
        await PutAsync("todo", "待辦");

        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("DELETE", "/api/topics/todo")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("PUT", "/api/topics/other", body: new { description = "x" })).StatusCode);

        Assert.Single(await ListAsync());
    }

    [Fact]
    public async Task 升級時保留原有主題與備註並補上空白欄位()
    {
        await using var old = new AdminLab { Ntfy = ntfy };
        Directory.CreateDirectory(Path.GetDirectoryName(old.DatabasePath)!);
        await using (var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>().UseSqlite($"Data Source={old.DatabasePath}").Options))
            await db.Database.MigrateAsync("20261227053212_AddTokenNotes");
        old.ExecuteSql("""
            INSERT INTO TopicNotes(Name, Description) VALUES('todo','待辦'),('Todo','大小寫不同');
            INSERT INTO TokenNotes(Username, TokenId, Note) VALUES('ups','aa','客廳 NAS');
            """);

        // 第二次登入會重新啟動，確認升級後的資料庫可以再次開啟。
        await old.SignInAsync();
        var upgraded = await old.SignInAsync();

        AssertJson(new JsonArray(Topic("Todo", "大小寫不同"), Topic("todo", "待辦")), await ListAsync(upgraded));
        Assert.Equal("客廳 NAS", old.Scalar("SELECT Note FROM TokenNotes"));
        Assert.Equal(0, ntfy.Calls);
    }

    [Fact]
    public async Task 完整欄位整理後保存且重新啟動仍相同()
    {
        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("todo", new JsonObject
        {
            ["description"] = " 待辦 ", ["serviceName"] = " NextCueX ", ["category"] = " 生活 ", ["environment"] = " 正式 ", ["importance"] = " high ",
            ["tags"] = new JsonArray(" 家庭 ", "Home", "家庭", "home"),
            ["publishers"] = new JsonArray("nas", " ops ", "nas"), ["subscribers"] = new JsonArray("ops", "Ops"),
        }));

        browser = await lab.SignInAsync();

        AssertJson(new JsonArray(Full()), await ListAsync());
        Assert.Equal(0, ntfy.Calls);
    }

    [Fact]
    public async Task 省略或傳入null時保留補充欄位而明確的空值會清空()
    {
        await PutAsync("todo", Full());

        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("todo", "只改用途"));
        var kept = Full();
        kept["description"] = "只改用途";
        AssertJson(new JsonArray(kept.DeepClone()), await ListAsync());

        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("todo", new JsonObject
        {
            ["description"] = "只改用途", ["serviceName"] = null, ["category"] = null, ["environment"] = null, ["importance"] = null,
            ["tags"] = null, ["publishers"] = null, ["subscribers"] = null,
        }));
        AssertJson(new JsonArray(kept), await ListAsync());

        Assert.Equal(HttpStatusCode.NoContent, await PutAsync("todo", Topic("todo", "只改用途")));
        AssertJson(new JsonArray(Topic("todo", "只改用途")), await ListAsync());
    }

    /// <summary>每一項都附上有效的其他欄位，確認不會部分寫入。</summary>
    public static TheoryData<string, JsonNode?> InvalidFields() => new()
    {
        { "description", "  " },
        { "description", new string('長', 201) },
        { "serviceName", new string('長', 101) },
        { "serviceName", "第一行\n第二行" },
        { "category", new string('長', 51) },
        { "category", "鈴\u0007聲" },
        { "environment", new string('長', 51) },
        { "importance", "urgent" },
        { "importance", "High" },
        { "tags", Repeat("相同", 21) },
        { "tags", new JsonArray(new string('長', 33)) },
        { "tags", new JsonArray("有效", "  ") },
        { "tags", new JsonArray((JsonNode?)null) },
        { "tags", new JsonArray("第一行\n第二行") },
        { "publishers", Repeat("nas", 51) },
        { "publishers", new JsonArray("*") },
        { "publishers", new JsonArray(".") },
        { "publishers", new JsonArray("nas", "") },
        { "subscribers", Repeat("nas", 51) },
        { "subscribers", new JsonArray("..") },
        { "subscribers", new JsonArray("a b") },
        { "subscribers", new JsonArray(new string('a', 65)) },
        { "subscribers", new JsonArray((JsonNode?)null) },
    };

    [Theory]
    [MemberData(nameof(InvalidFields), DisableDiscoveryEnumeration = true)]
    public async Task 任一欄位無效時整筆都不寫入(string field, JsonNode? value)
    {
        await PutAsync("todo", Full());
        var invalid = Topic("todo", "不該寫入");
        invalid["serviceName"] = "不該寫入";
        invalid[field] = value?.DeepClone();

        foreach (var name in new[] { "todo", "other" })
        {
            var response = await browser.SendAsync("PUT", $"/api/topics/{name}", token, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("invalid-topic", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["code"]);
        }

        AssertJson(new JsonArray(Full()), await ListAsync());
    }

    [Fact]
    public async Task 長度與數量在上限內都能保存()
    {
        var name = new string('a', 64);
        var topic = Topic(name, new string('長', 200));
        topic["serviceName"] = new string('長', 100);
        topic["category"] = new string('長', 50);
        topic["environment"] = new string('長', 50);
        topic["importance"] = "low";
        topic["tags"] = new JsonArray([.. Enumerable.Range(0, 20).Select(i => (JsonNode)$"{i:00}{new string('長', 30)}")]);
        topic["publishers"] = new JsonArray([.. Enumerable.Range(0, 50).Select(i => (JsonNode)$"{i:00}{new string('a', 62)}")]);
        topic["subscribers"] = new JsonArray([.. Enumerable.Range(0, 50).Select(i => (JsonNode)$"{i:00}-_.+@")]);

        Assert.Equal(HttpStatusCode.NoContent, await PutAsync(name, topic));

        AssertJson(new JsonArray(topic), await ListAsync());
    }

    [Fact]
    public async Task 未登入或缺少防偽權杖時不寫入補充欄位()
    {
        await PutAsync("todo", Full());
        var changed = Topic("todo", "不該寫入");

        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("PUT", "/api/topics/todo", token, changed)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("PUT", "/api/topics/todo", body: changed)).StatusCode);

        AssertJson(new JsonArray(Full()), await ListAsync());
    }

    [Fact]
    public async Task 清單長度等於登錄數並隨刪除減少()
    {
        foreach (var name in new[] { "todo", "Todo", "nas" })
            await PutAsync(name, "用途");
        Assert.Equal(3, (await ListAsync()).Count);

        await browser.SendAsync("DELETE", "/api/topics/Todo", token);

        Assert.Equal(["nas", "todo"], (await ListAsync()).Select(t => (string)t!["name"]!));
        Assert.Equal(2L, lab.Scalar("SELECT COUNT(*) FROM TopicNotes"));
        Assert.Equal(0, ntfy.Calls);
    }

    /// <summary>只有名稱與用途的登錄，其餘欄位都是預設的空值。</summary>
    private static JsonObject Topic(string name, string description) => new()
    {
        ["name"] = name, ["description"] = description, ["serviceName"] = "", ["category"] = "", ["tags"] = new JsonArray(),
        ["environment"] = "", ["importance"] = "", ["publishers"] = new JsonArray(), ["subscribers"] = new JsonArray(),
    };

    /// <summary>所有欄位都有內容的登錄；同一個帳號同時列在兩種角色，標籤與帳號各有只差大小寫的項目。</summary>
    private static JsonObject Full() => new()
    {
        ["name"] = "todo", ["description"] = "待辦", ["serviceName"] = "NextCueX", ["category"] = "生活", ["tags"] = new JsonArray("家庭", "Home", "home"),
        ["environment"] = "正式", ["importance"] = "high", ["publishers"] = new JsonArray("nas", "ops"), ["subscribers"] = new JsonArray("ops", "Ops"),
    };

    /// <summary>重複同一個值，確認上限依送出的項數計算，不是去重後的項數。</summary>
    private static JsonArray Repeat(string value, int count) => new([.. Enumerable.Repeat(value, count).Select(v => (JsonNode)v)]);

    /// <summary>逐欄比對內容，不受欄位順序影響。</summary>
    private static void AssertJson(JsonNode expected, JsonNode actual) =>
        Assert.True(JsonNode.DeepEquals(expected, actual), $"預期 {expected}\n實際 {actual}");

    /// <summary>送出完整的內容。</summary>
    private async Task<HttpStatusCode> PutAsync(string name, JsonObject body) =>
        (await browser.SendAsync("PUT", $"/api/topics/{name}", token, body)).StatusCode;

    /// <summary>登錄或修改說明。</summary>
    private async Task<HttpStatusCode> PutAsync(string name, string? description) =>
        (await browser.SendAsync("PUT", $"/api/topics/{name}", token, new { description })).StatusCode;

    /// <summary>讀取目前的登錄。</summary>
    private async Task<JsonArray> ListAsync(Browser? from = null) => (await (from ?? browser).Http.GetFromJsonAsync<JsonArray>("/api/topics"))!;
}
