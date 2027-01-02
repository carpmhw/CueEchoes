using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace CueEchoes.Api.Ntfy;

// 修訂只供本機核對；此型別也是唯一可送往 ntfy 的自訂欄位集合。
// 沒有啟用的格式與圖示不輸出，舊請求的上游內容與預覽才會維持原樣。
internal sealed partial record CustomNotification(string Topic, string Title, string Message, int Priority, string[] Tags,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Markdown = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Icon = null)
{
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // 以原始屬性逐一解析，避免模型繫結容許大小寫別名、字串數字或後值覆蓋前值。
    internal static string? Parse(JsonElement body, out long revision, out CustomNotification? value)
    {
        revision = -1;
        value = null;
        if (body.ValueKind != JsonValueKind.Object) return "body";
        var seen = new HashSet<string>();
        string topic = "", title = "", message = "";
        var priority = 3;
        var tags = new List<string>();
        var markdown = false;
        string? icon = null;
        foreach (var property in body.EnumerateObject())
        {
            var field = property.Name;
            var item = property.Value;
            if (!seen.Add(field)) return "body";
            var text = item.ValueKind == JsonValueKind.String ? item.GetString() : null;
            switch (field)
            {
                case "topic":
                    if (text is null || !ChangeEndpoints.TopicPattern().IsMatch(text)) return field;
                    topic = text;
                    break;
                case "revision":
                    if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt64(out revision) || revision < 0) return field;
                    break;
                case "title":
                    if (text is null || text.Any(char.IsControl) || Encoding.UTF8.GetByteCount(text) > 256) return field;
                    title = text;
                    break;
                case "message":
                    if (string.IsNullOrWhiteSpace(text)) return field;
                    message = text.Replace("\r\n", "\n").Replace('\r', '\n');
                    if (message.Any(c => c != '\n' && char.IsControl(c)) || Encoding.UTF8.GetByteCount(message) > 4096) return field;
                    break;
                case "priority":
                    if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out priority) || priority is < 1 or > 5) return field;
                    break;
                case "tags":
                    if (item.ValueKind != JsonValueKind.Array) return field;
                    foreach (var tag in item.EnumerateArray())
                    {
                        if (tag.ValueKind != JsonValueKind.String) return field;
                        var raw = tag.GetString()!;
                        if (raw.Any(char.IsControl) || raw.Contains(',')) return field;
                        var trimmed = raw.Trim();
                        if (trimmed.Length == 0 || tags.Contains(trimmed)) continue;
                        if (tags.Count == 8 || Encoding.UTF8.GetByteCount(trimmed) > 32) return field;
                        tags.Add(trimmed);
                    }
                    break;
                case "markdown":
                    if (item.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return field;
                    markdown = item.GetBoolean();
                    break;
                case "icon":
                    if (!TryParseIcon(text, out icon)) return field;
                    break;
                default: return "body";
            }
        }
        if (topic.Length == 0) return "topic";
        if (revision < 0) return "revision";
        if (message.Length == 0) return "message";
        value = new(topic, title, message, priority, [.. tags], markdown, icon);
        return JsonSerializer.SerializeToUtf8Bytes(value, Wire).Length > 4096 ? "message" : null;
    }

    /// <summary>圖示網址被拒絕時的說明，自訂通知與模板測試共用。</summary>
    internal const string IconHint = "圖示網址必須是 https:// 開頭的完整網址，不可包含帳號密碼、空白、控制字元或反斜線。";

    /// <summary>
    /// 檢查圖示網址並修剪兩端空格，空白等同沒有圖示。只檢查格式，不連線到圖片來源，避免後台被用來探測內部網路。
    /// 規則與 frontend/src/icon.ts 相同，共用測例在 frontend/src/testing/iconUrls.json。
    /// </summary>
    internal static bool TryParseIcon(string? text, out string? icon)
    {
        icon = null;
        if (text is null) return false;
        var trimmed = text.Trim(' ');
        if (trimmed.Length == 0) return true;
        if (!IconPattern().IsMatch(trimmed) || !Uri.TryCreate(trimmed, UriKind.Absolute, out _)) return false;
        // ntfy 只認小寫的協定名稱。
        icon = "https" + trimmed[5..];
        return true;
    }

    // 主機不含 @，因此帳號密碼會在此拒絕；路徑中的 @ 不受影響。
    [GeneratedRegex(@"\Ahttps://(?:\[[0-9a-f:.]+\]|[^\s\p{Cc}\uFEFF/?#@\\:\[\]]+)(?::[0-9]+)?(?:[/?#][^\s\p{Cc}\uFEFF\\]*)?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IconPattern();
}
