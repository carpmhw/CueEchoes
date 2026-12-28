using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>以交付的映像與部署檔演練停機、重啟、升級失敗與回復。</summary>
[Trait("Category", "Deployment")]
public sealed class DeploymentTests(LabImage image) : IClassFixture<LabImage>, IAsyncLifetime
{
    private NtfyLab ntfy = null!;
    private DeploymentLab? admin;

    /// <summary>後台由各測試以不同方式部署。</summary>
    public async Task InitializeAsync() => ntfy = await NtfyLab.StartAsync();

    /// <summary>先移除後台，ntfy 的網路才能刪除。</summary>
    public async Task DisposeAsync()
    {
        if (admin is not null)
            await admin.DisposeAsync();
        await ntfy.DisposeAsync();
    }

    [Theory]
    [InlineData("", "192.168.1.10", "CUEECHOES_BIND")]
    [InlineData("192.168.1.10", "", "CUEECHOES_ADDRESS")]
    public async Task 新版範例缺少位址時指出欄位(string bind, string address, string missing)
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => DeploymentLab.ExampleConfigAsync(bind, address));
        Assert.Contains(missing, error.Message);
    }

    [Fact]
    public async Task 新版範例預設只發布內網HTTPS()
    {
        const string ip = "192.168.1.10";
        var service = await DeploymentLab.ExampleConfigAsync(ip, ip);
        var port = Assert.Single(service["ports"]!.AsArray())!;
        Assert.Equal(8443, (int)port["target"]!);
        Assert.Equal(ip, (string?)port["host_ip"]);
        Assert.Equal("8088", (string?)port["published"]);
        Assert.Equal("private", (string?)service["environment"]!["Access__AllowedSources"]);
        Assert.Equal("", (string?)service["environment"]!["Proxy__TrustedSources__0"]);
    }

    [Fact]
    public async Task 新版範例與舊同機代理設定切換後保留帳號與憑證()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true, fromExample: true);
        var direct = admin.Entrance;
        var settings = File.ReadAllText(admin.EnvironmentFile);
        var fingerprint = await admin.ReadFingerprintAsync();
        Assert.Contains(fingerprint, await admin.ComposeAsync("logs", "--no-color"));
        await admin.TrustCertificateAsync();
        Assert.Equal(204, await admin.RemoteSignInAsync(11, direct, admin.Password));
        File.Delete(Path.Combine(admin.SecretsDirectory, "admin-password"));
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--force-recreate");
        Assert.Equal(fingerprint, await admin.ReadFingerprintAsync());

        // 模擬沿用沒有指定入口的舊設定，不能依靠新版範例的位址或選檔。
        File.WriteAllLines(admin.EnvironmentFile, settings.Split('\n')
            .Where(line => !line.StartsWith("COMPOSE_FILE=") && !line.StartsWith("CUEECHOES_BIND=") && !line.StartsWith("CUEECHOES_ADDRESS=")));
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        Assert.Equal($"127.0.0.1:{admin.Port}", await admin.InspectAsync("{{range .HostConfig.PortBindings}}{{range .}}{{.HostIp}}:{{.HostPort}}{{end}}{{end}}"));
        await admin.StartProxyAsync();
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);

        File.WriteAllText(admin.EnvironmentFile, settings);
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        Assert.Equal(fingerprint, await admin.ReadFingerprintAsync());
        Assert.Equal(204, await admin.RemoteSignInAsync(11, direct, admin.Password));
    }

    [Fact]
    public async Task 秘密目錄留空時以日誌的設定碼完成首次設定再連接ntfy()
    {
        // 啟動時會等待健康檢查通過。
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true, fromExample: true, firstSetup: true);
        Assert.Empty(Directory.GetFiles(admin.SecretsDirectory));
        var code = Assert.Single(await admin.ReadSetupCodesAsync());
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SetUpAsync(code, admin.Password);
        Assert.False(await IsManageableAsync(browser));

        var started = await admin.InspectAsync("{{.State.StartedAt}}");
        await admin.SaveNtfyTokenAsync(ntfy);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.True(await IsManageableAsync(browser));
        Assert.Equal(started, await admin.InspectAsync("{{.State.StartedAt}}"));
        Assert.Contains("admin.setup", await browser.GetStringAsync("/api/audit"));
        await admin.AssertCleanLogsAsync();

        // 已有管理員，重建後不再產生設定碼。
        await admin.ComposeAsync("down");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        Assert.Empty(await admin.ReadSetupCodesAsync());
        await browser.SignInAsync(admin.Password);
        await admin.AssertCleanLogsAsync();
    }

    [Fact]
    public async Task 只能從Nginx以HTTPS使用且停止後台不影響通知()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name);
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
        Assert.True((bool)(await browser.GetFromJsonAsync<JsonNode>("/api/status"))!["manageable"]!);
        Assert.Contains("CueEchoes", await browser.GetStringAsync("/login"));
        Assert.Equal(image.Version, (string?)(await browser.GetFromJsonAsync<JsonNode>("/api/dashboard"))!["appVersion"]);
        Assert.Equal("v1.2.0-3-g0123abc", await admin.ReadBuildVersionAsync("v1.2.0-3-g0123abc"));
        // 用測試環境列管的隨機識別字，讓後續日誌檢查也涵蓋代理的查詢字串與來源頁。
        var marker = admin.NewPassword();
        using var export = new HttpRequestMessage(HttpMethod.Get, $"/api/audit/export?format=json&topic={marker}");
        export.Headers.Referrer = new Uri(admin.Entrance, $"/audit?topic={marker}");
        (await browser.SendAsync(export)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.MovedPermanently, (await browser.GetAsync(admin.PlainEntrance)).StatusCode);

        // 直接連到主機埠，或從 ntfy 所在的網路冒充代理，都不能使用。
        var direct = await browser.GetAsync($"http://127.0.0.1:{admin.Port}/api/session");
        Assert.Equal(HttpStatusCode.BadRequest, direct.StatusCode);
        Assert.False(direct.Headers.Contains("Set-Cookie"));
        Assert.Contains("400 Bad Request", await ntfy.TryFetchAsync("http://cueechoes:8080/api/session", "X-Forwarded-Proto: https", "X-Forwarded-For: 127.0.0.1"));

        Assert.Equal("1654 true [ALL] false", await admin.InspectAsync("{{.Config.User}} {{.HostConfig.ReadonlyRootfs}} {{.HostConfig.CapDrop}} {{.HostConfig.Privileged}}"));
        Assert.Equal("127.0.0.1 ", await admin.InspectAsync("{{range .HostConfig.PortBindings}}{{range .}}{{.HostIp}} {{end}}{{end}}") + " ");
        Assert.Equal(["/data true", "/keys true", "/run/secrets false"],
            (await admin.InspectAsync("{{range .Mounts}}{{.Destination}} {{.RW}}\n{{end}}")).Split('\n').Order());
        await admin.AssertCleanLogsAsync();

        // 與 P2 相同的來源與接收端。
        await ntfy.AddUserByCliAsync("nas-test", "user");
        await ntfy.RunCliAsync("access", "nas-test", "lab-nas", "write-only");
        var publisher = ntfy.WithToken(await ntfy.AddTokenByCliAsync("nas-test", "initial"));
        var phone = ntfy.Login("phone-test", await ntfy.AddUserByCliAsync("phone-test", "user"));
        await ntfy.RunCliAsync("access", "phone-test", "lab-nas", "read-only");
        await admin.ComposeAsync("stop");
        await Assert.ThrowsAsync<HttpRequestException>(() => browser.GetAsync($"http://127.0.0.1:{admin.Port}/healthz"));

        using var stream = new StreamReader(await phone.GetStreamAsync("/lab-nas/json"));
        Assert.Contains("\"open\"", await stream.ReadLineAsync());
        Assert.Equal("200", (await PublishAsync(publisher, "lab-nas", "後台停機中")).Result);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Assert.Equal("後台停機中", (string?)JsonNode.Parse((await stream.ReadLineAsync(timeout.Token))!)!["message"]);
        await ntfy.SaveReportAsync("deployment.jsonl");
    }

    /// <summary>直接讀取發布映像的摘要，避免只驗證 Compose 參數而漏掉組件預設值。</summary>
    [Theory]
    [InlineData("1.0.0")]
    [InlineData("v1.0.0")]
    [InlineData("0123abc")]
    [InlineData(null)]
    public async Task 映像保留明確版本且省略時不推測(string? version)
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name);
        await admin.DeployBuildAsync(version);
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
        var dashboard = await browser.GetFromJsonAsync<JsonObject>("/api/dashboard");
        Assert.True(dashboard!.ContainsKey("appVersion"));
        Assert.Equal(version, (string?)dashboard["appVersion"]);
    }

    /// <summary>用不同帳號確認兩種查詢都確實篩選，停機後仍要有診斷紀錄且不得洩漏來源頁。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Nginx稽核查詢與匯出在正常及停機時均保密(bool remote)
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: remote);
        var proxy = admin.Entrance;
        if (remote)
        {
            File.AppendAllText(admin.EnvironmentFile, $"\nCUEECHOES_TRUSTED_PROXY={admin.RemoteAddress(10)}/32\n");
            await admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "60");
            await admin.TrustCertificateAsync();
            proxy = await admin.StartRemoteProxyAsync();
        }
        using var browser = new AdminBrowser(proxy);
        await browser.SignInAsync(admin.Password);
        var query = admin.NewPassword();
        var export = admin.NewPassword();
        await CreateUserAsync(browser, query);
        await CreateUserAsync(browser, export);
        browser.DefaultRequestHeaders.Referrer = new Uri(proxy, $"/audit?account={admin.NewPassword()}");
        var searchUrl = $"/api/audit?account={query}";
        var exportUrl = $"/api/audit/export?format=json&account={export}";
        var plain = remote ? new Uri($"http://{proxy.Host}") : admin.PlainEntrance;
        Assert.Equal(HttpStatusCode.MovedPermanently, (await browser.GetAsync(new Uri(plain, searchUrl))).StatusCode);
        var result = await browser.GetFromJsonAsync<JsonNode>(searchUrl);
        Assert.Equal(query, (string?)Assert.Single(result!["entries"]!.AsArray())!["username"]);
        var download = await browser.GetFromJsonAsync<JsonArray>(exportUrl);
        Assert.Equal(export, (string?)Assert.Single(download!)!["username"]);
        await admin.AssertAuditLogsAsync(200);
        await admin.ComposeAsync("stop");
        foreach (var url in new[] { searchUrl, exportUrl })
            Assert.Equal(HttpStatusCode.BadGateway, (await browser.GetAsync(url)).StatusCode);
        await admin.AssertAuditLogsAsync(502);
    }

    [Fact]
    public async Task Nginx在容器內時經共用網路連入且不發布主機埠()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, sharedNetwork: true);

        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);

        Assert.Equal("map[]", await admin.InspectAsync("{{.HostConfig.PortBindings}}"));
        // 只信任 Nginx 的位址，不是整個共用網路。
        Assert.Contains("400 Bad Request", await admin.TryFetchFromProxyNetworkAsync());

        // 用戶端自己填的來源不能躲過登入限流。前面已登入一次。
        for (var i = 0; i < 5; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/session") { Content = JsonContent.Create(new { password = "wrong password" }) };
            request.Headers.Add("X-Forwarded-For", $"192.0.2.{i}");
            Assert.Equal(i < 4 ? HttpStatusCode.Unauthorized : HttpStatusCode.TooManyRequests, (await browser.SendAsync(request)).StatusCode);
        }
    }

    [Fact]
    public async Task 重新建立容器後帳號與稽核仍在且更換Token不必重啟()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name);
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
        await CreateUserAsync(browser, "before-restart");
        File.Delete(Path.Combine(admin.SecretsDirectory, "admin-password"));

        // 先移除再建立；直接重建會沿用匿名資料卷，看不出資料有沒有持久化。
        await admin.ComposeAsync("down");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");

        await browser.SignInAsync(admin.Password);
        Assert.Equal(["before-restart"], await ReadAuditAsync(browser));

        // 以新檔案取代，與編輯器或 mv 的行為相同。
        var token = Path.Combine(admin.SecretsDirectory, "ntfy-token");
        File.Move(token, token + ".old");
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(await IsManageableAsync(browser));
        File.Move(token + ".old", token);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.True(await IsManageableAsync(browser));
    }

    [Fact]
    public async Task 升級失敗後回復舊版且不影響ntfy的後續異動()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name);
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
        await CreateUserAsync(browser, "before-upgrade");

        // 平常的備份會恢復執行；升級前的備份保持停止。
        var started = await admin.InspectAsync("{{.State.StartedAt}}");
        await admin.DataAsync("backup", admin.BackupPath("daily"));
        Assert.Equal("true", await admin.InspectAsync("{{.State.Running}}"));
        Assert.NotEqual(started, await admin.InspectAsync("{{.State.StartedAt}}"));
        var keys = await admin.ComposeAsync("exec", "-T", "cueechoes", "ls", "/keys");
        var backup = admin.BackupPath("upgrade");
        await admin.DataAsync("backup", backup, "--keep-stopped");
        Assert.Equal("false", await admin.InspectAsync("{{.State.Running}}"));
        Assert.All(Directory.GetFiles(backup), file => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file)));

        var settings = File.ReadAllText(admin.EnvironmentFile);
        File.WriteAllText(admin.EnvironmentFile, settings.Replace(image.Name, await admin.BuildBrokenAsync(image.Name)));
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "20"));
        // 升級期間有人直接在 ntfy 新增帳號。
        await ntfy.AddUserByCliAsync("during-upgrade", "user");
        await ntfy.RunCliAsync("access", "during-upgrade", "lab-ups", "write-only");

        await admin.DataAsync("restore", backup);

        await browser.SignInAsync(admin.Password);
        Assert.Equal(["before-upgrade"], await ReadAuditAsync(browser));
        Assert.Equal(keys, await admin.ComposeAsync("exec", "-T", "cueechoes", "ls", "/keys"));
        var accounts = (await browser.GetFromJsonAsync<JsonNode>("/api/accounts"))!;
        var names = accounts["users"]!["lastValue"]!.AsArray().Select(u => (string)u!["username"]!).ToArray();
        Assert.Contains("before-upgrade", names);
        Assert.Contains("during-upgrade", names);
        Assert.Contains(accounts["access"]!["lastValue"]!["rules"]!.AsArray(), r => ((string?)r!["username"], (string?)r["topic"]) == ("during-upgrade", "lab-ups"));

        // 核對前只能唯讀；依提示改回設定與映像名稱後才恢復寫入。
        Assert.Equal(HttpStatusCode.Forbidden, (await PostUserAsync(browser, "too-early")).StatusCode);
        File.WriteAllText(admin.EnvironmentFile, settings);
        await DeploymentLab.DockerAsync("tag", File.ReadAllText(Path.Combine(backup, "image")).Trim(), image.Name);
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        await browser.SignInAsync(admin.Password);
        await CreateUserAsync(browser, "after-restore");

        // 被取代的資料是升級失敗時毀損的內容，仍要完整保存。
        var replaced = Assert.Single(Directory.GetDirectories(backup, "replaced-*"));
        Assert.Equal(["SHA256SUMS", "data.tar", "env", "image", "image-id", "keys.tar"], Directory.GetFiles(replaced).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains("broken", File.ReadAllText(Path.Combine(replaced, "data.tar")));
        await admin.AssertCleanLogsAsync();
    }

    [Fact]
    public async Task 備份不完整或失敗時後台維持執行()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name);
        // 停止後台並複製完資料才失敗。
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DataWithFailingChecksumAsync("backup", admin.BackupPath("failed")));
        Assert.Equal("healthy", await admin.InspectAsync("{{.State.Health.Status}}"));

        // 標籤被換成其他映像。
        var replaced = admin.BackupPath("replaced-image");
        await admin.DataAsync("backup", replaced);
        await DeploymentLab.DockerAsync("tag", await admin.BuildBrokenAsync(image.Name), File.ReadAllText(Path.Combine(replaced, "image")).Trim());
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DataAsync("restore", replaced));

        var backup = admin.BackupPath("damaged");
        await admin.DataAsync("backup", backup);
        var started = await admin.InspectAsync("{{.State.StartedAt}}");
        await File.AppendAllTextAsync(Path.Combine(backup, "data.tar"), "x");

        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DataAsync("restore", backup));
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.DataAsync("backup", backup));

        Assert.Equal(started, await admin.InspectAsync("{{.State.StartedAt}}"));
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
    }

    [Fact]
    public async Task 直接HTTPS時從其他主機以IP登入並依真實來源限制()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true);
        await admin.TrustCertificateAsync();
        await admin.ProtectCertificateKeyAsync();

        // 憑證驗證通過才會有回應，包含比對連線用的 IP。
        Assert.Equal(204, await admin.RemoteSignInAsync(11, admin.Entrance, admin.Password));
        var status = JsonNode.Parse((await admin.RemoteFetchAsync(11, new Uri(admin.Entrance, "/api/status"))).Body)!;
        Assert.True((bool)status["manageable"]!);

        // 只發布 HTTPS，且只綁定指定的位址。以 HTTP 連線得不到任何回應。
        Assert.Equal($"8443/tcp {admin.HostAddress}:{admin.Port} ",
            await admin.InspectAsync("{{range $port, $bindings := .HostConfig.PortBindings}}{{$port}} {{range $bindings}}{{.HostIp}}:{{.HostPort}} {{end}}{{end}}") + " ");
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.RemoteFetchAsync(11, new Uri($"http://{admin.HostAddress}:{admin.Port}/api/session")));

        // 每個來源各自計算登入次數，偽造標頭不能躲過。11 前面已登入一次。
        for (var i = 0; i < 5; i++)
            Assert.Equal(i < 4 ? 401 : 429, await admin.RemoteSignInAsync(11, admin.Entrance, "wrong password"));
        Assert.Equal(204, await admin.RemoteSignInAsync(10, admin.Entrance, admin.Password));

        // 重建後就看不到產生憑證當時的日誌，因此先檢查一次。
        await admin.AssertCleanLogsAsync();
        // 省略綁定位址時 Docker 也會監聽 IPv6，來源限制會失效，因此兩項都不能有預設值。
        Assert.Contains("CUEECHOES_BIND", await admin.CheckWithoutAsync("CUEECHOES_BIND"));
        Assert.Contains("CUEECHOES_ADDRESS", await admin.CheckWithoutAsync("CUEECHOES_ADDRESS"));

        File.AppendAllText(admin.EnvironmentFile, $"\nCUEECHOES_ALLOWED_SOURCES={admin.RemoteAddress(10)}/32\n");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "60");
        Assert.Equal(200, (await admin.RemoteFetchAsync(10, new Uri(admin.Entrance, "/api/session"))).Status);
        var denied = await admin.RemoteFetchAsync(11, new Uri(admin.Entrance, "/login"), ["-H", $"X-Forwarded-For: {admin.RemoteAddress(10)}"]);
        Assert.Equal(403, denied.Status);
        Assert.Contains("source-not-allowed", denied.Body);
        await admin.AssertCleanLogsAsync();
    }

    [Fact]
    public async Task 自簽憑證在重建與回復後沿用()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true);
        var fingerprint = await admin.ReadFingerprintAsync();
        Assert.Contains(fingerprint, await admin.ComposeAsync("logs", "--no-color"));

        await admin.ComposeAsync("down");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        Assert.Equal(fingerprint, await admin.ReadFingerprintAsync());

        var backup = admin.BackupPath("https");
        await admin.DataAsync("backup", backup);
        await admin.ComposeAsync("exec", "-T", "cueechoes", "rm", "-r", "/keys/https");
        await admin.ComposeAsync("restart");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        Assert.NotEqual(fingerprint, await admin.ReadFingerprintAsync());

        await admin.DataAsync("restore", backup);
        Assert.Equal(fingerprint, await admin.ReadFingerprintAsync());
    }

    [Fact]
    public async Task 更新自備憑證不必重啟且無法使用時拒絕啟動()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true);
        await admin.ComposeAsync("exec", "-T", "cueechoes", "rm", "-r", "/keys/https");
        var first = admin.WriteCustomCertificate();
        var settings = File.ReadAllText(admin.EnvironmentFile);
        File.WriteAllText(admin.EnvironmentFile, settings + "\nCUEECHOES_TLS_CERTIFICATE=/run/secrets/tls.crt\nCUEECHOES_TLS_KEY=/run/secrets/tls.key\n");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "60");
        Assert.Equal(first, await admin.ReadFingerprintAsync());

        var started = await admin.InspectAsync("{{.State.StartedAt}}");
        var second = admin.WriteCustomCertificate();
        // Kestrel 會先關閉再重新開啟端點，期間連線失敗時繼續等待；逾時仍不是新憑證才算失敗。
        var current = first;
        for (var attempt = 0; attempt < 40 && current != second; attempt++)
        {
            await Task.Delay(500);
            try
            {
                current = await admin.ReadFingerprintAsync();
            }
            catch (Exception e) when (e is SocketException or IOException)
            {
            }
        }
        Assert.Equal(second, current);
        Assert.Equal(started, await admin.InspectAsync("{{.State.StartedAt}}"));

        // 私鑰不符，以及檔名打錯。
        admin.WriteCustomCertificate(matching: false);
        await AssertRefusedAsync();
        admin.WriteCustomCertificate();
        File.WriteAllText(admin.EnvironmentFile, settings + "\nCUEECHOES_TLS_CERTIFICATE=/run/secrets/typo.crt\nCUEECHOES_TLS_KEY=/run/secrets/tls.key\n");
        await AssertRefusedAsync();

        async Task AssertRefusedAsync()
        {
            await admin.ComposeAsync("down");
            await Assert.ThrowsAsync<InvalidOperationException>(() => admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "15"));
            Assert.Contains("無法使用 HTTPS 憑證", await admin.ComposeAsync("logs", "--no-color"));
            Assert.DoesNotContain("https", await admin.ComposeAsync("run", "--rm", "--no-deps", "--entrypoint", "ls", "cueechoes", "-A", "/keys"));
        }
    }

    [Fact]
    public async Task 其他主機的Nginx驗證後台憑證並傳遞真實來源()
    {
        admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true);
        File.AppendAllText(admin.EnvironmentFile, $"\nCUEECHOES_TRUSTED_PROXY={admin.RemoteAddress(10)}/32\n");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "60");
        await admin.TrustCertificateAsync();
        var proxy = await admin.StartRemoteProxyAsync();
        const string trust = "/etc/nginx/certs/ntfy-admin.example.com.crt";

        // 兩個用戶端經由同一台 Nginx，登入次數仍分開計算。
        Assert.Equal(204, await admin.RemoteSignInAsync(11, proxy, admin.Password, trust));
        for (var i = 0; i < 5; i++)
            Assert.Equal(i < 4 ? 401 : 429, await admin.RemoteSignInAsync(11, proxy, "wrong password", trust));
        Assert.Equal(204, await admin.RemoteSignInAsync(10, proxy, admin.Password, trust));
        // 繞過 Nginx 並偽造標頭，仍依實際來源計算。
        Assert.Equal(429, await admin.RemoteSignInAsync(11, admin.Entrance, "wrong password"));

        File.AppendAllText(admin.EnvironmentFile, $"CUEECHOES_ALLOWED_SOURCES={admin.RemoteAddress(10)}/32\n");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "60");
        Assert.Equal(200, (await admin.RemoteFetchAsync(10, new Uri(proxy, "/api/session"), trust: trust)).Status);
        Assert.Equal(403, (await admin.RemoteFetchAsync(11, new Uri(proxy, "/api/session"), trust: trust)).Status);

        // 後台換成 Nginx 沒有信任的憑證。
        await admin.ComposeAsync("exec", "-T", "cueechoes", "rm", "-r", "/keys/https");
        await admin.ComposeAsync("restart");
        await admin.ComposeAsync("up", "-d", "--no-build", "--wait");
        Assert.Equal(502, (await admin.RemoteFetchAsync(10, new Uri(proxy, "/api/session"), trust: trust)).Status);
    }

    /// <summary>從後台建立帳號並確認成功。</summary>
    private static async Task CreateUserAsync(AdminBrowser browser, string username)
    {
        var response = await PostUserAsync(browser, username);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("succeeded", (string?)(await response.Content.ReadFromJsonAsync<JsonNode>())!["outcome"]);
    }

    /// <summary>送出建立帳號。</summary>
    private static Task<HttpResponseMessage> PostUserAsync(AdminBrowser browser, string username) =>
        browser.PostAsJsonAsync("/api/users", new { username, password = $"{username}-password" });

    /// <summary>操作紀錄中的帳號，由新到舊。</summary>
    private static async Task<string[]> ReadAuditAsync(AdminBrowser browser) =>
        [.. (await browser.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]!.AsArray().Select(e => (string)e!["username"]!)];

    /// <summary>後台能否使用管理 Token。</summary>
    private static async Task<bool> IsManageableAsync(AdminBrowser browser) => (bool)(await browser.GetFromJsonAsync<JsonNode>("/api/status"))!["manageable"]!;
}
