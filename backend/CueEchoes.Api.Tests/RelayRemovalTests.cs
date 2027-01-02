using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Net.Http.Json;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Tests;

/// <summary>v1.5.0 曾提供 Cloudflare Webhook 轉送。確認升級後只移除轉送的資料，殘留的設定也不會再開啟收件埠。</summary>
public sealed class RelayRemovalTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    /// <summary>由各測試先準備舊資料或設定。</summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 從含轉送的版本升級只刪除轉送資料()
    {
        await lab.SignInAsync();
        var user = lab.Scalar("SELECT PasswordHash FROM AspNetUsers");
        await lab.StopAsync();
        // v1.5.0 最後一份遷移。
        await using (var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>().UseSqlite($"Data Source={lab.DatabasePath}").Options))
            await db.Database.MigrateAsync("20270102014536_AddAuditNotificationOptions");
        lab.ExecuteSql($"""
            INSERT INTO RelayStates (Id, Paused) VALUES (1, 0);
            INSERT INTO RelayDeliveries (TrackingId, Source, Topic, StartedAt, Outcome) VALUES ('AB', 'cloudflare', 'cloudflare', 1, 'Accepted');
            INSERT INTO AuditEntries (TrackingId, Actor, Action, Username, Topic, StartedAt, Outcome) VALUES ('CD', 'admin', 'relay.pause', 'cloudflare', 'cloudflare', {lab.Time.GetUtcNow().ToUnixTimeMilliseconds()}, 'Succeeded');
            INSERT INTO TemplateNames (Id, Name) VALUES ('kept', 'ce-proxmox');
            """);

        var browser = await lab.SignInAsync();

        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM sqlite_master WHERE name LIKE 'Relay%'"));
        Assert.Equal(user, lab.Scalar("SELECT PasswordHash FROM AspNetUsers"));
        Assert.Equal("ce-proxmox", lab.Scalar("SELECT Name FROM TemplateNames WHERE Id = 'kept'"));
        var entry = Assert.Single((await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit?action=relay.pause"))!["entries"]!.AsArray())!;
        Assert.Equal(("CD", "cloudflare", "succeeded"), ((string?)entry["trackingId"], (string?)entry["topic"], (string?)entry["outcome"]));
    }

    [Fact]
    public async Task 殘留的轉送設定不再監聽()
    {
        int port;
        using (var free = new TcpListener(IPAddress.Loopback, 0))
        {
            free.Start();
            port = ((IPEndPoint)free.LocalEndpoint).Port;
        }
        lab.Settings["Ntfy:Url"] = "http://127.0.0.1:9";
        lab.Settings["Relay:Enabled"] = "true";
        lab.Settings["Relay:Port"] = $"{port}";
        lab.Settings["Relay:Cloudflare:SecretFile"] = lab.WriteSecret("relay-secret", RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz", 43));
        lab.Settings["Relay:Cloudflare:PublisherTokenFile"] = lab.WriteSecret("relay-token", "tk_" + RandomNumberGenerator.GetString("abcdefghijklmnopqrstuvwxyz0123456789", 29));

        await lab.SignInAsync();

        using var client = new TcpClient();
        await Assert.ThrowsAsync<SocketException>(() => client.ConnectAsync(IPAddress.Loopback, port));
    }
}
