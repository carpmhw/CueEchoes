using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;

namespace CueEchoes.Api.Tests;

/// <summary>啟用 Webhook 轉送的後台與假 ntfy。轉送入口一律以真正的 TCP 連線測試，憑證每次重新產生。</summary>
public sealed class RelayLab : IAsyncDisposable
{
    public const string Path = "/v1/webhooks/cloudflare";
    public const string Minimal = """{"text":"Hello World!"}""";

    /// <summary>準備設定，尚未啟動。</summary>
    private RelayLab(AdminLab admin, FakeNtfy ntfy)
    {
        (Admin, Ntfy) = (admin, ntfy);
        ntfy.Respond = AcceptAsync;
        admin.Settings["Ntfy:Url"] = ntfy.Url;
        admin.Settings["Relay:Enabled"] = "true";
        admin.Settings["Relay:Port"] = $"{Port}";
        admin.Settings["Relay:Cloudflare:SecretFile"] = admin.WriteSecret("relay-secret", Secret);
        admin.Settings["Relay:Cloudflare:PublisherTokenFile"] = admin.WriteSecret("relay-token", Token);
    }

    public AdminLab Admin { get; }

    public FakeNtfy Ntfy { get; }

    public int Port { get; } = FindFreePort();

    public string Secret { get; } = NewSecret();

    public string Token { get; } = "tk_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 29);

    /// <summary>建立實驗環境；real 時管理端也使用真正的連線。</summary>
    public static async Task<RelayLab> CreateAsync(bool real = false) => new(new AdminLab { RealServer = real }, await FakeNtfy.StartAsync());

    /// <summary>與手冊的產生方式相同：32 個隨機位元組的 Base64URL。</summary>
    public static string NewSecret() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>取得目前沒有使用的埠。</summary>
    public static int FindFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>以收到的主題回應，格式與 v2.41.0 相同；命名模板的主題在路徑。</summary>
    public static Task AcceptAsync(HttpContext context)
    {
        if (context.Request.Method == "GET")
            return FakeNtfy.RespondNormally(context);
        var topic = context.Request.Path == "/"
            ? (string)System.Text.Json.Nodes.JsonNode.Parse((string)context.Items["body"]!)!["topic"]!
            : context.Request.Path.Value![1..];
        return context.Response.WriteAsync($$"""{"id":"abcDEF123456","time":1,"event":"message","topic":"{{topic}}","message":"m"}""");
    }

    /// <summary>啟動後台；resumed 時視為管理員已確認恢復。</summary>
    public async Task StartAsync(bool resumed = true)
    {
        Assert.Null(await Admin.StartAsync());
        Assert.True(await IsListeningAsync());
        if (resumed)
            Admin.ExecuteSql("INSERT OR REPLACE INTO RelayStates (Id, Paused) VALUES (1, 0)");
    }

    /// <summary>投遞紀錄，由舊到新。</summary>
    public List<(string TrackingId, string Outcome, long? Status, string? MessageId)> ReadDeliveries()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Admin.DatabasePath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT TrackingId, Outcome, UpstreamStatus, MessageId FROM RelayDeliveries ORDER BY Id";
        using var reader = command.ExecuteReader();
        var rows = new List<(string, string, long?, string?)>();
        while (reader.Read())
            rows.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt64(2), reader.IsDBNull(3) ? null : reader.GetString(3)));
        return rows;
    }

    /// <summary>送往 ntfy 的發布次數，不含管理端的讀取。</summary>
    public int Published => Ntfy.Writes.Count;

    /// <summary>送出帶有正確 Secret 的事件。</summary>
    public Task<RawResponse> PostAsync(string body = Minimal, string headers = "", string contentType = "application/json") =>
        SendAsync("POST", Path, $"cf-webhook-auth: {Secret}\r\nContent-Type: {contentType}\r\n{headers}", Encoding.UTF8.GetBytes(body));

    /// <summary>直接寫出位元組。HttpClient 會合併重複標頭並整理路徑，無法重現這些請求。</summary>
    public Task<RawResponse> SendAsync(string method, string target, string headers = "", byte[]? body = null) =>
        RawResponse.SendAsync(Port, $"{method} {target} HTTP/1.1\r\nHost: hooks.example.com\r\nConnection: close\r\n{headers}Content-Length: {body?.Length ?? 0}\r\n\r\n", body ?? []);

    /// <summary>目前是否有人監聽轉送埠。</summary>
    public async Task<bool> IsListeningAsync()
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, Port);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    /// <summary>停止後台與替身。</summary>
    public async ValueTask DisposeAsync()
    {
        await Admin.DisposeAsync();
        await Ntfy.DisposeAsync();
    }
}

/// <summary>未經用戶端程式庫整理的回應。</summary>
public sealed record RawResponse(int Status, string Headers, string Body)
{
    /// <summary>送出完整的位元組並讀到連線關閉。</summary>
    public static async Task<RawResponse> SendAsync(int port, string head, byte[] body, Func<Stream, Task<Stream>>? wrap = null)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        Stream stream = client.GetStream();
        if (wrap is not null)
            stream = await wrap(stream);
        await stream.WriteAsync(Encoding.Latin1.GetBytes(head));
        try
        {
            await stream.WriteAsync(body);
        }
        catch (IOException)
        {
            // 超過上限時伺服器可以在收完之前就回應並關閉，仍要讀取它的回應。
        }
        var text = await new StreamReader(stream, Encoding.UTF8).ReadToEndAsync();
        var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return new(int.Parse(text.Split(' ')[1]), text[..end], text[(end + 4)..]);
    }
}
