using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace CueEchoes.Api.Ntfy;

// 修訂只供本機核對；此型別也是唯一可送往 ntfy 的自訂欄位集合。
internal sealed record CustomNotification(string Topic, string Title, string Message, int Priority, string[] Tags)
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
                default: return "body";
            }
        }
        if (topic.Length == 0) return "topic";
        if (revision < 0) return "revision";
        if (message.Length == 0) return "message";
        value = new(topic, title, message, priority, [.. tags]);
        return JsonSerializer.SerializeToUtf8Bytes(value, Wire).Length > 4096 ? "message" : null;
    }
}
