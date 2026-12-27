using System.Net;
using System.Text.Json.Nodes;
using Microsoft.VisualBasic.FileIO;

namespace CueEchoes.Api.Tests;

public class AuditExportTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(51)]
    [InlineData(5000)]
    [InlineData(5001)]
    public async Task 兩種附件皆依篩選降冪完整下載或整批拒絕(int count)
    {
        await using var lab = new AdminLab();
        var http = (await lab.SignInAsync()).Http;
        var now = lab.Time.GetUtcNow().ToUnixTimeMilliseconds();
        if (count > 0) AuditTests.Seed(lab, now, count: count);
        AuditTests.Seed(lab, now, action: "other");
        foreach (var format in new[] { "json", "csv" })
        {
            var response = await http.GetAsync($"/api/audit/export?format={format}&action=legacy");
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain("private-label", text);
            if (count > 5000)
            {
                Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                Assert.Null(response.Content.Headers.ContentDisposition);
                Assert.DoesNotContain("ABC", text);
                continue;
            }
            response.EnsureSuccessStatusCode();
            Assert.Equal("audit." + format, response.Content.Headers.ContentDisposition!.FileName);
            Assert.Equal(format == "csv" ? "text/csv" : "application/json", response.Content.Headers.ContentType!.MediaType);
            var ids = new List<int>();
            if (format == "json")
            {
                foreach (var row in JsonNode.Parse(text)!.AsArray())
                {
                    Assert.True((bool)row!["unresolved"]!);
                    Assert.Equal(15, row.AsObject().Count);
                    ids.Add((int)row["id"]!);
                }
            }
            else
            {
                using var parser = new TextFieldParser(new StringReader(text));
                parser.SetDelimiters(",");
                Assert.Equal(15, parser.ReadFields()!.Length);
                while (!parser.EndOfData) ids.Add(int.Parse(parser.ReadFields()![0]));
            }
            Assert.Equal(Enumerable.Range(1, count).Reverse(), ids);
        }
    }

    [Fact]
    public async Task 拒絕無效下載並保留核對與防護公式()
    {
        await using var lab = new AdminLab();
        var http = (await lab.SignInAsync()).Http;
        foreach (var query in new[] { "format=xml","format=csv&before=2","format=json&from=x","" })
            Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync("/api/audit/export?" + query)).StatusCode);
        AuditTests.Seed(lab, lab.Time.GetUtcNow().ToUnixTimeMilliseconds());
        lab.ExecuteSql("UPDATE AuditEntries SET Actor='  ＝1', Topic='@a,\"b\"\r\nc', Username='\tuser'; INSERT INTO AuditReviews VALUES(1,'applied','admin',1)");
        var csv = await http.GetStringAsync("/api/audit/export?format=csv");
        Assert.Contains("\"'  ＝1\",\"'\tuser\",\"'@a,\"\"b\"\"\r\nc\"", csv);
        Assert.Contains("\"applied\",\"admin\"", csv);
        Assert.EndsWith("\r\n", csv);
        var row = Assert.Single(JsonNode.Parse(await http.GetStringAsync("/api/audit/export?format=json"))!.AsArray());
        Assert.Equal("  ＝1", (string?)row!["actor"]);
        Assert.Equal("applied", (string?)row["decision"]);
        Assert.False((bool)row["unresolved"]!);
        Assert.Empty(JsonNode.Parse(await http.GetStringAsync("/api/audit/export?format=json&unresolved=true"))!.AsArray());
    }
}
