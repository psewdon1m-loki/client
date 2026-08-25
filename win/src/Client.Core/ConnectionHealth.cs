namespace Client.Core;

using System.Security.Cryptography;
using System.Text;

public static class ConnectionHealthStatuses
{
    public const string Unknown = "UNKNOWN";
    public const string Testing = "TESTING";
    public const string Pass = "PASS";
    public const string Fail = "FAIL";
}

public sealed record ConnectionHealthSnapshot
{
    public required string ProfileId { get; init; }
    public string ConfigRevision { get; init; } = string.Empty;
    public string Status { get; init; } = ConnectionHealthStatuses.Unknown;
    public string ReasonCode { get; init; } = "NOT_TESTED";
    public DateTimeOffset CheckedAt { get; init; } = DateTimeOffset.UtcNow;
    public int Attempts { get; init; }
    public int SuccessfulAttempts { get; init; }
    public double? MedianLatencyMs { get; init; }
    public double? ThroughputMbps { get; init; }
    public int Relevance { get; init; }
    public int ConsecutivePasses { get; init; }
    public int ConsecutiveFailures { get; init; }
}

public static class ConnectionRelevanceCalculator
{
    public static int Calculate(
        int attempts,
        int successfulAttempts,
        double? medianLatencyMs,
        double? throughputMbps,
        int consecutivePasses)
    {
        if (attempts <= 0 || successfulAttempts <= 0)
        {
            return 0;
        }

        var successRatio = Math.Clamp(successfulAttempts / (double)attempts, 0, 1);
        var stability = successRatio * 45;
        var latency = medianLatencyMs.HasValue
            ? Math.Clamp(1 - ((medianLatencyMs.Value - 100) / 1400), 0, 1) * 25
            : 8;
        var throughput = throughputMbps.HasValue
            ? Math.Clamp(throughputMbps.Value / 25, 0, 1) * 20
            : 6;
        var history = Math.Clamp(consecutivePasses / 3d, 0, 1) * 10;
        return Math.Clamp((int)Math.Round(stability + latency + throughput + history), 1, 100);
    }
}

public static class ConnectionProfileRevision
{
    public static string Compute(ProxyProfile profile)
    {
        var material = string.Join('\n', new[]
        {
            profile.Protocol,
            profile.Host,
            profile.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            profile.UserId,
            profile.Encryption,
            profile.Security,
            profile.Network,
            profile.Flow ?? string.Empty,
            profile.Sni ?? string.Empty,
            profile.Fingerprint ?? string.Empty,
            profile.PublicKey ?? string.Empty,
            profile.ShortId ?? string.Empty,
            profile.Path ?? string.Empty,
            profile.ServiceName ?? string.Empty,
            profile.HeaderType ?? string.Empty,
            profile.HostHeader ?? string.Empty
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }
}
