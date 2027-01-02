using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace CueEchoes.ContractTests.Lab;

/// <summary>要驗收的後台映像。由 verify-lab.sh 指定，否則從目前的原始碼建置，結束時移除。</summary>
public sealed class LabImage : IAsyncLifetime
{
    private readonly bool provided = Environment.GetEnvironmentVariable("CUEECHOES_LAB_IMAGE") is { Length: > 0 };

    public string Name { get; } = Environment.GetEnvironmentVariable("CUEECHOES_LAB_IMAGE") is { Length: > 0 } name
        ? name : $"cueechoes-lab:{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6))}";

    /// <summary>建置時指定的版本。使用現成的映像時由 verify-lab.sh 一併告知，沒有告知就代表映像沒有記錄版本。</summary>
    public string? Version { get; } = Environment.GetEnvironmentVariable("CUEECHOES_VERSION") is { Length: > 0 } version ? version
        : Environment.GetEnvironmentVariable("CUEECHOES_LAB_IMAGE") is { Length: > 0 } ? null : "lab-build";

    /// <summary>建置映像。</summary>
    public Task InitializeAsync() => provided ? Task.CompletedTask
        : DeploymentLab.DockerAsync("build", "-q", "--build-arg", $"CUEECHOES_VERSION={Version}", "-t", Name, LabBase.Root);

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
    private readonly bool portainer;
    private readonly string proxyPrefix = $"10.{RandomNumberGenerator.GetInt32(100, 250)}.{RandomNumberGenerator.GetInt32(256)}";
    private readonly List<string> extraImages = [];

    /// <summary>複製交付檔案讓 Compose 自行選檔，不接觸開發者的 .env。</summary>
    private static string CopyExample(string target, string bind, string address)
    {
        foreach (var file in new[] { "compose.yaml", "compose.https.yaml", "compose.proxy-network.yaml", "compose.relay.yaml" })
            File.Copy(Path.Combine(Root, "deploy", file), Path.Combine(target, file));
        var settings = File.ReadAllText(Path.Combine(Root, "deploy", ".env.example"));
        return Replace(Replace(settings, "\nCUEECHOES_BIND=\n", $"\nCUEECHOES_BIND={bind}\n"),
            "\nCUEECHOES_ADDRESS=\n", $"\nCUEECHOES_ADDRESS={address}\n");
    }

    /// <summary>只解析設定，不占用預設埠，也不啟動未填妥位址的服務。</summary>
    public static async Task<JsonNode> ExampleConfigAsync(string bind, string address)
    {
        var target = Directory.CreateTempSubdirectory("cueechoes-example-");
        try
        {
            File.WriteAllText(Path.Combine(target.FullName, ".env"), CopyExample(target.FullName, bind, address));
            await using var runner = new Runner();
            return await runner.ConfigAsync(target.FullName);
        }
        finally
        {
            target.Delete(true);
        }
    }

    /// <summary>
    /// 解析 Portainer 或直接 HTTPS 的交付檔，傳回可比對的共用設定，每行是一項「路徑=值」。
    /// 只排除允許不同的部分：映像來源、環境變數檔帶入的部署選項，以及掛載來源。
    /// </summary>
    public static async Task<string[]> SharedConfigAsync(bool portainer, string settings, bool relay = false)
    {
        var config = await StackConfigAsync(portainer, settings, relay);
        config.Remove("volumes");
        var service = config["services"]!["cueechoes"]!.AsObject();
        service.Remove("image");
        service.Remove("build");
        service["volumes"] = new JsonArray([.. service["volumes"]!.AsArray()
            .Select(mount => (JsonNode)$"{mount!["target"]} {(bool?)mount["read_only"] ?? false}").OrderBy(mount => (string?)mount)]);
        var environment = service["environment"]!.AsObject();
        foreach (var name in environment.Select(pair => pair.Key).Where(name => name.StartsWith("CUEECHOES_") || name is "COMPOSE_FILE" or "NTFY_NETWORK" or "HOOKS_NETWORK").ToArray())
            environment.Remove(name);
        return [.. Flatten(config, "")];

        static IEnumerable<string> Flatten(JsonNode? node, string path) => node switch
        {
            JsonObject map => map.SelectMany(pair => Flatten(pair.Value, $"{path}/{pair.Key}")),
            JsonArray list => list.SelectMany((item, i) => Flatten(item, $"{path}/{i}")),
            _ => [$"{path}={node}"],
        };
    }

    /// <summary>以相同的設定值解析其中一種交付檔，不啟動服務。Portainer 會把畫面上的環境變數寫成 stack.env。</summary>
    public static async Task<JsonObject> StackConfigAsync(bool portainer, string settings, bool relay = false)
    {
        var target = Directory.CreateTempSubdirectory("cueechoes-stack-");
        try
        {
            if (portainer)
                CopyStack(target.FullName, relay);
            else
            {
                CopyExample(target.FullName, "", "");
                settings = $"COMPOSE_FILE=compose.yaml:compose.https.yaml{(relay ? ":compose.relay.yaml" : "")}\n" + settings;
            }
            var file = Path.Combine(target.FullName, portainer ? "stack.env" : ".env");
            File.WriteAllText(file, settings);
            await using var runner = new Runner();
            return await runner.StackAsync(target.FullName, file);
        }
        finally
        {
            target.Delete(true);
        }
    }

    /// <summary>檔名與 Portainer 儲存 Web editor 內容時相同。</summary>
    private static void CopyStack(string target, bool relay = false) =>
        File.Copy(Path.Combine(PortainerGuide.Directory, relay ? "compose.relay.yaml" : "compose.yaml"), Path.Combine(target, "docker-compose.yml"), overwrite: true);

    /// <summary>首次安裝讓 Compose 從臨時目錄讀取 .env，其餘案例保留明確選檔以配合備份腳本。</summary>
    private DeploymentLab(NtfyLab ntfy, string image, bool sharedNetwork, bool https, bool fromExample, bool portainer = false)
    {
        this.sharedNetwork = sharedNetwork;
        this.portainer = portainer;
        var prefix = $"10.{RandomNumberGenerator.GetInt32(100, 250)}.{RandomNumberGenerator.GetInt32(256)}";
        Variables["COMPOSE_PROJECT_NAME"] = $"cueechoes-lab-{RunId}-admin";
        if (portainer)
        {
            Entrance = new Uri($"https://{HostAddress}:{Port}");
            DeploymentDirectory = Directory.CreateDirectory(Path.Combine(directory, "stack")).FullName;
            CopyStack(DeploymentDirectory);
            EnvironmentFile = Variables["COMPOSE_ENV_FILES"] = Path.Combine(DeploymentDirectory, "stack.env");
            var stack = Replace(PortainerGuide.Block("3. 建立 Stack", language: "text"), "192.168.1.10", HostAddress);
            stack = Replace(stack, "ghcr.io/carpmhw/cueechoes:<版本>", image);
            stack = Replace(stack, "NTFY_NETWORK=shared-ntfy", $"NTFY_NETWORK={ntfy.Network}");
            stack = Replace(stack, "/srv/cueechoes", StorageDirectory);
            File.WriteAllText(EnvironmentFile, stack + $"CUEECHOES_PORT={Port}\nCUEECHOES_SUBNET={prefix}.0/29\nCUEECHOES_GATEWAY={prefix}.1\n");
            // 資料夾由容器的執行身分擁有。以容器內的 root 代替 sudo，測試不需要主機的管理權限，且只碰得到本次的暫存目錄。
            var tools = Directory.CreateDirectory(Path.Combine(directory, "tools")).FullName;
            File.WriteAllText(Path.Combine(tools, "sudo"), $"""
                #!/bin/sh
                exec docker run --rm -i --name "cueechoes-lab-{RunId}-sudo-$$" --user 0 --network none -v "{directory}:{directory}" --entrypoint "" {image} "$@"

                """);
            File.SetUnixFileMode(Path.Combine(tools, "sudo"), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            Variables["PATH"] = $"{tools}:{Environment.GetEnvironmentVariable("PATH")}";
            return;
        }
        Variables["CUEECHOES_SECRETS_DIR"] = SecretsDirectory;
        Variables["CUEECHOES_SUBNET"] = $"{prefix}.0/29";
        Variables["CUEECHOES_GATEWAY"] = $"{prefix}.1";
        if (https)
            Entrance = new Uri($"https://{HostAddress}:{Port}");
        if (fromExample)
        {
            DeploymentDirectory = directory;
            EnvironmentFile = Path.Combine(directory, ".env");
            var settings = CopyExample(directory, HostAddress, HostAddress);
            settings = Replace(settings, "CUEECHOES_IMAGE=ghcr.io/carpmhw/cueechoes:latest", $"CUEECHOES_IMAGE={image}");
            settings = Replace(settings, "NTFY_NETWORK=shared-ntfy", $"NTFY_NETWORK={ntfy.Network}");
            File.WriteAllText(EnvironmentFile, Replace(settings, "CUEECHOES_PORT=8088", $"CUEECHOES_PORT={Port}"));
            return;
        }
        EnvironmentFile = Path.Combine(directory, "env");
        File.WriteAllText(EnvironmentFile, $"""
            CUEECHOES_IMAGE={image}
            Ntfy__Url=http://ntfy
            Writes__CreateUser=true
            """);
        Variables["COMPOSE_FILE"] = string.Join(':', new[] { "compose.yaml", sharedNetwork ? "compose.proxy-network.yaml" : https ? "compose.https.yaml" : null }
            .OfType<string>().Select(file => Path.Combine(Root, "deploy", file)));
        // 明確指定設定檔，才不會讀到開發者本機的 deploy/.env。
        Variables["COMPOSE_ENV_FILES"] = Variables["CUEECHOES_ENV_FILE"] = EnvironmentFile;
        Variables["CUEECHOES_PORT"] = Port.ToString();
        Variables["NTFY_NETWORK"] = ntfy.Network;
        if (sharedNetwork)
        {
            Variables["PROXY_NETWORK"] = ProxyName;
            Variables["CUEECHOES_TRUSTED_PROXY"] = $"{proxyPrefix}.10/32";
        }
        if (https)
            Variables["CUEECHOES_BIND"] = Variables["CUEECHOES_ADDRESS"] = HostAddress;
    }

    /// <summary>後台發布在主機的埠。</summary>
    public int Port { get; } = FindFreePort();

    /// <summary>後台的設定檔，等同部署時的 .env。</summary>
    public string EnvironmentFile { get; }
    public IReadOnlyDictionary<string, string> ComposeEnvironment => Variables;

    /// <summary>後台的容器名稱，由 Compose 依專案名稱決定。</summary>
    public string ContainerName => Variables["COMPOSE_PROJECT_NAME"] + "-cueechoes-1";

    /// <summary>Portainer 部署的主機資料夾，由指南的指令建立。</summary>
    public string StorageDirectory => Path.Combine(directory, "storage");

    /// <summary>指南的指令區塊，只換掉容器名稱、資料夾與備份位置。</summary>
    public string GuideCommand(string heading, int index = 0) => PortainerGuide.Block(heading, index)
        .Replace("cueechoes-cueechoes-1", ContainerName).Replace("/srv/cueechoes", StorageDirectory).Replace("~/", directory + "/");

    /// <summary>照指南執行指令並傳回輸出，沒有終端機。</summary>
    public async Task<string> RunCommandAsync(string command, string input = "")
    {
        using var output = new MemoryStream();
        await RunProgramAsync("bash", ["-c", command], new MemoryStream(Encoding.UTF8.GetBytes(input)), output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>依指南備份，傳回這次建立的目錄。後台會保持停止。</summary>
    public async Task<string> BackUpByGuideAsync()
    {
        var before = Directory.GetDirectories(directory, "cueechoes-backup-*");
        await RunCommandAsync(GuideCommand("備份"));
        return Assert.Single(Directory.GetDirectories(directory, "cueechoes-backup-*").Except(before));
    }

    /// <summary>復原容器只在提示輸入時存在，於此時查核實際隔離設定。</summary>
    public async Task CheckRecoveryAsync()
    {
        var name = (portainer ? ContainerName : Variables["COMPOSE_PROJECT_NAME"]) + "-recovery";
        var details = await RunAsync(["inspect", name]);
        AssertNoSecrets("復原容器", details);
        var data = JsonNode.Parse(details)![0]!;
        Assert.Equal("none", (string?)data["HostConfig"]!["NetworkMode"]);
        Assert.Equal("1654", (string?)data["Config"]!["User"]);
        var mount = Assert.Single(data["Mounts"]!.AsArray())!;
        Assert.Equal("/data", (string?)mount["Destination"]);
        if (portainer)
            Assert.Equal(Path.Combine(StorageDirectory, "data"), (string?)mount["Source"]);
    }

    /// <summary>預建的轉送網路，只有後台與模擬的 Tunnel 加入。模擬 Tunnel 的容器使用同一個名稱。</summary>
    public string HooksName => $"cueechoes-lab-{RunId}-hooks";

    /// <summary>轉送手冊的指令區塊，只換掉容器、網路與檔案位置。</summary>
    public string RelayCommand(string heading, int index = 0) => PortainerGuide.Block(heading, index, file: "cloudflare-relay.md")
        .Replace("cueechoes-cueechoes-1", ContainerName).Replace("cueechoes_hooks", HooksName)
        .Replace("/srv/cueechoes/secrets", SecretsDirectory).Replace("secrets/cueechoes/", SecretsDirectory + "/");

    /// <summary>依手冊建立網路與兩份憑證，再換成轉送的交付檔，尚未重新部署。傳回 Secret。</summary>
    public async Task<string> PrepareRelayAsync(string token)
    {
        await RunCommandAsync(RelayCommand("3. 建立網路"));
        var secret = await SaveRelayCredentialsAsync(token);
        UseRelayFiles(true);
        await File.AppendAllTextAsync(EnvironmentFile, $"\nHOOKS_NETWORK={HooksName}\n");
        return secret;
    }

    /// <summary>依手冊產生新的 Secret 並存入 Token，傳回 Secret。輪替時也使用這個步驟。</summary>
    public async Task<string> SaveRelayCredentialsAsync(string token)
    {
        await RunCommandAsync(RelayCommand("4. 準備憑證", portainer ? 1 : 0), Protect(token) + "\n");
        return Protect((await RunCommandAsync($"{(portainer ? "sudo " : "")}cat {SecretsDirectory}/relay_cloudflare")).Trim());
    }

    /// <summary>選用或移除轉送的交付檔，等同修改 COMPOSE_FILE 或取代 Stack 的內容。</summary>
    public void UseRelayFiles(bool relay)
    {
        if (portainer)
            CopyStack(DeploymentDirectory!, relay);
        else
            Variables["COMPOSE_FILE"] = Variables["COMPOSE_FILE"].Replace(":" + RelayFile, "") + (relay ? ":" + RelayFile : "");
    }

    private static readonly string RelayFile = Path.Combine(Root, "deploy/compose.relay.yaml");

    /// <summary>
    /// 啟動模擬的 Tunnel：接在轉送網路，只把指定路徑送到 8081，其他路徑回應 404。x-lab-block 模擬在 Cloudflare 被擋下，
    /// x-lab-port 模擬服務的埠填錯。published 為 false 代表已刪除公開路由。它不能證明真正的 cloudflared 或 Access 的行為。
    /// </summary>
    public async Task StartTunnelAsync(bool published = true)
    {
        await RunAsync(["rm", "-f", HooksName]);
        // 啟動前就放好設定。啟動後才重新載入時，最初的請求可能由映像預設的網站回應。
        var config = """
            map $http_x_lab_port $origin_port { default 8081; "~^\d+$" $http_x_lab_port; }
            server {
                listen 80;
                resolver 127.0.0.11 valid=1s;
                location = /v1/webhooks/cloudflare {
                    if ($http_x_lab_block) { return 403; }
                    proxy_connect_timeout 3s;
                    proxy_pass http://cueechoes:$origin_port;
                }
                location / { return 404; }
            }
            """;
        await RunAsync(["run", "-d", "--name", HooksName, "--network", HooksName, "-e", $"CONFIG={(published ? config : "server { listen 80; location / { return 404; } }")}", Nginx,
            "sh", "-c", "printf '%s' \"$CONFIG\" > /etc/nginx/conf.d/default.conf && exec nginx -g 'daemon off;'"]);
        await RunAsync(["exec", HooksName, "curl", "-sS", "-o", "/dev/null", "--retry", "20", "--retry-delay", "1", "--retry-connrefused", "http://127.0.0.1/"]);
    }

    /// <summary>經由模擬的 Tunnel 送出事件，傳回狀態碼與內容。Secret 由標準輸入傳入，不出現在程序參數。</summary>
    public async Task<(int Status, string Body)> PostWebhookAsync(string secret, string text = "Hello World!", params string[] headers)
    {
        var output = await RunAsync(["exec", "-i", HooksName, "curl", "-sS", "-m", "15", "-w", "\n%{http_code}", "-H", "@-", "-H", "Content-Type: application/json",
            .. headers.SelectMany(header => new[] { "-H", header }), "-d", new JsonObject { ["text"] = text }.ToJsonString(), "http://127.0.0.1/v1/webhooks/cloudflare"], $"cf-webhook-auth: {secret}\n");
        var end = output.LastIndexOf('\n');
        return (int.Parse(output[(end + 1)..]), output[..end]);
    }

    /// <summary>從轉送網路直接連到後台的任一埠，傳回狀態碼；連不上時傳回 0。用來確認同一個網路沒有多出其他權限。</summary>
    public async Task<int> ProbeFromHooksAsync(string url, params string[] options) =>
        int.Parse((await RunAsync(["exec", HooksName, "sh", "-c", "curl -ksS -m 5 -o /dev/null -w '%{http_code}' \"$@\" 2> /dev/null || true", "probe", .. options, url])).Trim());

    /// <summary>指定的網路目前接著哪些容器。</summary>
    public async Task<string[]> ReadNetworkAsync(string network) =>
        [.. (await RunAsync(["network", "inspect", "-f", "{{range .Containers}}{{println .Name}}{{end}}", network])).Split('\n', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal)];

    public string SecretsDirectory => portainer ? Path.Combine(StorageDirectory, "secrets") : Path.Combine(directory, "secrets");

    public string Password { get; private set; } = "";

    /// <summary>經由 Nginx 的 HTTPS 入口。</summary>
    public Uri Entrance { get; private set; } = null!;

    /// <summary>Nginx 的容器與共用網路使用同一個名稱。</summary>
    public string ProxyName => $"cueechoes-lab-{RunId}-nginx";

    /// <summary>模擬其他主機的容器。沒有接上任何 Docker 網路，只以一條虛擬網路線連到這台主機。</summary>
    public string RemoteName => $"cueechoes-lab-{RunId}-remote";

    /// <summary>這台主機在該線路上的位址，等同部署主機的內網 IP。</summary>
    public string HostAddress => $"{proxyPrefix}.1";

    /// <summary>其他主機使用的位址，10 給 Nginx，11 給瀏覽器。</summary>
    public string RemoteAddress(int number) => $"{proxyPrefix}.{number}";

    /// <summary>
    /// 準備憑證、啟動後台與 Nginx。sharedNetwork 代表 Nginx 也在容器網路內；
    /// https 代表由後台直接提供 HTTPS，不啟動 Nginx，另外準備一台模擬的其他主機。
    /// firstSetup 代表秘密目錄留空，啟動後才以設定碼建立管理員。
    /// </summary>
    public static async Task<DeploymentLab> StartAsync(NtfyLab ntfy, string image, bool sharedNetwork = false, bool https = false, bool fromExample = false, bool firstSetup = false)
    {
        var lab = new DeploymentLab(ntfy, image, sharedNetwork, https, fromExample);
        try
        {
            Directory.CreateDirectory(lab.SecretsDirectory);
            lab.Password = lab.NewPassword();
            if (!firstSetup)
            {
                File.WriteAllText(Path.Combine(lab.SecretsDirectory, "admin-password"), lab.Password);
                await lab.SaveNtfyTokenAsync(ntfy);
            }
            if (sharedNetwork)
                await lab.RunAsync(["network", "create", "--internal", "--subnet", $"{lab.proxyPrefix}.0/28", lab.ProxyName]);
            if (https)
                await lab.StartRemoteAsync();
            await lab.ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "90");
            if (!https)
                await lab.StartProxyAsync();
            return lab;
        }
        catch
        {
            await lab.DisposeAsync();
            throw;
        }
    }

    /// <summary>
    /// 以指南的設定準備 Portainer 的 Stack，尚未建立資料夾也沒有啟動，由測試依指南的順序操作。
    /// </summary>
    public static async Task<DeploymentLab> PreparePortainerAsync(NtfyLab ntfy, string image)
    {
        var lab = new DeploymentLab(ntfy, image, false, true, false, portainer: true);
        try
        {
            lab.Password = lab.NewPassword();
            await lab.StartRemoteAsync();
            return lab;
        }
        catch
        {
            await lab.DisposeAsync();
            throw;
        }
    }

    /// <summary>依部署手冊建立管理 Token 並存入秘密目錄。</summary>
    public async Task SaveNtfyTokenAsync(NtfyLab ntfy)
    {
        var token = Protect(await ntfy.AddTokenByCliAsync(NtfyLab.AdminName, "cueechoes"));
        if (portainer)
            await RunCommandAsync(GuideCommand("5. 連接 ntfy", 1), token + "\n");
        else
            File.WriteAllText(Path.Combine(SecretsDirectory, "ntfy-token"), token);
    }

    /// <summary>容器日誌中的首次設定碼，依出現順序排列。</summary>
    public async Task<string[]> ReadSetupCodesAsync() =>
        [.. System.Text.RegularExpressions.Regex.Matches(await ComposeAsync("logs", "--no-color", "cueechoes"), SetupCodePattern).Select(match => match.Value)];

    /// <summary>執行不含憑證的 docker 指令。</summary>
    public static async Task DockerAsync(params string[] arguments)
    {
        await using var runner = new Runner();
        await runner.ExecuteAsync(arguments);
    }

    /// <summary>以部署手冊的方式指定版本時，Compose 建置映像所用的參數。</summary>
    public async Task<string?> ReadBuildVersionAsync(string version)
    {
        Variables["CUEECHOES_VERSION"] = version;
        var config = JsonNode.Parse(await ComposeAsync("config", "--format", "json"))!;
        Variables.Remove("CUEECHOES_VERSION");
        return (string?)config["services"]!["cueechoes"]!["build"]!["args"]?["CUEECHOES_VERSION"];
    }

    /// <summary>操作後台的 Compose 專案。</summary>
    public Task<string> ComposeAsync(params string[] arguments) => RunAsync(["compose", .. arguments]);

    /// <summary>以獨立標籤替換測試後台；省略版本時完全不傳建置參數，避免沿用驗收腳本的版本。</summary>
    public async Task DeployBuildAsync(string? version)
    {
        var name = $"cueechoes-lab:{RunId}-version";
        string[] args = version is null ? [] : ["--build-arg", $"CUEECHOES_VERSION={version}"];
        await RunAsync(["build", "-q", .. args, "-t", name, Root]);
        extraImages.Add(name);
        Variables["CUEECHOES_IMAGE"] = name;
        await ComposeAsync("up", "-d", "--no-build", "--wait", "--wait-timeout", "60");
    }

    /// <summary>缺少指定的部署設定時檢查 Compose，傳回錯誤訊息。</summary>
    public async Task<string> CheckWithoutAsync(string variable)
    {
        Variables.Remove(variable, out var value);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => ComposeAsync("config", "--quiet"));
        Variables[variable] = value!;
        return error.Message;
    }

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

    /// <summary>容器設定與 Stack 環境變數在 Portainer 都能直接看到，不得含有憑證或設定碼。</summary>
    public async Task AssertCleanSettingsAsync()
    {
        var settings = await InspectAsync("{{json .}}") + File.ReadAllText(EnvironmentFile);
        AssertNoSecrets("容器設定", settings);
        Assert.DoesNotMatch(SetupCodePattern, settings);
    }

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
            // 虛擬網路線隨容器一起消失。
            await RunAsync(["rm", "-f", ProxyName, RemoteName, HooksName]);
            await ComposeAsync("down", "-v", "--remove-orphans", "--timeout", "5");
            if (sharedNetwork)
                await RunAsync(["network", "rm", "-f", ProxyName]);
            await RunAsync(["network", "rm", "-f", HooksName]);
            // 先取回資料夾的擁有權，才能刪除。這時還需要映像，因此排在移除映像之前。
            if (Directory.Exists(StorageDirectory))
                await RunCommandAsync($"sudo chown -R $(id -u):$(id -g) {StorageDirectory}");
            // 指南的備份只記錄映像名稱，沒有另外加上標籤。
            foreach (var file in portainer ? [] : Directory.GetFiles(directory, "image", SearchOption.AllDirectories))
                extraImages.Add(File.ReadAllText(file).Trim());
            foreach (var image in extraImages)
                await RunAsync(["image", "rm", image]);
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// 啟動模擬的其他主機。一般的容器網路會把來源改成閘道，因此直接接到主機的網路，
    /// 才能確認後台看到的是真實來源。需要能執行特權容器的 Docker。
    /// </summary>
    private async Task StartRemoteAsync()
    {
        await RunAsync(["run", "-d", "--name", RemoteName, "--network", "none", "--init", Nginx, "sleep", "infinity"]);
        var process = (await RunAsync(["inspect", "-f", "{{.State.Pid}}", RemoteName])).Trim();
        var link = $"cue{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4))}";
        await RunAsync(["run", "--rm", "--privileged", "--network", "host", "--pid", "host", Nginx, "nsenter", "-t", "1", "-m", "-n", "sh", "-ec", $"""
            ip link add {link} type veth peer name eth0 netns {process}
            ip addr add {HostAddress}/28 dev {link}
            ip link set {link} up
            nsenter -t {process} -n sh -ec 'ip addr add {RemoteAddress(10)}/28 dev eth0; ip addr add {RemoteAddress(11)}/28 dev eth0; ip link set eth0 up; ip link set lo up'
            """]);
    }

    /// <summary>在模擬的其他主機執行指令。</summary>
    public Task<string> RemoteAsync(string[] command, string input = "") => RunAsync(["exec", "-i", RemoteName, .. command], input);

    /// <summary>
    /// 從其他主機以指定的來源位址發出請求，傳回狀態碼與內容。只信任匯出的憑證並比對 IP，
    /// 後台的憑證不符時會拋出例外。
    /// </summary>
    public async Task<(int Status, string Body)> RemoteFetchAsync(int source, Uri url, string[]? options = null, string input = "", string trust = "/tmp/cueechoes.crt")
    {
        var output = await RemoteAsync(["curl", "-sS", "-m", "20", "--cacert", trust, "--interface", RemoteAddress(source),
            "-b", $"/tmp/cookies-{source}", "-c", $"/tmp/cookies-{source}", "-w", "\n%{http_code}", .. options ?? [], url.ToString()], input);
        var end = output.LastIndexOf('\n');
        return (int.Parse(output[(end + 1)..]), output[..end]);
    }

    /// <summary>從其他主機登入，傳回狀態碼。附上偽造的來源，用來確認限流不受影響。</summary>
    public async Task<int> RemoteSignInAsync(int source, Uri entrance, string password, string trust = "/tmp/cueechoes.crt")
    {
        var session = JsonNode.Parse((await RemoteFetchAsync(source, new Uri(entrance, "/api/session"), trust: trust)).Body)!;
        return (await RemoteFetchAsync(source, new Uri(entrance, "/api/session"),
            ["-H", $"X-CSRF-TOKEN: {session["antiforgeryToken"]}", "-H", "Content-Type: application/json",
             "-H", $"X-Forwarded-For: 192.168.77.{RandomNumberGenerator.GetInt32(1, 250)}", "-d", "@-"],
            new JsonObject { ["password"] = password }.ToJsonString(), trust)).Status;
    }

    /// <summary>依部署手冊匯出後台的憑證，放到其他主機供瀏覽器與 Nginx 信任。</summary>
    public async Task TrustCertificateAsync() =>
        await RemoteAsync(["sh", "-c", "cat > /tmp/cueechoes.crt"], await ComposeAsync("exec", "-T", "cueechoes", "cat", "/keys/https/cueechoes.crt"));

    /// <summary>目前實際使用的憑證指紋，由新的 TLS 連線取得。</summary>
    public async Task<string> ReadFingerprintAsync()
    {
        using var client = new TcpClient();
        await client.ConnectAsync(HostAddress, Port);
        await using var stream = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
        await stream.AuthenticateAsClientAsync(HostAddress);
        return Convert.ToHexStringLower(stream.RemoteCertificate!.GetCertHash(HashAlgorithmName.SHA256));
    }

    /// <summary>登記自簽憑證的私鑰，之後檢查日誌時才會一併確認沒有外洩。</summary>
    public async Task ProtectCertificateKeyAsync() =>
        Protect((await ComposeAsync("exec", "-T", "cueechoes", "cat", "/keys/https/cueechoes.key")).Split('\n')[1]);

    /// <summary>
    /// 寫入一組自備憑證並傳回指紋。必須先換私鑰再換憑證，與部署手冊相同：
    /// Kestrel 只監看憑證檔，先換憑證時會因私鑰不符而載入失敗，之後換私鑰也不會重試。
    /// </summary>
    public string WriteCustomCertificate(bool matching = true)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=nas.example.com", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        foreach (var (name, content) in new[] { ("tls.key", (matching ? key : other).ExportPkcs8PrivateKeyPem()), ("tls.crt", certificate.ExportCertificatePem()) })
        {
            var path = Path.Combine(SecretsDirectory, name);
            File.WriteAllText(path + ".new", content);
            File.Move(path + ".new", path, overwrite: true);
        }
        return Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    /// <summary>遠端代理由 docker exec 啟動，須將兩種日誌接回容器主程序才能驗證實際輸出。</summary>
    public async Task<Uri> StartRemoteProxyAsync()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=ntfy-admin.example.com", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(System.Net.IPAddress.Parse(RemoteAddress(10)));
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var config = Replace(File.ReadAllText(Path.Combine(Root, "deploy/nginx/cueechoes-remote.conf")), "192.168.1.10:8088", $"{HostAddress}:{Port}");
        await RemoteAsync(["mkdir", "-p", "/etc/nginx/certs"]);
        foreach (var (path, content) in new[]
        {
            ("/etc/nginx/conf.d/default.conf", config),
            ("/etc/nginx/certs/ntfy-admin.example.com.crt", certificate.ExportCertificatePem()),
            ("/etc/nginx/certs/ntfy-admin.example.com.key", key.ExportPkcs8PrivateKeyPem()),
        })
            await RemoteAsync(["sh", "-c", $"cat > {path}"], content);
        await RemoteAsync(["sh", "-ec", """
            cp /tmp/cueechoes.crt /etc/nginx/certs/
            ln -sf /proc/1/fd/1 /var/log/nginx/access.log
            ln -sf /proc/1/fd/2 /var/log/nginx/error.log
            nginx -t
            nginx
            """]);
        return new Uri($"https://{RemoteAddress(10)}");
    }

    /// <summary>切換入口時兩種代理容器可能同時存在，兩者的標準輸出與錯誤都需遮罩。</summary>
    private async Task<string> CollectLogsAsync()
    {
        using var logs = new MemoryStream();
        var admin = (await ComposeAsync("ps", "-aq", "cueechoes")).Trim();
        var proxies = await RunAsync(["ps", "-aq", "--filter", $"name=^({ProxyName}|{RemoteName}|{HooksName})$"]);
        foreach (var id in proxies.Split('\n', StringSplitOptions.RemoveEmptyEntries).Append(admin).Where(id => id.Length > 0))
            await RunProgramAsync("sh", ["-c", "docker logs \"$1\" 2>&1", "logs", id], Stream.Null, logs);
        return Encoding.UTF8.GetString(logs.ToArray());
    }

    /// <summary>先檢查保密，再核對存取紀錄，避免失敗報告印出未遮罩內容。</summary>
    public async Task AssertAuditLogsAsync(int status)
    {
        var logs = await CollectLogsAsync();
        AssertNoSecrets("後台與代理日誌", logs);
        foreach (var path in new[] { "/api/audit", "/api/audit/export" })
            Assert.Matches($@"\[\d{{2}}/\w{{3}}/\d{{4}}:\d{{2}}:\d{{2}}:\d{{2}} [+-]\d{{4}}\] ""GET {path} HTTP/[\d.]+"" {status} upstream={status}\b", logs);
    }

    /// <summary>以實際掛載的設定驗證語法，並等到能從 HTTPS 入口連到後台。</summary>
    public async Task StartProxyAsync()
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
        await RunAsync(["exec", ProxyName, "nginx", "-t"]);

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
        /// <summary>只回傳後台設定，避免測試輸出整份組態。</summary>
        public async Task<JsonNode> ConfigAsync(string directory)
        {
            DeploymentDirectory = directory;
            return JsonNode.Parse(await RunAsync(["compose", "config", "--format", "json"]))!["services"]!["cueechoes"]!;
        }

        /// <summary>兩種部署使用相同的專案名稱，才能比對網路。</summary>
        public async Task<JsonObject> StackAsync(string directory, string environmentFile)
        {
            DeploymentDirectory = directory;
            Variables["COMPOSE_PROJECT_NAME"] = "cueechoes";
            Variables["COMPOSE_ENV_FILES"] = environmentFile;
            return JsonNode.Parse(await RunAsync(["compose", "config", "--format", "json"]))!.AsObject();
        }

        /// <summary>執行並丟棄輸出。</summary>
        public Task ExecuteAsync(string[] arguments) => RunAsync(arguments);

        /// <summary>沒有需要刪除的資源。</summary>
        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
