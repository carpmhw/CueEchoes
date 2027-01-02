using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

/// <summary>
/// 以交付的 Compose 與 deploy/cloudflare-relay.md 的指令演練 Webhook 轉送的部署。Cloudflare、Tunnel 與手機都是模擬的，
/// 這裡通過不代表真正的 Access、cloudflared 或手機可以使用。
/// </summary>
[Trait("Category", "Deployment")]
public sealed class RelayDeploymentTests(LabImage image) : IClassFixture<LabImage>, IAsyncLifetime
{
    private const string Topic = "cloudflare";

    /// <summary>手冊列為可以繼續的權限：專用帳號只有一條唯寫規則，匿名使用者沒有任何權限。</summary>
    private const string DedicatedAccess = """
        user svc-cloudflare (role: user, tier: none)
        - write-only access to topic cloudflare
        user * (role: anonymous, tier: none)
        - no topic-specific permissions
        - no access to any (other) topics (server config)
        """;

    /// <summary>手冊中讀取目前模板的片段，測試其他模板時換掉。</summary>
    private string CurrentTemplate => $"template=$(docker exec {admin.ContainerName} printenv Relay__Cloudflare__Template)";

    private const string Passed = "\\A模式：.+\n沒有政策名稱：通過，訊息 ID \\w+\n最長的政策名稱：通過，訊息 ID \\w+\n\\z";

    private NtfyLab ntfy = null!;
    private DeploymentLab admin = null!;
    private AdminBrowser browser = null!;
    private HttpClient phone = null!;
    private string token = "";

    /// <summary>依手冊建立 svc-cloudflare 與模擬手機的帳號。指定位址，重建 ntfy 後才能在同一個埠恢復。</summary>
    public async Task InitializeAsync()
    {
        ntfy = await NtfyLab.StartAsync($"http://127.0.0.1:{LabBase.FindFreePort()}");
        await ntfy.AddUserByCliAsync("svc-cloudflare", "user");
        var access = PortainerGuide.Block("2. 建立 ntfy 帳號", file: "cloudflare-relay.md").Split('\n').Single(line => line.StartsWith("ntfy access "));
        await ntfy.RunCliAsync(access.Split(' ')[1..]);
        await ntfy.AddUserByCliAsync("phone", "user");
        await ntfy.RunCliAsync("access", "phone", Topic, "read-only");
        token = await ntfy.AddTokenByCliAsync("svc-cloudflare", "cueechoes-relay");
        phone = ntfy.WithToken(await ntfy.AddTokenByCliAsync("phone", "phone"));
    }

    /// <summary>先移除後台，ntfy 的網路才能刪除。</summary>
    public async Task DisposeAsync()
    {
        browser?.Dispose();
        if (admin is not null)
            await admin.DisposeAsync();
        await ntfy.DisposeAsync();
    }

    [Theory]
    [InlineData("")]
    [InlineData("""
        HOOKS_NETWORK=other-hooks
        Relay__Enabled=false
        Relay__Port=9081
        Relay__Cloudflare__Topic=other
        Relay__Cloudflare__Template=ce-cloudflare
        Writes__ReadOnly=true
        """)]
    public async Task 選配檔只增加開關與轉送網路(string options)
    {
        const string required = """
            CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:v0.0.0
            CUEECHOES_STORAGE=/srv/cueechoes
            CUEECHOES_BIND=192.168.1.10
            CUEECHOES_ADDRESS=192.168.1.10
            NTFY_NETWORK=shared-ntfy
            Ntfy__Url=http://ntfy

            """;
        foreach (var portainer in new[] { false, true })
        {
            var standard = await DeploymentLab.SharedConfigAsync(portainer, required + options);
            var relay = await DeploymentLab.SharedConfigAsync(portainer, required + options, relay: true);
            // 沒有選用時不需要新的網路，也不會開啟。
            Assert.DoesNotContain(standard, line => line.Contains("hooks") && !line.Contains("HOOKS_NETWORK") || line.EndsWith("Relay__Enabled=true"));
            // 已在設定檔指定開關時兩邊都有，因此不算差異。
            Assert.Equal(new[]
            {
                "/networks/hooks/external=true", $"/networks/hooks/name={(options.Length > 0 ? "other-hooks" : "cueechoes_hooks")}", "/services/cueechoes/networks/hooks=",
            }.Concat(options.Length > 0 ? [] : ["/services/cueechoes/environment/Relay__Enabled=true"]).Order(StringComparer.Ordinal), relay.Except(standard).Order(StringComparer.Ordinal));
            Assert.Empty(standard.Except(relay));
        }
        Assert.Equal(await DeploymentLab.SharedConfigAsync(false, required + options, relay: true), await DeploymentLab.SharedConfigAsync(true, required + options, relay: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 依手冊啟用後只開放收件路徑(bool portainer)
    {
        await StartAsync(portainer);
        Assert.Equal("disabled", (string?)(await ReadStatusAsync())["deployment"]);

        var secret = await EnableAsync();
        // 首次啟用是暫停，依手冊核對身分、權限與上限後才恢復，核對時不發送通知。
        Assert.Equal(503, (await admin.PostWebhookAsync(secret)).Status);
        Assert.Equal(("\"username\":\"svc-cloudflare\"\n\"role\":\"user\"", DedicatedAccess), await CheckIdentityAsync());
        var output = await admin.RunCommandAsync(LimitCommand(1));
        Assert.StartsWith("模式：純文字，ntfy 上限：4096\n", output);
        Assert.Matches(Passed, output);
        Assert.Empty(await ReadAsync());
        await ResumeAsync();
        output = await admin.RunCommandAsync(admin.RelayCommand("7. 隔離測試"));
        Assert.Equal(["沒有 Secret：HTTP/1.1 403", "正確的 Secret：HTTP/1.1 200", "管理路徑：HTTP/1.1 404"], output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var message = Assert.Single(await ReadAsync())!;
        Assert.Equal(("Cloudflare", "Hello World!"), ((string?)message["title"], (string?)message["message"]));
        Assert.Equal((string?)message["id"], (string?)(await ReadDeliveriesAsync()).Single()!["messageId"]);

        // 主機只發布原本的入口，轉送網路只有後台與 Tunnel，Tunnel 也碰不到 ntfy。
        Assert.Equal($"{admin.HostAddress}:{admin.Port}", await admin.InspectAsync("{{range .HostConfig.PortBindings}}{{range .}}{{.HostIp}}:{{.HostPort}}{{end}}{{end}}"));
        Assert.Equal([admin.ContainerName, admin.HooksName], (await admin.ReadNetworkAsync(admin.HooksName)).OrderBy(name => name == admin.HooksName));
        Assert.Equal(0, await admin.ProbeFromHooksAsync("http://ntfy/v1/health"));
        foreach (var path in new[] { "/", "/api/session", "/api/users", "/healthz", "/metrics", "/v1/webhooks/other" })
            Assert.Equal(404, await admin.ProbeFromHooksAsync("http://cueechoes:8081" + path, "-H", "cf-webhook-auth: unused", "-H", "Host: " + admin.Entrance.Authority));
        // 同一個網路碰得到管理埠，因此仍由登入與防偽擋下；管理埠也不接受事件。
        Assert.Equal(401, await admin.ProbeFromHooksAsync("https://cueechoes:8443/api/users"));
        Assert.Equal(401, await admin.ProbeFromHooksAsync("https://cueechoes:8443/api/relay/status"));
        Assert.Contains(await admin.ProbeFromHooksAsync("https://cueechoes:8443/v1/webhooks/cloudflare", "-X", "POST", "-H", "Content-Type: application/json", "-d", """{"text":"x"}"""), new[] { 401, 404, 405 });
        Assert.Single(await ReadAsync());

        // 監控只接受指定的來源，轉送網路不在其中。
        await ConfigureAsync("Metrics__Listen=0.0.0.0:9464", "Metrics__AllowedSources__0=192.168.254.1/32");
        Assert.Equal(403, await admin.ProbeFromHooksAsync("http://cueechoes:9464/metrics"));
        Assert.Equal(200, (await admin.PostWebhookAsync(secret)).Status);

        await admin.AssertCleanLogsAsync();
        await admin.AssertCleanSettingsAsync();
    }

    [Fact]
    public async Task 各部署分別重建後繼續轉送且停用後保留網路()
    {
        await StartAsync(portainer: false);
        var secret = await EnableAsync();
        await ResumeAsync();

        // 依序重建三邊，外部網路都在，也不必重新恢復。
        foreach (var recreate in new Func<Task>[]
        {
            async () => { await admin.ComposeAsync("down"); await UpAsync(); },
            ntfy.RecreateNtfyAsync,
            () => admin.StartTunnelAsync(),
        })
        {
            await recreate();
            Assert.Equal(200, (await admin.PostWebhookAsync(secret)).Status);
        }
        await browser.SignInAsync(admin.Password);

        // 後台停機時 Cloudflare 的通知中斷，其他服務照常直送；恢復後不補送。
        await ntfy.AddUserByCliAsync("pve-service", "user");
        await ntfy.RunCliAsync("access", "pve-service", Topic, "write-only");
        var service = ntfy.WithToken(await ntfy.AddTokenByCliAsync("pve-service", "pve"));
        await admin.ComposeAsync("stop");
        Assert.Contains((await admin.PostWebhookAsync(secret, "停機期間")).Status, new[] { 502, 504 });
        Assert.Equal("200", (await PublishAsync(service, Topic, "直送")).Result);
        await admin.ComposeAsync("start");
        await UpAsync();
        Assert.Equal(200, (await admin.PostWebhookAsync(secret, "恢復之後")).Status);
        Assert.Equal(["直送", "恢復之後"], (await ReadAsync()).Select(message => (string)message!["message"]!).TakeLast(2));

        // 停用後入口消失，網路與紀錄保留；刪除憑證不影響後台。
        await browser.SignInAsync(admin.Password);
        await PostAsync("pause");
        await admin.StartTunnelAsync(published: false);
        Assert.Equal(404, (await admin.PostWebhookAsync(secret)).Status);
        admin.UseRelayFiles(false);
        foreach (var file in new[] { "relay_cloudflare", "relay_ntfy_token" })
            File.Delete(Path.Combine(admin.SecretsDirectory, file));
        await UpAsync();
        await ntfy.RunCliAsync("token", "remove", "svc-cloudflare", token);
        Assert.Equal([admin.HooksName], await admin.ReadNetworkAsync(admin.HooksName));
        Assert.Equal(0, await admin.ProbeFromHooksAsync("http://cueechoes:8081/"));
        await browser.SignInAsync(admin.Password);
        Assert.Equal("disabled", (string?)(await ReadStatusAsync())["deployment"]);
        Assert.Equal(4, (await ReadDeliveriesAsync()).Count);
        Assert.Equal("200", (await PublishAsync(service, Topic, "停用之後")).Result);
        await admin.AssertCleanLogsAsync();
    }

    [Fact]
    public async Task 兩份憑證可以在不重新啟動的情況下輪替()
    {
        await StartAsync(portainer: true);
        var old = await EnableAsync();
        await ResumeAsync();
        var started = await admin.InspectAsync("{{.State.StartedAt}}");

        await PostAsync("pause");
        Assert.Equal(503, (await admin.PostWebhookAsync(old)).Status);
        var replacement = await ntfy.AddTokenByCliAsync("svc-cloudflare", "cueechoes-relay-2");
        var secret = await admin.SaveRelayCredentialsAsync(replacement);
        Assert.NotEqual(old, secret);
        await ResumeAsync();
        await ntfy.RunCliAsync("token", "remove", "svc-cloudflare", token);

        Assert.Equal(200, (await admin.PostWebhookAsync(secret)).Status);
        Assert.Equal(403, (await admin.PostWebhookAsync(old)).Status);
        Assert.Equal(started, await admin.InspectAsync("{{.State.StartedAt}}"));
        Assert.Single(await ReadAsync());
        await admin.AssertCleanLogsAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task 還原備份後改為暫停且須重新恢復(bool portainer)
    {
        await StartAsync(portainer);
        var secret = await EnableAsync();
        await ResumeAsync();
        Assert.Equal(200, (await admin.PostWebhookAsync(secret, "備份之前")).Status);

        // 備份當時正在轉送，還原後也不能直接送出。
        var settings = File.ReadAllText(admin.EnvironmentFile);
        var backup = admin.BackupPath("relay");
        if (portainer)
            backup = await admin.BackUpByGuideAsync();
        else
            await admin.DataAsync("backup", backup, "--keep-stopped");
        await UpAsync();
        Assert.Equal(200, (await admin.PostWebhookAsync(secret, "備份之後")).Status);
        if (portainer)
        {
            await admin.RunCommandAsync(admin.GuideCommand("還原").Replace("cueechoes-backup-20270101-120000", Path.GetFileName(backup)));
            File.WriteAllText(admin.EnvironmentFile, settings + "\nWrites__ReadOnly=true\n");
            await UpAsync();
        }
        else
            await admin.DataAsync("restore", backup);

        Assert.Equal(503, (await admin.PostWebhookAsync(secret)).Status);
        await browser.SignInAsync(admin.Password);
        Assert.Equal((true, true), ((bool)(await ReadStatusAsync())["readOnly"]!, (bool)(await ReadStatusAsync())["paused"]!));
        Assert.Equal(HttpStatusCode.Conflict, (await browser.PostAsync("/api/relay/resume", null)).StatusCode);

        // 解除唯讀不會自動恢復。
        File.WriteAllText(admin.EnvironmentFile, settings);
        await UpAsync();
        Assert.Equal(503, (await admin.PostWebhookAsync(secret)).Status);
        await browser.SignInAsync(admin.Password);
        await ResumeAsync();
        Assert.Equal(200, (await admin.PostWebhookAsync(secret, "重新恢復")).Status);

        // 還原前送出的訊息仍在 ntfy，後台的紀錄回到備份當時，被取代的資料留在備份目錄。
        Assert.Equal(["備份之前", "備份之後", "重新恢復"], (await ReadAsync()).Select(message => (string?)message!["message"]));
        Assert.Equal(2, (await ReadDeliveriesAsync()).Count);
        Assert.Single(Directory.GetDirectories(backup, "replaced-*"));
        await admin.AssertCleanLogsAsync();
    }

    /// <summary>從沒有轉送的正式版升級並啟用，再依手冊停用、還原升級前的備份，退回同一個版本。</summary>
    [Fact]
    public async Task 升級啟用後可以還原回舊版並保留新資料()
    {
        const string previous = "ghcr.io/carpmhw/cueechoes:v1.3.0@sha256:94eae5bd68747c7cfb7d74b7dfcd8bd04f8578976e98bdca8033c620e4401ce9";
        admin = await DeploymentLab.StartAsync(ntfy, previous, https: true);
        browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
        (await browser.PutAsJsonAsync("/api/topics/before-upgrade", new { description = "升級前登錄" })).EnsureSuccessStatusCode();
        var settings = File.ReadAllText(admin.EnvironmentFile);
        var backup = admin.BackupPath("upgrade");
        await admin.DataAsync("backup", backup, "--keep-stopped");

        File.WriteAllText(admin.EnvironmentFile, settings.Replace(previous, image.Name));
        await UpAsync();
        await browser.SignInAsync(admin.Password);
        Assert.Equal("disabled", (string?)(await ReadStatusAsync())["deployment"]);
        var secret = await EnableAsync();
        await ResumeAsync();
        Assert.Equal(200, (await admin.PostWebhookAsync(secret, "升級之後")).Status);

        await PostAsync("pause");
        await admin.StartTunnelAsync(published: false);
        admin.UseRelayFiles(false);
        await admin.DataAsync("restore", backup);

        await browser.SignInAsync(admin.Password);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/api/relay/status")).StatusCode);
        Assert.Contains("升級前登錄", await browser.GetStringAsync("/api/topics"));
        Assert.Equal(["升級之後"], (await ReadAsync()).Select(message => (string?)message!["message"]));
        // 升級後的投遞紀錄留在被取代的資料內。
        var replaced = Assert.Single(Directory.GetDirectories(backup, "replaced-*"));
        Assert.Contains("RelayDeliveries", File.ReadAllText(Path.Combine(replaced, "data.tar"), System.Text.Encoding.Latin1));
        await admin.AssertCleanLogsAsync();
    }

    /// <summary>檔案內容不同時，後台會接受管理帳號的 Token 與過寬的權限，只有手冊的核對看得出來。</summary>
    [Fact]
    public async Task 檔案比對看不出的身分與權限由手冊核對()
    {
        await StartAsync(portainer: false);
        await EnableAsync();

        await admin.SaveRelayCredentialsAsync(await ntfy.AddTokenByCliAsync(NtfyLab.AdminName, "another"));
        Assert.Null((string?)(await ReadStatusAsync())["problem"]);
        Assert.Equal($"\"username\":\"{NtfyLab.AdminName}\"\n\"role\":\"admin\"", (await CheckIdentityAsync()).Identity);

        await admin.SaveRelayCredentialsAsync(token);
        await ntfy.RunCliAsync("access", "svc-cloudflare", Topic, "read-write");
        await ntfy.RunCliAsync("access", "everyone", "other-*", "read-only");
        Assert.Null((string?)(await ReadStatusAsync())["problem"]);
        var (identity, access) = await CheckIdentityAsync();
        Assert.Contains("svc-cloudflare", identity);
        Assert.Contains("- read-write access to topic cloudflare", access);
        Assert.Contains("- read-only access to topic other-*", access);

        // 撤銷後沒有輸出，同樣要維持暫停。
        await ntfy.RunCliAsync("token", "remove", "svc-cloudflare", token);
        Assert.Equal("", (await CheckIdentityAsync()).Identity);
        Assert.Empty(await ReadAsync());
        await admin.AssertCleanLogsAsync();
    }

    /// <summary>長訊息測試只在臨時的 ntfy 進行，正式的 ntfy 不會收到通知，結束後不留下容器。</summary>
    [Fact]
    public async Task 手冊的長訊息測試能分辨上限與模板()
    {
        await StartAsync(portainer: false);
        ntfy.InstallTemplate("ce-cloudflare", File.ReadAllBytes(Path.Combine(LabBase.Root, "examples/notifications/ce-cloudflare.yml")));
        ntfy.InstallTemplate("ce-longer", "title: 'Cloudflare'\nmessage: '固定說明：{{ .text }}'\n"u8.ToArray());
        ntfy.InstallTemplate("ce-double", "title: 'Cloudflare'\nmessage: '{{ .text }} {{ .text }}'\n"u8.ToArray());

        foreach (var (limit, template, expected) in new[]
        {
            (2048, "", "停止，變成附件"), (2048, "ce-cloudflare", "停止，ntfy 拒絕"),
            (4096, "", null), (4096, "ce-cloudflare", null), (4096, "ce-longer", "停止，ntfy 拒絕"), (4096, "ce-double", "停止，ntfy 拒絕"),
            (8192, "", null), (8192, "ce-cloudflare", null),
        })
        {
            var output = await admin.RunCommandAsync(LimitCommand(1).Replace("limit=4096 ", $"limit={limit} ").Replace(CurrentTemplate, $"template={template}"));
            Assert.StartsWith($"模式：{(template.Length > 0 ? template : "純文字")}，ntfy 上限：{limit}\n", output);
            if (expected is null)
                Assert.Matches(Passed, output);
            else
                Assert.Contains($"沒有政策名稱：{expected}\n", output);
        }

        // 找不到模板時在發送之前結束，不會誤判為通過。
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => admin.RunCommandAsync(LimitCommand(1).Replace(CurrentTemplate, "template=missing")));
        Assert.Contains("missing.yml", failure.Message);
        Assert.Equal("", await admin.RunCommandAsync("docker ps -aq --filter name=cueechoes-limit-check-"));
        Assert.Empty(await ReadAsync());
    }

    /// <summary>上限寫在哪裡都要讀得出來，讀不到時也要看得出來，不能誤以為是預設值。</summary>
    [Fact]
    public async Task 手冊能讀出ntfy有效上限的各種來源()
    {
        await StartAsync(portainer: false);
        var name = ntfy.ContainerName + "-settings";
        // 第二項是 ntfy 啟動前的準備，第三項是 docker 的參數，第四項是 ntfy 的參數。
        foreach (var (expected, prepare, docker, serve) in new[]
        {
            (new[] { "啟動參數：", "環境變數：", "設定檔：grep: /etc/ntfy/server.yml: No such file or directory" }, "", "", ""),
            (["啟動參數：", "環境變數：NTFY_MESSAGE_SIZE_LIMIT=2048", "設定檔：message-size-limit: 2K"],
                "echo message-size-limit: 2K > /etc/ntfy/server.yml", "-e NTFY_MESSAGE_SIZE_LIMIT=2048", ""),
            (["啟動參數：--message-size-limit 8192", "環境變數：", "設定檔：grep: /etc/ntfy/server.yml: No such file or directory"], "", "--init", "--message-size-limit 8192"),
            // 等號寫法的下一個參數與這次核對無關，可能是秘密。
            (["啟動參數：--config=/tmp/other.yml", "環境變數：", "設定檔：grep: /etc/ntfy/server.yml: Permission denied"],
                "echo message-size-limit: 2K > /tmp/other.yml; touch /etc/ntfy/server.yml; chmod 0 /etc/ntfy/server.yml", "--cap-drop ALL", "--config=/tmp/other.yml --smtp-sender-pass=synthetic"),
        })
        {
            // 沒有準備步驟時沿用映像的進入點，第一個程序才會和實際部署相同。
            var (entry, command) = prepare.Length == 0 ? ("", $"serve {serve}") : ("--entrypoint sh", $"-c 'mkdir -p /etc/ntfy; {prepare}; exec ntfy serve {serve}'");
            await admin.RunCommandAsync($"image=$(docker inspect -f '{{{{.Image}}}}' {ntfy.ContainerName}); docker run -d --name {name} --network none {docker} {entry} $image {command}");
            try
            {
                await admin.RunCommandAsync($"for _ in $(seq 50); do docker exec {name} wget -Y off -q -O /dev/null http://127.0.0.1/v1/health && exit; sleep 0.2; done; exit 1");
                var output = await admin.RunCommandAsync(LimitCommand(0).Replace(ntfy.ContainerName, name));
                Assert.Equal(["版本：ntfy version 2.41.0", .. expected, ""], output.Split('\n').Select(line => line.TrimEnd()));
            }
            finally
            {
                await admin.RunCommandAsync($"docker rm -f {name}");
            }
        }
    }

    [Fact]
    public async Task 手冊的五種觀察可以從後台分辨()
    {
        await StartAsync(portainer: false);
        var secret = await EnableAsync();
        await ResumeAsync();

        // 在 Cloudflare 被擋下：得到 403，後台沒有任何紀錄。
        Assert.Equal(403, (await admin.PostWebhookAsync(secret, headers: "x-lab-block: 1")).Status);
        Assert.Equal((0, 0), (await ReadRefusedAsync(403), (await ReadDeliveriesAsync()).Count));

        // Secret 不符：同樣是 403，但次數增加。
        Assert.Equal(403, (await admin.PostWebhookAsync("wrong")).Status);
        Assert.Equal(403, (await admin.PostWebhookAsync("")).Status);
        Assert.Equal((2, 0), (await ReadRefusedAsync(403), (await ReadDeliveriesAsync()).Count));

        // ntfy 拒絕：502，紀錄留下 403 或 401。
        await ntfy.RunCliAsync("access", "--reset", "svc-cloudflare", Topic);
        Assert.Equal(502, (await admin.PostWebhookAsync(secret)).Status);
        await ntfy.RunCliAsync("access", "svc-cloudflare", Topic, "write-only");
        await ntfy.RunCliAsync("token", "remove", "svc-cloudflare", token);
        Assert.Equal(502, (await admin.PostWebhookAsync(secret)).Status);
        Assert.Equal([("rejected", 401), ("rejected", 403)], (await ReadDeliveriesAsync()).Select(item => ((string)item!["outcome"]!, (int)item["upstreamStatus"]!)));

        // Tunnel 連不到轉送：502，兩種紀錄都沒有增加。
        Assert.Equal(502, (await admin.PostWebhookAsync(secret, headers: "x-lab-port: 9999")).Status);
        Assert.Equal((2, 2), (await ReadRefusedAsync(403), (await ReadDeliveriesAsync()).Count));

        // 200 但手機沒有收到：訊息在 ntfy，讀取權限有問題。
        secret = await admin.SaveRelayCredentialsAsync(await ntfy.AddTokenByCliAsync("svc-cloudflare", "cueechoes-relay-2"));
        await ntfy.RunCliAsync("access", "phone", Topic, "deny");
        Assert.Equal(200, (await admin.PostWebhookAsync(secret)).Status);
        Assert.Equal("403/40301", (await SendAsync(phone, "GET", $"/{Topic}/json?poll=1&since=all")).Result);
        await ntfy.RunCliAsync("access", "phone", Topic, "read-only");
        Assert.Equal((string?)Assert.Single(await ReadAsync())!["id"], (string?)(await ReadDeliveriesAsync())[0]!["messageId"]);
        await admin.AssertCleanLogsAsync();
    }

    /// <summary>啟動還沒有開啟轉送的後台並登入。</summary>
    private async Task StartAsync(bool portainer)
    {
        if (!portainer)
            admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true);
        else
        {
            admin = await DeploymentLab.PreparePortainerAsync(ntfy, image.Name);
            await admin.RunCommandAsync(admin.GuideCommand("2. 準備資料夾"));
            await UpAsync();
        }
        browser = new AdminBrowser(admin.Entrance);
        if (!portainer)
        {
            await browser.SignInAsync(admin.Password);
            return;
        }
        await browser.SetUpAsync(Assert.Single(await admin.ReadSetupCodesAsync()), admin.Password);
        await admin.SaveNtfyTokenAsync(ntfy);
    }

    /// <summary>依手冊的步驟 3 到 5 開啟轉送，再接上模擬的 Tunnel。傳回 Secret。</summary>
    private async Task<string> EnableAsync()
    {
        var secret = await admin.PrepareRelayAsync(token);
        await UpAsync();
        await admin.StartTunnelAsync();
        await browser.SignInAsync(admin.Password);
        var status = await ReadStatusAsync();
        Assert.Equal(("listening", null, true), ((string?)status["deployment"], (string?)status["problem"], (bool)status["paused"]!));
        return secret;
    }

    /// <summary>執行手冊核對專用身分的兩段指令，傳回 Token 的帳號與 ntfy 列出的權限。</summary>
    private async Task<(string Identity, string Access)> CheckIdentityAsync()
    {
        var access = "";
        foreach (var line in PortainerGuide.Block("專用身分", 1, file: "cloudflare-relay.md").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            access += await ntfy.RunCliAsync(line.Split(' ')[1..]);
        return ((await admin.RunCommandAsync(admin.RelayCommand("專用身分"))).TrimEnd(), access.TrimEnd());
    }

    /// <summary>手冊核對訊息上限的指令，只換掉 ntfy 的容器名稱。</summary>
    private string LimitCommand(int index) => admin.RelayCommand("訊息上限", index).Replace("shared-ntfy-ntfy-1", ntfy.ContainerName);

    /// <summary>等同重新部署，並等到健康檢查通過。</summary>
    private Task UpAsync() => admin.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "90");

    /// <summary>加入部署設定並重建容器。</summary>
    private async Task ConfigureAsync(params string[] settings)
    {
        await File.AppendAllTextAsync(admin.EnvironmentFile, "\n" + string.Join('\n', settings) + "\n");
        await UpAsync();
    }

    /// <summary>管理員確認後恢復轉送。</summary>
    private Task ResumeAsync() => PostAsync("resume");

    /// <summary>暫停或恢復，失敗時直接結束測試。</summary>
    private async Task PostAsync(string action) => (await browser.PostAsync($"/api/relay/{action}", null)).EnsureSuccessStatusCode();

    /// <summary>後台的轉送狀態。</summary>
    private async Task<JsonNode> ReadStatusAsync() => (await browser.GetFromJsonAsync<JsonNode>("/api/relay/status"))!;

    /// <summary>入口以指定狀態碼拒絕的次數。</summary>
    private async Task<int> ReadRefusedAsync(int status) => (int?)(await ReadStatusAsync())["refusals"]!["counts"]![status.ToString()] ?? 0;

    /// <summary>投遞紀錄，由新到舊。</summary>
    private async Task<JsonArray> ReadDeliveriesAsync() => (await browser.GetFromJsonAsync<JsonNode>("/api/relay/deliveries"))!["items"]!.AsArray();

    /// <summary>手機能看到的所有訊息，由舊到新。</summary>
    private async Task<JsonArray> ReadAsync() => (await SendAsync(phone, "GET", $"/{Topic}/json?poll=1&since=all")).Body!.AsArray();
}
