using System.Net;
using System.Net.Sockets;

namespace CueEchoes.Api.Tests;

/// <summary>轉送預設關閉；設定或憑證有誤時只停用轉送，後台照常登入，原因不含秘密。</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class RelayOptionsTests : IAsyncLifetime
{
    private RelayLab lab = null!;

    /// <summary>由各測試調整設定後再啟動。</summary>
    public async Task InitializeAsync() => lab = await RelayLab.CreateAsync();

    /// <summary>停止後台與替身。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 沒有設定時不監聽也不要求憑證()
    {
        foreach (var key in lab.Admin.Settings.Keys.Where(key => key.StartsWith("Relay:")).ToArray())
            lab.Admin.Settings.Remove(key);
        lab.Admin.Settings["Relay:Port"] = $"{lab.Port}";
        lab.Admin.Settings["Relay:Cloudflare:SecretFile"] = "/nonexistent/relay";

        await lab.Admin.SignInAsync();

        Assert.False(await lab.IsListeningAsync());
        Assert.DoesNotContain("Webhook 轉送", lab.Admin.Log.Text);
    }

    [Fact]
    public async Task 設定正確時監聽專用埠()
    {
        await lab.Admin.SignInAsync();

        Assert.True(await lab.IsListeningAsync());
        Assert.DoesNotContain("Webhook 轉送沒有啟用", lab.Admin.Log.Text);
    }

    [Theory]
    [InlineData("Relay:Enabled", "yes")]
    [InlineData("Relay:Port", "0")]
    [InlineData("Relay:Port", "70000")]
    [InlineData("Relay:Port", "abc")]
    [InlineData("Relay:Cloudflare:Topic", "")]
    [InlineData("Relay:Cloudflare:Topic", "cloud*")]
    [InlineData("Relay:Cloudflare:Topic", "a/b")]
    [InlineData("Relay:Cloudflare:Template", "../ce")]
    [InlineData("Relay:Cloudflare:Template", "github")]
    [InlineData("Relay:Cloudflare:Template", "yes")]
    [InlineData("Relay:Cloudflare:Template", "a&title=x")]
    [InlineData("Relay:MaxBodyBytes", "0")]
    [InlineData("Relay:MaxBodyBytes", "99999999")]
    [InlineData("Relay:TimeoutSeconds", "-1")]
    [InlineData("Relay:TimeoutSeconds", "3600")]
    [InlineData("Relay:SourcePerMinute", "0")]
    [InlineData("Relay:MaxConcurrent", "0")]
    [InlineData("Relay:GlobalPerMinute", "0")]
    [InlineData("Ntfy:Url", "")]
    public async Task 設定有誤時只停用轉送(string key, string value)
    {
        lab.Admin.Settings[key] = value;

        await AssertRefusedAsync(key);
    }

    [Theory]
    [InlineData("SecretFile", null)]
    [InlineData("SecretFile", "")]
    [InlineData("SecretFile", "  ")]
    [InlineData("SecretFile", "short-secret")]
    [InlineData("SecretFile", "0123456789012345678901234567890123456789012, second")]
    [InlineData("SecretFile", "0123456789012345678901234567890123456789012\nsecond")]
    [InlineData("PublisherTokenFile", null)]
    [InlineData("PublisherTokenFile", "")]
    [InlineData("PublisherTokenFile", "password")]
    public async Task 憑證檔缺少或內容有誤時只停用轉送(string setting, string? content)
    {
        var key = $"Relay:Cloudflare:{setting}";
        lab.Admin.Settings[key] = content is null ? "/nonexistent/relay" : lab.Admin.WriteSecret("invalid", content);

        await AssertRefusedAsync(key);
        if (!string.IsNullOrWhiteSpace(content))
            Assert.DoesNotContain(content, lab.Admin.Log.Text);
    }

    [Theory]
    [InlineData("SecretFile")]
    [InlineData("PublisherTokenFile")]
    public async Task 憑證檔沒有讀取權限時只停用轉送(string setting)
    {
        var key = $"Relay:Cloudflare:{setting}";
        File.SetUnixFileMode(lab.Admin.Settings[key], UnixFileMode.None);

        await AssertRefusedAsync(key);
    }

    [Theory]
    [InlineData("Ntfy:TokenFile")]
    [InlineData("TestNotifications:PublisherTokenFile")]
    [InlineData("TestNotifications:SubscriberTokenFile")]
    public async Task 沿用管理或測試憑證時拒絕轉送(string other)
    {
        // 內容相同就算，複製成另一個檔案也不接受。
        lab.Admin.Settings[other] = lab.Admin.WriteSecret("copied", lab.Token);

        await AssertRefusedAsync("Relay:Cloudflare:PublisherTokenFile");
    }

    [Fact]
    public async Task 與監控埠相同時只停用轉送()
    {
        lab.Admin.Settings["Metrics:Listen"] = $"127.0.0.1:{lab.Port}";
        lab.Admin.Settings["Metrics:AllowedSources:0"] = "127.0.0.1/32";

        await lab.Admin.SignInAsync();

        Assert.Contains("Relay:Port", lab.Admin.Log.Text);
        Assert.Equal(403, (await lab.SendAsync("GET", "/metrics", "X-Forwarded-For: 203.0.113.9\r\n")).Status);
    }

    [Fact]
    public async Task 埠已被其他程式使用時只停用轉送()
    {
        using var occupied = new TcpListener(IPAddress.Loopback, lab.Port);
        occupied.Start();

        await lab.Admin.SignInAsync();

        Assert.Contains("Webhook 轉送沒有啟用", lab.Admin.Log.Text);
        Assert.Contains("Relay:Port", lab.Admin.Log.Text);
    }

    [Fact]
    public async Task ntfy離線不影響監聽與登入且停止後釋放埠()
    {
        await lab.Ntfy.DisposeAsync();

        await lab.Admin.SignInAsync();
        Assert.True(await lab.IsListeningAsync());

        await lab.Admin.StopAsync();
        Assert.False(await lab.IsListeningAsync());
    }

    /// <summary>後台可登入、轉送埠沒有監聽，日誌指出設定名稱而沒有憑證。</summary>
    private async Task AssertRefusedAsync(string key)
    {
        await lab.Admin.SignInAsync();

        Assert.False(await lab.IsListeningAsync());
        Assert.Contains("Webhook 轉送沒有啟用", lab.Admin.Log.Text);
        Assert.Contains(key, lab.Admin.Log.Text);
        Assert.DoesNotContain(lab.Secret, lab.Admin.Log.Text);
        Assert.DoesNotContain(lab.Token, lab.Admin.Log.Text);
    }
}
