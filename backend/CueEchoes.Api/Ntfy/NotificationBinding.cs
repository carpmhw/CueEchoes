using System.Text.Json.Serialization;

namespace CueEchoes.Api.Ntfy;

/// <summary>來源獨立於綁定保存，避免停用或資料不全時回退至檔案。</summary>
public sealed class NotificationSettings
{
    public int Id { get; set; } = 1;
    public string Source { get; set; } = "unset";
    public long Revision { get; set; }
    public bool Enabled { get; set; }
    public Guid? Active { get; set; }
    public Guid? Candidate { get; set; }
}

/// <summary>一次確認對應一個候選版本。紀錄只保存必要的操作資訊，不保存上游回應。</summary>
public sealed class NotificationBinding
{
    public Guid Id { get; set; }
    public required string Actor { get; set; }
    public required string Origin { get; set; }
    public required string RequestId { get; set; }
    public required string Fingerprint { get; set; }
    public int? Days { get; set; }
    public string State { get; set; } = "configuring";
    public List<BindingTopic> Topics { get; set; } = [];
    public List<BindingCredential> Credentials { get; set; } = [];
    public List<BindingStep> Steps { get; set; } = [];
}

public sealed class BindingTopic
{
    public Guid BindingId { get; set; }
    public required string Topic { get; set; }
    public DateTimeOffset? VerifiedAt { get; set; }
}

public sealed class BindingCredential
{
    public Guid BindingId { get; set; }
    public required string Role { get; set; }
    public required string Username { get; set; }
    public string? TokenId { get; set; }
    public string? Masked { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    [JsonIgnore] public string? ProtectedValue { get; set; }
}

public sealed class BindingStep
{
    public Guid BindingId { get; set; }
    public int Position { get; set; }
    public required string Operation { get; set; }
    public required string Username { get; set; }
    public string? Topic { get; set; }
    public string? Label { get; set; }
    public string? TrackingId { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public string State { get; set; } = "waiting";
}
