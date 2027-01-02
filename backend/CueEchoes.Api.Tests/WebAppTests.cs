using System.Net;

namespace CueEchoes.Api.Tests;

/// <summary>前端產物由同一個服務提供，未登入也要能開啟登入頁。</summary>
public sealed class WebAppTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    public async Task InitializeAsync() => Assert.Null(await lab.StartAsync());

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData("/")]
    [InlineData("/login")]
    [InlineData("/settings")]
    public async Task 前端路徑都傳回同一份頁面且不可被內嵌(string path)
    {
        var response = await lab.Open().SendAsync("GET", path);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("CueEchoes", await response.Content.ReadAsStringAsync());
        // 只有圖片可以來自外部 HTTPS，供使用者載入通知圖示；腳本、樣式與連線仍限本站。
        Assert.Equal("default-src 'self'; img-src 'self' https:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'",
            response.Headers.GetValues("Content-Security-Policy").Single());
        // 頁面引用的檔名含雜湊，更新版本後必須重新確認。
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    [Fact]
    public async Task 不存在的API不會傳回前端頁面()
    {
        var browser = lab.Open();
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.SendAsync("GET", "/api/missing")).StatusCode);

        await browser.LoginAsync(AdminLab.Password);

        Assert.Equal(HttpStatusCode.NotFound, (await browser.SendAsync("GET", "/api/missing")).StatusCode);
    }
}
