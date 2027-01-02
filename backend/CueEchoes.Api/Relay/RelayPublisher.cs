using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CueEchoes.Api.Ntfy;

namespace CueEchoes.Api.Relay;

/// <summary>發布的結果。Status 是 ntfy 的 HTTP 狀態，沒有收到回應時為 null。</summary>
internal sealed record RelayResult(RelayOutcome Outcome, int? Status = null, string? MessageId = null, bool TimedOut = false);

/// <summary>
/// 轉送專用的上游出口，只連到部署指定的 ntfy 與主題。不使用 NtfyAdminClient：那裡持有管理與測試憑證，
/// 模板也以標頭指定，兩者的用途與契約不同。
/// </summary>
internal sealed partial class RelayPublisher(RelayOptions options) : IDisposable
{
    /// <summary>ntfy 預設的訊息上限。以整份 JSON 計算，標題與跳脫字元都算在內，才不會被轉成附件。</summary>
    private const int MaximumBytes = 4096;

    private const int MaximumTitleBytes = 256;

    private const string Source = "Cloudflare";

    /// <summary>中文等文字以原字元送出，不轉成較長的跳脫碼。</summary>
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>
    /// 每次使用新連線：ntfy 重建後位址會改變，沿用舊連線會得到無法判斷的逾時。
    /// 不轉送追蹤標頭，它可以由來源指定。
    /// </summary>
    private readonly HttpClient http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseProxy = false, UseCookies = false, PooledConnectionLifetime = TimeSpan.Zero, ActivityHeadersPropagator = null,
    })
    {
        Timeout = options.Timeout, MaxResponseContentBufferSize = 256 * 1024,
    };

    /// <summary>送出一次，不重試。有內容的請求送出後，.NET 也不會自行重送。</summary>
    public async Task<RelayResult> PublishAsync(CloudflareEvent notification, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post,
            new Uri(options.Origin, options.Template.Length == 0 ? "/" : $"/{options.Topic}?template={options.Template}"))
        {
            Content = new StringContent(Compose(notification), Encoding.UTF8, "application/json"),
            Headers = { Authorization = new AuthenticationHeaderValue("Bearer", token) },
        };
        try
        {
            using var response = await http.SendAsync(request);
            var status = (int)response.StatusCode;
            // 5xx 可能已經處理到一半，不能當作沒有送出。
            if (!response.IsSuccessStatusCode)
                return new(status < 500 ? RelayOutcome.Rejected : RelayOutcome.Unknown, status);
            return NtfyAdminClient.Parse(await response.Content.ReadAsByteArrayAsync()) is JsonObject message
                && JsonNode.DeepEquals(message["event"], "message") && JsonNode.DeepEquals(message["topic"], options.Topic)
                && message["id"] is JsonValue value && value.TryGetValue<string>(out var id) && MessageIdPattern().IsMatch(id)
                    ? new(RelayOutcome.Accepted, status, id)
                    : new(RelayOutcome.Unknown, status);
        }
        catch (TaskCanceledException)
        {
            return new(RelayOutcome.Unknown, TimedOut: true);
        }
        catch (HttpRequestException)
        {
            return new(RelayOutcome.Unknown);
        }
    }

    /// <summary>釋放連線。</summary>
    public void Dispose() => http.Dispose();

    /// <summary>
    /// 組成要送出的 JSON。政策名稱與內容各自截斷，兩種模式的上限相同；模板的輸出由 ntfy 檢查，過大時會拒絕。
    /// </summary>
    private string Compose(CloudflareEvent notification)
    {
        var policy = notification.PolicyName is { } name
            ? Fit(name, "…", text => $"{Source} · {text}", MaximumTitleBytes) : null;
        return Fit(notification.Text, "…（已截斷）", text => JsonSerializer.Serialize<object>(options.Template.Length == 0
            ? new { topic = options.Topic, title = policy is null ? Source : $"{Source} · {policy}", message = text, priority = 3 }
            : policy is null ? new { text } : new { text, policy_name = policy }, Wire), MaximumBytes, composed: true);
    }

    /// <summary>
    /// 保留放得下的最長開頭並加上標記，以 compose 之後的實際位元組計算。composed 時傳回組成的結果，否則傳回截斷後的文字。
    /// </summary>
    private static string Fit(string text, string mark, Func<string, string> compose, int limit, bool composed = false)
    {
        if (Encoding.UTF8.GetByteCount(compose(text)) > limit)
        {
            // 每個字元至少一個位元組，超過上限的部分不必嘗試。
            var (low, high) = (0, Math.Min(text.Length, limit));
            while (low < high)
            {
                var middle = (low + high + 1) / 2;
                if (Encoding.UTF8.GetByteCount(compose(text[..middle] + mark)) <= limit)
                    low = middle;
                else
                    high = middle - 1;
            }
            // 不切開由兩個代理字元組成的文字。
            if (low > 0 && char.IsHighSurrogate(text[low - 1]))
                low--;
            text = text[..low] + mark;
        }
        return composed ? compose(text) : text;
    }

    /// <summary>ntfy 的識別碼只有英數字。限制格式，避免把上游的其他文字存入紀錄。</summary>
    [GeneratedRegex(@"\A[-_A-Za-z0-9]{1,64}\z")]
    private static partial Regex MessageIdPattern();
}
