using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CueEchoes.ContractTests.Compatibility;

namespace CueEchoes.ContractTests.Lab;

/// <summary>
/// 記錄每次請求的方法、路徑、狀態碼與欄位名稱，供核對上游契約。只記欄位結構而不記任何值，
/// 因此不需要事後遮罩；同時登記經過的密碼與 Token，供結束時檢查是否出現在日誌或報告。
/// </summary>
public sealed partial class MaskedRecorder(Func<string, string> protect, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private readonly ConcurrentQueue<string> lines = [];

    public string Report => string.Join('\n', lines) + '\n';

    /// <summary>送出請求並記錄結構。即時訂閱的回應不會結束，因此只記錄狀態碼，不讀取內容。</summary>
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // 純文字發布沒有欄位可記錄，仍會留下方法、路徑與狀態碼。
        var sent = request.Content?.Headers.ContentType?.MediaType != "application/json" ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        var response = await base.SendAsync(request, cancellationToken);
        var streaming = request.RequestUri!.AbsolutePath.EndsWith("/json") && response.IsSuccessStatusCode;
        var received = streaming ? null : JsonNode.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        lines.Enqueue(JsonSerializer.Serialize(new
        {
            auth = request.Headers.Authorization?.Scheme ?? "none",
            method = request.Method.Method,
            path = QueryValue().Replace(request.RequestUri.PathAndQuery, "=*"),
            request = Describe(sent, "").Concat(request.Headers.Contains("X-Token") ? ["X-Token:header"] : []).Distinct(),
            status = (int)response.StatusCode,
            code = (received as JsonObject)?["code"]?.GetValue<int>(),
            response = Describe(received, "").Distinct(),
        }));
        return response;
    }

    /// <summary>展開成「路徑:型別」，並登記途中遇到的憑證。</summary>
    private IEnumerable<string> Describe(JsonNode? node, string path)
    {
        if (node is JsonObject fields)
            return fields.SelectMany(f => Describe(f.Value, path.Length == 0 ? f.Key : $"{path}.{f.Key}"));
        if (node is JsonArray items)
            return items.SelectMany(item => Describe(item, path + "[]"));
        if (node is JsonValue value && SecretField().IsMatch(path) && value.TryGetValue<string>(out var secret))
            protect(secret);
        return path.Length == 0 ? [] : [$"{path}:{ResponseField.TypeOf(node)}"];
    }

    [GeneratedRegex(@"=[^&]*")]
    private static partial Regex QueryValue();

    [GeneratedRegex(@"(^|\.)(password|token)$")]
    private static partial Regex SecretField();
}
