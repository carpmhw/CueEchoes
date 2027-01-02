using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace CueEchoes.Api.Ntfy;

/// <summary>後台唯一的上游出口。每項操作各有固定路徑，不接受呼叫端指定路徑，避免變成通用轉發。</summary>
public interface INtfyAdminClient
{
    /// <summary>健康狀態，不需要憑證。</summary>
    Task<ProbeResult> GetHealthAsync();

    /// <summary>版本與建置來源。</summary>
    Task<ProbeResult> GetVersionAsync();

    /// <summary>所有帳號及其權限規則。</summary>
    Task<ProbeResult> GetUsersAsync();

    /// <summary>建立一般帳號；同名帳號已存在時上游會拒絕。</summary>
    Task<ProbeResult> CreateUserAsync(string username, string password);

    /// <summary>重設密碼。帳號不存在時上游會直接建立，呼叫前必須確認帳號存在。</summary>
    Task<ProbeResult> ChangePasswordAsync(string username, string password);

    /// <summary>刪除帳號，連同它的規則與 Token。</summary>
    Task<ProbeResult> DeleteUserAsync(string username);

    /// <summary>新增或覆寫一條規則。</summary>
    Task<ProbeResult> SetAccessAsync(string username, string topic, string permission);

    /// <summary>移除一條規則。</summary>
    Task<ProbeResult> RemoveAccessAsync(string username, string topic);

    /// <summary>一個帳號的所有 Token。回應含完整明文，呼叫端不可保存或記錄。</summary>
    Task<ProbeResult> GetTokensAsync(string username);

    /// <summary>建立 Token，回應含明文。expires 為 null 時不到期。</summary>
    Task<ProbeResult> CreateTokenAsync(string username, string label, DateTimeOffset? expires);

    /// <summary>撤銷一枚 Token，必須提供明文。</summary>
    Task<ProbeResult> RevokeTokenAsync(string username, string token);
}

/// <summary>
/// 只連到部署時指定的 ntfy。不跟隨重新導向、不使用系統代理，TLS 採預設驗證且無法關閉，
/// 因此 Token 不會送到其他位置。測試通知也由這裡送出，使用各自的 Token，與管理 Token 分開。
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

    /// <summary>各憑證最近一次被拒絕的結果，以部署設定的名稱區分，測試憑證失效時不影響管理功能。</summary>
    private readonly ConcurrentDictionary<string, (string Token, ProbeResult Result, DateTimeOffset RetryAt)> rejections = [];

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
    public Task<ProbeResult> GetHealthAsync() => SendAsync(HttpMethod.Get, "/v1/health", null, token: null);

    /// <inheritdoc />
    public Task<ProbeResult> GetVersionAsync() => SendAsManagerAsync(HttpMethod.Get, "/v1/version");

    /// <inheritdoc />
    public Task<ProbeResult> GetUsersAsync() => SendAsManagerAsync(HttpMethod.Get, "/v1/users");

    /// <inheritdoc />
    public Task<ProbeResult> CreateUserAsync(string username, string password) =>
        SendAsManagerAsync(HttpMethod.Post, "/v1/users", new { username, password });

    /// <inheritdoc />
    public Task<ProbeResult> ChangePasswordAsync(string username, string password) =>
        SendAsManagerAsync(HttpMethod.Put, "/v1/users", new { username, password });

    /// <inheritdoc />
    public Task<ProbeResult> DeleteUserAsync(string username) => SendAsManagerAsync(HttpMethod.Delete, "/v1/users", new { username });

    /// <inheritdoc />
    public Task<ProbeResult> SetAccessAsync(string username, string topic, string permission) =>
        SendAsManagerAsync(HttpMethod.Put, "/v1/users/access", new { username, topic, permission });

    /// <inheritdoc />
    public Task<ProbeResult> RemoveAccessAsync(string username, string topic)
    {
        // 主題空白時上游會清空該帳號的所有規則，後果無法復原，因此在最後一關再擋一次。
        ArgumentException.ThrowIfNullOrEmpty(topic);
        return SendAsManagerAsync(HttpMethod.Delete, "/v1/users/access", new { username, topic });
    }

    /// <inheritdoc />
    public Task<ProbeResult> GetTokensAsync(string username) =>
        SendAsManagerAsync(HttpMethod.Get, $"/v1/users/tokens?username={Uri.EscapeDataString(username)}");

    /// <inheritdoc />
    public Task<ProbeResult> CreateTokenAsync(string username, string label, DateTimeOffset? expires) =>
        SendAsManagerAsync(HttpMethod.Post, "/v1/users/tokens", new { username, label, expires = expires?.ToUnixTimeSeconds() ?? 0 });

    /// <inheritdoc />
    public Task<ProbeResult> RevokeTokenAsync(string username, string token) =>
        SendAsManagerAsync(HttpMethod.Delete, "/v1/users/tokens", new { username, token });

    /// <summary>指定的 Token 屬於哪個帳號。回應含該帳號所有 Token 的明文，呼叫端不可保存或記錄。</summary>
    internal Task<ProbeResult> GetTokenOwnerAsync(ProbeCredential tokenSetting) =>
        SendWithTokenAsync(tokenSetting, token => SendAsync(HttpMethod.Get, "/v1/account", null, token));

    // 固定根路徑與兩種允許的格式，不接受任意轉送選項。
    internal Task<ProbeResult> PublishAsync(ProbeCredential tokenSetting, string topic, string title, string message, CustomNotification? custom) =>
        SendWithTokenAsync(tokenSetting, token => SendAsync(HttpMethod.Post, "/", custom is null ? new { topic, title, message } : custom, token));

    // 命名模板只接受原始物件，內部同名選項不可參與路徑或標頭組合；格式與圖示只來自試送表單。
    internal Task<ProbeResult> PublishTemplateAsync(ProbeCredential publisher, string topic, TemplateProbe template) =>
        SendWithTokenAsync(publisher, token => SendAsync(HttpMethod.Post, $"/{topic}", template, token));

    /// <summary>以接收專用的 Token 開始訂閱，只會收到之後的訊息。成功時傳回訂閱，由呼叫端釋放。</summary>
    internal async Task<(ProbeResult Result, NtfySubscription? Subscription)> SubscribeAsync(ProbeCredential tokenSetting, string topic)
    {
        NtfySubscription? subscription = null;
        var result = await SendWithTokenAsync(tokenSetting, token =>
            SendAsync(HttpMethod.Get, $"/{topic}/json", null, token, response => subscription = new NtfySubscription(response)));
        return (result, subscription);
    }

    /// <summary>釋放連線。</summary>
    public void Dispose() => http.Dispose();

    /// <summary>附上管理 Token。</summary>
    private async Task<ProbeResult> SendAsManagerAsync(HttpMethod method, string path, object? body = null) =>
        await SendWithTokenAsync(await ReadCredentialAsync("Ntfy:TokenFile"), token => SendAsync(method, path, body, token));

    /// <summary>
    /// 讀取設定指定的 Token 後送出。每次重新讀取檔案，更換 Token 後不必重新啟動；剛被拒絕的同一枚 Token 暫停送出，直接回報上次結果。
    /// </summary>
    internal async Task<ProbeCredential> ReadCredentialAsync(string tokenSetting)
    {
        if (configuration[tokenSetting] is not { Length: > 0 } tokenFile)
            return new(tokenSetting, null);
        try
        {
            return new(tokenSetting, (await File.ReadAllTextAsync(tokenFile)).Trim());
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return new(tokenSetting, null);
        }
    }

    // 各來源獨立冷卻，只有同一枚被拒的憑證需要等待。
    private async Task<ProbeResult> SendWithTokenAsync(ProbeCredential credential, Func<string, Task<ProbeResult>> send)
    {
        var tokenSetting = credential.Key;
        // 誤放密碼或空檔時不送出，送了也只會消耗登入失敗額度。
        if (credential.Value is not { } token || !TokenPattern().IsMatch(token))
            return new ProbeResult(null, null, ReadState.MissingToken);
        if (rejections.TryGetValue(tokenSetting, out var last) && last.Token == token && time.GetUtcNow() < last.RetryAt)
            return last.Result;

        var result = await send(token);
        // 403 不在此列：有效的 Token 要求修改管理員時也會得到 403，不代表憑證有問題。
        if (result.Status is 401 or 429)
            rejections[tokenSetting] = (token, result, time.GetUtcNow() + RejectionPause);
        return result;
    }

    /// <summary>
    /// 送出一次請求並分類失敗原因，不重試。變更一定要有內容：連線中斷時 .NET 會自行重送沒有內容的請求，
    /// 而且沒有關閉的選項，變更就可能執行好幾次。指定 keep 時，成功的回應保持開啟並交給它，不讀取內容。
    /// </summary>
    private async Task<ProbeResult> SendAsync(HttpMethod method, string path, object? body, string? token, Action<HttpResponseMessage>? keep = null)
    {
        if (string.IsNullOrEmpty(origin))
            return new ProbeResult(null, null, ReadState.NotConfigured);
        using var request = new HttpRequestMessage(method, new Uri(new Uri(origin), path))
        {
            Content = body switch
            {
                null => null,
                TemplateProbe probe => new StringContent(probe.Payload, System.Text.Encoding.UTF8, "application/json"),
                CustomNotification custom => JsonContent.Create(custom, options: CustomNotification.Wire),
                _ => JsonContent.Create(body),
            },
        };
        if (body is TemplateProbe template)
        {
            request.Headers.Add("X-Template", template.Item.Name);
            if (template.Markdown) request.Headers.Add("X-Markdown", "true");
            // 標頭只能是 ASCII，其餘網址以 RFC 2047 編碼，由 ntfy 還原。
            if (template.Icon is { } icon)
                request.Headers.Add("X-Icon", System.Text.Ascii.IsValid(icon) ? icon : $"=?UTF-8?B?{Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(icon))}?=");
        }
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        try
        {
            var response = await http.SendAsync(request, keep is null ? HttpCompletionOption.ResponseContentRead : HttpCompletionOption.ResponseHeadersRead);
            if (keep is not null && response.IsSuccessStatusCode)
            {
                keep(response);
                return new ProbeResult((int)response.StatusCode, null);
            }
            // 訂閱只等標頭，HttpClient 的期限不包含之後的內容，因此另外限制。
            using (response)
            using (var deadline = new CancellationTokenSource(http.Timeout))
                return new ProbeResult((int)response.StatusCode, Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token)));
        }
        catch (TaskCanceledException)
        {
            return new ProbeResult(null, null, ReadState.Timeout);
        }
        catch (HttpRequestException error)
        {
            // 前兩種在送出內容之前就失敗；其餘無法得知上游是否已經收到，變更時必須視為結果未知。
            return new ProbeResult(null, null, error.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => ReadState.InsecureConnection,
                HttpRequestError.ConnectionError or HttpRequestError.NameResolutionError => ReadState.Unreachable,
                _ => ReadState.Interrupted,
            });
        }
    }

    /// <summary>
    /// 上游或中間的代理可能回傳網頁，解析失敗時以 null 表示，由判定端標示格式不符。
    /// JsonNode 到取值時才會因重複欄位拋出例外，因此在這裡就拒絕。JSON 固定為 UTF-8，直接解析位元組；標頭的字元集可能是 .NET 不認得的名稱，照著解碼會拋出例外。
    /// </summary>
    internal static JsonNode? Parse(byte[] content)
    {
        try
        {
            return JsonNode.Parse(content, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>ntfy 的 Token 格式。</summary>
    [GeneratedRegex(@"\Atk_[-_A-Za-z0-9]{29}\z")]
    internal static partial Regex TokenPattern();
}

/// <summary>進行中的訂閱，釋放時中斷連線。</summary>
public sealed class NtfySubscription(HttpResponseMessage response) : IDisposable
{
    private readonly StreamReader reader = new(response.Content.ReadAsStream());

    /// <summary>
    /// 等待下一個事件。期限到或連線中斷時 Status 為 null；內容不是 JSON 時 Body 為 null，由呼叫端略過。
    /// 期限到之後不可再讀取。
    /// </summary>
    public async Task<ProbeResult> ReadAsync(CancellationToken deadline)
    {
        try
        {
            return await reader.ReadLineAsync(deadline) is { } line
                ? new ProbeResult(StatusCodes.Status200OK, NtfyAdminClient.Parse(Encoding.UTF8.GetBytes(line)))
                : new ProbeResult(null, null, ReadState.Interrupted);
        }
        catch (OperationCanceledException)
        {
            return new ProbeResult(null, null, ReadState.Timeout);
        }
        catch (IOException)
        {
            return new ProbeResult(null, null, ReadState.Interrupted);
        }
    }

    /// <summary>中斷連線。</summary>
    public void Dispose() => response.Dispose();
}
