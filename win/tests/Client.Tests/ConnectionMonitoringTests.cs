using System.Text.Json;
using Client.Core;
using Client.Storage;
using Client.Transport.Xray;

namespace Client.Tests;

public sealed class ConnectionMonitoringTests
{
    [Fact]
    public void LogClassifier_DistinguishesOutboundFailureFromLoopbackTeardown()
    {
        var outbound = "[Warning] app/proxyman/outbound: failed to process outbound traffic > proxy/vless/outbound: failed to find an available destination > dial tcp 37.252.0.246:8021: i/o timeout > all retry attempts failed";
        var loopback = "proxy/http: failed to write response > write tcp 127.0.0.1:10809->127.0.0.1:62639: wsasend: An established connection was aborted by the software in your host machine";

        Assert.Equal(XrayRuntimeEventKind.Suspicious, XrayRuntimeLogClassifier.Classify(outbound));
        Assert.Equal(XrayRuntimeEventKind.Benign, XrayRuntimeLogClassifier.Classify(loopback));
    }

    [Fact]
    public void FailureDetector_TriggersOnlyAfterThreeSuspiciousEvents()
    {
        var detector = new XrayFailureSignalDetector();
        var started = DateTimeOffset.UtcNow;

        Assert.False(detector.Observe(Event(started)));
        Assert.False(detector.Observe(Event(started.AddSeconds(2))));
        Assert.True(detector.Observe(Event(started.AddSeconds(4))));
        Assert.False(detector.Observe(Event(started.AddSeconds(5))));
    }

    [Fact]
    public void Relevance_PrioritizesStableLowLatencyConnection()
    {
        var stable = ConnectionRelevanceCalculator.Calculate(3, 3, 120, 20, 3);
        var degraded = ConnectionRelevanceCalculator.Calculate(3, 1, 900, 2, 1);

        Assert.InRange(stable, 80, 100);
        Assert.True(stable > degraded);
        Assert.Equal(0, ConnectionRelevanceCalculator.Calculate(3, 0, null, null, 0));
    }

    [Fact]
    public void ProfileRevision_IsStableUntilConnectionMaterialChanges()
    {
        var first = Profile("first") with { UpdatedAt = DateTimeOffset.UtcNow.AddDays(-1) };
        var renamed = first with { Name = "renamed", UpdatedAt = DateTimeOffset.UtcNow };
        var changedCredential = first with { UserId = "22222222-2222-2222-2222-222222222222" };

        Assert.Equal(ConnectionProfileRevision.Compute(first), ConnectionProfileRevision.Compute(renamed));
        Assert.NotEqual(ConnectionProfileRevision.Compute(first), ConnectionProfileRevision.Compute(changedCredential));
    }

    [Fact]
    public void ActiveProfileDisplay_AlwaysPrefersActuallyRunningProfile()
    {
        var displayed = ActiveProfileDisplayResolver.Resolve(
            runningProfileId: "new-runtime-profile",
            configuredProfileId: "stale-saved-profile");

        Assert.Equal("new-runtime-profile", displayed);
    }

    [Fact]
    public void ActiveProfileDisplay_FallsBackToConfiguredProfileWhenDisconnected()
    {
        var displayed = ActiveProfileDisplayResolver.Resolve(
            runningProfileId: null,
            configuredProfileId: "configured-profile");

        Assert.Equal("configured-profile", displayed);
    }

    [Fact]
    public void CandidateSelection_ExcludesEveryProfileWithTheSameEffectiveEndpoint()
    {
        var first = Profile("first") with { Id = "first", UserId = "11111111-1111-1111-1111-111111111111" };
        var duplicate = first with { Id = "duplicate", UserId = "22222222-2222-2222-2222-222222222222" };
        var distinct = first with { Id = "distinct", Host = "other.example.test" };
        var checkedAt = DateTimeOffset.UtcNow;
        var snapshots = new[]
        {
            Passing(first, 90, checkedAt),
            Passing(duplicate, 95, checkedAt.AddSeconds(1)),
            Passing(distinct, 40, checkedAt)
        };

        var selected = ConnectionCandidateSelector.SelectBestFresh(
            [first, duplicate, distinct],
            snapshots,
            checkedAt.AddMinutes(-1),
            exceptProfileId: first.Id);

        Assert.NotNull(selected);
        Assert.Equal(distinct.Id, selected.ProfileId);
        Assert.Equal(
            ConnectionEndpointIdentity.Compute(first),
            ConnectionEndpointIdentity.Compute(duplicate));
    }

    [Fact]
    public void CandidateSelection_UsesLatestResultForDuplicateEndpointGroup()
    {
        var first = Profile("first") with { Id = "first" };
        var duplicate = first with { Id = "duplicate", UserId = "22222222-2222-2222-2222-222222222222" };
        var distinct = first with { Id = "distinct", Host = "other.example.test" };
        var checkedAt = DateTimeOffset.UtcNow;
        var snapshots = new[]
        {
            Passing(first, 95, checkedAt),
            Passing(duplicate, 90, checkedAt.AddSeconds(1)) with
            {
                Status = ConnectionHealthStatuses.Fail,
                ReasonCode = "AUTHENTICATED_E2E_FAILED",
                Relevance = 0
            },
            Passing(distinct, 40, checkedAt)
        };

        var selected = ConnectionCandidateSelector.SelectBestFresh(
            [first, duplicate, distinct],
            snapshots,
            checkedAt.AddMinutes(-1));

        Assert.NotNull(selected);
        Assert.Equal(distinct.Id, selected.ProfileId);
    }

    [Fact]
    public void RecoveryGate_SuppressesHeartbeatUntilRecoveryFinishes()
    {
        var gate = new ActiveRecoveryGate();
        gate.SetActive("failed");

        Assert.True(gate.TryBegin("failed"));
        Assert.True(gate.IsRecoveryInProgress);
        Assert.False(gate.TryBegin("failed"));

        gate.Complete("failed");

        Assert.False(gate.IsRecoveryInProgress);
        Assert.True(gate.TryBegin("failed"));
        gate.SetActive("replacement");
        Assert.False(gate.IsRecoveryInProgress);
    }

    [Fact]
    public async Task HealthRepository_PersistsCurrentSnapshot()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var database = new ClientDatabase(Path.Combine(directory, "client.db"));
            database.Initialize();
            var repository = new ConnectionHealthRepository(database);
            var snapshot = new ConnectionHealthSnapshot
            {
                ProfileId = "profile-1",
                ConfigRevision = "revision",
                Status = ConnectionHealthStatuses.Pass,
                ReasonCode = "AUTHENTICATED_E2E_SUCCEEDED",
                Attempts = 3,
                SuccessfulAttempts = 3,
                Relevance = 84
            };

            await repository.RecordAsync(snapshot);
            var stored = await repository.GetAsync(snapshot.ProfileId);

            Assert.NotNull(stored);
            Assert.Equal(ConnectionHealthStatuses.Pass, stored.Status);
            Assert.Equal(84, stored.Relevance);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void XrayConfig_DoesNotWriteAccessOrErrorLogFiles()
    {
        var json = new XrayConfigRenderer().Render(Profile("config"), new AppSettings(), []);
        using var document = JsonDocument.Parse(json);
        var log = document.RootElement.GetProperty("log");

        Assert.Equal("warning", log.GetProperty("loglevel").GetString());
        Assert.False(log.TryGetProperty("access", out _));
        Assert.False(log.TryGetProperty("error", out _));
    }

    private static XrayRuntimeEvent Event(DateTimeOffset timestamp)
    {
        return new XrayRuntimeEvent(
            timestamp,
            "stderr",
            "warning",
            "all retry attempts failed",
            XrayRuntimeEventKind.Suspicious);
    }

    private static ProxyProfile Profile(string name)
    {
        return new ProxyProfile
        {
            Id = "profile-1",
            Name = name,
            Host = "proxy.example.test",
            Port = 443,
            UserId = "11111111-1111-1111-1111-111111111111",
            Security = "none",
            Network = "tcp"
        };
    }

    private static ConnectionHealthSnapshot Passing(
        ProxyProfile profile,
        int relevance,
        DateTimeOffset checkedAt)
    {
        return new ConnectionHealthSnapshot
        {
            ProfileId = profile.Id,
            ConfigRevision = ConnectionProfileRevision.Compute(profile),
            Status = ConnectionHealthStatuses.Pass,
            ReasonCode = "AUTHENTICATED_E2E_SUCCEEDED",
            CheckedAt = checkedAt,
            Attempts = 3,
            SuccessfulAttempts = 3,
            Relevance = relevance
        };
    }
}
