using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Client.Core;

namespace Client.Telemetry;

public sealed class TelemetryService
{
    private readonly AppPaths _paths;
    private readonly TelemetryTransport _transport;
    private readonly NetworkTrafficSampler _trafficSampler;
    private readonly TelemetryLogCollector _logCollector;
    private readonly string _telemetryDirectory;
    private readonly TelemetryQueue _queue;
    private readonly AnalyticsOutbox _analyticsOutbox;
    private readonly string _watcherPolicyPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _flushGate = new(1, 1);
    private readonly SemaphoreSlim _enrollmentGate = new(1, 1);
    private readonly SemaphoreSlim _identityGate = new(1, 1);
    private readonly object _clientConfigFileLock = new();
    private static readonly Regex RepositoryPattern = new(
        "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private CancellationTokenSource? _loopCancellation;
    private Task? _uploadLoop;
    private Task? _commandLoop;
    private TelemetryIdentity? _identity;
    private TelemetryEndpointConfig _config = new();
    private bool _enabled;
    private bool _includeLogs = true;
    private bool _autoUpdatesEnabled;
    private bool _connected;
    private string _lastConnectionStatus = ConnectionStates.Disconnected;
    private string? _routingMode;
    private IReadOnlyList<TelemetryConnectionInfo> _connections = [];
    private int _immediateSyncPending;
    private long _contactIntervalTicks = TimeSpan.FromSeconds(60).Ticks;

    public event Func<TelemetryCommand, CancellationToken, Task>? CommandReceived;

    public TelemetryService(AppPaths paths, TelemetryTransport transport, NetworkTrafficSampler trafficSampler)
    {
        _paths = paths;
        _transport = transport;
        _trafficSampler = trafficSampler;
        _logCollector = new TelemetryLogCollector(paths.LogsDirectory, new SecretRedactor());
        _telemetryDirectory = Path.Combine(paths.DataDirectory, "telemetry");
        _queue = new TelemetryQueue(_telemetryDirectory);
        _analyticsOutbox = new AnalyticsOutbox(Path.Combine(paths.DataDirectory, "analytics"));
        _watcherPolicyPath = Path.Combine(paths.DataDirectory, "updates", "watcher-policy.json");
    }

    public async Task ConfigureAsync(bool includeLogs, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _config = TelemetryEndpointConfig.Load(AppContext.BaseDirectory, _paths.DataDirectory);
            _includeLogs = includeLogs;
            await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
            _enabled = true;
            if (_loopCancellation is null)
            {
                _loopCancellation = new CancellationTokenSource();
                _uploadLoop = RunUploadLoopAsync(_loopCancellation.Token);
                _commandLoop = RunCommandLoopAsync(_loopCancellation.Token);
            }

            RequestImmediateSync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void UpdateContext(AppSettings settings, IReadOnlyList<ProxyProfile> profiles)
    {
        _routingMode = settings.RoutingMode;
        _includeLogs = settings.LogsConsent;
        _autoUpdatesEnabled = settings.AutoUpdateRules;
        _connections = profiles.Select(ToConnectionInfo).ToArray();
    }

    public async Task<OperationResult> VerifyAsync(CancellationToken cancellationToken = default)
    {
        await ConfigureAsync(_includeLogs, cancellationToken).ConfigureAwait(false);
        try
        {
            await ReEnrollAsync(cancellationToken).ConfigureAwait(false);
            return OperationResult.Ok("Telemetry verified.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return OperationResult.Fail($"Watcher verification failed: {ex.Message}");
        }
    }

    public Task ReportContextChangedAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            return Task.CompletedTask;
        }

        return TryIgnoreNetworkErrorsAsync(() => CollectNowAsync(cancellationToken));
    }

    public TimeSpan ContactInterval => TimeSpan.FromTicks(Interlocked.Read(ref _contactIntervalTicks));

    public Task<TelemetryClientConfig> EnsureEnrolledAsync(CancellationToken cancellationToken = default)
    {
        return EnsureEnrolledCoreAsync(force: false, cancellationToken);
    }

    public Task<TelemetryClientConfig> ReEnrollAsync(CancellationToken cancellationToken = default)
    {
        return EnsureEnrolledCoreAsync(force: true, cancellationToken);
    }

    private async Task<TelemetryClientConfig> EnsureEnrolledCoreAsync(
        bool force,
        CancellationToken cancellationToken)
    {
        if (!_enabled)
        {
            await ConfigureAsync(_includeLogs, cancellationToken).ConfigureAwait(false);
        }

        await _enrollmentGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
            if (!force && identity.EnrollmentConfirmed)
            {
                return new TelemetryClientConfig
                {
                    HeartbeatIntervalSeconds = (int)ContactInterval.TotalSeconds
                };
            }

            var enrollment = await _transport
                .EnrollAsync(_config, identity, CreateDeviceInfo(identity), cancellationToken)
                .ConfigureAwait(false);
            ApplyClientConfig(enrollment.ClientConfig);
            if (!identity.EnrollmentConfirmed)
            {
                await UpdateIdentityAsync(
                        current => current.EnrollmentConfirmed
                            ? current
                            : current with { EnrollmentConfirmed = true },
                        cancellationToken)
                    .ConfigureAwait(false);
            }

            return enrollment.ClientConfig;
        }
        finally
        {
            _enrollmentGate.Release();
        }
    }

    public async Task<ManagedConnectionResponse> InitializeManagedConnectionAsync(CancellationToken cancellationToken = default)
    {
        await EnsureEnrolledAsync(cancellationToken).ConfigureAwait(false);
        var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        ManagedConnectionResponse response;
        try
        {
            response = await _transport.InitializeConnectionAsync(_config, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (TelemetryTransport.RequiresReEnroll(ex))
        {
            await ReEnrollAsync(cancellationToken).ConfigureAwait(false);
            response = await _transport.InitializeConnectionAsync(_config, identity, cancellationToken).ConfigureAwait(false);
        }
        ApplyClientConfig(response.ClientConfig);
        return response;
    }

    public async Task RecordStatusAsync(ConnectionSnapshot snapshot, CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            return;
        }

        if (snapshot.State == ConnectionStates.Connected && !_connected)
        {
            _trafficSampler.Start();
            _connected = true;
        }

        var delta = _connected ? _trafficSampler.CaptureDelta() : 0;
        if (snapshot.State is ConnectionStates.Disconnected or ConnectionStates.Error)
        {
            _connected = false;
            _trafficSampler.Stop();
        }

        var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        if (delta > 0)
        {
            identity = await UpdateIdentityAsync(
                    current => current with { TotalTrafficBytes = current.TotalTrafficBytes + delta },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        _lastConnectionStatus = snapshot.State;
        await _queue.EnqueueAsync(new TelemetryEvent
        {
            Type = "connection_state",
            ConnectionStatus = snapshot.State,
            RoutingMode = snapshot.RoutingMode ?? _routingMode,
            Connections = _connections,
            ActiveProfileHash = HashNullable(snapshot.ActiveProfileName),
            Message = new SecretRedactor().Redact(snapshot.LastError ?? string.Empty),
            TrafficDeltaBytes = delta,
            TrafficTotalBytes = identity.TotalTrafficBytes,
            LogsUploadEnabled = _includeLogs,
            AutoUpdatesEnabled = _autoUpdatesEnabled
        }, cancellationToken).ConfigureAwait(false);
        RequestImmediateSync();
    }

    public Task RecordFailAnalyticsAsync(
        ConnectionHealthSnapshot snapshot,
        string source,
        CancellationToken cancellationToken = default)
    {
        if (!string.Equals(snapshot.Status, ConnectionHealthStatuses.Fail, StringComparison.OrdinalIgnoreCase))
        {
            return Task.CompletedTask;
        }

        var profileIdHash = HashNullable(snapshot.ProfileId);
        var payload = JsonSerializer.SerializeToElement(new
        {
            source,
            profileIdHash,
            snapshot.ConfigRevision,
            snapshot.Status,
            snapshot.ReasonCode,
            snapshot.CheckedAt,
            snapshot.Attempts,
            snapshot.SuccessfulAttempts,
            snapshot.MedianLatencyMs,
            snapshot.ThroughputMbps,
            snapshot.Relevance,
            snapshot.ConsecutivePasses,
            snapshot.ConsecutiveFailures,
            routingMode = _routingMode
        });
        return _analyticsOutbox.EnqueueAsync(new AnalyticsReport
        {
            Type = AnalyticsReportTypes.Fail,
            OccurredAt = snapshot.CheckedAt,
            EngineVersion = $"cake-client-{GetApplicationVersion()}",
            Status = snapshot.Status,
            Summary = new Dictionary<string, object?>
            {
                ["reasonCode"] = snapshot.ReasonCode,
                ["source"] = source,
                ["profileIdHash"] = profileIdHash,
                ["consecutiveFailures"] = snapshot.ConsecutiveFailures
            },
            Payload = payload
        }, cancellationToken);
    }

    public Task EnqueueFullAnalyticsAsync(
        JsonElement payload,
        string status,
        string engineVersion,
        IReadOnlyDictionary<string, object?> summary,
        DateTimeOffset occurredAt,
        CancellationToken cancellationToken = default)
    {
        return _analyticsOutbox.EnqueueAsync(new AnalyticsReport
        {
            Type = AnalyticsReportTypes.Full,
            OccurredAt = occurredAt,
            EngineVersion = engineVersion,
            Status = status,
            Summary = summary,
            Payload = payload.Clone()
        }, cancellationToken);
    }

    public async Task CollectNowAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            return;
        }

        var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        var delta = _connected ? _trafficSampler.CaptureDelta() : 0;
        if (delta > 0)
        {
            identity = await UpdateIdentityAsync(
                    current => current with { TotalTrafficBytes = current.TotalTrafficBytes + delta },
                    cancellationToken)
                .ConfigureAwait(false);
        }

        await _queue.EnqueueAsync(new TelemetryEvent
        {
            Type = "heartbeat",
            ConnectionStatus = _lastConnectionStatus,
            RoutingMode = _routingMode,
            Connections = _connections,
            LogLines = _includeLogs
                ? await _logCollector.ReadRecentAsync(200, cancellationToken).ConfigureAwait(false)
                : [],
            TrafficDeltaBytes = delta,
            TrafficTotalBytes = identity.TotalTrafficBytes,
            LogsUploadEnabled = _includeLogs,
            AutoUpdatesEnabled = _autoUpdatesEnabled
        }, cancellationToken).ConfigureAwait(false);

        await TryIgnoreNetworkErrorsAsync(() => FlushAsync(cancellationToken)).ConfigureAwait(false);
        await TryIgnoreNetworkErrorsAsync(() => FlushAnalyticsAsync(cancellationToken)).ConfigureAwait(false);
    }

    public async Task FlushAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            return;
        }

        await _flushGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
            await EnsureEnrolledAsync(cancellationToken).ConfigureAwait(false);
            var batch = await _queue.ReadBatchAsync(100, cancellationToken).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                return;
            }

            TelemetryClientConfig? clientConfig;
            try
            {
                clientConfig = await _transport
                    .SendBatchAsync(_config, identity, CreateDeviceInfo(identity), batch, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (TelemetryTransport.RequiresReEnroll(ex))
            {
                await ReEnrollAsync(cancellationToken).ConfigureAwait(false);
                clientConfig = await _transport
                    .SendBatchAsync(_config, identity, CreateDeviceInfo(identity), batch, cancellationToken)
                    .ConfigureAwait(false);
            }
            if (clientConfig is not null)
            {
                ApplyClientConfig(clientConfig);
            }
            await _queue.RemoveSentAsync(batch.Count, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _flushGate.Release();
        }
    }

    public async Task FlushAnalyticsAsync(CancellationToken cancellationToken = default)
    {
        if (!_enabled)
        {
            return;
        }

        var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        var enrollmentVerified = false;
        for (var batchIndex = 0; batchIndex < 5; batchIndex++)
        {
            var batch = await _analyticsOutbox
                .ReadBatchAsync(20, 12L * 1024 * 1024, cancellationToken)
                .ConfigureAwait(false);
            if (batch.Count == 0)
            {
                return;
            }

            if (!enrollmentVerified)
            {
                await EnsureEnrolledAsync(cancellationToken).ConfigureAwait(false);
                enrollmentVerified = true;
            }

            IReadOnlyList<string> accepted;
            try
            {
                accepted = await _transport
                    .SendAnalyticsBatchAsync(_config, identity, batch, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException ex) when (TelemetryTransport.RequiresReEnroll(ex))
            {
                await ReEnrollAsync(cancellationToken).ConfigureAwait(false);
                accepted = await _transport
                    .SendAnalyticsBatchAsync(_config, identity, batch, cancellationToken)
                    .ConfigureAwait(false);
            }
            await _analyticsOutbox.RemoveAcceptedAsync(accepted, cancellationToken).ConfigureAwait(false);
            if (accepted.Count < batch.Count)
            {
                return;
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await StopLoopsAsync().ConfigureAwait(false);
        await CollectNowAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<TelemetryIdentity> GetIdentityAsync(CancellationToken cancellationToken)
    {
        await _identityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _identity ??= await TelemetryIdentity
                .LoadOrCreateAsync(_telemetryDirectory, cancellationToken)
                .ConfigureAwait(false);
            return _identity;
        }
        finally
        {
            _identityGate.Release();
        }
    }

    private async Task<TelemetryIdentity> UpdateIdentityAsync(
        Func<TelemetryIdentity, TelemetryIdentity> update,
        CancellationToken cancellationToken)
    {
        await _identityGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = _identity ??= await TelemetryIdentity
                .LoadOrCreateAsync(_telemetryDirectory, cancellationToken)
                .ConfigureAwait(false);
            var updated = update(current);
            if (updated == current)
            {
                return current;
            }

            await TelemetryIdentity
                .SaveAsync(_telemetryDirectory, updated, cancellationToken)
                .ConfigureAwait(false);
            _identity = updated;
            return updated;
        }
        finally
        {
            _identityGate.Release();
        }
    }

    private void RequestImmediateSync()
    {
        if (!_enabled || Interlocked.Exchange(ref _immediateSyncPending, 1) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await TryIgnoreNetworkErrorsAsync(() => CollectNowAsync(CancellationToken.None)).ConfigureAwait(false);
            }
            finally
            {
                Volatile.Write(ref _immediateSyncPending, 0);
            }
        });
    }

    private async Task StopLoopsAsync()
    {
        var cancellation = _loopCancellation;
        _loopCancellation = null;
        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_uploadLoop is not null)
            {
                await _uploadLoop.ConfigureAwait(false);
            }

            if (_commandLoop is not null)
            {
                await _commandLoop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
            _uploadLoop = null;
            _commandLoop = null;
        }
    }

    private async Task RunUploadLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(ContactInterval, cancellationToken).ConfigureAwait(false);
            await TryIgnoreNetworkErrorsAsync(() => CollectNowAsync(cancellationToken)).ConfigureAwait(false);
        }
    }

    private async Task RunCommandLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(ContactInterval, cancellationToken).ConfigureAwait(false);
            await TryIgnoreNetworkErrorsAsync(() => PollCommandsOnceAsync(cancellationToken)).ConfigureAwait(false);
        }
    }

    internal async Task PollCommandsOnceAsync(CancellationToken cancellationToken = default)
    {
        var identity = await GetIdentityAsync(cancellationToken).ConfigureAwait(false);
        await EnsureEnrolledAsync(cancellationToken).ConfigureAwait(false);
        IReadOnlyList<TelemetryCommand> commands;
        try
        {
            commands = await _transport.FetchCommandsAsync(_config, identity, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException ex) when (TelemetryTransport.RequiresReEnroll(ex))
        {
            await ReEnrollAsync(cancellationToken).ConfigureAwait(false);
            commands = await _transport.FetchCommandsAsync(_config, identity, cancellationToken).ConfigureAwait(false);
        }

        foreach (var command in commands)
        {
            if (string.Equals(command.Type, "collect_now", StringComparison.OrdinalIgnoreCase))
            {
                await CollectNowAsync(cancellationToken).ConfigureAwait(false);
                continue;
            }

            var handler = CommandReceived;
            if (handler is not null)
            {
                await handler(command, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void ApplyClientConfig(TelemetryClientConfig config)
    {
        var seconds = Math.Clamp(config.HeartbeatIntervalSeconds, 15, 86400);
        Interlocked.Exchange(ref _contactIntervalTicks, TimeSpan.FromSeconds(seconds).Ticks);
        try
        {
            PersistUpdatePolicy(config.UpdatePolicy);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void PersistUpdatePolicy(TelemetryUpdatePolicy? policy)
    {
        if (policy is null
            || string.IsNullOrWhiteSpace(policy.Repository)
            || string.IsNullOrWhiteSpace(policy.ManifestUrl)
            || !RepositoryPattern.IsMatch(policy.Repository.Trim())
            || !Uri.TryCreate(policy.ManifestUrl, UriKind.Absolute, out var manifestUri)
            || !IsSafeUpdateUri(manifestUri))
        {
            return;
        }

        var normalized = policy with
        {
            Repository = policy.Repository.Trim(),
            ManifestUrl = policy.ManifestUrl.Trim(),
            FallbackManifestUrl = NullIfWhiteSpace(policy.FallbackManifestUrl),
            Channel = string.IsNullOrWhiteSpace(policy.Channel) ? "stable" : policy.Channel.Trim(),
            WatcherEndpoint = NullIfWhiteSpace(policy.WatcherEndpoint),
            WatcherSni = NullIfWhiteSpace(policy.WatcherSni),
            ManifestPublicKeyPem = NullIfWhiteSpace(policy.ManifestPublicKeyPem)
        };
        var json = JsonSerializer.Serialize(
            normalized,
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });

        lock (_clientConfigFileLock)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_watcherPolicyPath)!);
            if (File.Exists(_watcherPolicyPath)
                && string.Equals(File.ReadAllText(_watcherPolicyPath), json, StringComparison.Ordinal))
            {
                return;
            }

            var temporaryPath = _watcherPolicyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporaryPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporaryPath, _watcherPolicyPath, overwrite: true);
            }
            finally
            {
                try
                {
                    File.Delete(temporaryPath);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
    }

    private static string? NullIfWhiteSpace(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool IsSafeUpdateUri(Uri uri)
    {
        return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
               || (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback);
    }

    private static async Task TryIgnoreNetworkErrorsAsync(Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
        }
        catch (TaskCanceledException)
        {
        }
        catch (JsonException)
        {
        }
    }

    private static TelemetryDeviceInfo CreateDeviceInfo(TelemetryIdentity identity)
    {
        return new TelemetryDeviceInfo
        {
            AppVersion = GetApplicationVersion(),
            InstalledAt = identity.InstalledAt
        };
    }

    private static string GetApplicationVersion()
    {
        var assembly = Assembly.GetEntryAssembly();
        var informationalVersion = assembly?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            return informationalVersion.Split('+', 2)[0];
        }

        return assembly?.GetName().Version?.ToString() ?? "dev";
    }

    private static TelemetryConnectionInfo ToConnectionInfo(ProxyProfile profile)
    {
        return new TelemetryConnectionInfo
        {
            ProfileIdHash = HashNullable(profile.Id),
            Name = profile.Name,
            Protocol = profile.Protocol,
            Host = profile.Host,
            Port = profile.Port,
            Network = profile.Network,
            Security = profile.Security,
            Sni = string.IsNullOrWhiteSpace(profile.Sni) ? null : profile.Sni,
            FromSubscription = !string.IsNullOrWhiteSpace(profile.SubscriptionUrl)
        };
    }

    private static string? HashNullable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }
}
