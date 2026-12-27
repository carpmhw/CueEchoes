using System.Text.Json.Serialization;

namespace CueEchoes.Api.Audit;

/// <summary>獨立保存人工判斷，讓遲到的原始結果仍能寫回。</summary>
public sealed class AuditReview
{
    [JsonIgnore]
    public long AuditEntryId { get; init; }
    public required string Decision { get; init; }
    public required string Reviewer { get; init; }
    public required DateTimeOffset ReviewedAt { get; init; }
}
