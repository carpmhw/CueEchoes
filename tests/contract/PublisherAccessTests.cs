using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>
/// 四種來源各用自己的帳號直接向 ntfy 發布。隔離環境只有 ntfy 一個服務，因此通過即代表不依賴 CueEchoes 或 NextCueX。
/// 每項測試都從全新的實例開始，撤銷與清理不會影響其他測試。
/// </summary>
[Trait("Category", "Lab")]
public sealed class PublisherAccessTests : IAsyncLifetime
{
    private const string Receiver = "phone-test";
    private const string Protected = "todo";

    private static readonly Dictionary<string, string> Topics = new()
    {
        ["grafana-test"] = "lab-alerts",
        ["home-test"] = "lab-home",
        ["nas-test"] = "lab-nas",
        ["ups-test"] = "lab-ups",
    };

    private readonly Dictionary<string, string> tokens = [];
    private NtfyLab lab = null!;
    private HttpClient receiver = null!;

    /// <summary>以官方 CLI 建立四個唯寫來源與一個唯讀接收端，步驟與接入手冊相同。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        foreach (var (source, topic) in Topics)
        {
            await lab.AddUserByCliAsync(source, "user");
            await lab.RunCliAsync("access", source, topic, "write-only");
            tokens[source] = await lab.AddTokenByCliAsync(source, "initial");
        }
        receiver = lab.Login(Receiver, await lab.AddUserByCliAsync(Receiver, "user"));
        foreach (var topic in Topics.Values)
            await lab.RunCliAsync("access", Receiver, topic, "read-only");
    }

    /// <summary>刪除整個隔離環境。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 四個來源直接發布後接收端逐一讀到相符的測試碼()
    {
        foreach (var (source, topic) in Topics)
        {
            // 先訂閱再發布，確認是即時送達。
            using var stream = new StreamReader(await receiver.GetStreamAsync($"/{topic}/json"));
            Assert.Contains("\"open\"", await stream.ReadLineAsync());
            var code = NewCode();

            Assert.Equal("200", (await PublishAsAsync(source, topic, code)).Result);

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var message = JsonNode.Parse((await stream.ReadLineAsync(timeout.Token))!)!;
            Assert.Equal((topic, code), ((string?)message["topic"], (string?)message["message"]));
            Assert.Equal(code, Assert.Single(await ReadAsync(receiver, topic)));
        }
        await lab.SaveReportAsync("publishers-direct.jsonl");
    }

    [Fact]
    public async Task 越權收發全部遭拒且不留下訊息()
    {
        string[] all = [.. Topics.Values, Protected];
        foreach (var topic in all)
            Assert.Equal("200", (await PublishAsync(lab.Admin, topic, "seed")).Result);

        foreach (var (source, own) in Topics)
        {
            foreach (var topic in all.Where(t => t != own))
                Assert.Equal($"{source} 發布 {topic} 403/40301", $"{source} 發布 {topic} {(await PublishAsAsync(source, topic, "denied")).Result}");
            foreach (var topic in all)
                await AssertReadDeniedAsync(source, lab.WithToken(tokens[source]), topic);
        }
        foreach (var topic in all)
        {
            Assert.Equal("403/40301", (await PublishAsync(receiver, topic, "denied")).Result);
            Assert.Equal("403/40301", (await PublishAsync(lab.Anonymous, topic, "denied")).Result);
            await AssertReadDeniedAsync("匿名", lab.Anonymous, topic);
        }
        await AssertReadDeniedAsync(Receiver, receiver, Protected);

        // 以管理員讀回，才看得到接收端無權讀取的 todo。
        foreach (var topic in all)
            Assert.Equal(["seed"], await ReadAsync(lab.Admin, topic));
        foreach (var topic in Topics.Values)
            Assert.Equal(["seed"], await ReadAsync(receiver, topic));
        await lab.SaveReportAsync("publishers-matrix.jsonl");
    }

    [Fact]
    public async Task 替換並撤銷單一Token後其他來源不受影響且清理只移除測試帳號()
    {
        var old = tokens["grafana-test"];
        tokens["grafana-test"] = await lab.AddTokenByCliAsync("grafana-test", "rotated");
        // 替換期間新舊並存，來源可以先換好再撤銷，不會漏掉通知。
        Assert.Equal("200", (await PublishAsync(lab.WithToken(old), "lab-alerts")).Result);
        Assert.Equal("200", (await PublishAsAsync("grafana-test", "lab-alerts", NewCode())).Result);

        await lab.RunCliAsync("token", "remove", "grafana-test", old);

        Assert.Equal("401/40101", (await PublishAsync(lab.WithToken(old), "lab-alerts")).Result);
        foreach (var (source, topic) in Topics)
        {
            var code = NewCode();
            Assert.Equal("200", (await PublishAsAsync(source, topic, code)).Result);
            Assert.Equal(code, (await ReadAsync(receiver, topic))[^1]);
        }

        foreach (var name in Topics.Keys.Append(Receiver))
            await lab.RunCliAsync("user", "del", name);
        Assert.Equal(new[] { "*", NtfyLab.AdminName, NtfyLab.ManagedName, NtfyLab.UserName }.Order(), (await ListUsersAsync()).Order());
        foreach (var (source, topic) in Topics)
            Assert.Equal("401/40101", (await PublishAsAsync(source, topic, "denied")).Result);
        await lab.SaveReportAsync("publishers-rotation.jsonl");
    }

    [Fact]
    public async Task 外洩的Token能自行再建Token因此必須核對清單()
    {
        var leaked = tokens["grafana-test"];
        var minted = (string)(await SendAsync(lab.WithToken(leaked), "POST", "/v1/account/token", new { label = "minted" })).Body!["token"]!;

        await lab.RunCliAsync("token", "remove", "grafana-test", leaked);

        Assert.Equal("401/40101", (await PublishAsync(lab.WithToken(leaked), "lab-alerts")).Result);
        Assert.Equal("200", (await PublishAsync(lab.WithToken(minted), "lab-alerts")).Result);
        // 新 Token 沿用帳號的規則，不會因此取得更多權限。
        Assert.Equal("403/40301", (await PublishAsync(lab.WithToken(minted), Protected)).Result);
        Assert.True((await lab.RunCliAsync("token", "list", "grafana-test")).Contains(minted), "清單應列出自行建立的 Token。");

        await lab.RunCliAsync("token", "remove", "grafana-test", minted);
        Assert.Equal("401/40101", (await PublishAsync(lab.WithToken(minted), "lab-alerts")).Result);
        await lab.SaveReportAsync("publishers-leaked.jsonl");
    }

    [Fact]
    public async Task 只支援Basic的來源以空白帳號搭配Token發布()
    {
        Assert.Equal("200", (await PublishAsync(lab.Login("", tokens["nas-test"]), "lab-nas")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Login("", tokens["nas-test"]), Protected)).Result);
        Assert.Equal("401/40101", (await PublishAsync(lab.Login("nas-test", tokens["nas-test"]), "lab-nas")).Result);
        await lab.SaveReportAsync("publishers-basic.jsonl");
    }

    [Fact]
    public async Task 已撤銷的憑證持續重試會暫時擋住同一位址的其他來源()
    {
        // 上游固定每個位址可失敗 30 次，沒有設定可調整，因此替換憑證時必須先停用舊憑證再撤銷。
        await lab.RunCliAsync("token", "remove", "grafana-test", tokens["grafana-test"]);

        for (var i = 0; i < 20; i++)
            Assert.Equal("401/40101", (await PublishAsAsync("grafana-test", "lab-alerts", "denied")).Result);
        Assert.Equal("200", (await PublishAsAsync("home-test", "lab-home", "allowed")).Result);
        for (var i = 0; i < 20; i++)
            await PublishAsAsync("grafana-test", "lab-alerts", "denied");

        Assert.Equal("429/42909", (await PublishAsAsync("home-test", "lab-home", "blocked")).Result);
        await lab.SaveReportAsync("publishers-lockout.jsonl");
    }

    /// <summary>以各來源實際會送出的格式發布。格式依各產品文件整理，不代表已用真正的產品測試。</summary>
    private Task<LabResponse> PublishAsAsync(string source, string topic, string message)
    {
        var client = lab.WithToken(tokens[source]);
        return source switch
        {
            "grafana-test" => SendAsync(client, "POST", $"/{topic}?template=grafana", new { status = "firing", title = "[FIRING:1] lab", message }),
            "nas-test" => SendAsync(client, "POST", "/", new { topic, title = "NAS", message }),
            "ups-test" => SendAsync(client, "POST", $"/{topic}", new StringContent(message)),
            _ => PublishAsync(client, topic, message),
        };
    }

    /// <summary>確認指定身分讀不到 Topic。</summary>
    private static async Task AssertReadDeniedAsync(string who, HttpClient client, string topic) =>
        Assert.Equal($"{who} 讀取 {topic} 403/40301", $"{who} 讀取 {topic} {(await SendAsync(client, "GET", $"/{topic}/json?poll=1")).Result}");

    /// <summary>讀出 Topic 目前保留的訊息內容。</summary>
    private static async Task<string[]> ReadAsync(HttpClient client, string topic) =>
        [.. (await SendAsync(client, "GET", $"/{topic}/json?poll=1&since=all")).Body!.AsArray().Select(m => (string)m!["message"]!)];

    /// <summary>列出目前所有帳號名稱。</summary>
    private async Task<IEnumerable<string>> ListUsersAsync() =>
        (await SendAsync(lab.Admin, "GET", "/v1/users")).Body!.AsArray().Select(u => (string)u!["username"]!);

    /// <summary>產生不重複的測試碼。</summary>
    private static string NewCode() => $"code-{Guid.NewGuid():N}";
}
