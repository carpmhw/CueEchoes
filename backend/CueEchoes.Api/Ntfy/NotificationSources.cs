using System.Security.Cryptography;
using CueEchoes.Api.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Ntfy;

/// <summary>一次試送只解析一次身分，檔案換版不會影響已核對的請求。</summary>
internal sealed class ProbeCredential(string key, string? value, string? owner = null)
{
    internal string Key => key;
    internal string? Value => value;
    internal string? Owner => owner;
}

internal sealed record ProbePair(ProbeCredential Publisher, ProbeCredential Subscriber);
internal sealed record ProbeSource(NotificationSettings Settings, NotificationBinding? Active, string[] Topics, string? Problem);

public sealed class NotificationSources(IDbContextFactory<AdminDbContext> databases, IConfiguration configuration,
    IDataProtectionProvider keys, TimeProvider time)
{
    internal string[] Deployed { get; } = configuration.GetSection("TestNotifications:Topics").Get<string[]>()?.Distinct(StringComparer.Ordinal).ToArray() ?? [];
    internal string Origin { get; } = Uri.TryCreate(configuration["Ntfy:Url"], UriKind.Absolute, out var url) ? url.GetLeftPart(UriPartial.Authority) : "";
    internal bool HasKeys => !string.IsNullOrWhiteSpace(configuration["DataProtection:Path"]);
    internal bool AllowCustom { get; } = configuration.GetValue<bool>("TestNotifications:AllowCustom");
    internal bool AllowTemplates { get; } = configuration.GetValue<bool>("TestNotifications:AllowTemplates");

    // 訂閱建立期間可能解除登錄，使用新的資料庫快照避開原本追蹤的實體。
    internal async Task<bool> RegisteredAsync(TemplateName item)
    {
        await using var db = await databases.CreateDbContextAsync();
        return await TemplateCatalog.ResolveAsync(db, item.Id) == item;
    }

    // 尚未選擇來源時才依舊部署決定預設值。
    internal async Task<NotificationSettings> LoadAsync(AdminDbContext db) =>
        await db.NotificationSettings.SingleOrDefaultAsync() ?? new NotificationSettings
        {
            Source = Deployed.Length > 0 ? "files" : "unset", Enabled = Deployed.Length > 0,
        };

    // 主題、角色與作業屬於同一個候選版本。
    internal static IQueryable<NotificationBinding> Bindings(AdminDbContext db) =>
        db.NotificationBindings.Include(b => b.Topics).Include(b => b.Credentials).Include(b => b.Steps).AsSingleQuery();

    // 以明確保存的主題為起點，部署範圍只能進一步縮小。
    internal bool Allowed(string topic) => ChangeEndpoints.TopicPattern().IsMatch(topic) && (Deployed.Length == 0 || Deployed.Contains(topic));

    // 即使部署仍有檔案，也不能補用另一個來源的憑證。
    internal async Task<ProbeSource> CurrentAsync()
    {
        await using var db = await databases.CreateDbContextAsync();
        var settings = await LoadAsync(db);
        if (settings.Source == "unset")
            return new(settings, null, [], "部署設定 TestNotifications:Topics 沒有指定測試主題，請先設定。");
        if (settings.Source == "files")
            return new(settings, null, Deployed, !settings.Enabled ? "已停用測試通知。" : Deployed.Length == 0 ? "檔案模式缺少部署主題。" : null);
        var active = await Bindings(db).SingleOrDefaultAsync(b => b.Id == settings.Active);
        string[] topics = active?.Topics.Where(t => t.VerifiedAt != null && Allowed(t.Topic)).Select(t => t.Topic).ToArray() ?? [];
        var problem = !settings.Enabled ? "已停用測試通知。"
            : settings.Source != "local" || active is not { State: "active" } || Open(active) is null
                ? "無法使用本機綁定，請核對 ntfy 位址、金鑰與憑證效期或重新綁定。"
            : topics.Length == 0 ? "沒有符合部署限制的已驗證主題。" : null;
        return new(settings, active, topics, problem);
    }

    // 將密文限於相同的伺服器、角色及帳號，防止跨用途交換。
    internal IDataProtector Protector(BindingCredential credential) =>
        keys.CreateProtector("CueEchoes.TestNotifications.v1", Origin, credential.Role, credential.Username);

    // 解密失敗一律停發，避免還原舊資料時誤用備援檔案。
    internal ProbePair? Open(NotificationBinding binding)
    {
        if (!HasKeys || Origin.Length == 0 || binding.Origin != Origin || binding.Credentials.Count != 2)
            return null;
        var roles = new Dictionary<string, ProbeCredential>();
        foreach (var c in binding.Credentials)
        {
            if (c.ProtectedValue is null || c.ExpiresAt <= time.GetUtcNow()) return null;
            try
            {
                var value = Protector(c).Unprotect(c.ProtectedValue);
                if (NtfyToken.Identify(value) != c.TokenId) return null;
                roles[c.Role] = new ProbeCredential($"local:{c.Role}", value, c.Username);
            }
            catch (CryptographicException)
            {
                return null;
            }
        }
        return roles.TryGetValue("publisher", out var publisher) && roles.TryGetValue("subscriber", out var subscriber)
            && publisher.Owner != subscriber.Owner ? new(publisher, subscriber) : null;
    }

    // 檔案模式逐次載入，讓維運人員可在運行中換發。
    internal static async Task<ProbePair> FilesAsync(NtfyAdminClient client) =>
        new(await client.ReadCredentialAsync("TestNotifications:PublisherTokenFile"),
            await client.ReadCredentialAsync("TestNotifications:SubscriberTokenFile"));
}
