using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace CueEchoes.ContractTests.Lab;

/// <summary>以文件附的 Alloy 範例收集後台指標，並送到暫時的 Prometheus，結束時一併刪除。</summary>
public sealed class MonitoringLab : LabBase
{
    private readonly string config = Path.Combine(Path.GetTempPath(), $"cueechoes-alloy-{Guid.NewGuid():N}.alloy");

    /// <summary>只能經 StartAsync 建立。範例原樣使用，只縮短間隔，測試才不必等一分鐘。</summary>
    private MonitoringLab(int metricsPort)
    {
        var example = File.ReadAllText(Path.Combine(Root, "deploy/monitoring/cueechoes.alloy"));
        var faster = Regex.Replace(example, "\"(60|10)s\"", "\"2s\"");
        Assert.NotEqual(example, faster);
        File.WriteAllText(config, faster);
        Variables["LAB_ALLOY_CONFIG"] = config;
        Variables["LAB_METRICS_PORT"] = metricsPort.ToString();
        Variables["LAB_ALLOY_PORT"] = FindFreePort().ToString();
        Variables["LAB_PROMETHEUS_PORT"] = FindFreePort().ToString();
    }

    /// <summary>啟動收集端。</summary>
    public static async Task<MonitoringLab> StartAsync(int metricsPort)
    {
        var lab = new MonitoringLab(metricsPort);
        try
        {
            await lab.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "60");
            lab.OpenTransport(new Uri($"http://127.0.0.1:{lab.Variables["LAB_PROMETHEUS_PORT"]}"));
            return lab;
        }
        catch
        {
            await lab.DisposeAsync();
            throw;
        }
    }

    /// <summary>取得目前沒有使用的埠。</summary>
    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>持續查詢直到數值符合，逾時則失敗並附上最後的結果。</summary>
    public async Task WaitForAsync(string query, double expected)
    {
        double? last = null;
        for (var until = DateTime.UtcNow.AddSeconds(30); DateTime.UtcNow < until; await Task.Delay(500))
        {
            try
            {
                var reply = await LabHttp.SendAsync(Anonymous, "GET", $"/api/v1/query?query={Uri.EscapeDataString(query)}");
                last = (string?)reply.Body!["data"]?["result"]?.AsArray().FirstOrDefault()?["value"]![1] is { } value ? double.Parse(value, CultureInfo.InvariantCulture) : null;
            }
            catch (Exception error) when (error is HttpRequestException or System.Text.Json.JsonException)
            {
                // Prometheus 還在啟動，連不上或回傳純文字。
            }
            if (last == expected)
                return;
        }
        Assert.Fail($"{query} 是 {last?.ToString() ?? "空的"}，預期為 {expected}。");
    }

    /// <summary>以官方工具檢查格式，有問題時會以失敗結束。</summary>
    public Task CheckFormatAsync(string metrics) => RunComposeAsync(metrics, ["exec", "-T", "prometheus", "promtool", "check", "metrics"]);

    /// <summary>停止收集。</summary>
    public Task StopAlloyAsync() => ComposeAsync("stop", "--timeout", "5", "alloy");

    /// <summary>刪除本次專案的容器與設定檔。</summary>
    public override async ValueTask DisposeAsync()
    {
        await ComposeAsync("down", "-v", "--remove-orphans", "--timeout", "5");
        File.Delete(config);
    }

    /// <summary>以本次專屬的專案名稱執行 Compose。</summary>
    private Task<string> ComposeAsync(params string[] arguments) => RunComposeAsync("", arguments);

    /// <summary>執行 Compose 並提供標準輸入。</summary>
    private Task<string> RunComposeAsync(string input, string[] arguments) =>
        RunAsync(["compose", "-p", $"cueechoes-lab-{RunId}-monitoring", "-f", Path.Combine(Root, "deploy/compose.monitoring.lab.yaml"), .. arguments], input);
}
