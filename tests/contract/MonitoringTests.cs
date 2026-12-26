using System.Net;
using System.Net.Http.Json;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>以真實的 Alloy、Prometheus 與 ntfy 驗證收集範例，以及監控停止時後台與通知不受影響。</summary>
[Trait("Category", "Lab")]
public sealed class MonitoringTests : IAsyncLifetime
{
    private const string Marker = "zqmarker";

    private readonly int port = MonitoringLab.FindFreePort();
    private NtfyLab lab = null!;
    private AdminConsole console = null!;
    private HttpClient publisher = null!;

    /// <summary>建立一個直接發送的服務帳號，再啟動開放指標的後台。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        await lab.AddUserByCliAsync("nas-test", "user");
        await lab.RunCliAsync("access", "nas-test", "lab-nas", "write-only");
        publisher = lab.WithToken(await lab.AddTokenByCliAsync("nas-test", "initial"));
        console = await AdminConsole.StartAsync(lab, $"--Metrics:Listen=127.0.0.1:{port}", "--Metrics:AllowedSources:0=127.0.0.1/32");
    }

    /// <summary>停止後台並刪除隔離環境。</summary>
    public async Task DisposeAsync()
    {
        await console.DisposeAsync();
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 範例可以收集指標且停止收集後服務照常運作()
    {
        await using var monitoring = await MonitoringLab.StartAsync(port);
        Assert.Equal(HttpStatusCode.OK, (await console.Browser.GetAsync("/api/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await console.Browser.GetAsync($"/api/{Marker}")).StatusCode);

        await monitoring.WaitForAsync("up{job=\"cueechoes\"}", 1);
        await monitoring.WaitForAsync("cueechoes_ntfy_health{state=\"healthy\"}", 1);
        await monitoring.WaitForAsync("cueechoes_http_request_duration_seconds_count{area=\"audit\",status=\"2xx\"}", 1);
        await monitoring.WaitForAsync("cueechoes_http_request_duration_seconds_count{area=\"other\",status=\"4xx\"}", 1);

        using var direct = new HttpClient();
        var metrics = await direct.GetStringAsync($"http://127.0.0.1:{port}/metrics");
        await monitoring.CheckFormatAsync(metrics);
        foreach (var identifier in new[] { Marker, "nas-test", "lab-nas", NtfyLab.AdminName, "tk_" })
            Assert.DoesNotContain(identifier, metrics);

        await monitoring.StopAlloyAsync();
        await monitoring.WaitForAsync("absent_over_time(up{job=\"cueechoes\"}[6s])", 1);
        await console.SignInAsync();
        var status = await console.Browser.GetFromJsonAsync<System.Text.Json.Nodes.JsonNode>("/api/status");
        Assert.True((bool)status!["manageable"]!);
        Assert.Equal("200", (await PublishAsync(publisher, "lab-nas", Marker)).Result);
        await lab.SaveReportAsync("monitoring.jsonl");
    }

    [Fact]
    public async Task 對外入口與未授權來源取不到指標()
    {
        Assert.DoesNotContain("cueechoes_", await (await console.Browser.GetAsync("/metrics")).Content.ReadAsStringAsync());

        using var forwarded = new HttpClient();
        forwarded.DefaultRequestHeaders.Add("X-Forwarded-For", "203.0.113.9");
        var refused = await forwarded.GetAsync($"http://127.0.0.1:{port}/metrics");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.DoesNotContain("cueechoes_", await refused.Content.ReadAsStringAsync());
    }
}
