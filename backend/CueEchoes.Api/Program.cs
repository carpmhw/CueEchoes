using CueEchoes.Api;

var app = AdminHost.Build(AdminHost.CreateBuilder(args));
if (await app.InitializeAsync() is { } problem)
{
    app.Logger.LogCritical("無法啟動：{Problem}", problem);
    return 1;
}
await app.RunAsync();
return 0;
