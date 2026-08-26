using System.Net;
using System.Text;
using Client.Core;
using Client.Profiles;
using Client.Storage;

namespace Client.Tests;

public sealed class SubscriptionParserTests
{
    [Fact]
    public void ParseContent_DecodesBase64AndIgnoresUnsupportedLines()
    {
        var link = "vless://11111111-1111-1111-1111-111111111111@example.com:443?encryption=none&security=tls&type=tcp#one";
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes($"trojan://ignored{Environment.NewLine}{link}"));

        var profiles = new SubscriptionParser().ParseContent(content, "https://example.com/sub");

        Assert.Single(profiles);
        Assert.Equal("one", profiles[0].Name);
        Assert.Equal("https://example.com/sub", profiles[0].SubscriptionUrl);
        Assert.Equal(ProfileSourceKinds.PasarGuard, profiles[0].SourceKind);
    }

    [Fact]
    public void ParseDirectContent_ImportsEveryVlessLinkWithStableIds()
    {
        const string first = "vless://11111111-1111-1111-1111-111111111111@one.example:443?security=tls#one";
        const string second = "vless://22222222-2222-2222-2222-222222222222@two.example:443?security=tls#two";
        var parser = new SubscriptionParser();

        var profiles = parser.ParseDirectContent($"{first}\nignored\n{second}\n{first}");
        var repeated = parser.ParseDirectContent(first);

        Assert.Equal(2, profiles.Count);
        Assert.All(profiles, profile => Assert.Equal(ProfileSourceKinds.Direct, profile.SourceKind));
        Assert.Equal(profiles[0].Id, Assert.Single(repeated).Id);
    }

    [Fact]
    public async Task FetchManagedAsync_RequiresAndMapsLokiMetadata()
    {
        var handler = new StubHttpMessageHandler(request =>
        {
            Assert.Equal("format=json", request.RequestUri!.Query.TrimStart('?'));
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""
                    {
                      "type": "loki-managed-subscription",
                      "version": 1,
                      "connectionId": "connection-7",
                      "createdAt": "2026-08-21T10:15:00Z",
                      "subscriptionRenewalDate": "2026-08-27",
                      "trackSubscription": true,
                      "configurations": [
                        "vless://11111111-1111-1111-1111-111111111111@one.example:443?security=tls#one",
                        "vless://22222222-2222-2222-2222-222222222222@two.example:443?security=tls#two"
                      ]
                    }
                    """, Encoding.UTF8, "application/json")
            };
        });

        var result = await new SubscriptionClient(new HttpClient(handler))
            .FetchManagedAsync("https://cakeproject.shmoza.net/sub/token");

        Assert.True(result.Success, result.Message);
        Assert.NotNull(result.Value);
        Assert.Equal("connection-7", result.Value.ConnectionId);
        Assert.Equal(new DateOnly(2026, 8, 27), result.Value.SubscriptionRenewalDate);
        Assert.True(result.Value.TrackSubscription);
        Assert.Equal(2, result.Value.Profiles.Count);
        Assert.All(result.Value.Profiles, profile =>
        {
            Assert.Equal(ProfileSourceKinds.Watcher, profile.SourceKind);
            Assert.Equal("connection-7", profile.SubscriptionConnectionId);
            Assert.True(profile.TrackSubscription);
        });
    }

    [Theory]
    [InlineData(2026, 2, 28, true)]
    [InlineData(2026, 2, 27, false)]
    [InlineData(2026, 9, 30, true)]
    public void SubscriptionRenewalSchedule_RepeatsMonthlyAndClampsLongMonths(
        int year,
        int month,
        int day,
        bool expected)
    {
        var renewalDate = new DateOnly(2026, 1, 31);

        Assert.Equal(expected, SubscriptionRenewalSchedule.IsDueOn(
            renewalDate,
            new DateOnly(year, month, day)));
    }

    [Fact]
    public void ParseContent_KeepsStableProfileIdWhenSubscriptionRotatesCredentials()
    {
        const string source = "https://watcher.example/sub/stable-token";
        var first = new SubscriptionParser().ParseContent(
            "vless://11111111-1111-1111-1111-111111111111@example.com:443?encryption=none&security=tls&type=tcp#node",
            source);
        var rotated = new SubscriptionParser().ParseContent(
            "vless://22222222-2222-2222-2222-222222222222@example.com:443?encryption=none&security=tls&type=tcp#node",
            source);

        Assert.Equal(Assert.Single(first).Id, Assert.Single(rotated).Id);
        Assert.NotEqual(first[0].UserId, rotated[0].UserId);
    }

    [Fact]
    public async Task ReplaceSubscription_ReplacesSnapshotWithoutLeavingRemovedProfiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-profiles-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            const string source = "https://watcher.example/sub/stable-token";
            var database = new ClientDatabase(Path.Combine(directory, "client.db"));
            database.Initialize();
            var repository = new ProfileRepository(database);
            var parser = new SubscriptionParser();
            var initial = parser.ParseContent(
                "vless://11111111-1111-1111-1111-111111111111@one.example:443?security=tls#one\n" +
                "vless://22222222-2222-2222-2222-222222222222@two.example:443?security=tls#two",
                source);
            await repository.ReplaceSubscriptionAsync(source, initial);

            var refreshed = parser.ParseContent(
                "vless://33333333-3333-3333-3333-333333333333@one.example:443?security=tls#one",
                source);
            await repository.ReplaceSubscriptionAsync(source, refreshed);

            var stored = Assert.Single(await repository.ListAsync());
            Assert.Equal("33333333-3333-3333-3333-333333333333", stored.UserId);
            Assert.Equal("one.example", stored.Host);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(handler(request));
        }
    }
}
