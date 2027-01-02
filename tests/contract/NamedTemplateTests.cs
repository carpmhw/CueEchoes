using System.Net.Http.Json;
using System.Text;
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

    private const string YamlIcon = "https://yaml.example.com/icon.png";
    private const string HeaderIcon = "https://header.example.com/icon.png";

    /// <summary>
    /// 逐欄比對無設定、只用 YAML、只用標頭與兩者衝突。YAML、標頭與事件使用不同的值，才看得出結果來自哪裡。
    /// v2.41.0 只採用標頭；YAML 與事件內的同名鍵不會報錯，也沒有作用，載入成功不代表生效。
    /// </summary>
    [Theory]
    [InlineData("", null, null, null, null)]
    [InlineData("markdown: 'true'", null, null, null, null)]
    [InlineData("markdown: true", null, null, null, null)]
    [InlineData("content_type: text/markdown", null, null, null, null)]
    [InlineData("icon: '" + YamlIcon + "'", null, null, null, null)]
    [InlineData("", "true", null, "text/markdown", null)]
    [InlineData("", null, HeaderIcon, null, HeaderIcon)]
    [InlineData("", "true", HeaderIcon, "text/markdown", HeaderIcon)]
    [InlineData("markdown: 'false'", "true", null, "text/markdown", null)]
    [InlineData("markdown: 'true'", "false", null, null, null)]
    [InlineData("icon: '" + YamlIcon + "'", null, HeaderIcon, null, HeaderIcon)]
    public async Task 模板的格式與圖示只由標頭決定(string yaml, string? markdown, string? icon, string? expectedType, string? expectedIcon)
    {
        var name = "ce-options-" + Guid.NewGuid().ToString("N")[..8];
        lab.InstallTemplate(name, Encoding.UTF8.GetBytes($"title: '{{{{ .title }}}}'\nmessage: '{{{{ .message }}}}'\n{yaml}\n"));
        var (status, result) = await PublishAsync(name, markdown, icon);
        Assert.Equal(200, status);

        // 訂閱事件才是客戶端真正收到的內容，兩者要一致。
        using var poll = await lab.Admin.GetAsync("/lab-options/json?poll=1&since=" + (result.GetProperty("time").GetInt64() - 1));
        var received = (await poll.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).Single(e => e.GetProperty("id").GetString() == result.GetProperty("id").GetString());
        foreach (var message in new[] { result, received })
        {
            Assert.Equal(("標題", "**本文**"), (message.GetProperty("title").GetString(), message.GetProperty("message").GetString()));
            Assert.Equal((expectedType, expectedIcon), (Read(message, "content_type"), Read(message, "icon")));
        }
    }

    [Fact]
    public async Task 內建模板也採用標頭且不合規的圖示會被拒絕()
    {
        var (status, result) = await PublishAsync("grafana", "true", HeaderIcon);
        Assert.Equal((200, "text/markdown", HeaderIcon), (status, Read(result, "content_type"), Read(result, "icon")));
        // ntfy 只檢查開頭，HTTP 也會接受；限制 HTTPS 是後台自己的規則。
        Assert.Equal(200, (await PublishAsync("grafana", null, "http://header.example.com/icon.png")).Status);
        Assert.Equal(400, (await PublishAsync("grafana", null, "HTTPS://header.example.com/icon.png")).Status);
        Assert.Equal(400, (await PublishAsync("grafana", null, "icon.png")).Status);
    }

    /// <summary>標頭只能是 ASCII。含有中文的網址以 RFC 2047 編碼送出，ntfy 會還原成原本的網址；長網址也只用一段編碼。</summary>
    [Fact]
    public async Task 非ASCII的圖示網址編碼後由ntfy還原()
    {
        foreach (var icon in new[] { "https://例え.example.com/圖.png", $"https://cdn.example.com/{new string('圖', 300)}.png?a=1&b=%20" })
        {
            var (status, result) = await PublishAsync("grafana", "true", $"=?UTF-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(icon))}?=");
            Assert.Equal((200, icon), (status, Read(result, "icon")));
        }
    }

    /// <summary>送出內含同名鍵的事件，標頭只在指定時加入。</summary>
    private async Task<(int Status, JsonElement Body)> PublishAsync(string template, string? markdown, string? icon)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/lab-options")
        {
            Content = JsonContent.Create(new { status = "firing", title = "標題", message = "**本文**", markdown = true, icon = "https://event.example.com/icon.png", content_type = "text/markdown" })
        };
        request.Headers.Add("X-Template", template);
        if (markdown != null) request.Headers.Add("X-Markdown", markdown);
        if (icon != null) request.Headers.Add("X-Icon", icon);
        using var response = await lab.Admin.SendAsync(request);
        return ((int)response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }

    /// <summary>沒有這個欄位時傳回 null。</summary>
    private static string? Read(JsonElement message, string name) => message.TryGetProperty(name, out var value) ? value.GetString() : null;
}
