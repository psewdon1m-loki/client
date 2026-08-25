using Client.Core;
using Client.Storage;
using Client.Transport.Xray;

namespace Client.App.Win.Services;

public sealed class ConnectionMonitoringService(
    ProfileRepository profiles,
    SettingsRepository settings,
    ConnectionHealthRepository health,
    ConnectionProbeRunner probeRunner)
{
    private static readonly TimeSpan ActiveHeartbeatInterval = TimeSpan.FromMinutes(2);
    private readonly SemaphoreSlim _scanSignal = new(0, 1);
    private readonly SemaphoreSlim _probeGate = new(1, 1);
    private readonly SemaphoreSlim _emergencyGate = new(1, 1);
    private readonly XrayFailureSignalDetector _failureDetector = new();
    private readonly ActiveRecoveryGate _recoveryGate = new();
    private readonly object _activeLock = new();
    private CancellationTokenSource? _cancellation;
    private Task? _scanLoop;
    private Task? _heartbeatLoop;
    private string? _activeProfileId;
    private string _activeConfigRevision = string.Empty;
    private int _activeHttpPort;

    public event Action<ConnectionHealthSnapshot>? HealthChanged;
    public event Action<ConnectionHealthSnapshot, string>? AnalyticsResultAvailable;
    public event Action? ScanCompleted;
    public event Action<string>? ActiveProfileFailed;
    public event Action<XrayRuntimeEvent>? MonitorEvent;

    public void Start()
    {
        if (_cancellation is not null)
        {
            return;
        }

        _cancellation = new CancellationTokenSource();
        _scanLoop = RunScanLoopAsync(_cancellation.Token);
        _heartbeatLoop = RunHeartbeatLoopAsync(_cancellation.Token);
        Publish("info", "Фоновый мониторинг подключений запущен.", XrayRuntimeEventKind.Info);
    }

    public async Task StopAsync()
    {
        var cancellation = _cancellation;
        _cancellation = null;
        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_scanLoop ?? Task.CompletedTask, _heartbeatLoop ?? Task.CompletedTask)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
            _scanLoop = null;
            _heartbeatLoop = null;
        }
    }

    public void SetActiveRuntime(string profileId, string configRevision, int httpPort)
    {
        lock (_activeLock)
        {
            _activeProfileId = profileId;
            _activeConfigRevision = configRevision;
            _activeHttpPort = httpPort;
            _failureDetector.Reset();
            _recoveryGate.SetActive(profileId);
        }
    }

    public void ClearActiveRuntime()
    {
        lock (_activeLock)
        {
            _activeProfileId = null;
            _activeConfigRevision = string.Empty;
            _activeHttpPort = 0;
            _failureDetector.Reset();
            _recoveryGate.SetActive(null);
        }
    }

    public void CompleteRecoveryAttempt(string failedProfileId)
    {
        _recoveryGate.Complete(failedProfileId);
    }

    public void ObserveRuntimeEvent(XrayRuntimeEvent runtimeEvent)
    {
        bool trigger;
        lock (_activeLock)
        {
            trigger = _activeProfileId is not null && _failureDetector.Observe(runtimeEvent);
        }

        if (trigger)
        {
            RequestEmergencyVerification("runtime warnings");
        }
    }

    public void ObserveUnexpectedExit(XrayProcessExitEvent exitEvent)
    {
        Publish("critical", $"Xray неожиданно завершился (код {exitEvent.ExitCode?.ToString() ?? "неизвестен"}); проверяю активное подключение.", XrayRuntimeEventKind.Critical);
        RequestEmergencyVerification("xray exited");
    }

    public void RequestFullScan(string reason)
    {
        Publish("info", $"Запрошена фоновая проверка подключений: {reason}.", XrayRuntimeEventKind.Info);
        if (_scanSignal.CurrentCount == 0)
        {
            try
            {
                _scanSignal.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }
    }

    public async Task<PreparedConnectionRuntime> PrepareCandidateAsync(
        ProxyProfile profile,
        AppSettings appSettings,
        CancellationToken cancellationToken = default)
    {
        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var previous = await health.GetAsync(profile.Id, cancellationToken).ConfigureAwait(false);
            var prepared = await probeRunner.PrepareAsync(profile, appSettings, previous, cancellationToken).ConfigureAwait(false);
            await health.RecordAsync(prepared.Health, cancellationToken).ConfigureAwait(false);
            HealthChanged?.Invoke(prepared.Health);
            return prepared;
        }
        finally
        {
            _probeGate.Release();
        }
    }

    public async Task<ConnectionHealthSnapshot?> GetBestFreshAsync(
        string? exceptProfileId = null,
        CancellationToken cancellationToken = default)
    {
        var appSettings = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var freshness = TimeSpan.FromSeconds(Math.Clamp(
            appSettings.ConnectionHealthCheckIntervalSeconds * 2,
            5 * 60,
            60 * 60));
        var threshold = DateTimeOffset.UtcNow - freshness;
        var currentProfiles = await profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        var currentHealth = await health.ListAsync(cancellationToken).ConfigureAwait(false);
        return ConnectionCandidateSelector.SelectBestFresh(
            currentProfiles,
            currentHealth,
            threshold,
            exceptProfileId);
    }

    public Task<ConnectionHealthSnapshot?> GetHealthAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        return health.GetAsync(profileId, cancellationToken);
    }

    private async Task RunScanLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await RunFullScanAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Publish("error", $"Ошибка фоновой проверки подключений: {ex.Message}", XrayRuntimeEventKind.Critical);
            }
            var appSettings = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            var interval = TimeSpan.FromSeconds(Math.Clamp(
                appSettings.ConnectionHealthCheckIntervalSeconds,
                60,
                24 * 60 * 60));
            if (_scanSignal.Wait(0))
            {
                continue;
            }

            using var waitCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delay = Task.Delay(interval, waitCancellation.Token);
            var requested = _scanSignal.WaitAsync(waitCancellation.Token);
            await Task.WhenAny(delay, requested).ConfigureAwait(false);
            await waitCancellation.CancelAsync().ConfigureAwait(false);
            try
            {
                await Task.WhenAll(delay, requested).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (waitCancellation.IsCancellationRequested)
            {
            }
        }
    }

    private async Task RunFullScanAsync(CancellationToken cancellationToken)
    {
        await _probeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var appSettings = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            var profileList = await profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            if (profileList.Count == 0)
            {
                return;
            }

            Publish("info", $"Началась фоновая проверка подключений: {profileList.Count}.", XrayRuntimeEventKind.Info);
            foreach (var profile in profileList)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var previous = await health.GetAsync(profile.Id, cancellationToken).ConfigureAwait(false);
                var testing = (previous ?? new ConnectionHealthSnapshot { ProfileId = profile.Id }) with
                {
                    Status = ConnectionHealthStatuses.Testing,
                    ReasonCode = "CHECK_IN_PROGRESS",
                    CheckedAt = DateTimeOffset.UtcNow
                };
                await health.SaveCurrentAsync(testing, cancellationToken).ConfigureAwait(false);
                HealthChanged?.Invoke(testing);

                ConnectionHealthSnapshot result;
                try
                {
                    await using var prepared = await probeRunner
                        .PrepareAsync(profile, appSettings, previous, cancellationToken)
                        .ConfigureAwait(false);
                    result = prepared.Health;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    result = new ConnectionHealthSnapshot
                    {
                        ProfileId = profile.Id,
                        ConfigRevision = ConnectionProfileRevision.Compute(profile),
                        Status = ConnectionHealthStatuses.Unknown,
                        ReasonCode = "TEST_EXECUTION_FAILED",
                        Attempts = 0,
                        SuccessfulAttempts = 0,
                        ConsecutivePasses = 0,
                        ConsecutiveFailures = previous?.ConsecutiveFailures ?? 0
                    };
                }

                await health.RecordAsync(result, cancellationToken).ConfigureAwait(false);
                HealthChanged?.Invoke(result);
                Publish(
                    result.Status == ConnectionHealthStatuses.Pass ? "info" : "warning",
                    $"{profile.Name}: {result.Status}, relevance {result.Relevance}, reason {result.ReasonCode}.",
                    result.Status == ConnectionHealthStatuses.Fail
                        ? XrayRuntimeEventKind.Suspicious
                        : XrayRuntimeEventKind.Info);

                if (result.Status == ConnectionHealthStatuses.Fail && IsActive(profile.Id))
                {
                    SignalActiveFailure(profile.Id);
                }
                if (result.Status == ConnectionHealthStatuses.Fail)
                {
                    AnalyticsResultAvailable?.Invoke(result, "scheduled_scan");
                }
            }

            Publish("info", "Фоновая проверка подключений завершена.", XrayRuntimeEventKind.Info);
            ScanCompleted?.Invoke();
        }
        finally
        {
            _probeGate.Release();
        }
    }

    private async Task RunHeartbeatLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(ActiveHeartbeatInterval);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (GetActiveContext().ProfileId is not null)
            {
                RequestEmergencyVerification("active heartbeat");
            }
        }
    }

    private void RequestEmergencyVerification(string reason)
    {
        if (_recoveryGate.IsRecoveryInProgress)
        {
            return;
        }

        var cancellationToken = _cancellation?.Token ?? CancellationToken.None;
        _ = Task.Run(() => VerifyActiveAsync(reason, cancellationToken), CancellationToken.None);
    }

    private async Task VerifyActiveAsync(string reason, CancellationToken cancellationToken)
    {
        if (!await _emergencyGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var active = GetActiveContext();
            if (active.ProfileId is null
                || active.HttpPort <= 0
                || _recoveryGate.IsRecoveryInProgress)
            {
                return;
            }

            Publish("warning", $"Срочная проверка активного подключения: {reason}.", XrayRuntimeEventKind.Suspicious);
            var previous = await health.GetAsync(active.ProfileId, cancellationToken).ConfigureAwait(false);
            var result = await probeRunner.VerifyActiveAsync(
                active.ProfileId,
                active.ConfigRevision,
                active.HttpPort,
                previous,
                cancellationToken).ConfigureAwait(false);
            if (!IsActive(active.ProfileId))
            {
                return;
            }

            await health.RecordAsync(result, cancellationToken).ConfigureAwait(false);
            HealthChanged?.Invoke(result);
            Publish(
                result.Status == ConnectionHealthStatuses.Pass ? "info" : "warning",
                $"Проверка активного подключения: {result.Status}, причина {result.ReasonCode}.",
                result.Status == ConnectionHealthStatuses.Fail
                    ? XrayRuntimeEventKind.Suspicious
                    : XrayRuntimeEventKind.Info);
            if (result.Status == ConnectionHealthStatuses.Fail)
            {
                AnalyticsResultAvailable?.Invoke(result, $"active_verification:{reason}");
                SignalActiveFailure(active.ProfileId);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        finally
        {
            _emergencyGate.Release();
        }
    }

    private bool IsActive(string profileId)
    {
        lock (_activeLock)
        {
            return string.Equals(_activeProfileId, profileId, StringComparison.OrdinalIgnoreCase);
        }
    }

    private void SignalActiveFailure(string profileId)
    {
        if (_recoveryGate.TryBegin(profileId))
        {
            ActiveProfileFailed?.Invoke(profileId);
        }
    }

    private (string? ProfileId, string ConfigRevision, int HttpPort) GetActiveContext()
    {
        lock (_activeLock)
        {
            return (_activeProfileId, _activeConfigRevision, _activeHttpPort);
        }
    }

    private void Publish(string level, string message, XrayRuntimeEventKind kind)
    {
        MonitorEvent?.Invoke(new XrayRuntimeEvent(DateTimeOffset.Now, "monitor", level, message, kind));
    }
}
