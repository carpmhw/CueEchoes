using System.Text.Json.Nodes;

namespace CueEchoes.ContractTests.Compatibility;

/// <summary>實際連線的一次唯讀探測結果；無法連線時 Status 為 null，內容不是 JSON 時 Body 為 null。</summary>
public sealed record ProbeResult(int? Status, JsonNode? Body);

/// <summary>一項操作在目前連線下能否使用，以及停用原因與人工步驟的文件錨點。</summary>
public sealed record Capability(string Id, bool Enabled, string? Reason, string? Manual);

public static class CapabilityEvaluator
{
    /// <summary>
    /// 以實測清單為上限，依實際連線結果逐項縮減，不會開放清單以外的操作。
    /// 寫入無法安全試探，因此要求版本與實測基準完全相同，且對應的讀取項目通過；
    /// 讀取可由本次回應直接證明，版本不同時仍可使用。
    /// </summary>
    public static IReadOnlyList<Capability> Evaluate(CapabilityManifest manifest, IReadOnlyDictionary<string, ProbeResult> probes)
    {
        var failures = manifest.Operations.ToDictionary(o => o.Id, o => DescribeFailure(o, probes.GetValueOrDefault(o.Id)));
        var versionFailure = failures["version.read"] is { } failure
            ? $"無法確認上游版本（{failure}），停用寫入。"
            : DescribeVersion(manifest.Baseline, probes["version.read"].Body!);

        return [.. manifest.Operations.Select(operation =>
        {
            var reason = operation.Status switch
            {
                OperationStatus.Unsupported => operation.Reason ?? "上游不支援。",
                OperationStatus.Unverified => operation.Reason ?? "尚未以真實上游驗證。",
                _ => (operation.Kind == OperationKind.Write ? versionFailure : null)
                    ?? operation.Requires.Select(id => failures[id]).FirstOrDefault(f => f is not null),
            };
            return new Capability(operation.Id, reason is null, reason, operation.Manual);
        })];
    }

    /// <summary>說明一項探測為何不能採信，通過時傳回 null。</summary>
    private static string? DescribeFailure(Operation operation, ProbeResult? probe) => probe switch
    {
        null => $"{operation.Id} 尚未探測。",
        { Status: null } => $"{operation.Id} 無法連線。",
        { Status: 401 or 403 } => $"{operation.Id} 缺少授權（HTTP {probe.Status}）。",
        { Status: not 200 } => $"{operation.Id} 回應異常（HTTP {probe.Status}）。",
        _ => ResponseField.FindMismatches(probe.Body, operation.Response) is { Count: > 0 } fields
            ? $"{operation.Id} 回應結構與實測版本不符：{string.Join("、", fields)}。"
            : null,
    };

    /// <summary>版本號與建置來源都要符合，避免自行編譯的同號版本被當成已驗證。映像只嵌入短雜湊，故以前綴比對。</summary>
    private static string? DescribeVersion(Baseline baseline, JsonNode body)
    {
        var (version, commit) = ((string)body["version"]!, (string)body["commit"]!);
        return version == baseline.Version && commit.Length >= 7 && baseline.Commit.StartsWith(commit)
            ? null
            : $"上游版本 {(version.Length == 0 ? "未知" : version)} 未經驗證（實測基準為 {baseline.Version}），停用寫入。";
    }
}
