using System.Text.Json;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

public sealed class PermissionInspectorTests
{
    private sealed record Case(string Topic, string User, string[][] Rules, string Source, string Read, string Write, string[][]? Changes);

    [Fact]
    public async Task 不連線至外部目標() =>
        await Assert.ThrowsAsync<LabTargetException>(() => NtfyLab.StartAsync("https://example.invalid"));

    [Fact]
    public async Task 隔離實測共用案例與單一規則變更()
    {
        await using var lab = await NtfyLab.StartAsync();
        var file = Path.Combine(LabBase.Root, "tests/contract/permission-cases.json");
        foreach (var item in JsonSerializer.Deserialize<Case[]>(File.ReadAllText(file), JsonSerializerOptions.Web)!)
        {
            var client = item.User switch { "*" => lab.Anonymous, NtfyLab.AdminName => lab.Admin, _ => lab.User };
            foreach (var reverse in item.Source == "unknown" ? new[] { false, true } : new[] { false })
            {
                foreach (var rule in reverse ? item.Rules.Reverse() : item.Rules)
                    await SetAsync(lab, rule[0], rule[1], rule[2]);
                await CheckAsync(client, item.Topic, item.Read, item.Write);
                foreach (var change in item.Changes ?? [])
                {
                    await SetAsync(lab, item.User, item.Topic, change[0]);
                    await CheckAsync(client, item.Topic, change[1], change[2]);
                }
                foreach (var rule in item.Rules)
                    await SetAsync(lab, rule[0], rule[1], "remove");
            }
        }
        await lab.SaveReportAsync("permission-requests.jsonl");
    }

    // 只操作本次案例的指定規則，兩輪建立順序之間清除所有候選。
    private static async Task SetAsync(NtfyLab lab, string username, string topic, string permission)
    {
        var result = permission == "remove"
            ? await SendAsync(lab.Admin, "DELETE", "/v1/users/access", new { username, topic })
            : await SendAsync(lab.Admin, "PUT", "/v1/users/access", new { username, topic, permission });
        Assert.True(result.Result == "200", $"{username}/{topic}: {result.Result}");
    }

    // 平手案例不推定勝者，仍要確認實際回應符合其中一條候選，不能把服務錯誤當拒絕。
    private static async Task CheckAsync(HttpClient client, string topic, string read, string write)
    {
        var poll = (await SendAsync(client, "GET", $"/{topic}/json?poll=1")).Result;
        var publish = (await PublishAsync(client, topic)).Result;
        if (read == "unknown")
        {
            Assert.Contains(poll, new[] { "200", "403/40301" });
            Assert.Equal("403/40301", publish);
            return;
        }
        Assert.True(poll == (read == "allow" ? "200" : "403/40301"), $"{topic} 讀取：{poll}");
        Assert.True(publish == (write == "allow" ? "200" : "403/40301"), $"{topic} 發布：{publish}");
    }
}
