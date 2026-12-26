using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>從完整的後台對真實 ntfy 發送測試通知。發送與接收帳號依操作說明以官方 CLI 建立。</summary>
[Trait("Category", "Lab")]
public sealed class TestNotificationTests : IAsyncLifetime
{
    private const string Sender = "cueechoes-sender";
    private const string Receiver = "cueechoes-receiver";

    private static readonly string[] Topics = ["lab-alerts", "lab-home", "lab-nas", "lab-ups"];

    private readonly string secrets = Directory.CreateTempSubdirectory("cueechoes-probe-").FullName;
    private NtfyLab lab = null!;
    private AdminConsole console = null!;
    private string senderToken = "";
    private string receiverToken = "";

    /// <summary>建立唯寫與唯讀帳號，再啟動後台。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        senderToken = await AddAccountAsync(Sender, "write-only");
        receiverToken = await AddAccountAsync(Receiver, "read-only");
        File.WriteAllText(Path.Combine(secrets, "sender"), senderToken);
        File.WriteAllText(Path.Combine(secrets, "receiver"), receiverToken);
        console = await AdminConsole.StartAsync(lab, [
            "--Writes:SendTest=true", .. Topics.Select((topic, i) => $"--TestNotifications:Topics:{i}={topic}"),
            $"--TestNotifications:PublisherTokenFile={Path.Combine(secrets, "sender")}", $"--TestNotifications:SubscriberTokenFile={Path.Combine(secrets, "receiver")}"]);
    }

    /// <summary>停止後台，刪除憑證與隔離環境。</summary>
    public async Task DisposeAsync()
    {
        await console.DisposeAsync();
        Directory.Delete(secrets, recursive: true);
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 四個主題都能確認接受與收件且帳號沒有其他權限()
    {
        foreach (var topic in Topics)
        {
            var result = await SendTestAsync(topic);

            Assert.Equal(("accepted", true, null), ((string?)result["published"], (bool)result["received"]!, (string?)result["receiveReason"]));
            var stored = Assert.Single((await SendAsync(lab.Admin, "GET", $"/{topic}/json?poll=1&since=all")).Body!.AsArray())!;
            Assert.Equal(("CueEchoes 測試通知", $"測試碼 {result["trackingId"]}"), ((string?)stored["title"], (string?)stored["message"]));
        }

        // 兩個帳號各只有一種權限，都不能管理 ntfy。
        var (sender, receiver) = (lab.WithToken(senderToken), lab.WithToken(receiverToken));
        Assert.Equal("403/40301", (await SendAsync(sender, "GET", "/lab-alerts/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(sender, "todo")).Result);
        Assert.Equal("403/40301", (await PublishAsync(receiver, "lab-alerts")).Result);
        foreach (var client in new[] { sender, receiver })
            Assert.StartsWith("401", (await SendAsync(client, "GET", "/v1/users")).Result);

        var audit = await console.Browser.GetStringAsync("/api/audit");
        Assert.All(JsonNode.Parse(audit)!["entries"]!.AsArray(), e => Assert.Equal((Sender, "succeeded", true), ((string?)e!["username"], (string?)e["outcome"], (bool)e["received"]!)));
        Assert.True(console.Log.Contains("/api/test-notifications"), "沒有收到請求日誌。");
        Assert.False(new[] { audit, console.Log }.Any(text => text.Contains(senderToken) || text.Contains(receiverToken)), "稽核或日誌含有明文。");
        await lab.SaveReportAsync("test-notifications.jsonl");
    }

    [Fact]
    public async Task 沒有發布權限時被拒絕且不留下訊息()
    {
        await lab.RunCliAsync("access", Sender, "lab-ups", "deny");

        var result = await SendTestAsync("lab-ups");

        Assert.Equal(("rejected", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("HTTP 403", (string?)result["publishReason"]);
        Assert.Empty((await SendAsync(lab.Admin, "GET", "/lab-ups/json?poll=1&since=all")).Body!.AsArray());
    }

    [Fact]
    public async Task 接收帳號沒有權限時只確認接受()
    {
        await lab.RunCliAsync("access", Receiver, "lab-ups", "deny");

        var result = await SendTestAsync("lab-ups");

        Assert.Equal(("accepted", false), ((string?)result["published"], (bool)result["received"]!));
        Assert.Contains("HTTP 403", (string?)result["receiveReason"]);
    }

    [Fact]
    public async Task 誤用管理員Token時不發布()
    {
        File.WriteAllText(Path.Combine(secrets, "sender"), await lab.AddTokenByCliAsync(NtfyLab.AdminName, "mistake"));

        var response = await console.Browser.PostAsJsonAsync("/api/test-notifications", new { topic = "lab-alerts" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("屬於管理員", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["title"]);
        Assert.Empty((await SendAsync(lab.Admin, "GET", "/lab-alerts/json?poll=1&since=all")).Body!.AsArray());
    }

    /// <summary>建立一般帳號，授予四個主題的單一權限並建立 Token。</summary>
    private async Task<string> AddAccountAsync(string name, string permission)
    {
        await lab.AddUserByCliAsync(name, "user");
        foreach (var topic in Topics)
            await lab.RunCliAsync("access", name, topic, permission);
        return await lab.AddTokenByCliAsync(name, "cueechoes-test");
    }

    /// <summary>從後台送出一次測試。</summary>
    private async Task<JsonNode> SendTestAsync(string topic)
    {
        var response = await console.Browser.PostAsJsonAsync("/api/test-notifications", new { topic });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }
}
