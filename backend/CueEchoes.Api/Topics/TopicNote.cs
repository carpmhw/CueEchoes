using System.ComponentModel.DataAnnotations;

namespace CueEchoes.Api.Topics;

/// <summary>管理員自行登錄的主題說明。ntfy 沒有主題清單，登錄與否不影響主題能否使用。</summary>
public sealed class TopicNote
{
    [Key]
    public required string Name { get; init; }

    public required string Description { get; set; }
}
