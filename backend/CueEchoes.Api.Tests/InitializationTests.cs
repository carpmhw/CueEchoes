using System.Net;

namespace CueEchoes.Api.Tests;

/// <summary>管理員只在第一次由檔案或設定碼建立，之後任何重啟都不會改動。</summary>
public sealed class InitializationTests : IAsyncLifetime
{
    private readonly AdminLab lab = new();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await lab.DisposeAsync();

    [Theory]
    [InlineData("\n")]
    [InlineData("too-short")]
    [InlineData("first line of password\nsecond line")]
    public async Task 初始化密碼檔不合規時拒絕啟動且不改用設定碼(string content)
    {
        await File.WriteAllTextAsync(lab.PasswordFile, content);

        var problem = await lab.StartAsync();

        Assert.NotNull(problem);
        if (!string.IsNullOrWhiteSpace(content))
            Assert.DoesNotContain(content, problem);
        Assert.Empty(lab.SetupCodes);

        // 補上檔案後可以完成初始化，代表前一次沒有留下半套帳號。
        await File.WriteAllTextAsync(lab.PasswordFile, AdminLab.Password);
        await lab.SignInAsync();
    }

    [Fact]
    public async Task 沒有初始化檔時列出設定碼且每次啟動更換()
    {
        File.Delete(lab.PasswordFile);

        Assert.Null(await lab.StartAsync());
        var first = Assert.Single(lab.SetupCodes);
        Assert.Contains("資料位置", lab.Log.Text);
        Assert.Equal(0L, lab.Scalar("SELECT count(*) FROM AspNetUsers"));

        Assert.Null(await lab.StartAsync());
        Assert.Equal(2, lab.SetupCodes.Count);
        Assert.NotEqual(first, lab.SetupCodes[1]);
    }

    [Fact]
    public async Task 已有管理員時不產生設定碼()
    {
        await lab.SignInAsync();
        File.Delete(lab.PasswordFile);

        await lab.SignInAsync();

        Assert.Empty(lab.SetupCodes);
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
