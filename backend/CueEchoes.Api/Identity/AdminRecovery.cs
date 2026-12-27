using System.Data.Common;
using System.Text;
using CueEchoes.Api.Audit;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api.Identity;

public static class AdminRecovery
{
    /// <summary>直接從終端讀取，不回顯內容或長度；取消時不送出。</summary>
    internal static string? ReadPassword()
    {
        var value = new StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key is ConsoleKey.Escape || key.KeyChar == '\u0004')
                return null;
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                return value.ToString();
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (value.Length > 0)
                    value.Length--;
            }
            else if (key.KeyChar != '\0')
                value.Append(key.KeyChar);
        }
    }

    /// <summary>隔離於 Web 啟動流程，只接受已升級且只有原管理員的資料卷。</summary>
    public static async Task<int> RunAsync(string path, Func<string?> read, TextWriter output)
    {
        try
        {
            using var held = AdminAccount.LockDatabase(path);
            var services = new ServiceCollection();
            var connection = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWrite, Pooling = false };
            services.AddDbContextFactory<AdminDbContext>(options => options.UseSqlite(connection.ToString()));
            services.AddLogging();
            services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
            services.AddSingleton(TimeProvider.System);
            services.AddSingleton<AuditLog>();
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            AdminAccount.Register(services).AddTokenProvider<DataProtectorTokenProvider<IdentityUser>>(TokenOptions.DefaultProvider);
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
            if (!db.Database.GetMigrations().SequenceEqual(await db.Database.GetAppliedMigrationsAsync())
                || await db.Users.Take(2).ToListAsync() is not [{ UserName: "admin", NormalizedUserName: "ADMIN", PasswordHash: { Length: > 0 } }])
            {
                output.WriteLine("資料庫版本或管理員不符，已停止。");
                return 1;
            }
            output.Write("新密碼（至少 12 字元，Esc 取消）：");
            if (read() is not { } password)
                return 1;
            output.Write("確認新密碼：");
            if (read() != password)
            {
                output.WriteLine("已取消或輸入不一致。");
                return 1;
            }
            var result = await scope.ServiceProvider.GetRequiredService<AdminPasswordService>().RecoverAsync(password);
            output.WriteLine(result.Error switch
            {
                null => "管理員密碼已重設。",
                "invalid-new-password" => "新密碼不符規則或與原密碼相同。",
                _ => "無法儲存，請檢查資料卷及操作紀錄。",
            });
            if (result.TrackingId is not null)
                output.WriteLine($"追蹤碼：{result.TrackingId}");
            return result.Error is null ? 0 : 1;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DbException)
        {
            output.WriteLine("無法獨占或讀寫資料，請確認已停機並檢查資料卷。");
            return 1;
        }
    }
}
