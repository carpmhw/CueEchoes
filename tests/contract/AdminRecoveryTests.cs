using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using CueEchoes.ContractTests.Lab;
using static CueEchoes.ContractTests.Lab.LabHttp;

namespace CueEchoes.ContractTests;

[Trait("Category", "Deployment")]
public sealed class AdminRecoveryTests(LabImage image) : IClassFixture<LabImage>
{
    private const string Script = "./recover-admin.sh";

    [Fact]
    public async Task 同卷保留舊庫時只復原部署指定的資料庫()
    {
        await using var ntfy = await NtfyLab.StartAsync();
        await using var admin = await DeploymentLab.StartAsync(ntfy, image.Name);
        await File.AppendAllTextAsync(admin.EnvironmentFile, "\nDatabase__Path=/data/current.db\n");
        await admin.ComposeAsync("up", "-d", "--wait", "cueechoes");
        await admin.DataAsync("backup", admin.BackupPath("custom"), "--keep-stopped");
        var next = admin.NewPassword();
        await RunAsync(admin, true, Script, next);
        await admin.ComposeAsync("up", "-d", "--wait", "cueechoes");
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(next);
    }

    [Fact]
    public async Task 僅停機後能從本機終端復原且其他資料完整()
    {
        await using var ntfy = await NtfyLab.StartAsync();
        await using var admin = await DeploymentLab.StartAsync(ntfy, image.Name, https: true);
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SignInAsync(admin.Password);
        (await browser.PutAsJsonAsync("/api/topics/lab", new { description = "existing" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/api/session/password",
            new { currentPassword = "incorrect", newPassword = admin.NewPassword() })).StatusCode);
        var keys = await KeysAsync(admin);
        Assert.Contains("cueechoes.crt", keys);
        var client = ntfy.User;
        await ntfy.RunCliAsync("access", "lab-user", "lab", "read-write");
        var acl = await ntfy.RunCliAsync("access", "lab-user");
        await RunAsync(admin, true, Script, null);
        await admin.DataAsync("backup", admin.BackupPath("before"), "--keep-stopped");
        await RunAsync(admin, false, Script, null);
        await RunAsync(admin, true, Script + " --password dummy", null);
        var next = admin.NewPassword();
        await RunAsync(admin, true, Script, next);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stream = new StreamReader(await client.GetStreamAsync("/lab/json", timeout.Token));
        Assert.Contains("\"open\"", await stream.ReadLineAsync(timeout.Token));
        Assert.Equal("200", (await PublishAsync(client, "lab", "still-online")).Result);
        Assert.Contains("still-online", await stream.ReadLineAsync(timeout.Token));
        await admin.ComposeAsync("up", "-d", "--wait", "cueechoes");
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/api/session/security")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(() => browser.SignInAsync(admin.Password))).StatusCode);
        await browser.SignInAsync(next);
        Assert.Contains("existing", await browser.GetStringAsync("/api/topics"));
        var audit = await browser.GetStringAsync("/api/audit");
        Assert.Contains("admin.password.change", audit);
        Assert.Contains("admin.password.recover", audit);
        Assert.False(audit.Contains(next), "稽核含密碼");
        Assert.Equal(keys, await KeysAsync(admin));
        Assert.Equal(acl, await ntfy.RunCliAsync("access", "lab-user"));
        await admin.AssertCleanLogsAsync();
    }

    [Fact]
    public async Task Portainer部署依指南備份後從本機終端復原()
    {
        await using var ntfy = await NtfyLab.StartAsync();
        await using var admin = await DeploymentLab.PreparePortainerAsync(ntfy, image.Name);
        await admin.RunCommandAsync(admin.GuideCommand("2. 準備資料夾"));
        await admin.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "90");
        using var browser = new AdminBrowser(admin.Entrance);
        await browser.SetUpAsync(Assert.Single(await admin.ReadSetupCodesAsync()), admin.Password);
        var script = admin.BackupPath("recover.sh");
        await File.WriteAllTextAsync(script, admin.GuideCommand("忘記管理員密碼"));

        // 執行中會獨占資料，不能復原；沒有終端機時也拒絕，才不會從管線讀取密碼。
        await RunAsync(admin, true, $"bash {script}", null);
        await admin.BackUpByGuideAsync();
        await RunAsync(admin, false, $"bash {script}", null);
        var next = admin.NewPassword();
        await RunAsync(admin, true, $"bash {script}", next);

        await admin.RunCommandAsync(admin.GuideCommand("忘記管理員密碼", 1));
        await admin.ComposeAsync("up", "-d", "--wait", "--wait-timeout", "90");
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(() => browser.SignInAsync(admin.Password))).StatusCode);
        await browser.SignInAsync(next);
        Assert.Contains("admin.password.recover", await browser.GetStringAsync("/api/audit"));
        await admin.AssertCleanLogsAsync();
        await admin.AssertCleanSettingsAsync();
    }

    /// <summary>只比較金鑰與憑證的摘要，避免讀出私鑰內容。</summary>
    private static Task<string> KeysAsync(DeploymentLab admin) =>
        admin.ComposeAsync("exec", "-T", "cueechoes", "sh", "-c", "sha256sum /keys/*.xml /keys/https/*");

    /// <summary>等終端提示後才輸入隨機值，不將它交給 shell 或錄製終端工作階段。</summary>
    private static async Task RunAsync(DeploymentLab admin, bool tty, string command, string? password)
    {
        var start = new ProcessStartInfo(tty ? "script" : "bash", tty ? ["-qefc", command, "/dev/null"] : ["-c", command])
        {
            WorkingDirectory = Path.Combine(LabBase.Root, "deploy"),
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var pair in admin.ComposeEnvironment)
            start.Environment[pair.Key] = pair.Value;
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var cleanup = timeout.Token.Register(() => process.Kill(true));
        var error = process.StandardError.ReadToEndAsync();
        var output = new StringBuilder();
        var buffer = new char[256];
        var sent = 0;
        while (await process.StandardOutput.ReadAsync(buffer, timeout.Token) is > 0 and var count)
        {
            output.Append(buffer, 0, count);
            if (password is null || sent >= 2 || !output.ToString().EndsWith('：'))
                continue;
            if (sent++ == 0)
                await admin.CheckRecoveryAsync();
            await process.StandardInput.WriteAsync(password + "\r");
            await process.StandardInput.FlushAsync();
        }
        await process.WaitForExitAsync(timeout.Token);
        output.Append(await error);
        if (password is null)
            Assert.NotEqual(0, process.ExitCode);
        else
        {
            Assert.False(output.ToString().Contains(password), "終端回顯密碼");
            Assert.Equal(2, sent);
            Assert.Equal(0, process.ExitCode);
        }
    }
}
