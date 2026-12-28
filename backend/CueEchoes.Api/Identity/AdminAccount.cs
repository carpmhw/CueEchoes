using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Identity;

/// <summary>唯一的管理員帳號。沒有註冊功能，也沒有預設密碼。</summary>
public static class AdminAccount
{
    public const string UserName = "admin";
    public const int MinimumPasswordLength = 12;

    /// <summary>服務與離線命令必須使用相同的密碼政策，不要求特定字元種類。</summary>
    internal static IdentityBuilder Register(IServiceCollection services)
    {
        services.AddScoped<AdminPasswordService>();
        return services.AddIdentityCore<IdentityUser>(options => options.Password = new PasswordOptions
        {
            RequiredLength = MinimumPasswordLength,
            RequireDigit = false,
            RequireLowercase = false,
            RequireNonAlphanumeric = false,
            RequireUppercase = false,
        }).AddEntityFrameworkStores<AdminDbContext>();
    }

    /// <summary>鎖檔常駐，避免刪除再建立時讓兩個程序鎖住不同檔案。</summary>
    internal static FileStream LockDatabase(string path) =>
        new(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>密碼欄位無法輸入換行，其他空白則屬於密碼本身。</summary>
    public static bool IsSingleLine(string password) => !password.AsSpan().ContainsAny('\r', '\n');

    /// <summary>
    /// 沒有帳號時以初始化檔建立，傳回無法建立的原因；沒有檔案時改為等待以設定碼完成首次設定。
    /// 檔案不合規時不改用設定碼，避免設定打錯卻沒有發現。
    /// 帳號已存在時完全不讀取檔案，留著或換掉初始化檔都不能用來重設密碼。
    /// </summary>
    public static async Task<string?> EnsureCreatedAsync(UserManager<IdentityUser> users, string? passwordFile, AdminSetup setup, ILogger logger)
    {
        if (await users.Users.AnyAsync())
        {
            if (File.Exists(passwordFile))
                logger.LogWarning("管理員已建立，初始化密碼檔不再使用，請將它移除。");
            return null;
        }
        if (!File.Exists(passwordFile))
        {
            // 設定碼是秘密不進日誌的唯一例外，只在這裡寫出一次。
            logger.LogWarning("尚未建立管理員，請開啟後台並輸入設定碼 {Code}，重新啟動後會更換。若這個後台曾經使用過，請先停止並核對資料位置。", setup.Begin());
            return null;
        }

        // 多數編輯器與 echo 會在檔尾加上換行，不屬於密碼。
        var password = (await File.ReadAllTextAsync(passwordFile)).TrimEnd('\r', '\n');
        if (!IsSingleLine(password))
            return "初始化密碼只能有一行，登入頁無法輸入換行。";
        if (password.Length < MinimumPasswordLength)
            return $"初始化密碼至少需要 {MinimumPasswordLength} 個字元。";
        var result = await users.CreateAsync(new IdentityUser(UserName), password);
        if (!result.Succeeded)
            return $"無法建立管理員：{string.Join("、", result.Errors.Select(e => e.Code))}";
        logger.LogInformation("管理員已建立，請移除初始化密碼檔。");
        return null;
    }
}
