namespace CueEchoes.ContractTests.Lab;

/// <summary>
/// 部署指南與範例說明中的指令與設定，預設取自 Portainer 指南。測試直接取用文件內容，不另外抄寫一份，指令改動或寫錯時才會一起發現。
/// </summary>
public static class PortainerGuide
{
    public static readonly string Directory = Path.Combine(LabBase.Root, "deploy/portainer");

    /// <summary>取出指定標題下、下一個標題之前的第幾個區塊。找不到時失敗，避免指南改版後默默略過。</summary>
    public static string Block(string heading, int index = 0, string language = "bash", string file = "portainer/README.md")
    {
        var blocks = new List<string>();
        var (found, fence, indent) = (false, (string?)null, 0);
        foreach (var line in File.ReadLines(Path.Combine(LabBase.Root, "deploy", file)))
        {
            if (fence is null && line.StartsWith('#'))
                found = line.TrimStart('#', ' ') == heading;
            else if (line.TrimStart() is { } mark && mark.StartsWith("```"))
            {
                // 清單內的區塊有縮排，內容要扣掉相同的寬度。
                (fence, indent) = (fence is null ? mark[3..] : null, line.Length - mark.Length);
                if (found && fence == language)
                    blocks.Add("");
            }
            else if (found && fence == language)
                blocks[^1] += line[Math.Min(indent, line.Length)..] + "\n";
        }
        Assert.True(index < blocks.Count, $"指南的「{heading}」沒有第 {index + 1} 個 {language} 區塊");
        return blocks[index];
    }
}
