using System.ComponentModel.DataAnnotations;

namespace CueEchoes.Api.Topics;

/// <summary>
/// 管理員自行登錄的主題。ntfy 沒有主題清單，登錄與否不影響主題能否使用；
/// 補充欄位只記錄預期用途，帳號不必已存在於 ntfy，也不代表實際授權。
/// </summary>
public sealed class TopicNote
{
    [Key]
    public required string Name { get; init; }

    public required string Description { get; set; }

    public string ServiceName { get; set; } = "";

    public string Category { get; set; } = "";

    /// <summary>三份清單都以 JSON 字串陣列存在同一筆，目錄一律整筆讀寫，不需要關聯表。</summary>
    public string[] Tags { get; set; } = [];

    public string Environment { get; set; } = "";

    /// <summary>空字串代表未指定，其餘為 low、normal 或 high。</summary>
    public string Importance { get; set; } = "";

    public string[] Publishers { get; set; } = [];

    public string[] Subscribers { get; set; } = [];
}
