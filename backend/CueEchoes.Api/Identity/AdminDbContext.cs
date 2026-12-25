using CueEchoes.Api.Topics;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Identity;

/// <summary>後台自己的資料，與 ntfy 的帳號完全分開。只有單一管理員，因此不使用角色。</summary>
public sealed class AdminDbContext(DbContextOptions<AdminDbContext> options) : IdentityUserContext<IdentityUser>(options)
{
    public DbSet<TopicNote> TopicNotes => Set<TopicNote>();
}
