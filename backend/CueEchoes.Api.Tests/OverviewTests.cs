using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using static CueEchoes.Api.Tests.StubNtfyClient;

namespace CueEchoes.Api.Tests;

/// <summary>確認各種上游狀況都能分辨，且取不到的資料不會被當成零或空清單。</summary>
public sealed class OverviewTests : IAsyncLifetime
{
    private readonly StubNtfyClient ntfy = new();
    private readonly AdminLab lab;
    private Browser browser = null!;

    /// <summary>以替身取代真正的上游連線。</summary>
    public OverviewTests() => lab = new AdminLab { Ntfy = ntfy };

    /// <summary>登入後台。</summary>
    public async Task InitializeAsync() => browser = await lab.SignInAsync();

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData("/api/status")]
    [InlineData("/api/capabilities")]
    [InlineData("/api/users")]
    [InlineData("/api/acl")]
    [InlineData("/api/topics")]
    [InlineData("/api/dashboard")]
    public async Task 未登入時不查詢上游(string path)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("GET", path)).StatusCode);
        Assert.Equal(0, ntfy.Calls);
    }

    [Fact]
    public async Task 全部正常時才標示唯讀管理可用()
    {
        var status = await GetAsync("/api/status");

        Assert.True((bool)status["manageable"]!);
        Assert.Equal("2.39.0", (string?)status["version"]!["lastValue"]);
        Assert.All(["health", "version", "users", "rules"], name => Assert.Equal("ok", (string?)status[name]!["state"]));
        // 匿名權限不是帳號，不計入帳號數，但它的規則仍要列出。
        Assert.Equal(2, (int)status["users"]!["lastValue"]!);
        Assert.Equal(3, (int)status["rules"]!["lastValue"]!);
    }

    [Fact]
    public async Task 清單保留萬用樣式原文與規則所屬帳號()
    {
        var access = (await GetAsync("/api/acl"))["lastValue"]!;
        var users = (await GetAsync("/api/users"))["lastValue"]!.AsArray();

        Assert.Equal("deny-all", (string?)access["defaultAccess"]);
        Assert.Equal(
            [("nas", "nas_*", "write-only", true), ("nas", "todo", "read-write", false), ("*", "up*", "write-only", false)],
            access["rules"]!.AsArray().Select(r => ((string)r!["username"]!, (string)r["topic"]!, (string)r["permission"]!, (bool)r["provisioned"]!)));
        Assert.Equal([("boss", "admin", false), ("nas", "user", true)],
            users.Select(u => ((string)u!["username"]!, (string)u["role"]!, (bool)u["provisioned"]!)));
    }

    [Theory]
    [InlineData("""[{"username":"nas","role":"user","grants":[{"topic":"todo"}]},{"username":"*","role":"anonymous","default_access":"deny-all"}]""")]
    [InlineData("""[{"username":"nas","role":"user"},{"username":"*","role":"anonymous"}]""")]
    public async Task 規則不完整時數量無法取得且不算完整唯讀版(string body)
    {
        ntfy.Users = Reply(200, body);

        var status = await GetAsync("/api/status");

        Assert.False((bool)status["manageable"]!);
        Assert.Equal("ok", (string?)status["health"]!["state"]);
        Assert.Equal(1, (int)status["users"]!["lastValue"]!);
        Assert.Equal("malformed", (string?)status["rules"]!["state"]);
        Assert.Null(status["rules"]!["lastValue"]);
        Assert.False(string.IsNullOrEmpty((string?)status["rules"]!["reason"]));
        Assert.Null((await GetAsync("/api/acl"))["lastValue"]);
    }

    [Fact]
    public async Task 格式不符的欄位只列出一次()
    {
        ntfy.Users = Reply(200, """[{"name":"nas","role":"user"}]""");

        Assert.Equal("帳號清單回應格式與實測版本不符：[].username。", (string?)(await GetAsync("/api/users"))["reason"]);
    }

    [Fact]
    public async Task 真正沒有規則時是空清單而不是無法取得()
    {
        ntfy.Users = Reply(200, """[{"username":"boss","role":"admin"},{"username":"*","role":"anonymous","default_access":"read-write"}]""");

        var access = await GetAsync("/api/acl");

        Assert.Equal("ok", (string?)access["state"]);
        Assert.Empty(access["lastValue"]!["rules"]!.AsArray());
        Assert.Equal(0, (int)(await GetAsync("/api/status"))["rules"]!["lastValue"]!);
    }

    [Fact]
    public async Task 離線後保留舊資料並標示當時的時間()
    {
        var before = await GetAsync("/api/status");
        lab.Time.Advance(TimeSpan.FromMinutes(5));
        ntfy.Disconnect();

        var status = await GetAsync("/api/status");
        var users = await GetAsync("/api/users");

        Assert.False((bool)status["manageable"]!);
        Assert.NotEqual((DateTimeOffset)before["observedAt"]!, (DateTimeOffset)status["observedAt"]!);
        Assert.All([status["health"]!, status["users"]!, status["rules"]!, users], item =>
        {
            Assert.Equal("unreachable", (string?)item["state"]);
            Assert.Equal((DateTimeOffset)before["observedAt"]!, (DateTimeOffset)item["lastSuccessAt"]!);
        });
        Assert.Equal(2, users["lastValue"]!.AsArray().Count);
    }

    [Theory]
    [InlineData(401, "unauthorized")]
    [InlineData(429, "throttled")]
    [InlineData(500, "upstreamError")]
    public async Task 健康正常但管理查詢失敗時只提供診斷(int code, string state)
    {
        ntfy.Users = ntfy.Version = Reply(code, """{"code":1}""");

        var status = await GetAsync("/api/status");

        Assert.False((bool)status["manageable"]!);
        Assert.Equal("ok", (string?)status["health"]!["state"]);
        Assert.All(["version", "users", "rules"], name =>
        {
            Assert.Equal(state, (string?)status[name]!["state"]);
            Assert.Null(status[name]!["lastValue"]);
        });
    }

    [Fact]
    public async Task ntfy自己回報異常時不當成離線()
    {
        ntfy.Health = Reply(503, """{"healthy":false,"role":"active"}""");

        Assert.Equal("unhealthy", (string?)(await GetAsync("/api/status"))["health"]!["state"]);
    }

    [Fact]
    public async Task 版本未驗證時停用寫入但仍可唯讀()
    {
        ntfy.Version = Reply(200, """{"version":"2.40.0","commit":"abcdef0"}""");

        var status = await GetAsync("/api/status");
        var capabilities = (await GetAsync("/api/capabilities")).AsArray();

        Assert.True((bool)status["manageable"]!);
        Assert.Equal("unverified", (string?)status["version"]!["state"]);
        Assert.Equal("2.40.0", (string?)status["version"]!["lastValue"]);
        Assert.All(capabilities.Where(c => (string?)c!["kind"] == "write"), c => Assert.False((bool)c!["enabled"]!));
        Assert.True((bool)capabilities.Single(c => (string?)c!["id"] == "users.list")!["enabled"]!);
    }

    [Fact]
    public async Task 停用的能力附上原因_上游不支援的另附人工步驟()
    {
        var capabilities = (await GetAsync("/api/capabilities")).AsArray();

        Assert.All(capabilities.Where(c => !(bool)c!["enabled"]!), c => Assert.False(string.IsNullOrEmpty((string?)c!["reason"])));
        Assert.Equal("cli-角色", (string?)capabilities.Single(c => (string?)c!["id"] == "users.role")!["manual"]);
        // 這期沒有查詢 Token，不能因為清單寫著支援就當成可用。
        Assert.False((bool)capabilities.Single(c => (string?)c!["id"] == "tokens.others.list")!["enabled"]!);
    }

    [Theory]
    [InlineData(false, false, "Writes:CreateToken")]
    [InlineData(true, true, "Writes:ReadOnly")]
    [InlineData(true, false, "要開啟該帳號的 Token 頁才會檢查")]
    public async Task 建立Token的停用原因先說明部署限制(bool open, bool readOnly, string expected)
    {
        lab.Settings["Writes:CreateToken"] = $"{open}";
        lab.Settings["Writes:ReadOnly"] = $"{readOnly}";
        browser = await lab.SignInAsync();

        var capability = (await GetAsync("/api/capabilities")).AsArray().Single(c => (string?)c!["id"] == "tokens.others.create")!;

        Assert.False((bool)capability["enabled"]!);
        Assert.Contains(expected, (string?)capability["reason"]);
        Assert.Empty(ntfy.TokenQueries);
    }

    [Fact]
    public async Task 同一頁的多個請求共用一次查詢()
    {
        await Task.WhenAll(new[] { "/api/status", "/api/capabilities", "/api/users", "/api/acl" }.Select(GetAsync));
        Assert.Equal(1, ntfy.Calls);

        lab.Time.Advance(TimeSpan.FromSeconds(3));
        await GetAsync("/api/status");
        Assert.Equal(2, ntfy.Calls);
    }

    [Fact]
    public async Task 沒有設定上游時仍可登入並說明原因()
    {
        await using var bare = new AdminLab();
        var admin = await bare.SignInAsync();

        var status = (await admin.Http.GetFromJsonAsync<JsonNode>("/api/status"))!;

        Assert.False((bool)status["manageable"]!);
        Assert.Equal("notConfigured", (string?)status["health"]!["state"]);
    }

    [Fact]
    public async Task 經過整個後台後Token不在回應也不在日誌()
    {
        const string token = "tk_abcdefghijklmnopqrstuvwxyz012";
        await using var upstream = await FakeNtfy.StartAsync();
        var file = Path.GetTempFileName();
        File.WriteAllText(file, token);
        await using var real = new AdminLab { Settings = { ["Ntfy:Url"] = upstream.Url, ["Ntfy:TokenFile"] = file } };
        var admin = await real.SignInAsync();

        foreach (var path in (string[])["/api/status", "/api/capabilities", "/api/users", "/api/acl"])
            Assert.DoesNotContain(token, await admin.Http.GetStringAsync(path));

        Assert.Contains(upstream.Requests, r => r.Authorization == $"Bearer {token}");
        Assert.DoesNotContain(token, real.Log.Text);
        File.Delete(file);
    }

    [Fact]
    public async Task 摘要的待核對數涵蓋全部紀錄且最近操作只取五筆()
    {
        var now = lab.Time.GetUtcNow();
        AuditTests.Seed(lab, now.ToUnixTimeMilliseconds(), count: 50);
        // 逾時未完成的操作同樣待核對；剛開始的不算，已過保留期的完全不計。
        AuditTests.Seed(lab, now.AddSeconds(-61).ToUnixTimeMilliseconds(), "Pending");
        AuditTests.Seed(lab, now.ToUnixTimeMilliseconds(), "Pending", action: "users.create");
        AuditTests.Seed(lab, now.AddDays(-91).ToUnixTimeMilliseconds(), count: 6, action: "expired");

        Assert.Equal(51, (int)(await GetAsync("/api/dashboard"))["unresolvedCount"]!);
        var review = await browser.SendAsync("POST", "/api/audit/51/review", await browser.GetTokenAsync(), new { decision = "applied" });
        Assert.Equal(HttpStatusCode.Created, review.StatusCode);

        var summary = await GetAsync("/api/dashboard");

        Assert.Equal(50, (int)summary["unresolvedCount"]!);
        Assert.Equal(now, (DateTimeOffset)summary["observedAt"]!);
        Assert.Equal(
            [("users.create", "pending"), ("legacy", "pending"), ("legacy", "unknown"), ("legacy", "unknown"), ("legacy", "unknown")],
            summary["recent"]!.AsArray().Select(entry => ((string)entry!["action"]!, (string)entry["outcome"]!)));
        // 摘要只供辨識與前往紀錄，操作者、對象與 Token 用途留在操作紀錄頁。
        Assert.All(summary["recent"]!.AsArray(), entry =>
            Assert.Equal(["action", "outcome", "startedAt", "trackingId"], entry!.AsObject().Select(field => field.Key).Order()));
        Assert.Equal(0, ntfy.Calls);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 近一天的失敗數包含剛好24小時前且不計未知()
    {
        var limit = lab.Time.GetUtcNow().AddHours(-24).ToUnixTimeMilliseconds();
        AuditTests.Seed(lab, limit, "Failed");
        AuditTests.Seed(lab, limit - 1000, "Failed");
        AuditTests.Seed(lab, limit + 1000);

        var summary = await GetAsync("/api/dashboard");

        Assert.Equal(1, (int)summary["failed24h"]!);
        Assert.Equal(1, (int)summary["unresolvedCount"]!);
    }

    [Fact]
    public async Task 摘要的登錄數等於完整目錄且不可快取()
    {
        Assert.Equal(0, (int)(await GetAsync("/api/dashboard"))["topicCount"]!);
        lab.ExecuteSql("""
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n < 60)
            INSERT INTO TopicNotes(Name,Description,ServiceName,Category,Tags,Environment,Importance,Publishers,Subscribers)
            SELECT 'topic-' || n,'用途','','','[]','','','[]','[]' FROM seq
            """);

        using var response = await browser.Http.GetAsync("/api/dashboard");

        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal(60, (int)(await response.Content.ReadFromJsonAsync<JsonNode>())!["topicCount"]!);
        Assert.Equal(60, (await GetAsync("/api/topics")).AsArray().Count);
    }

    [Fact]
    public async Task 由代理提供TLS時不推斷憑證期限()
    {
        var summary = await GetAsync("/api/dashboard");

        Assert.Equal("external", (string?)summary["certificateState"]);
        Assert.Null(summary["certificateExpiresAt"]);
    }

    [Fact]
    public async Task 自簽憑證顯示檔案的到期時間且不透露路徑()
    {
        var folder = Path.Combine(Path.GetDirectoryName(lab.PasswordFile)!, "keys", "https");
        var path = Path.Combine(folder, "cueechoes.crt");
        lab.Settings["SelfSignedCertificate:Path"] = path;
        lab.Settings["SelfSignedCertificate:Names"] = "192.168.1.10";
        await UseCertificateAsync(path, Path.Combine(folder, "cueechoes.key"));

        var summary = await GetAsync("/api/dashboard");

        using var certificate = X509CertificateLoader.LoadCertificateFromFile(path);
        Assert.Equal("available", (string?)summary["certificateState"]);
        Assert.Equal(certificate.NotAfter.ToUniversalTime(), (DateTimeOffset)summary["certificateExpiresAt"]!);
        Assert.EndsWith("+00:00", (string?)summary["certificateExpiresAt"]);
        Assert.DoesNotContain("cueechoes.", summary.ToJsonString());
        Assert.DoesNotContain(folder, summary.ToJsonString());
    }

    [Fact]
    public async Task 自備憑證更新後不必重新啟動_過期仍照實顯示且不讀取私鑰()
    {
        var (certificate, key) = WriteCertificate(DateTimeOffset.UtcNow.AddDays(60));
        await UseCertificateAsync(certificate, key);
        File.Delete(key);
        var before = await GetAsync("/api/dashboard");
        var expired = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.AddDays(-1).ToUnixTimeSeconds());
        WriteCertificate(expired);
        File.Delete(key);

        var after = await GetAsync("/api/dashboard");

        Assert.Equal("available", (string?)before["certificateState"]);
        Assert.True((DateTimeOffset)before["certificateExpiresAt"]! > DateTimeOffset.UtcNow.AddDays(59));
        Assert.Equal("available", (string?)after["certificateState"]);
        Assert.Equal(expired, (DateTimeOffset)after["certificateExpiresAt"]!);
    }

    [Theory]
    [InlineData("不存在")]
    [InlineData("內容有誤")]
    [InlineData("只有私鑰")]
    public async Task 憑證檔無法讀取時摘要其餘部分仍可用(string problem)
    {
        var (certificate, key) = WriteCertificate(DateTimeOffset.UtcNow.AddDays(60));
        await UseCertificateAsync(certificate, key);
        if (problem == "不存在")
            File.Delete(certificate);
        else
            File.WriteAllText(certificate, problem == "內容有誤" ? "broken" : File.ReadAllText(key));

        var summary = await GetAsync("/api/dashboard");

        Assert.Equal("unavailable", (string?)summary["certificateState"]);
        Assert.Null(summary["certificateExpiresAt"]);
        Assert.Equal(0, (int)summary["topicCount"]!);
        Assert.DoesNotContain("tls.", summary.ToJsonString());
    }

    /// <summary>明確指定的版本優先，只有缺少來源時才排除 SDK 的預設值。</summary>
    [Theory]
    [InlineData(null, null, null)]
    [InlineData("", "", null)]
    [InlineData("1.0.0", null, null)]
    [InlineData("1.0.0", "1.0.0", "1.0.0")]
    [InlineData("1.0.0", "v1.0.0", "v1.0.0")]
    [InlineData("1.0.0+other", "0123abc", "0123abc")]
    [InlineData("1.0.0+0123abc", "", "1.0.0+0123abc")]
    [InlineData("1.2.0", null, "1.2.0")]
    public void 明確建置版本優先於組件預設值(string? informational, string? specified, string? expected) =>
        Assert.Equal(expected, OverviewEndpoints.DescribeVersion(informational, specified));

    /// <summary>摘要應使用實際執行的後台組件，即使測試本身也有版本。</summary>
    [Fact]
    public async Task 摘要的版本取自後台組件()
    {
        var assembly = typeof(OverviewEndpoints).Assembly;
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var specified = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().SingleOrDefault(a => a.Key == "CueEchoesVersion")?.Value;
        Assert.Equal(OverviewEndpoints.DescribeVersion(informational, specified), (string?)(await GetAsync("/api/dashboard"))["appVersion"]);
    }

    /// <summary>以指定的憑證重新啟動，並重新登入。</summary>
    private async Task UseCertificateAsync(string certificate, string key)
    {
        lab.Settings["Kestrel:Endpoints:Https:Certificate:Path"] = certificate;
        lab.Settings["Kestrel:Endpoints:Https:Certificate:KeyPath"] = key;
        browser = await lab.SignInAsync();
    }

    /// <summary>寫入到期時間可指定的自備憑證；重複呼叫會取代同一個檔案。</summary>
    private (string Certificate, string Key) WriteCertificate(DateTimeOffset expires)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=custom", key, HashAlgorithmName.SHA256).CreateSelfSigned(expires.AddDays(-90), expires);
        return (lab.WriteSecret("tls.crt", certificate.ExportCertificatePem()), lab.WriteSecret("tls.key", key.ExportPkcs8PrivateKeyPem()));
    }

    /// <summary>以登入後的身分讀取。</summary>
    private async Task<JsonNode> GetAsync(string path) => (await browser.Http.GetFromJsonAsync<JsonNode>(path))!;
}
