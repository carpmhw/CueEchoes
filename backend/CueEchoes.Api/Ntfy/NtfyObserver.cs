using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CueEchoes.Api.Ntfy;

/// <summary>
/// ntfy 的一個帳號。Version 是上游資料（含它的規則）的指紋，修改時用來確認畫面看到的仍是現況。
/// </summary>
public sealed record NtfyUser(string Username, string Role, bool Provisioned, string Version);

/// <summary>一條權限規則。Topic 可能含萬用字元，保留上游原文；Username 為 * 時適用於所有人。</summary>
public sealed record AccessRule(string Username, string Topic, string Permission, bool Provisioned);

/// <summary>完整的權限規則，DefaultAccess 是沒有任何規則符合時的結果。</summary>
public sealed record AccessList(string DefaultAccess, IReadOnlyList<AccessRule> Rules);

/// <summary>
/// 一項資料的最近狀態。State 不是 Ok 時，LastValue 是先前成功取得的舊資料，從未成功則為 null；
/// 不以零或空清單代替，否則看起來像真的沒有資料。
/// </summary>
public sealed record Reading<T>(ReadState State, string? Reason, T? LastValue, DateTimeOffset? LastSuccessAt)
{
    public static readonly Reading<T> Empty = new(ReadState.NotProbed, null, default, null);

    /// <summary>成功時換成新值，失敗時只更新原因並保留舊資料與其時間。</summary>
    public Reading<T> Update(ReadOutcome outcome, Func<T> read, DateTimeOffset now) => outcome.State is ReadState.Ok or ReadState.Unverified
        ? new(outcome.State, outcome.Reason, read(), now)
        : this with { State = outcome.State, Reason = outcome.Reason };

    /// <summary>只轉換資料，狀態與時間不變。</summary>
    public Reading<TResult> Select<TResult>(Func<T, TResult> convert) =>
        new(State, Reason, LastValue is null ? default : convert(LastValue), LastSuccessAt);
}

/// <summary>同一時間點的所有觀測結果。</summary>
public sealed record Observation(
    DateTimeOffset At,
    Reading<bool?> Health,
    Reading<string> Version,
    Reading<IReadOnlyList<NtfyUser>> Users,
    Reading<AccessList> Access,
    IReadOnlyList<Capability> Capabilities);

/// <summary>
/// 查詢上游並保留最近一次成功的資料。只存在記憶體：帳號與規則以上游為準，不在後台另存一份。
/// </summary>
public sealed class NtfyObserver(INtfyAdminClient client, CapabilityManifest manifest, TimeProvider time) : IDisposable
{
    /// <summary>一個頁面會同時讀取數個端點，短時間內共用同一次查詢，數字才會一致。</summary>
    private static readonly TimeSpan Reuse = TimeSpan.FromSeconds(2);

    private readonly SemaphoreSlim gate = new(1, 1);
    private Observation latest = new(DateTimeOffset.MinValue, Reading<bool?>.Empty, Reading<string>.Empty,
        Reading<IReadOnlyList<NtfyUser>>.Empty, Reading<AccessList>.Empty, []);

    /// <summary>
    /// 取得目前狀態。上游失敗不會拋出例外，而是反映在各項的狀態。變更前後的核對必須指定 fresh，不可使用共用的結果。
    /// </summary>
    public async Task<Observation> ObserveAsync(bool fresh = false)
    {
        await gate.WaitAsync();
        try
        {
            if (fresh || time.GetUtcNow() - latest.At >= Reuse)
                latest = await RefreshAsync();
            return latest;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>釋放鎖。</summary>
    public void Dispose() => gate.Dispose();

    /// <summary>
    /// 健康檢查與管理查詢同時進行。兩項管理查詢則依序送出：憑證被拒時第二項不會再送，避免加倍消耗登入失敗額度；
    /// 連不上時也不必再等一次逾時。
    /// </summary>
    private async Task<Observation> RefreshAsync()
    {
        var checking = client.GetHealthAsync();
        var users = await client.GetUsersAsync();
        var version = users.Status is null ? users : await client.GetVersionAsync();
        var health = await checking;
        var now = time.GetUtcNow();

        // 狀態異常時 ntfy 會以 503 回報，與連不到服務是兩回事。
        var healthOutcome = health.Body is JsonObject body && body["healthy"]?.GetValueKind() == JsonValueKind.False
            ? new ReadOutcome(ReadState.Unhealthy, "ntfy 有回應，但回報本身狀態異常。")
            : CapabilityEvaluator.Judge(manifest["health.read"], health);

        return new Observation(
            now,
            latest.Health.Update(healthOutcome, () => true, now),
            latest.Version.Update(CapabilityEvaluator.JudgeVersion(manifest, version), () => (string)version.Body!["version"]!, now),
            latest.Users.Update(CapabilityEvaluator.Judge(manifest["users.list"], users), () => ReadUsers(users.Body!), now),
            latest.Access.Update(CapabilityEvaluator.Judge(manifest["acl.list"], users), () => ReadAccess(users.Body!), now),
            CapabilityEvaluator.Evaluate(manifest, new Dictionary<string, ProbeResult>
            {
                ["health.read"] = health,
                ["version.read"] = version,
                ["users.list"] = users,
                ["acl.list"] = users,
            }));
    }

    /// <summary>ntfy 以名為 * 的項目存放匿名權限，不是帳號，不列入清單與數量。</summary>
    private static IReadOnlyList<NtfyUser> ReadUsers(JsonNode body) =>
        [.. body.AsArray().Where(u => (string)u!["username"]! != "*")
            .Select(u => new NtfyUser((string)u!["username"]!, (string)u["role"]!, (bool?)u["provisioned"] ?? false,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(u.ToJsonString())))))];

    /// <summary>規則附在各帳號之下，攤平後保留所屬帳號。</summary>
    private static AccessList ReadAccess(JsonNode body) => new(
        (string)body.AsArray().First(u => u!["default_access"] is not null)!["default_access"]!,
        [.. body.AsArray().SelectMany(u => (u!["grants"]?.AsArray() ?? []).Select(g => new AccessRule(
            (string)u["username"]!, (string)g!["topic"]!, (string)g["permission"]!, (bool?)g["provisioned"] ?? false)))]);
}
