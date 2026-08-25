using System.Text.Json;

namespace Client.Telemetry;

public static class AnalyticsReportTypes
{
    public const string Fail = "fail_analytics";
    public const string Full = "full_analytics";
}

public sealed record AnalyticsReport
{
    public string ReportId { get; init; } = $"analytics-{Guid.NewGuid():N}";
    public string Type { get; init; } = AnalyticsReportTypes.Fail;
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    public string SchemaVersion { get; init; } = "1.0";
    public string? EngineVersion { get; init; }
    public string? Status { get; init; }
    public IReadOnlyDictionary<string, object?> Summary { get; init; } = new Dictionary<string, object?>();
    public JsonElement Payload { get; init; }
}

public sealed record AnalyticsBatchResponse
{
    public string Status { get; init; } = string.Empty;
    public IReadOnlyList<string> AcceptedReportIds { get; init; } = [];
}
