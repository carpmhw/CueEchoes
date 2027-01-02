using System.Text;
using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace CueEchoes.Api.Templates;

/// <summary>輸入錯誤的位置與原因。原因是固定文字，不可帶入原文。</summary>
public sealed record TemplateProblem(string Title, long? Line = null, long? Column = null);

/// <summary>
/// 通過檢查的模板。Yaml 是要保存與匯出的原文，只有未加引號的整數優先度會補上引號；
/// 其餘欄位是解析後的文字，沒有填寫時為 null。
/// </summary>
internal sealed partial record TemplateFormat(string Yaml, string? Title, string? Message, string? Priority)
{
    public const int MaximumBytes = 32 * 1024;

    private const string TooLarge = "YAML 最多 32 KiB，包含為優先度補上的引號。";
    private const string Fields = "只能使用 title、message 與 priority 欄位。";
    // 契約測試確認 v2.41.0 會接受卻忽略這兩個欄位，存下來只會讓人誤以為已經生效。
    private const string HeaderOnly = "格式與圖示不能寫在模板：ntfy 會忽略，只讀取發送端的標頭。請移除這個欄位，改由發送端加上 X-Markdown 或 X-Icon。";

    /// <summary>
    /// 逐一讀取解析事件，遇到第一個不允許的結構就停止，不先建立物件，巢狀內容與別名因此無法放大。
    /// 解析器的錯誤訊息可能帶有原文，只採用位置。
    /// </summary>
    public static TemplateFormat? Parse(string text, out TemplateProblem? problem)
    {
        var yaml = text.StartsWith('\uFEFF') ? text[1..] : text;
        problem = Encoding.UTF8.GetByteCount(yaml) > MaximumBytes ? new(TooLarge) : null;
        // 先擋下解析器接受但 ntfy v2.41.0 會拒絕或判讀不同的寫法，例如 NUL、行首的指令與 Tab。
        for (var (i, line, column) = (0, 1, 1); problem is null && i < yaml.Length; i++, column++)
        {
            if (char.IsControl(yaml[i]) && yaml[i] is not ('\t' or '\r' or '\n') || yaml[i] is '\uFFFE' or '\uFFFF')
                problem = new("不能包含控制字元。", line, column);
            else if (column == 1 && yaml[i] == '%')
                problem = new("不支援以 % 開頭的指令。若是文字內容，請先縮排。", line, column);
            else if (column == 1 && yaml[i] == '\t')
                problem = new("行首不能使用 Tab，請改用空格縮排。", line, column);
            if (yaml[i] == '\n' || yaml[i] == '\r' && yaml.ElementAtOrDefault(i + 1) != '\n')
                (line, column) = (line + 1, 0);
        }
        if (problem != null) return null;
        var fields = new Dictionary<string, Scalar>();
        try
        {
            problem = Read(new Parser(new StringReader(yaml)), fields);
        }
        catch (Exception error) when (error is InvalidOperationException or ArgumentException)
        {
            // 解析器遇到部分不完整的標記或跳脫時會直接丟出這些例外，而且沒有位置。
            problem = new("YAML 格式錯誤，請檢查文件標記、標籤與跳脫字元。");
        }
        catch (YamlException error)
        {
            problem = new("YAML 格式錯誤，請檢查縮排、冒號與引號。", error.Start.Line, error.Start.Column);
        }
        foreach (var value in fields.Values)
        {
            var source = yaml[(int)value.Start.Index..(int)value.End.Index];
            if (value.Style == ScalarStyle.DoubleQuoted && SurrogateEscape().IsMatch(source))
                problem ??= At(value, "ntfy 不接受以 \\uD800 到 \\uDFFF 表示的字元，表情符號請直接輸入。");
            else if (value.Style is ScalarStyle.Literal or ScalarStyle.Folded && LeadingTab().IsMatch(source))
                problem ??= At(value, "區塊文字的第一行不能以 Tab 開頭，請改用空格。");
        }
        if (problem != null) return null;
        if (fields.GetValueOrDefault("priority") is { Style: ScalarStyle.Plain } number && Integer().IsMatch(number.Value))
            yaml = $"{yaml[..(int)number.Start.Index]}'{number.Value}'{yaml[(int)number.End.Index..]}";
        // 補上引號會多兩個位元組，存下的內容也必須能再次匯入。
        if (Encoding.UTF8.GetByteCount(yaml) > MaximumBytes)
        {
            problem = new(TooLarge);
            return null;
        }
        return new(yaml, fields.GetValueOrDefault("title")?.Value, fields.GetValueOrDefault("message")?.Value, fields.GetValueOrDefault("priority")?.Value);
    }

    /// <summary>只接受一份文件與一層對應，欄位值必須是字串。</summary>
    private static TemplateProblem? Read(Parser parser, Dictionary<string, Scalar> fields)
    {
        parser.Consume<StreamStart>();
        if (!parser.TryConsume<DocumentStart>(out _))
            return new($"沒有內容，請填寫欄位。{Fields}", 1, 1);
        if (Inspect(parser.Current!) is { } root) return root;
        if (!parser.TryConsume<MappingStart>(out var mapping))
            return At(parser.Current!, $"最外層必須是欄位與值。{Fields}");
        while (!parser.TryConsume<MappingEnd>(out _))
        {
            if (Inspect(parser.Current!) is { } invalid) return invalid;
            if (!parser.TryConsume<Scalar>(out var key) || key.Value is not ("title" or "message" or "priority"))
                return At(key ?? parser.Current!, key?.Value is "markdown" or "icon" ? HeaderOnly : Fields);
            if (fields.ContainsKey(key.Value))
                return At(key, "欄位重複。");
            if (Inspect(parser.Current!) is { } problem) return problem;
            if (!parser.TryConsume<Scalar>(out var value))
                return At(parser.Current!, "欄位值不能是巢狀結構。以 {{ 開頭的值請加上引號。");
            if (value.Style == ScalarStyle.Plain && Typed().IsMatch(value.Value))
            {
                if (key.Value != "priority" || !Number().IsMatch(value.Value))
                    return At(value, "欄位值必須是字串，數字、日期、布林值與空值請加上引號。");
                if (!Integer().IsMatch(value.Value))
                    return At(value, "優先度的整數只能是 1 到 5。");
            }
            fields[key.Value] = value;
        }
        parser.Consume<DocumentEnd>();
        if (parser.Accept<DocumentStart>(out var second))
            return At(second, "只能包含一份文件。");
        return string.IsNullOrWhiteSpace(fields.GetValueOrDefault("title")?.Value) && string.IsNullOrWhiteSpace(fields.GetValueOrDefault("message")?.Value)
            ? At(mapping, "至少填寫標題或本文。") : null;
    }

    /// <summary>標籤、錨點與別名都可能改變型別或引用其他節點，一律拒絕。</summary>
    private static TemplateProblem? Inspect(ParsingEvent current) => current switch
    {
        AnchorAlias => At(current, "不支援別名。"),
        NodeEvent { Anchor.IsEmpty: false } => At(current, "不支援錨點。"),
        NodeEvent { Tag.IsEmpty: false } => At(current, "不支援型別標籤。"),
        _ => null,
    };

    /// <summary>以事件的起點作為錯誤位置。</summary>
    private static TemplateProblem At(ParsingEvent current, string title) => new(title, current.Start.Line, current.Start.Column);

    /// <summary>雙引號字串中的代理字元跳脫。前面成對的反斜線是文字，不算跳脫。</summary>
    [GeneratedRegex(@"(?<!\\)(?:\\\\)*\\(?:u|U0000)[dD][89a-fA-F][0-9a-fA-F]{2}")]
    private static partial Regex SurrogateEscape();

    /// <summary>沒有指定縮排寬度的區塊文字，第一個有內容的行以 Tab 縮排。</summary>
    [GeneratedRegex(@"\A[|>][-+]?(?:[ \t][^\r\n]*)?(?:\r\n?|\n)(?: *(?:\r\n?|\n))* *\t")]
    private static partial Regex LeadingTab();

    [GeneratedRegex(@"\A[1-5]\z")]
    private static partial Regex Integer();

    [GeneratedRegex(@"\A[-+]?[0-9]+\z")]
    private static partial Regex Number();

    /// <summary>YAML 1.1 與 1.2 會判讀為非字串的純量。只用來檢查解析後的值，不用來解析 YAML。</summary>
    [GeneratedRegex(@"\A(?:|~|null|true|false|yes|no|on|off|y|n|[-+]?0b[01_]+|[-+]?0o?[0-7_]+|[-+]?0x[0-9a-f_]+|[-+]?(?:\.[0-9]+|[0-9][0-9_]*(?:\.[0-9_]*)?)(?:e[-+]?[0-9]+)?|[-+]?[0-9][0-9_]*(?::[0-5]?[0-9])+(?:\.[0-9_]*)?|[-+]?\.inf|\.nan|[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[t \t].*)?)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Typed();
}
