using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Caching.Memory;

namespace CueEchoes.Api.Identity;

/// <summary>
/// 工作階段保存在伺服器，Cookie 只帶識別碼。登出時移除這裡的紀錄，先前被複製的 Cookie 也會立即失效。
/// 刻意不寫入資料庫：重新啟動後需要重新登入，但不會留下可用的工作階段。
/// </summary>
public sealed class SessionStore : ITicketStore, IDisposable
{
    private readonly MemoryCache tickets = new(new MemoryCacheOptions());
    private readonly Lock gate = new();
    internal SemaphoreSlim Credentials { get; } = new(1);

    /// <summary>單一管理員的所有票證一起失效，與展延的讀寫互斥。</summary>
    public void RevokeAll()
    {
        lock (gate)
            tickets.Clear();
    }

    /// <summary>建立工作階段並傳回無法猜測的識別碼。</summary>
    public Task<string> StoreAsync(AuthenticationTicket ticket)
    {
        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        tickets.Set(key, ticket, ticket.Properties.ExpiresUtc!.Value);
        return Task.FromResult(key);
    }

    /// <summary>
    /// 更新期限。這裡的期限只用來回收記憶體，是否逾時由驗證流程依票證判斷。
    /// 展延發生在請求結束時，若使用者已在途中登出就不可寫回，否則工作階段會復活。
    /// </summary>
    public Task RenewAsync(string key, AuthenticationTicket ticket)
    {
        lock (gate)
            if (tickets.TryGetValue(key, out _))
                tickets.Set(key, ticket, ticket.Properties.ExpiresUtc!.Value);
        return Task.CompletedTask;
    }

    /// <summary>取出工作階段，不存在時視為未登入。</summary>
    public Task<AuthenticationTicket?> RetrieveAsync(string key) => Task.FromResult(tickets.Get<AuthenticationTicket>(key));

    /// <summary>登出或逾時後移除。</summary>
    public Task RemoveAsync(string key)
    {
        lock (gate)
            tickets.Remove(key);
        return Task.CompletedTask;
    }

    /// <summary>服務停止時釋放所有工作階段。</summary>
    public void Dispose()
    {
        Credentials.Dispose();
        tickets.Dispose();
    }
}
