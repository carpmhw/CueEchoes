using CueEchoes.Api.Audit;

namespace CueEchoes.Api.Templates;

/// <summary>
/// 本機模板草稿的目前狀態。原文只存在修訂內；這裡的對應由管理員宣告「已安裝哪個修訂」，
/// 後台讀不到 ntfy 的檔案，因此不代表內容相同。
/// </summary>
public sealed class NotificationTemplate
{
    public required string Id { get; init; }

    /// <summary>安裝到 ntfy 的檔名，不含副檔名。未封存的草稿之間不可重複。</summary>
    public required string Name { get; set; }

    public string DisplayName { get; set; } = "";

    public string Description { get; set; } = "";

    public required int Revision { get; set; }

    public required DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? ArchivedAt { get; set; }

    /// <summary>測試通知目錄中的名稱。解除登錄時由資料庫清空。</summary>
    public string? CatalogId { get; set; }

    public int? LinkedRevision { get; set; }

    /// <summary>早於這個時間的實測不算目前的結果，重新安裝或改變對應後必須再測。</summary>
    public DateTimeOffset? LinkedAt { get; set; }
}

/// <summary>已儲存的修訂。內容不可覆寫，只會補上最近一次實測的證據。</summary>
public sealed class NotificationTemplateRevision
{
    public required string TemplateId { get; init; }

    public required int Number { get; init; }

    public required string Name { get; init; }

    public required string DisplayName { get; init; }

    public required string Description { get; init; }

    public required string Yaml { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>由哪個修訂回復而來，其他情況為 null。</summary>
    public int? RestoredFrom { get; init; }

    /// <summary>實測開始的時間，與操作紀錄相同。</summary>
    public DateTimeOffset? TestedAt { get; set; }

    /// <summary>實測時送給 ntfy 的名稱，草稿改名或解除對應後仍可追溯。</summary>
    public string? TestedName { get; set; }

    public AuditOutcome? TestOutcome { get; set; }

    public bool? TestReceived { get; set; }
}
