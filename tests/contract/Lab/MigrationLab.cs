using System.Net;
using System.Net.Sockets;

namespace CueEchoes.ContractTests.Lab;

/// <summary>
/// 以假資料重現「ntfy 隨 NextCueX 管理」的舊部署，並演練搬到獨立專案與回復。
/// 新舊兩邊使用同一個主機埠，才能證明既有用戶端的網址不變。
/// </summary>
public sealed class MigrationLab : LabBase
{
    private readonly string backup = Path.Combine(Path.GetTempPath(), $"cueechoes-migration-{Guid.NewGuid():N}.tar");
    private string logs = "";

    /// <summary>只能經 StartAsync 建立。新舊兩邊輪流使用同一個埠。</summary>
    private MigrationLab()
    {
        Variables["NTFY_PORT"] = FreePort();
        Variables["NTFY_NETWORK"] = $"cueechoes-lab-{RunId}-notify";
        Variables["NTFY_PASSWORD"] = Variables["NTFY_TOKEN"] = "unset";
    }

    public string OldVolume => $"cueechoes-lab-{RunId}-old_ntfy";

    public string NewVolume => $"cueechoes-lab-{RunId}-new_data";

    /// <summary>NextCueX 發送用的 Token。</summary>
    public string PublisherToken { get; private set; } = null!;

    public HttpClient Publisher { get; private set; } = null!;

    public HttpClient Phone { get; private set; } = null!;

    /// <summary>後來才加入的發送端，規則不在 setup-notify.sh 內，用來確認遷移不是重建帳號。</summary>
    public HttpClient Extra { get; private set; } = null!;

    /// <summary>啟動舊部署，並建立與 setup-notify.sh 相同的帳號，另加額外帳號與規則。</summary>
    public static async Task<MigrationLab> StartAsync()
    {
        var lab = new MigrationLab();
        try
        {
            await lab.OldAsync("up", "-d", "--wait", "--wait-timeout", "60");
            lab.OpenTransport(new Uri($"http://127.0.0.1:{lab.Variables["NTFY_PORT"]}"));
            lab.Phone = lab.Login("phone", await lab.AddUserAsync("phone", "todo", "read-only"));
            await lab.AddUserAsync("nextcuex", "todo", "write-only");
            await lab.OldCliAsync("token", "add", "nextcuex");
            var token = await lab.OldCliAsync("token", "list", "nextcuex");
            lab.PublisherToken = lab.Protect(token[token.IndexOf("tk_", StringComparison.Ordinal)..][..32]);
            lab.Publisher = lab.WithToken(lab.PublisherToken);
            lab.Extra = lab.Login("grafana-test", await lab.AddUserAsync("grafana-test", "lab-*", "write-only"));
            await lab.OldCliAsync("access", "everyone", "lab-public", "read-only");
            return lab;
        }
        catch
        {
            await lab.DisposeAsync();
            throw;
        }
    }

    /// <summary>操作模擬的 NextCueX 專案，設定與舊部署相同。</summary>
    public Task<string> OldAsync(params string[] arguments) =>
        RunAsync(["compose", "-p", $"cueechoes-lab-{RunId}-old", "-f", Sample("nextcuex.compose.yaml"), .. arguments]);

    /// <summary>操作模擬的 NextCueX 專案，並套用切換後的網路調整。</summary>
    public Task<string> OldSharedAsync(params string[] arguments) =>
        RunAsync(["compose", "-p", $"cueechoes-lab-{RunId}-old", "-f", Sample("nextcuex.compose.yaml"), "-f", Sample("nextcuex.shared.yaml"), .. arguments]);

    /// <summary>操作獨立的 ntfy 專案。</summary>
    public Task<string> NewAsync(params string[] arguments) =>
        RunAsync(["compose", "-p", $"cueechoes-lab-{RunId}-new", "-f", Path.Combine(Root, "deploy/compose.ntfy.yaml"), .. arguments]);

    /// <summary>展開未設定埠與網路名稱時的獨立專案，只讀設定，不建立資源。</summary>
    public async Task<string> RenderDefaultsAsync()
    {
        var (port, network) = (Variables["NTFY_PORT"], Variables["NTFY_NETWORK"]);
        Variables["NTFY_PORT"] = Variables["NTFY_NETWORK"] = "";
        var config = await NewAsync("config", "--format", "json");
        (Variables["NTFY_PORT"], Variables["NTFY_NETWORK"]) = (port, network);
        return config;
    }

    /// <summary>以錯誤的發布埠啟動獨立專案，模擬切換時填錯連線設定。</summary>
    public async Task StartNewOnWrongPortAsync()
    {
        var port = Variables["NTFY_PORT"];
        // 不可留空，否則會落到 Compose 的預設埠，也就是正式服務使用的埠。
        Variables["NTFY_PORT"] = FreePort();
        await NewAsync("up", "-d", "--wait", "--wait-timeout", "60");
        Variables["NTFY_PORT"] = port;
    }

    /// <summary>從 app 容器以既有的內部網址發布，走的路徑與真正的 NextCueX 相同。</summary>
    public async Task PublishFromAppAsync(string message)
    {
        Variables["NTFY_TOKEN"] = PublisherToken;
        await OldAsync("exec", "-T", "-e", "NTFY_TOKEN", "app", "ntfy", "publish", "http://ntfy/todo", message);
    }

    /// <summary>列出帳號、規則與 Token，供遷移前後比對。內容含明文 Token，不可放進斷言訊息。</summary>
    public async Task<string> DescribeAccessAsync(Func<string[], Task<string>> compose) =>
        await compose(["exec", "-T", "ntfy", "ntfy", "access"]) + await compose(["exec", "-T", "ntfy", "ntfy", "token", "list"]);

    /// <summary>把停機後的整個資料目錄備份成檔案。舊卷以唯讀掛載，備份過程不可能改到原資料。</summary>
    public async Task BackupAsync()
    {
        await using var file = new FileStream(backup, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            // 備份含明文 Token，只有擁有者可讀。
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
        await RunAsync(["run", "--rm", "--network", "none", "-v", $"{OldVolume}:/from:ro", "--entrypoint", "tar", Image, "-C", "/from", "-cf", "-", "."], Stream.Null, file);
    }

    /// <summary>先讓 Compose 建立新卷但不啟動，再還原備份。新卷已有內容時拒絕，避免蓋掉較新的資料。</summary>
    public async Task RestoreAsync()
    {
        await NewAsync("up", "--no-start");
        await using var file = File.OpenRead(backup);
        await RunAsync(
            ["run", "--rm", "-i", "--network", "none", "-v", $"{NewVolume}:/to", "--entrypoint", "sh", Image, "-c", "[ -z \"$(ls -A /to)\" ] || { echo '新卷不是空的' >&2; exit 1; }; tar -C /to -xpf -"],
            file, Stream.Null);
    }

    /// <summary>列出每個檔案的雜湊、權限與擁有者。</summary>
    public Task<string> FingerprintAsync(string volume) =>
        RunAsync(["run", "--rm", "--network", "none", "-v", $"{volume}:/data:ro", "--entrypoint", "sh", Image, "-c", "cd /data && find . -type f | sort | xargs sha256sum && find . | sort | xargs stat -c '%n %a %u:%g'"]);

    /// <summary>容器移除後日誌會消失，因此在停掉任何一邊之前先收集。</summary>
    public async Task CollectLogsAsync() =>
        logs += await OldAsync("logs", "--no-color") + await NewAsync("logs", "--no-color");

    /// <summary>檢查外洩並寫出請求紀錄。</summary>
    public async Task SaveReportAsync(string scenario)
    {
        await CollectLogsAsync();
        await SaveReportAsync(logs, $"migration-{scenario}.jsonl");
    }

    /// <summary>刪除新舊兩個專案、資料卷與備份檔。舊專案先移除，否則共用網路仍被佔用。</summary>
    public override async ValueTask DisposeAsync()
    {
        File.Delete(backup);
        await OldAsync("down", "-v", "--remove-orphans", "--timeout", "5");
        await NewAsync("down", "-v", "--remove-orphans", "--timeout", "5");
    }

    /// <summary>建立只有單一規則的帳號並傳回密碼。</summary>
    private async Task<string> AddUserAsync(string username, string topic, string permission)
    {
        var password = Variables["NTFY_PASSWORD"] = NewPassword();
        await OldCliAsync("user", "add", username);
        await OldCliAsync("access", username, topic, permission);
        return password;
    }

    /// <summary>在舊部署的容器內執行官方 CLI。訊息可能寫到標準錯誤，因此需要內容時改用 list 查詢。</summary>
    private Task<string> OldCliAsync(params string[] arguments) =>
        OldAsync(["exec", "-T", "-e", "NTFY_PASSWORD", "ntfy", "ntfy", .. arguments]);

    /// <summary>向系統要一個目前空閒的埠。</summary>
    private static string FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port.ToString();
    }

    /// <summary>舊部署樣本的位置。</summary>
    private static string Sample(string name) => Path.Combine(Root, "tests/contract/migration", name);
}
