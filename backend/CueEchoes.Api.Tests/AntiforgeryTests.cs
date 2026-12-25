using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace CueEchoes.Api.Tests;

/// <summary>任何變更都要附上屬於目前身分的防偽權杖。</summary>
public sealed class AntiforgeryTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 已登入但權杖缺少或不符時拒絕變更()
    {
        Assert.Null(await lab.StartAsync());
        var browser = lab.Open();
        var beforeLogin = await browser.GetTokenAsync();
        await browser.LoginAsync(AdminLab.Password);
        var stranger = await lab.Open().GetTokenAsync();

        foreach (var token in (string?[])[null, "forged", stranger, beforeLogin])
        {
            var response = await browser.SendAsync("POST", "/api/probe", token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("antiforgery", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["code"]);
        }
        Assert.Equal(0, lab.Operations);

        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync("POST", "/api/probe", await browser.GetTokenAsync())).StatusCode);
        Assert.Equal(1, lab.Operations);
    }

    [Fact]
    public async Task 登入與登出也需要權杖()
    {
        var browser = await lab.SignInAsync();

        Assert.Equal(HttpStatusCode.BadRequest, (await lab.Open().SendAsync("POST", "/api/session", body: new { password = AdminLab.Password })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("DELETE", "/api/session")).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await browser.SendAsync("GET", "/api/probe")).StatusCode);
    }
}
