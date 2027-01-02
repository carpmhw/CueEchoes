using System.Globalization;
using System.Text.RegularExpressions;
using CueEchoes.Api.Ntfy;

namespace CueEchoes.Api.Relay;

/// <summary>
/// 轉送入口需要的兩份憑證，不能使用的為 null，Problem 說明原因。只在處理請求時短暫存在，不可記錄或傳回管理端。
/// </summary>
internal sealed record RelayCredentials(string? Secret, string? Token, string? Problem);

/// <summary>
/// 通過檢查的部署設定。任何一項有誤都只停用轉送，不影響後台啟動，因此不使用會拋出例外的設定繫結。
/// </summary>
internal sealed partial record RelayOptions(
    Uri Origin, int Port, string Topic, string Template, int MaxBodyBytes, TimeSpan Timeout, int SourcePerMinute, int MaxConcurrent, int GlobalPerMinute)
{
    private const string SecretSetting = "Relay:Cloudflare:SecretFile";
    private const string TokenSetting = "Relay:Cloudflare:PublisherTokenFile";

    /// <summary>
    /// 讀取設定。沒有啟用時兩者都是 null，也不檢查其他項目；有誤時傳回原因，只含設定名稱，不附上填寫的內容。
    /// </summary>
    public static (RelayOptions? Options, string? Problem) Read(IConfiguration configuration)
    {
        switch (configuration["Relay:Enabled"]?.ToLowerInvariant())
        {
            case null or "" or "false":
                return (null, null);
            case not "true":
                return (null, "部署設定 Relay:Enabled 只能是 true 或 false。");
        }
        string? problem = null;
        int Number(string key, int fallback, int maximum)
        {
            if (configuration[key] is not { } text)
                return fallback;
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= 1 && value <= maximum)
                return value;
            problem ??= $"部署設定 {key} 必須是 1 到 {maximum} 的整數。";
            return fallback;
        }

        var port = Number("Relay:Port", 8081, 65535);
        var body = Number("Relay:MaxBodyBytes", 65536, 1024 * 1024);
        var timeout = Number("Relay:TimeoutSeconds", 5, 30);
        var source = Number("Relay:SourcePerMinute", 60, 6000);
        var concurrent = Number("Relay:MaxConcurrent", 4, 64);
        var global = Number("Relay:GlobalPerMinute", 120, 6000);
        var topic = configuration["Relay:Cloudflare:Topic"] ?? "cloudflare";
        var template = configuration["Relay:Cloudflare:Template"] ?? "";
        if (string.IsNullOrEmpty(configuration["Ntfy:Url"]))
            problem ??= "部署設定 Ntfy:Url 沒有指定 ntfy，無法轉送。";
        if (!ChangeEndpoints.TopicPattern().IsMatch(topic))
            problem ??= "部署設定 Relay:Cloudflare:Topic 必須是單一主題的名稱。";
        if (template.Length > 0 && !TemplateCatalog.IsAllowed(template))
            problem ??= "部署設定 Relay:Cloudflare:Template 只能使用英文字母、數字、- 與 _，也不能是 ntfy 的內建模板。";
        // 監控先於轉送啟動，相同時會搶走這個埠；先比對才說得出原因。
        if (System.Net.IPEndPoint.TryParse(configuration["Metrics:Listen"] ?? "", out var metrics) && metrics.Port == port)
            problem ??= "部署設定 Relay:Port 與監控使用的埠相同。";
        return problem is null
            ? (new(new Uri(configuration["Ntfy:Url"]!), port, topic, template, body, TimeSpan.FromSeconds(timeout), source, concurrent, global), null)
            : (null, problem);
    }

    /// <summary>
    /// 每次重新讀取兩份檔案，輪替或檔案消失時立即生效。拒絕沿用管理與測試憑證：發布會成功，看不出權限過大。
    /// </summary>
    public static async Task<RelayCredentials> ReadCredentialsAsync(IConfiguration configuration)
    {
        string? problem = null;
        var secret = await ReadFileAsync(SecretSetting, "/run/secrets/relay_cloudflare");
        if (secret is null || !SecretPattern().IsMatch(secret))
            (secret, problem) = (null, $"部署設定 {SecretSetting} 指定的檔案無法讀取，或內容不是至少 32 個隨機位元組的 Base64URL 值。");
        var token = await ReadFileAsync(TokenSetting, "/run/secrets/relay_ntfy_token");
        if (token is null || !NtfyAdminClient.TokenPattern().IsMatch(token))
            return new(secret, null, problem ?? $"部署設定 {TokenSetting} 指定的檔案無法讀取，或內容不是 ntfy 的 Token。");
        foreach (var other in new[] { "Ntfy:TokenFile", "TestNotifications:PublisherTokenFile", "TestNotifications:SubscriberTokenFile" })
            if (await ReadFileAsync(other, null) == token)
                return new(secret, null, problem ?? $"部署設定 {TokenSetting} 與 {other} 是同一枚 Token，請為轉送建立專用的唯寫帳號。");
        return new(secret, token, problem);

        // 檔案由部署端掛載，缺少或沒有權限都是預期內的情況。
        async Task<string?> ReadFileAsync(string key, string? fallback)
        {
            if ((configuration[key] ?? fallback) is not { Length: > 0 } path)
                return null;
            try
            {
                return (await File.ReadAllTextAsync(path)).Trim();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }

    /// <summary>32 個位元組的 Base64URL 是 43 個字元，結尾可能保留一個等號。</summary>
    [GeneratedRegex(@"\A[-_A-Za-z0-9]{43,256}=?\z")]
    private static partial Regex SecretPattern();
}
