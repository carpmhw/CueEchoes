using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CueEchoes.ContractTests.Compatibility;

namespace CueEchoes.ContractTests.Lab;

/// <summary>當次建立的 ntfy 隔離實例。帳號密碼隨機產生，結束時連同網路與資料卷一併刪除。</summary>
public sealed class NtfyLab : IAsyncDisposable
{
    public const string AdminName = "lab-admin";
    public const string UserName = "lab-user";
    public const string ManagedName = "lab-managed";
    public const string ManagedTopic = "lab-managed-topic";

    public static readonly string Root = Path.GetFullPath(Path.Combine(SourceDirectory(), "../../.."));

    private static readonly Baseline Baseline = CapabilityManifest.Load().Baseline;

    private readonly string runId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));
    private readonly Dictionary<string, string> environment = [];
    private readonly ConcurrentDictionary<string, byte> secrets = [];
    private MaskedRecorder? transport;

    /// <summary>只能經 StartAsync 建立，確保位址先通過檢查。</summary>
    private NtfyLab()
    {
    }

    public Uri Origin { get; private set; } = null!;

    public HttpClient Anonymous { get; private set; } = null!;

    public HttpClient User { get; private set; } = null!;

    public HttpClient Admin { get; private set; } = null!;

    /// <summary>設定檔受管帳號的 Token，用來確認 API 能否撤銷設定檔維護的憑證。</summary>
    public string ManagedToken { get; private set; } = null!;

    /// <summary>
    /// 建立實例並以官方 CLI 準備帳號。位址檢查排在所有動作之前，因此外部或正式網址不會觸發任何連線。
    /// </summary>
    /// <param name="address">指定發布位址；未指定時使用隨機埠。</param>
    public static async Task<NtfyLab> StartAsync(string? address)
    {
        var requested = address is null ? null : LabTarget.Parse(address);
        var lab = new NtfyLab();
        try
        {
            var managedPassword = lab.NewPassword();
            var hash = await lab.RunAsync(["run", "--rm", "-i", "--network", "none", $"{Baseline.Image}@{Baseline.Digest}", "user", "hash"], $"{managedPassword}\n{managedPassword}\n");
            lab.ManagedToken = lab.Protect("tk_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 29));
            lab.environment["LAB_RUN_ID"] = lab.runId;
            lab.environment["LAB_PORT"] = requested?.Port.ToString() ?? "";
            lab.environment["LAB_AUTH_USERS"] = $"{ManagedName}:{lab.Protect(hash.Trim())}:user";
            lab.environment["LAB_AUTH_ACCESS"] = $"{ManagedName}:{ManagedTopic}:rw";
            lab.environment["LAB_AUTH_TOKENS"] = $"{ManagedName}:{lab.ManagedToken}:managed";
            await lab.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "60");

            lab.Origin = new Uri($"http://{(await lab.ComposeAsync("port", "ntfy", "80")).Trim()}");
            if (requested is not null && requested != lab.Origin)
                throw new LabTargetException("實際發布位址與指定位址不符，已終止。");
            lab.transport = new MaskedRecorder(lab.Protect, new LabGuardHandler(lab.Origin, new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }));
            lab.Anonymous = lab.Connect(null);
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

    /// <summary>產生隨機密碼，並登記為不得出現在日誌與報告的內容。</summary>
    public string NewPassword() => Protect(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));

    /// <summary>以帳號密碼連線。</summary>
    public HttpClient Login(string username, string password) =>
        Connect(new AuthenticationHeaderValue("Basic", Protect(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")))));

    /// <summary>以 Token 連線。</summary>
    public HttpClient WithToken(string token) => Connect(new AuthenticationHeaderValue("Bearer", token));

    /// <summary>以官方 CLI 建立帳號並傳回密碼。密碼只經環境變數傳入，不出現在程序參數。</summary>
    public async Task<string> AddUserByCliAsync(string username, string role)
    {
        var password = NewPassword();
        environment["NTFY_PASSWORD"] = password;
        await RunCliAsync("user", "add", $"--role={role}", username);
        return password;
    }

    /// <summary>在當次容器內執行官方 CLI，用於準備資料及驗證人工指引，不供後台使用。</summary>
    public Task<string> RunCliAsync(params string[] arguments) =>
        ComposeAsync(["exec", "-T", "-e", "NTFY_PASSWORD", "ntfy", "ntfy", .. arguments]);

    /// <summary>
    /// 確認容器日誌與請求紀錄都沒有本次使用過的憑證，通過後才把紀錄寫到 artifacts。
    /// 錯誤訊息只說明出現在哪裡，不附上憑證內容。
    /// </summary>
    public async Task SaveReportAsync()
    {
        var logs = await ComposeAsync("logs", "--no-color", "ntfy");
        if (!logs.Contains("Listening on"))
            throw new InvalidOperationException("沒有讀到 ntfy 的啟動日誌，無法判斷憑證是否外洩。");
        foreach (var (source, text) in new[] { ("容器日誌", logs), ("請求紀錄", transport!.Report) })
            if (secrets.Keys.Count(text.Contains) is > 0 and var count)
                throw new InvalidOperationException($"{source}出現 {count} 筆明文憑證，未寫出報告。");
        var directory = Directory.CreateDirectory(Path.Combine(Root, "artifacts/contract"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, "requests.jsonl"), transport.Report);
    }

    /// <summary>只刪除本次專案名稱下的容器、網路與資料卷。</summary>
    public async ValueTask DisposeAsync()
    {
        transport?.Dispose();
        await ComposeAsync("down", "-v", "--remove-orphans", "--timeout", "5");
    }

    /// <summary>登記不得外洩的內容，供日誌與報告檢查及錯誤訊息遮罩使用。</summary>
    private string Protect(string secret)
    {
        secrets.TryAdd(secret, 0);
        return secret;
    }

    /// <summary>所有連線共用同一條經過目標檢查的通道。</summary>
    private HttpClient Connect(AuthenticationHeaderValue? authorization)
    {
        var client = new HttpClient(transport!, disposeHandler: false) { BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = authorization;
        return client;
    }

    /// <summary>以本次專屬的專案名稱執行 Compose。</summary>
    private Task<string> ComposeAsync(params string[] arguments) =>
        RunAsync(["compose", "-p", $"cueechoes-lab-{runId}", "-f", Path.Combine(Root, "deploy/compose.lab.yaml"), .. arguments]);

    /// <summary>執行 docker 並傳回標準輸出；失敗時的錯誤訊息先遮罩憑證。</summary>
    private async Task<string> RunAsync(string[] arguments, string input = "")
    {
        var start = new ProcessStartInfo("docker", arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // 清理可能發生在變數備妥之前，先給佔位值，否則 Compose 會因缺少必要變數而拒絕執行。
        foreach (var name in (string[])["LAB_RUN_ID", "LAB_AUTH_USERS", "LAB_AUTH_ACCESS", "LAB_AUTH_TOKENS", "NTFY_PASSWORD"])
            start.Environment[name] = "unset";
        foreach (var (name, value) in environment)
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"docker {arguments[0]} 失敗：{secrets.Keys.Aggregate(await error, (text, secret) => text.Replace(secret, "***"))}");
        return await output;
    }

    /// <summary>以原始碼位置推算專案根目錄，不受建置輸出目錄影響。</summary>
    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
