using System.Security.Cryptography;
using System.Text;

namespace CueEchoes.Api.Identity;

/// <summary>
/// 首次設定用的一次性設定碼，證明操作者看得到服務日誌。只限制來源不夠，同一個內網的任何裝置都能搶先成為管理員。
/// 只存在記憶體，重新啟動即更換，也不會進入備份。核對與失效由端點的憑證鎖保護，這裡不另外加鎖。
/// </summary>
public sealed class AdminSetup
{
    /// <summary>不含容易混淆的 0、1、I、L、O。</summary>
    private const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

    private volatile string? code;

    /// <summary>還沒有管理員，正在等待首次設定。</summary>
    public bool Required => code is not null;

    /// <summary>產生設定碼並傳回分組後的寫法。只在啟動時確認沒有管理員後呼叫。</summary>
    public string Begin()
    {
        var value = RandomNumberGenerator.GetString(Alphabet, 12);
        code = value;
        return $"{value[..4]}-{value[4..8]}-{value[8..]}";
    }

    /// <summary>核對輸入的設定碼，不計較大小寫、空白與連字號。以固定時間比較，回應快慢不會透露猜中幾個字。</summary>
    public bool Matches(string entered) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(string.Concat(entered.Where(c => c != '-' && !char.IsWhiteSpace(c))).ToUpperInvariant()),
        Encoding.UTF8.GetBytes(code!));

    /// <summary>管理員確定保存後才呼叫，保存失敗時仍可用原本的設定碼再試。</summary>
    public void Complete() => code = null;
}
