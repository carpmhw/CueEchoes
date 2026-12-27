namespace CueEchoes.Api.Ntfy;

/// <summary>
/// 管理員對一枚 Token 的備註，只存在後台。TokenId 是明文的雜湊；同時以帳號為鍵，換發後的新 Token 才不會沿用。
/// Token 在上游消失後仍保留，因為查不到不一定代表已經撤銷。
/// </summary>
public sealed class TokenNote
{
    public required string Username { get; init; }

    public required string TokenId { get; init; }

    public required string Note { get; set; }
}
