using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace CueEchoes.ContractTests.Lab;

/// <summary>要驗收的後台映像。由 verify-lab.sh 指定，否則從目前的原始碼建置，結束時移除。</summary>
public sealed class LabImage : IAsyncLifetime
{
    private readonly bool provided = Environment.GetEnvironmentVariable("CUEECHOES_LAB_IMAGE") is { Length: > 0 };

    public string Name { get; } = Environment.GetEnvironmentVariable("CUEECHOES_LAB_IMAGE") is { Length: > 0 } name
        ? name : $"cueechoes-lab:{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";

    /// <summary>建置映像。</summary>
    public Task InitializeAsync() => provided ? Task.CompletedTask : DeploymentLab.DockerAsync("build", "-q", "-t", Name, LabBase.Root);

    /// <summary>只移除本次建置的標籤。</summary>
    public Task DisposeAsync() => provided ? Task.CompletedTask : DeploymentLab.DockerAsync("image", "rm", Name);
}

/// <summary>
/// 以交付的 Compose、Nginx 範例與備份腳本部署後台，並連到隔離的 ntfy。
/// 只替換埠、網段與憑證路徑，結束時刪除所有資源。
/// </summary>
public sealed class DeploymentLab : LabBase
{
    private const string Nginx = "nginx:1.30.9-alpine@sha256:83cc137be6094da4a311e2882a048eb15d463ff06250f4c05dd611d27468bdce";

    // 目錄只有自己可讀，裡面的憑證目錄才可以開放給容器的執行身分，做法與部署手冊相同。
    private readonly string directory = Directory.CreateTempSubdirectory("cueechoes-deploy-").FullName;
    private readonly bool sharedNetwork;
    private readonly string proxyPrefix = $"10.{RandomNumberGenerator.GetInt32(100, 250)}.{RandomNumberGenerator.GetInt32(256)}";
    private readonly List<string> extraImages = [];

    /// <summary>只能經 StartAsync 建立。</summary>
    private DeploymentLab(NtfyLab ntfy, string image, bool sharedNetwork)
    {
        this.sharedNetwork = sharedNetwork;
        var prefix = $"10.{RandomNumberGenerator.GetInt32(100, 250)}.{RandomNumberGenerator.GetInt32(256)}";
        var environment = Path.Combine(directory, "env");
        File.WriteAllText(environment, $"""
            CUEECHOES_IMAGE={image}
            Ntfy__Url=http://ntfy
            Writes__CreateUser=true
            """);
        Variables["COMPOSE_PROJECT_NAME"] = $"cueechoes-lab-{RunId}-admin";
        Variables["COMPOSE_FILE"] = string.Join(':', new[] { "compose.yaml", sharedNetwork ? "compose.proxy-network.yaml" : null }
            .OfType<string>().Select(file => Path.Combine(Root, "deploy", file)));
        // 明確指定設定檔，才不會讀到開發者本機的 deploy/.env。
        Variables["COMPOSE_ENV_FILES"] = Variables["CUEECHOES_ENV_FILE"] = environment;
        Variables["CUEECHOES_SECRETS_DIR"] = SecretsDirectory;
        Variables["CUEECHOES_PORT"] = Port.ToString();
        Variables["CUEECHOES_SUBNET"] = $"{prefix}.0/29";
        Variables["CUEECHOES_GATEWAY"] = $"{prefix}.1";
        Variables["NTFY_NETWORK"] = ntfy.Network;
        if (sharedNetwork)
        {
            Variables["PROXY_NETWORK"] = ProxyName;
            Variables["CUEECHOES_TRUSTED_PROXY"] = $"{proxyPrefix}.10/32";
        }
        EnvironmentFile = environment;
    }

    /// <summary>後台發布在主機的埠。</summary>
    public int Port { get; } = FindFreePort();

    /// <summary>後台的設定檔，等同部署時的 .env。</summary>
    public string EnvironmentFile { get; }

    public string SecretsDirectory => Path.Combine(directory, "secrets");

    public string Password { get; private set; } = "";

    /// <summary>經由 Nginx 的 HTTPS 入口。</summary>
    public Uri Entrance { get; private set; } = null!;

    /// <summary>Nginx 的容器與共用網路使用同一個名稱。</summary>
    public string ProxyName => $"cueechoes-lab-{RunId}-nginx";

    /// <summary>準備憑證、啟動後台與 Nginx。sharedNetwork 代表 Nginx 也在容器網路內。</summary>
    public static async Task<DeploymentLab> StartAsync(NtfyLab ntfy, string image, bool sharedNetwork = false)
    {
        var lab = new DeploymentLab(ntfy, image, sharedNetwork);
        try
        {
            Directory.CreateDirectory(lab.SecretsDirectory);
            lab.Password = lab.NewPassword();
            File.WriteAllText(Path.Combine(lab.SecretsDirectory, "admin-password"), lab.Password);
            File.WriteAllText(Path.Combine(lab.SecretsDirectory, "ntfy-token"), lab.Protect(await ntfy.AddTokenByCliAsync(NtfyLab.AdminName, "cueechoes")));
            if (sharedNetwork)
                await lab.RunAsync(["network", "create", "--internal", "--subnet", $"{lab.proxyPrefix}.0/28", lab.ProxyName]);
            await lab.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "90");
            await lab.StartProxyAsync();
            return lab;
        }
        catch
        {
            await lab.DisposeAsync();
            throw;
        }
    }

    /// <summary>執行不含憑證的 docker 指令。</summary>
    public static async Task DockerAsync(params string[] arguments)
    {
        await using var runner = new Runner();
        await runner.ExecuteAsync(arguments);
    }

    /// <summary>操作後台的 Compose 專案。</summary>
    public Task<string> ComposeAsync(params string[] arguments) => RunAsync(["compose", .. arguments]);

    /// <summary>執行交付的備份腳本。</summary>
    public async Task<string> DataAsync(params string[] arguments)
    {
        using var output = new MemoryStream();
        await RunProgramAsync("bash", [Path.Combine(Root, "deploy/data.sh"), .. arguments], Stream.Null, output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>以必定失敗的 sha256sum 執行備份腳本，模擬最後一步才出錯。</summary>
    public async Task DataWithFailingChecksumAsync(params string[] arguments)
    {
        var tools = Directory.CreateDirectory(Path.Combine(directory, "failing-tools")).FullName;
        File.CreateSymbolicLink(Path.Combine(tools, "sha256sum"), "/bin/false");
        Variables["PATH"] = $"{tools}:{Environment.GetEnvironmentVariable("PATH")}";
        try
        {
            await DataAsync(arguments);
        }
        finally
        {
            Variables.Remove("PATH");
        }
    }

    /// <summary>本次的備份位置。</summary>
    public string BackupPath(string name) => Path.Combine(directory, name);

    /// <summary>建立一個會毀損資料庫並立即結束的新版本，模擬升級失敗。</summary>
    public async Task<string> BuildBrokenAsync(string image)
    {
        var name = $"cueechoes-lab:{RunId}-broken";
        await RunAsync(["build", "-q", "-t", name, "-"], $"FROM {image}\nENTRYPOINT [\"sh\", \"-c\", \"printf broken > /data/admin.db; rm -f /keys/*; exit 1\"]\n");
        extraImages.Add(name);
        return name;
    }

    /// <summary>從共用網路上的另一個容器連到後台，並冒充代理。</summary>
    public async Task<string> TryFetchFromProxyNetworkAsync() =>
        (await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(
            ["run", "--rm", "--network", ProxyName, "--entrypoint", "wget", Image, "-Y", "off", "-S", "-T", "5", "-O", "/dev/null",
             "--header", "X-Forwarded-Proto: https", "http://cueechoes:8080/api/session"]))).Message;

    /// <summary>後台容器的實際設定。</summary>
    public async Task<string> InspectAsync(string format) =>
        (await RunAsync(["inspect", "-f", format, (await ComposeAsync("ps", "-aq", "cueechoes")).Trim()])).Trim();

    /// <summary>確認所有容器日誌都沒有憑證。</summary>
    public async Task AssertCleanLogsAsync() => AssertNoSecrets("容器日誌", await CollectLogsAsync());

    /// <summary>保存遮罩後的日誌，再刪除容器、網路、資料卷、映像標籤與暫存檔。</summary>
    public override async ValueTask DisposeAsync()
    {
        try
        {
            await WriteArtifactAsync($"deployment-{RunId}.log", Mask(await CollectLogsAsync()));
        }
        finally
        {
            await RunAsync(["rm", "-f", ProxyName]);
            await ComposeAsync("down", "-v", "--remove-orphans", "--timeout", "5");
            if (sharedNetwork)
                await RunAsync(["network", "rm", "-f", ProxyName]);
            foreach (var file in Directory.GetFiles(directory, "image", SearchOption.AllDirectories))
                extraImages.Add(File.ReadAllText(file).Trim());
            foreach (var image in extraImages)
                await RunAsync(["image", "rm", image]);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>後台與 Nginx 的日誌。Nginx 還沒啟動就失敗時只有後台的部分。</summary>
    private async Task<string> CollectLogsAsync() =>
        await ComposeAsync("logs", "--no-color")
        + (await RunAsync(["ps", "-aq", "--filter", $"name=^{ProxyName}$"]) == "" ? "" : await RunAsync(["logs", ProxyName]));

    /// <summary>以交付的範例啟動 Nginx，並等到能從 HTTPS 入口連到後台。</summary>
    private async Task StartProxyAsync()
    {
        using var key = RSA.Create(2048);
        var certificate = new CertificateRequest("CN=ntfy-admin.example.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var (http, https) = (FindFreePort(), FindFreePort());
        var config = File.ReadAllText(Path.Combine(Root, "deploy/nginx/cueechoes.conf"));
        config = sharedNetwork
            ? Replace(config, "http://127.0.0.1:8088", "http://cueechoes:8080")
            : Replace(Replace(Replace(config, "listen 80;", $"listen 127.0.0.1:{http};"), "listen 443 ssl;", $"listen 127.0.0.1:{https} ssl;"), "127.0.0.1:8088", $"127.0.0.1:{Port}");
        var (configPath, certs) = (Path.Combine(directory, "nginx.conf"), Directory.CreateDirectory(Path.Combine(directory, "certs")).FullName);
        await File.WriteAllTextAsync(configPath, config);
        await File.WriteAllTextAsync(Path.Combine(certs, "ntfy-admin.example.com.crt"), certificate.ExportCertificatePem());
        await File.WriteAllTextAsync(Path.Combine(certs, "ntfy-admin.example.com.key"), key.ExportPkcs8PrivateKeyPem());

        // 內部網路不能發布埠，因此另外接上預設網路供測試連入。
        string[] network = sharedNetwork ? ["--network", "bridge", "-p", $"127.0.0.1:{https}:443"] : ["--network", "host"];
        await RunAsync(["create", "--name", ProxyName, .. network, "-v", $"{configPath}:/etc/nginx/conf.d/default.conf:ro", "-v", $"{certs}:/etc/nginx/certs:ro", Nginx]);
        if (sharedNetwork)
            await RunAsync(["network", "connect", "--ip", $"{proxyPrefix}.10", ProxyName, ProxyName]);
        await RunAsync(["start", ProxyName]);

        Entrance = new Uri($"https://127.0.0.1:{https}");
        PlainEntrance = new Uri($"http://127.0.0.1:{http}");
        using var browser = new AdminBrowser(Entrance);
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                (await browser.GetAsync(new Uri(Entrance, "/api/session"))).EnsureSuccessStatusCode();
                return;
            }
            catch (HttpRequestException) when (attempt < 40)
            {
                await Task.Delay(250);
            }
        }
    }

    /// <summary>Nginx 的 HTTP 入口，只在 Nginx 直接使用主機網路時可以連線。</summary>
    public Uri PlainEntrance { get; private set; } = null!;

    /// <summary>範例必須含有要替換的內容，避免範例改動後測試仍使用舊假設。</summary>
    private static string Replace(string text, string from, string to)
    {
        Assert.Contains(from, text);
        return text.Replace(from, to);
    }

    /// <summary>沒有隔離環境時使用的執行者。</summary>
    private sealed class Runner : LabBase
    {
        /// <summary>執行並丟棄輸出。</summary>
        public Task ExecuteAsync(string[] arguments) => RunAsync(arguments);

        /// <summary>沒有需要刪除的資源。</summary>
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
