using System.Text.Json.Nodes;

namespace CueEchoes.Api.Ntfy;

/// <summary>一項讀取的結果分類。畫面依它決定說明與下一步，因此每種成因分開，不合併成單一的「失敗」。</summary>
public enum ReadState
{
    Ok,
    NotConfigured,
    MissingToken,
    Unreachable,
    Timeout,
    Interrupted,
    InsecureConnection,
    Redirected,
    Unauthorized,
    Throttled,
    UpstreamError,
    Malformed,
    Unhealthy,
    Unverified,
    NotProbed,
}

/// <summary>
/// 實際連線的一次唯讀探測結果。沒有取得回應時 Status 為 null，原因在 Failure；內容不是 JSON 時 Body 為 null。
/// </summary>
public sealed record ProbeResult(int? Status, JsonNode? Body, ReadState Failure = ReadState.Unreachable)
{
    /// <summary>上游確定沒有執行：明確拒絕，或還沒送達就失敗。逾時、中斷與 5xx 都可能已經執行。</summary>
    public bool NotExecuted => Status is >= 300 and < 500 || (Status is null && Failure is not (ReadState.Timeout or ReadState.Interrupted));
}

/// <summary>判定結果，可用時沒有 Reason。</summary>
public sealed record ReadOutcome(ReadState State, string? Reason);

/// <summary>一項操作在目前連線下能否使用，以及停用原因與人工步驟的文件錨點。</summary>
public sealed record Capability(string Id, string Title, OperationKind Kind, bool Enabled, string? Reason, string? Manual);

public static class CapabilityEvaluator
{
    // 命名模板只擴充測試發布；缺少實測證據不可影響基本或自訂通知。
    public static bool SupportsTemplates(CapabilityManifest manifest) =>
        manifest.Templates is { Method: "POST", Path: "/{topic}", Header: "X-Template", MediaType: "application/json",
            VerifiedNames: ["github", "grafana", "alertmanager", "ce-proxmox"] };

    /// <summary>試送表單可以指定的選項。清單與程式使用的標頭必須一致，沒有實測證據的選項不開放。</summary>
    public static string[] TemplateOptions(CapabilityManifest manifest) =>
        [.. new[] { ("markdown", "X-Markdown"), ("icon", "X-Icon") }
            .Where(o => manifest.Templates?.OptionHeaders.GetValueOrDefault(o.Item1) == o.Item2).Select(o => o.Item1)];

    /// <summary>
    /// 以實測清單為上限，依實際連線結果逐項縮減，不會開放清單以外的操作。
    /// 寫入無法安全試探，因此要求版本與實測基準完全相同，且對應的讀取項目通過；
    /// 讀取可由本次回應直接證明，版本不同時仍可使用。
    /// </summary>
    public static IReadOnlyList<Capability> Evaluate(CapabilityManifest manifest, IReadOnlyDictionary<string, ProbeResult> probes)
    {
        var failures = manifest.Operations.ToDictionary(o => o.Id, o => Judge(o, probes.GetValueOrDefault(o.Id)).Reason);
        var versionFailure = JudgeVersion(manifest, probes.GetValueOrDefault("version.read")).Reason;

        return [.. manifest.Operations.Select(operation =>
        {
            var reason = operation.Status switch
            {
                OperationStatus.Unsupported => operation.Reason ?? "上游不支援。",
                OperationStatus.Unverified => operation.Reason ?? "尚未以真實上游驗證。",
                _ => (operation.Kind == OperationKind.Write && versionFailure is not null ? $"{versionFailure}寫入維持停用。" : null)
                    ?? operation.Requires.Select(id => failures[id]).FirstOrDefault(f => f is not null),
            };
            return new Capability(operation.Id, operation.Title, operation.Kind, reason is null, reason, operation.Manual);
        })];
    }

    /// <summary>說明一項探測能否採信。</summary>
    public static ReadOutcome Judge(Operation operation, ProbeResult? probe)
    {
        var (state, detail) = probe switch
        {
            // 查詢 Token 會取得明文，因此總覽不預先檢查。
            null => (ReadState.NotProbed, operation.Id == NtfyObserver.TokenListOperation ? "要開啟該帳號的 Token 頁才會檢查" : "尚未檢查"),
            { Status: null } => (probe.Failure, probe.Failure switch
            {
                ReadState.NotConfigured => "沒有完成：尚未設定 ntfy 的位址",
                ReadState.MissingToken => "沒有完成：找不到可用的管理 Token",
                ReadState.Timeout => "沒有完成：ntfy 逾時未回應",
                ReadState.Interrupted => "沒有完成：與 ntfy 的連線中途中斷",
                ReadState.InsecureConnection => "沒有完成：無法與 ntfy 建立安全連線，已中止",
                _ => "沒有完成：無法連線到 ntfy",
            }),
            { Status: 401 or 403 } => (ReadState.Unauthorized, $"缺少授權（HTTP {probe.Status}）"),
            { Status: 429 } => (ReadState.Throttled, "暫時被 ntfy 限制請求（HTTP 429）"),
            { Status: >= 300 and < 400 } => (ReadState.Redirected, $"被要求轉往其他位址，已中止（HTTP {probe.Status}）"),
            { Status: not 200 } => (ReadState.UpstreamError, $"回應異常（HTTP {probe.Status}）"),
            _ => ResponseField.FindMismatches(probe.Body, operation.Response) is { Count: > 0 } fields
                ? (ReadState.Malformed, $"回應格式與實測版本不符：{string.Join("、", fields)}")
                : (ReadState.Ok, null),
        };
        return new ReadOutcome(state, detail is null ? null : $"{operation.Title}{detail}。");
    }

    /// <summary>
    /// 判定版本是否就是實測過的那一版。版本號與建置來源都要符合，避免自行編譯的同號版本被當成已驗證；
    /// 映像只嵌入短雜湊，故以前綴比對。
    /// </summary>
    public static ReadOutcome JudgeVersion(CapabilityManifest manifest, ProbeResult? probe)
    {
        var outcome = Judge(manifest["version.read"], probe);
        if (outcome.State != ReadState.Ok)
            return outcome;
        var (version, commit) = ((string)probe!.Body!["version"]!, (string)probe.Body["commit"]!);
        return version == manifest.Baseline.Version && commit.Length >= 7 && manifest.Baseline.Commit.StartsWith(commit)
            ? outcome
            : new ReadOutcome(ReadState.Unverified, $"上游版本 {(version.Length == 0 ? "未知" : version)} 未經驗證，實測過的是 {manifest.Baseline.Version}。");
    }
}
