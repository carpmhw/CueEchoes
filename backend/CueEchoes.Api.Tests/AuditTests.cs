using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using CueEchoes.Api.Audit;
using CueEchoes.Api.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CueEchoes.Api.Tests;

public class AuditTests
{
    [Fact]
    public async Task 稽核全程禁止快取與匿名下載且日誌不含查詢字串()
    {
        await using var lab = new AdminLab();
        var browser = await lab.SignInAsync();
        Seed(lab, lab.Time.GetUtcNow().ToUnixTimeMilliseconds(), action: "admin.password.recover");
        foreach (var path in new[] { "/api/audit", "/api/audit/1", "/api/audit/export?format=json", "/api/audit/export?format=csv" })
        {
            var denied = await lab.Open().Http.GetAsync(path);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            Assert.True(denied.Headers.CacheControl?.NoStore);
            var result = await browser.Http.GetAsync(path);
            Assert.True(result.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain(AdminLab.Password, await result.Content.ReadAsStringAsync());
        }
        await browser.Http.GetAsync("/api/audit/export?format=csv&topic=private-query-marker");
        Assert.False(lab.Log.Text.Contains("private-query-marker"), "查詢條件出現在日誌。");
    }

    [Fact]
    public async Task 並行核對只保存一筆且保留原始結果()
    {
        var ntfy = new StubNtfyClient();
        await using var lab = new AdminLab { Ntfy = ntfy };
        var browser = await lab.SignInAsync();
        var token = await browser.GetTokenAsync();
        var now = lab.Time.GetUtcNow();
        Seed(lab, now.ToUnixTimeMilliseconds(), count: 51);
        const string path = "/api/audit/1/review";
        var body = new { decision = "notApplied" };
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().SendAsync("POST", path, token, body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path, null, body)).StatusCode);
        foreach (var invalid in new object[] { new { decision = "maybe" }, new { decision = "applied", note = "text" } })
            Assert.Equal(HttpStatusCode.BadRequest, (await browser.SendAsync("POST", path, token, invalid)).StatusCode);
        var replies = await Task.WhenAll(browser.SendAsync("POST", path, token, body), browser.SendAsync("POST", path, token, body));
        Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], replies.Select(r => r.StatusCode).Order());
        var row = await browser.Http.GetFromJsonAsync<JsonNode>("/api/audit/1");
        Assert.Equal("Unknown", lab.Scalar("SELECT Outcome FROM AuditEntries WHERE Id=1"));
        Assert.Equal("admin", (string?)row!["review"]!["reviewer"]);
        Assert.Equal("notApplied", (string?)row["review"]!["decision"]);
        Assert.Equal(now.ToUnixTimeMilliseconds(), lab.Scalar("SELECT ReviewedAt FROM AuditReviews"));
        Assert.False((bool)row["unresolved"]!);
        Assert.Equal(50, await lab.Services.GetRequiredService<AuditLog>().CountUnresolvedAsync(now));
        Assert.Equal(0, ntfy.Calls);
        Assert.Empty(ntfy.Writes);
    }

    [Fact]
    public async Task 核對重查資格與寫入失敗回滾()
    {
        await using var lab = new AdminLab();
        var browser = await lab.SignInAsync();
        var token = await browser.GetTokenAsync();
        var ms = lab.Time.GetUtcNow().ToUnixTimeMilliseconds();
        Seed(lab, ms - 91L * 86400000);
        Seed(lab, ms, "Pending");
        Seed(lab, ms);
        Seed(lab, ms - 60000, "Pending");
        lab.ExecuteSql("UPDATE AuditEntries SET Outcome='Succeeded' WHERE Id=3");
        lab.ExecuteSql("CREATE TRIGGER deny BEFORE INSERT ON AuditReviews BEGIN SELECT RAISE(ABORT,'deny'); END");
        foreach (var (id, status) in new[] {(1,404),(2,409),(3,409),(4,503),(5,404)})
            Assert.Equal(status, (int)(await browser.SendAsync("POST", $"/api/audit/{id}/review", token, new { decision = "applied" })).StatusCode);
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM AuditReviews"));
    }

    // 直接放入指定毫秒的歷史事件，避免測試受目前時區或上游延遲影響。
    internal static void Seed(AdminLab lab, long start, string outcome = "Unknown", int count = 1, string action = "legacy")
        => lab.ExecuteSql($"""
            WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n < {count})
            INSERT INTO AuditEntries(TrackingId,Actor,Action,Username,Topic,StartedAt,Outcome,Token)
            SELECT 'ABC','admin','{action}','UPS','lab',{start},'{outcome}','private-label' FROM seq
            """);

    [Fact]
    public async Task 台北午夜與完全相符的交集()
    {
        await using var lab = new AdminLab();
        lab.Settings["Audit:RetentionDays"] = "7";
        var http = (await lab.SignInAsync()).Http;
        var day = DateOnly.FromDateTime(lab.Time.GetUtcNow().UtcDateTime).AddDays(-2);
        var start = new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        foreach (var offset in new long[] { -1, 0, 86399999, 86400000 })
            Seed(lab, start + offset);
        var url = $"/api/audit?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}&topic=lab&account=UPS&action=legacy&outcome=unknown&trackingId=abc";
        var page = await http.GetFromJsonAsync<JsonNode>(url);
        Assert.Equal(7, (int)page!["retentionDays"]!);
        Assert.Equal([3,2], page["entries"]!.AsArray().Select(e => (int)e!["id"]!));
        foreach (var value in new[] {"ups","Lab","Legacy","failed","abcd"})
        {
            var key = value switch { "ups" => "UPS", "Lab" => "lab", "Legacy" => "legacy", "failed" => "unknown", _ => "abc" };
            Assert.Empty((await http.GetFromJsonAsync<JsonNode>(url.Replace(key, value)))!["entries"]!.AsArray());
        }
        foreach (var action in new[] {"admin.password.change","admin.password.recover","users.password"})
        {
            Seed(lab, start, action: action);
            var row = Assert.Single((await http.GetFromJsonAsync<JsonNode>($"/api/audit?account=admin&action={action}"))!["entries"]!.AsArray());
            Assert.Equal(action, (string?)row!["action"]);
        }
    }

    [Fact]
    public async Task 無效條件不可放寬且到期後詳情消失()
    {
        await using var lab = new AdminLab();
        var http = (await lab.SignInAsync()).Http;
        foreach (var query in new[] {"from=2026-01-02&to=2026-01-01","from=2026-1-1","to=9999-12-31","from=0001-01-01","to=2026-02-29","before=0","before=-1","before=x","outcome=1","outcome=Unknown","unresolved=x"})
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/audit?" + query)).StatusCode);
        Seed(lab, lab.Time.GetUtcNow().AddDays(-90).ToUnixTimeMilliseconds());
        Assert.Equal(HttpStatusCode.Unauthorized, (await lab.Open().Http.GetAsync("/api/audit/1")).StatusCode);
        Assert.Equal("ABC", (string?)(await http.GetFromJsonAsync<JsonNode>("/api/audit/1"))!["trackingId"]);
        lab.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync("/api/audit/1")).StatusCode);
        Assert.Empty((await http.GetFromJsonAsync<JsonNode>("/api/audit"))!["entries"]!.AsArray());
    }

    [Fact]
    public async Task 待核對排除未滿一分鐘及已核對與過期事件()
    {
        await using var lab = new AdminLab();
        var http = (await lab.SignInAsync()).Http;
        var now = lab.Time.GetUtcNow();
        var ms = now.ToUnixTimeMilliseconds();
        Seed(lab, ms - 59000, "Pending");
        Seed(lab, ms - 60000, "Pending");
        Seed(lab, ms, "Failed");
        Seed(lab, ms, "Succeeded");
        Seed(lab, ms);
        lab.ExecuteSql("INSERT INTO AuditReviews VALUES(5,'applied','admin',1)");
        Seed(lab, ms - 90L * 86400000 - 1);
        Seed(lab, ms, count: 50);
        var audit = lab.Services.GetRequiredService<AuditLog>();
        Assert.Equal(51, await audit.CountUnresolvedAsync(now));
        var first = await http.GetFromJsonAsync<JsonNode>("/api/audit?unresolved=true");
        Assert.Equal(50, first!["entries"]!.AsArray().Count);
        var last = await http.GetFromJsonAsync<JsonNode>($"/api/audit?unresolved=true&before={first["next"]}");
        Assert.Equal(2, (int)Assert.Single(last!["entries"]!.AsArray())!["id"]!);
        Assert.Null(last["next"]);
    }

    [Fact]
    public async Task 舊庫升級重啟還原與到期清理()
    {
        await using var lab = new AdminLab();
        Directory.CreateDirectory(Path.GetDirectoryName(lab.DatabasePath)!);
        await using (var db = new AdminDbContext(new DbContextOptionsBuilder<AdminDbContext>()
            .UseSqlite($"Data Source={lab.DatabasePath}").Options))
            await db.Database.MigrateAsync("20261226224414_LastSuccessfulLogin");
        lab.ExecuteSql($"INSERT INTO AuditEntries(TrackingId, Actor, Action, Username, StartedAt, Outcome) VALUES('AB','admin','legacy','ups',{lab.Time.GetUtcNow().ToUnixTimeMilliseconds()},'Unknown')");
        var backup = lab.DatabasePath + ".backup";
        lab.ExecuteSql($"VACUUM INTO '{backup}'");
        Assert.Null(await lab.StartAsync());
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM AuditReviews"));
        const string insert = "INSERT INTO AuditReviews(AuditEntryId, Decision, Reviewer, ReviewedAt) VALUES(1,'applied','admin',1)";
        lab.ExecuteSql(insert);
        Assert.Throws<SqliteException>(() => lab.ExecuteSql(insert));
        var browser = await lab.SignInAsync();
        Assert.Equal("applied", lab.Scalar("SELECT Decision FROM AuditReviews"));
        lab.Time.Advance(TimeSpan.FromDays(91));
        browser = await lab.SignInAsync();
        (await browser.Http.GetAsync("/api/audit")).EnsureSuccessStatusCode();
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM AuditReviews"));
        await lab.StopAsync();
        SqliteConnection.ClearAllPools();
        File.Copy(backup, lab.DatabasePath, true);
        Assert.Null(await lab.StartAsync());
        Assert.Equal("legacy", lab.Scalar("SELECT Action FROM AuditEntries"));
        Assert.Equal(0L, lab.Scalar("SELECT COUNT(*) FROM AuditReviews"));
    }
}
