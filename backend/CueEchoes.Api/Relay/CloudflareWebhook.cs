using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Unicode;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;

namespace CueEchoes.Api.Relay;

/// <summary>從事件取出的內容，已移除控制字元。其他欄位一律不採用。</summary>
internal sealed record CloudflareEvent(string Text, string? PolicyName);

/// <summary>Cloudflare Notifications 的 Generic Webhook 契約。</summary>
internal static class CloudflareWebhook
{
    public const string Path = "/v1/webhooks/cloudflare";

    private const int MaximumDepth = 16;

    /// <summary>標頭必須剛好一個。比對摘要而不是原文，長度不同時也花費相同的時間。</summary>
    public static bool IsAuthentic(StringValues header, string secret) =>
        header.Count == 1 && CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(header[0] ?? "")), SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>只接受沒有壓縮的 JSON；有指定字元集時必須是 UTF-8。</summary>
    public static bool IsSupported(IHeaderDictionary headers) =>
        headers.ContentEncoding is [] or ["identity"]
        && MediaTypeHeaderValue.TryParse(headers.ContentType.ToString(), out var type)
        && type.MediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase)
        && (!type.Charset.HasValue || HeaderUtilities.RemoveQuotes(type.Charset).Equals("utf-8", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 解析事件，不符合契約時傳回 null。重複的關鍵欄位無法判斷以哪一個為準，因此拒絕；其他欄位會隨來源調整，不檢查內容。
    /// </summary>
    public static CloudflareEvent? Parse(ReadOnlyMemory<byte> body)
    {
        // 解析器只在取值時檢查編碼，忽略的欄位要另外確認。
        if (!Utf8.IsValid(body.Span))
            return null;
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = MaximumDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            JsonElement? text = null, policy = null;
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Name is not ("text" or "policy_name"))
                    continue;
                ref var field = ref property.Name == "text" ? ref text : ref policy;
                if (field is not null)
                    return null;
                field = property.Value;
            }
            if (text is not { ValueKind: JsonValueKind.String } || policy is not (null or { ValueKind: JsonValueKind.String or JsonValueKind.Null }))
                return null;
            var message = string.Concat(text.Value.GetString()!.Replace("\r\n", "\n").Replace('\r', '\n').Where(c => c is '\n' or '\t' || !char.IsControl(c)));
            if (string.IsNullOrWhiteSpace(message))
                return null;
            var name = string.Join(' ', string.Concat((policy?.GetString() ?? "").Select(c => char.IsControl(c) ? ' ' : c))
                .Split(' ', StringSplitOptions.RemoveEmptyEntries));
            return new(message, name.Length == 0 ? null : name);
        }
        // 不成對的代理字元到取值時才會被拒絕。
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
