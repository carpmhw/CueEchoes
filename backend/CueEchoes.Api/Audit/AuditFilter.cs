using System.Globalization;

namespace CueEchoes.Api.Audit;

public sealed record AuditFilter(DateTimeOffset? From, DateTimeOffset? Until, string? Account, string? Topic,
    string? Action, AuditOutcome? Outcome, string? TrackingId, bool Unresolved, long? Before)
{
    private static readonly TimeZoneInfo Taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");

    // 清單與附件共用輸入規則，避免無效條件意外擴大下載範圍。
    public static AuditFilter? Parse(IQueryCollection query)
    {
        if (query.Any(p => p.Value.Count != 1) ||
            !Boundary(query["from"], false, out var from) || !Boundary(query["to"], true, out var until) ||
            from >= until)
            return null;
        long before = 0;
        bool unresolved = false;
        if (query.ContainsKey("before") && (!long.TryParse(query["before"], NumberStyles.None, CultureInfo.InvariantCulture, out before) || before <= 0)
            || query.ContainsKey("unresolved") && !bool.TryParse(query["unresolved"], out unresolved))
            return null;
        AuditOutcome? outcome = ((string?)query["outcome"]) switch
        {
            "pending" => AuditOutcome.Pending, "unknown" => AuditOutcome.Unknown,
            "succeeded" => AuditOutcome.Succeeded, "failed" => AuditOutcome.Failed, _ => null
        };
        if (query.ContainsKey("outcome") && outcome is null)
            return null;
        return new(from, until, query["account"], query["topic"], query["action"], outcome,
            ((string?)query["trackingId"])?.ToUpperInvariant(), unresolved, before == 0 ? null : before);
    }

    // 在台北日曆上推進迄日，避免用主機時區或固定日長推算 UTC。
    private static bool Boundary(string? value, bool end, out DateTimeOffset? result)
    {
        result = null;
        if (value is null) return true;
        if (!DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || end && date == DateOnly.MaxValue) return false;
        var midnight = date.AddDays(end ? 1 : 0).ToDateTime(TimeOnly.MinValue);
        if (midnight == DateTime.MinValue || Taipei.IsInvalidTime(midnight)) return false;
        result = TimeZoneInfo.ConvertTimeToUtc(midnight, Taipei);
        return true;
    }
}
