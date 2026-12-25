using System.Net;
using System.Net.Sockets;
using CueEchoes.ContractTests.Lab;

namespace CueEchoes.ContractTests;

/// <summary>契約測試會建立及刪除帳號，因此必須證明它碰不到當次建立以外的 ntfy。</summary>
public sealed class LabTargetTests
{
    [Theory]
    [InlineData("https://ntfy.sh")]
    [InlineData("http://ntfy.example.com:8080")]
    [InlineData("http://192.0.2.10:5183")]
    [InlineData("http://localhost:18080")]
    [InlineData("http://127.0.0.1.example.com:18080")]
    [InlineData("https://127.0.0.1:18080")]
    [InlineData("http://127.0.0.1")]
    [InlineData("http://user:pass@127.0.0.1:18080")]
    [InlineData("http://127.0.0.1:18080/topic")]
    [InlineData("not-a-url")]
    public async Task 外部或不明確的網址在啟動前即被拒絕(string input)
    {
        await Assert.ThrowsAsync<LabTargetException>(() => NtfyLab.StartAsync(input));
    }

    [Theory]
    [InlineData("https://ntfy.sh/v1/health")]
    [InlineData("http://127.0.0.1:5183/v1/health")]
    [InlineData("https://127.0.0.1:18080/v1/health")]
    public async Task 非當次實例的請求不會送出(string url)
    {
        var inner = new CountingHandler();
        using var client = new HttpClient(new LabGuardHandler(new Uri("http://127.0.0.1:18080"), inner));

        await Assert.ThrowsAsync<LabTargetException>(() => client.GetAsync(url));

        Assert.Equal(0, inner.Sent);
    }

    [Fact]
    public async Task 當次實例的請求可以送出()
    {
        var inner = new CountingHandler();
        using var client = new HttpClient(new LabGuardHandler(new Uri("http://127.0.0.1:18080"), inner));

        await client.GetAsync("http://127.0.0.1:18080/v1/health");

        Assert.Equal(1, inner.Sent);
    }

    [Fact]
    [Trait("Category", "Lab")]
    public async Task 本機既有服務佔用的位址不會收到請求()
    {
        using var existing = new TcpListener(IPAddress.Loopback, 0);
        existing.Start();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => NtfyLab.StartAsync($"http://{existing.LocalEndpoint}"));

        Assert.Contains("already", error.Message);
        Assert.False(existing.Pending());
    }

    /// <summary>只計算真正送出的次數，不連線。</summary>
    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Sent { get; private set; }

        /// <summary>計數後回應成功。</summary>
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Sent++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
