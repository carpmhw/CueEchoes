using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CueEchoes.Api.Templates;

/// <summary>
/// 本機預覽。State 為 ready（語法可預覽，尚未提供範例資料）、complete、unsupported、stopped（超過上限）或 failed（ntfy 會拒絕）。
/// 只有 complete 附上輸出，避免把不完整的內容當成結果。
/// </summary>
public sealed record TemplatePreviewResult(string State, string? Reason = null, string? Title = null, string? Message = null, string? Priority = null);

/// <summary>
/// 只解讀文字、欄位路徑與 if／else if／else 的 eq 字串比較，規則對照 ntfy v2.39.0。
/// 逐段讀取白名單語法，不編譯也不呼叫任何函式；其他 Go 或 Sprig 語法一律回報無法預覽。
/// </summary>
internal sealed partial class TemplatePreview
{
    private const int MaximumNodes = 512;
    private const int MaximumDepth = 16;
    private const int MaximumOutputBytes = 32 * 1024;
    private const int MessageLimitBytes = 4096;
    private static readonly TimeSpan MaximumDuration = TimeSpan.FromMilliseconds(100);

    private readonly JsonElement? data;
    private readonly TimeProvider time;
    private readonly long started;
    private int nodes;
    private int bytes;

    /// <summary>上限由三個欄位共用，因此每次預覽建立一個。</summary>
    private TemplatePreview(JsonElement? data, TimeProvider time) => (this.data, this.time, started) = (data, time, time.GetTimestamp());

    /// <summary>一層條件。Outer 是外層是否執行，Matched 是已有分支執行過，Final 是已經遇到 else。</summary>
    private readonly record struct Frame(bool Outer, bool Matched, bool Final);

    /// <summary>產生預覽。沒有範例資料時只判斷語法是否在支援範圍內。</summary>
    public static TemplatePreviewResult Render(TemplateFormat format, JsonElement? data, TimeProvider time)
    {
        var preview = new TemplatePreview(data, time);
        var texts = new List<string?>();
        TemplatePreviewResult? problem = null;
        foreach (var (label, template) in new[] { ("標題", format.Title), ("本文", format.Message), ("優先度", format.Priority) })
        {
            var result = template is null ? null : preview.Evaluate(label, template);
            // 無法預覽的語法比資料問題更需要先說明，因此讀完所有欄位才決定。
            if (result?.State is not (null or "complete") && problem?.State != "unsupported" && (problem is null || result.State == "unsupported"))
                problem = result;
            texts.Add(result?.Message);
        }
        if (problem != null) return problem;
        if (data is null) return new("ready");
        var priority = texts[2]?.ToLowerInvariant() switch
        {
            null or "" or "3" or "default" => "3",
            "1" or "min" => "1",
            "2" or "low" => "2",
            "4" or "high" => "4",
            "5" or "max" or "urgent" => "5",
            _ => null,
        };
        if (priority is null) return new("failed", "優先度不是 1 到 5 或 ntfy 支援的名稱，ntfy 會拒絕發送。");
        // 上限可由上游設定，本機無法得知實際值，因此只提醒而不判定失敗。
        var oversized = texts.Take(2).Any(text => text != null && Encoding.UTF8.GetByteCount(text) > MessageLimitBytes);
        return new("complete", oversized ? "標題或本文超過 4096 位元組，ntfy 的預設設定會拒絕發送。" : null, texts[0], texts[1], priority);
    }

    /// <summary>檢查範例資料，限制與模板試送相同。錯誤只指出位置，不回顯內容。</summary>
    public static JsonElement? ParseData(string json, out TemplateProblem? problem)
    {
        problem = null;
        var content = Encoding.UTF8.GetBytes(json);
        try
        {
            if (content.Length <= TemplateFormat.MaximumBytes)
            {
                using var document = JsonDocument.Parse(content, new JsonDocumentOptions { MaxDepth = MaximumDepth, AllowDuplicateProperties = false });
                // 字串延後解碼，孤立的代理字元要在這裡找出來。
                var reader = new Utf8JsonReader(content);
                while (reader.Read())
                    if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) _ = reader.GetString();
                if (document.RootElement.ValueKind == JsonValueKind.Object) return document.RootElement.Clone();
            }
        }
        catch (JsonException error)
        {
            problem = new("請檢查 JSON 格式、重複鍵與深度。", error.LineNumber + 1, error.BytePositionInLine + 1);
            return null;
        }
        catch (InvalidOperationException)
        {
            // 字元無法解碼，與其他限制使用同一個說明。
        }
        problem = new("請使用不含重複鍵的 JSON 物件，深度最多 16、內容最多 32 KiB。");
        return null;
    }

    /// <summary>讀取一個欄位並同時輸出。完整讀完才回報資料問題，因為 ntfy 會先檢查整份語法。</summary>
    private TemplatePreviewResult Evaluate(string label, string template)
    {
        var unsupported = new TemplatePreviewResult("unsupported", $"{label}使用本機不支援或不完整的語法，仍可原樣儲存與匯出。");
        var stopped = new TemplatePreviewResult("stopped", $"{label}超過預覽上限（512 個節點、16 層條件、輸出 32 KiB 或 100 毫秒），已停止預覽。");
        var output = new StringBuilder();
        var frames = new Stack<Frame>();
        var active = true;
        TemplatePreviewResult? problem = null;
        for (var position = 0; position < template.Length;)
        {
            if (++nodes > MaximumNodes || time.GetElapsedTime(started) > MaximumDuration) return stopped;
            string? text = null;
            var open = template.IndexOf("{{", position, StringComparison.Ordinal);
            if (open != position)
            {
                text = open < 0 ? template[position..] : template[position..open];
                position += text.Length;
            }
            else
            {
                var action = Action().Match(template, position);
                if (!action.Success) return unsupported;
                position += action.Length;
                var path = action.Groups["path"].Value;
                if (action.Groups["end"].Success)
                {
                    if (!frames.TryPop(out var closed)) return unsupported;
                    active = closed.Outer;
                }
                else if (action.Groups["if"].Success || action.Groups["else"].Success)
                {
                    var frame = new Frame(active, false, false);
                    if (action.Groups["else"].Success && (!frames.TryPop(out frame) || frame.Final)) return unsupported;
                    var wanted = frame.Outer && !frame.Matched;
                    // 沒有執行到的條件不讀取資料，資料不符時才不會誤報。
                    active = wanted && (path.Length == 0 || Matches(path, action.Groups["text"].Value, ref problem));
                    frames.Push(frame with { Matched = frame.Matched || active, Final = path.Length == 0 });
                    if (frames.Count > MaximumDepth) return stopped;
                }
                else if (active)
                {
                    text = Read(path, ref problem);
                }
            }
            if (!active || text is null || data is null) continue;
            bytes += Encoding.UTF8.GetByteCount(text);
            if (bytes > MaximumOutputBytes) return stopped;
            output.Append(text);
        }
        if (frames.Count > 0) return unsupported;
        // ntfy 執行後會把文字中的 \n 換成換行，再去除前後空白。
        return problem ?? new("complete", Message: output.ToString().Replace("\\n", "\n").Trim());
    }

    /// <summary>比較字串。缺少或 null 視為不相符；其他型別在 Go 會中止執行。</summary>
    private bool Matches(string path, string literal, ref TemplatePreviewResult? problem)
    {
        if (Find(path, ref problem) is not { } value) return false;
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() == Escape().Replace(literal, match => match.ValueSpan[1] switch { 'n' => "\n", 't' => "\t", var other => other.ToString() });
        problem ??= new("failed", $"{path} 不是字串，無法與文字比較，ntfy 會執行失敗。");
        return false;
    }

    /// <summary>
    /// 取得要輸出的文字。缺少的欄位在 ntfy 會輸出 &lt;no value&gt;。數字只處理與 Go 寫法相同的範圍，
    /// 較大、較小的數字與物件、清單不猜測格式。
    /// </summary>
    private string? Read(string path, ref TemplatePreviewResult? problem)
    {
        if (data is null) return null;
        var value = Find(path, ref problem);
        switch (value?.ValueKind)
        {
            case null: return "<no value>";
            case JsonValueKind.String: return value.Value.GetString();
            case JsonValueKind.True: return "true";
            case JsonValueKind.False: return "false";
            case JsonValueKind.Number when value.Value.GetDouble() is var number && (number == 0 || Math.Abs(number) is >= 1e-4 and < 1e6):
                return number.ToString(CultureInfo.InvariantCulture);
        }
        problem ??= new("unsupported", $"{path} 的值是物件、清單或較大、較小的數字，本機無法確定輸出格式。");
        return null;
    }

    /// <summary>依路徑取值，null 與缺少都傳回 null。Go 允許從缺少的欄位繼續取值，從 null 或純量則會中止。</summary>
    private JsonElement? Find(string path, ref TemplatePreviewResult? problem)
    {
        var value = data;
        foreach (var name in path[1..].Split('.'))
        {
            if (value is not { } parent) return null;
            if (parent.ValueKind != JsonValueKind.Object)
            {
                problem ??= new("failed", $"{path} 的上層不是物件，ntfy 會執行失敗。");
                return null;
            }
            value = parent.TryGetProperty(name, out var child) ? child : null;
        }
        return value is { ValueKind: JsonValueKind.Null } ? null : value;
    }

    /// <summary>一個完整的動作。字串內可以出現 }}，因此必須與引號一起比對。</summary>
    [GeneratedRegex("""\G\{\{[ \t\r\n]*(?:(?<end>end)|(?<else>else)[ \t\r\n]+if[ \t\r\n]+eq[ \t\r\n]+(?<path>(?:\.[\p{L}_][\p{L}\p{Nd}_]*)+)[ \t\r\n]+"(?<text>(?:[^"\\\r\n]|\\["\\nt])*)"|(?<if>if)[ \t\r\n]+eq[ \t\r\n]+(?<path>(?:\.[\p{L}_][\p{L}\p{Nd}_]*)+)[ \t\r\n]+"(?<text>(?:[^"\\\r\n]|\\["\\nt])*)"|(?<else>else)|(?<path>(?:\.[\p{L}_][\p{L}\p{Nd}_]*)+))[ \t\r\n]*\}\}""")]
    private static partial Regex Action();

    [GeneratedRegex("""\\["\\nt]""")]
    private static partial Regex Escape();
}
