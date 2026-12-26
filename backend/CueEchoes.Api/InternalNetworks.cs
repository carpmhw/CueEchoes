using System.Net;

namespace CueEchoes.Api;

/// <summary>讀取部署設定中的內網網段。</summary>
public static class InternalNetworks
{
    private static readonly IPNetwork[] Ranges =
        [.. new[] { "127.0.0.0/8", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "::1/128", "fc00::/7" }.Select(range => IPNetwork.Parse(range))];

    /// <summary>沒有設定時傳回空清單。格式有誤或超出內網範圍時拒絕啟動，避免誤填成信任所有人。</summary>
    public static IPNetwork[] Read(IConfiguration configuration, string key) =>
        [.. (configuration.GetSection(key).Get<string[]>() ?? []).Select(source => IPNetwork.TryParse(source, out var network)
            && Ranges.Any(range => range.PrefixLength <= network.PrefixLength && range.Contains(network.BaseAddress))
                ? network
                : throw new InvalidOperationException($"{key} 只能是內網範圍，例如 172.20.0.0/16 或 192.168.1.10/32。"))];
}
