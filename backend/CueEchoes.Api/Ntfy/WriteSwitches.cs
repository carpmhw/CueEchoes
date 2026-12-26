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

    /// <summary>總開關。回復舊版等情況要先核對資料，不必逐項修改就能停止所有寫入。</summary>
    private readonly bool readOnly = configuration.GetValue<bool>("Writes:ReadOnly");

    // 建構時全部讀取，設定值打錯會在啟動時就失敗，而不是等到操作時。
    private readonly HashSet<string> enabled = [.. Names.Where(n => configuration.GetValue<bool>(n.Value)).Select(n => n.Key)];

    /// <summary>把上游能力縮減為後台真正能執行的操作，並說明停用原因。</summary>
    public IReadOnlyList<Capability> Apply(IReadOnlyList<Capability> capabilities) =>
        [.. capabilities.Select(c => c.Kind == OperationKind.Read || !c.Enabled || (!readOnly && enabled.Contains(c.Id))
            ? c
            : readOnly ? c with { Enabled = false, Reason = "後台目前以唯讀方式執行（部署設定 Writes:ReadOnly）。" }
            : c with { Enabled = false, Reason = Names.TryGetValue(c.Id, out var name) ? $"部署設定 {name} 尚未開放這項操作。" : "後台尚未提供這項操作。" })];
}
