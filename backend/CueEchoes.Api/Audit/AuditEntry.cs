namespace CueEchoes.Api.Audit;

/// <summary>異動結果。Pending 代表還沒有寫回結果，過了處理時間仍是如此就表示中途中斷，和 Unknown 一樣需要人工核對。</summary>
public enum AuditOutcome { Pending, Succeeded, Failed, Unknown }

/// <summary>
/// 一次異動的紀錄。欄位刻意只有這些：不保存密碼、Token、上游回應或錯誤內容，日後新增操作也不應加入。
/// </summary>
public sealed class AuditEntry
{
    public long Id { get; init; }

    /// <summary>畫面與紀錄對照用的代碼，沒有其他意義。</summary>
    public required string TrackingId { get; init; }

    public required string Actor { get; init; }

    /// <summary>能力清單中的操作代號。</summary>
    public required string Action { get; init; }

    public required string Username { get; init; }

    public string? Topic { get; init; }

    public string? Permission { get; init; }

    /// <summary>建立時是用途，撤銷時是遮罩後的識別與用途。</summary>
    public string? Token { get; init; }

    /// <summary>發送時是否指定 Markdown。沒有這個選項的操作與舊紀錄為 null，不代表手機的呈現方式。</summary>
    public bool? Markdown { get; init; }

    /// <summary>發送時是否指定圖示，只記有無，不記網址。沒有這個選項的操作與舊紀錄為 null。</summary>
    public bool? HasIcon { get; init; }

    public required DateTimeOffset StartedAt { get; init; }

    public DateTimeOffset? CompletedAt { get; set; }

    public AuditOutcome Outcome { get; set; }

    /// <summary>測試通知是否由測試接收端收到，其他操作為 null。不代表手機已顯示。</summary>
    public bool? Received { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public AuditReview? Review { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool Unresolved { get; set; }
}
