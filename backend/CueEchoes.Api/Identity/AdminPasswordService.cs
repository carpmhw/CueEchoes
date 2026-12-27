using System.Data.Common;
using CueEchoes.Api.Audit;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Identity;

public sealed record PasswordResult(string? Error, string? TrackingId);

/// <summary>使用與 Identity 相同的工作階段，確保稽核寫入失敗時能撤回密碼。</summary>
public sealed class AdminPasswordService(AdminDbContext db, UserManager<IdentityUser> users, AuditLog audit)
{
    /// <summary>線上入口強制提供現用密碼，避免將缺值當作復原。</summary>
    public Task<PasswordResult> ChangeAsync(string current, string password) =>
        SaveAsync(current ?? throw new ArgumentNullException(nameof(current)), password);

    /// <summary>僅離線命令註冊重設權杖提供者。</summary>
    internal Task<PasswordResult> RecoverAsync(string password) => SaveAsync(null, password);

    /// <summary>先獨立保存待處理事件，交易失敗時仍可依追蹤碼核對。</summary>
    private async Task<PasswordResult> SaveAsync(string? current, string password)
    {
        var entry = current is null
            ? await audit.BeginAsync("local-host", "admin.password.recover", new(AdminAccount.UserName), prune: false)
            : await audit.BeginAsync(AdminAccount.UserName, "admin.password.change", new(AdminAccount.UserName));
        if (entry is null)
            return new("storage-failed", null);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var admin = (await users.FindByNameAsync(AdminAccount.UserName))!;
            string? error = null;
            if (!AdminAccount.IsSingleLine(password) || password.Length < AdminAccount.MinimumPasswordLength ||
                current == password || (current is null && users.PasswordHasher.VerifyHashedPassword(admin, admin.PasswordHash!, password)
                    != PasswordVerificationResult.Failed))
                error = "invalid-new-password";
            else
            {
                var result = current is null
                    ? await users.ResetPasswordAsync(admin, await users.GeneratePasswordResetTokenAsync(admin), password)
                    : await users.ChangePasswordAsync(admin, current, password);
                if (!result.Succeeded)
                    error = result.Errors.Any(e => e.Code == "PasswordMismatch") ? "invalid-current-password" : "invalid-new-password";
            }
            await audit.CompletePasswordAsync(db, entry, error is null ? AuditOutcome.Succeeded : AuditOutcome.Failed);
            await transaction.CommitAsync();
            return new(error, entry.TrackingId);
        }
        catch (Exception error) when (error is DbException or DbUpdateException)
        {
            return new("storage-failed", entry.TrackingId);
        }
    }
}
