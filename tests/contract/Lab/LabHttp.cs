using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace CueEchoes.ContractTests.Lab;

/// <summary>Result 為「狀態碼」，失敗時附上 ntfy 錯誤碼。</summary>
public sealed record LabResponse(string Result, JsonNode? Body);

/// <summary>各契約測試共用的請求方式。</summary>
public static class LabHttp
{
    /// <summary>
    /// 送出請求，並把逐行 JSON 的訂閱回應整理成陣列，讓所有操作能用同一套結構比對。
    /// 內容預設以 JSON 送出；要模擬純文字等其他格式時直接傳入 HttpContent。
    /// 個人 Token 一律以標頭指定：放在網址時，請求失敗會讓 ntfy 把完整 Token 寫入日誌。
    /// </summary>
    public static async Task<LabResponse> SendAsync(HttpClient client, string method, string path, object? body = null, string? tokenHeader = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body as HttpContent ?? (body is null ? null : JsonContent.Create(body)) };
        if (tokenHeader is not null)
            request.Headers.Add("X-Token", tokenHeader);
        using var response = await client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = response.IsSuccessStatusCode && path.Contains("/json?")
            ? new JsonArray([.. text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => JsonNode.Parse(line))])
            : JsonNode.Parse(text);
        var status = ((int)response.StatusCode).ToString();
        return new LabResponse(response.IsSuccessStatusCode ? status : $"{status}/{json!["code"]}", json);
    }

    /// <summary>發布一則訊息；未指定內容時使用固定文字。</summary>
    public static Task<LabResponse> PublishAsync(HttpClient client, string topic, string message = "contract") =>
        SendAsync(client, "POST", "/", new { topic, message });
}
