using System.Text.Json.Nodes;
using CueEchoes.Api.Audit;

namespace CueEchoes.Api.Ntfy;

/// <summary>ntfy 對測試訊息的處理。Unknown 代表已經送出，但不知道是否接受。</summary>
public enum PublishState { Accepted, Rejected, Unknown }

/// <summary>
/// 一次測試的結果，分列伺服器接受與接收端收到。只有基本模式會把 TrackingId 放進訊息。
/// Received 只代表後台的測試接收端收到，不代表手機已顯示。
/// </summary>
public sealed record TestNotificationResult(
    string Topic, PublishState Published, string? PublishReason, bool Received, string? ReceiveReason, string TrackingId, bool AuditSaved,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    TemplateOutput? Actual = null);

/// <summary>
/// 對有效主題發送通知，並以另一個帳號驗證收件。不經過 ChangeService，因為等待收件可能超過 10 秒，
/// 不應該擋住帳號與規則的修改；但同樣先寫稽核、只送一次、不重試。
/// </summary>
public sealed partial class TestNotificationService
{
    public const int LimitPerMinute = 5;

    private const string Operation = "message.publish";
    private readonly NotificationSources sources;

    /// <summary>即時訂閱通常在一秒內送達，超過這段時間就當作沒有收到。</summary>
    private static readonly TimeSpan ReceiveWindow = TimeSpan.FromSeconds(10);

    private readonly NtfyAdminClient client;
    private readonly NtfyObserver ntfy;
    private readonly WriteSwitches switches;
    private readonly CapabilityManifest manifest;
    private readonly AuditLog audit;
    private readonly TimeProvider time;

    /// <summary>各管理員最近一分鐘的發送時間。只留在記憶體，重新啟動後重新計算。</summary>
    private readonly Dictionary<string, Queue<DateTimeOffset>> recent = [];

    /// <summary>讀取並檢查測試主題。主題會放進網址，格式有誤時拒絕啟動。</summary>
    public TestNotificationService(
        NtfyAdminClient client, NtfyObserver ntfy, WriteSwitches switches, CapabilityManifest manifest, AuditLog audit, TimeProvider time, NotificationSources sources)
    {
        (this.client, this.ntfy, this.switches, this.manifest, this.audit, this.time) = (client, ntfy, switches, manifest, audit, time);
        this.sources = sources;
        if (!sources.Deployed.All(sources.Allowed))
            throw new InvalidOperationException("TestNotifications:Topics 只能是單一主題的名稱，不可包含萬用字元。");
    }

    /// <summary>保持舊查詢的兩欄契約，身分在送出前另外核對。</summary>
    public async Task<TestNotificationView> ViewAsync()
    {
        var source = await sources.CurrentAsync();
        var capability = switches.Apply((await ntfy.ObserveAsync()).Capabilities).Single(c => c.Id == Operation);
        return new(source.Topics, capability.Reason ?? source.Problem);
    }

    /// <summary>發送一次並等待收件。收件無法驗證時仍會發送，因為伺服器是否接受本身就是有用的結果。</summary>
    public async Task<IResult> SendAsync(HttpContext context, string topic)
    {
        var source = await sources.CurrentAsync();
        if (!source.Topics.Contains(topic))
            return ChangeService.Refuse(new Refusal(StatusCodes.Status400BadRequest, "invalid-input", "只能選擇部署時指定的測試主題。"));
        if (source.Problem is { } problem)
            return ChangeService.Refuse(new Refusal(403, "operation-disabled", problem));
        var pair = source.Active is null ? await NotificationSources.FilesAsync(client) : sources.Open(source.Active);
        return await PublishAsync(context, topic, pair);
    }

    internal bool AllowsCustom => sources.AllowCustom && switches.DescribeClosed(Operation) == null
        && manifest[Operation].Request.SequenceEqual(["topic", "title", "message", "priority", "tags", "markdown", "icon"]);

    // 預覽在取得本機快照後即返回，不查詢上游、不扣配額。
    internal async Task<IResult> CustomAsync(HttpContext context, System.Text.Json.JsonElement body, bool preview)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!AllowsCustom)
            return ChangeService.Refuse(new Refusal(403, "operation-disabled", "未開放自訂通知。"));
        long revision;
        CustomNotification? input;
        try
        {
            if (CustomNotification.Parse(body, out revision, out input) is { } field)
                return Results.BadRequest(new { field, code = "invalid-input", title = field == "icon" ? CustomNotification.IconHint : "請檢查欄位格式與長度，完整通知不得超過 4096 位元組。" });
        }
        catch (InvalidOperationException)
        {
            // JsonElement 延後解碼屬性名稱及字串；孤立的 UTF-16 代理字元在此才被拒絕。
            return Results.BadRequest(new { field = "body", code = "invalid-input", title = "通知包含無法解碼的字元，請重新輸入。" });
        }
        var source = await sources.CurrentAsync();
        if (source.Settings.Revision != revision)
            return ChangeService.Refuse(new Refusal(409, "conflict", "設定已更新，請重新整理。"));
        if (source.Problem is { } problem)
            return ChangeService.Refuse(new Refusal(403, "operation-disabled", problem));
        if (!source.Topics.Contains(input!.Topic))
            return Results.BadRequest(new { field = "topic", code = "invalid-input", title = "請選擇有效主題。" });
        if (preview) return Results.Ok(input);
        var pair = source.Active is null ? await NotificationSources.FilesAsync(client) : sources.Open(source.Active);
        return await PublishAsync(context, input.Topic, pair, (input, revision));
    }

    // 候選和正式綁定共用配額，但候選主題必須由作業先行核准。
    internal async Task<IResult> PublishAsync(HttpContext context, string topic, ProbePair? pair,
        (CustomNotification Content, long Revision)? request = null, TemplateProbe? template = null)
    {
        if (pair is null)
            return ChangeService.Refuse(new Refusal(403, "operation-disabled", "請重新核對收發憑證。"));
        if (switches.Apply((await ntfy.ObserveAsync(fresh: template != null)).Capabilities).Single(c => c.Id == Operation).Reason is { } disabled)
            return ChangeService.Refuse(new Refusal(StatusCodes.Status403Forbidden, "operation-disabled", disabled));

        // 框架的限流不能替換時間來源；固定時段的計數也會在交界處放行兩倍，因此逐次記錄。
        var actor = context.User.Identity!.Name!;
        lock (recent)
        {
            var now = time.GetUtcNow();
            if (!recent.TryGetValue(actor, out var sent))
                recent[actor] = sent = [];
            while (sent.TryPeek(out var first) && now - first >= TimeSpan.FromMinutes(1))
                sent.Dequeue();
            if (sent.Count >= LimitPerMinute)
            {
                context.Response.Headers.RetryAfter = Math.Ceiling((sent.Peek() + TimeSpan.FromMinutes(1) - now).TotalSeconds).ToString();
                return ChangeService.Refuse(new Refusal(StatusCodes.Status429TooManyRequests, "rate-limited", $"每分鐘最多發送 {LimitPerMinute} 次測試。"));
            }
            sent.Enqueue(now);
        }

        var (publisher, publisherProblem) = await FindOwnerAsync(pair.Publisher, "發送");
        if (publisher is null)
            return ChangeService.Refuse(new Refusal(StatusCodes.Status403Forbidden, "operation-disabled", $"沒有送出測試。{publisherProblem}"));
        // 必須先訂閱才發布，否則訊息可能在訂閱開始前就送完。
        var (subscription, receiveReason) = await SubscribeAsync(topic, pair.Subscriber);
        using (subscription)
        {
            // 等待訂閱時可能已由其他分頁停用或切換來源；每次設定異動都會遞增修訂。
            if ((request?.Revision ?? template?.Revision) is { } submitted)
            {
                var current = await sources.CurrentAsync();
                if (current.Settings.Revision != submitted || current.Problem != null || !current.Topics.Contains(topic)
                    || template != null && !await sources.RegisteredAsync(template.Item))
                    return ChangeService.Refuse(new Refusal(409, "conflict", "設定已變更，沒有發送。請重新整理。"));
            }
            var custom = request?.Content;
            var matchId = custom != null || template != null;
            var action = template != null ? "message.publish.template" : custom == null ? Operation : "message.publish.custom";
            // 基本測試與停用的選項記為未知，不記成關閉。
            var options = template != null ? CapabilityEvaluator.TemplateOptions(manifest) : custom != null ? ["markdown", "icon"] : [];
            if (await audit.BeginAsync(actor, action, new AuditTarget(publisher, topic,
                Markdown: options.Contains("markdown") ? custom?.Markdown ?? template!.Markdown : null,
                HasIcon: options.Contains("icon") ? (custom?.Icon ?? template?.Icon) != null : null)) is not { } entry)
                return ChangeService.Refuse(new Refusal(StatusCodes.Status503ServiceUnavailable, "audit-unavailable", "無法寫入稽核紀錄，因此沒有送出測試。請檢查後台的資料庫。"));

            var text = $"測試碼 {entry.TrackingId}";
            var sending = template == null ? client.PublishAsync(pair.Publisher, topic, "CueEchoes 測試通知", text, custom)
                : client.PublishTemplateAsync(pair.Publisher, topic, template);
            using var stop = new CancellationTokenSource();
            var early = new Queue<string>();
            var overflow = false;
            Task<ProbeResult>? pending = null;
            if (subscription != null && matchId)
            {
                // 保留唯一一筆進行中的讀取，避免發布回應先到時遺失下一個事件。
                while (!sending.IsCompleted)
                {
                    pending = subscription.ReadAsync(stop.Token);
                    if (await Task.WhenAny(sending, pending) == sending) break;
                    var next = await pending;
                    if (next.Status == null) break;
                    if (MessageId(next.Body, topic) is { Length: <= 128 } id && !early.Contains(id))
                    {
                        // 高流量主題保留近期證據；淘汰後不能斷言未收到。
                        if (early.Count == 64)
                        {
                            early.Dequeue();
                            overflow = true;
                        }
                        early.Enqueue(id);
                    }
                    pending = null;
                }
            }
            var reply = await sending;
            var response = CapabilityEvaluator.Judge(manifest[Operation], reply);
            var (published, publishReason) = response.State == ReadState.Ok ? (PublishState.Accepted, null)
                : reply.NotExecuted ? (PublishState.Rejected, response.Reason)
                : (PublishState.Unknown, response.Reason);
            TemplateOutput? actual = null;
            if (template != null)
            {
                if (published == PublishState.Accepted && MessageId(reply.Body, topic) is { Length: <= 128 })
                    actual = TemplateOutput.From(reply.Body!);
                else
                {
                    if (published == PublishState.Accepted) published = PublishState.Unknown;
                    publishReason = TemplateOutput.Explain(reply);
                }
            }

            var received = false;
            if (published == PublishState.Rejected)
                receiveReason = "訊息沒有送出，因此沒有等待收件。";
            else if (subscription is not null)
            {
                var id = matchId && published == PublishState.Accepted ? MessageId(reply.Body, topic) : null;
                if (matchId && id == null)
                    receiveReason = "沒有可信的同主題訊息識別碼，無法驗證收件。";
                else if (id != null && early.Contains(id))
                    (received, receiveReason) = (true, null);
                else
                {
                    await using var timer = time.CreateTimer(_ => stop.Cancel(), null, ReceiveWindow, Timeout.InfiniteTimeSpan);
                    (received, receiveReason) = await WaitAsync(subscription, topic, text, id, pending, stop.Token);
                    if (!received && overflow) receiveReason = "早到訊息超過 64 筆，僅保留最近的識別碼，無法確認收件。";
                    pending = null;
                }
            }
            if (pending != null)
            {
                await stop.CancelAsync();
                await pending;
            }
            if (received && published == PublishState.Unknown)
                (published, publishReason) = (PublishState.Accepted, "沒有收到 ntfy 的正常回應，但測試接收端已經收到，因此可以確定 ntfy 已接受。");

            // 憑證、權限、限流或連線問題與模板無關，只記稽核，不取代模板先前的實測結果。
            var evidence = published == PublishState.Rejected && reply.Status is not (400 or 413) ? null : template?.Item.Id;
            var saved = await audit.CompleteAsync(entry, published switch
            {
                PublishState.Accepted => AuditOutcome.Succeeded,
                PublishState.Rejected => AuditOutcome.Failed,
                _ => AuditOutcome.Unknown,
            }, received, evidence);
            return Results.Ok(new TestNotificationResult(topic, published, publishReason, received, receiveReason, entry.TrackingId, saved, actual));
        }
    }

    /// <summary>
    /// 確認測試用的 Token 屬於一般帳號並取得名稱。誤放管理員 Token 時收發都會成功，看不出權限過大，因此明確拒絕。
    /// </summary>
    internal async Task<(string? Name, string? Problem)> FindOwnerAsync(ProbeCredential setting, string purpose)
    {
        var reply = await client.GetTokenOwnerAsync(setting);
        if (reply.Failure == ReadState.MissingToken)
            return (null, $"沒有可用的測試{purpose}帳號：部署設定 {setting.Key} 指定的檔案不存在，或內容不是 Token。");
        var outcome = CapabilityEvaluator.Judge(manifest["tokens.self.list"], reply);
        if (outcome.State != ReadState.Ok)
            return (null, $"無法使用測試{purpose}帳號。{outcome.Reason}");
        if (setting.Owner is not null && (string?)reply.Body!["username"] != setting.Owner)
            return (null, $"測試{purpose}憑證與綁定帳號不符。");
        return (string)reply.Body!["role"]! == "user"
            ? ((string)reply.Body["username"]!, null)
            : (null, $"測試{purpose}用的 Token 屬於管理員，請改用權限只限測試主題的一般帳號。");
    }

    /// <summary>開始訂閱並等到 ntfy 確認。失敗時傳回沒有驗證收件的原因。</summary>
    private async Task<(NtfySubscription? Subscription, string? Problem)> SubscribeAsync(string topic, ProbeCredential subscriber)
    {
        var (name, problem) = await FindOwnerAsync(subscriber, "接收");
        if (name is null)
            return (null, problem);
        var (result, subscription) = await client.SubscribeAsync(subscriber, topic);
        if (subscription is null)
            return (null, $"測試接收端無法訂閱。{CapabilityEvaluator.Judge(manifest["message.subscribe"], result).Reason}");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5), time);
        if ((await subscription.ReadAsync(deadline.Token)).Body is JsonObject first && JsonNode.DeepEquals(first["event"], "open"))
            return (subscription, null);
        subscription.Dispose();
        return (null, "測試接收端無法訂閱：ntfy 沒有確認訂閱已經開始。");
    }

    // 發布回應與訂閱串流都要證明來自同主題的訊息事件。
    private static string? MessageId(JsonNode? node, string topic) =>
        node is JsonObject m && JsonNode.DeepEquals(m["event"], "message") && JsonNode.DeepEquals(m["topic"], topic)
        && m["id"] is JsonValue value && value.TryGetValue<string>(out var id) && !string.IsNullOrWhiteSpace(id) ? id : null;

    // 基本模式核對完整測試碼，自訂模式只看識別碼；雜訊不得重新計時。
    private static async Task<(bool Received, string? Problem)> WaitAsync(NtfySubscription subscription, string topic, string text,
        string? id, Task<ProbeResult>? pending, CancellationToken deadline)
    {
        var others = false;
        while (true)
        {
            var next = await (pending ?? subscription.ReadAsync(deadline));
            pending = null;
            if (next.Status is null)
                return (false, next.Failure == ReadState.Interrupted ? "測試接收端與 ntfy 的連線在等待時中斷。"
                    : id != null ? "10 秒內未收到相符的訊息識別碼。"
                    : others ? $"{ReceiveWindow.TotalSeconds} 秒內收到其他訊息，但測試碼都不相符。"
                    : $"測試接收端在 {ReceiveWindow.TotalSeconds} 秒內沒有收到這則訊息。");
            if (next.Body is not JsonObject message || !JsonNode.DeepEquals(message["event"], "message"))
                continue;
            if (id != null ? MessageId(message, topic) == id
                : JsonNode.DeepEquals(message["topic"], topic) && JsonNode.DeepEquals(message["message"], text))
                return (true, null);
            others = true;
        }
    }
}
