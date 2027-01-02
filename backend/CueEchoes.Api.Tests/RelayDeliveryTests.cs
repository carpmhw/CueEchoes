using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using CueEchoes.Api.Identity;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

/// <summary>每個事件先留下待處理紀錄，再送出一次；沒有確認可以送時一律不發布。</summary>
public sealed class RelayDeliveryTests : IAsyncLifetime
{
    private RelayLab lab = null!;

    /// <summary>由各測試調整設定後再啟動。</summary>
    public async Task InitializeAsync() => lab = await RelayLab.CreateAsync();

    /// <summary>停止後台與替身。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 首次啟用預設暫停且重啟後沿用()
    {
        await lab.StartAsync(resumed: false);
        await AssertUnavailableAsync();

        // 測試通知的開關與轉送無關。
        lab.Admin.Settings["Writes:SendTest"] = "true";
        await lab.StartAsync(resumed: false);
        await AssertUnavailableAsync();

        lab.Admin.Settings["Writes:SendTest"] = "false";
        await lab.StartAsync();
        Assert.Equal(200, (await lab.PostAsync()).Status);
        await lab.StartAsync(resumed: false);
        Assert.Equal(200, (await lab.PostAsync()).Status);
    }

    [Theory]
    [InlineData("true")]
    [InlineData("false")]
    public async Task 唯讀啟動後必須重新確認(string enabled)
    {
        await lab.StartAsync();
        Assert.Equal(200, (await lab.PostAsync()).Status);

        // 還原備份時以唯讀啟動，不論當時有沒有開啟轉送，解除後都不能自動恢復。
        lab.Admin.Settings["Writes:ReadOnly"] = "true";
        lab.Admin.Settings["Relay:Enabled"] = enabled;
        Assert.Null(await lab.Admin.StartAsync());
        if (enabled == "true")
            await AssertUnavailableAsync(1);
        lab.Admin.Settings.Remove("Writes:ReadOnly");
        lab.Admin.Settings["Relay:Enabled"] = "true";
        await lab.StartAsync(resumed: false);

        await AssertUnavailableAsync(1);
    }

    [Fact]
    public async Task 唯讀時即使已恢復也不發布()
    {
        lab.Admin.Settings["Writes:ReadOnly"] = "true";
        await lab.StartAsync();

        await AssertUnavailableAsync();
    }

    [Theory]
    [InlineData("狀態")]
    [InlineData("紀錄")]
    [InlineData("鎖定")]
    [InlineData("Token")]
    [InlineData("管理Token")]
    [InlineData("Secret")]
    public async Task 狀態紀錄或憑證無法使用時不發布(string problem)
    {
        await lab.StartAsync();
        using var held = problem == "鎖定" ? lab.Admin.LockDatabase() : null;
        if (problem == "狀態")
            lab.Admin.ExecuteSql("DROP TABLE RelayStates");
        else if (problem == "紀錄")
            lab.Admin.ExecuteSql("CREATE TRIGGER refuse BEFORE INSERT ON RelayDeliveries BEGIN SELECT RAISE(ABORT, 'refused'); END");
        else if (problem == "Token")
            File.Delete(lab.Admin.Settings["Relay:Cloudflare:PublisherTokenFile"]);
        else if (problem == "管理Token")
            File.WriteAllText(lab.Admin.Settings["Relay:Cloudflare:PublisherTokenFile"], "tk_admin000000000000000000000000x");
        else if (problem == "Secret")
            File.Delete(lab.Admin.Settings["Relay:Cloudflare:SecretFile"]);

        await AssertUnavailableAsync();
        // 只有無法核對 Secret 時才一律回 503，其餘情況沒有通過驗證的人看不出內部狀態。
        Assert.Equal(problem == "Secret" ? 503 : 403, (await lab.SendAsync("POST", RelayLab.Path, "cf-webhook-auth: wrong\r\n")).Status);
    }

    [Theory]
    [InlineData("Ntfy:TokenFile")]
    [InlineData("TestNotifications:PublisherTokenFile")]
    [InlineData("TestNotifications:SubscriberTokenFile")]
    public async Task 執行中輪替成管理或測試憑證時不發布(string other)
    {
        var shared = "tk_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 29);
        lab.Admin.Settings[other] = lab.Admin.WriteSecret("other-token", shared);
        await lab.StartAsync();
        Assert.Equal(200, (await lab.PostAsync()).Status);

        lab.Admin.WriteSecret("relay-token", shared);
        await AssertUnavailableAsync(1);
        var response = await lab.PostAsync();
        foreach (var secret in new[] { shared, lab.Token, lab.Secret })
        {
            Assert.DoesNotContain(secret, response.Headers + response.Body);
            Assert.DoesNotContain(secret, lab.Admin.Log.Text);
        }

        // 換回專用憑證後不必重新啟動。
        lab.Admin.WriteSecret("relay-token", lab.Token);
        Assert.Equal(200, (await lab.PostAsync()).Status);
        Assert.Equal(2, lab.Published);
    }

    [Fact]
    public async Task 升級既有資料不影響管理員且預設暫停()
    {
        Assert.Null(await lab.Admin.StartAsync());
        await using (var db = await lab.Admin.Services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync())
        {
            var previous = db.Database.GetMigrations().TakeWhile(name => !name.EndsWith("_AddRelay")).Last();
            await db.GetService<IMigrator>().MigrateAsync(previous);
        }
        Assert.Equal(0L, lab.Admin.Scalar("SELECT count(*) FROM sqlite_master WHERE name LIKE 'Relay%'"));
        var user = lab.Admin.Scalar("SELECT PasswordHash FROM AspNetUsers");

        await lab.StartAsync(resumed: false);

        Assert.Equal(user, lab.Admin.Scalar("SELECT PasswordHash FROM AspNetUsers"));
        await AssertUnavailableAsync();
        await lab.Admin.SignInAsync();
    }

    [Fact]
    public async Task 送出前已有待處理紀錄且接受後寫回()
    {
        string? during = null;
        lab.Ntfy.Respond = context =>
        {
            during = lab.ReadDeliveries().Single().Outcome;
            return RelayLab.AcceptAsync(context);
        };
        await lab.StartAsync();

        var response = await lab.PostAsync();

        Assert.Equal(200, response.Status);
        Assert.Equal("Pending", during);
        var delivery = Assert.Single(lab.ReadDeliveries());
        Assert.Equal(("Accepted", 200L, "abcDEF123456"), (delivery.Outcome, delivery.Status, delivery.MessageId));
        Assert.Equal(delivery.TrackingId, (string?)JsonNode.Parse(response.Body)!["trackingId"]);
        Assert.Matches("^[0-9A-F]{12}$", delivery.TrackingId);
    }

    [Theory]
    [InlineData(400, """{"code":40047,"error":"zqmarker"}""", "Rejected")]
    [InlineData(401, """{"code":40101,"error":"zqmarker"}""", "Rejected")]
    [InlineData(403, """{"code":40301,"error":"zqmarker"}""", "Rejected")]
    [InlineData(413, """{"code":41301,"error":"zqmarker"}""", "Rejected")]
    [InlineData(429, """{"code":42901,"error":"zqmarker"}""", "Rejected")]
    [InlineData(302, "", "Rejected")]
    [InlineData(307, "", "Rejected")]
    [InlineData(500, "zqmarker", "Unknown")]
    [InlineData(502, "<html>zqmarker</html>", "Unknown")]
    [InlineData(200, "zqmarker", "Unknown")]
    [InlineData(200, "[]", "Unknown")]
    [InlineData(200, """{"event":"message","topic":"cloudflare"}""", "Unknown")]
    [InlineData(200, """{"id":"","event":"message","topic":"cloudflare"}""", "Unknown")]
    [InlineData(200, """{"id":5,"event":"message","topic":"cloudflare"}""", "Unknown")]
    [InlineData(200, """{"id":"zqmarker <b>","event":"message","topic":"cloudflare"}""", "Unknown")]
    [InlineData(200, """{"id":"abc","event":"message","topic":"other"}""", "Unknown")]
    [InlineData(200, """{"id":"abc","event":"open","topic":"cloudflare"}""", "Unknown")]
    public async Task 只有可信的接受才算成功(int status, string body, string expected)
    {
        lab.Ntfy.Respond = context =>
        {
            context.Response.StatusCode = status;
            context.Response.Headers.Location = $"{lab.Ntfy.Url}/other";
            return context.Response.WriteAsync(body);
        };
        await lab.StartAsync();

        var response = await lab.PostAsync();

        Assert.Equal(502, response.Status);
        var delivery = Assert.Single(lab.ReadDeliveries());
        Assert.Equal((expected, (long?)status, null), (delivery.Outcome, delivery.Status, delivery.MessageId));
        Assert.Single(lab.Ntfy.Requests);
        // 對外只有固定代碼與追蹤碼。
        Assert.Equal(["code", "trackingId"], JsonNode.Parse(response.Body)!.AsObject().Select(field => field.Key));
        Assert.DoesNotContain("zqmarker", response.Body + lab.Admin.Log.Text + lab.Admin.ReadDatabase());
    }

    [Theory]
    [InlineData("斷線", 502)]
    [InlineData("離線", 502)]
    [InlineData("逾時", 504)]
    public async Task 沒有收到回應時結果未知且不重送(string problem, int expected)
    {
        lab.Admin.Settings["Relay:TimeoutSeconds"] = "1";
        lab.Ntfy.Respond = async context =>
        {
            if (problem == "逾時")
                await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted).ContinueWith(_ => { });
            context.Abort();
        };
        await lab.StartAsync();
        if (problem == "離線")
            await lab.Ntfy.DisposeAsync();

        var response = await lab.PostAsync();

        Assert.Equal(expected, response.Status);
        Assert.Equal(("Unknown", null), (lab.ReadDeliveries().Single().Outcome, lab.ReadDeliveries().Single().Status));
        Assert.DoesNotContain("127.0.0.1", response.Body);
        await Task.Delay(300);
        Assert.Equal(problem == "離線" ? 0 : 1, lab.Published);
    }

    [Fact]
    public async Task 結果寫不回去時仍回報接受並留下待核對()
    {
        lab.Ntfy.Respond = context =>
        {
            lab.Admin.ExecuteSql("CREATE TRIGGER refuse BEFORE UPDATE ON RelayDeliveries BEGIN SELECT RAISE(ABORT, 'refused'); END");
            return RelayLab.AcceptAsync(context);
        };
        await lab.StartAsync();

        var response = await lab.PostAsync();

        Assert.Equal(200, response.Status);
        var delivery = Assert.Single(lab.ReadDeliveries());
        Assert.Equal("Pending", delivery.Outcome);
        Assert.Contains(delivery.TrackingId, response.Body);
        Assert.Contains($"轉送 {delivery.TrackingId} 的結果沒有存入", lab.Admin.Log.Text);
        Assert.Equal(1, lab.Published);
    }

    [Fact]
    public async Task 相同內容各自處理()
    {
        await lab.StartAsync();

        await lab.PostAsync();
        await lab.PostAsync();

        Assert.Equal(2, lab.Published);
        Assert.Equal(2, lab.ReadDeliveries().DistinctBy(delivery => delivery.TrackingId).Count());
    }

    [Fact]
    public async Task 來源中途離開時仍完成並寫回結果()
    {
        var release = new TaskCompletionSource();
        lab.Ntfy.Respond = async context =>
        {
            await release.Task;
            await RelayLab.AcceptAsync(context);
        };
        await lab.StartAsync();
        using (var client = new TcpClient("127.0.0.1", lab.Port))
        {
            await client.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST {RelayLab.Path} HTTP/1.1\r\nHost: x\r\ncf-webhook-auth: {lab.Secret}\r\nContent-Type: application/json\r\nContent-Length: {RelayLab.Minimal.Length}\r\n\r\n{RelayLab.Minimal}"));
            while (lab.Published == 0)
                await Task.Delay(10);
        }
        await Task.Delay(200);
        release.SetResult();

        for (var i = 0; i < 100 && lab.ReadDeliveries().Single().Outcome == "Pending"; i++)
            await Task.Delay(50);
        Assert.Equal("Accepted", lab.ReadDeliveries().Single().Outcome);
    }

    [Fact]
    public async Task 日誌與資料庫沒有事件內容及憑證()
    {
        await lab.StartAsync();
        await lab.PostAsync("""{"text":"zqmarker-text","policy_name":"zqmarker-policy","data":"zqmarker-data"}""", "X-Extra: zqmarker-header\r\n");
        await lab.PostAsync("""{"text":"zqmarker-text""");
        await lab.SendAsync("POST", RelayLab.Path + "?zqmarker-query=1", $"cf-webhook-auth: {lab.Secret}\r\n");
        await lab.SendAsync("POST", RelayLab.Path, "cf-webhook-auth: zqmarker-wrong\r\n");
        await RawResponse.SendAsync(lab.Port, $"POST {RelayLab.Path} HTTP/1.1\r\nHost: x\r\ncf-webhook-auth: {lab.Secret}\0\r\n\r\n", []);
        lab.Ntfy.Respond = context => { context.Abort(); return Task.CompletedTask; };
        await lab.PostAsync("""{"text":"zqmarker-text"}""");

        var stored = lab.Admin.Log.Text + lab.Admin.ReadDatabase();
        foreach (var secret in new[] { "zqmarker", lab.Secret, lab.Token })
            Assert.DoesNotContain(secret, stored);
    }

    /// <summary>通過驗證但不能送：回 503，沒有增加發布次數。</summary>
    private async Task AssertUnavailableAsync(int published = 0)
    {
        var response = await lab.PostAsync();
        Assert.Equal(503, response.Status);
        Assert.Equal(published, lab.Published);
        Assert.DoesNotContain("Relay", response.Body);
    }
}
