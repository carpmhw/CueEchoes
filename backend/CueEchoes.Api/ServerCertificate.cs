using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace CueEchoes.Api;

/// <summary>後台憑證檔的狀態。External 代表後台沒有自己的憑證，期限只能到代理查核。</summary>
public enum CertificateState { Available, External, Unavailable }

/// <summary>後台直接提供 HTTPS 時使用的憑證。Kestrel 依設定的路徑載入，這裡只確保檔案可用。</summary>
public static class ServerCertificate
{
    /// <summary>Nginx 驗證上游時不比對 IP，因此自簽憑證固定包含這個名稱。</summary>
    private const string FixedName = "cueechoes";

    /// <summary>
    /// 確認憑證可用，傳回無法啟動的原因。沒有設定 HTTPS 時不做任何事。
    /// 只有設定指向自簽憑證的位置才會產生；自備憑證有問題時不改用自簽，避免設定打錯卻沒有發現。
    /// </summary>
    public static string? Prepare(IConfiguration configuration, TimeProvider time, ILogger logger)
    {
        var section = configuration.GetSection("Kestrel:Endpoints:Https:Certificate");
        if (section["Path"] is not { Length: > 0 } path)
            return null;
        var keyPath = section["KeyPath"];
        if (path == configuration["SelfSignedCertificate:Path"] && keyPath == Path.ChangeExtension(path, ".key"))
        {
            var names = (configuration["SelfSignedCertificate:Names"] ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            // 中文等名稱寫入憑證後會轉成另一種寫法，下次啟動比對不符就會一直重新產生，因此不接受。
            if (names.Length == 0 || !names.All(name => name.All(char.IsAscii) && Uri.CheckHostName(name) is UriHostNameType.Dns or UriHostNameType.IPv4))
                return "SelfSignedCertificate:Names 必須是瀏覽器連線用的 IP 或英文主機名稱，不含 https:// 與埠號，例如 192.168.1.10。";
            if (FindRenewalReason(path, keyPath, names, time) is { } reason)
            {
                Create(path, keyPath, names, time);
                logger.LogWarning("已產生自簽憑證，更新原因：{Reason}。瀏覽器與反向代理需要重新信任。", reason);
            }
        }

        try
        {
            using var certificate = X509Certificate2.CreateFromPemFile(path, keyPath);
            logger.LogInformation("HTTPS 憑證的 SHA-256 指紋：{Fingerprint}，到期日：{Expires:yyyy-MM-dd}",
                Convert.ToHexStringLower(certificate.GetCertHash(HashAlgorithmName.SHA256)), certificate.NotAfter.ToUniversalTime());
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return $"無法使用 HTTPS 憑證 {path} 與私鑰 {keyPath}：{exception.Message}";
        }
    }

    /// <summary>
    /// 每次重新讀取公開憑證檔，自備憑證更新後不必重新啟動。只讀這一個檔案，不碰私鑰也不連線探測，
    /// 因此不代表瀏覽器目前看到的憑證。無法讀取時不附原因，錯誤訊息會含檔案路徑。
    /// </summary>
    public static (CertificateState State, DateTimeOffset? ExpiresAt) ReadExpiry(IConfiguration configuration)
    {
        if (configuration["Kestrel:Endpoints:Https:Certificate:Path"] is not { Length: > 0 } path)
            return (CertificateState.External, null);
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificateFromFile(path);
            return (CertificateState.Available, certificate.NotAfter.ToUniversalTime());
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return (CertificateState.Unavailable, null);
        }
    }

    /// <summary>判斷是否要產生新的憑證，傳回原因；可以沿用時傳回 null。</summary>
    private static string? FindRenewalReason(string path, string keyPath, string[] names, TimeProvider time)
    {
        if (!File.Exists(path))
            return "第一次使用";
        try
        {
            using var certificate = X509Certificate2.CreateFromPemFile(path, keyPath);
            if (certificate.NotAfter.ToUniversalTime() < time.GetUtcNow().AddDays(30))
                return "到期日將近";
            var current = certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().Single();
            return current.EnumerateDnsNames().Concat(current.EnumerateIPAddresses().Select(address => address.ToString())).ToHashSet().SetEquals(names.Append(FixedName))
                ? null : "位址與設定不同";
        }
        catch (Exception exception) when (exception is IOException or CryptographicException or ArgumentException)
        {
            return "無法使用原本的檔案";
        }
    }

    /// <summary>產生只能用於伺服器的自簽憑證。先寫私鑰再寫憑證，中途停止時兩者不符，下次啟動會重新產生。</summary>
    private static void Create(string path, string keyPath, string[] names, TimeProvider time)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={FixedName}", key, HashAlgorithmName.SHA256);
        var alternatives = new SubjectAlternativeNameBuilder();
        foreach (var name in names.Append(FixedName).Distinct())
        {
            if (IPAddress.TryParse(name, out var address))
                alternatives.AddIpAddress(address);
            else
                alternatives.AddDnsName(name);
        }
        request.CertificateExtensions.Add(alternatives.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        // 往前留一小時，容許用戶端的時鐘稍慢。Apple 裝置只接受 825 天以內的憑證。
        var start = time.GetUtcNow().AddHours(-1);
        using var certificate = request.CreateSelfSigned(start, start.AddDays(825));

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Write(keyPath, key.ExportPkcs8PrivateKeyPem());
        Write(path, certificate.ExportCertificatePem());
    }

    /// <summary>以只有自己可讀的暫存檔寫完再改名，不會留下只寫一半的檔案。</summary>
    private static void Write(string path, string content)
    {
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(path + ".tmp", options))
            writer.Write(content + "\n");
        File.Move(path + ".tmp", path, overwrite: true);
    }
}
