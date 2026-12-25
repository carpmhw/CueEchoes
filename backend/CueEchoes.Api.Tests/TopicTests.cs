using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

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

    /// <summary>登錄或修改說明。</summary>
    private async Task<HttpStatusCode> PutAsync(string name, string? description) =>
        (await browser.SendAsync("PUT", $"/api/topics/{name}", token, new { description })).StatusCode;

    /// <summary>讀取目前的登錄。</summary>
    private async Task<JsonArray> ListAsync() => (await browser.Http.GetFromJsonAsync<JsonArray>("/api/topics"))!;
}
