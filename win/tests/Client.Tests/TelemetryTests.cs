using Client.Core;
using Client.Telemetry;
using System.Text.Json;

namespace Client.Tests;

public sealed class TelemetryTests
{
    [Fact]
    public void Redact_RemovesProxySecrets()
    {
        var input = "vless://11111111-1111-1111-1111-111111111111@example.com:443?pbk=secret&sid=abcd#name";

        var redacted = new SecretRedactor().Redact(input);

        Assert.DoesNotContain("11111111-1111-1111-1111-111111111111", redacted);
        Assert.DoesNotContain("secret", redacted);
        Assert.Contains("<redacted>", redacted);
    }

    [Fact]
    public async Task Identity_LoadOrCreate_PersistsStableClientId()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-telemetry-{Guid.NewGuid():N}");
        try
        {
            var first = await TelemetryIdentity.LoadOrCreateAsync(directory);
            var second = await TelemetryIdentity.LoadOrCreateAsync(directory);

            Assert.Equal(first.ClientId, second.ClientId);
            Assert.Equal(first.ClientSecret, second.ClientSecret);
            Assert.Matches("^[A-Z2-9]{16}$", first.DisplayId);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Identity_LoadOrCreate_RecoversCorruptPrimaryFromAtomicBackup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-telemetry-recovery-{Guid.NewGuid():N}");
        try
        {
            var created = await TelemetryIdentity.LoadOrCreateAsync(directory);
            var confirmed = created with { EnrollmentConfirmed = true, TotalTrafficBytes = 123 };
            await TelemetryIdentity.SaveAsync(directory, confirmed);
            await TelemetryIdentity.SaveAsync(directory, confirmed with { TotalTrafficBytes = 456 });
            await File.WriteAllTextAsync(Path.Combine(directory, "identity.json"), "{corrupt");

            var recovered = await TelemetryIdentity.LoadOrCreateAsync(directory);
            var loadedAgain = await TelemetryIdentity.LoadOrCreateAsync(directory);

            Assert.Equal(created.ClientId, recovered.ClientId);
            Assert.Equal(created.ClientSecret, recovered.ClientSecret);
            Assert.Equal(recovered, loadedAgain);
            Assert.True(recovered.EnrollmentConfirmed);
            Assert.Equal(123, recovered.TotalTrafficBytes);
            Assert.True(File.Exists(Path.Combine(directory, "identity.json.bak")));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Identity_LoadOrCreate_RejectsCorruptIdentityWithoutBackup()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-telemetry-corrupt-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "identity.json"), "{corrupt");

            var exception = await Assert.ThrowsAsync<InvalidDataException>(
                () => TelemetryIdentity.LoadOrCreateAsync(directory));

            Assert.Contains("no valid backup", exception.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EndpointConfig_Load_ReadsEnvFileAndClampsIntervals()
    {
        var appDirectory = Path.Combine(Path.GetTempPath(), $"loki-app-{Guid.NewGuid():N}");
        var dataDirectory = Path.Combine(Path.GetTempPath(), $"loki-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(appDirectory);
        Directory.CreateDirectory(dataDirectory);
        File.WriteAllText(Path.Combine(dataDirectory, "loki.env"), """
            LOKI_WATCHER_ENDPOINT=https://watcher.example.test
            LOKI_WATCHER_SNI=watcher.example.test
            LOKI_TELEMETRY_ENDPOINT=https://legacy-telemetry.example.test
            LOKI_TELEMETRY_SNI=legacy-telemetry.example.test
            LOKI_TELEMETRY_UPLOAD_INTERVAL_MINUTES=1
            LOKI_TELEMETRY_COMMAND_POLL_SECONDS=1
            """);

        try
        {
            var config = TelemetryEndpointConfig.Load(appDirectory, dataDirectory);

            Assert.Equal("https://watcher.example.test/", config.Endpoint.ToString());
            Assert.Equal("watcher.example.test", config.SniHost);
            Assert.Equal(TimeSpan.FromMinutes(5), config.UploadInterval);
            Assert.Equal(TimeSpan.FromSeconds(15), config.CommandPollInterval);
        }
        finally
        {
            Directory.Delete(appDirectory, recursive: true);
            Directory.Delete(dataDirectory, recursive: true);
        }
    }

    [Fact]
    public void TransportSignature_IsDeterministic()
    {
        const string secret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

        var first = TelemetryTransport.CreateSignature(secret, "POST", "/api/v1/telemetry/batch", "123", """{"ok":true}""");
        var second = TelemetryTransport.CreateSignature(secret, "POST", "/api/v1/telemetry/batch", "123", """{"ok":true}""");

        Assert.Equal(first, second);
        Assert.NotEmpty(first);
    }

    [Fact]
    public void TransportSignature_ApplySignature_AddsRequiredHeaders()
    {
        var identity = new TelemetryIdentity
        {
            ClientId = "client-id",
            DisplayId = "DISPLAYID1234567",
            ClientSecret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://watcher.example.test/api/v1/update-state");

        TelemetryTransport.ApplySignature(request, identity, "/api/v1/update-state", "{}");

        Assert.Equal("client-id", Assert.Single(request.Headers.GetValues("X-Loki-Client-Id")));
        Assert.NotEmpty(Assert.Single(request.Headers.GetValues("X-Loki-Timestamp")));
        Assert.NotEmpty(Assert.Single(request.Headers.GetValues("X-Loki-Signature")));
    }

    [Fact]
    public async Task Transport_SendBatch_IncludesPlatformAndCurrentOperationalSnapshot()
    {
        string? requestBody = null;
        var handler = new AsyncStubHandler(async request =>
        {
            requestBody = request.Content is null ? null : await request.Content.ReadAsStringAsync();
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"status":"accepted","count":1,"clientConfig":{"heartbeatIntervalSeconds":75}}""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            };
        });
        var transport = new TelemetryTransport(new HttpClient(handler));
        var identity = new TelemetryIdentity
        {
            ClientId = "client-id",
            DisplayId = "DISPLAYID1234567",
            ClientSecret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        };

        var clientConfig = await transport.SendBatchAsync(
            new TelemetryEndpointConfig { Endpoint = new Uri("https://watcher.example.test") },
            identity,
            new TelemetryDeviceInfo(),
            [new TelemetryEvent
            {
                Type = "heartbeat",
                ConnectionStatus = ConnectionStates.Connected,
                RoutingMode = RoutingModes.RussiaSmart,
                LogsUploadEnabled = false,
                AutoUpdatesEnabled = true,
                TrafficTotalBytes = 42
            }]);

        Assert.Equal(75, clientConfig?.HeartbeatIntervalSeconds);
        using var payload = JsonDocument.Parse(Assert.IsType<string>(requestBody));
        Assert.Equal("windows", payload.RootElement.GetProperty("device").GetProperty("platform").GetString());
        var heartbeat = payload.RootElement.GetProperty("events")[0];
        Assert.False(heartbeat.GetProperty("logsUploadEnabled").GetBoolean());
        Assert.True(heartbeat.GetProperty("autoUpdatesEnabled").GetBoolean());
        Assert.Equal("device-network-while-connected", heartbeat.GetProperty("trafficMeteringMode").GetString());
    }

    [Fact]
    public async Task TelemetryService_EnrollsOnceAndPersistsConfirmationAcrossRestarts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-enrollment-once-{Guid.NewGuid():N}");
        var paths = CreateTelemetryTestPaths(directory);
        var enrollmentRequests = 0;
        var handler = new StubHandler(request =>
        {
            return request.RequestUri?.AbsolutePath switch
            {
                "/api/v1/enroll" => JsonResponse(
                    System.Net.HttpStatusCode.OK,
                    """{"status":"enrolled","clientConfig":{"heartbeatIntervalSeconds":60,"updatePolicy":{"repository":"owner/client","manifestUrl":"https://github.com/owner/client/releases/latest/download/manifest.json","fallbackManifestUrl":"https://watcher.example.test/manifest.json","channel":"stable","watcherEndpoint":"https://watcher.example.test","watcherSni":"watcher.example.test"}}}""",
                    () => Interlocked.Increment(ref enrollmentRequests)),
                "/api/v1/telemetry/batch" => JsonResponse(
                    System.Net.HttpStatusCode.OK,
                    """{"status":"accepted","count":1,"clientConfig":{"heartbeatIntervalSeconds":75,"updatePolicy":{"repository":"owner/updated-client","manifestUrl":"https://github.com/owner/updated-client/releases/latest/download/manifest.json","fallbackManifestUrl":"https://watcher.example.test/manifest.json","channel":"stable","watcherEndpoint":"https://watcher.example.test","watcherSni":"watcher.example.test"}}}"""),
                _ => throw new InvalidOperationException($"Unexpected telemetry request: {request.RequestUri}")
            };
        });

        try
        {
            var first = new TelemetryService(paths, new TelemetryTransport(new HttpClient(handler)), new NetworkTrafficSampler());
            await first.ConfigureAsync(includeLogs: false);
            await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => first.EnsureEnrolledAsync()));
            await first.CollectNowAsync();
            await first.CollectNowAsync();
            await first.StopAsync();

            var persisted = await TelemetryIdentity.LoadOrCreateAsync(Path.Combine(directory, "telemetry"));
            Assert.True(persisted.EnrollmentConfirmed);
            Assert.Equal(1, Volatile.Read(ref enrollmentRequests));
            using (var policy = JsonDocument.Parse(
                       await File.ReadAllTextAsync(Path.Combine(directory, "updates", "watcher-policy.json"))))
            {
                Assert.Equal("owner/updated-client", policy.RootElement.GetProperty("repository").GetString());
                Assert.Equal(
                    "https://github.com/owner/updated-client/releases/latest/download/manifest.json",
                    policy.RootElement.GetProperty("manifestUrl").GetString());
            }
            Assert.Equal(TimeSpan.FromSeconds(75), first.ContactInterval);

            var second = new TelemetryService(paths, new TelemetryTransport(new HttpClient(handler)), new NetworkTrafficSampler());
            await second.ConfigureAsync(includeLogs: false);
            await second.CollectNowAsync();
            await second.StopAsync();

            Assert.Equal(1, Volatile.Read(ref enrollmentRequests));
            await second.ReEnrollAsync();
            Assert.Equal(2, Volatile.Read(ref enrollmentRequests));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TelemetryService_ReEnrollsOnceAndRetriesEveryAuthenticatedChannel()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-reenrollment-{Guid.NewGuid():N}");
        var paths = CreateTelemetryTestPaths(directory);
        var telemetryDirectory = Path.Combine(directory, "telemetry");
        Directory.CreateDirectory(telemetryDirectory);
        await TelemetryIdentity.SaveAsync(telemetryDirectory, new TelemetryIdentity
        {
            ClientId = "client-id",
            DisplayId = "DISPLAYID1234567",
            ClientSecret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
            EnrollmentConfirmed = true
        });

        var enrollmentRequests = 0;
        var failTelemetry = 0;
        var failAnalytics = 0;
        var failCommands = 0;
        var failInitialization = 0;
        var handler = new StubHandler(request =>
        {
            var path = request.RequestUri?.AbsolutePath;
            if (path == "/api/v1/enroll")
            {
                return JsonResponse(
                    System.Net.HttpStatusCode.OK,
                    """{"status":"enrolled","clientConfig":{"heartbeatIntervalSeconds":60}}""",
                    () => Interlocked.Increment(ref enrollmentRequests));
            }

            if (path == "/api/v1/telemetry/batch")
            {
                return Interlocked.Exchange(ref failTelemetry, 0) == 1
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                    : JsonResponse(System.Net.HttpStatusCode.OK, """{"status":"accepted","count":1,"clientConfig":{"heartbeatIntervalSeconds":60}}""");
            }

            if (path == "/api/v1/analytics/batch")
            {
                return Interlocked.Exchange(ref failAnalytics, 0) == 1
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                    : JsonResponse(System.Net.HttpStatusCode.OK, """{"status":"accepted","acceptedReportIds":[]}""");
            }

            if (path == "/api/v1/commands/client-id")
            {
                return Interlocked.Exchange(ref failCommands, 0) == 1
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound)
                    : JsonResponse(System.Net.HttpStatusCode.OK, """{"commands":[]}""");
            }

            if (path == "/api/v1/client/connections/initialize")
            {
                return Interlocked.Exchange(ref failInitialization, 0) == 1
                    ? new HttpResponseMessage(System.Net.HttpStatusCode.Unauthorized)
                    : JsonResponse(
                        System.Net.HttpStatusCode.OK,
                        """{"status":"ready","created":false,"connectionId":"managed","subscriptionUrl":"https://watcher.example.test/sub/token","count":1,"clientConfig":{"heartbeatIntervalSeconds":60}}""");
            }

            throw new InvalidOperationException($"Unexpected telemetry request: {request.RequestUri}");
        });

        try
        {
            var service = new TelemetryService(paths, new TelemetryTransport(new HttpClient(handler)), new NetworkTrafficSampler());
            await service.ConfigureAsync(includeLogs: false);
            await service.CollectNowAsync();

            Interlocked.Exchange(ref failTelemetry, 1);
            await service.CollectNowAsync();

            await service.EnqueueFullAnalyticsAsync(
                JsonSerializer.SerializeToElement(new { runId = "run-1" }),
                "PASS",
                "test-engine",
                new Dictionary<string, object?>(),
                DateTimeOffset.UtcNow);
            Interlocked.Exchange(ref failAnalytics, 1);
            await service.FlushAnalyticsAsync();

            Interlocked.Exchange(ref failCommands, 1);
            await service.PollCommandsOnceAsync();

            Interlocked.Exchange(ref failInitialization, 1);
            var connection = await service.InitializeManagedConnectionAsync();
            Assert.Equal("managed", connection.ConnectionId);

            await service.StopAsync();
            Assert.Equal(4, Volatile.Read(ref enrollmentRequests));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Transport_InitializeConnection_UsesSignedMachineEndpoint()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal("/api/v1/client/connections/initialize", request.RequestUri?.AbsolutePath);
            Assert.Equal("client-id", Assert.Single(request.Headers.GetValues("X-Loki-Client-Id")));
            Assert.NotEmpty(Assert.Single(request.Headers.GetValues("X-Loki-Signature")));
            return new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new StringContent("""
                    {"status":"ready","created":true,"connectionId":"client-connection","subscriptionUrl":"https://watcher.example.test/sub/token","count":2,"clientConfig":{"heartbeatIntervalSeconds":900}}
                    """, System.Text.Encoding.UTF8, "application/json")
            };
        });
        var transport = new TelemetryTransport(new HttpClient(handler));
        var identity = new TelemetryIdentity
        {
            ClientId = "client-id",
            DisplayId = "DISPLAYID1234567",
            ClientSecret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        };

        var result = await transport.InitializeConnectionAsync(
            new TelemetryEndpointConfig { Endpoint = new Uri("https://watcher.example.test") },
            identity);

        Assert.True(result.Created);
        Assert.Equal("https://watcher.example.test/sub/token", result.SubscriptionUrl);
        Assert.Equal(900, result.ClientConfig.HeartbeatIntervalSeconds);
    }

    [Fact]
    public async Task LogCollector_ReadsBoundedTailAndTruncatesOversizedFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-logs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "app.log");
        try
        {
            await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                stream.SetLength(33L * 1024 * 1024);
                stream.Seek(0, SeekOrigin.End);
                await using var writer = new StreamWriter(stream);
                await writer.WriteAsync("\nolder line\nlatest line");
            }

            var lines = await new TelemetryLogCollector(directory, new SecretRedactor()).ReadRecentAsync(2);

            Assert.Contains(lines, line => line.EndsWith("latest line", StringComparison.Ordinal));
            Assert.Equal(0, new FileInfo(path).Length);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task LogCollector_IgnoresObsoleteXrayLogFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-logs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "xray-access.log"), "private destination");
            await File.WriteAllTextAsync(Path.Combine(directory, "xray-error.log"), "runtime error");
            await File.WriteAllTextAsync(Path.Combine(directory, "app.log"), "application event");

            var lines = await new TelemetryLogCollector(directory, new SecretRedactor()).ReadRecentAsync(10);

            Assert.Single(lines);
            Assert.Contains("application event", lines[0], StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task Queue_RemoveSent_KeepsRemainingEvents()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-queue-{Guid.NewGuid():N}");
        try
        {
            var queue = new TelemetryQueue(directory);
            await queue.EnqueueAsync(new TelemetryEvent { Type = "one" });
            await queue.EnqueueAsync(new TelemetryEvent { Type = "two" });
            await queue.EnqueueAsync(new TelemetryEvent { Type = "three" });

            var firstBatch = await queue.ReadBatchAsync(2);
            await queue.RemoveSentAsync(firstBatch.Count);
            var remaining = await queue.ReadBatchAsync(10);

            Assert.Equal(["one", "two"], firstBatch.Select(item => item.Type));
            Assert.Equal("three", Assert.Single(remaining).Type);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AnalyticsOutbox_RemovesOnlyAcknowledgedReports()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-analytics-{Guid.NewGuid():N}");
        try
        {
            var outbox = new AnalyticsOutbox(directory);
            var fail = new AnalyticsReport
            {
                ReportId = "analytics-fail-0001",
                Type = AnalyticsReportTypes.Fail,
                Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { reasonCode = "FAILED" })
            };
            var full = new AnalyticsReport
            {
                ReportId = "analytics-full-0001",
                Type = AnalyticsReportTypes.Full,
                Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { runId = "run-1" })
            };
            await outbox.EnqueueAsync(fail);
            await outbox.EnqueueAsync(full);

            await outbox.RemoveAcceptedAsync([fail.ReportId]);
            var afterAcknowledgement = await outbox.ReadBatchAsync(10, 1024 * 1024);
            Assert.Equal(full.ReportId, Assert.Single(afterAcknowledgement).ReportId);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task TelemetryService_QueuesOnlyFailedMonitoringResultsAndHashesProfileId()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"loki-fail-analytics-{Guid.NewGuid():N}");
        var logsDirectory = Path.Combine(directory, "logs");
        Directory.CreateDirectory(logsDirectory);
        try
        {
            var paths = new AppPaths
            {
                DataDirectory = directory,
                DatabasePath = Path.Combine(directory, "client.sqlite"),
                LogsDirectory = logsDirectory,
                RuntimeDirectory = Path.Combine(directory, "runtime"),
                AssetsDirectory = Path.Combine(directory, "assets"),
                GeoDirectory = Path.Combine(directory, "assets", "geo"),
                OverridesDirectory = Path.Combine(directory, "assets", "overrides"),
                RuleSetsDirectory = Path.Combine(directory, "assets", "rule-sets"),
                LastKnownGoodConfigPath = Path.Combine(directory, "runtime", "last-known-good.json")
            };
            var service = new TelemetryService(
                paths,
                new TelemetryTransport(new HttpClient(new StubHandler(_ => throw new InvalidOperationException("network must not be used")))),
                new NetworkTrafficSampler());
            const string profileId = "profile-with-local-secret-id";
            var pass = new ConnectionHealthSnapshot
            {
                ProfileId = profileId,
                Status = ConnectionHealthStatuses.Pass,
                ReasonCode = "OK"
            };
            var fail = pass with
            {
                Status = ConnectionHealthStatuses.Fail,
                ReasonCode = "TUNNEL_UNREACHABLE",
                ConsecutiveFailures = 2
            };

            await service.RecordFailAnalyticsAsync(pass, "scheduled_scan");
            await service.RecordFailAnalyticsAsync(fail, "active_emergency_check");

            var queued = await new AnalyticsOutbox(Path.Combine(directory, "analytics"))
                .ReadBatchAsync(10, 1024 * 1024);
            var report = Assert.Single(queued);
            Assert.Equal(AnalyticsReportTypes.Fail, report.Type);
            Assert.Equal(ConnectionHealthStatuses.Fail, report.Status);
            Assert.Equal("TUNNEL_UNREACHABLE", report.Summary["reasonCode"]?.ToString());
            Assert.DoesNotContain(profileId, System.Text.Json.JsonSerializer.Serialize(report), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task Transport_SendAnalyticsBatch_ReturnsAcknowledgedIds()
    {
        var handler = new StubHandler(request =>
        {
            Assert.Equal("/api/v1/analytics/batch", request.RequestUri?.AbsolutePath);
            Assert.Equal("client-id", Assert.Single(request.Headers.GetValues("X-Loki-Client-Id")));
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"status":"accepted","acceptedReportIds":["analytics-fail-0001"]}""",
                    System.Text.Encoding.UTF8,
                    "application/json")
            };
        });
        var transport = new TelemetryTransport(new HttpClient(handler));
        var identity = new TelemetryIdentity
        {
            ClientId = "client-id",
            DisplayId = "DISPLAYID1234567",
            ClientSecret = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
        };
        var report = new AnalyticsReport
        {
            ReportId = "analytics-fail-0001",
            Payload = System.Text.Json.JsonSerializer.SerializeToElement(new { status = "FAIL" })
        };

        var accepted = await transport.SendAnalyticsBatchAsync(
            new TelemetryEndpointConfig { Endpoint = new Uri("https://watcher.example.test") },
            identity,
            [report]);

        Assert.Equal(report.ReportId, Assert.Single(accepted));
    }

    private static AppPaths CreateTelemetryTestPaths(string directory)
    {
        var logsDirectory = Path.Combine(directory, "logs");
        Directory.CreateDirectory(logsDirectory);
        return new AppPaths
        {
            DataDirectory = directory,
            DatabasePath = Path.Combine(directory, "client.sqlite"),
            LogsDirectory = logsDirectory,
            RuntimeDirectory = Path.Combine(directory, "runtime"),
            AssetsDirectory = Path.Combine(directory, "assets"),
            GeoDirectory = Path.Combine(directory, "assets", "geo"),
            OverridesDirectory = Path.Combine(directory, "assets", "overrides"),
            RuleSetsDirectory = Path.Combine(directory, "assets", "rule-sets"),
            LastKnownGoodConfigPath = Path.Combine(directory, "runtime", "last-known-good.json")
        };
    }

    private static HttpResponseMessage JsonResponse(
        System.Net.HttpStatusCode statusCode,
        string body,
        Action? beforeCreate = null)
    {
        beforeCreate?.Invoke();
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
        };
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(handle(request));
        }
    }

    private sealed class AsyncStubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return handle(request);
        }
    }
}
