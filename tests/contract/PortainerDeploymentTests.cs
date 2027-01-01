using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.ContractTests.Lab;

namespace CueEchoes.ContractTests;

/// <summary>
/// 以交付的 Compose 與指南中的指令演練 Portainer 部署。Portainer 網頁本身不在測試範圍，
/// 這裡以相同的檔名、環境變數檔與專案名稱執行 docker compose。
/// </summary>
[Trait("Category", "Deployment")]
public sealed class PortainerDeploymentTests(LabImage image) : IClassFixture<LabImage>
{
    private const string Required = """
        CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:v0.0.0
        CUEECHOES_STORAGE=/srv/cueechoes
        CUEECHOES_BIND=192.168.1.10
        CUEECHOES_ADDRESS=192.168.1.10
        NTFY_NETWORK=shared-ntfy
        Ntfy__Url=http://ntfy

        """;

    [Theory]
    [InlineData("CUEECHOES_IMAGE")]
    [InlineData("CUEECHOES_STORAGE")]
    [InlineData("CUEECHOES_BIND")]
    [InlineData("CUEECHOES_ADDRESS")]
    [InlineData("NTFY_NETWORK")]
    [InlineData("Ntfy__Url")]
    public async Task 缺少必填設定時指出名稱(string name)
    {
        var settings = string.Join('\n', Required.Split('\n').Where(line => !line.StartsWith(name + "=")));
        Assert.Contains(name, (await Assert.ThrowsAsync<InvalidOperationException>(() => DeploymentLab.StackConfigAsync(true, settings))).Message);
    }

    [Fact]
    public async Task 只發布內網HTTPS且秘密唯讀()
    {
        var service = (await DeploymentLab.StackConfigAsync(true, Required))["services"]!["cueechoes"]!;

        var port = Assert.Single(service["ports"]!.AsArray())!;
        Assert.Equal(("192.168.1.10", "8088", 8443), ((string?)port["host_ip"], (string?)port["published"], (int)port["target"]!));
        Assert.Equal("private", (string?)service["environment"]!["Access__AllowedSources"]);
        Assert.Equal("", (string?)service["environment"]!["Proxy__TrustedSources__0"]);
        Assert.Null(service["build"]);
        Assert.Equal(["/srv/cueechoes/data /data False", "/srv/cueechoes/keys /keys False", "/srv/cueechoes/secrets /run/secrets True"],
            service["volumes"]!.AsArray().Select(mount => $"{mount!["source"]} {mount["target"]} {(bool?)mount["read_only"] ?? false}"));
        // 部分 Compose 版本輸出設定時會省略 false，因此直接核對檔案。
        Assert.Equal(3, File.ReadLines(Path.Combine(PortainerGuide.Directory, "compose.yaml")).Count(line => line.Trim() == "create_host_path: false"));
    }

    /// <summary>除了預設值，也比對填入選用設定後的結果，才會發現其中一份漏接變數。</summary>
    [Theory]
    [InlineData("")]
    [InlineData("""
        CUEECHOES_PORT=9443
        CUEECHOES_SUBNET=172.31.99.0/29
        CUEECHOES_GATEWAY=172.31.99.1
        CUEECHOES_ALLOWED_SOURCES=192.168.1.0/24
        CUEECHOES_TRUSTED_PROXY=192.168.1.2/32
        CUEECHOES_TLS_CERTIFICATE=/run/secrets/tls.crt
        CUEECHOES_TLS_KEY=/run/secrets/tls.key
        Writes__ReadOnly=true
        Writes__CreateUser=true
        """)]
    public async Task 與直接HTTPS部署的共用設定一致(string options)
    {
        var direct = await DeploymentLab.SharedConfigAsync(false, Required + options);
        var stack = await DeploymentLab.SharedConfigAsync(true, Required + options);

        // 先確認取得了要保護的內容，否則兩邊都是空的也會通過。
        foreach (var item in new[] { "/read_only=true", "/cap_drop/0=ALL", "/security_opt/0=", "/healthcheck/test/", "/logging/options/max-size=", "/networks/default/gw_priority=", "/ipam/config/0/subnet=", "/volumes/2=/run/secrets True" })
            Assert.Contains(direct, line => line.Contains(item));
        string[] differences = [.. direct.Except(stack).Select(line => "只在直接 HTTPS：" + line), .. stack.Except(direct).Select(line => "只在 Portainer：" + line)];
        Assert.True(differences.Length == 0, string.Join('\n', differences));
    }

    [Fact]
    public async Task 依指南首次安裝後可調整設定並在重建後沿用()
    {
        await using var ntfy = await NtfyLab.StartAsync();
        await using var admin = await DeploymentLab.PreparePortainerAsync(ntfy, image.Name);

        // 資料夾不存在時指出路徑，也不會自動建立。
        Assert.Contains(admin.StorageDirectory, (await UpFailsAsync(admin)).Message);
        Assert.False(Directory.Exists(admin.StorageDirectory));

        // 擁有者有誤時指出路徑，也不會自動變更。先修正金鑰，才會輪到資料。
        var prepare = admin.GuideCommand("2. 準備資料夾");
        await admin.RunCommandAsync(prepare);
        foreach (var folder in new[] { "keys", "data" })
        {
            await admin.RunCommandAsync($"sudo chown 0:0 {admin.StorageDirectory}/{folder}");
            await UpFailsAsync(admin);
            Assert.Contains($"/{folder}", await admin.ComposeAsync("logs", "--no-color"));
            Assert.Equal("0", (await admin.RunCommandAsync($"stat -c %u {admin.StorageDirectory}/{folder}")).Trim());
            await admin.ComposeAsync("down");
            await admin.RunCommandAsync(prepare);
        }

        using var browser = await SetUpAsync(admin);
        var fingerprint = await admin.ReadFingerprintAsync();
        Assert.Contains(fingerprint, await admin.ComposeAsync("logs", "--no-color"));
        Assert.Equal($"{admin.HostAddress}:{admin.Port}", await admin.InspectAsync("{{range .HostConfig.PortBindings}}{{range .}}{{.HostIp}}:{{.HostPort}}{{end}}{{end}}"));
        await admin.ProtectCertificateKeyAsync();

        Assert.False(await IsManageableAsync(browser));
        var started = await admin.InspectAsync("{{.State.StartedAt}}");
        await admin.SaveNtfyTokenAsync(ntfy);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.True(await IsManageableAsync(browser));
        Assert.Equal(started, await admin.InspectAsync("{{.State.StartedAt}}"));
        await admin.AssertCleanLogsAsync();
        await admin.AssertCleanSettingsAsync();

        // 開放修改後帳號仍在。
        Assert.Equal(HttpStatusCode.Forbidden, await CreateUserAsync(browser, "too-early"));
        const string root = "/api/test-notifications";
        var initial = await browser.GetFromJsonAsync<JsonNode>(root + "/settings");
        Assert.Equal("unset", (string?)initial!["state"]);
        Assert.False((bool)initial["canVerify"]!);
        await File.AppendAllTextAsync(admin.EnvironmentFile,
            "Writes__CreateUser=true\nWrites__SetAccess=true\nWrites__CreateToken=true\nWrites__SendTest=true\n");
        await UpAsync(admin);
        await browser.SignInAsync(admin.Password);
        Assert.Equal(HttpStatusCode.OK, await CreateUserAsync(browser, "after-update"));
        var preview = await browser.PostAsJsonAsync(root + "/setup/plan", new
        {
            mode = "create", sender = "stack-send", receiver = "stack-receive", topics = new[] { "stack-test" }, days = 30, revision = 0,
        });
        var id = (string)(await preview.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["id"]!;
        var prefix = root + "/setup/" + id;
        (await browser.PostAsJsonAsync(root + "/setup/apply", new { planId = id, revision = 0, requestId = Guid.NewGuid() })).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync(prefix + "/verify", new { topic = "stack-test", revision = 1 })).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync(prefix + "/activate", new { revision = 2 })).EnsureSuccessStatusCode();
        await admin.AssertCleanLogsAsync();

        // 移除 Stack 後以相同的資料夾重建。
        await admin.ComposeAsync("down", "-v");
        await UpAsync(admin);
        Assert.Empty(await admin.ReadSetupCodesAsync());
        await browser.SignInAsync(admin.Password);
        Assert.Contains("after-update", await browser.GetStringAsync("/api/audit"));
        var sent = await browser.PostAsJsonAsync(root, new { topic = "stack-test" });
        Assert.True((bool)(await sent.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonNode>())!["received"]!);
        Assert.Equal(fingerprint, await admin.ReadFingerprintAsync());
        await admin.AssertCleanLogsAsync();
        await admin.AssertCleanSettingsAsync();
    }

    [Fact]
    public async Task 依指南備份並在升級失敗後回退()
    {
        await using var ntfy = await NtfyLab.StartAsync();
        await using var admin = await DeploymentLab.PreparePortainerAsync(ntfy, image.Name);
        await admin.RunCommandAsync(admin.GuideCommand("2. 準備資料夾"));
        await File.AppendAllTextAsync(admin.EnvironmentFile, "Writes__CreateUser=true\n");
        using var browser = await SetUpAsync(admin);
        await admin.SaveNtfyTokenAsync(ntfy);
        var fingerprint = await admin.ReadFingerprintAsync();
        Assert.Equal(HttpStatusCode.OK, await CreateUserAsync(browser, "before-backup"));

        var backup = await admin.BackUpByGuideAsync();
        Assert.Equal("exited", await admin.InspectAsync("{{.State.Status}}"));
        Assert.Equal(["SHA256SUMS", "data.tar", "image", "keys.tar"], Directory.GetFiles(backup).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(image.Name, File.ReadAllText(Path.Combine(backup, "image")).Trim());
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(backup));
        Assert.All(Directory.GetFiles(backup), file => Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file)));

        await admin.RunCommandAsync(admin.GuideCommand("備份", 1));
        await UpAsync(admin);
        await browser.SignInAsync(admin.Password);
        Assert.Equal(HttpStatusCode.OK, await CreateUserAsync(browser, "after-backup"));

        // 內容損壞時在停止容器與變更資料之前就結束。
        var restore = admin.GuideCommand("還原").Replace("cueechoes-backup-20270101-120000", Path.GetFileName(backup));
        Assert.NotEqual(admin.GuideCommand("還原"), restore);
        var started = await admin.InspectAsync("{{.State.StartedAt}}");
        var data = Path.Combine(backup, "data.tar");
        var original = await File.ReadAllBytesAsync(data);
        await File.WriteAllBytesAsync(data, [.. original, 0]);
        await Assert.ThrowsAsync<InvalidOperationException>(() => admin.RunCommandAsync(restore));
        Assert.Equal(("true", started), (await admin.InspectAsync("{{.State.Running}}"), await admin.InspectAsync("{{.State.StartedAt}}")));
        Assert.Empty(Directory.GetDirectories(backup));
        await File.WriteAllBytesAsync(data, original);

        // 憑證與資料都已改變，再升級到會毀損資料的版本。
        await admin.ComposeAsync("exec", "-T", "cueechoes", "rm", "-r", "/keys/https");
        await admin.ComposeAsync("restart");
        await UpAsync(admin);
        Assert.NotEqual(fingerprint, await admin.ReadFingerprintAsync());
        await admin.AssertCleanLogsAsync();
        var settings = await File.ReadAllTextAsync(admin.EnvironmentFile);
        await File.WriteAllTextAsync(admin.EnvironmentFile, settings.Replace(image.Name, await admin.BuildBrokenAsync(image.Name)));
        await UpFailsAsync(admin);

        await admin.RunCommandAsync(restore);
        Assert.Equal("exited", await admin.InspectAsync("{{.State.Status}}"));
        await File.WriteAllTextAsync(admin.EnvironmentFile, settings.Replace(image.Name, File.ReadAllText(Path.Combine(backup, "image")).Trim()) + "Writes__ReadOnly=true\n");
        await UpAsync(admin);

        Assert.Equal(image.Name, await admin.InspectAsync("{{.Config.Image}}"));
        await browser.SignInAsync(admin.Password);
        var audit = await browser.GetStringAsync("/api/audit");
        Assert.Contains("before-backup", audit);
        Assert.DoesNotContain("after-backup", audit);
        Assert.Equal(fingerprint, await admin.ReadFingerprintAsync());
        Assert.Equal(HttpStatusCode.Forbidden, await CreateUserAsync(browser, "read-only"));

        // 被取代的資料是升級失敗時毀損的內容，仍要完整保存。
        var replaced = Assert.Single(Directory.GetDirectories(backup));
        Assert.Contains("broken", File.ReadAllText(Path.Combine(replaced, "data.tar")));
        await admin.RunCommandAsync($"cd {replaced} && sha256sum --quiet --check SHA256SUMS");

        await File.WriteAllTextAsync(admin.EnvironmentFile, settings);
        await UpAsync(admin);
        await browser.SignInAsync(admin.Password);
        Assert.Equal(HttpStatusCode.OK, await CreateUserAsync(browser, "after-restore"));
        await admin.AssertCleanLogsAsync();
    }

    /// <summary>依畫面流程從日誌取得設定碼並建立管理員。</summary>
    private static async Task<AdminBrowser> SetUpAsync(DeploymentLab admin)
    {
        await UpAsync(admin);
        var browser = new AdminBrowser(admin.Entrance);
        await browser.SetUpAsync(Assert.Single(await admin.ReadSetupCodesAsync()), admin.Password);
        return browser;
    }

    /// <summary>等同在 Portainer 部署或更新 Stack，並等到健康檢查通過。</summary>
    private static Task<string> UpAsync(DeploymentLab admin) => admin.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "90");

    /// <summary>確認部署沒有成功，傳回原因。</summary>
    private static Task<InvalidOperationException> UpFailsAsync(DeploymentLab admin) =>
        Assert.ThrowsAsync<InvalidOperationException>(() => admin.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "20"));

    /// <summary>從後台建立帳號，傳回狀態碼。</summary>
    private static async Task<HttpStatusCode> CreateUserAsync(AdminBrowser browser, string username) =>
        (await browser.PostAsJsonAsync("/api/users", new { username, password = $"{username}-password" })).StatusCode;

    /// <summary>後台能否使用管理 Token。</summary>
    private static async Task<bool> IsManageableAsync(AdminBrowser browser) => (bool)(await browser.GetFromJsonAsync<JsonNode>("/api/status"))!["manageable"]!;
}
