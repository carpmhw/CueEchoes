using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Identity;

namespace CueEchoes.Api.Ntfy;

internal sealed record TemplateProbe(TemplateName Item, string Payload, long Revision, bool Markdown, string? Icon);

public sealed record TemplateOutput(string Title, string Message, int? Priority, string[]? Tags)
{
    // 僅投影本頁需要的文字，未知欄位及無效選項不帶回瀏覽器。
    internal static TemplateOutput From(JsonNode body)
    {
        // 截斷以 Unicode 純量為界，避免切開代理字元。
        static string Text(JsonNode? node, int limit) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) && text != null
                ? string.Concat(text.EnumerateRunes().Take(limit)) : "";
        var fields = body.AsObject();
        int? priority = !fields.ContainsKey("priority") ? 3
            : body["priority"] is JsonValue p && p.TryGetValue<int>(out var level) && level is >= 1 and <= 5 ? level : null;
        string[]? labels = !fields.ContainsKey("tags") ? []
            : body["tags"] is JsonArray tags && tags.All(tag => tag?.GetValueKind() == JsonValueKind.String)
                ? [.. tags.Take(16).Select(tag => Text(tag, 64))] : null;
        return new(Text(body["title"], 4096), Text(body["message"], 4096), priority, labels);
    }

    // 只依 HTTP 狀態和已知的數字錯誤碼說明，不信任上游錯誤文字。
    internal static string Explain(ProbeResult reply)
    {
        var code = reply.Body is JsonObject obj && obj["code"] is JsonValue value && value.TryGetValue<int>(out var number) ? number : 0;
        return reply.Status switch
        {
            401 => "發送憑證無效（401），請核對或換發。",
            403 => "沒有發布權限（403），請核對發送帳號的主題權限。",
            429 => "ntfy 限制請求（429），請稍後再試。",
            413 or 400 when reply.Status == 413 || code is 40041 or 40056 => "模板、本文或輸出過大，請縮短後再核對。",
            400 when code == 40047 => "找不到模板，請確認 ntfy 已安裝同名 .yml 檔案。",
            400 when code is 40043 or 40044 or 40048 => "模板語法或函式不受支援，請檢查上游檔案。",
            400 when code == 40045 => "模板執行失敗，請核對必要欄位與資料型別。",
            400 when code == 40055 => "模板執行逾時，請精簡模板及輸入。",
            null when reply.Failure == ReadState.Timeout => "等待 ntfy 逾時，請依追蹤碼核對後再決定是否重試。",
            200 => "缺少可信的同主題訊息識別碼或回應格式不符，請依追蹤碼核對。",
            _ => "無法判斷原因，請依追蹤碼核對 ntfy 紀錄。"
        };
    }
}

public sealed partial class TestNotificationService
{
    internal bool AllowsTemplates => sources.AllowTemplates && switches.DescribeClosed(Operation) == null
        && CapabilityEvaluator.SupportsTemplates(manifest);

    // 預覽和發送共用同一個邊界，包含沒有 Content-Length 的請求；不把解析器的原始例外送回瀏覽器。
    internal async Task<IResult> TemplateAsync(HttpContext context, AdminDbContext db, bool preview)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!AllowsTemplates)
            return ChangeService.Refuse(new Refusal(403, "operation-disabled", "未開放模板測試。"));
        var request = context.Request;
        const int limit = 65536;
        var invalid = Results.BadRequest(new { code = "invalid-input", field = "payload", title = "請使用不含重複鍵的 JSON 物件，深度最多 16、內容最多 32 KiB、請求最多 64 KiB。" });
        if (!request.HasJsonContentType() || request.ContentLength > limit) return invalid;
        var bytes = new byte[limit + 1];
        var count = await request.Body.ReadAtLeastAsync(bytes, bytes.Length, false, context.RequestAborted);
        if (count > limit) return invalid;
        string topic, id, payload;
        long revision;
        var markdown = false;
        string? icon = null;
        try
        {
            using var doc = JsonDocument.Parse(bytes.AsMemory(0, count), new JsonDocumentOptions { MaxDepth = 17, AllowDuplicateProperties = false });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return invalid;
            var options = new[] { "markdown", "icon" }.Where(name => root.TryGetProperty(name, out _)).ToArray();
            if (root.EnumerateObject().Count() != 4 + options.Length ||
                !root.TryGetProperty("topic", out var t) || t.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("templateId", out var i) || i.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("revision", out var r) || r.ValueKind != JsonValueKind.Number || !r.TryGetInt64(out revision) ||
                !root.TryGetProperty("payload", out var p) || p.ValueKind != JsonValueKind.Object) return invalid;
            topic = t.GetString()!;
            id = i.GetString()!;
            payload = p.GetRawText();
            if (Encoding.UTF8.GetByteCount(payload) > 32768) return invalid;
            // 逐個解碼鍵及字串，避免孤立代理字元延後到實送時才失敗。
            var reader = new Utf8JsonReader(bytes.AsSpan(0, count));
            while (reader.Read())
                if (reader.TokenType is JsonTokenType.String or JsonTokenType.PropertyName) _ = reader.GetString();
            if (options.Except(CapabilityEvaluator.TemplateOptions(manifest)).FirstOrDefault() is { } closed)
                return Results.BadRequest(new { code = "invalid-input", field = closed, title = "尚未確認這個 ntfy 版本能在模板試送時使用這個選項。" });
            if (root.TryGetProperty("markdown", out var m))
            {
                if (m.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    return Results.BadRequest(new { code = "invalid-input", field = "markdown", title = "請重新選擇是否使用 Markdown。" });
                markdown = m.GetBoolean();
            }
            if (root.TryGetProperty("icon", out var address)
                && !CustomNotification.TryParseIcon(address.ValueKind == JsonValueKind.String ? address.GetString() : null, out icon))
                return Results.BadRequest(new { code = "invalid-input", field = "icon", title = CustomNotification.IconHint });
        }
        catch (JsonException e)
        {
            return Results.BadRequest(new { code = "invalid-input", field = "payload", title = "請檢查 JSON 格式、重複鍵與深度。", line = e.LineNumber + 1, column = e.BytePositionInLine + 1 });
        }
        catch (InvalidOperationException) { return invalid; }
        var source = await sources.CurrentAsync();
        if (source.Settings.Revision != revision)
            return ChangeService.Refuse(new Refusal(409, "conflict", "設定已變更，請重新整理。"));
        if (source.Problem is { } problem) return ChangeService.Refuse(new Refusal(403, "operation-disabled", problem));
        if (!source.Topics.Contains(topic)) return Results.BadRequest(new { code = "invalid-input", field = "topic", title = "請選擇核准主題。" });
        if (await TemplateCatalog.ResolveAsync(db, id) is not { } item)
            return Results.BadRequest(new { code = "invalid-input", field = "templateId", title = "請重新選擇已登錄的模板。" });
        if (preview)
        {
            var example = ntfy.HasVerifiedTemplateVersion ? TemplateCatalog.Examples.FirstOrDefault(e =>
                e.TemplateId == id && JsonElement.DeepEquals(JsonSerializer.SerializeToElement(e.Payload), JsonSerializer.Deserialize<JsonElement>(payload))) : null;
            return Results.Ok(new { item.Name, topic, bytes = Encoding.UTF8.GetByteCount(payload), markdown, icon,
                estimate = example == null ? null : new { example.Title, example.Message, priority = 3 },
                reason = example == null ? "自訂模板、版本未確認或輸入與內建範例不同，無法可靠預估。" : null });
        }
        var pair = source.Active == null ? await NotificationSources.FilesAsync(client) : sources.Open(source.Active);
        return await PublishAsync(context, topic, pair, template: new(item, payload, revision, markdown, icon));
    }
}
