using System.Net;

namespace CueEchoes.Api.Tests;

/// <summary>管理員只在第一次啟動時由檔案建立，之後任何重啟都不會改動。</summary>
public sealed class InitializationTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData(null)]
    [InlineData("\n")]
    [InlineData("too-short")]
    [InlineData("first line of password\nsecond line")]
    public async Task 空資料庫沒有可用的初始化密碼時拒絕啟動(string? content)
    {
        File.Delete(lab.PasswordFile);
        if (content is not null)
            await File.WriteAllTextAsync(lab.PasswordFile, content);

        var problem = await lab.StartAsync();

        Assert.NotNull(problem);
        if (!string.IsNullOrWhiteSpace(content))
            Assert.DoesNotContain(content, problem);

        // 補上檔案後可以完成初始化，代表前一次沒有留下半套帳號。
        await File.WriteAllTextAsync(lab.PasswordFile, AdminLab.Password);
        await lab.SignInAsync();
    }

    [Fact]
    public async Task 移除初始化檔後重啟仍以原密碼登入()
    {
        await lab.SignInAsync();
        File.Delete(lab.PasswordFile);

        await lab.SignInAsync();
    }

    [Fact]
    public async Task 初始化檔換成其他密碼後重啟不會重設帳號()
    {
        await lab.SignInAsync();
        await File.WriteAllTextAsync(lab.PasswordFile, "another long password");

        await lab.SignInAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().LoginAsync("another long password")).StatusCode);
    }
}
