using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace CueEchoes.ContractTests.Lab;

/// <summary>當次建立的 ntfy 隔離實例。帳號密碼隨機產生，結束時連同網路與資料卷一併刪除。</summary>
public sealed class NtfyLab : LabBase
{
    public const string AdminName = "lab-admin";
    public const string UserName = "lab-user";
    public const string ManagedName = "lab-managed";
    public const string ManagedTopic = "lab-managed-topic";

    /// <summary>
    /// 只能經 StartAsync 建立，確保位址先通過檢查。先填佔位值，讓變數備妥前的清理也能通過 Compose 的必填檢查。
    /// </summary>
    private NtfyLab()
    {
        foreach (var name in (string[])["LAB_AUTH_USERS", "LAB_AUTH_ACCESS", "LAB_AUTH_TOKENS", "NTFY_PASSWORD"])
            Variables[name] = "unset";
        Variables["LAB_RUN_ID"] = RunId;
        Variables["LAB_TEMPLATE_DIR"] = Path.Combine(Directory.CreateTempSubdirectory("cueechoes-templates-").FullName, "templates");
    }

    /// <summary>ntfy 所在的網路，部署後台時由外部加入。</summary>
    public string Network => $"cueechoes-lab-{RunId}_lab";

    /// <summary>ntfy 的容器，供手冊中需要填寫容器名稱的指令使用。</summary>
    public string ContainerName => $"cueechoes-lab-{RunId}-ntfy-1";

    public HttpClient User { get; private set; } = null!;

    public HttpClient Admin { get; private set; } = null!;

    /// <summary>設定檔受管帳號的 Token，用來確認 API 能否撤銷設定檔維護的憑證。</summary>
    public string ManagedToken { get; private set; } = null!;

    /// <summary>
    /// 建立實例並以官方 CLI 準備帳號。位址檢查排在所有動作之前，因此外部或正式網址不會觸發任何連線。
    /// </summary>
    /// <param name="address">指定發布位址；未指定時使用隨機埠。</param>
    public static async Task<NtfyLab> StartAsync(string? address = null)
    {
        var requested = address is null ? null : LabTarget.Parse(address);
        var lab = new NtfyLab();
        try
        {
            // 容器移除了所有能力，無法穿越宿主的私人目錄；僅掛入可讀的合成資料子目錄。
            var directory = Directory.CreateDirectory(lab.Variables["LAB_TEMPLATE_DIR"]);
            if (!OperatingSystem.IsWindows())
                directory.UnixFileMode |= UnixFileMode.OtherExecute | UnixFileMode.OtherRead;
            lab.InstallTemplate("ce-proxmox", File.ReadAllBytes(Path.Combine(Root, "examples/notifications/ce-proxmox.yml")));
            var managedPassword = lab.NewPassword();
            var hash = await lab.RunAsync(["run", "--rm", "-i", "--network", "none", Image, "user", "hash"], $"{managedPassword}\n{managedPassword}\n");
            lab.ManagedToken = lab.Protect("tk_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 29));
            lab.Variables["LAB_PORT"] = requested?.Port.ToString() ?? "";
            lab.Variables["LAB_AUTH_USERS"] = $"{ManagedName}:{lab.Protect(hash.Trim())}:user";
            lab.Variables["LAB_AUTH_ACCESS"] = $"{ManagedName}:{ManagedTopic}:rw";
            lab.Variables["LAB_AUTH_TOKENS"] = $"{ManagedName}:{lab.ManagedToken}:managed";
            await lab.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "60");

            var origin = new Uri($"http://{(await lab.ComposeAsync("port", "ntfy", "80")).Trim()}");
            if (requested is not null && requested != origin)
                throw new LabTargetException("實際發布位址與指定位址不符，已終止。");
            lab.OpenTransport(origin);
            lab.Admin = lab.Login(AdminName, await lab.AddUserByCliAsync(AdminName, "admin"));
            lab.User = lab.Login(UserName, await lab.AddUserByCliAsync(UserName, "user"));
            return lab;
        }
        catch
        {
            // 啟動到一半失敗時，呼叫端拿不到實例，只能在這裡清理。
            await lab.DisposeAsync();
            throw;
        }
    }

    /// <summary>代替管理員把模板放進當次的臨時目錄。容器只能讀取，每次發送都會重新載入。</summary>
    public void InstallTemplate(string name, byte[] content)
    {
        var path = Path.Combine(Variables["LAB_TEMPLATE_DIR"], name + ".yml");
        File.WriteAllBytes(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.OtherRead);
    }

    /// <summary>移除當次安裝的模板，回到原版只有內建模板的狀態。</summary>
    public void RemoveTemplate(string name) => File.Delete(Path.Combine(Variables["LAB_TEMPLATE_DIR"], name + ".yml"));

    /// <summary>以官方 CLI 建立帳號並傳回密碼。</summary>
    public async Task<string> AddUserByCliAsync(string username, string role)
    {
        var password = NewPassword();
        Variables["NTFY_PASSWORD"] = password;
        await RunCliAsync("user", "add", $"--role={role}", username);
        return password;
    }

    /// <summary>以官方 CLI 建立不到期的 Token。同一帳號的標籤不可重複，才能從清單認出這一枚。</summary>
    public async Task<string> AddTokenByCliAsync(string username, string label)
    {
        await RunCliAsync("token", "add", $"--label={label}", username);
        // 建立時的訊息寫到標準錯誤，改從清單取得。
        var match = Regex.Match(await RunCliAsync("token", "list", username), $@"(tk_\w+) \({Regex.Escape(label)}\)");
        return Protect(match.Groups[1].Value);
    }

    /// <summary>在當次容器內執行官方 CLI，用於準備資料及驗證人工指引，不供後台使用。</summary>
    public Task<string> RunCliAsync(params string[] arguments) =>
        ComposeAsync(["exec", "-T", "-e", "NTFY_PASSWORD", "ntfy", "ntfy", .. arguments]);

    /// <summary>停止 ntfy 但保留資料。要再啟動時，建立實例必須指定位址，否則隨機埠會改變。</summary>
    public Task StopNtfyAsync() => ComposeAsync("stop", "--timeout", "5", "ntfy");

    /// <summary>再次啟動並等到健康檢查通過。</summary>
    public Task StartNtfyAsync() => ComposeAsync("up", "-d", "--wait", "--wait-timeout", "60");

    /// <summary>以新的容器取代目前的 ntfy，資料與網路不變，等同單獨更新 ntfy 的 Stack。</summary>
    public Task RecreateNtfyAsync() => ComposeAsync("up", "-d", "--force-recreate", "--wait", "--wait-timeout", "60");

    /// <summary>從 ntfy 容器連到其他容器，傳回錯誤輸出。用來確認同一個網路的其他服務碰不到後台。</summary>
    public async Task<string> TryFetchAsync(string url, params string[] headers) =>
        (await Assert.ThrowsAsync<InvalidOperationException>(() => ComposeAsync(
            ["exec", "-T", "ntfy", "wget", "-Y", "off", "-S", "-T", "5", "-O", "/dev/null", .. headers.SelectMany(h => new[] { "--header", h }), url]))).Message;

    /// <summary>檢查外洩並寫出請求紀錄。</summary>
    public async Task SaveReportAsync(string fileName = "requests.jsonl") => await SaveReportAsync(await ComposeAsync("logs", "--no-color", "ntfy"), fileName);

    /// <summary>只刪除本次專案名稱下的容器、網路與資料卷。</summary>
    public override async ValueTask DisposeAsync()
    {
        await ComposeAsync("down", "-v", "--remove-orphans", "--timeout", "5");
        Directory.Delete(Path.GetDirectoryName(Variables["LAB_TEMPLATE_DIR"])!, true);
    }

    /// <summary>只讀取掛載權限，避免將容器環境中的測試憑證帶入報告。</summary>
    public async Task<bool> TemplatesReadOnlyAsync() =>
        (await RunAsync(["inspect", "-f", "{{range .Mounts}}{{if eq .Destination \"/etc/ntfy/templates\"}}{{.RW}}{{end}}{{end}}",
            (await ComposeAsync("ps", "-q", "ntfy")).Trim()])).Trim() == "false";

    /// <summary>以本次專屬的專案名稱執行 Compose。</summary>
    private Task<string> ComposeAsync(params string[] arguments) =>
        RunAsync(["compose", "-p", $"cueechoes-lab-{RunId}", "-f", Path.Combine(Root, "deploy/compose.lab.yaml"), .. arguments]);
}
