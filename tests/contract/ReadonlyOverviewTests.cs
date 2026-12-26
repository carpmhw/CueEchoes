using System.Net;
using CueEchoes.Api.Ntfy;
using CueEchoes.ContractTests.Lab;
using Microsoft.Extensions.Configuration;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>以後台真正使用的用戶端連到隔離的 ntfy，確認假端點的測試沒有偏離實際行為。</summary>
[Trait("Category", "Lab")]
public sealed class ReadonlyOverviewTests : IAsyncLifetime
{
    private readonly string tokenFile = Path.GetTempFileName();
    private NtfyLab lab = null!;

    /// <summary>建立管理 Token、萬用規則與匿名規則。</summary>
    public async Task InitializeAsync()
    {
        lab = await NtfyLab.StartAsync();
        File.WriteAllText(tokenFile, await lab.AddTokenByCliAsync(NtfyLab.AdminName, "cueechoes"));
        await lab.RunCliAsync("access", NtfyLab.UserName, "nas_*", "write-only");
        await lab.RunCliAsync("access", "everyone", "up*", "write-only");
    }

    /// <summary>刪除隔離環境與 Token 檔。</summary>
    public async Task DisposeAsync()
    {
        File.Delete(tokenFile);
        await lab.DisposeAsync();
    }

    [Fact]
    public async Task 管理Token可取得完整的唯讀資料()
    {
        using var client = Connect();
        using var observer = new NtfyObserver(client, CapabilityManifest.Load(), TimeProvider.System);

        var now = await observer.ObserveAsync();

        Assert.All([now.Health.State, now.Version.State, now.Users.State, now.Access.State], state => Assert.Equal(ReadState.Ok, state));
        Assert.Equal(
            [(NtfyLab.AdminName, "admin", false), (NtfyLab.ManagedName, "user", true), (NtfyLab.UserName, "user", false)],
            now.Users.LastValue!.OrderBy(u => u.Username, StringComparer.Ordinal).Select(u => (u.Username, u.Role, u.Provisioned)));
        Assert.Equal("deny-all", now.Access.LastValue!.DefaultAccess);
        Assert.Equal(
            [
                new("*", "up*", "write-only", false),
                new(NtfyLab.ManagedName, NtfyLab.ManagedTopic, "read-write", true),
                new(NtfyLab.UserName, "nas_*", "write-only", false),
            ],
            now.Access.LastValue.Rules.OrderBy(r => r.Username, StringComparer.Ordinal));
        Assert.True(now.Capabilities.Single(c => c.Id == "acl.set").Enabled);
        await lab.SaveReportAsync("overview.jsonl");
    }

    [Fact]
    public async Task 權限不足的Token反覆重新整理也不會封鎖同一位址的其他服務()
    {
        var publisher = lab.WithToken(await lab.AddTokenByCliAsync(NtfyLab.UserName, "publisher"));
        File.WriteAllText(tokenFile, "tk_" + new string('a', 29));
        using var client = Connect();

        for (var i = 0; i < 40; i++)
            Assert.Equal((int)HttpStatusCode.Unauthorized, (await client.GetUsersAsync()).Status);

        Assert.Equal("200", (await PublishAsync(publisher, "nas_disk")).Result);
    }

    /// <summary>建立只通往當次實例的後台用戶端。</summary>
    private NtfyAdminClient Connect() => new(new ConfigurationBuilder().AddInMemoryCollection(
        new Dictionary<string, string?> { ["Ntfy:Url"] = lab.Origin.ToString(), ["Ntfy:TokenFile"] = tokenFile }).Build(), TimeProvider.System);
}
