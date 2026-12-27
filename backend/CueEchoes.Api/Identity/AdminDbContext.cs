using CueEchoes.Api.Audit;
using CueEchoes.Api.Ntfy;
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

    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<AuditReview> AuditReviews => Set<AuditReview>();

    /// <summary>SQLite 不能直接比較 DateTimeOffset，因此以 UTC 毫秒保存；結果存成文字，直接查看資料庫時也看得懂。</summary>
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var utc = new ValueConverter<DateTimeOffset, long>(v => v.ToUnixTimeMilliseconds(), v => DateTimeOffset.FromUnixTimeMilliseconds(v));
        builder.Entity<IdentityUser>().Property<DateTimeOffset?>("LastSuccessfulLoginAt").HasConversion(utc);
        builder.Entity<TokenNote>().HasKey(n => new { n.Username, n.TokenId });
        builder.Entity<AuditReview>(review =>
        {
            review.HasKey(r => r.AuditEntryId);
            review.HasOne<AuditEntry>().WithOne().HasForeignKey<AuditReview>(r => r.AuditEntryId).OnDelete(DeleteBehavior.Cascade);
            review.Property(r => r.ReviewedAt).HasConversion(utc);
        });
        builder.Entity<AuditEntry>(entry =>
        {
            entry.Property(e => e.StartedAt).HasConversion(utc);
            entry.Property(e => e.CompletedAt).HasConversion(utc);
            entry.Property(e => e.Outcome).HasConversion<string>();
        });
    }
}
