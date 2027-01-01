using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Ntfy;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetupInput(string Mode, string Sender, string Receiver, string[] Topics, [property: JsonRequired] int? Days, long Revision);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SetupConfirmation(Guid PlanId, long Revision, Guid RequestId);

/// <summary>單一管理員的差異預覽留在記憶體；確認後才持久化，重啟不會執行未確認的計畫。</summary>
public sealed partial class NotificationSetup(NotificationSources sources, NtfyObserver observer, WriteSwitches switches,
    ChangeService changes, INtfyAdminClient client, TimeProvider time, AuditLog audit) : IDisposable
{
    private sealed record Plan(NotificationBinding Job, long Revision, DateTimeOffset Until, string[] TokenIds);
    private volatile Plan? latest;
    private readonly SemaphoreSlim gate = new(1, 1);

    // 僅序列化設定異動；不鎖住一般帳號操作。
    public void Dispose() => gate.Dispose();

    // 讓前端沿用既有 ProblemDetails 錯誤顯示。
    private static IResult Error(string message, int status = 409) =>
        ChangeService.Refuse(new(status, status == 409 ? "changed" : status == 400 ? "invalid-input" : "operation-disabled", message));

    // 只比對權限、帳號及預設值，忽略不影響授權的觀測時間。
    private static string Fingerprint(Observation now) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { now.Users.LastValue, Access = now.Access.LastValue })));

    // 依 v2.41.0 的權限優先順序核對；平手時不推測上游會選哪一條。
    internal static string? Effective(IEnumerable<AccessRule> rules, string user, string topic, string fallback)
    {
        var matches = rules.Where(r => (r.Username == user || r.Username == "*") &&
                Regex.IsMatch(topic, @"\A" + Regex.Escape(r.Topic).Replace(@"\*", ".*") + @"\z", RegexOptions.NonBacktracking))
            .Select(r => (Rule: r, Rank: (r.Username != "*", r.Topic.Length + r.Topic.Count(c => c == '_'),
                r.Permission is "write-only" or "read-write", r.Topic.Contains('*'))))
            .OrderByDescending(r => r.Rank).Take(2).ToArray();
        if (matches.Length == 0) return fallback;
        return matches.Length == 2 && matches[0].Rank == matches[1].Rank ? null : matches[0].Rule.Permission;
    }

    // 只用本次讀取；不能拿前一次成功的資料當作本次授權。
    private static bool Ready(Observation now) => now.Version.State == ReadState.Ok && now.Users.State == ReadState.Ok &&
        now.Access.State == ReadState.Ok && now.Access.LastValue!.DefaultAccess is "read-only" or "write-only" or "deny-all" or "read-write";

    // 角色固定，不能由前端上傳權限字串。
    private static string Permission(BindingCredential c) => c.Role == "publisher" ? "write-only" : "read-only";

    // 只向瀏覽器揭露執行所需的摘要，永遠不序列化憑證實體。
    private static object View(NotificationBinding job, long revision, string? warning = null) => new
    {
        job.Id, revision, warning, job.Days,
        state = job.Steps.Any(s => s.State == "started") ? "review" : job.State,
        steps = job.Steps.OrderBy(s => s.Position).Select(s => new
        {
            s.Operation, s.Username, s.Topic, s.Label, s.State, s.TrackingId, s.StartedAt,
            permission = s.Operation == "acl.set" ? Permission(job.Credentials.Single(c => c.Username == s.Username)) : null,
        }),
        topics = job.Topics.Select(t => new { t.Topic, t.VerifiedAt }),
        credentials = job.Credentials.Select(c => new { c.Role, c.Username, c.Masked, c.ExpiresAt }),
    };

    // 計畫只保存輸入和觀測摘要；帳號尚不存在時須等建立後才能檢查其 Token 清單。
    internal async Task<IResult> PlanAsync(string actor, SetupInput input, AdminDbContext db)
    {
        if (input.Mode is not ("create" or "existing") || input.Sender == input.Receiver ||
            input.Sender == null || input.Receiver == null || input.Topics == null ||
            !ChangeEndpoints.UsernamePattern().IsMatch(input.Sender) || !ChangeEndpoints.UsernamePattern().IsMatch(input.Receiver) ||
            input.Days is < 1 or > 3650 || input.Topics.Length == 0 || input.Topics.Any(t => t is null || !sources.Allowed(t)))
            return Error("請確認兩個不同帳號、有效主題與效期。", 400);
        var settings = await sources.LoadAsync(db);
        if (settings.Revision != input.Revision || settings.Candidate != null) return Error("設定已變更或尚有作業，請重新整理。");
        if (!sources.HasKeys) return Error("請先設定持久化 DataProtection:Path 金鑰目錄。", 403);
        var now = await observer.ObserveAsync(fresh: true);
        if (!Ready(now)) return Error("無法核對版本、帳號或權限。", 403);
        var access = now.Access.LastValue!;
        var job = new NotificationBinding
        {
            Id = Guid.NewGuid(), Actor = actor, Origin = sources.Origin, Days = input.Days,
            RequestId = "", Fingerprint = Fingerprint(now),
            Credentials = [new() { Role = "publisher", Username = input.Sender }, new() { Role = "subscriber", Username = input.Receiver }],
            Topics = [.. input.Topics.Distinct().Select(t => new BindingTopic { Topic = t })],
        };
        var counts = new Dictionary<string, int>();
        var ids = new List<string>();
        var operation = input.Days == null ? "tokens.others.create" : "tokens.others.create-expiring";
        if (switches.DescribeClosed(operation) is { } blocked) return Error(blocked, 403);
        foreach (var c in job.Credentials)
        {
            if (input.Mode == "create")
            {
                if (now.Users.LastValue!.Any(u => u.Username == c.Username)) return Error("帳號已存在，請改名或選用現有帳號。");
                job.Steps.Add(new() { Username = c.Username, Operation = "users.create" });
                continue;
            }
            if (ChangeEndpoints.CheckTarget(now, c.Username, null) is { } refusal) return ChangeService.Refuse(refusal);
            var observed = await observer.ObserveTokensAsync(c.Username, fresh: true);
            if (Fingerprint(observed) != job.Fingerprint || observed.Tokens.State != ReadState.Ok ||
                !switches.Apply(observed.Capabilities).Single(x => x.Id == operation).Enabled)
                return Error("無法確認帳號或建立專用 Token 的權限。", 403);
            counts[c.Username] = observed.Tokens.LastValue!.Count;
            if (counts[c.Username] >= TokenEndpoints.MaximumTokens) return Error("帳號已達 60 枚 Token 上限。");
            ids.AddRange(observed.Tokens.LastValue.Select(t => c.Username + ":" + t.Id));
        }
        foreach (var c in job.Credentials)
        foreach (var t in job.Topics)
        {
            var own = access.Rules.Where(r => r.Username == c.Username && r.Topic == t.Topic).ToArray();
            var expected = Permission(c);
            if (own.Any(r => r.Provisioned || r.Permission != expected)) return Error("精確規則受保護或衝突，請先核對權限。");
            var simulated = own.Length == 0 ? access.Rules.Append(new(c.Username, t.Topic, expected, false)) : access.Rules;
            if (Effective(simulated, c.Username, t.Topic, access.DefaultAccess) != expected)
                return Error("萬用規則衝突或無法判定有效權限，請先核對。");
            if (own.Length == 0) job.Steps.Add(new() { Username = c.Username, Topic = t.Topic, Operation = "acl.set" });
        }
        var capabilities = switches.Apply(now.Capabilities);
        foreach (var op in job.Steps.Select(s => s.Operation).Distinct())
            if (capabilities.Single(c => c.Id == op).Reason is { } reason) return Error(reason, 403);
        foreach (var c in job.Credentials)
            job.Steps.Add(new() { Username = c.Username, Operation = operation, Label = $"CueEchoes-{c.Role}-{job.Id:N}" });
        for (var i = 0; i < job.Steps.Count; i++) job.Steps[i].Position = i;
        var plan = new Plan(job, settings.Revision, time.GetUtcNow().AddMinutes(5), [.. ids.Order()]);
        latest = plan;
        return Results.Ok(new
        {
            job.Id, plan.Revision, plan.Until, job.Days, counts,
            steps = job.Steps.Select(s => new { s.Operation, s.Username, s.Topic, s.Label,
                permission = s.Topic == null ? null : Permission(job.Credentials.Single(c => c.Username == s.Username)) }),
            notifications = job.Topics.Count,
            access.DefaultAccess, rules = access.Rules.Where(r => r.Username == "*" || r.Username == input.Sender || r.Username == input.Receiver),
            anonymous = job.Topics.Select(t => new { t.Topic, permission = Effective(access.Rules, "*", t.Topic, access.DefaultAccess) }),
        });
    }

    // 只允許原操作者讀取，重載頁面絕不續送。
    internal static async Task<IResult> ProgressAsync(Guid id, string actor, AdminDbContext db)
    {
        var job = await NotificationSources.Bindings(db).SingleOrDefaultAsync(b => b.Id == id && b.Actor == actor);
        return job is null ? Results.NotFound() : Results.Ok(View(job, (await db.NotificationSettings.SingleAsync()).Revision));
    }

    // 首次確認前重讀狀態；同一請求只會讀到已記錄的結果。
    internal async Task<IResult> ApplyAsync(string actor, SetupConfirmation input, AdminDbContext db)
    {
        await gate.WaitAsync();
        try
        {
            var s = await sources.LoadAsync(db);
            var requestId = input.RequestId.ToString("N");
            var prior = await NotificationSources.Bindings(db).SingleOrDefaultAsync(b => b.Id == input.PlanId);
            if (prior != null)
                return prior.Actor == actor && prior.RequestId == requestId ? Results.Ok(View(prior, s.Revision)) : Error("此計畫已確認。");
            var plan = latest;
            if (plan == null || plan.Job.Actor != actor || plan.Job.Id != input.PlanId || plan.Until <= time.GetUtcNow() ||
                plan.Revision != input.Revision || s.Revision != input.Revision || s.Candidate != null || input.RequestId == Guid.Empty ||
                await db.NotificationBindings.AnyAsync(b => b.RequestId == requestId)) return Error("計畫已失效，請重新預覽。");
            var job = plan.Job;
            var now = await observer.ObserveAsync(fresh: true);
            if (!Ready(now) || Fingerprint(now) != job.Fingerprint) return Error("上游狀態已變更，請重新預覽。");
            if (job.Steps.All(step => step.Operation != "users.create"))
            {
                var ids = new List<string>();
                foreach (var c in job.Credentials)
                {
                    var observed = await observer.ObserveTokensAsync(c.Username, fresh: true);
                    if (observed.Tokens.State != ReadState.Ok) return Error("無法核對 Token，請重新預覽。");
                    ids.AddRange(observed.Tokens.LastValue!.Select(t => c.Username + ":" + t.Id));
                }
                if (!ids.Order().SequenceEqual(plan.TokenIds)) return Error("Token 已變更，請重新預覽。");
            }
            job.RequestId = requestId;
            if (db.Entry(s).State == EntityState.Detached) db.NotificationSettings.Add(s);
            s.Candidate = job.Id;
            s.Revision++;
            db.NotificationBindings.Add(job);
            audit.AddCompleted(db, actor, "notification.setup", new(job.Credentials[0].Username));
            latest = null;
            if (await SaveSettingAsync(db) is { } failure) return failure;
            return await RunAsync(job, s.Revision, db);
        }
        finally { gate.Release(); }
    }

    // 本機操作及其稽核需在同一筆交易落地，失敗時禁止進入下一個上游動作。
    private static async Task<IResult?> SaveSettingAsync(AdminDbContext db)
    {
        try
        {
            await db.SaveChangesAsync();
            return null;
        }
        catch (DbUpdateException)
        {
            return ChangeService.Refuse(new(503, "audit-unavailable", "無法保存設定與稽核，請重新載入核對。"));
        }
    }

    // 先保存每一步的追蹤碼再送出；中斷留下 started，禁止自動重做。
    private async Task<IResult> RunAsync(NotificationBinding job, long revision, AdminDbContext db)
    {
        foreach (var step in job.Steps.Where(s => s.State == "waiting").OrderBy(s => s.Position))
        {
            var c = job.Credentials.Single(c => c.Username == step.Username);
            var user = c.Username;
            var create = step.Operation == "users.create";
            var token = step.Label != null;
            var permission = step.Topic == null ? null : Permission(c);
            AccessList? before = null;
            var change = new Change(step.Operation, _ => new(user, step.Topic, permission, step.Label),
                now =>
                {
                    if (!Ready(now) || Fingerprint(now) != job.Fingerprint || job.Topics.Any(t => !sources.Allowed(t.Topic)))
                        return new(409, "changed", "權限或主題已變更。");
                    before = now.Access.LastValue!;
                    if (create) return now.Users.LastValue!.Any(u => u.Username == user) ? new(409, "changed", "帳號已存在。") : null;
                    if (step.Topic != null && before.Rules.Any(r => r.Username == user && r.Topic == step.Topic))
                        return new(409, "changed", "規則已存在，請重新核對。");
                    return ChangeEndpoints.CheckTarget(now, user, null) ?? (token && now.Tokens.LastValue!.Count >= TokenEndpoints.MaximumTokens
                        ? new(409, "token-limit", "帳號已達 Token 上限。") : null);
                },
                async () =>
                {
                    if (create) return await client.CreateUserAsync(user, Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
                    if (!token) return await client.SetAccessAsync(user, step.Topic!, permission!);
                    var reply = await client.CreateTokenAsync(user, step.Label!, job.Days is { } days ? time.GetUtcNow().AddDays(days) : null);
                    if (reply is { Status: 200, Body: JsonObject body } && body["token"] is JsonValue value &&
                        value.TryGetValue<string>(out var secret) && NtfyAdminClient.TokenPattern().IsMatch(secret))
                    {
                        c.ProtectedValue = sources.Protector(c).Protect(secret);
                        c.TokenId = NtfyToken.Identify(secret);
                        c.Masked = $"tk_…{secret[^4..]}";
                        await db.SaveChangesAsync();
                    }
                    return reply;
                },
                after =>
                {
                    if (!Ready(after) || ChangeEndpoints.CheckTarget(after, user, null) != null) return false;
                    // 帳號和 Token 不該改動權限；補規則也只能增加已確認的那一條。
                    var expected = before!.Rules.ToHashSet();
                    if (step.Topic != null) expected.Add(new(user, step.Topic, permission!, false));
                    var observed = after.Access.LastValue!;
                    if (before.DefaultAccess != observed.DefaultAccess || observed.Rules.Count != expected.Count ||
                        !expected.SetEquals(observed.Rules)) return false;
                    job.Fingerprint = Fingerprint(after);
                    if (!token) return true;
                    if (after.Tokens.State != ReadState.Ok || after.Tokens.LastValue!.FirstOrDefault(t => t.Id == c.TokenId) is not { } found) return false;
                    c.ExpiresAt = found.ExpiresAt;
                    return true;
                })
            {
                Observe = o => token ? o.ObserveTokensAsync(user, fresh: true) : o.ObserveAsync(fresh: true),
            };
            try
            {
                var (refusal, result) = await changes.ExecuteStepAsync(job.Actor, change, async entry =>
                {
                    step.State = "started";
                    step.TrackingId = entry.TrackingId;
                    step.StartedAt = entry.StartedAt;
                    await db.SaveChangesAsync();
                });
                if (refusal != null) return Results.Ok(View(job, revision, refusal.Message));
                step.State = result!.Outcome == AuditOutcome.Succeeded && result.AuditSaved ? "done" : "review";
                if (step.State != "done") job.State = "review";
                else if (job.Steps.All(s => s.State == "done")) job.State = "pending";
                await db.SaveChangesAsync();
                if (job.State == "review") return Results.Ok(View(job, revision, result.AuditSaved ? result.Message : "稽核未保存，請記下追蹤碼。"));
            }
            catch (Exception e) when (e is DbUpdateException or CryptographicException)
            {
                job.State = "review";
                return Results.Ok(View(job, revision, "無法保存進度，請依追蹤碼核對可能已建立的資源。"));
            }
        }
        return Results.Ok(View(job, revision));
    }
}
