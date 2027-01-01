using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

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
/// 一枚 Token。Id 是明文的雜湊，用來指定撤銷對象；明文是隨機產生，無法由雜湊推回。
/// 刻意不用 record，避免自動產生的文字格式把明文寫進日誌。
/// </summary>
public sealed class NtfyToken(string value, string label, DateTimeOffset? expiresAt, DateTimeOffset? lastAccessAt, bool provisioned)
{
    /// <summary>完整明文，只供後端撤銷時使用，不可傳給前端。</summary>
    [JsonIgnore]
    public string Value { get; } = value;

    public string Id { get; } = Identify(value);

    /// <summary>只留最後四個字元，足以和服務的設定互相對照。</summary>
    public string Masked { get; } = $"tk_…{value[^4..]}";

    public string Label { get; } = label;

    /// <summary>null 代表不到期。</summary>
    public DateTimeOffset? ExpiresAt { get; } = expiresAt;

    /// <summary>ntfy 在建立時也會寫入，因此從未使用過的 Token 顯示的是建立時間。</summary>
    public DateTimeOffset? LastAccessAt { get; } = lastAccessAt;

    public bool Provisioned { get; } = provisioned;

    /// <summary>計算識別碼。</summary>
    public static string Identify(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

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
    IReadOnlyList<Capability> Capabilities)
{
    /// <summary>只有指定帳號時才會查詢，其餘情況為尚未檢查。</summary>
    public Reading<IReadOnlyList<NtfyToken>> Tokens { get; init; } = Reading<IReadOnlyList<NtfyToken>>.Empty;
}

/// <summary>
/// 查詢上游並保留最近一次成功的資料。只存在記憶體：帳號與規則以上游為準，不在後台另存一份。
/// </summary>
public sealed partial class NtfyObserver(INtfyAdminClient client, CapabilityManifest manifest, TimeProvider time) : IDisposable
{
    /// <summary>一個頁面會同時讀取數個端點，短時間內共用同一次查詢，數字才會一致。</summary>
    private static readonly TimeSpan Reuse = TimeSpan.FromSeconds(2);

    /// <summary>查詢 Token 的操作代號。能否管理 Token 依這項查詢的實際結果判定，不以個人端點推定。</summary>
    public const string TokenListOperation = "tokens.others.list";

    private readonly SemaphoreSlim gate = new(1, 1);
    private Dictionary<string, ProbeResult> probes = [];
    // 預覽只參考最後一次已核對的版本，不因快取到期而觸發網路請求。
    internal bool HasVerifiedTemplateVersion => latest.Version.State == ReadState.Ok && latest.Version.LastValue == manifest.Baseline.Version;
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

    /// <summary>
    /// 取得目前狀態並查詢一個帳號的 Token。Token 每次都重新查詢且不保留，明文才不會留在記憶體。
    /// 管理員的 Token 上游只允許在主機上管理，因此不送出查詢。
    /// </summary>
    public async Task<Observation> ObserveTokensAsync(string username, bool fresh = false)
    {
        var now = await ObserveAsync(fresh);
        var blocked = now.Users.State != ReadState.Ok ? now.Users.Reason
            : now.Users.LastValue!.FirstOrDefault(u => u.Username == username) switch
            {
                null => "ntfy 沒有這個帳號。",
                { Role: "user" } => null,
                { Role: "admin" } => "管理員的 Token 只能在 ntfy 主機上以指令管理。",
                _ => "無法判別這個帳號的角色，因此不能管理它的 Token。",
            };
        if (blocked is not null)
            return now with
            {
                Tokens = Reading<IReadOnlyList<NtfyToken>>.Empty with { Reason = blocked },
                Capabilities = [.. now.Capabilities.Select(c => manifest[c.Id] is { Status: OperationStatus.Supported } o && o.Requires.Contains(TokenListOperation)
                    ? c with { Enabled = false, Reason = blocked }
                    : c)],
            };

        var (probe, tokens) = await ProbeTokensAsync(username);
        return now with
        {
            Tokens = tokens,
            Capabilities = CapabilityEvaluator.Evaluate(manifest, new Dictionary<string, ProbeResult>(probes) { [TokenListOperation] = probe }),
        };
    }

    /// <summary>
    /// 盤點所有一般帳號的 Token。依序查詢：憑證被拒後用戶端會暫停送出，才不會同時消耗多次登入失敗額度。
    /// 只採用這次成功的結果，明文在換到下一個帳號之前就已捨棄。瀏覽器離開後不再查詢其餘帳號。
    /// </summary>
    public async Task<TokenInventory> ObserveInventoryAsync(CancellationToken leaving)
    {
        var users = (await ObserveAsync(fresh: true)).Users;
        if (users.State != ReadState.Ok)
            return new TokenInventory(time.GetUtcNow(), InventoryState.Unavailable, null, 0, [], users.Reason, []);

        List<TokenInventoryItem> items = [];
        List<TokenInventoryFailure> failures = [];
        var accounts = users.LastValue!.Where(u => u.Role == "user").ToList();
        foreach (var account in accounts)
        {
            leaving.ThrowIfCancellationRequested();
            var (_, tokens) = await ProbeTokensAsync(account.Username);
            if (tokens.State == ReadState.Ok)
                items.AddRange(tokens.LastValue!.Select(t => new TokenInventoryItem(
                    account.Username, new MaskedToken(t.Id, t.Masked, t.Label, t.ExpiresAt, t.LastAccessAt, t.Provisioned), Note: null)));
            else
                failures.Add(new TokenInventoryFailure(account.Username, tokens.State, tokens.Reason!, manifest[TokenListOperation].Manual));
        }
        var state = failures.Count == 0 ? InventoryState.Complete
            : failures.Count < accounts.Count ? InventoryState.Partial
            : InventoryState.Unavailable;
        return new TokenInventory(time.GetUtcNow(), state, accounts.Count, accounts.Count - failures.Count, failures,
            state == InventoryState.Unavailable ? "所有一般帳號的 Token 都沒有查詢成功。" : null, items);
    }

    /// <summary>
    /// 查詢一個帳號的 Token，單戶頁與盤點共用。能力檢查只看欄位型別；任一枚的內容無法採用時整份視為格式不符，
    /// 不能拋出例外，否則剛建立的明文會跟著遺失。
    /// </summary>
    private async Task<(ProbeResult Probe, Reading<IReadOnlyList<NtfyToken>> Tokens)> ProbeTokensAsync(string username)
    {
        var probe = await client.GetTokensAsync(username);
        if (CapabilityEvaluator.Judge(manifest[TokenListOperation], probe).State == ReadState.Ok && !probe.Body!.AsArray().All(IsUsable))
            probe = probe with { Body = null };
        return (probe, Reading<IReadOnlyList<NtfyToken>>.Empty.Update(
            CapabilityEvaluator.Judge(manifest[TokenListOperation], probe), () => ReadTokens(probe.Body!), time.GetUtcNow()));
    }

    /// <summary>判定健康檢查的結果。狀態異常時 ntfy 會以 503 回報，與連不到服務是兩回事。</summary>
    public static ReadOutcome JudgeHealth(CapabilityManifest manifest, ProbeResult health) =>
        health.Body is JsonObject body && body["healthy"]?.GetValueKind() == JsonValueKind.False
            ? new ReadOutcome(ReadState.Unhealthy, "ntfy 有回應，但回報本身狀態異常。")
            : CapabilityEvaluator.Judge(manifest["health.read"], health);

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

        probes = new Dictionary<string, ProbeResult>
        {
            ["health.read"] = health,
            ["version.read"] = version,
            ["users.list"] = users,
            ["acl.list"] = users,
        };
        return new Observation(
            now,
            latest.Health.Update(JudgeHealth(manifest, health), () => true, now),
            latest.Version.Update(CapabilityEvaluator.JudgeVersion(manifest, version), () => (string)version.Body!["version"]!, now),
            latest.Users.Update(CapabilityEvaluator.Judge(manifest["users.list"], users), () => ReadUsers(users.Body!), now),
            latest.Access.Update(CapabilityEvaluator.Judge(manifest["acl.list"], users), () => ReadAccess(users.Body!), now),
            CapabilityEvaluator.Evaluate(manifest, probes));
    }

    /// <summary>ntfy 以名為 * 的項目存放匿名權限，不是帳號，不列入清單與數量。</summary>
    private static IReadOnlyList<NtfyUser> ReadUsers(JsonNode body) =>
        [.. body.AsArray().Where(u => (string)u!["username"]! != "*")
            .Select(u => new NtfyUser((string)u!["username"]!, (string)u["role"]!, (bool?)u["provisioned"] ?? false,
                Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(u.ToJsonString())))))];

    /// <summary>Token 夠長才能遮罩，時間必須是可以表示的整數秒。</summary>
    private static bool IsUsable(JsonNode? token) =>
        NtfyAdminClient.TokenPattern().IsMatch((string)token!["token"]!)
        && new[] { token["expires"], token["last_access"] }.All(t =>
            t is null || (t.AsValue().TryGetValue<long>(out var seconds) && seconds >= 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()));

    /// <summary>
    /// 時間以秒計，0 代表不到期；沒有使用時間時欄位不存在。其他工具可能把 Token 誤貼在用途，先遮罩才不會流入清單與稽核。
    /// </summary>
    private static IReadOnlyList<NtfyToken> ReadTokens(JsonNode body) =>
        [.. body.AsArray().Select(t => new NtfyToken(
            (string)t!["token"]!, SecretPattern().Replace((string?)t["label"] ?? "", "tk_…"),
            (long)t["expires"]! is > 0 and var expires ? DateTimeOffset.FromUnixTimeSeconds(expires) : null,
            (long?)t["last_access"] is { } used ? DateTimeOffset.FromUnixTimeSeconds(used) : null,
            (bool?)t["provisioned"] ?? false))];

    [GeneratedRegex("tk_[-_A-Za-z0-9]+")]
    private static partial Regex SecretPattern();

    /// <summary>規則附在各帳號之下，攤平後保留所屬帳號。</summary>
    private static AccessList ReadAccess(JsonNode body) => new(
        (string)body.AsArray().First(u => u!["default_access"] is not null)!["default_access"]!,
        [.. body.AsArray().SelectMany(u => (u!["grants"]?.AsArray() ?? []).Select(g => new AccessRule(
            (string)u["username"]!, (string)g!["topic"]!, (string)g["permission"]!, (bool?)g["provisioned"] ?? false)))]);
}
