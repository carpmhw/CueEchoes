using System.Text.Json.Serialization;

namespace CueEchoes.Api.Ntfy;

/// <summary>只能選擇主題。內容由後台產生；多出任何欄位都拒絕，避免日後被當成轉發工具。</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TestNotificationRequest(string Topic);

/// <summary>可以選擇的測試主題，以及不能發送的原因。</summary>
public sealed record TestNotificationView(IReadOnlyList<string> Topics, string? DisabledReason);

/// <summary>測試通知的端點。</summary>
public static class TestNotificationEndpoints
{
    /// <summary>註冊端點。不接受取消：瀏覽器中途離開時仍要寫回結果。</summary>
    public static void MapTestNotificationEndpoints(this IEndpointRouteBuilder routes)
    {
        routes.MapGet("/api/test-notifications", async (TestNotificationService tests) =>
            new TestNotificationView(tests.Topics, await tests.FindDisabledReasonAsync()));
        routes.MapPost("/api/test-notifications", (HttpContext context, TestNotificationRequest request, TestNotificationService tests) =>
            tests.SendAsync(context, request.Topic));
    }
}
