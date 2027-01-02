using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace CueEchoes.Api.Ntfy;

/// <summary>特定 ntfy 版本的實測能力清單。契約測試逐項核對，後續各期依它決定可開放的操作。</summary>
public sealed record CapabilityManifest(Baseline Baseline, IReadOnlyList<Operation> Operations, NamedTemplateContract? Templates = null)
{
    /// <summary>以代號取得操作，代號由程式固定，不存在時直接失敗。</summary>
    public Operation this[string id] => Operations.Single(o => o.Id == id);

    /// <summary>
    /// 讀取內嵌於程式的清單，部署後無法改寫。遇到未知欄位直接失敗，避免打錯欄位名稱卻被當成沒有限制。
    /// </summary>
    public static CapabilityManifest Load()
    {
        using var stream = typeof(CapabilityManifest).Assembly.GetManifestResourceStream("ntfy-v2.41.0.json")!;
        return JsonSerializer.Deserialize<CapabilityManifest>(stream, new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true,
            Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
        })!;
    }
}

/// <summary>清單所依據的發布版本與對應原始碼。</summary>
public sealed record Baseline(string Image, string Digest, string Version, string Commit, string Source);

/// <summary>命名模板的實測契約。OptionHeaders 是確認生效的發送選項與對應標頭，沒有列出的選項一律停用。</summary>
public sealed record NamedTemplateContract(
    string Method, string Path, string Header, string MediaType, string[] VerifiedNames, IReadOnlyDictionary<string, string> OptionHeaders);

/// <summary>一項上游操作。Access 為各身分的「狀態碼」或「狀態碼/ntfy 錯誤碼」；Requires 為開放前須在實際連線通過的讀取項目。</summary>
public sealed record Operation(
    string Id,
    string Title,
    OperationKind Kind,
    string Method,
    string Path,
    IReadOnlyList<string> Request,
    IReadOnlyDictionary<string, string> Access,
    IReadOnlyList<ResponseField> Response,
    OperationStatus Status,
    IReadOnlyList<string> Requires,
    string? Reason = null,
    string? Manual = null);

public enum OperationKind { Read, Write }

public enum OperationStatus { Supported, Unsupported, Unverified }

/// <summary>Every：每個父物件都要有；Some：至少一個；Optional：可省略，但出現時型別要相符。</summary>
public enum FieldPresence { Every, Some, Optional }

/// <summary>回應中必須維持的欄位，路徑以 [] 表示陣列的每個元素。</summary>
public sealed record ResponseField(string Path, string Type, FieldPresence Presence)
{
    /// <summary>
    /// 傳回與清單不符的欄位路徑。只檢查清單列出的欄位，上游新增欄位不視為不相容。
    /// </summary>
    public static IReadOnlyList<string> FindMismatches(JsonNode? body, IEnumerable<ResponseField> fields) =>
        [.. fields.Where(field => !field.Matches(body)).Select(field => field.Path).Distinct()];

    /// <summary>沿路徑展開所有父物件，再依 Presence 判斷最後一段欄位。</summary>
    private bool Matches(JsonNode? body)
    {
        var parents = new List<JsonNode?> { body };
        var segments = Path.Replace("[]", ".[]").TrimStart('.').Split('.');
        foreach (var segment in segments[..^1])
        {
            if (segment != "[]")
                parents = [.. parents.OfType<JsonObject>().Where(p => p.ContainsKey(segment)).Select(p => p[segment])];
            else if (parents.All(p => p is JsonArray))
                parents = [.. parents.SelectMany(p => p!.AsArray())];
            else
                return false;
        }

        if (parents.Any(p => p is not JsonObject))
            return false;
        var values = parents.Where(p => p!.AsObject().ContainsKey(segments[^1])).Select(p => p![segments[^1]]).ToList();
        return values.All(v => TypeOf(v) == Type) && Presence switch
        {
            FieldPresence.Every => values.Count == parents.Count,
            FieldPresence.Some => values.Count > 0,
            _ => true,
        };
    }

    /// <summary>以 JSON 型別名稱描述值，真假值不分開。</summary>
    public static string TypeOf(JsonNode? node) => node?.GetValueKind() switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        null => "null",
        var kind => kind.ToString()!.ToLowerInvariant(),
    };
}
