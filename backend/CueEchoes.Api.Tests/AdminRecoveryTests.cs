using System.Net;
using CueEchoes.Api.Identity;

namespace CueEchoes.Api.Tests;

public sealed class AdminRecoveryTests
{
    private const string Next = "  offline new password  ";

    [Fact]
    public async Task 持鎖期間拒絕且停機後保留原身分與時間()
    {
        await using var lab = new AdminLab();
        await lab.SignInAsync();
        var id = lab.Scalar("SELECT Id FROM AspNetUsers");
        var time = lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers");
        Assert.NotEqual(0, await AdminRecovery.RunAsync(lab.DatabasePath, () => throw new Exception("不應提示"), TextWriter.Null));
        await lab.StopAsync();
        var output = new StringWriter();
        Assert.Equal(0, await AdminRecovery.RunAsync(lab.DatabasePath, () => Next, output));
        Assert.DoesNotContain(Next.Trim(), output.ToString());
        Assert.Equal(id, lab.Scalar("SELECT Id FROM AspNetUsers"));
        Assert.Equal(time, lab.Scalar("SELECT LastSuccessfulLoginAt FROM AspNetUsers"));
        Assert.Equal("Succeeded", lab.Scalar("SELECT Outcome FROM AuditEntries WHERE Action='admin.password.recover' AND Actor='local-host' AND Username='admin'"));
        Assert.Null(await lab.StartAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().LoginAsync(AdminLab.Password)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await lab.Open().LoginAsync(Next)).StatusCode);
    }

    [Theory]
    [InlineData(null, Next)]
    [InlineData(Next, null)]
    [InlineData(Next, "different")]
    [InlineData(AdminLab.Password, AdminLab.Password)]
    [InlineData("short", "short")]
    [InlineData("long\npassword", "long\npassword")]
    public async Task 取消或不合規保留原密碼(string? first, string? second)
    {
        await using var lab = new AdminLab();
        Assert.Null(await lab.StartAsync());
        await lab.StopAsync();
        var values = new Queue<string?>([first, second]);
        Assert.NotEqual(0, await AdminRecovery.RunAsync(lab.DatabasePath, values.Dequeue, TextWriter.Null));
        if (first == second)
            Assert.Equal("Failed", lab.Scalar("SELECT Outcome FROM AuditEntries"));
        await lab.SignInAsync();
    }

    [Theory]
    [InlineData("DELETE FROM AspNetUsers")]
    [InlineData("DELETE FROM __EFMigrationsHistory")]
    [InlineData("ALTER TABLE AspNetUsers DROP COLUMN LastSuccessfulLoginAt")]
    [InlineData("CREATE TRIGGER deny BEFORE INSERT ON AuditEntries BEGIN SELECT RAISE(ABORT,'deny'); END")]
    [InlineData("CREATE TRIGGER deny BEFORE UPDATE ON AuditEntries BEGIN SELECT RAISE(ABORT,'deny'); END")]
    public async Task 結構或稽核異常不修庫不改密(string sql)
    {
        await using var lab = new AdminLab();
        Assert.Null(await lab.StartAsync());
        await lab.StopAsync();
        lab.ExecuteSql(sql);
        var hash = lab.Scalar("SELECT PasswordHash FROM AspNetUsers");
        var output = new StringWriter();
        Assert.NotEqual(0, await AdminRecovery.RunAsync(lab.DatabasePath, () => Next, output));
        Assert.True(Equals(hash, lab.Scalar("SELECT PasswordHash FROM AspNetUsers")));
        if (lab.Scalar("SELECT TrackingId FROM AuditEntries") is string id)
            Assert.Contains(id, output.ToString());
    }

    [Fact]
    public async Task 復原不得建庫()
    {
        await using var lab = new AdminLab();
        Directory.CreateDirectory(Path.GetDirectoryName(lab.DatabasePath)!);
        Assert.NotEqual(0, await AdminRecovery.RunAsync(lab.DatabasePath, () => Next, TextWriter.Null));
        Assert.False(File.Exists(lab.DatabasePath));
        File.WriteAllBytes(lab.DatabasePath, []);
        Assert.NotEqual(0, await AdminRecovery.RunAsync(lab.DatabasePath, () => Next, TextWriter.Null));
        Assert.Equal(0, new FileInfo(lab.DatabasePath).Length);
    }
}
