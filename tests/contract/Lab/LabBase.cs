using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using CueEchoes.Api.Ntfy;

namespace CueEchoes.ContractTests.Lab;

/// <summary>隔離環境的共同基礎：隨機識別碼與憑證、只通往當次實例的連線，以及遮罩後的 docker 執行。</summary>
public abstract class LabBase : IAsyncDisposable
{
    public static readonly string Root = Path.GetFullPath(Path.Combine(SourceDirectory(), "../../.."));

    protected static readonly string Image = ImageOf(CapabilityManifest.Load().Baseline);

    /// <summary>首次設定碼的格式。它可以出現在容器日誌，但不能留在報告。</summary>
    protected const string SetupCodePattern = "[A-HJKMNP-Z2-9]{4}(-[A-HJKMNP-Z2-9]{4}){2}";

    private readonly ConcurrentDictionary<string, byte> secrets = [];
    private MaskedRecorder? transport;

    public Uri Origin { get; private set; } = null!;

    public HttpClient Anonymous { get; private set; } = null!;

    /// <summary>所有資源名稱的識別碼。verify-lab.sh 會指定共同的開頭，中斷時才能一次清理。</summary>
    protected string RunId { get; } = (Environment.GetEnvironmentVariable("CUEECHOES_LAB_RUN") is { Length: > 0 } run ? $"{run}-" : "") + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6));

    /// <summary>傳給 docker 的環境變數，憑證只經由這裡傳入，不出現在程序參數。</summary>
    protected Dictionary<string, string> Variables { get; } = [];

    /// <summary>產生隨機密碼，並登記為不得出現在日誌與報告的內容。</summary>
    public string NewPassword() => Protect(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));

    /// <summary>以帳號密碼連線。</summary>
    public HttpClient Login(string username, string password) =>
        Connect(new AuthenticationHeaderValue("Basic", Protect(Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}")))));

    /// <summary>以 Token 連線。</summary>
    public HttpClient WithToken(string token) => Connect(new AuthenticationHeaderValue("Bearer", Protect(token)));

    /// <summary>刪除本次建立的所有資源。</summary>
    public abstract ValueTask DisposeAsync();

    /// <summary>登記不得外洩的內容，供日誌與報告檢查及錯誤訊息遮罩使用。</summary>
    protected string Protect(string secret)
    {
        secrets.TryAdd(secret, 0);
        return secret;
    }

    /// <summary>設定唯一可連線的位址，之後所有連線共用同一條經過目標檢查的通道。</summary>
    protected void OpenTransport(Uri origin)
    {
        Origin = origin;
        transport = new MaskedRecorder(Protect, new LabGuardHandler(origin, new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false }));
        Anonymous = Connect(null);
    }

    /// <summary>
    /// 確認容器日誌與請求紀錄都沒有本次使用過的憑證，通過後才把紀錄寫到 artifacts。
    /// 錯誤訊息只說明出現在哪裡，不附上憑證內容。
    /// </summary>
    protected async Task SaveReportAsync(string logs, string fileName)
    {
        if (!logs.Contains("Listening on"))
            throw new InvalidOperationException("沒有讀到 ntfy 的啟動日誌，無法判斷憑證是否外洩。");
        AssertNoSecrets("容器日誌", logs);
        AssertNoSecrets("請求紀錄", transport!.Report);
        await WriteArtifactAsync(fileName, transport.Report);
    }

    /// <summary>有明文憑證時失敗，只說明出現在哪裡。</summary>
    protected void AssertNoSecrets(string source, string text)
    {
        if (secrets.Keys.Count(text.Contains) is > 0 and var count)
            throw new InvalidOperationException($"{source}出現 {count} 筆明文憑證，未寫出報告。");
    }

    /// <summary>把診斷內容遮罩後寫到 artifacts，失敗時才有資料可查。</summary>
    protected static async Task WriteArtifactAsync(string fileName, string content)
    {
        var directory = Directory.CreateDirectory(Path.Combine(Root, "artifacts/contract"));
        await File.WriteAllTextAsync(Path.Combine(directory.FullName, fileName), content);
    }

    /// <summary>換掉所有登記過的憑證。</summary>
    protected string Mask(string text) => System.Text.RegularExpressions.Regex.Replace(
        secrets.Keys.Aggregate(text, (masked, secret) => masked.Replace(secret, "***")), SetupCodePattern, "***");

    /// <summary>向系統要一個目前空閒的埠。</summary>
    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>執行 docker 並以文字傳回標準輸出。</summary>
    protected async Task<string> RunAsync(string[] arguments, string input = "")
    {
        using var output = new MemoryStream();
        await RunAsync(arguments, new MemoryStream(Encoding.UTF8.GetBytes(input)), output);
        return Encoding.UTF8.GetString(output.ToArray());
    }

    /// <summary>執行 docker 並直接串流輸入與輸出，用於備份檔等二進位內容；失敗時的錯誤訊息先遮罩憑證。</summary>
    protected Task RunAsync(string[] arguments, Stream input, Stream output) => RunProgramAsync("docker", arguments, input, output);

    protected string? DeploymentDirectory { get; set; }

    /// <summary>演練首次安裝時只讓臨時目錄的設定選擇入口，避免繼承本機部署選項。</summary>
    protected async Task RunProgramAsync(string program, string[] arguments, Stream input, Stream output)
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        if (DeploymentDirectory is not null)
        {
            start.WorkingDirectory = DeploymentDirectory;
            start.Environment.Remove("NTFY_NETWORK");
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("COMPOSE_") || k.StartsWith("CUEECHOES_")).ToArray())
                start.Environment.Remove(key);
        }
        foreach (var (name, value) in Variables)
            start.Environment[name] = value;
        using var process = Process.Start(start)!;
        var reading = process.StandardOutput.BaseStream.CopyToAsync(output);
        var error = process.StandardError.ReadToEndAsync();
        await input.CopyToAsync(process.StandardInput.BaseStream);
        process.StandardInput.Close();
        await process.WaitForExitAsync();
        await reading;
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(program)} {arguments[0]} 失敗：{Mask(await error)}");
    }

    /// <summary>建立連線，不隨個別用戶端釋放共用通道。</summary>
    private HttpClient Connect(AuthenticationHeaderValue? authorization)
    {
        var client = new HttpClient(transport!, disposeHandler: false) { BaseAddress = Origin, Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.Authorization = authorization;
        return client;
    }

    /// <summary>標籤與 digest 併用，與 Compose 檔的寫法相同。</summary>
    private static string ImageOf(Baseline baseline) => $"{baseline.Image}@{baseline.Digest}";

    /// <summary>以原始碼位置推算專案根目錄，不受建置輸出目錄影響。</summary>
    private static string SourceDirectory([CallerFilePath] string path = "") => Path.GetDirectoryName(path)!;
}
