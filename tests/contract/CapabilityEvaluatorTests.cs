using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Compatibility;
using CueEchoes.ContractTests.Lab;

namespace CueEchoes.ContractTests;

/// <summary>以異常樣本確認能力只會縮減到仍可證明安全的範圍，且每項停用都有原因。</summary>
public sealed class CapabilityEvaluatorTests
{
    private static readonly CapabilityManifest Manifest = CapabilityManifest.Load();

    [Theory]
    [InlineData("deploy/compose.lab.yaml")]
    [InlineData("deploy/compose.ntfy.yaml")]
    [InlineData("tests/contract/migration/nextcuex.compose.yaml")]
    public void 所有ntfy容器都使用清單記錄的映像(string path)
    {
        var compose = File.ReadAllText(Path.Combine(LabBase.Root, path));

        Assert.Contains($"image: {Manifest.Baseline.Image}@{Manifest.Baseline.Digest}\n", compose);
    }

    [Fact]
    public void 基準版本且探測全部通過時開放所有實測支援的操作()
    {
        var result = Evaluate(Healthy());

        Assert.Equal(["tokens.others.change-expiry", "users.role"], result.Values.Where(c => !c.Enabled).Select(c => c.Id).Order());
        Assert.All(result.Values.Where(c => !c.Enabled), c => Assert.StartsWith("cli-", c.Manual));
    }

    [Fact]
    public void 只有個人Token可用時跨帳號操作各自停用()
    {
        var probes = Healthy();
        probes["tokens.others.list"] = Probe(404, """{"code":40401,"http":404,"error":"page not found"}""");

        var result = Evaluate(probes);

        string[] others = ["tokens.others.list", "tokens.others.create", "tokens.others.create-expiring", "tokens.others.change-expiry", "tokens.others.revoke"];
        Assert.All(others, id => AssertDisabled(result[id]));
        Assert.All(Manifest.Operations.Where(o => o.Id.StartsWith("tokens.self.")), o => Assert.True(result[o.Id].Enabled));
        Assert.True(result["users.create"].Enabled);
    }

    [Theory]
    [InlineData(200, """{"version":"2.40.0","commit":"abc","date":""}""")]
    [InlineData(200, """{"version":"","commit":"","date":""}""")]
    [InlineData(200, """{"release":"2.39.0"}""")]
    [InlineData(200, """{"version":"2.39.0","commit":"fffffff","date":""}""")]
    [InlineData(200, """{"version":"2.39.0","commit":"","date":""}""")]
    [InlineData(200, null)]
    [InlineData(401, """{"code":40101,"http":401,"error":"unauthorized"}""")]
    [InlineData(null, null)]
    public void 版本未知或未驗證時停用所有寫入但保留通過探測的讀取(int? status, string? body)
    {
        var probes = Healthy();
        probes["version.read"] = Probe(status, body);

        var result = Evaluate(probes);

        Assert.All(Manifest.Operations.Where(o => o.Kind == OperationKind.Write), o => AssertDisabled(result[o.Id]));
        Assert.True(result["health.read"].Enabled);
        Assert.True(result["users.list"].Enabled);
        Assert.True(result["acl.list"].Enabled);
    }

    [Theory]
    [InlineData("""[{"name":"lab","role":"user"},{"username":"*","role":"anonymous","default_access":"deny-all"}]""", "username")]
    [InlineData("""[{"username":"lab","role":1},{"username":"*","role":"anonymous","default_access":"deny-all"}]""", "role")]
    public void 帳號結構變動只停用帳號操作(string body, string field)
    {
        var probes = Healthy();
        probes["users.list"] = probes["acl.list"] = Probe(200, body);

        var result = Evaluate(probes);

        AssertDisabled(result["users.create"]);
        AssertDisabled(result["users.delete"]);
        Assert.Contains(field, result["users.list"].Reason);
        Assert.True(result["acl.set"].Enabled);
        Assert.True(result["tokens.others.create"].Enabled);
        Assert.True(result["message.publish"].Enabled);
    }

    [Theory]
    [InlineData("""[{"username":"lab","role":"user","grants":[{"pattern":"a","permission":"read-only"}]},{"username":"*","role":"anonymous","default_access":"deny-all"}]""")]
    [InlineData("""[{"username":"lab","role":"user","grants":{}},{"username":"*","role":"anonymous","default_access":"deny-all"}]""")]
    [InlineData("""[{"username":"lab","role":"user"},{"username":"*","role":"anonymous"}]""")]
    public void 權限規則結構變動只停用權限操作(string body)
    {
        var probes = Healthy();
        probes["users.list"] = probes["acl.list"] = Probe(200, body);

        var result = Evaluate(probes);

        AssertDisabled(result["acl.list"]);
        AssertDisabled(result["acl.set"]);
        AssertDisabled(result["acl.remove"]);
        Assert.True(result["users.create"].Enabled);
    }

    [Theory]
    [InlineData("""{"users":[]}""")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData(null)]
    public void 帳號清單為空或不是陣列時不視為有效結果(string? body)
    {
        var probes = Healthy();
        probes["users.list"] = Probe(200, body);

        var result = Evaluate(probes);

        AssertDisabled(result["users.list"]);
        AssertDisabled(result["users.create"]);
    }

    [Fact]
    public void 缺少授權停用受影響操作並與其他失敗分開說明()
    {
        var probes = Healthy();
        probes["users.list"] = Probe(401, """{"code":40101}""");
        probes["tokens.others.list"] = Probe(403, """{"code":40302}""");
        probes["acl.list"] = Probe(500, """{"code":50001}""");
        probes["message.subscribe"] = Probe(null, null);

        var result = Evaluate(probes);

        AssertDisabled(result["users.create"]);
        AssertDisabled(result["tokens.others.create"]);
        AssertDisabled(result["acl.set"]);
        Assert.Contains("授權", result["users.create"].Reason);
        Assert.Contains("授權", result["tokens.others.create"].Reason);
        Assert.Contains("500", result["acl.set"].Reason);
        Assert.Contains("無法連線", result["message.subscribe"].Reason);
        Assert.True(result["health.read"].Enabled);
        Assert.True(result["message.publish"].Enabled);
    }

    [Fact]
    public void 沒有探測結果的項目保持停用()
    {
        var result = Evaluate([]);

        Assert.All(result.Values, AssertDisabled);
    }

    [Fact]
    public void 清單標示未驗證的操作即使探測通過也不開放()
    {
        var manifest = Manifest with
        {
            Operations = [.. Manifest.Operations.Select(o => o.Id == "users.create" ? o with { Status = OperationStatus.Unverified } : o)],
        };

        var result = CapabilityEvaluator.Evaluate(manifest, Healthy()).ToDictionary(c => c.Id);

        AssertDisabled(result["users.create"]);
        Assert.True(result["users.delete"].Enabled);
    }

    [Fact]
    public void 後台可用的內容只有文件錨點且不啟動程序()
    {
        // 清單會交給後台與前端，只能指向文件，不能夾帶可執行的指令。
        Assert.All(Manifest.Operations.Where(o => o.Manual is not null), o => Assert.Matches(@"^cli-[\p{L}-]+$", o.Manual));

        // backend 於 P3 建立後自動納入檢查；測試環境本身的 docker 呼叫集中在 Lab。
        var sources = new[] { "tests/contract/Compatibility", "backend" }
            .Select(d => Path.Combine(LabBase.Root, d)).Where(Directory.Exists)
            .SelectMany(d => Directory.EnumerateFiles(d, "*.cs", SearchOption.AllDirectories));
        Assert.All(sources, path => Assert.DoesNotMatch(@"System\.Diagnostics\.Process|ProcessStartInfo|Process\.Start|docker\.sock", File.ReadAllText(path)));
    }

    /// <summary>停用的項目必須附上原因，畫面才能說明為何不能操作。</summary>
    private static void AssertDisabled(Capability capability)
    {
        Assert.False(capability.Enabled, capability.Id);
        Assert.False(string.IsNullOrWhiteSpace(capability.Reason), capability.Id);
    }

    /// <summary>以操作代號索引判定結果。</summary>
    private static Dictionary<string, Capability> Evaluate(Dictionary<string, ProbeResult> probes) =>
        CapabilityEvaluator.Evaluate(Manifest, probes).ToDictionary(c => c.Id);

    /// <summary>建立單一探測結果。</summary>
    private static ProbeResult Probe(int? status, string? body) => new(status, body is null ? null : JsonNode.Parse(body));

    /// <summary>基準版本在所有讀取項目都正常時的樣本，各測試再改壞其中一項。</summary>
    private static Dictionary<string, ProbeResult> Healthy()
    {
        var users = Probe(200, """
            [{"username":"lab","role":"user","grants":[{"topic":"lab-alerts","permission":"write-only"}]},
             {"username":"*","role":"anonymous","default_access":"deny-all"}]
            """);
        return new()
        {
            ["health.read"] = Probe(200, """{"healthy":true,"role":"active"}"""),
            ["version.read"] = Probe(200, """{"version":"2.39.0","commit":"052c966","date":""}"""),
            ["users.list"] = users,
            ["acl.list"] = users,
            ["tokens.others.list"] = Probe(200, "[]"),
            ["tokens.self.list"] = Probe(200, """{"username":"lab","role":"user"}"""),
            ["message.subscribe"] = Probe(200, "[]"),
        };
    }
}
