using System.Data.Common;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using CueEchoes.Api.Monitoring;
using CueEchoes.Api.Ntfy;
using CueEchoes.Api.Relay;
using CueEchoes.Api.Templates;
using CueEchoes.Api.Topics;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CueEchoes.Api;

/// <summary>組裝管理後台。與 Program 分開，測試才能以同一套設定啟動並替換時間來源。</summary>
public static class AdminHost
{
    /// <summary>
    /// 註冊服務。未標示授權的端點一律要求登入，日後新增端點時即使忘記設定也不會公開。
    /// </summary>
    public static WebApplicationBuilder CreateBuilder(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        // 框架的請求起訖訊息含完整查詢字串，即使開啟詳細診斷也不記錄。
        builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
        // 格式錯誤的請求會連同整行標頭寫進日誌，可能帶有 Cookie 或 Webhook 的 Secret。
        builder.Logging.AddFilter("Microsoft.AspNetCore.Server.Kestrel.BadRequests", LogLevel.Warning);
        var services = builder.Services;
        // 資料庫被其他程式鎖定時預設等 30 秒，期間所有變更都會排隊，因此縮短。
        services.AddDbContextFactory<AdminDbContext>(options => options.UseSqlite($"Data Source={builder.Configuration["Database:Path"]};Default Timeout=5"));
        AdminAccount.Register(services).AddSignInManager();
        services.AddSingleton(_ => AdminAccount.LockDatabase(builder.Configuration["Database:Path"]!));

        // 容器內沒有可寫入的家目錄，必須另外指定，否則每次啟動都會換金鑰。
        if (builder.Configuration["DataProtection:Path"] is { Length: > 0 } keys)
            services.AddDataProtection().SetApplicationName("CueEchoes").PersistKeysToFileSystem(new DirectoryInfo(keys));

        services.AddSingleton<SessionStore>();
        services.AddSingleton<AdminSetup>();
        services.AddAuthentication(IdentityConstants.ApplicationScheme).AddCookie(IdentityConstants.ApplicationScheme);
        services.AddOptions<CookieAuthenticationOptions>(IdentityConstants.ApplicationScheme).Configure<SessionStore>((options, sessions) =>
        {
            options.Cookie.Name = "__Host-cueechoes";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            options.Cookie.SameSite = SameSiteMode.Strict;
            options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
            options.SessionStore = sessions;
            // 框架預設要過了一半期限才展延，會讓剛操作完的人提早登出；每次操作都重新計時才是閒置 30 分鐘。
            options.Events.OnCheckSlidingExpiration = context => { context.ShouldRenew = true; return Task.CompletedTask; };
            // 頁面由前端切換，API 只回狀態碼，不重新導向。
            options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
        });
        services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
        services.AddAntiforgery(options =>
        {
            options.HeaderName = "X-CSRF-TOKEN";
            options.Cookie.Name = "__Host-cueechoes-csrf";
            options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        });
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = (context, _) =>
            {
                if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait))
                    context.HttpContext.Response.Headers.RetryAfter = Math.Ceiling(wait.TotalSeconds).ToString();
                return ValueTask.CompletedTask;
            };
            // 依來源位址計次而不鎖帳號，避免他人故意輸錯密碼讓唯一的管理員無法登入。
            foreach (var policy in new[] { SessionEndpoints.LoginLimit, SessionEndpoints.PasswordLimit, SessionEndpoints.SetupLimit })
                options.AddPolicy(policy, context => RateLimitPartition.GetFixedWindowLimiter(
                    context.Connection.RemoteIpAddress,
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
        });
        services.AddSingleton(CapabilityManifest.Load());
        services.AddSingleton<NtfyAdminClient>();
        services.AddSingleton<INtfyAdminClient>(provider => provider.GetRequiredService<NtfyAdminClient>());
        services.AddSingleton<NtfyObserver>();
        services.AddSingleton<WriteSwitches>();
        services.AddSingleton<AuditLog>();
        services.AddSingleton<ChangeService>();
        services.AddSingleton<TestNotificationService>();
        services.AddSingleton<NotificationSources>();
        services.AddSingleton<NotificationSetup>();
        services.AddScoped<TemplateDrafts>();
        services.AddSingleton<RequestMetrics>();
        services.AddSingleton<MetricsServer>();
        services.AddHostedService(provider => provider.GetRequiredService<MetricsServer>());
        services.AddSingleton<RelayStore>();
        services.AddSingleton<RelayServer>();
        services.AddHostedService(provider => provider.GetRequiredService<RelayServer>());
        services.AddProblemDetails();
        // 缺少欄位或傳入 null 時在解析階段就回 400，端點不必逐一檢查。
        services.ConfigureHttpJsonOptions(options =>
        {
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
            options.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        });
        return builder;
    }

    /// <summary>設定請求處理順序：先限流與驗證身分，再檢查防偽權杖，最後才執行操作。</summary>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var app = builder.Build();
        // 提早建立，寫入開關、保留天數、測試主題或指標的設定值有誤時直接無法啟動。
        app.Services.GetRequiredService<WriteSwitches>();
        app.Services.GetRequiredService<AuditLog>();
        app.Services.GetRequiredService<TestNotificationService>();
        if (InternalNetworks.Read(app.Configuration, "Proxy:TrustedSources") is { Length: > 0 } proxies)
        {
            var forwarded = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto };
            // 框架預設信任本機，改為只信任部署指定的來源。
            forwarded.KnownProxies.Clear();
            forwarded.KnownIPNetworks.Clear();
            foreach (var proxy in proxies)
                forwarded.KnownIPNetworks.Add(proxy);
            app.UseForwardedHeaders(forwarded);
        }
        if (InternalNetworks.ReadList(app.Configuration, "Access:AllowedSources") is { Length: > 0 } allowed)
        {
            // 放在轉送標頭之後，經由代理時才會依實際的用戶端判斷。容器自己的健康檢查一律允許。
            app.Use((context, next) => context.Connection.RemoteIpAddress is { } source
                && (IPAddress.IsLoopback(source) || allowed.Any(network => network.Contains(source.IsIPv4MappedToIPv6 ? source.MapToIPv4() : source)))
                    ? next(context)
                    : Results.Problem(statusCode: StatusCodes.Status403Forbidden, title: "這個位址不能使用後台。",
                        extensions: new Dictionary<string, object?> { ["code"] = "source-not-allowed" }).ExecuteAsync(context));
        }
        // 只檢查後台本身與資料庫。ntfy 離線時後台仍要能登入診斷，因此不列入。
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/healthz")
                context.Response.StatusCode = await CanReadDatabaseAsync(app.Services) ? StatusCodes.Status200OK : StatusCodes.Status503ServiceUnavailable;
            // Webhook 只由轉送入口的專用埠處理。在這裡結束，才不會被當成頁面網址而回傳前端。
            else if (context.Request.Path.StartsWithSegments("/v1/webhooks"))
                context.Response.StatusCode = StatusCodes.Status404NotFound;
            else
                await next(context);
        });
        var metrics = app.Services.GetRequiredService<RequestMetrics>();
        if (app.Services.GetRequiredService<MetricsServer>().Enabled)
            app.Use(metrics.MeasureAsync);
        app.UseExceptionHandler();
        app.Use((context, next) =>
        {
            var headers = context.Response.Headers;
            // 外部 HTTPS 圖片只供使用者按下「載入圖示」時顯示；其他來源仍限本站。
            headers.ContentSecurityPolicy = "default-src 'self'; img-src 'self' https:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "same-origin";
            // 新建 Token 的明文只能出現一次，不可留在瀏覽器或代理的快取；其他管理資料也不需要快取。
            if (context.Request.Path.StartsWithSegments("/api"))
                headers.CacheControl = "no-cache, no-store";
            // Cookie 限定 HTTPS，以 HTTP 連線不可能登入，直接說明原因；代理設定錯誤時也會在這裡發現。
            return context.Request.IsHttps ? next(context) : Results.Problem(
                statusCode: StatusCodes.Status400BadRequest, title: "後台只能經由 HTTPS 使用。若已使用 HTTPS，請檢查反向代理的轉送標頭與 Proxy:TrustedSources。",
                extensions: new Dictionary<string, object?> { ["code"] = "https-required" }).ExecuteAsync(context);
        });
        var webApp = new StaticFileOptions
        {
            // assets 的檔名含內容雜湊，可以長期快取；其餘檔案更新版本後必須重新確認。
            OnPrepareResponse = context => context.Context.Response.Headers.CacheControl =
                context.Context.Request.Path.StartsWithSegments("/assets") ? "public, max-age=31536000, immutable" : "no-cache",
        };
        app.UseStaticFiles(webApp);
        app.UseRouting();
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(RequireAntiforgeryAsync);
        app.MapSessionEndpoints();
        app.MapOverviewEndpoints();
        app.MapChangeEndpoints();
        app.MapTokenEndpoints();
        app.MapTestNotificationEndpoints();
        app.MapTemplateEndpoints();
        app.MapAuditEndpoints();
        app.MapRelayEndpoints();
        app.MapTopicEndpoints();
        app.MapFallback("/api/{**path}", () => Results.NotFound());
        app.MapFallbackToFile("index.html", webApp).AllowAnonymous();
        metrics.Prepare(((IEndpointRouteBuilder)app).DataSources.SelectMany(source => source.Endpoints));
        return app;
    }

    /// <summary>更新資料庫結構，並建立管理員或等待首次設定，傳回無法啟動的原因。</summary>
    public static async Task<string?> InitializeAsync(this WebApplication app)
    {
        if (NtfyAdminClient.DescribeInvalidUrl(app.Configuration["Ntfy:Url"]) is { } problem)
            return problem;
        if (ServerCertificate.Prepare(app.Configuration, app.Services.GetRequiredService<TimeProvider>(), app.Logger) is { } unusable)
            return unusable;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(app.Configuration["Database:Path"]!))!);
        try
        {
            // 單例由服務容器釋放，涵蓋遷移、正常服務與停止期間。
            app.Services.GetRequiredService<FileStream>();
        }
        catch (IOException)
        {
            return "無法獨占後台資料，請確認沒有其他服務或復原命令正在執行。";
        }
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AdminDbContext>();
        await db.Database.MigrateAsync();
        // 還原備份時以唯讀啟動核對資料。備份可能停在已恢復轉送的狀態，先改回暫停，解除唯讀後才不會自動開始發布。
        if (app.Configuration.GetValue<bool>("Writes:ReadOnly"))
            await db.RelayStates.ExecuteUpdateAsync(state => state.SetProperty(s => s.Paused, true));
        return await AdminAccount.EnsureCreatedAsync(
            scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>(), app.Configuration["Admin:PasswordFile"],
            app.Services.GetRequiredService<AdminSetup>(), app.Logger);
    }

    /// <summary>實際讀取一次資料表；只確認能否連線的話，檔案損壞時也會通過。</summary>
    private static async Task<bool> CanReadDatabaseAsync(IServiceProvider services)
    {
        try
        {
            await using var database = await services.GetRequiredService<IDbContextFactory<AdminDbContext>>().CreateDbContextAsync();
            await database.Users.AnyAsync();
            return true;
        }
        catch (DbException)
        {
            return false;
        }
    }

    /// <summary>
    /// 所有會變更資料的方法都檢查防偽權杖，登入也包含在內。
    /// 放在共用流程而不是逐一設定，新增端點時才不會遺漏。
    /// </summary>
    private static async Task RequireAntiforgeryAsync(HttpContext context, RequestDelegate next)
    {
        var method = context.Request.Method;
        if (HttpMethods.IsGet(method) || HttpMethods.IsHead(method)
            || await context.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(context))
        {
            await next(context);
            return;
        }
        await Results.Problem(
            statusCode: StatusCodes.Status400BadRequest, title: "防偽權杖缺少或已失效。",
            extensions: new Dictionary<string, object?> { ["code"] = "antiforgery" }).ExecuteAsync(context);
    }
}
