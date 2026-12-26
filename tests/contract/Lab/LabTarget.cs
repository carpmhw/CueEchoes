using System.Net;

namespace CueEchoes.ContractTests.Lab;

/// <summary>測試目標不是當次建立的隔離實例。</summary>
public sealed class LabTargetException(string message) : Exception(message);

/// <summary>判斷使用者指定的位址能否作為隔離實例的發布位址。</summary>
public static class LabTarget
{
    /// <summary>
    /// 只接受明確寫出埠號的回環 IP。不接受 localhost 等名稱，因為名稱解析結果不受測試控制。
    /// 通過檢查只代表「可在此位址建立實例」，不代表可以連到該位址上既有的服務。
    /// </summary>
    public static Uri Parse(string address)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttp
            || !IPAddress.TryParse(uri.Host, out var ip) || !ip.Equals(IPAddress.Loopback)
            || uri.IsDefaultPort
            || uri.UserInfo.Length > 0
            || uri.PathAndQuery != "/" || uri.Fragment.Length > 0)
            throw new LabTargetException("測試只能在 http://127.0.0.1:<埠號> 建立隔離實例，已拒絕指定的位址，未送出任何請求。");
        return uri;
    }
}

/// <summary>擋下所有不是送往當次實例的請求，作為測試程式寫錯網址時的最後防線。</summary>
public sealed class LabGuardHandler(Uri origin, HttpMessageHandler inner) : DelegatingHandler(inner)
{
    /// <summary>來源不符就在送出前終止。</summary>
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Uri.Compare(request.RequestUri, origin, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) != 0)
            throw new LabTargetException("請求的目標不是當次建立的隔離實例，已在送出前終止。");
        return base.SendAsync(request, cancellationToken);
    }
}
