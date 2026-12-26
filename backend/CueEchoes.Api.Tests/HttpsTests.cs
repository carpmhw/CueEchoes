using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;

namespace CueEchoes.Api.Tests;

/// <summary>確認後台直接提供 HTTPS 時的憑證與來源限制。</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class HttpsTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    private string Folder => Path.Combine(Path.GetDirectoryName(lab.PasswordFile)!, "keys", "https");

    private string CertificatePath => Path.Combine(Folder, "cueechoes.crt");

    private string KeyPath => Path.Combine(Folder, "cueechoes.key");

    /// <summary>由各測試自行啟動，才能先調整設定。</summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>停止後台。</summary>
    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Fact]
    public async Task 自簽憑證包含指定的位址且只能用於伺服器()
    {
        UseSelfSigned("192.168.1.10, nas.local");

        Assert.Null(await lab.StartAsync());

        using var certificate = X509Certificate2.CreateFromPemFile(CertificatePath, KeyPath);
        var names = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
        Assert.Equal(["cueechoes", "nas.local"], names.EnumerateDnsNames().Order());
        Assert.Equal([IPAddress.Parse("192.168.1.10")], names.EnumerateIPAddresses());
        Assert.Equal("1.3.6.1.5.5.7.3.1", Assert.Single(certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Single().EnhancedKeyUsages.Cast<Oid>()).Value);
        Assert.False(certificate.Extensions.OfType<X509BasicConstraintsExtension>().Single().CertificateAuthority);
        // 超過 825 天時，Apple 裝置不接受自行信任的憑證。
        Assert.InRange((certificate.NotAfter - certificate.NotBefore).TotalDays, 800, 825);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(KeyPath));
        Assert.Contains(Fingerprint(), lab.Log.Text);
        Assert.Contains($"{certificate.NotAfter.ToUniversalTime():yyyy-MM-dd}", lab.Log.Text);
        Assert.DoesNotContain(File.ReadAllText(KeyPath).Split('\n')[1], lab.Log.Text);
        Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(CertificatePath));
    }

    [Fact]
    public async Task 重新啟動後沿用自簽憑證()
    {
        UseSelfSigned("192.168.1.10");
        Assert.Null(await lab.StartAsync());
        var before = Fingerprint();

        lab.Time.Advance(TimeSpan.FromDays(790));
        Assert.Null(await lab.StartAsync());

        Assert.Equal(before, Fingerprint());
    }

    [Theory]
    [InlineData("位址")]
    [InlineData("到期")]
    [InlineData("無法使用")]
    public async Task 位址變更或即將到期或檔案損壞時更新(string reason)
    {
        UseSelfSigned("192.168.1.10");
        Assert.Null(await lab.StartAsync());
        var before = Fingerprint();
        Assert.DoesNotContain($"更新原因：{reason}", lab.Log.Text);

        if (reason == "位址")
            UseSelfSigned("192.168.1.11");
        else if (reason == "到期")
            lab.Time.Advance(TimeSpan.FromDays(800));
        else
            File.WriteAllText(KeyPath, "broken");
        Assert.Null(await lab.StartAsync());

        Assert.NotEqual(before, Fingerprint());
        Assert.Contains(Fingerprint(), lab.Log.Text);
        Assert.Contains($"更新原因：{reason}", lab.Log.Text);
        using var usable = X509Certificate2.CreateFromPemFile(CertificatePath, KeyPath);
    }

    [Theory]
    [InlineData("")]
    [InlineData("https://192.168.1.10")]
    [InlineData("192.168.1.10:8088")]
    [InlineData("nas local")]
    [InlineData("後台.local")]
    public async Task 連線位址不是IP或名稱時無法啟動(string names)
    {
        UseSelfSigned(names);

        Assert.Contains("SelfSignedCertificate:Names", await lab.StartAsync());
        Assert.False(File.Exists(CertificatePath));
    }

    [Fact]
    public async Task 使用自備憑證時不產生自簽憑證()
    {
        UseSelfSigned("192.168.1.10");
        var (certificate, key) = WriteCustom();
        UseCustom(certificate, key);

        Assert.Null(await lab.StartAsync());

        Assert.False(Directory.Exists(Folder));
        Assert.Contains(Fingerprint(certificate), lab.Log.Text);
    }

    [Theory]
    [InlineData("憑證不存在")]
    [InlineData("私鑰不符")]
    [InlineData("只換私鑰")]
    [InlineData("內容有誤")]
    public async Task 自備憑證無法使用時拒絕啟動且不改用自簽(string problem)
    {
        UseSelfSigned("192.168.1.10");
        var (certificate, key) = WriteCustom();
        if (problem == "憑證不存在")
            UseCustom(certificate + ".typo", key);
        else if (problem == "私鑰不符")
            UseCustom(certificate, WriteCustom("other").Key);
        else if (problem == "只換私鑰")
            UseCustom(CertificatePath, key);
        else
            UseCustom(lab.WriteSecret("broken.crt", "broken"), key);

        Assert.Contains("HTTPS 憑證", await lab.StartAsync());
        Assert.False(Directory.Exists(Folder));
        Assert.DoesNotContain(File.ReadAllText(key).Split('\n')[1], lab.Log.Text);
    }

    [Theory]
    [InlineData(null, "203.0.113.5", 200)]
    [InlineData("", "203.0.113.5", 200)]
    [InlineData("private", "192.168.1.20", 200)]
    [InlineData("private", "::ffff:192.168.1.20", 200)]
    [InlineData("private", "203.0.113.5", 403)]
    [InlineData("private", "100.64.0.5", 403)]
    [InlineData("private, 100.64.0.0/10", "100.64.0.5", 200)]
    [InlineData("private, 100.64.0.0/10", "192.168.1.20", 200)]
    [InlineData(" private , 100.64.0.0/10 ", "192.168.1.20", 200)]
    [InlineData(" private , 100.64.0.0/10 ", "100.64.0.5", 200)]
    [InlineData(" private , 100.64.0.0/10 ", "203.0.113.5", 403)]
    [InlineData("192.168.1.0/24", "192.168.1.20", 200)]
    [InlineData("192.168.1.0/24", "192.168.2.20", 403)]
    [InlineData("192.168.1.0/24", "127.0.0.1", 200)]
    public async Task 只有允許的來源可以使用(string? allowed, string source, int expected)
    {
        if (allowed is not null)
            lab.Settings["Access:AllowedSources"] = allowed;
        Assert.Null(await lab.StartAsync());

        foreach (var path in new[] { "/api/session", "/", "/login", "/healthz" })
        {
            // 沒有設定受信任的代理，偽造的轉送標頭不能改變結果。
            var response = await SendAsync(path, source, forwarded: expected == 200 ? "203.0.113.5" : "192.168.1.20");
            Assert.Equal(expected, response.Response.StatusCode);
            if (expected == 403)
            {
                Assert.Equal(0, response.Response.Headers.SetCookie.Count);
                Assert.Equal("source-not-allowed", (string?)JsonNode.Parse(await new StreamReader(response.Response.Body).ReadToEndAsync())!["code"]);
            }
        }
    }

    [Theory]
    [InlineData("192.168.1.20", 200)]
    [InlineData("203.0.113.5", 403)]
    public async Task 經由代理時依實際的用戶端判斷(string client, int expected)
    {
        lab.Settings["Access:AllowedSources"] = "private";
        lab.Settings["Proxy:TrustedSources:0"] = "192.168.1.2/32";
        Assert.Null(await lab.StartAsync());

        Assert.Equal(expected, (await SendAsync("/api/session", "192.168.1.2", client)).Response.StatusCode);
    }

    [Theory]
    [InlineData("   ")]
    [InlineData(",")]
    [InlineData(",private")]
    [InlineData("private,")]
    [InlineData("private,,100.64.0.0/10")]
    [InlineData("private,  ,100.64.0.0/10")]
    [InlineData("intranet")]
    [InlineData("0.0.0.0/0")]
    [InlineData("192.0.0.0/8")]
    [InlineData("private;192.168.1.0/24")]
    [InlineData("100.0.0.0/8")]
    public async Task 來源設定有誤或過寬時拒絕啟動(string allowed)
    {
        lab.Settings["Access:AllowedSources"] = allowed;

        Assert.Contains("Access:AllowedSources", (await Assert.ThrowsAsync<InvalidOperationException>(lab.StartAsync)).Message);
    }

    [Fact]
    public async Task 受信代理留空代表不信任任何代理()
    {
        lab.Settings["Proxy:TrustedSources:0"] = "";
        lab.Settings["Access:AllowedSources"] = "private";
        Assert.Null(await lab.StartAsync());

        Assert.Equal(403, (await SendAsync("/api/session", "203.0.113.5", "192.168.1.20")).Response.StatusCode);
    }

    /// <summary>與 compose.https.yaml 相同，讓 Kestrel 使用自簽憑證的位置。</summary>
    private void UseSelfSigned(string names)
    {
        lab.Settings["SelfSignedCertificate:Path"] = CertificatePath;
        lab.Settings["SelfSignedCertificate:Names"] = names;
        UseCustom(CertificatePath, KeyPath);
    }

    /// <summary>指定 Kestrel 使用的憑證。</summary>
    private void UseCustom(string certificate, string key)
    {
        lab.Settings["Kestrel:Endpoints:Https:Certificate:Path"] = certificate;
        lab.Settings["Kestrel:Endpoints:Https:Certificate:KeyPath"] = key;
    }

    /// <summary>寫入一組自備憑證。</summary>
    private (string Certificate, string Key) WriteCustom(string name = "custom")
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        return (lab.WriteSecret($"{name}.crt", certificate.ExportCertificatePem()), lab.WriteSecret($"{name}.key", key.ExportPkcs8PrivateKeyPem()));
    }

    /// <summary>憑證的 SHA-256 指紋，格式與瀏覽器顯示的相同。</summary>
    private string Fingerprint(string? path = null)
    {
        using var certificate = X509CertificateLoader.LoadCertificateFromFile(path ?? CertificatePath);
        return Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256));
    }

    /// <summary>以 HTTPS 直接連線，並附上轉送標頭。</summary>
    private Task<HttpContext> SendAsync(string path, string source, string forwarded) => lab.SendRawAsync(context =>
    {
        context.Connection.RemoteIpAddress = IPAddress.Parse(source);
        (context.Request.Method, context.Request.Path, context.Request.Scheme, context.Request.Host) = ("GET", path, "https", new HostString("192.168.1.10", 8088));
        context.Request.Headers["X-Forwarded-For"] = forwarded;
        context.Request.Headers["X-Forwarded-Proto"] = "https";
    });
}
