using CueEchoes.Api;
using CueEchoes.Api.Identity;

if (args is ["recover-admin", ..])
    return args.Length == 1 && !Console.IsInputRedirected && !Console.IsOutputRedirected &&
        Environment.GetEnvironmentVariable("Database__Path") is { Length: > 0 } path &&
        Path.GetFullPath(path).StartsWith("/data/", StringComparison.Ordinal)
        ? await AdminRecovery.RunAsync(path, AdminRecovery.ReadPassword, Console.Out)
        : 2;

var app = AdminHost.Build(AdminHost.CreateBuilder(args));
if (await app.InitializeAsync() is { } problem)
{
    app.Logger.LogCritical("無法啟動：{Problem}", problem);
    // 日誌由背景執行緒輸出，釋放時才會等它寫完；直接結束偶爾會遺失上面這一行。
    await app.DisposeAsync();
    return 1;
}
await app.RunAsync();
return 0;
