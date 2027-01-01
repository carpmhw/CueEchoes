namespace CueEchoes.Api.Ntfy;

/// <summary>
/// 部署時逐項開放的寫入操作，預設全部關閉。只會縮減上游能力，不能開放上游沒有通過驗證的操作。
/// </summary>
public sealed class WriteSwitches(IConfiguration configuration)
{
    private static readonly Dictionary<string, string> Names = new()
    {
        ["users.create"] = "Writes:CreateUser",
        ["users.password"] = "Writes:ResetPassword",
        ["users.delete"] = "Writes:DeleteUser",
        ["acl.set"] = "Writes:SetAccess",
        ["acl.remove"] = "Writes:RemoveAccess",
        ["tokens.others.create"] = "Writes:CreateToken",
        ["tokens.others.create-expiring"] = "Writes:CreateToken",
        ["tokens.others.revoke"] = "Writes:RevokeToken",
        ["message.publish"] = "Writes:SendTest",
    };

    private const string ReadOnlyReason = "後台目前以唯讀方式執行（部署設定 Writes:ReadOnly）。";

    /// <summary>總開關。回復舊版等情況要先核對資料，不必逐項修改就能停止所有寫入。</summary>
    private readonly bool readOnly = configuration.GetValue<bool>("Writes:ReadOnly");

    // 建構時全部讀取，設定值打錯會在啟動時就失敗，而不是等到操作時。
    private readonly HashSet<string> enabled = [.. Names.Where(n => configuration.GetValue<bool>(n.Value)).Select(n => n.Key)];

    /// <summary>把上游能力縮減為後台真正能執行的操作，並說明停用原因。</summary>
    public IReadOnlyList<Capability> Apply(IReadOnlyList<Capability> capabilities) =>
        [.. capabilities.Select(c => c.Kind == OperationKind.Read || !c.Enabled || (!readOnly && enabled.Contains(c.Id))
            ? c
            : c with { Enabled = false, Reason = DescribeClosed(c.Id) ?? (readOnly ? ReadOnlyReason : "後台尚未提供這項操作。") })];

    /// <summary>
    /// 總覽不查詢 Token，上游能力一律是「尚未檢查」，會蓋過真正的部署限制。
    /// 開關沒有開放時不必檢查上游就能確定不能使用，因此改為說明開關；其他操作仍以上游的原因為先。
    /// </summary>
    public IReadOnlyList<Capability> ApplyToOverview(IReadOnlyList<Capability> capabilities) =>
        [.. Apply(capabilities).Select(c => c.Id.StartsWith("tokens.others.") && DescribeClosed(c.Id) is { } closed ? c with { Reason = closed } : c)];

    /// <summary>部署設定沒有開放這項操作的原因；已開放，或後台沒有提供這項操作時傳回 null。</summary>
    internal string? DescribeClosed(string id) =>
        !Names.TryGetValue(id, out var name) ? null
        : readOnly ? ReadOnlyReason
        : enabled.Contains(id) ? null
        : $"部署設定 {name} 尚未開放這項操作。";
}
