using Client.Core;
using Client.Profiles;

namespace Client.Tests;

public sealed class AnalyticsTests
{
    [Fact]
    public void AdvancedAnalyticsSchedule_UsesNextLocalFiveAmAndShortStartWindow()
    {
        var before = new DateTime(2026, 8, 21, 4, 30, 0, DateTimeKind.Local);
        var after = new DateTime(2026, 8, 21, 5, 30, 0, DateTimeKind.Local);

        Assert.Equal(new DateTime(2026, 8, 21, 5, 0, 0, DateTimeKind.Local), AdvancedAnalyticsSchedule.NextLocalRun(before));
        Assert.Equal(new DateTime(2026, 8, 22, 5, 0, 0, DateTimeKind.Local), AdvancedAnalyticsSchedule.NextLocalRun(after));
        Assert.True(AdvancedAnalyticsSchedule.IsWithinStartWindow(before.Date.AddHours(5).AddMinutes(10), before.Date.AddHours(5)));
        Assert.False(AdvancedAnalyticsSchedule.IsWithinStartWindow(before.Date.AddHours(7), before.Date.AddHours(5)));
    }

    [Fact]
    public void VlessFormatter_RoundTripsStoredProfileWithoutSubscriptionUrl()
    {
        var profile = new ProxyProfile
        {
            Name = "Analytics profile",
            Host = "proxy.example.test",
            Port = 443,
            UserId = "11111111-1111-1111-1111-111111111111",
            Encryption = "none",
            Security = "reality",
            Network = "tcp",
            Flow = "xtls-rprx-vision",
            Sni = "cdn.example.test",
            Fingerprint = "chrome",
            PublicKey = "public-key",
            ShortId = "abcd",
            SubscriptionUrl = "https://watcher.example.test/sub/secret"
        };

        var encoded = VlessFormatter.Format(profile);
        var parsed = new VlessParser().Parse(encoded);

        Assert.True(parsed.Success, parsed.Message);
        Assert.NotNull(parsed.Value);
        Assert.Equal(profile.Host, parsed.Value!.Host);
        Assert.Equal(profile.UserId, parsed.Value.UserId);
        Assert.Equal(profile.PublicKey, parsed.Value.PublicKey);
        Assert.DoesNotContain("watcher.example.test", encoded, StringComparison.OrdinalIgnoreCase);
    }
}
