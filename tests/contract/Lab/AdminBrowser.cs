using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace CueEchoes.ContractTests.Lab;

/// <summary>連到後台並保存 Cookie 與防偽權杖。測試使用臨時自簽憑證，因此不驗證簽發者。</summary>
public sealed class AdminBrowser(Uri origin) : HttpClient(new HttpClientHandler
{
    ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator,
    AllowAutoRedirect = false,
    UseProxy = false,
})
{
    /// <summary>之後的相對網址都以後台為準。</summary>
    public Uri Origin { get; } = origin;

    /// <summary>依前端的流程登入，失敗時拋出例外。</summary>
    public async Task SignInAsync(string password)
    {
        BaseAddress ??= Origin;
        await RefreshTokenAsync();
        (await this.PostAsJsonAsync("/api/session", new { password })).EnsureSuccessStatusCode();
        await RefreshTokenAsync();
    }

    /// <summary>依前端的流程以設定碼建立管理員並直接登入，失敗時拋出例外。</summary>
    public async Task SetUpAsync(string code, string password)
    {
        BaseAddress ??= Origin;
        await RefreshTokenAsync();
        (await this.PostAsJsonAsync("/api/session/setup", new { code, password })).EnsureSuccessStatusCode();
        await RefreshTokenAsync();
    }

    /// <summary>取得目前身分的防偽權杖。</summary>
    private async Task RefreshTokenAsync()
    {
        var token = (string)(await this.GetFromJsonAsync<JsonNode>("/api/session"))!["antiforgeryToken"]!;
        DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
    }
}
