using System.Net;
using System.Net.Sockets;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http.Features;

namespace CueEchoes.Api.Relay;

/// <summary>入口拒絕的累計，以 HTTP 狀態碼區分。重新啟動後從零開始，因此附上起點。</summary>
public sealed record RelayRefusals(DateTimeOffset Since, IReadOnlyDictionary<string, long> Counts);

/// <summary>
/// 選配的 Webhook 入口。使用獨立的 Kestrel 與埠，不共用後台的路由、Cookie 與頁面，因此公開它不會帶出後台功能。
/// 在後台開始服務之後才啟動，任何失敗都只停用轉送。
/// </summary>
public sealed class RelayServer(
    IConfiguration configuration, IServer admin, RelayStore store, TimeProvider time, ILoggerFactory logging, ILogger<RelayServer> logger)
    : IHostedLifecycleService, IAsyncDisposable
{
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    /// <summary>最近一分鐘的請求時間。分開計算，沒有通過驗證的流量才不會用完來源的配額。</summary>
    private readonly Queue<DateTimeOffset> everyone = [], cloudflare = [];

    /// <summary>依狀態碼累計沒有發布的請求，只存在記憶體。固定這幾項，數量不會隨請求內容增加。</summary>
    private readonly SortedDictionary<int, long> refusals = new(((int[])[400, 403, 404, 405, 413, 415, 429, 503]).ToDictionary(status => status, _ => 0L));

    private DateTimeOffset since;
    private WebApplication? app;
    private RelayPublisher? publisher;
    private SemaphoreSlim? slots;

    /// <summary>通過檢查的設定；沒有啟用或設定有誤時為 null。</summary>
    internal RelayOptions? Options { get; private set; }

    /// <summary>已要求啟用卻沒有監聽的原因，不含憑證與填寫的內容。</summary>
    public string? Problem { get; private set; }

    public bool Listening { get; private set; }

    /// <summary>入口拒絕的次數與開始計算的時間；沒有監聽時為 null。</summary>
    public RelayRefusals? ReadRefusals()
    {
        lock (refusals)
            return Listening ? new(since, refusals.ToDictionary(pair => $"{pair.Key}", pair => pair.Value)) : null;
    }

    /// <summary>後台已經可以登入後才檢查設定並監聽，失敗原因留給管理端顯示。</summary>
    public async Task StartedAsync(CancellationToken cancellationToken)
    {
        (Options, Problem) = RelayOptions.Read(configuration);
        if (Options is not null)
            Problem = (await RelayOptions.ReadCredentialsAsync(configuration)).Problem;
        // 後台的位址可能來自 ASPNETCORE_URLS 或 Kestrel 設定，直接看實際監聽的結果。
        if (Options is not null && (admin.Features.Get<IServerAddressesFeature>()?.Addresses ?? [])
            .Any(address => BindingAddress.Parse(address).Port == Options.Port))
            Problem ??= "部署設定 Relay:Port 與後台使用的埠相同。";
        if (Options is not null && Problem is null)
        {
            // 使用空白的主機：不讀取後台的網址、憑證與轉送標頭設定，兩邊互不影響。
            var builder = WebApplication.CreateEmptyBuilder(new());
            builder.Services.AddSingleton(logging);
            builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                kestrel.ListenAnyIP(Options.Port);
            });
            app = builder.Build();
            (publisher, slots) = (new RelayPublisher(Options), new SemaphoreSlim(Options.MaxConcurrent));
            app.Run(context => RespondAsync(context, Options));
            try
            {
                await app.StartAsync(cancellationToken);
                (Listening, since) = (true, time.GetUtcNow());
            }
            catch (Exception error) when (error is IOException or SocketException)
            {
                Problem = "無法監聽部署設定 Relay:Port 指定的埠，可能已被其他程式使用。";
            }
        }
        if (Problem is not null)
            logger.LogWarning("Webhook 轉送沒有啟用：{Problem}", Problem);
    }

    /// <summary>先於後台停止，不再接受新事件，並等待已送往 ntfy 的請求寫回結果。</summary>
    public async Task StoppingAsync(CancellationToken cancellationToken)
    {
        if (Listening)
            await app!.StopAsync(cancellationToken);
        Listening = false;
    }

    /// <summary>沒有工作，啟動時機在 StartedAsync。</summary>
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>沒有工作，啟動時機在 StartedAsync。</summary>
    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>沒有工作，停止時機在 StoppingAsync。</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>沒有工作，停止時機在 StoppingAsync。</summary>
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>隨後台一起釋放，沒有正常停止時也會結束監聽。</summary>
    public async ValueTask DisposeAsync()
    {
        if (app is not null)
            await app.DisposeAsync();
        publisher?.Dispose();
        slots?.Dispose();
    }

    /// <summary>限流後才處理，超過時立即拒絕，不排隊。</summary>
    private async Task RespondAsync(HttpContext context, RelayOptions options)
    {
        var body = "";
        if (Take(everyone, options.GlobalPerMinute) is { } wait)
            context.Response.StatusCode = RefuseExcess(context, wait);
        else if (!slots!.Wait(0))
            context.Response.StatusCode = RefuseExcess(context, 1);
        else
            try
            {
                (context.Response.StatusCode, body) = await HandleAsync(context, options);
            }
            finally
            {
                slots.Release();
            }
        if (body.Length == 0)
        {
            lock (refusals)
                refusals[context.Response.StatusCode]++;
            return;
        }
        // 內容都是 ASCII，字元數就是長度。
        (context.Response.ContentType, context.Response.ContentLength) = ("application/json", body.Length);
        await context.Response.WriteAsync(body);
    }

    /// <summary>
    /// 依序核對路徑、方法、查詢與 Secret，通過後才讀取內容並發布，傳回狀態碼與內容。
    /// 拒絕時沒有內容，也不說明原因；已經送出的結果附上追蹤碼，供來源與管理端對照。
    /// </summary>
    private async Task<(int Status, string Body)> HandleAsync(HttpContext context, RelayOptions options)
    {
        var request = context.Request;
        // 使用未解碼的原始路徑，編碼或含有 .. 的寫法都不算相同。
        var target = context.Features.GetRequiredFeature<IHttpRequestFeature>().RawTarget.Split('?', 2);
        if (target[0] != CloudflareWebhook.Path)
            return (StatusCodes.Status404NotFound, "");
        if (!HttpMethods.IsPost(request.Method))
        {
            context.Response.Headers.Allow = HttpMethods.Post;
            return (StatusCodes.Status405MethodNotAllowed, "");
        }
        if (target.Length > 1)
            return (StatusCodes.Status400BadRequest, "");
        var credentials = await RelayOptions.ReadCredentialsAsync(configuration);
        if (credentials.Secret is null)
            return (StatusCodes.Status503ServiceUnavailable, "");
        if (!CloudflareWebhook.IsAuthentic(request.Headers["cf-webhook-auth"], credentials.Secret))
            return (StatusCodes.Status403Forbidden, "");
        if (Take(cloudflare, options.SourcePerMinute) is { } wait)
            return (RefuseExcess(context, wait), "");
        if (credentials.Token is null || !await store.IsOpenAsync())
            return (StatusCodes.Status503ServiceUnavailable, "");

        if (!CloudflareWebhook.IsSupported(request.Headers))
            return (StatusCodes.Status415UnsupportedMediaType, "");
        // 多讀一個位元組就能判斷是否超過，分塊傳輸沒有事先宣告的長度也適用。
        var buffer = new byte[options.MaxBodyBytes + 1];
        var length = request.ContentLength > options.MaxBodyBytes ? buffer.Length : await request.Body.ReadAtLeastAsync(buffer, buffer.Length, false);
        if (length > options.MaxBodyBytes)
            return (StatusCodes.Status413PayloadTooLarge, "");
        if (CloudflareWebhook.Parse(buffer.AsMemory(0, length)) is not { } notification)
            return (StatusCodes.Status400BadRequest, "");

        // 從這裡開始不因來源離線而取消，送出後一定要留下結果。
        if (await store.BeginAsync(options.Topic) is not { } delivery)
            return (StatusCodes.Status503ServiceUnavailable, "");
        var started = time.GetTimestamp();
        var result = await publisher!.PublishAsync(notification, credentials.Token);
        (delivery.Outcome, delivery.UpstreamStatus, delivery.MessageId) = (result.Outcome, result.Status, result.MessageId);
        delivery.DurationMs = (long)time.GetElapsedTime(started).TotalMilliseconds;
        await store.CompleteAsync(delivery);

        return result switch
        {
            { Outcome: RelayOutcome.Accepted } => (StatusCodes.Status200OK, $$"""{"trackingId":"{{delivery.TrackingId}}"}"""),
            { Outcome: RelayOutcome.Rejected } => (StatusCodes.Status502BadGateway, $$"""{"code":"upstream-rejected","trackingId":"{{delivery.TrackingId}}"}"""),
            _ => (result.TimedOut ? StatusCodes.Status504GatewayTimeout : StatusCodes.Status502BadGateway,
                $$"""{"code":"upstream-unknown","trackingId":"{{delivery.TrackingId}}"}"""),
        };
    }

    /// <summary>
    /// 記下一次請求；已達上限時不記，傳回要等候的秒數。框架的限流不能替換時間來源，固定時段在交界處也會放行兩倍。
    /// </summary>
    private int? Take(Queue<DateTimeOffset> recent, int limit)
    {
        lock (recent)
        {
            var now = time.GetUtcNow();
            while (recent.TryPeek(out var first) && now - first >= Window)
                recent.Dequeue();
            if (recent.Count >= limit)
                return (int)Math.Ceiling((recent.Peek() + Window - now).TotalSeconds);
            recent.Enqueue(now);
            return null;
        }
    }

    /// <summary>告訴來源多久之後再送。</summary>
    private static int RefuseExcess(HttpContext context, int seconds)
    {
        context.Response.Headers.RetryAfter = $"{seconds}";
        return StatusCodes.Status429TooManyRequests;
    }
}
