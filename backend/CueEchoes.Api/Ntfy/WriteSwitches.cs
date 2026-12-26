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

    // 建構時全部讀取，設定值打錯會在啟動時就失敗，而不是等到操作時。
    private readonly HashSet<string> enabled = [.. Names.Where(n => configuration.GetValue<bool>(n.Value)).Select(n => n.Key)];

    /// <summary>把上游能力縮減為後台真正能執行的操作，並說明停用原因。</summary>
    public IReadOnlyList<Capability> Apply(IReadOnlyList<Capability> capabilities) =>
        [.. capabilities.Select(c => c.Kind == OperationKind.Read || !c.Enabled || enabled.Contains(c.Id)
            ? c
            : c with { Enabled = false, Reason = Names.TryGetValue(c.Id, out var name) ? $"部署設定 {name} 尚未開放這項操作。" : "後台尚未提供這項操作。" })];
}
