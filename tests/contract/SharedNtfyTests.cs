using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>以假資料演練把 ntfy 從 NextCueX 專案搬到獨立專案。每項測試都從全新的舊部署開始。</summary>
[Trait("Category", "Lab")]
public sealed class SharedNtfyTests : IAsyncLifetime
{
    private MigrationLab lab = null!;

    /// <summary>建立舊部署，並留下一則切換前的訊息。</summary>
    public async Task InitializeAsync()
    {
        lab = await MigrationLab.StartAsync();
        await lab.PublishFromAppAsync("before");
    }

    /// <summary>刪除整個演練環境。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 獨立專案沿用舊設定且預設只綁回環()
    {
        var old = JsonNode.Parse(await lab.OldAsync("config", "--format", "json"))!["services"]!["ntfy"]!;
        var config = JsonNode.Parse(await lab.RenderDefaultsAsync())!;
        var service = config["services"]!["ntfy"]!;

        Assert.True(JsonNode.DeepEquals(old["environment"], service["environment"]), "服務設定與舊部署不同。");
        foreach (var name in (string[])["command", "read_only", "cap_drop", "security_opt", "healthcheck", "restart"])
            Assert.True(JsonNode.DeepEquals(old[name], service[name]), name);
        var port = Assert.Single(service["ports"]!.AsArray())!;
        Assert.Equal(("127.0.0.1", "5183"), ((string?)port["host_ip"], (string?)port["published"]));
        Assert.True((bool)config["networks"]!["notify"]!["internal"]!);
        Assert.Null(config["volumes"]!["data"]!["external"]);
    }

    [Fact]
    public async Task 停止NextCueX後共用ntfy仍以原網址服務()
    {
        await SwitchAsync();
        await lab.OldSharedAsync("up", "-d", "app");
        await lab.PublishFromAppAsync("after");
        Assert.Equal(["before", "after"], await ReadAsync());

        await lab.OldSharedAsync("down", "--timeout", "5");

        var health = await SendAsync(lab.Anonymous, "GET", "/v1/health");
        Assert.Equal("200", health.Result);
        Assert.True((bool)health.Body!["healthy"]!);
        Assert.Equal("403/40301", (await SendAsync(lab.Anonymous, "GET", "/todo/json?poll=1")).Result);
        var published = await PublishAsync(lab.Publisher, "todo", "direct");
        Assert.Equal("200", published.Result);
        Assert.Equal(TimeSpan.FromHours(72).TotalSeconds, (long)published.Body!["expires"]! - (long)published.Body["time"]!);
        Assert.Equal(["before", "after", "direct"], await ReadAsync());
        await lab.SaveReportAsync("independent");
    }

    [Fact]
    public async Task 切換後保留帳號規則Token與未過期訊息()
    {
        var access = await lab.DescribeAccessAsync(lab.OldAsync);
        await lab.CollectLogsAsync();
        await lab.OldAsync("stop");
        var original = await lab.FingerprintAsync(lab.OldVolume);
        Assert.Contains("./user.db", original);
        Assert.Contains("./cache.db", original);

        await lab.BackupAsync();
        await lab.RestoreAsync();
        Assert.Equal(original, await lab.FingerprintAsync(lab.NewVolume));
        await lab.NewAsync("up", "-d", "--wait", "--wait-timeout", "60");

        Assert.True(access == await lab.DescribeAccessAsync(lab.NewAsync), "帳號、規則或 Token 與切換前不同。");
        await AssertDeliveryAsync("before");
        Assert.Equal("200", (await PublishAsync(lab.Extra, "lab-alerts")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Extra, "todo")).Result);
        Assert.Equal("200", (await SendAsync(lab.Anonymous, "GET", "/lab-public/json?poll=1")).Result);
        Assert.Equal(original, await lab.FingerprintAsync(lab.OldVolume));
        // 新卷已有資料後不得再次還原，否則會蓋掉切換後的訊息。
        await Assert.ThrowsAsync<InvalidOperationException>(lab.RestoreAsync);
        await lab.SaveReportAsync("preserved");
    }

    [Fact]
    public async Task 發布埠填錯時切回舊實例仍可收發()
    {
        await lab.OldAsync("stop");
        var original = await lab.FingerprintAsync(lab.OldVolume);
        await lab.BackupAsync();
        await lab.RestoreAsync();
        await lab.StartNewOnWrongPortAsync();
        // 容器本身健康，但原網址連不上，因此不能只看容器狀態就恢復流量。
        await Assert.ThrowsAsync<HttpRequestException>(() => SendAsync(lab.Phone, "GET", "/v1/health"));

        await RollBackAsync(original);
        await lab.SaveReportAsync("wrong-port");
    }

    [Fact]
    public async Task 漏掉還原步驟時切回舊實例仍可收發()
    {
        await lab.OldAsync("stop");
        var original = await lab.FingerprintAsync(lab.OldVolume);
        await lab.NewAsync("up", "-d", "--wait", "--wait-timeout", "60");
        // 健康檢查通過，但原憑證無效，因此驗收必須實際收發。
        Assert.Equal("200", (await SendAsync(lab.Anonymous, "GET", "/v1/health")).Result);
        Assert.Equal("401/40101", (await PublishAsync(lab.Publisher, "todo")).Result);

        await RollBackAsync(original);
        await lab.SaveReportAsync("not-restored");
    }

    [Fact]
    public async Task 恢復流量後才回復時可列出只存在新實例的訊息()
    {
        await SwitchAsync();
        await PublishAsync(lab.Publisher, "todo", "only-in-new");
        var switched = await ReadAsync();

        await lab.NewAsync("stop");
        await lab.OldAsync("up", "-d", "--wait", "--wait-timeout", "60");

        Assert.Equal(["only-in-new"], switched.Except(await ReadAsync()));
        // 停用的新卷保留原樣，差異訊息仍可事後查閱。
        Assert.Contains("./cache.db", await lab.FingerprintAsync(lab.NewVolume));
        await lab.SaveReportAsync("late-rollback");
    }

    /// <summary>正常切換：停舊、備份、還原、啟動新專案。</summary>
    private async Task SwitchAsync()
    {
        await lab.CollectLogsAsync();
        await lab.OldAsync("stop");
        await lab.BackupAsync();
        await lab.RestoreAsync();
        await lab.NewAsync("up", "-d", "--wait", "--wait-timeout", "60");
    }

    /// <summary>停新啟舊，確認舊卷在演練期間未被改動，且原憑證與訊息都在。</summary>
    private async Task RollBackAsync(string original)
    {
        await lab.NewAsync("stop");
        Assert.Equal(original, await lab.FingerprintAsync(lab.OldVolume));
        await lab.OldAsync("up", "-d", "--wait", "--wait-timeout", "60");
        await AssertDeliveryAsync("before");
        await lab.PublishFromAppAsync("after-rollback");
        Assert.Contains("after-rollback", await ReadAsync());
    }

    /// <summary>收發驗收：發送端只能寫、手機只能讀，且手機讀得到切換前後的訊息。</summary>
    private async Task AssertDeliveryAsync(params string[] existing)
    {
        Assert.Equal("200", (await PublishAsync(lab.Publisher, "todo", "acceptance")).Result);
        Assert.Equal((string[])[.. existing, "acceptance"], await ReadAsync());
        Assert.Equal("403/40301", (await SendAsync(lab.Publisher, "GET", "/todo/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Phone, "todo")).Result);
        Assert.Equal("403/40301", (await SendAsync(lab.Anonymous, "GET", "/todo/json?poll=1")).Result);
    }

    /// <summary>以手機帳號讀取快取中的全部訊息。</summary>
    private async Task<string[]> ReadAsync() =>
        [.. (await SendAsync(lab.Phone, "GET", "/todo/json?poll=1&since=all")).Body!.AsArray().Select(m => (string)m!["message"]!)];
}
