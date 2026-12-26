using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using CueEchoes.Api;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CueEchoes.ContractTests.Lab;

/// <summary>連到隔離 ntfy 的完整後台，已經登入。資料與憑證放在暫存目錄，結束時刪除。</summary>
public sealed class AdminConsole : IAsyncDisposable
{
    private readonly string directory = Directory.CreateTempSubdirectory("cueechoes-contract-").FullName;
    private readonly CapturedLog log = new();
    private WebApplication? app;
    private string password = "";

    /// <summary>只能經 StartAsync 建立，確保已經登入。</summary>
    private AdminConsole()
    {
    }

    /// <summary>已登入並附上防偽權杖的連線。</summary>
    public HttpClient Browser { get; private set; } = null!;

    /// <summary>後台所有層級的日誌。</summary>
    public string Log => log.Text;

    /// <summary>啟動並登入。Cookie 限定 HTTPS，因此使用臨時自簽憑證。</summary>
    public static async Task<AdminConsole> StartAsync(NtfyLab lab, params string[] settings)
    {
        var console = new AdminConsole();
        var password = console.password = lab.NewPassword();
        var builder = AdminHost.CreateBuilder([
            $"--Database:Path={Path.Combine(console.directory, "data", "admin.db")}", $"--Admin:PasswordFile={console.WriteSecret("password", password)}",
            $"--Ntfy:Url={lab.Origin}", $"--Ntfy:TokenFile={console.WriteSecret("token", await lab.AddTokenByCliAsync(NtfyLab.AdminName, "cueechoes"))}",
            .. settings]);
        builder.Logging.ClearProviders().AddProvider(console.log).AddFilter<CapturedLog>(null, LogLevel.Trace);
        using var key = RSA.Create(2048);
        var certificate = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        console.app = AdminHost.Build(builder);
        Assert.Null(await console.app.InitializeAsync());
        await console.app.StartAsync();

        console.Browser = new HttpClient(new HttpClientHandler { ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator })
        {
            BaseAddress = new Uri(console.app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single()),
        };
        await console.SignInAsync();
        return console;
    }

    /// <summary>登入，已登入時代表重新登入。</summary>
    public async Task SignInAsync()
    {
        await RefreshTokenAsync();
        (await Browser.PostAsJsonAsync("/api/session", new { password })).EnsureSuccessStatusCode();
        await RefreshTokenAsync();
    }

    /// <summary>在暫存目錄寫入憑證檔並傳回路徑，後台每次使用都會重新讀取。</summary>
    public string WriteSecret(string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    /// <summary>停止後台並刪除暫存資料。</summary>
    public async ValueTask DisposeAsync()
    {
        Browser.Dispose();
        await app!.DisposeAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }

    /// <summary>取得目前身分的防偽權杖。</summary>
    private async Task RefreshTokenAsync()
    {
        var token = (string)(await Browser.GetFromJsonAsync<JsonNode>("/api/session"))!["antiforgeryToken"]!;
        Browser.DefaultRequestHeaders.Remove("X-CSRF-TOKEN");
        Browser.DefaultRequestHeaders.Add("X-CSRF-TOKEN", token);
    }
}

/// <summary>收集後台所有層級的日誌，包含連線元件的內容。</summary>
internal sealed class CapturedLog : ILoggerProvider, ILogger
{
    private readonly ConcurrentQueue<string> lines = [];

    public string Text => string.Join('\n', lines);

    /// <summary>所有類別共用同一份紀錄。</summary>
    public ILogger CreateLogger(string categoryName) => this;

    /// <summary>不區分範圍。</summary>
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <summary>不在這裡篩選。</summary>
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <summary>連同例外內容一起保存。</summary>
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        lines.Enqueue($"{formatter(state, exception)} {exception}");

    /// <summary>沒有需要釋放的資源。</summary>
    public void Dispose()
    {
    }
}
