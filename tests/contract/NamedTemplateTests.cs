using System.Net.Http.Json;
using System.Text.Json;
using CueEchoes.ContractTests.Lab;

namespace CueEchoes.ContractTests;

[Trait("Category", "Lab")]
public sealed class NamedTemplateTests : IClassFixture<LabFixture>
{
    private readonly NtfyLab lab;

    // 共用隔離實例，使用專屬主題避免混入其他契約的訊息。
    public NamedTemplateTests(LabFixture fixture) => lab = fixture.Lab;

    [Fact]
    public async Task 臨時模板可從命名標頭載入()
    {
        Assert.True(await lab.TemplatesReadOnlyAsync());
        using var request = new HttpRequestMessage(HttpMethod.Post, "/lab-template")
        {
            Content = JsonContent.Create(new { title = "backup", message = "done", severity = "warning" })
        };
        request.Headers.Add("X-Template", "ce-proxmox");
        using var response = await lab.Admin.SendAsync(request);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        response.EnsureSuccessStatusCode();
        Assert.True(result.GetProperty("title").GetString() == "[PVE] backup");
        Assert.Equal(4, result.GetProperty("priority").GetInt32());
    }

    [Theory]
    [InlineData("yes")]
    [InlineData("NO")]
    [InlineData("True")]
    [InlineData("false")]
    [InlineData("1")]
    [InlineData("0")]
    public async Task 布林值會啟動行內模式(string name)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/lab-inline")
        {
            Content = JsonContent.Create(new { value = "sample" })
        };
        request.Headers.Add("X-Template", name);
        request.Headers.Add("X-Message", "{{ .value }}");
        using var response = await lab.Admin.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(result.GetProperty("message").GetString() == "sample");
    }
}
