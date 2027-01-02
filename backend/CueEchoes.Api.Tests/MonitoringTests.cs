using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using CueEchoes.Api.Ntfy;

namespace CueEchoes.Api.Tests;

/// <summary>以真正的連線確認指標預設關閉、只有允許的來源讀得到，而且內容沒有可識別的資料。</summary>
public sealed class MonitoringTests : IAsyncLifetime
{
    /// <summary>所有功能區，新增功能時才會增加。</summary>
    private static readonly string[] Areas =
        ["accounts", "acl", "audit", "capabilities", "dashboard", "notification-templates", "other", "relay", "session", "status", "test-notifications", "tokens", "topics", "users", "web"];

    private readonly StubNtfyClient ntfy = new();
    private readonly int port = FindFreePort();
    private readonly AdminLab lab;
    private bool disposed;

    /// <summary>啟用指標，只允許 127.0.0.1。</summary>
    public MonitoringTests()
    {
        lab = new AdminLab { Ntfy = ntfy };
        lab.Settings["Metrics:Listen"] = $"127.0.0.1:{port}";
        lab.Settings["Metrics:AllowedSources:0"] = "127.0.0.1/32";
    }

    /// <summary>由各測試自行啟動，才能先調整設定。</summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync()
    {
        if (!disposed)
            await lab.DisposeAsync();
    }

    [Fact]
    public async Task 預設不監聽()
    {
        lab.Settings.Remove("Metrics:Listen");
        lab.Settings.Remove("Metrics:AllowedSources:0");
        Assert.Null(await lab.StartAsync());

        await Assert.ThrowsAsync<HttpRequestException>(() => ScrapeAsync());
        Assert.DoesNotContain("cueechoes_", await lab.Open().Http.GetStringAsync("/metrics"));
    }

    [Fact]
    public async Task 只有允許的來源能從監控埠取得()
    {
        var browser = await lab.SignInAsync();

        var allowed = await ScrapeAsync();
        Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        Assert.Equal("text/plain; version=0.0.4; charset=utf-8", allowed.Content.Headers.ContentType!.ToString());
        Assert.Contains("cueechoes_", await allowed.Content.ReadAsStringAsync());

        await AssertRefusedAsync(HttpStatusCode.Forbidden, ScrapeAsync(source: "127.0.0.2"));
        // 反向代理誤把監控埠對外轉送時，連線來源是代理本身，只能從轉送標頭辨識。
        foreach (var header in new[] { "X-Forwarded-For", "X-Real-IP", "Forwarded" })
            await AssertRefusedAsync(HttpStatusCode.Forbidden, ScrapeAsync(header: header));
        await AssertRefusedAsync(HttpStatusCode.NotFound, ScrapeAsync(path: "/"));

        // 後台網站是對外入口，登入後也讀不到；監控埠則不提供任何後台功能。
        Assert.DoesNotContain("cueechoes_", await browser.Http.GetStringAsync("/metrics"));
        await AssertRefusedAsync(HttpStatusCode.NotFound, ScrapeAsync(path: "/api/session"));
    }

    [Fact]
    public async Task 雙協定監聽時仍以原本的位址比對()
    {
        lab.Settings["Metrics:Listen"] = $"[::]:{port}";
        Assert.Null(await lab.StartAsync());

        Assert.Equal(HttpStatusCode.OK, (await ScrapeAsync()).StatusCode);
        await AssertRefusedAsync(HttpStatusCode.Forbidden, ScrapeAsync(source: "127.0.0.2"));
    }

    [Theory]
    [InlineData("9464", "127.0.0.1/32", "Metrics:Listen")]
    [InlineData("0.0.0.0", "127.0.0.1/32", "Metrics:Listen")]
    [InlineData("example.com:9464", "127.0.0.1/32", "Metrics:Listen")]
    [InlineData("http://127.0.0.1:9464", "127.0.0.1/32", "Metrics:Listen")]
    [InlineData("127.0.0.1:9464", null, "Metrics:AllowedSources")]
    [InlineData("127.0.0.1:9464", "alloy", "Metrics:AllowedSources")]
    [InlineData("127.0.0.1:9464", "0.0.0.0/0", "Metrics:AllowedSources")]
    [InlineData("127.0.0.1:9464", "172.0.0.0/8", "Metrics:AllowedSources")]
    [InlineData("127.0.0.1:9464", "192.168.0.0/15", "Metrics:AllowedSources")]
    [InlineData("127.0.0.1:9464", "8.8.8.8/32", "Metrics:AllowedSources")]
    [InlineData("127.0.0.1:9464", "::/0", "Metrics:AllowedSources")]
    public async Task 監聽位址有誤或來源不限於內網時拒絕啟動(string listen, string? source, string setting)
    {
        lab.Settings["Metrics:Listen"] = listen;
        lab.Settings.Remove("Metrics:AllowedSources:0");
        if (source is not null)
            lab.Settings["Metrics:AllowedSources:0"] = source;

        Assert.Contains(setting, (await Assert.ThrowsAsync<InvalidOperationException>(lab.StartAsync)).Message);
    }

    [Fact]
    public async Task 成功與失敗分開計數且沒有任何識別字()
    {
        const string marker = "zqmarker";
        var browser = await lab.SignInAsync();
        var token = await browser.GetTokenAsync();
        var before = await ReadAsync();

        await browser.SendAsync("GET", "/api/accounts");
        await browser.SendAsync("GET", $"/api/users/{marker}-user/tokens?q={marker}");
        await browser.SendAsync("PUT", $"/api/topics/{marker}-topic", token, new { note = marker });
        await browser.SendAsync("POST", $"/api/{marker}", token, new { message = marker });
        await browser.SendAsync("PATCH", "/api/accounts", token);
        await browser.SendAsync("GET", $"/{marker}/page");
        await lab.Open().SendAsync("GET", "/api/accounts");
        await lab.Open().LoginAsync($"{marker}-password");
        await browser.SendAsync("GET", $"/api/audit/export?format=json&account={marker}");
        lab.ExecuteSql("DROP TABLE AuditEntries");
        await browser.SendAsync("GET", "/api/audit");

        var after = await ReadAsync();
        double Added(string area, string status) => Count(after, area, status) - Count(before, area, status);
        Assert.Equal(1, Added("accounts", "2xx"));
        Assert.Equal(1, Added("accounts", "4xx"));
        Assert.Equal(1, Added("session", "4xx"));
        Assert.Equal(1, Added("audit", "5xx"));
        Assert.Equal(1, Added("web", "2xx"));
        // 不存在的路徑與不支援的方法。
        Assert.Equal(2, Added("other", "4xx"));

        Assert.DoesNotContain(marker, after, StringComparison.OrdinalIgnoreCase);
        // 只有固定的標籤，值也都來自程式內的固定清單。
        var labels = Regex.Matches(after, "(\\w+)=\"([^\"]*)\"").Select(m => (Name: m.Groups[1].Value, Value: m.Groups[2].Value)).ToArray();
        Assert.Equal(["area", "le", "state", "status"], labels.Select(l => l.Name).Distinct().Order());
        Assert.Equal(Areas, labels.Where(l => l.Name == "area").Select(l => l.Value).Distinct().Order());
        Assert.DoesNotContain(AdminLab.Password, after);
    }

    [Fact]
    public async Task 啟動後就有初值才看得出第一次錯誤()
    {
        Assert.Null(await lab.StartAsync());

        // 監控以前後差異計算次數，錯誤發生時才出現的數列會漏掉第一次。
        var text = await ReadAsync();
        foreach (var area in Areas)
            foreach (var status in new[] { "2xx", "4xx", "5xx" })
                Assert.Contains($"_count{{area=\"{area}\",status=\"{status}\"}} 0\n", text);
    }

    [Fact]
    public async Task 後台釋放後不再監聽()
    {
        Assert.Null(await lab.StartAsync());
        await ReadAsync();

        await lab.DisposeAsync();
        disposed = true;

        await Assert.ThrowsAsync<HttpRequestException>(() => ScrapeAsync());
    }

    [Fact]
    public async Task 延遲依實際耗時分組()
    {
        var browser = await lab.SignInAsync();
        var slow = browser.SendAsync("GET", "/api/slow");
        await lab.SlowStarted.Task;
        lab.Time.Advance(TimeSpan.FromSeconds(3));
        lab.SlowRelease.SetResult();
        await slow;

        var text = await ReadAsync();
        string Bucket(string le) => Regex.Match(text, $"_bucket{{area=\"slow\",status=\"2xx\",le=\"{Regex.Escape(le)}\"}} (\\S+)").Groups[1].Value;
        Assert.Equal(("0", "1", "1", "1"), (Bucket("2.5"), Bucket("5"), Bucket("30"), Bucket("+Inf")));
        Assert.Contains("_sum{area=\"slow\",status=\"2xx\"} 3\n", text);
    }

    [Theory]
    [InlineData(200, """{"healthy":true}""", "healthy")]
    [InlineData(503, """{"healthy":false}""", "unhealthy")]
    [InlineData(502, null, "unknown")]
    [InlineData(200, """{"healthy":"yes"}""", "unknown")]
    [InlineData(null, null, "unreachable")]
    public async Task 健康狀態只有一項成立且未知不等於正常(int? status, string? body, string expected)
    {
        Assert.Null(await lab.StartAsync());
        ntfy.Health = status is { } code ? StubNtfyClient.Reply(code, body) : new ProbeResult(null, null);

        Assert.Equal([expected], ReadStates(await ReadAsync()));
    }

    [Fact]
    public async Task 沒有設定ntfy時是未知()
    {
        ntfy.Health = new ProbeResult(null, null, ReadState.NotConfigured);
        Assert.Null(await lab.StartAsync());

        Assert.Equal(["unknown"], ReadStates(await ReadAsync()));
        Assert.DoesNotContain("last_healthy_timestamp_seconds ", await ReadSamplesAsync());
    }

    [Fact]
    public async Task 離線後保留最後一次正常的時間()
    {
        Assert.Null(await lab.StartAsync());
        var healthyAt = lab.Time.GetUtcNow().ToUnixTimeSeconds();
        await ReadAsync();
        lab.Time.Advance(TimeSpan.FromMinutes(5));
        ntfy.Disconnect();

        var text = await ReadAsync();

        Assert.Equal(["unreachable"], ReadStates(text));
        Assert.Contains($"cueechoes_ntfy_last_healthy_timestamp_seconds {healthyAt}\n", text);
    }

    [Fact]
    public async Task 抓取只查詢健康狀態且不使用管理憑證()
    {
        await using var upstream = await FakeNtfy.StartAsync();
        await using var real = new AdminLab();
        foreach (var (key, value) in lab.Settings)
            real.Settings[key] = value;
        real.Settings["Ntfy:Url"] = upstream.Url;
        real.Settings["Ntfy:TokenFile"] = real.WriteSecret("ntfy", "tk_admin000000000000000000000000");
        Assert.Null(await real.StartAsync());

        // 管理憑證失效時，定期抓取若帶著它，會持續消耗 ntfy 對這台主機的登入失敗額度。
        Assert.Equal(["healthy"], ReadStates(await ReadAsync()));
        Assert.Equal([("/v1/health", null)], upstream.Requests);
    }

    /// <summary>目前成立的健康狀態。</summary>
    private static string[] ReadStates(string text)
    {
        var states = Regex.Matches(text, "^cueechoes_ntfy_health{state=\"(\\w+)\"} ([01])$", RegexOptions.Multiline);
        Assert.Equal(4, states.Count);
        return [.. states.Where(m => m.Groups[2].Value == "1").Select(m => m.Groups[1].Value)];
    }

    /// <summary>某一類請求的總數，從未發生時為 0。</summary>
    private static double Count(string text, string area, string status) =>
        Regex.Match(text, $"_count{{area=\"{area}\",status=\"{status}\"}} (\\d+)") is { Success: true } match ? double.Parse(match.Groups[1].Value) : 0;

    /// <summary>被拒絕時不能帶出任何指標。</summary>
    private static async Task AssertRefusedAsync(HttpStatusCode expected, Task<HttpResponseMessage> scraping)
    {
        var response = await scraping;
        Assert.Equal(expected, response.StatusCode);
        Assert.DoesNotContain("cueechoes_", await response.Content.ReadAsStringAsync());
    }

    /// <summary>取得指標內容。</summary>
    private async Task<string> ReadAsync() => await (await ScrapeAsync()).EnsureSuccessStatusCode().Content.ReadAsStringAsync();

    /// <summary>只留下數值，不含說明。</summary>
    private async Task<string> ReadSamplesAsync() => string.Join('\n', (await ReadAsync()).Split('\n').Where(line => !line.StartsWith('#')));

    /// <summary>從指定的來源位址連到監控埠。</summary>
    private async Task<HttpResponseMessage> ScrapeAsync(string source = "127.0.0.1", string? header = null, string path = "/metrics")
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectCallback = async (_, cancellation) =>
            {
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(new IPEndPoint(IPAddress.Parse(source), 0));
                await socket.ConnectAsync(IPAddress.Loopback, port, cancellation);
                return new NetworkStream(socket, ownsSocket: true);
            },
        });
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("test", "1"));
        if (header is not null)
            client.DefaultRequestHeaders.TryAddWithoutValidation(header, "203.0.113.9");
        return await client.GetAsync($"http://127.0.0.1:{port}{path}");
    }

    /// <summary>取得目前沒有使用的埠。</summary>
    private static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
