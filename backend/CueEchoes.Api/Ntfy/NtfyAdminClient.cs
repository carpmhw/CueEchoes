using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CueEchoes.Api.Ntfy;

/// <summary>後台唯一的上游出口。只提供固定的唯讀查詢，不接受呼叫端指定路徑，避免變成通用轉發。</summary>
public interface INtfyAdminClient
{
    /// <summary>健康狀態，不需要憑證。</summary>
    Task<ProbeResult> GetHealthAsync();

    /// <summary>版本與建置來源。</summary>
    Task<ProbeResult> GetVersionAsync();

    /// <summary>所有帳號及其權限規則。</summary>
    Task<ProbeResult> GetUsersAsync();
}

/// <summary>
/// 只連到部署時指定的 ntfy。不跟隨重新導向、不使用系統代理，TLS 採預設驗證且無法關閉，
/// 因此管理 Token 不會送到其他位置。
/// </summary>
public sealed partial class NtfyAdminClient(IConfiguration configuration, TimeProvider time) : INtfyAdminClient, IDisposable
{
    /// <summary>
    /// ntfy 對每個來源位址約容許 30 次驗證失敗，每分鐘恢復一次，用完後同一位址的其他服務也無法登入。
    /// 被拒絕的 Token 每分鐘最多再試一次，就不會耗盡額度。
    /// </summary>
    private static readonly TimeSpan RejectionPause = TimeSpan.FromMinutes(1);

    private readonly HttpClient http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private readonly string? origin = configuration["Ntfy:Url"];

    private (string Token, ProbeResult Result, DateTimeOffset RetryAt)? rejection;

    /// <summary>
    /// 檢查部署設定，傳回不可使用的原因。未設定時仍可啟動，後台只顯示診斷。
    /// 訊息不附上原值，因為誤填的內容可能含有密碼。
    /// </summary>
    public static string? DescribeInvalidUrl(string? url) =>
        string.IsNullOrEmpty(url)
        || (Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.UserInfo.Length == 0 && uri.PathAndQuery == "/" && uri.Fragment.Length == 0)
            ? null
            : "Ntfy:Url 只能是 http 或 https 的主機與埠號，不可包含帳號密碼、路徑或參數。";

    /// <inheritdoc />
    public Task<ProbeResult> GetHealthAsync() => SendAsync("/v1/health", token: null);

    /// <inheritdoc />
    public Task<ProbeResult> GetVersionAsync() => SendAsManagerAsync("/v1/version");

    /// <inheritdoc />
    public Task<ProbeResult> GetUsersAsync() => SendAsManagerAsync("/v1/users");

    /// <summary>釋放連線。</summary>
    public void Dispose() => http.Dispose();

    /// <summary>
    /// 附上管理 Token。每次重新讀取檔案，更換 Token 後不必重新啟動；剛被拒絕的同一枚 Token 暫停送出，直接回報上次結果。
    /// </summary>
    private async Task<ProbeResult> SendAsManagerAsync(string path)
    {
        if (configuration["Ntfy:TokenFile"] is not { Length: > 0 } tokenFile)
            return new ProbeResult(null, null, ReadState.MissingToken);
        string token;
        try
        {
            token = (await File.ReadAllTextAsync(tokenFile)).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new ProbeResult(null, null, ReadState.MissingToken);
        }
        // 誤放密碼或空檔時不送出，送了也只會消耗登入失敗額度。
        if (!TokenPattern().IsMatch(token))
            return new ProbeResult(null, null, ReadState.MissingToken);
        if (rejection is { } last && last.Token == token && time.GetUtcNow() < last.RetryAt)
            return last.Result;

        var result = await SendAsync(path, token);
        rejection = result.Status is 401 or 403 or 429 ? (token, result, time.GetUtcNow() + RejectionPause) : null;
        return result;
    }

    /// <summary>送出一次請求並分類失敗原因，不重試。</summary>
    private async Task<ProbeResult> SendAsync(string path, string? token)
    {
        if (string.IsNullOrEmpty(origin))
            return new ProbeResult(null, null, ReadState.NotConfigured);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(origin), path));
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var response = await http.SendAsync(request);
            return new ProbeResult((int)response.StatusCode, Parse(await response.Content.ReadAsByteArrayAsync()));
        }
        catch (TaskCanceledException)
        {
            return new ProbeResult(null, null, ReadState.Timeout);
        }
        catch (HttpRequestException error)
        {
            return new ProbeResult(null, null, error.HttpRequestError == HttpRequestError.SecureConnectionError
                ? ReadState.InsecureConnection
                : ReadState.Unreachable);
        }
    }

    /// <summary>
    /// 上游或中間的代理可能回傳網頁，解析失敗時以 null 表示，由判定端標示格式不符。
    /// JSON 固定為 UTF-8，直接解析位元組；標頭的字元集可能是 .NET 不認得的名稱，照著解碼會拋出例外。
    /// </summary>
    private static JsonNode? Parse(byte[] content)
    {
        try
        {
            return JsonNode.Parse(content);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    [GeneratedRegex("^tk_[a-z0-9]+$")]
    private static partial Regex TokenPattern();
}
