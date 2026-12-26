using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Routing.Patterns;

namespace CueEchoes.Api.Monitoring;

/// <summary>
/// 後台各功能的請求次數與耗時，只存在記憶體，重新啟動後歸零。
/// 標籤只有功能區與狀態類別，都取自程式內的固定清單；不採用請求中的任何文字，
/// 才不會帶出帳號或主題，數列也不會隨請求增加。
/// </summary>
public sealed class RequestMetrics(TimeProvider time)
{
    /// <summary>各組的上限秒數。測試通知會等待收件超過 10 秒，因此最後一組放寬到 30 秒。</summary>
    private static readonly double[] Bounds = [0.01, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10, 30];

    private readonly Lock gate = new();
    private readonly SortedDictionary<(string Area, int StatusClass), Series> series = [];

    /// <summary>
    /// 為每個功能區建立初值為 0 的數列，在端點都註冊後呼叫。監控以前後差異計算次數，等發生時才建立會漏掉第一次錯誤。
    /// </summary>
    public void Prepare(IEnumerable<Endpoint> endpoints)
    {
        foreach (var area in endpoints.OfType<RouteEndpoint>().Select(FindApiArea).Append("web"))
            foreach (var statusClass in new[] { 2, 4, 5 })
                series.TryAdd((area, statusClass), new Series());
    }

    /// <summary>計時並記錄最後的狀態碼，必須放在例外處理之外，未處理的錯誤才會計為 5xx。</summary>
    public async Task MeasureAsync(HttpContext context, RequestDelegate next)
    {
        var started = time.GetTimestamp();
        await next(context);
        var seconds = time.GetElapsedTime(started).TotalSeconds;

        // 例外處理會清掉端點，改從它留下的紀錄取得。
        var endpoint = (context.GetEndpoint() ?? context.Features.Get<IExceptionHandlerFeature>()?.Endpoint) as RouteEndpoint;
        var area = context.Request.Path.StartsWithSegments("/api") ? FindApiArea(endpoint) : "web";
        lock (gate)
        {
            if (!series.TryGetValue((area, context.Response.StatusCode / 100), out var found))
                series[(area, context.Response.StatusCode / 100)] = found = new Series();
            found.Sum += seconds;
            found.Count++;
            for (var i = 0; i < Bounds.Length; i++)
                if (seconds <= Bounds[i])
                    found.Buckets[i]++;
        }
    }

    /// <summary>以 Prometheus 文字格式寫出，每組包含所有較小的組。</summary>
    public void WriteTo(StringBuilder output)
    {
        const string name = "cueechoes_http_request_duration_seconds";
        output.Append($"# HELP {name} Admin console request duration by feature area and status class.\n# TYPE {name} histogram\n");
        lock (gate)
            foreach (var ((area, statusClass), item) in series)
            {
                var labels = $"area=\"{area}\",status=\"{statusClass}xx\"";
                for (var i = 0; i < Bounds.Length; i++)
                    output.Append(CultureInfo.InvariantCulture, $"{name}_bucket{{{labels},le=\"{Bounds[i]}\"}} {item.Buckets[i]}\n");
                output.Append(CultureInfo.InvariantCulture, $"{name}_bucket{{{labels},le=\"+Inf\"}} {item.Count}\n");
                output.Append(CultureInfo.InvariantCulture, $"{name}_sum{{{labels}}} {item.Sum}\n");
                output.Append(CultureInfo.InvariantCulture, $"{name}_count{{{labels}}} {item.Count}\n");
            }
    }

    /// <summary>取路由的第二段固定文字。沒有符合的端點，或該段是變數時一律歸為 other。</summary>
    private static string FindApiArea(RouteEndpoint? endpoint) =>
        endpoint?.RoutePattern.PathSegments.ElementAtOrDefault(1)?.Parts is [RoutePatternLiteralPart literal] ? literal.Content : "other";

    /// <summary>同一類請求的累計。</summary>
    private sealed class Series
    {
        public long[] Buckets { get; } = new long[Bounds.Length];

        public double Sum { get; set; }

        public long Count { get; set; }
    }
}
