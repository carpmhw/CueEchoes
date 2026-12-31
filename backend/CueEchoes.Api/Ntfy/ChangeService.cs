using CueEchoes.Api.Audit;

namespace CueEchoes.Api.Ntfy;

/// <summary>沒有送出變更的原因。</summary>
public sealed record Refusal(int Status, string Code, string Message);

/// <summary>
/// 一項要送往上游的變更。Check 以最新資料判斷能否執行；Applied 從讀回的資料判斷是否生效，無法讀回的操作（目前只有重設密碼）為 null。
/// Observe 是重讀的方式，只有 Token 操作需要另外查詢。Verify 說明結果未知時如何核對，Secret 取得回應中的明文。
/// </summary>
public sealed record Change(
    string Operation, Func<Observation, AuditTarget> Target, Func<Observation, Refusal?> Check, Func<Task<ProbeResult>> Send, Func<Observation, bool>? Applied)
{
    public Func<NtfyObserver, Task<Observation>> Observe { get; init; } = ntfy => ntfy.ObserveAsync(fresh: true);

    public Func<string> Verify { get; init; } = () => "";

    public Func<string?> Secret { get; init; } = () => null;
}

/// <summary>
/// 已送出的變更結果。AuditSaved 為 false 時結果沒有存入稽核，需要自行記下追蹤碼。
/// Secret 是剛建立的 Token 明文，只在這次回應出現；即使讀回失敗也要交出，否則沒有其他方式取得。
/// </summary>
public sealed record ChangeResult(AuditOutcome Outcome, string TrackingId, string Message, bool AuditSaved, string? Secret);

/// <summary>
/// 所有寫入共用的流程：重讀、檢查、記錄、送出一次、讀回核對、更新結果。端點只描述各自的條件，不能繞過其中任何一步。
/// </summary>
public sealed class ChangeService(NtfyObserver ntfy, WriteSwitches switches, CapabilityManifest manifest, AuditLog audit) : IDisposable
{
    // 上游沒有條件式更新。後台自己的變更依序執行，兩個工作階段才不會同時通過比對後互相覆寫；
    // 其他工具在比對之後的修改仍無法防止。
    private readonly SemaphoreSlim gate = new(1, 1);

    /// <summary>
    /// 執行一項變更。不接受取消：瀏覽器中途離開時仍要完成核對與稽核，否則不會知道變更是否生效。
    /// </summary>
    public async Task<IResult> ExecuteAsync(string actor, Change change)
    {
        var (refusal, result) = await ExecuteStepAsync(actor, change);
        return refusal is null ? Results.Ok(result) : Refuse(refusal);
    }

    // 精靈須在真正送出前記下追蹤碼；一般端點維持原來的 HTTP 映射。
    internal async Task<(Refusal? Refusal, ChangeResult? Result)> ExecuteStepAsync(
        string actor, Change change, Func<AuditEntry, Task>? starting = null)
    {
        await gate.WaitAsync();
        try
        {
            var before = await change.Observe(ntfy);
            var capability = switches.Apply(before.Capabilities).Single(c => c.Id == change.Operation);
            if (!capability.Enabled)
                return (new Refusal(StatusCodes.Status403Forbidden, "operation-disabled", capability.Reason!), null);
            // 規則可讀但帳號不可讀時，手上只剩舊的帳號資料，不能用來判斷是否受保護。
            if (before.Users.State != ReadState.Ok)
                return (new Refusal(StatusCodes.Status403Forbidden, "operation-disabled", $"無法確認帳號是否受保護。{before.Users.Reason}"), null);
            if (change.Check(before) is { } refusal)
                return (refusal, null);
            if (await audit.BeginAsync(actor, change.Operation, change.Target(before)) is not { } entry)
                return (new Refusal(StatusCodes.Status503ServiceUnavailable, "audit-unavailable", "無法寫入稽核紀錄，因此沒有送出變更。"), null);

            if (starting is not null) await starting(entry);
            var reply = await change.Send();
            var (outcome, message) = await ResolveAsync(change, reply);
            var saved = await audit.CompleteAsync(entry, outcome);
            return (null, new ChangeResult(outcome, entry.TrackingId, message, saved, change.Secret()));
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>把拒絕原因轉成回應，由前端直接顯示。</summary>
    public static IResult Refuse(Refusal refusal) => Results.Problem(
        statusCode: refusal.Status, title: refusal.Message, extensions: new Dictionary<string, object?> { ["code"] = refusal.Code });

    /// <summary>釋放鎖。</summary>
    public void Dispose() => gate.Dispose();

    /// <summary>
    /// 只有確定沒有執行才算失敗，只有讀回相符才算成功，其餘一律未知。
    /// 逾時後讀回還沒生效也是未知，因為 ntfy 可能仍在處理。
    /// </summary>
    private async Task<(AuditOutcome, string)> ResolveAsync(Change change, ProbeResult reply)
    {
        var response = CapabilityEvaluator.Judge(manifest[change.Operation], reply);
        if (reply.NotExecuted)
            return (AuditOutcome.Failed, $"ntfy 沒有執行這項變更。{response.Reason}");

        if (change.Applied is null)
            return response.State == ReadState.Ok
                ? (AuditOutcome.Succeeded, "ntfy 已接受這項變更。")
                : (AuditOutcome.Unknown, $"無法確認是否生效。{response.Reason}{change.Verify()}");

        var after = await change.Observe(ntfy);
        return after.Users.State == ReadState.Ok && after.Access.State == ReadState.Ok && change.Applied(after)
            ? (AuditOutcome.Succeeded, "變更已生效，並已重新讀取確認。")
            : (AuditOutcome.Unknown, $"無法確認是否生效。{response.Reason}{change.Verify()}");
    }
}
