using System.Reflection;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CueEchoes.Api.Ntfy;
using CueEchoes.ContractTests.Lab;
using Xunit.Abstractions;
using Xunit.Sdk;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>整個類別共用一個實例；各測試使用自己的帳號與 Topic，彼此不影響。</summary>
public sealed class LabFixture : IAsyncLifetime
{
    public NtfyLab Lab { get; private set; } = null!;

    /// <summary>可用 CUEECHOES_LAB_URL 指定發布位址，仍受目標檢查限制。</summary>
    public async Task InitializeAsync() => Lab = await NtfyLab.StartAsync(Environment.GetEnvironmentVariable("CUEECHOES_LAB_URL"));

    /// <summary>刪除整個隔離環境。</summary>
    public async Task DisposeAsync() => await Lab.DisposeAsync();
}

/// <summary>把憑證外洩檢查排到最後，才能涵蓋其他測試留下的日誌與紀錄。</summary>
public sealed class ReportLastOrderer : ITestCaseOrderer
{
    /// <summary>其餘測試維持原順序。</summary>
    public IEnumerable<TTestCase> OrderTestCases<TTestCase>(IEnumerable<TTestCase> testCases) where TTestCase : ITestCase =>
        testCases.OrderBy(c => c.TestMethod.Method.Name == nameof(NtfyContractTests.日誌與報告不含明文憑證));
}

/// <summary>以真實容器逐項核對能力清單。每項先比對三種身分的回應，再確認操作真的生效。</summary>
[Trait("Category", "Lab")]
[TestCaseOrderer("CueEchoes.ContractTests.ReportLastOrderer", "CueEchoes.ContractTests")]
public sealed partial class NtfyContractTests(LabFixture fixture) : IClassFixture<LabFixture>
{
    private static readonly CapabilityManifest Manifest = CapabilityManifest.Load();
    private readonly NtfyLab lab = fixture.Lab;

    [Fact]
    public void 清單每項操作都有對應的契約測試()
    {
        var tested = typeof(NtfyContractTests).GetMethods()
            .SelectMany(m => m.GetCustomAttributesData())
            .Where(a => a.AttributeType == typeof(TraitAttribute) && (string)a.ConstructorArguments[0].Value! == "Operation")
            .Select(a => (string)a.ConstructorArguments[1].Value!);

        Assert.Equal(Manifest.Operations.Select(o => o.Id).Order(), tested.Order());
    }

    [Fact]
    public async Task 隔離環境停用註冊且預設拒絕()
    {
        Assert.Equal("400/40022", (await SendAsync(lab.Anonymous, "POST", "/v1/account", new { username = NewName(), password = lab.NewPassword() })).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Anonymous, NewName())).Result);
    }

    [Fact]
    [Trait("Operation", "health.read")]
    public async Task 健康狀態()
    {
        var body = await VerifyAsync("health.read");
        Assert.True((bool)body!["healthy"]!);
    }

    [Fact]
    [Trait("Operation", "version.read")]
    public async Task 版本與原始碼相符()
    {
        var body = await VerifyAsync("version.read");
        Assert.Equal(Manifest.Baseline.Version, (string?)body!["version"]);
        // 映像可能只嵌入短雜湊。
        Assert.StartsWith((string)body["commit"]!, Manifest.Baseline.Commit);
    }

    [Fact]
    [Trait("Operation", "users.list")]
    public async Task 帳號清單()
    {
        var users = (await VerifyAsync("users.list"))!.AsArray();

        Assert.Equal("admin", (string?)users.Single(u => (string?)u!["username"] == NtfyLab.AdminName)!["role"]);
        Assert.Equal("user", (string?)users.Single(u => (string?)u!["username"] == NtfyLab.UserName)!["role"]);
        Assert.Equal("anonymous", (string?)users.Single(u => (string?)u!["username"] == "*")!["role"]);
        Assert.True((bool)users.Single(u => (string?)u!["username"] == NtfyLab.ManagedName)!["provisioned"]!);
    }

    [Fact]
    [Trait("Operation", "users.create")]
    public async Task 建立一般帳號()
    {
        var (name, password) = (NewName(), lab.NewPassword());

        await VerifyAsync("users.create", new { username = name, password });

        Assert.Equal("user", (string?)(await SendAsync(lab.Login(name, password), "GET", "/v1/account")).Body!["role"]);
        Assert.Equal("409/40901", (await SendAsync(lab.Admin, "POST", "/v1/users", new { username = name, password })).Result);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "POST", "/v1/users", new { username = NewName(), password, role = "admin" })).Result);
    }

    [Fact]
    [Trait("Operation", "users.password")]
    public async Task 重設密碼後舊密碼失效但既有Token仍有效()
    {
        var (name, oldPassword) = await CreateUserAsync();
        var token = await CreateTokenAsync(name);
        var newPassword = lab.NewPassword();

        await VerifyAsync("users.password", new { username = name, password = newPassword });

        Assert.Equal("401/40101", (await SendAsync(lab.Login(name, oldPassword), "GET", "/v1/account")).Result);
        Assert.Equal("200", (await SendAsync(lab.Login(name, newPassword), "GET", "/v1/account")).Result);
        Assert.Equal("200", (await SendAsync(lab.WithToken(token), "GET", "/v1/account")).Result);
        Assert.Equal("409/40905", (await SendAsync(lab.Admin, "PUT", "/v1/users", new { username = NtfyLab.ManagedName, password = newPassword })).Result);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "PUT", "/v1/users", new { username = NtfyLab.AdminName, password = newPassword })).Result);
    }

    [Fact]
    public async Task 對不存在的帳號重設密碼會建立帳號()
    {
        var (name, password) = (NewName(), lab.NewPassword());

        Assert.Equal("200", (await SendAsync(lab.Admin, "PUT", "/v1/users", new { username = name, password })).Result);

        Assert.Equal("200", (await SendAsync(lab.Login(name, password), "GET", "/v1/account")).Result);
    }

    [Fact]
    [Trait("Operation", "users.role")]
    public async Task 網路API不可變更角色()
    {
        var (name, _) = await CreateUserAsync();

        await VerifyAsync("users.role", new { username = name, role = "admin" });

        Assert.Equal("user", (string?)(await FindUserAsync(name))!["role"]);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "PUT", "/v1/users", new { username = NtfyLab.AdminName, role = "user" })).Result);
    }

    [Fact]
    [Trait("Operation", "users.delete")]
    public async Task 刪除帳號後密碼與Token同時失效()
    {
        var (name, password) = await CreateUserAsync();
        var token = await CreateTokenAsync(name);

        await VerifyAsync("users.delete", new { username = name });

        Assert.Null(await FindUserAsync(name));
        Assert.Equal("401/40101", (await SendAsync(lab.Login(name, password), "GET", "/v1/account")).Result);
        Assert.Equal("401/40101", (await SendAsync(lab.WithToken(token), "GET", "/v1/account")).Result);
        Assert.Equal("400/40031", (await SendAsync(lab.Admin, "DELETE", "/v1/users", new { username = name })).Result);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "DELETE", "/v1/users", new { username = NtfyLab.AdminName })).Result);
        Assert.Equal("409/40905", (await SendAsync(lab.Admin, "DELETE", "/v1/users", new { username = NtfyLab.ManagedName })).Result);
        Assert.Equal("400/40000", (await SendAsync(lab.Admin, "DELETE", "/v1/users", new { username = "*" })).Result);
    }

    [Fact]
    [Trait("Operation", "acl.list")]
    public async Task 權限規則隨帳號清單傳回且沒有獨立的讀取路由()
    {
        var users = (await VerifyAsync("acl.list"))!.AsArray();

        var managed = users.Single(u => (string?)u!["username"] == NtfyLab.ManagedName)!["grants"]!.AsArray();
        Assert.Contains(managed, g => (string?)g!["topic"] == NtfyLab.ManagedTopic && (string?)g["permission"] == "read-write");
        Assert.Equal("deny-all", (string?)users.Single(u => (string?)u!["username"] == "*")!["default_access"]);
        Assert.Equal("404/40401", (await SendAsync(lab.Admin, "GET", "/v1/users/access")).Result);
    }

    [Theory]
    [InlineData("read-only", "403/40301", "200")]
    [InlineData("write-only", "200", "403/40301")]
    [InlineData("read-write", "200", "200")]
    [InlineData("deny-all", "403/40301", "403/40301")]
    [Trait("Operation", "acl.set")]
    public async Task 設定單一規則後收發權限立即生效(string permission, string publish, string subscribe)
    {
        var (name, password) = await CreateUserAsync();
        var topic = NewName();

        await VerifyAsync("acl.set", new { username = name, topic, permission });

        var grant = Assert.Single((await FindUserAsync(name))!["grants"]!.AsArray());
        Assert.Equal((topic, permission), ((string?)grant!["topic"], (string?)grant["permission"]));
        Assert.Equal(publish, (await PublishAsync(lab.Login(name, password), topic)).Result);
        Assert.Equal(subscribe, (await SendAsync(lab.Login(name, password), "GET", $"/{topic}/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Login(name, password), NewName())).Result);
    }

    [Fact]
    public async Task 權限規則的對象與內容受上游檢查()
    {
        Assert.Equal("400/40064", (await SetAccessAsync(NtfyLab.AdminName, NewName(), "read-only")).Result);
        Assert.Equal("400/40031", (await SetAccessAsync(NewName(), NewName(), "read-only")).Result);
        Assert.Equal("400/40025", (await SetAccessAsync(NtfyLab.UserName, NewName(), "everything")).Result);
    }

    [Fact]
    public async Task 上游允許API覆寫設定檔維護的規則()
    {
        // 上游不保護設定檔的規則，重啟後又會還原，因此必須由後台自行擋下。
        Assert.Equal("200", (await SetAccessAsync(NtfyLab.ManagedName, NtfyLab.ManagedTopic, "read-write")).Result);

        var grant = (await FindUserAsync(NtfyLab.ManagedName))!["grants"]!.AsArray().Single(g => (string?)g!["topic"] == NtfyLab.ManagedTopic);
        Assert.Null(grant!["provisioned"]);
    }

    [Fact]
    [Trait("Operation", "acl.remove")]
    public async Task 移除規則後依序退回萬用規則與預設拒絕()
    {
        var (name, password) = await CreateUserAsync();
        var topic = NewName();
        await SetAccessAsync(name, topic, "deny-all");
        await SetAccessAsync(name, topic[..^2] + "*", "write-only");
        var client = lab.Login(name, password);
        Assert.Equal("403/40301", (await PublishAsync(client, topic)).Result);

        await VerifyAsync("acl.remove", new { username = name, topic });
        Assert.Equal("200", (await PublishAsync(client, topic)).Result);

        await SendAsync(lab.Admin, "DELETE", "/v1/users/access", new { username = name, topic = topic[..^2] + "*" });
        Assert.Equal("403/40301", (await PublishAsync(client, topic)).Result);
        // 規則不存在時仍回報成功，後台不能只憑回應判斷是否真的移除了規則。
        Assert.Equal("200", (await SendAsync(lab.Admin, "DELETE", "/v1/users/access", new { username = name, topic })).Result);
    }

    [Theory]
    [InlineData(1, "write-only", "deny-all", "200", "403/40301")]
    [InlineData(1, "read-only", "deny-all", "403/40301", "200")]
    [InlineData(1, "read-write", "write-only", "200", "200")]
    [InlineData(1, "deny-all", "read-only", "403/40301", "403/40301")]
    [InlineData(1, "deny-all", "write-only", "200", "403/40301")]
    [InlineData(2, "read-write", "deny-all", "403/40301", "403/40301")]
    [InlineData(0, "read-write", "deny-all", "200", "200")]
    public async Task 精確規則不一定優先於萬用規則(int removed, string wildcard, string exact, string publish, string subscribe)
    {
        // 上游先比較樣式長度，相同時採用可以寫入的那一條，寫入權限也相同時採用萬用規則。後台在設定前依同一順序提醒。
        var (name, password) = await CreateUserAsync();
        var topic = NewName();
        await SetAccessAsync(name, topic, exact);
        await SetAccessAsync(name, topic[..^removed] + "*", wildcard);

        Assert.Equal(publish, (await PublishAsync(lab.Login(name, password), topic)).Result);
        Assert.Equal(subscribe, (await SendAsync(lab.Login(name, password), "GET", $"/{topic}/json?poll=1")).Result);
    }

    [Fact]
    public async Task 移除規則時省略Topic會清空該帳號所有規則()
    {
        var (name, _) = await CreateUserAsync();
        await SetAccessAsync(name, NewName(), "read-only");
        await SetAccessAsync(name, NewName(), "read-only");

        Assert.Equal("200", (await SendAsync(lab.Admin, "DELETE", "/v1/users/access", new { username = name })).Result);

        Assert.Null((await FindUserAsync(name))!["grants"]);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "DELETE", "/v1/users/access", new { })).Result);
    }

    [Fact]
    public async Task 匿名規則也適用於沒有自訂規則的帳號()
    {
        var (name, password) = await CreateUserAsync();
        var topic = NewName();

        Assert.Equal("200", (await SetAccessAsync("*", topic, "read-only")).Result);

        Assert.Equal("200", (await SendAsync(lab.Anonymous, "GET", $"/{topic}/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Anonymous, topic)).Result);
        Assert.Equal("200", (await SendAsync(lab.Login(name, password), "GET", $"/{topic}/json?poll=1")).Result);

        // 帳號自己的規則優先於匿名規則。
        await SetAccessAsync(name, topic, "deny-all");
        Assert.Equal("403/40301", (await SendAsync(lab.Login(name, password), "GET", $"/{topic}/json?poll=1")).Result);

        Assert.Equal("200", (await SendAsync(lab.Admin, "DELETE", "/v1/users/access", new { username = "*", topic })).Result);
        Assert.Equal("403/40301", (await SendAsync(lab.Anonymous, "GET", $"/{topic}/json?poll=1")).Result);
    }

    [Fact]
    [Trait("Operation", "tokens.others.list")]
    public async Task 列出他人Token會傳回明文()
    {
        var (name, _) = await CreateUserAsync();
        var token = await CreateTokenAsync(name);

        var tokens = (await VerifyAsync("tokens.others.list", argument: name))!.AsArray();

        Assert.True((string?)Assert.Single(tokens)!["token"] == token, "清單應傳回完整 Token。");
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "GET", "/v1/users/tokens")).Result);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "GET", $"/v1/users/tokens?username={NtfyLab.AdminName}")).Result);
    }

    [Fact]
    [Trait("Operation", "tokens.others.create")]
    public async Task 為他人建立不到期的Token()
    {
        var (name, _) = await CreateUserAsync();

        var created = await VerifyAsync("tokens.others.create", new { username = name, label = "contract" });

        Assert.Equal(0, (long)created!["expires"]!);
        Assert.Equal(name, (string?)(await SendAsync(lab.WithToken((string)created["token"]!), "GET", "/v1/account")).Body!["username"]);
        Assert.Equal("403/40302", (await SendAsync(lab.Admin, "POST", "/v1/users/tokens", new { username = NtfyLab.AdminName })).Result);
    }

    [Fact]
    [Trait("Operation", "tokens.others.create-expiring")]
    public async Task 為他人建立的Token到期後失效()
    {
        var (name, _) = await CreateUserAsync();
        var expires = DateTimeOffset.UtcNow.AddSeconds(4);

        var created = await VerifyAsync("tokens.others.create-expiring", new { username = name, expires = expires.ToUnixTimeSeconds() });

        var client = lab.WithToken((string)created!["token"]!);
        Assert.Equal("200", (await SendAsync(client, "GET", "/v1/account")).Result);
        await Task.Delay(expires.AddSeconds(1.5) - DateTimeOffset.UtcNow);
        Assert.Equal("401/40101", (await SendAsync(client, "GET", "/v1/account")).Result);
        Assert.Equal("400/40000", (await SendAsync(lab.Admin, "POST", "/v1/users/tokens", new { username = name, expires = 1 })).Result);
    }

    [Fact]
    public async Task 超過六十枚時會先刪除不到期的Token()
    {
        // 上游依到期時間保留最晚的 60 枚，而不到期記為 0，反而最先被刪。後台必須在達到上限前拒絕建立。
        var (name, _) = await CreateUserAsync();
        var permanent = await CreateTokenAsync(name);
        var expires = DateTimeOffset.UtcNow.AddDays(1).ToUnixTimeSeconds();
        for (var i = 0; i < 59; i++)
            Assert.Equal("200", (await SendAsync(lab.Admin, "POST", "/v1/users/tokens", new { username = name, expires })).Result);
        Assert.Equal("200", (await SendAsync(lab.WithToken(permanent), "GET", "/v1/account")).Result);

        Assert.Equal("200", (await SendAsync(lab.Admin, "POST", "/v1/users/tokens", new { username = name, expires })).Result);

        Assert.Equal("401/40101", (await SendAsync(lab.WithToken(permanent), "GET", "/v1/account")).Result);
        Assert.Equal(60, (await SendAsync(lab.Admin, "GET", $"/v1/users/tokens?username={name}")).Body!.AsArray().Count);
    }

    [Fact]
    public async Task 刪除帳號後已連線的訂閱立即中斷()
    {
        var (name, password) = await CreateUserAsync();
        var topic = NewName();
        await SetAccessAsync(name, topic, "read-only");
        using var stream = new StreamReader(await lab.Login(name, password).GetStreamAsync($"/{topic}/json"));
        Assert.Contains("\"open\"", await stream.ReadLineAsync());

        Assert.Equal("200", (await SendAsync(lab.Admin, "DELETE", "/v1/users", new { username = name })).Result);

        // 與撤銷 Token 不同，連線由 ntfy 主動結束。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Null(await stream.ReadLineAsync(timeout.Token));
    }

    [Fact]
    public async Task 撤銷Token後已連線的訂閱仍會收到訊息()
    {
        var (name, _) = await CreateUserAsync();
        var topic = NewName();
        await SetAccessAsync(name, topic, "read-only");
        var token = await CreateTokenAsync(name);
        using var stream = new StreamReader(await lab.WithToken(token).GetStreamAsync($"/{topic}/json"));
        Assert.Contains("\"open\"", await stream.ReadLineAsync());

        await SendAsync(lab.Admin, "DELETE", "/v1/users/tokens", new { username = name, token });
        await PublishAsync(lab.Admin, topic, "after-revoke");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal("after-revoke", (string?)JsonNode.Parse((await stream.ReadLineAsync(timeout.Token))!)!["message"]);
        Assert.Equal("401/40101", (await SendAsync(lab.WithToken(token), "GET", $"/{topic}/json?poll=1")).Result);
    }

    [Fact]
    [Trait("Operation", "tokens.others.change-expiry")]
    public async Task 無法修改他人既有Token的到期時間()
    {
        var (name, _) = await CreateUserAsync();
        var token = await CreateTokenAsync(name);

        await VerifyAsync("tokens.others.change-expiry", new { username = name, token, expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds() });

        Assert.Equal(0, (long)(await SendAsync(lab.Admin, "GET", $"/v1/users/tokens?username={name}")).Body![0]!["expires"]!);
    }

    [Fact]
    [Trait("Operation", "tokens.others.revoke")]
    public async Task 撤銷他人Token只影響指定的一枚()
    {
        var (name, _) = await CreateUserAsync();
        var (revoked, kept) = (await CreateTokenAsync(name), await CreateTokenAsync(name));

        await VerifyAsync("tokens.others.revoke", new { username = name, token = revoked });

        Assert.Equal("401/40101", (await SendAsync(lab.WithToken(revoked), "GET", "/v1/account")).Result);
        Assert.Equal("200", (await SendAsync(lab.WithToken(kept), "GET", "/v1/account")).Result);
        Assert.Equal("400/40065", (await SendAsync(lab.Admin, "DELETE", "/v1/users/tokens", new { username = name, token = revoked })).Result);
        Assert.Equal("409/40906", (await SendAsync(lab.Admin, "DELETE", "/v1/users/tokens", new { username = NtfyLab.ManagedName, token = lab.ManagedToken })).Result);
    }

    [Fact]
    [Trait("Operation", "tokens.self.list")]
    public async Task 個人帳號資料只含自己的Token()
    {
        var (name, _) = await CreateUserAsync();
        var token = await CreateTokenAsync(name);

        await VerifyAsync("tokens.self.list");

        var own = (await SendAsync(lab.WithToken(token), "GET", "/v1/account")).Body!["tokens"]!.AsArray();
        Assert.True((string?)Assert.Single(own)!["token"] == token, "應只列出自己的 Token。");
        var others = (await SendAsync(lab.User, "GET", "/v1/account")).Body!["tokens"]?.AsArray() ?? [];
        Assert.True(others.All(t => (string?)t!["token"] != token), "不得列出他人的 Token。");
    }

    [Fact]
    [Trait("Operation", "tokens.self.create")]
    [Trait("Operation", "tokens.self.change-expiry")]
    [Trait("Operation", "tokens.self.revoke")]
    public async Task 個人Token的建立到期與撤銷()
    {
        var expires = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeSeconds();
        foreach (var (role, client) in new[] { ("user", lab.User), ("admin", lab.Admin) })
        {
            var token = (string)(await ExpectAsync("tokens.self.create", role, new { label = "contract" })).Body!["token"]!;
            var changed = await ExpectAsync("tokens.self.change-expiry", role, new { token, expires });
            Assert.Equal(expires, (long)changed.Body!["expires"]!);
            await ExpectAsync("tokens.self.revoke", role, tokenHeader: token);
            Assert.Equal("401/40101", (await SendAsync(lab.WithToken(token), "GET", "/v1/account")).Result);
        }

        await ExpectAsync("tokens.self.create", "anonymous", new { label = "contract" });
        await ExpectAsync("tokens.self.change-expiry", "anonymous", new { token = "tk_none", expires });
        await ExpectAsync("tokens.self.revoke", "anonymous", tokenHeader: "tk_none");
    }

    [Fact]
    public async Task 個人Token端點不能操作他人的Token()
    {
        var (name, _) = await CreateUserAsync();
        var token = await CreateTokenAsync(name);

        // 管理員使用個人端點也碰不到他人的 Token，因此不能拿個人端點的成功推定支援跨帳號操作。
        Assert.NotEqual("200", (await SendAsync(lab.Admin, "PATCH", "/v1/account/token", new { token, expires = 1 })).Result);
        Assert.NotEqual("200", (await SendAsync(lab.Admin, "DELETE", "/v1/account/token", tokenHeader: token)).Result);

        Assert.Equal("200", (await SendAsync(lab.WithToken(token), "GET", "/v1/account")).Result);
    }

    [Fact]
    [Trait("Operation", "message.publish")]
    [Trait("Operation", "message.subscribe")]
    public async Task 唯寫帳號發布後唯讀帳號收到相同測試碼()
    {
        var topic = NewName();
        var (publisher, publisherPassword) = await CreateUserAsync();
        var (subscriber, subscriberPassword) = await CreateUserAsync();
        await SetAccessAsync(publisher, topic, "write-only");
        await SetAccessAsync(subscriber, topic, "read-only");
        var code = NewName();

        // 先訂閱再發布，確認收到的是即時送達的訊息，而非歷史訊息。
        using var stream = new StreamReader(await lab.Login(subscriber, subscriberPassword).GetStreamAsync($"/{topic}/json"));
        Assert.Contains("\"open\"", await stream.ReadLineAsync());
        Assert.Equal("200", (await PublishAsync(lab.Login(publisher, publisherPassword), topic, code)).Result);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal(code, (string?)JsonNode.Parse((await stream.ReadLineAsync(timeout.Token))!)!["message"]);

        Assert.Equal("403/40301", (await SendAsync(lab.Login(publisher, publisherPassword), "GET", $"/{topic}/json?poll=1")).Result);
        Assert.Equal("403/40301", (await PublishAsync(lab.Login(subscriber, subscriberPassword), topic)).Result);
        await VerifyAsync("message.publish", new { topic, title = "測試", message = NewName(), priority = 1, tags = new[] { "ok" }, markdown = true, icon = "https://cdn.example.com/icon.png" });
        await VerifyAsync("message.subscribe", argument: topic);
    }

    [Fact]
    public async Task 人工CLI步驟可補足網路API不支援的操作()
    {
        var (name, _) = await CreateUserAsync();
        var topic = NewName();
        await SetAccessAsync(name, topic, "read-only");

        await lab.RunCliAsync("user", "change-role", name, "admin");
        var promoted = await FindUserAsync(name);
        Assert.Equal("admin", (string?)promoted!["role"]);
        Assert.Null(promoted["grants"]);
        await lab.RunCliAsync("user", "change-role", name, "user");
        Assert.Equal("user", (string?)(await FindUserAsync(name))!["role"]);

        await lab.RunCliAsync("token", "add", "--expires=2d", "--label=manual", name);
        var token = Assert.Single((await SendAsync(lab.Admin, "GET", $"/v1/users/tokens?username={name}")).Body!.AsArray());
        Assert.Equal("manual", (string?)token!["label"]);
        Assert.InRange((long)token["expires"]!, DateTimeOffset.UtcNow.AddHours(47).ToUnixTimeSeconds(), DateTimeOffset.UtcNow.AddHours(49).ToUnixTimeSeconds());
        await lab.RunCliAsync("token", "remove", name, (string)token["token"]!);
        Assert.Empty((await SendAsync(lab.Admin, "GET", $"/v1/users/tokens?username={name}")).Body!.AsArray());
    }

    [Fact]
    public async Task 真實連線的探測結果開放所有實測支援的操作()
    {
        var topic = NewName();
        await PublishAsync(lab.Admin, topic);
        var probes = new Dictionary<string, ProbeResult>();
        foreach (var operation in Manifest.Operations.Where(o => o.Requires.Contains(o.Id)))
        {
            var argument = operation.Id == "message.subscribe" ? topic : NtfyLab.ManagedName;
            var response = await SendAsync(lab.Admin, operation.Method, Placeholder().Replace(operation.Path, argument));
            probes[operation.Id] = new ProbeResult(int.Parse(response.Result[..3]), response.Body);
        }

        var disabled = CapabilityEvaluator.Evaluate(Manifest, probes).Where(c => !c.Enabled);

        Assert.Equal(Manifest.Operations.Where(o => o.Status != OperationStatus.Supported).Select(o => o.Id), disabled.Select(c => c.Id));
    }

    [Fact]
    public async Task 日誌與報告不含明文憑證() => await lab.SaveReportAsync();

    /// <summary>依匿名、一般、管理員的順序送出同一請求並與清單比對，傳回管理員取得的內容。</summary>
    private async Task<JsonNode?> VerifyAsync(string id, object? body = null, string argument = "")
    {
        await ExpectAsync(id, "anonymous", body, argument);
        await ExpectAsync(id, "user", body, argument);
        return (await ExpectAsync(id, "admin", body, argument)).Body;
    }

    /// <summary>
    /// 以指定身分執行清單中的操作，核對請求欄位、狀態碼與回應結構。
    /// 只有管理員或具名帳號的成功回應需要符合結構，匿名帳號資料刻意較少。
    /// </summary>
    private async Task<LabResponse> ExpectAsync(string id, string role, object? body = null, string argument = "", string? tokenHeader = null)
    {
        var operation = Manifest.Operations.Single(o => o.Id == id);
        var client = role switch { "admin" => lab.Admin, "user" => lab.User, _ => lab.Anonymous };
        var fields = tokenHeader is not null ? ["X-Token"] : body?.GetType().GetProperties().Select(p => p.Name) ?? [];
        Assert.Equal(operation.Request, fields);

        var response = await SendAsync(client, operation.Method, Placeholder().Replace(operation.Path, argument), body, tokenHeader);

        Assert.Equal($"{id} {role} {operation.Access[role]}", $"{id} {role} {response.Result}");
        if (response.Result == "200" && role != "anonymous")
            Assert.Empty(ResponseField.FindMismatches(response.Body, operation.Response));
        return response;
    }

    /// <summary>以管理員設定一條規則。</summary>
    private Task<LabResponse> SetAccessAsync(string username, string topic, string permission) =>
        SendAsync(lab.Admin, "PUT", "/v1/users/access", new { username, topic, permission });

    /// <summary>建立沒有任何規則的一般帳號。</summary>
    private async Task<(string Name, string Password)> CreateUserAsync()
    {
        var (name, password) = (NewName(), lab.NewPassword());
        Assert.Equal("200", (await SendAsync(lab.Admin, "POST", "/v1/users", new { username = name, password })).Result);
        return (name, password);
    }

    /// <summary>為指定帳號建立不到期的 Token。</summary>
    private async Task<string> CreateTokenAsync(string username) =>
        (string)(await SendAsync(lab.Admin, "POST", "/v1/users/tokens", new { username })).Body!["token"]!;

    /// <summary>從管理清單讀回帳號，不存在時傳回 null。</summary>
    private async Task<JsonNode?> FindUserAsync(string username) =>
        (await SendAsync(lab.Admin, "GET", "/v1/users")).Body!.AsArray().SingleOrDefault(u => (string?)u!["username"] == username);

    /// <summary>產生不重複的帳號、Topic 或測試碼。</summary>
    private static string NewName() => $"lab-{Guid.NewGuid():N}";

    [GeneratedRegex(@"\{\w+\}")]
    private static partial Regex Placeholder();
}
