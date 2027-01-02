using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Ntfy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace CueEchoes.Api.Tests;

/// <summary>
/// 以暫存目錄與可控制的時間執行真正的後台。另外掛上一組探測端點代替日後會呼叫 ntfy 的操作，
/// 不加任何授權設定，因此通過測試代表新增的端點預設就受到保護。
/// </summary>
public sealed class AdminLab : IAsyncDisposable
{
    public const string Password = "correct horse battery";

    private readonly string directory = Directory.CreateTempSubdirectory("cueechoes-api-").FullName;
    private WebApplication? app;

    /// <summary>準備初始化檔與最小的前端產物，尚未啟動。</summary>
    public AdminLab()
    {
        File.WriteAllText(PasswordFile, Password + "\n");
        Directory.CreateDirectory(WebRoot);
        File.WriteAllText(Path.Combine(WebRoot, "index.html"), "<title>CueEchoes</title>");
    }

    public string PasswordFile => Path.Combine(directory, "admin-password");

    /// <summary>在暫存目錄寫入憑證檔並傳回路徑。</summary>
    public string WriteSecret(string name, string content)
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content + "\n");
        return path;
    }

    public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);

    /// <summary>上游替身；未指定時使用真正的用戶端。</summary>
    public INtfyAdminClient? Ntfy { get; init; }

    /// <summary>額外的部署設定。預設沒有指定 ntfy，測試不會意外連到外部。</summary>
    public Dictionary<string, string> Settings { get; } = new() { ["Ntfy:Url"] = "" };

    /// <summary>探測端點實際執行的次數，也就是會送往上游的操作數。</summary>
    public int Operations { get; private set; }

    /// <summary>/api/slow 已通過驗證並開始執行。</summary>
    public TaskCompletionSource SlowStarted { get; } = new();

    /// <summary>完成後 /api/slow 才會回應，代表等待上游的操作。</summary>
    public TaskCompletionSource SlowRelease { get; } = new();

    /// <summary>所有層級的日誌，用來確認沒有寫出密碼。</summary>
    public FakeLog Log { get; } = new();

    /// <summary>日誌中出現過的設定碼，依啟動順序排列。以完整格式比對，其他日誌重複列出時也會算進來。</summary>
    public IReadOnlyList<string> SetupCodes =>
        [.. System.Text.RegularExpressions.Regex.Matches(Log.Text, "[A-HJKMNP-Z2-9]{4}(-[A-HJKMNP-Z2-9]{4}){2}").Select(match => match.Value)];

    public string DatabasePath => Path.Combine(directory, "data", "admin.db");

    public IServiceProvider Services => app!.Services;
    public Action<IServiceCollection>? Configure { get; set; }

    /// <summary>改用真正的 Kestrel 監聽設定指定的位址，用來驗證測試伺服器不會解析的原始請求。</summary>
    public bool RealServer { get; init; }

    /// <summary>保留資料卷，供升級及離線復原測試使用。</summary>
    public async Task StopAsync()
    {
        if (app is not null)
            await app.DisposeAsync();
        app = null;
    }

    /// <summary>以獨立連線確認已提交的值，避免讀到追蹤中的實體。</summary>
    public object? Scalar(string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DatabasePath};Mode=ReadWrite");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private string WebRoot => Path.Combine(directory, "wwwroot");

    /// <summary>啟動後台並傳回拒絕啟動的原因；重複呼叫代表以同一份資料重新啟動。</summary>
    public async Task<string?> StartAsync()
    {
        await StopAsync();
        var builder = AdminHost.CreateBuilder([
            $"--webroot={WebRoot}", $"--Database:Path={DatabasePath}", $"--Admin:PasswordFile={PasswordFile}",
            // 設定檔平常只留警告，這裡全部打開才檢查得到詳細層級的外洩。
            "--Logging:LogLevel:Default=Trace", "--Logging:LogLevel:Microsoft.AspNetCore=Trace", "--Logging:LogLevel:Microsoft.EntityFrameworkCore=Trace",
            .. Settings.Select(s => $"--{s.Key}={s.Value}")]);
        if (!RealServer)
            builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<TimeProvider>(Time);
        Configure?.Invoke(builder.Services);
        if (Ntfy is not null)
            builder.Services.AddSingleton(Ntfy);
        builder.Logging.ClearProviders().AddProvider(Log);
        app = AdminHost.Build(builder);
        app.MapGet("/api/probe", () => ++Operations);
        app.MapPost("/api/probe", () => ++Operations);
        app.MapGet("/api/slow", async () => { SlowStarted.SetResult(); await SlowRelease.Task; });
        if (await app.InitializeAsync() is { } problem)
            return problem;
        await app.StartAsync();
        return null;
    }

    /// <summary>建立一個獨立的瀏覽器：保存 Cookie，但不自動帶防偽權杖。</summary>
    public Browser Open()
    {
        var cookies = new CookieContainer();
        return new Browser(new HttpClient(new CookieContainerHandler(cookies) { InnerHandler = app!.GetTestServer().CreateHandler() })
        {
            BaseAddress = new Uri("https://localhost"),
        }, cookies);
    }

    /// <summary>直接指定連線來源等底層資訊送出請求，用來模擬反向代理。</summary>
    public Task<HttpContext> SendRawAsync(Action<HttpContext> prepare) => app!.GetTestServer().SendAsync(prepare);

    /// <summary>啟動並以正確密碼登入。</summary>
    public async Task<Browser> SignInAsync()
    {
        Assert.Null(await StartAsync());
        var browser = Open();
        Assert.Equal(HttpStatusCode.NoContent, (await browser.LoginAsync(Password)).StatusCode);
        return browser;
    }

    /// <summary>直接修改後台資料庫，用來模擬儲存失敗。</summary>
    public void ExecuteSql(string sql)
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>佔住資料庫的寫入權，模擬備份或其他程式鎖定；釋放後恢復。</summary>
    public IDisposable LockDatabase()
    {
        var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DatabasePath};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "BEGIN IMMEDIATE";
        command.ExecuteNonQuery();
        return connection;
    }

    /// <summary>資料庫目錄所有檔案的內容，含尚未合併的交易紀錄，用來確認沒有存入密碼。</summary>
    public string ReadDatabase()
    {
        // 最後一個連線關閉時 SQLite 會刪除交易紀錄檔；讀取期間保持連線，檔案才不會中途消失。
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM AuditEntries";
        command.ExecuteScalar();
        return string.Concat(Directory.GetFiles(Path.GetDirectoryName(DatabasePath)!).Where(file => file != DatabasePath + ".lock").Select(file =>
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream, System.Text.Encoding.Latin1);
            return reader.ReadToEnd();
        }));
    }

    /// <summary>停止後台並刪除暫存資料。</summary>
    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(directory, recursive: true);
    }
}

/// <summary>一個使用者的連線。</summary>
public sealed record Browser(HttpClient Http, CookieContainer Cookies)
{
    /// <summary>目前要附在請求上的 Cookie，可用來重放。</summary>
    public string CookieHeader => Cookies.GetCookieHeader(new Uri("https://localhost"));

    /// <summary>依前端的流程先取得防偽權杖再登入。</summary>
    public async Task<HttpResponseMessage> LoginAsync(string password) =>
        await SendAsync("POST", "/api/session", await GetTokenAsync(), new { password });

    /// <summary>取得目前身分的防偽權杖。</summary>
    public async Task<string> GetTokenAsync() =>
        (string)(await Http.GetFromJsonAsync<JsonNode>("/api/session"))!["antiforgeryToken"]!;

    /// <summary>送出請求，未指定權杖時不附標頭。</summary>
    public async Task<HttpResponseMessage> SendAsync(string method, string path, string? token = null, object? body = null)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path) { Content = body is null ? null : JsonContent.Create(body) };
        if (token is not null)
            request.Headers.Add("X-CSRF-TOKEN", token);
        return await Http.SendAsync(request);
    }
}

/// <summary>收集所有日誌文字。</summary>
public sealed class FakeLog : ILoggerProvider, ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> lines = [];

    public string Text => string.Join('\n', lines);

    /// <summary>所有類別共用同一份紀錄。</summary>
    public ILogger CreateLogger(string categoryName) => this;

    /// <summary>不區分範圍。</summary>
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <summary>全部收下，才檢查得到詳細層級的外洩。</summary>
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <summary>連同例外內容一起保存。</summary>
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
        lines.Enqueue($"{formatter(state, exception)} {exception}");

    /// <summary>沒有需要釋放的資源。</summary>
    public void Dispose()
    {
    }
}
