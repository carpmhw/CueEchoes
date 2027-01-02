using CueEchoes.Api.Audit;
using CueEchoes.Api.Ntfy;
using CueEchoes.Api.Relay;
using CueEchoes.Api.Templates;
using CueEchoes.Api.Topics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace CueEchoes.Api.Identity;

/// <summary>後台自己的資料，與 ntfy 的帳號完全分開。只有單一管理員，因此不使用角色。</summary>
public sealed class AdminDbContext(DbContextOptions<AdminDbContext> options) : IdentityUserContext<IdentityUser>(options)
{
    public DbSet<TopicNote> TopicNotes => Set<TopicNote>();

    public DbSet<TokenNote> TokenNotes => Set<TokenNote>();
    public DbSet<NotificationSettings> NotificationSettings => Set<NotificationSettings>();
    public DbSet<NotificationBinding> NotificationBindings => Set<NotificationBinding>();
    public DbSet<TemplateName> TemplateNames => Set<TemplateName>();
    public DbSet<TemplateCatalogState> TemplateCatalog => Set<TemplateCatalogState>();
    public DbSet<NotificationTemplate> NotificationTemplates => Set<NotificationTemplate>();
    public DbSet<NotificationTemplateRevision> NotificationTemplateRevisions => Set<NotificationTemplateRevision>();

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<AuditReview> AuditReviews => Set<AuditReview>();

    public DbSet<RelayState> RelayStates => Set<RelayState>();
    public DbSet<RelayDelivery> RelayDeliveries => Set<RelayDelivery>();

    /// <summary>SQLite 不能直接比較 DateTimeOffset，因此以 UTC 毫秒保存；結果存成文字，直接查看資料庫時也看得懂。</summary>
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var utc = new ValueConverter<DateTimeOffset, long>(v => v.ToUnixTimeMilliseconds(), v => DateTimeOffset.FromUnixTimeMilliseconds(v));
        builder.Entity<IdentityUser>().Property<DateTimeOffset?>("LastSuccessfulLoginAt").HasConversion(utc);
        builder.Entity<TokenNote>().HasKey(n => new { n.Username, n.TokenId });
        builder.Entity<NotificationSettings>().Property(n => n.Revision).IsConcurrencyToken();
        builder.Entity<TemplateName>().HasIndex(t => t.Name).IsUnique();
        builder.Entity<TemplateCatalogState>().HasData(new TemplateCatalogState { Id = 1 });
        builder.Entity<NotificationTemplate>(template =>
        {
            // 封存後名稱可以重新使用，歷史仍留在原本的草稿。
            template.HasIndex(t => t.Name).IsUnique().HasFilter("ArchivedAt IS NULL");
            template.HasOne<TemplateName>().WithOne().HasForeignKey<NotificationTemplate>(t => t.CatalogId).OnDelete(DeleteBehavior.SetNull);
            template.Property(t => t.UpdatedAt).HasConversion(utc);
            template.Property(t => t.ArchivedAt).HasConversion(utc);
            template.Property(t => t.LinkedAt).HasConversion(utc);
        });
        builder.Entity<NotificationTemplateRevision>(revision =>
        {
            revision.HasKey(r => new { r.TemplateId, r.Number });
            revision.HasOne<NotificationTemplate>().WithMany().HasForeignKey(r => r.TemplateId);
            revision.Property(r => r.CreatedAt).HasConversion(utc);
            revision.Property(r => r.TestedAt).HasConversion(utc);
            revision.Property(r => r.TestOutcome).HasConversion<string>();
        });
        builder.Entity<NotificationBinding>(binding =>
        {
            binding.HasIndex(b => b.RequestId).IsUnique();
            binding.HasMany(b => b.Topics).WithOne().HasForeignKey(t => t.BindingId);
            binding.HasMany(b => b.Credentials).WithOne().HasForeignKey(c => c.BindingId);
            binding.HasMany(b => b.Steps).WithOne().HasForeignKey(s => s.BindingId);
        });
        builder.Entity<BindingTopic>().HasKey(t => new { t.BindingId, t.Topic });
        builder.Entity<BindingCredential>().HasKey(c => new { c.BindingId, c.Role });
        builder.Entity<BindingStep>().HasKey(s => new { s.BindingId, s.Position });
        builder.Entity<AuditReview>(review =>
        {
            review.HasKey(r => r.AuditEntryId);
            review.HasOne<AuditEntry>().WithOne().HasForeignKey<AuditReview>(r => r.AuditEntryId).OnDelete(DeleteBehavior.Cascade);
            review.Property(r => r.ReviewedAt).HasConversion(utc);
        });
        builder.Entity<RelayState>().Property(s => s.Id).ValueGeneratedNever();
        builder.Entity<RelayDelivery>(delivery =>
        {
            delivery.Property(d => d.StartedAt).HasConversion(utc);
            delivery.Property(d => d.Outcome).HasConversion<string>();
        });
        builder.Entity<AuditEntry>(entry =>
        {
            entry.Property(e => e.StartedAt).HasConversion(utc);
            entry.Property(e => e.CompletedAt).HasConversion(utc);
            entry.Property(e => e.Outcome).HasConversion<string>();
        });
    }
}
