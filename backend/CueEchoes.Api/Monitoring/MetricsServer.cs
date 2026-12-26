using System.Globalization;
using System.Net;
using System.Text;
using CueEchoes.Api.Ntfy;

namespace CueEchoes.Api.Monitoring;

/// <summary>
/// 選配的指標端點。使用獨立的埠，不掛在後台網站：反向代理只轉送後台時不會帶出指標，
/// 監控端也碰不到後台功能。沒有設定 Metrics:Listen 時不監聽，也不計數。
/// </summary>
public sealed class MetricsServer : IHostedService, IAsyncDisposable
{
    private readonly RequestMetrics requests;
    private readonly INtfyAdminClient client;
    private readonly CapabilityManifest manifest;
    private readonly TimeProvider time;
    private readonly IPNetwork[] allowed = [];
    private readonly WebApplication? app;
    private DateTimeOffset? lastHealthy;

    /// <summary>讀取並檢查設定。監聽位址有誤，或來源沒有限制在內網時拒絕啟動。</summary>
    public MetricsServer(
        RequestMetrics requests, INtfyAdminClient client, CapabilityManifest manifest, TimeProvider time, IConfiguration configuration, ILoggerFactory logging)
    {
        (this.requests, this.client, this.manifest, this.time) = (requests, client, manifest, time);
        if (configuration["Metrics:Listen"] is not { Length: > 0 } listen)
            return;
        // 只填埠號會被解讀成位址，只填位址則會隨機選埠，兩者的埠都是 0。
        if (!IPEndPoint.TryParse(listen, out var endpoint) || endpoint.Port == 0)
            throw new InvalidOperationException("Metrics:Listen 必須是 IP 位址加上埠號，例如 0.0.0.0:9464。");
        allowed = InternalNetworks.Read(configuration, "Metrics:AllowedSources");
        if (allowed.Length == 0)
            throw new InvalidOperationException("啟用指標時必須以 Metrics:AllowedSources 指定允許的來源。");

        // 使用空白的主機：不讀取後台的網址與憑證設定，兩邊互不影響。
        var builder = WebApplication.CreateEmptyBuilder(new());
        builder.Services.AddSingleton(logging);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(options => options.Listen(endpoint));
        app = builder.Build();
        app.Run(RespondAsync);
    }

    public bool Enabled => app is not null;

    /// <summary>開始監聽。埠已被使用時後台也無法啟動，部署當下就會發現。</summary>
    public Task StartAsync(CancellationToken cancellationToken) => app?.StartAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>等進行中的抓取完成後停止監聽。</summary>
    public Task StopAsync(CancellationToken cancellationToken) => app?.StopAsync(cancellationToken) ?? Task.CompletedTask;

    /// <summary>隨後台一起釋放，沒有正常停止時也會結束監聽。</summary>
    public ValueTask DisposeAsync() => app?.DisposeAsync() ?? ValueTask.CompletedTask;

    /// <summary>
    /// 先檢查來源再回應。監控端直接連線，不會有轉送標頭；有的話代表經過代理，看到的位址不是真正的來源，因此拒絕。
    /// </summary>
    private async Task RespondAsync(HttpContext context)
    {
        var source = context.Connection.RemoteIpAddress!;
        var headers = context.Request.Headers;
        if (!allowed.Any(network => network.Contains(source))
            || headers.ContainsKey("X-Forwarded-For") || headers.ContainsKey("X-Real-IP") || headers.ContainsKey("Forwarded"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Source not allowed.\n");
            return;
        }
        if (context.Request.Path != "/metrics")
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var output = new StringBuilder();
        requests.WriteTo(output);
        await WriteHealthAsync(output);
        context.Response.ContentType = "text/plain; version=0.0.4; charset=utf-8";
        await context.Response.WriteAsync(output.ToString());
    }

    /// <summary>
    /// 每次抓取都查詢 ntfy 的健康狀態。刻意不沿用完整的觀測：那會送出管理 Token，憑證失效時，
    /// 定期抓取會持續消耗 ntfy 的登入失敗額度，連帶影響同一台主機的其他服務。
    /// </summary>
    private async Task WriteHealthAsync(StringBuilder output)
    {
        var state = NtfyObserver.JudgeHealth(manifest, await client.GetHealthAsync()).State switch
        {
            ReadState.Ok => "healthy",
            ReadState.Unhealthy => "unhealthy",
            ReadState.Unreachable or ReadState.Timeout or ReadState.Interrupted or ReadState.InsecureConnection => "unreachable",
            _ => "unknown",
        };
        if (state == "healthy")
            lastHealthy = time.GetUtcNow();

        output.Append("# HELP cueechoes_ntfy_health Current ntfy health. Exactly one state is 1.\n# TYPE cueechoes_ntfy_health gauge\n");
        foreach (var name in new[] { "healthy", "unhealthy", "unreachable", "unknown" })
            output.Append($"cueechoes_ntfy_health{{state=\"{name}\"}} {(name == state ? 1 : 0)}\n");
        // 從未正常過時不輸出數值，以零代替會被看成 1970 年。
        output.Append("# HELP cueechoes_ntfy_last_healthy_timestamp_seconds When ntfy was last seen healthy. Absent if never.\n# TYPE cueechoes_ntfy_last_healthy_timestamp_seconds gauge\n");
        if (lastHealthy is { } at)
            output.Append(CultureInfo.InvariantCulture, $"cueechoes_ntfy_last_healthy_timestamp_seconds {at.ToUnixTimeSeconds()}\n");
    }
}
