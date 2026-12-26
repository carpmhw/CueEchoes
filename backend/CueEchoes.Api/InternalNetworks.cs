using System.Net;

namespace CueEchoes.Api;

/// <summary>讀取部署設定中的內網網段。</summary>
public static class InternalNetworks
{
    private static readonly IPNetwork[] Ranges =
        [.. new[] { "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1/128", "fc00::/7" }.Select(range => IPNetwork.Parse(range))];

    /// <summary>部分 VPN 使用的範圍。電信業者也會使用，因此必須明確列出才允許。</summary>
    private static readonly IPNetwork Shared = IPNetwork.Parse("100.64.0.0/10");

    /// <summary>沒有設定或留空時傳回空清單。格式有誤或超出內網範圍時拒絕啟動，避免誤填成信任所有人。</summary>
    public static IPNetwork[] Read(IConfiguration configuration, string key) =>
        [.. (configuration.GetSection(key).Get<string[]>() ?? []).Where(source => source.Length > 0).Select(source => Parse(source, key, Ranges))];

    /// <summary>只有未設定或空字串才不限制來源。保留空項目交給網段驗證，避免誤填時停用限制。</summary>
    public static IPNetwork[] ReadList(IConfiguration configuration, string key)
    {
        var value = configuration[key];
        if (string.IsNullOrEmpty(value))
            return [];

        return [.. value.Split(',', StringSplitOptions.TrimEntries)
            .SelectMany(source => source == "private" ? Ranges : [Parse(source, key, [.. Ranges, Shared])])];
    }

    /// <summary>解析單一網段，必須完全位於允許的範圍內。</summary>
    private static IPNetwork Parse(string source, string key, IPNetwork[] ranges) =>
        IPNetwork.TryParse(source, out var network) && ranges.Any(range => range.PrefixLength <= network.PrefixLength && range.Contains(network.BaseAddress))
            ? network
            : throw new InvalidOperationException($"{key} 只能是內網範圍，例如 172.20.0.0/16 或 192.168.1.10/32。");
}
