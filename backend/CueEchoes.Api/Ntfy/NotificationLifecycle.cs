using System.Text.Json.Serialization;
using CueEchoes.Api.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Ntfy;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record BindingAction(long Revision, string? Action = null, string? Topic = null);

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RotationInput(long Revision, [property: JsonRequired] int? Days);

public sealed partial class NotificationSetup
{
    // 換發使用目前的兩個帳號，仍須檢視差異及逐題驗證。
    internal async Task<IResult> RotateAsync(string actor, RotationInput input, AdminDbContext db)
    {
        var current = await sources.CurrentAsync();
        if (current.Active is not { } active || current.Problem != null) return Error("請先核對有效綁定。");
        return await PlanAsync(actor, new("existing", active.Credentials.Single(c => c.Role == "publisher").Username,
            active.Credentials.Single(c => c.Role == "subscriber").Username, current.Topics, input.Days, input.Revision), db);
    }

    // 啟用前重新確認身分、精確規則及有效權限，不能只採信先前成功的收件結果。
    private async Task<bool> ValidAsync(NotificationBinding job, ProbePair pair, TestNotificationService tests)
    {
        var now = await observer.ObserveAsync(fresh: true);
        if (!Ready(now) || !switches.Apply(now.Capabilities).Single(c => c.Id == "message.publish").Enabled) return false;
        var acl = now.Access.LastValue!;
        foreach (var c in job.Credentials)
        {
            if (ChangeEndpoints.CheckTarget(now, c.Username, null) != null) return false;
            foreach (var t in job.Topics)
            {
                if (!sources.Allowed(t.Topic) ||
                    !acl.Rules.Any(r => r.Username == c.Username && r.Topic == t.Topic && !r.Provisioned && r.Permission == Permission(c)) ||
                    Effective(acl.Rules, c.Username, t.Topic, acl.DefaultAccess) != Permission(c)) return false;
            }
            var credential = c.Role == "publisher" ? pair.Publisher : pair.Subscriber;
            if ((await tests.FindOwnerAsync(credential, c.Role)).Name != c.Username) return false;
        }
        return true;
    }

    // 設定與本機稽核一併提交。驗證前先消耗修訂值，斷線重播也不能再次發送。
    internal async Task<IResult> UpdateAsync(HttpContext context, AdminDbContext db, TestNotificationService tests,
        BindingAction input, Guid? id, string? action)
    {
        var actor = context.User.Identity!.Name!;
        await gate.WaitAsync();
        try
        {
            var s = await sources.LoadAsync(db);
            if (s.Revision != input.Revision || id != null && id != s.Candidate) return Error("設定已變更，請重新整理。");
            var target = id ?? s.Active;
            var job = await NotificationSources.Bindings(db).SingleOrDefaultAsync(b => b.Id == target && b.Actor == actor);
            if (id != null && job == null) return Results.NotFound();
            if (db.Entry(s).State == EntityState.Detached) db.NotificationSettings.Add(s);
            if (id != null)
            {
                if (action == "cancel")
                {
                    CancelCandidate(s, job!);
                }
                else if (action == "resume" && job!.State == "configuring" && job.Steps.All(step => step.State is "waiting" or "done"))
                {
                    if (job.Origin != sources.Origin || !sources.HasKeys || switches.DescribeClosed("tokens.others.create") != null)
                        return Error("請核對部署開關、金鑰與伺服器。", 403);
                    s.Revision++;
                    audit.AddCompleted(db, actor, "notification.resume", new(actor));
                    if (await SaveSettingAsync(db) is { } resumeFailure) return resumeFailure;
                    return await RunAsync(job, s.Revision, db);
                }
                else
                {
                    if (job!.State != "pending" || sources.Open(job) is not { } pair) return Error("候選綁定尚未就緒。");
                    if (switches.DescribeClosed("message.publish") is { } closed) return Error(closed, 403);
                    if (action == "verify")
                    {
                        var topic = job.Topics.SingleOrDefault(t => t.Topic == input.Topic);
                        if (topic == null || !sources.Allowed(topic.Topic)) return Error("請選擇允許的候選主題。", 400);
                        if (!await ValidAsync(job, pair, tests)) return Error("請核對候選帳號、憑證及有效權限。");
                        topic.VerifiedAt = null;
                        s.Revision++;
                        audit.AddCompleted(db, actor, "notification.verify", new(actor, topic.Topic));
                        if (await SaveSettingAsync(db) is { } verifyFailure) return verifyFailure;
                        var result = await tests.PublishAsync(context, topic.Topic, pair);
                        if (result is IValueHttpResult { Value: TestNotificationResult { Published: PublishState.Accepted, Received: true, AuditSaved: true } proof })
                        {
                            topic.VerifiedAt = time.GetUtcNow();
                            try { await db.SaveChangesAsync(); }
                            catch (DbUpdateException) { return Results.Ok(proof with { AuditSaved = false }); }
                        }
                        return result;
                    }
                    if (action != "activate" || job.Topics.Count == 0 || job.Topics.Any(t => t.VerifiedAt == null) || !await ValidAsync(job, pair, tests))
                        return Error("請先逐一驗證全部主題並核對上游權限。");
                    job.State = "active";
                    s.Active = id;
                    s.Source = "local";
                    s.Enabled = true;
                    s.Candidate = null;
                }
            }
            else
            {
                switch (action)
                {
                    case "disable":
                        s.Enabled = false;
                        break;
                    case "enable" when s.Source == "local" && job != null && sources.Open(job) is { } pair:
                        if (!await ValidAsync(job, pair, tests)) return Error("無法核對本機綁定。");
                        s.Enabled = true;
                        break;
                    case "remove" when job != null && s.Source == "local":
                        var topic = job.Topics.SingleOrDefault(t => t.Topic == input.Topic);
                        if (topic == null) return Error("主題已變更。");
                        job.Topics.Remove(topic);
                        if (job.Topics.Count == 0) s.Enabled = false;
                        break;
                    case "files" when sources.Deployed.Length > 0:
                        var files = await NotificationSources.FilesAsync(context.RequestServices.GetRequiredService<NtfyAdminClient>());
                        var sender = await tests.FindOwnerAsync(files.Publisher, "發送");
                        var receiver = await tests.FindOwnerAsync(files.Subscriber, "接收");
                        if (sender.Name == null || receiver.Name == null || sender.Name == receiver.Name) return Error("請核對兩個不同的一般帳號及檔案。");
                        s.Source = "files";
                        s.Active = null;
                        s.Enabled = true;
                        break;
                    default:
                        return Error("這項設定目前不可用。", 400);
                }
                // 其他分頁縮限或切換來源後，舊候選不能再把設定改回去。
                if (s.Candidate is { } pending)
                    CancelCandidate(s, await NotificationSources.Bindings(db).SingleAsync(b => b.Id == pending));
            }
            s.Revision++;
            audit.AddCompleted(db, actor, $"notification.{action}", new(actor, action == "remove" ? input.Topic : null));
            if (await SaveSettingAsync(db) is { } failure) return failure;
            return Results.Ok(new { s.Revision, s.Source, s.Enabled });
        }
        finally { gate.Release(); }
    }

    // 只清除本機候選密文，仍保留追蹤碼供後續核對上游資源。
    private static void CancelCandidate(NotificationSettings settings, NotificationBinding job)
    {
        job.State = "cancelled";
        settings.Candidate = null;
        foreach (var c in job.Credentials) c.ProtectedValue = null;
    }
}
