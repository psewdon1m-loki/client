using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Client.Core;
using Client.Platform.Windows;
using Client.Profiles;
using Client.Routing;
using Client.Storage;
using Client.Telemetry;
using Client.Transport.Xray;
using Client.Updater;

namespace Client.App.Win.Services;

public sealed class ClientController
{
    private readonly AppPaths _paths = AppPaths.CreateDefault();
    private readonly ClientDatabase _database;
    private readonly ProfileRepository _profiles;
    private readonly SettingsRepository _settings;
    private readonly ConnectionHealthRepository _connectionHealth;
    private readonly LastKnownGoodConfigStore _lastKnownGood;
    private readonly VlessParser _vlessParser = new();
    private readonly SubscriptionParser _subscriptionParser = new();
    private readonly OzonDirectRuleProvider _ozonProvider = new();
    private readonly RuleSetProvider _ruleSetProvider = new();
    private readonly XrayConfigRenderer _renderer = new();
    private readonly XrayConfigValidator _validator = new();
    private XrayProcessManager _xray = new();
    private readonly SystemProxyService _proxy = new();
    private readonly ProxyConnectivityVerifier _connectivityVerifier = new();
    private readonly BrowserProxyCompatibilityService _browserProxyCompatibility = new();
    private readonly ServiceTrafficProxy _serviceTrafficProxy = new();
    private readonly HttpClient _updateStateHttpClient;
    private readonly GeoAssetUpdater _geoUpdater;
    private readonly UpdateService _updateService;
    private readonly SemaphoreSlim _operationLock = new(1, 1);
    private readonly SemaphoreSlim _updateCheckLock = new(1, 1);
    private readonly SemaphoreSlim _subscriptionRefreshLock = new(1, 1);
    private readonly TelemetryService _telemetry;
    private readonly SimpleFileLogger _logger;
    private readonly ConnectionMonitoringService _monitoring;
    private readonly FullAnalyticsService _fullAnalytics;
    private readonly object _journalLock = new();
    private readonly object _updateLoopStateLock = new();
    private readonly Queue<XrayRuntimeEvent> _connectionJournal = new();
    private SystemProxyState? _previousProxyState;
    private string? _lastGeneratedConfig;
    private string? _activeRuntimeDirectory;
    private string? _activeProfileId;
    private string _activeConfigRevision = string.Empty;
    private DateTimeOffset? _activeProfileSince;
    private int _activeSocksPort;
    private int _activeHttpPort;
    private CancellationTokenSource? _geoLoopCancellation;
    private Task? _geoLoop;
    private CancellationTokenSource? _updateLoopCancellation;
    private Task? _updateLoop;
    private CancellationTokenSource? _subscriptionLoopCancellation;
    private Task? _subscriptionLoop;
    private int _operationGeneration;

    public ClientController()
    {
        _ = _proxy.DisableLokiLocalHttpProxy();
        _geoUpdater = new GeoAssetUpdater(CreateServiceHttpClient(TimeSpan.FromSeconds(60)));
        _updateService = new UpdateService(CreateServiceHttpClient(TimeSpan.FromSeconds(60)));
        _updateStateHttpClient = CreateServiceHttpClient(TimeSpan.FromSeconds(10));
        _database = new ClientDatabase(_paths.DatabasePath);
        _profiles = new ProfileRepository(_database);
        _settings = new SettingsRepository(_database);
        _connectionHealth = new ConnectionHealthRepository(_database);
        _lastKnownGood = new LastKnownGoodConfigStore(_paths.LastKnownGoodConfigPath);
        _logger = new SimpleFileLogger(_paths);
        _telemetry = new TelemetryService(
            _paths,
            new TelemetryTransport(CreateServiceHttpClient(TimeSpan.FromSeconds(15))),
            new NetworkTrafficSampler());
        _fullAnalytics = new FullAnalyticsService(_paths, _profiles, _telemetry, _logger);
        _telemetry.CommandReceived += HandleTelemetryCommandAsync;
        _monitoring = new ConnectionMonitoringService(
            _profiles,
            _settings,
            _connectionHealth,
            new ConnectionProbeRunner(_paths, _renderer, _validator, _ruleSetProvider, _ozonProvider));
        _monitoring.MonitorEvent += AppendConnectionJournal;
        _monitoring.AnalyticsResultAvailable += (result, source) =>
            _ = RunBackgroundAsync(
                () => _telemetry.RecordFailAnalyticsAsync(result, source, CancellationToken.None),
                "queue fail analytics");
        _monitoring.ActiveProfileFailed += profileId =>
            _ = RunBackgroundAsync(async () =>
            {
                try
                {
                    await HandleActiveProfileFailureAsync(profileId).ConfigureAwait(false);
                }
                finally
                {
                    _monitoring.CompleteRecoveryAttempt(profileId);
                }
            }, "automatic connection recovery");
        _monitoring.ScanCompleted += () =>
            _ = RunBackgroundAsync(EvaluateAutomaticRotationAsync, "automatic connection evaluation");
        AttachActiveRuntime(_xray);
    }

    public AppPaths Paths => _paths;
    public ConnectionSnapshot Snapshot { get; private set; } = new();
    public event Action? ProfilesChanged;
    public event Action<string>? ActiveProfileChanged;
    public event Action<SubscriptionReminder>? SubscriptionReminderDue;
    public event Action<XrayRuntimeEvent>? ConnectionJournalChanged;
    public event Action<ConnectionSnapshot>? SnapshotChanged;

    public string? RunningProfileId => Volatile.Read(ref _activeProfileId);

    private HttpClient CreateServiceHttpClient(TimeSpan timeout, bool allowInvalidTls = false)
    {
        var handler = new HttpClientHandler
        {
            UseProxy = true,
            Proxy = _serviceTrafficProxy
        };

        if (allowInvalidTls)
        {
            handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
        }

        return new HttpClient(handler)
        {
            Timeout = timeout
        };
    }

    public void ResetErrorState()
    {
        if (Snapshot.State == ConnectionStates.Error)
        {
            Snapshot = Snapshot with
            {
                State = ConnectionStates.Disconnected,
                LastError = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        _database.Initialize();
        new AssetBootstrapper(_paths).EnsureRuntimeAssets();
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        await CleanupStaleRuntimeAsync(settings, cancellationToken).ConfigureAwait(false);
        DeleteObsoleteXrayLogFiles();
        await CleanupBrowserProxyCompatibilityAsync(cancellationToken).ConfigureAwait(false);
        var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        _telemetry.UpdateContext(settings, profiles);
        await _telemetry.ConfigureAsync(settings.LogsConsent, cancellationToken).ConfigureAwait(false);
        await _fullAnalytics.ConfigureAsync(settings.AdvancedAnalyticsEnabled, cancellationToken).ConfigureAwait(false);
        StartGeoAssetLoop();
        ConfigureAutoUpdateLoop(settings.AutoUpdateRules);
        StartSubscriptionRefreshLoop();
        _monitoring.Start();
        _ = RunBackgroundAsync(
            () => _telemetry.ReportContextChangedAsync(CancellationToken.None),
            "startup telemetry context");
        _ = RecordTelemetryStatusInBackground(Snapshot, "startup telemetry status");
        await _logger.InfoAsync(
            $"Cake Proxy VPN start up | {AppContext.BaseDirectory} | {Environment.OSVersion.VersionString}",
            cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<ProxyProfile>> ListProfilesAsync(CancellationToken cancellationToken = default)
    {
        return _profiles.ListAsync(cancellationToken);
    }

    public async Task<AppSettings> LoadSettingsAsync(CancellationToken cancellationToken = default)
    {
        return await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
    }

    public IReadOnlyList<XrayRuntimeEvent> GetConnectionJournal()
    {
        lock (_journalLock)
        {
            return _connectionJournal.ToArray();
        }
    }

    public async Task<string> GetClientDisplayIdAsync(CancellationToken cancellationToken = default)
    {
        var identity = await TelemetryIdentity
            .LoadOrCreateAsync(Path.Combine(_paths.DataDirectory, "telemetry"), cancellationToken)
            .ConfigureAwait(false);
        return identity.DisplayId;
    }

    public async Task SaveSettingsAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        var previous = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        await _settings.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
        var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        _telemetry.UpdateContext(settings, profiles);
        _ = RunBackgroundAsync(
            () => ConfigureAndReportTelemetryAsync(settings.LogsConsent),
            "settings telemetry update");
        ConfigureAutoUpdateLoop(settings.AutoUpdateRules);
        if (settings.AdvancedAnalyticsEnabled != previous.AdvancedAnalyticsEnabled)
        {
            await _fullAnalytics.ConfigureAsync(settings.AdvancedAnalyticsEnabled, cancellationToken).ConfigureAwait(false);
        }
        if (settings.AutomaticConnectionRotation && !previous.AutomaticConnectionRotation)
        {
            _monitoring.RequestFullScan("automatic rotation enabled");
            _ = RunBackgroundAsync(EvaluateAutomaticRotationAsync, "automatic connection evaluation");
        }
    }

    public async Task SetActiveProfileAsync(string? profileId, CancellationToken cancellationToken = default)
    {
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (settings.AutomaticConnectionRotation)
        {
            return;
        }
        await _settings.SaveAsync(settings with { ActiveProfileId = profileId }, cancellationToken).ConfigureAwait(false);
        await RefreshTelemetryContextAsync(cancellationToken).ConfigureAwait(false);
        _ = RunBackgroundAsync(
            () => _telemetry.ReportContextChangedAsync(CancellationToken.None),
            "active profile telemetry update");
    }

    public async Task DeleteProfileAsync(string profileId, CancellationToken cancellationToken = default)
    {
        await _profiles.DeleteAsync(profileId, cancellationToken).ConfigureAwait(false);
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (settings.ActiveProfileId == profileId)
        {
            await _settings.SaveAsync(settings with { ActiveProfileId = null }, cancellationToken).ConfigureAwait(false);
        }

        await RefreshTelemetryContextAsync(cancellationToken).ConfigureAwait(false);
        _ = RunBackgroundAsync(
            () => _telemetry.ReportContextChangedAsync(CancellationToken.None),
            "delete profile telemetry update");
        _monitoring.RequestFullScan("connection removed");
    }

    public async Task<OperationResult<IReadOnlyList<ProxyProfile>>> ImportAsync(string input, CancellationToken cancellationToken = default)
    {
        if (input.TrimStart().StartsWith("vless://", StringComparison.OrdinalIgnoreCase))
        {
            return await ImportDirectVlessAsync(input, cancellationToken).ConfigureAwait(false);
        }

        return await ImportPasarGuardSubscriptionAsync(input, cancellationToken).ConfigureAwait(false);
    }

    public async Task<OperationResult<IReadOnlyList<ProxyProfile>>> ImportDirectVlessAsync(
        string input,
        CancellationToken cancellationToken = default)
    {
        var parsed = _subscriptionParser.ParseDirectContent(input);
        if (parsed.Count == 0)
        {
            return OperationResult<IReadOnlyList<ProxyProfile>>.Fail("В буфере нет корректных VLESS-ссылок.");
        }

        foreach (var profile in parsed)
        {
            await _profiles.UpsertAsync(profile, cancellationToken).ConfigureAwait(false);
        }

        await CompleteProfileImportAsync(parsed, cancellationToken).ConfigureAwait(false);
        await _logger.InfoAsync($"Imported direct VLESS profiles: {parsed.Count}.", cancellationToken).ConfigureAwait(false);
        return OperationResult<IReadOnlyList<ProxyProfile>>.Ok(parsed, $"Добавлено VLESS-подключений: {parsed.Count}.");
    }

    public async Task<OperationResult<IReadOnlyList<ProxyProfile>>> ImportPasarGuardSubscriptionAsync(
        string input,
        CancellationToken cancellationToken = default)
    {
        var url = input.Trim();

        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        using var importHttpClient = CreateServiceHttpClient(
            TimeSpan.FromSeconds(60), settings.AllowInvalidSubscriptionTls);
        var fetched = await new SubscriptionClient(importHttpClient)
            .FetchAsync(url, cancellationToken, ProfileSourceKinds.PasarGuard)
            .ConfigureAwait(false);
        if (!fetched.Success || fetched.Value is null)
        {
            return fetched;
        }

        await _profiles.ReplaceSubscriptionAsync(url, fetched.Value, cancellationToken).ConfigureAwait(false);
        await CompleteProfileImportAsync(fetched.Value, cancellationToken).ConfigureAwait(false);
        await _logger.InfoAsync($"Imported PasarGuard subscription profiles: {fetched.Value.Count}.", cancellationToken).ConfigureAwait(false);
        return OperationResult<IReadOnlyList<ProxyProfile>>.Ok(fetched.Value, "Подписка PasarGuard импортирована.");
    }

    public async Task<OperationResult<IReadOnlyList<ProxyProfile>>> ImportManagedSubscriptionAsync(
        string input,
        CancellationToken cancellationToken = default)
    {
        var url = input.Trim();
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        using var importHttpClient = CreateServiceHttpClient(
            TimeSpan.FromSeconds(30), settings.AllowInvalidSubscriptionTls);
        var fetched = await new SubscriptionClient(importHttpClient)
            .FetchManagedAsync(url, cancellationToken)
            .ConfigureAwait(false);
        if (!fetched.Success || fetched.Value is null)
        {
            return OperationResult<IReadOnlyList<ProxyProfile>>.Fail(fetched.Message);
        }

        await _profiles.ReplaceSubscriptionAsync(url, fetched.Value.Profiles, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(settings.ManagedSubscriptionUrl))
        {
            settings = settings with { ManagedSubscriptionUrl = url };
            await _settings.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
        }
        await CompleteProfileImportAsync(fetched.Value.Profiles, cancellationToken).ConfigureAwait(false);
        await EvaluateSubscriptionReminderAsync(fetched.Value, url, cancellationToken).ConfigureAwait(false);
        await _logger.InfoAsync($"Imported managed subscription profiles: {fetched.Value.Profiles.Count}.", cancellationToken).ConfigureAwait(false);
        return OperationResult<IReadOnlyList<ProxyProfile>>.Ok(
            fetched.Value.Profiles,
            "Кастомная подписка Cake импортирована.");
    }

    private async Task CompleteProfileImportAsync(
        IReadOnlyList<ProxyProfile> imported,
        CancellationToken cancellationToken)
    {
        var currentSettings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(currentSettings.ActiveProfileId) && imported.Count > 0)
        {
            await _settings.SaveAsync(
                currentSettings with { ActiveProfileId = imported[0].Id },
                cancellationToken).ConfigureAwait(false);
        }

        await RefreshTelemetryContextAsync(cancellationToken).ConfigureAwait(false);
        ProfilesChanged?.Invoke();
        _ = RunBackgroundAsync(
            () => _telemetry.ReportContextChangedAsync(CancellationToken.None),
            "import profile telemetry update");
        _monitoring.RequestFullScan("connection list changed");
    }

    public async Task<OperationResult> InitializeManagedConnectionAsync(CancellationToken cancellationToken = default)
    {
        var requestedSettings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (!requestedSettings.ManagedConnectionRequested)
        {
            await _settings.SaveAsync(
                requestedSettings with { ManagedConnectionRequested = true },
                cancellationToken).ConfigureAwait(false);
        }

        try
        {
            var connection = await _telemetry.InitializeManagedConnectionAsync(cancellationToken).ConfigureAwait(false);
            if (!Uri.TryCreate(connection.SubscriptionUrl, UriKind.Absolute, out _))
            {
                return OperationResult.Fail("Watcher returned an invalid subscription URL.");
            }

            var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            settings = settings with
            {
                ManagedSubscriptionUrl = connection.SubscriptionUrl,
                ConnectionUpdateIntervalSeconds = (int)_telemetry.ContactInterval.TotalSeconds
            };
            await _settings.SaveAsync(settings, cancellationToken).ConfigureAwait(false);

            var refresh = await RefreshSubscriptionsNowAsync(cancellationToken).ConfigureAwait(false);
            await _logger.InfoAsync(
                $"Managed connection initialized | id={connection.ConnectionId} | profiles={connection.Count}.",
                cancellationToken).ConfigureAwait(false);
            return refresh.Success
                ? OperationResult.Ok("Подключение создано и получено от панели.")
                : OperationResult.Ok("Подключение создано; повторная загрузка будет выполнена автоматически.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            await _logger.ErrorAsync($"Managed connection initialization failed: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            return OperationResult.Fail("Не удалось создать подключение через панель.");
        }
    }

    public async Task<OperationResult> RefreshSubscriptionsNowAsync(CancellationToken cancellationToken = default)
    {
        await _subscriptionRefreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            var activeProfileId = settings.ActiveProfileId;
            try
            {
                await _telemetry.EnsureEnrolledAsync(cancellationToken).ConfigureAwait(false);
                settings = settings with { ConnectionUpdateIntervalSeconds = (int)_telemetry.ContactInterval.TotalSeconds };
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                await _logger.InfoAsync($"Watcher interval refresh skipped: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            }
            await _settings.SaveAsync(settings, cancellationToken).ConfigureAwait(false);

            var existingProfiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            var subscriptionUrls = existingProfiles
                .Where(profile => string.Equals(
                    profile.SourceKind,
                    ProfileSourceKinds.Watcher,
                    StringComparison.OrdinalIgnoreCase))
                .Select(profile => profile.SubscriptionUrl)
                .Append(settings.ManagedSubscriptionUrl)
                .Where(url => !string.IsNullOrWhiteSpace(url))
                .Select(url => url!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (subscriptionUrls.Length == 0)
            {
                await _settings.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
                return OperationResult.Fail("Нет подключения панели для проверки.");
            }

            using var subscriptionHttpClient = CreateServiceHttpClient(
                TimeSpan.FromSeconds(30), settings.AllowInvalidSubscriptionTls);
            var client = new SubscriptionClient(subscriptionHttpClient);
            var successfulUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var updatedProfiles = 0;
            foreach (var subscriptionUrl in subscriptionUrls)
            {
                try
                {
                    var fetched = await client.FetchManagedAsync(subscriptionUrl, cancellationToken).ConfigureAwait(false);
                    if (!fetched.Success || fetched.Value is null)
                    {
                        await _logger.InfoAsync(
                            $"Subscription refresh preserved last-good data | url={subscriptionUrl} | {fetched.Message}",
                            cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    await _profiles.ReplaceSubscriptionAsync(
                        subscriptionUrl,
                        fetched.Value.Profiles,
                        cancellationToken).ConfigureAwait(false);
                    await EvaluateSubscriptionReminderAsync(
                        fetched.Value,
                        subscriptionUrl,
                        cancellationToken).ConfigureAwait(false);
                    successfulUrls.Add(subscriptionUrl);
                    updatedProfiles += fetched.Value.Profiles.Count;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
                {
                    await _logger.InfoAsync(
                        $"Subscription refresh preserved last-good data | url={subscriptionUrl} | {ex.Message}",
                        CancellationToken.None).ConfigureAwait(false);
                }
            }

            if (successfulUrls.Count == 0)
            {
                return OperationResult.Fail("Панель недоступна. Сохранены последние рабочие подключения.");
            }

            settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            var currentProfiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            if (currentProfiles.All(profile => profile.Id != settings.ActiveProfileId))
            {
                settings = settings with { ActiveProfileId = currentProfiles.FirstOrDefault()?.Id };
            }
            settings = settings with { LastConnectionUpdateAt = DateTimeOffset.UtcNow };
            await _settings.SaveAsync(settings, cancellationToken).ConfigureAwait(false);
            _telemetry.UpdateContext(settings, currentProfiles);
            ProfilesChanged?.Invoke();
            _monitoring.RequestFullScan("subscriptions refreshed");

            var activeWasUpdated = existingProfiles.Any(profile =>
                profile.Id == activeProfileId
                && profile.SubscriptionUrl is not null
                && successfulUrls.Contains(profile.SubscriptionUrl));
            if (Snapshot.State == ConnectionStates.Connected && activeWasUpdated)
            {
                await DisconnectAsync(cancellationToken).ConfigureAwait(false);
                await ConnectAsync(settings.ActiveProfileId, cancellationToken).ConfigureAwait(false);
            }

            return OperationResult.Ok($"Подключения обновлены: {updatedProfiles}.");
        }
        finally
        {
            _subscriptionRefreshLock.Release();
        }
    }

    private async Task EvaluateSubscriptionReminderAsync(
        ManagedSubscriptionSnapshot subscription,
        string subscriptionUrl,
        CancellationToken cancellationToken)
    {
        if (!subscription.TrackSubscription)
        {
            return;
        }

        var today = DateOnly.FromDateTime(DateTime.Now);
        if (!SubscriptionRenewalSchedule.IsDueOn(subscription.SubscriptionRenewalDate, today))
        {
            return;
        }

        var monthKey = $"{today:yyyy-MM}";
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (settings.SubscriptionReminderMonths.TryGetValue(subscription.ConnectionId, out var notifiedMonth)
            && string.Equals(notifiedMonth, monthKey, StringComparison.Ordinal))
        {
            return;
        }

        var notificationMonths = new Dictionary<string, string>(
            settings.SubscriptionReminderMonths,
            StringComparer.OrdinalIgnoreCase)
        {
            [subscription.ConnectionId] = monthKey
        };
        await _settings.SaveAsync(
            settings with { SubscriptionReminderMonths = notificationMonths },
            cancellationToken).ConfigureAwait(false);
        SubscriptionReminderDue?.Invoke(new SubscriptionReminder(
            subscription.ConnectionId,
            subscription.SubscriptionRenewalDate,
            subscriptionUrl));
    }

    private async Task CheckManagedSubscriptionRemindersAsync(
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        var subscriptionUrls = profiles
            .Where(profile => string.Equals(
                profile.SourceKind,
                ProfileSourceKinds.Watcher,
                StringComparison.OrdinalIgnoreCase))
            .Select(profile => profile.SubscriptionUrl)
            .Append(settings.ManagedSubscriptionUrl)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => url!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (subscriptionUrls.Length == 0)
        {
            return;
        }

        using var subscriptionHttpClient = CreateServiceHttpClient(
            TimeSpan.FromSeconds(30),
            settings.AllowInvalidSubscriptionTls);
        var client = new SubscriptionClient(subscriptionHttpClient);
        foreach (var subscriptionUrl in subscriptionUrls)
        {
            try
            {
                var fetched = await client.FetchManagedAsync(subscriptionUrl, cancellationToken).ConfigureAwait(false);
                if (fetched.Success && fetched.Value is not null)
                {
                    await EvaluateSubscriptionReminderAsync(
                        fetched.Value,
                        subscriptionUrl,
                        cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or JsonException)
            {
                await _logger.InfoAsync(
                    $"Subscription reminder check skipped | url={subscriptionUrl} | {ex.Message}",
                    CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    public async Task<OperationResult> ConnectAsync(string? profileId = null, CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ConnectCoreAsync(profileId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task<OperationResult> ConnectCoreAsync(string? profileId = null, CancellationToken cancellationToken = default)
    {
        if (Snapshot.State == ConnectionStates.Connected)
        {
            return OperationResult.Ok("Already connected.");
        }

        var operationGeneration = Interlocked.Increment(ref _operationGeneration);
        _ = RunBackgroundAsync(
            () => PrepareBrowserProxyCompatibilityAsync(CancellationToken.None),
            "browser proxy compatibility");
        Snapshot = Snapshot with { State = ConnectionStates.Connecting, LastError = null, UpdatedAt = DateTimeOffset.UtcNow };
        SnapshotChanged?.Invoke(Snapshot);
        _ = RecordTelemetryStatusInBackground(Snapshot, "connecting telemetry");
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        _telemetry.UpdateContext(settings, profiles);
        await _logger.InfoAsync(
            $"Connect requested | profiles={profiles.Count} | routing={settings.RoutingMode} | socks={settings.SocksPort} | http={settings.HttpPort}",
            cancellationToken).ConfigureAwait(false);
        if (profiles.Count == 0)
        {
            Snapshot = Snapshot with { State = ConnectionStates.Error, LastError = "no connections" };
            await _telemetry.RecordStatusAsync(Snapshot, cancellationToken).ConfigureAwait(false);
            return OperationResult.Fail("no connections");
        }

        ConnectionHealthSnapshot? automaticChoice = null;
        if (settings.AutomaticConnectionRotation)
        {
            automaticChoice = await _monitoring.GetBestFreshAsync(cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        var activeProfile = settings.AutomaticConnectionRotation
            ? profiles.FirstOrDefault(profile => profile.Id == automaticChoice?.ProfileId)
              ?? profiles.FirstOrDefault(profile => profile.Id == settings.ActiveProfileId)
              ?? profiles.FirstOrDefault()
            : !string.IsNullOrWhiteSpace(profileId)
                ? profiles.FirstOrDefault(profile => profile.Id == profileId)
                : profiles.FirstOrDefault(profile => profile.Id == settings.ActiveProfileId) ?? profiles.FirstOrDefault();

        if (activeProfile is null)
        {
            Snapshot = Snapshot with { State = ConnectionStates.Error, LastError = "Нет профилей для подключения." };
            await _telemetry.RecordStatusAsync(Snapshot, cancellationToken).ConfigureAwait(false);
            return OperationResult.Fail("Сначала добавьте VLESS профиль или subscription URL.");
        }

        await _logger.InfoAsync(
            $"Active profile resolved | requested={profileId ?? "<settings>"} | settingsActive={settings.ActiveProfileId ?? "<none>"} | id={activeProfile.Id} | name={activeProfile.Name} | host={activeProfile.Host}:{activeProfile.Port}",
            cancellationToken).ConfigureAwait(false);

        _ = RunBackgroundAsync(VerifyTelemetryAsync, "telemetry verification");

        var effectiveSettings = EnsureAvailablePorts(settings);
        if (effectiveSettings.SocksPort != settings.SocksPort || effectiveSettings.HttpPort != settings.HttpPort)
        {
            await _logger.InfoAsync(
                $"Local ports changed because defaults were busy. socks={effectiveSettings.SocksPort}, http={effectiveSettings.HttpPort}.",
                cancellationToken).ConfigureAwait(false);
        }

        var geoOptions = new GeoAssetOptions { GeoDirectory = _paths.RuntimeDirectory };
        if (HasUsableGeoAssets(geoOptions.GeoDirectory))
        {
            _ = RunBackgroundAsync(
                () => RefreshGeoAssetsAsync(geoOptions, CancellationToken.None),
                "geo asset refresh");
        }
        else
        {
            await RefreshGeoAssetsAsync(geoOptions, cancellationToken).ConfigureAwait(false);
        }

        var ozonRule = _ozonProvider.LoadOrDefault(Path.Combine(_paths.OverridesDirectory, "ozon.direct.json"));
        var ruleSet = _ruleSetProvider.LoadRuleSetOrDefault(_paths.RuleSetsDirectory, effectiveSettings.RoutingMode, ozonRule);

        var config = _renderer.Render(
            activeProfile,
            effectiveSettings,
            ruleSet.Rules,
            ruleSet.DomainStrategy);
        var validation = _validator.ValidateJson(config);
        if (!validation.Success)
        {
            Snapshot = Snapshot with { State = ConnectionStates.Error, LastError = validation.Message };
            await _telemetry.RecordStatusAsync(Snapshot, cancellationToken).ConfigureAwait(false);
            return validation;
        }

        var configPath = Path.Combine(_paths.RuntimeDirectory, "config.json");
        await File.WriteAllTextAsync(configPath, config, cancellationToken).ConfigureAwait(false);
        _lastGeneratedConfig = config;
        await _logger.InfoAsync(
            $"Xray config rendered | profile={activeProfile.Name} | host={activeProfile.Host}:{activeProfile.Port} | path={configPath}",
            cancellationToken).ConfigureAwait(false);

        if (_previousProxyState is null)
        {
            var currentProxyState = _proxy.Read();
            _previousProxyState = _proxy.HasLokiLocalProxyTraces(currentProxyState) ? null : currentProxyState;
        }
        var xrayResult = await _xray.StartAsync(new XrayRuntimeOptions
        {
            XrayExecutablePath = Path.Combine(_paths.RuntimeDirectory, "xray.exe"),
            WorkingDirectory = _paths.RuntimeDirectory,
            ConfigPath = configPath,
            SocksPort = effectiveSettings.SocksPort,
            HttpPort = effectiveSettings.HttpPort
        }, cancellationToken).ConfigureAwait(false);

        if (!xrayResult.Success)
        {
            Snapshot = Snapshot with { State = ConnectionStates.Error, ActiveProfileName = activeProfile.Name, LastError = xrayResult.Message };
            await _logger.ErrorAsync(xrayResult.Message, cancellationToken).ConfigureAwait(false);
            await _telemetry.RecordStatusAsync(Snapshot, cancellationToken).ConfigureAwait(false);
            return xrayResult;
        }

        _serviceTrafficProxy.EnableHttpProxy(effectiveSettings.HttpPort);
        await _logger.InfoAsync(
            $"Service traffic proxy enabled | http=127.0.0.1:{effectiveSettings.HttpPort}",
            cancellationToken).ConfigureAwait(false);

        if (effectiveSettings.RoutingMode != RoutingModes.LocalOnly)
        {
            var proxyResult = _proxy.EnableHttpProxy(effectiveSettings.HttpPort, effectiveSettings.SocksPort);
            if (!proxyResult.Success)
            {
                _serviceTrafficProxy.Disable();
                await _xray.StopAsync(cancellationToken).ConfigureAwait(false);
                Snapshot = Snapshot with { State = ConnectionStates.Error, ActiveProfileName = activeProfile.Name, LastError = proxyResult.Message };
                await _logger.ErrorAsync(proxyResult.Message, cancellationToken).ConfigureAwait(false);
                await _telemetry.RecordStatusAsync(Snapshot, cancellationToken).ConfigureAwait(false);
                return proxyResult;
            }

            var proxyState = _proxy.Read();
            await _logger.InfoAsync(
                $"System proxy enabled | http=127.0.0.1:{effectiveSettings.HttpPort} | wininet={proxyState.ProxyServer ?? "<empty>"} | winhttp={proxyState.WinHttpProxy ?? "<empty>"}",
                cancellationToken).ConfigureAwait(false);
            if (!_proxy.IsEnabledForLocalHttpProxy(effectiveSettings.HttpPort))
            {
                _serviceTrafficProxy.Disable();
                await _xray.StopAsync(cancellationToken).ConfigureAwait(false);
                RestoreOrClearProxyState();

                var message = "Windows proxy settings were not applied.";
                Snapshot = Snapshot with { State = ConnectionStates.Error, ActiveProfileName = activeProfile.Name, LastError = message };
                await _logger.ErrorAsync(message, cancellationToken).ConfigureAwait(false);
                await _telemetry.RecordStatusAsync(Snapshot, cancellationToken).ConfigureAwait(false);
                return OperationResult.Fail(message);
            }

            if (!_proxy.IsWinHttpEnabledForLocalHttpProxy(effectiveSettings.HttpPort))
            {
                await _logger.InfoAsync(
                    "WinHTTP proxy was not applied; continuing with WinINet system proxy.",
                    cancellationToken).ConfigureAwait(false);
            }

            _ = RunBackgroundAsync(
                () => VerifyProxyHealthAsync(effectiveSettings.HttpPort, operationGeneration),
                "proxy health verification");
        }

        var connectedSettings = effectiveSettings with { ActiveProfileId = activeProfile.Id };
        _telemetry.UpdateContext(connectedSettings, profiles);
        var connectedSnapshot = new ConnectionSnapshot
        {
            State = ConnectionStates.Connected,
            ActiveProfileName = activeProfile.Name,
            RoutingMode = effectiveSettings.RoutingMode,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        Snapshot = connectedSnapshot;
        _activeProfileId = activeProfile.Id;
        _activeConfigRevision = ConnectionProfileRevision.Compute(activeProfile);
        _activeProfileSince = DateTimeOffset.UtcNow;
        _activeSocksPort = effectiveSettings.SocksPort;
        _activeHttpPort = effectiveSettings.HttpPort;
        _activeRuntimeDirectory = null;
        _monitoring.SetActiveRuntime(activeProfile.Id, _activeConfigRevision, effectiveSettings.HttpPort);
        SnapshotChanged?.Invoke(Snapshot);
        ActiveProfileChanged?.Invoke(activeProfile.Id);
        AppendConnectionJournal(new XrayRuntimeEvent(
            DateTimeOffset.Now,
            "monitor",
            "info",
            $"Подключено: {activeProfile.Name}.",
            XrayRuntimeEventKind.Info));
        if (settings.AutomaticConnectionRotation)
        {
            _monitoring.RequestFullScan("proxy enabled");
        }
        _ = RunBackgroundAsync(
            () => FinalizeConnectedAsync(config, connectedSettings, activeProfile.Name, connectedSnapshot, operationGeneration),
            "connected finalization");
        return OperationResult.Ok("Подключено.");
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await DisconnectCoreAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _operationLock.Release();
        }
    }

    private async Task DisconnectCoreAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _operationGeneration);
        if (Snapshot.State == ConnectionStates.Disconnected
            && _previousProxyState is null
            && !_xray.IsRunning)
        {
            _serviceTrafficProxy.Disable();
            await CleanupBrowserProxyCompatibilityAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        await _logger.InfoAsync("Disconnect requested.", cancellationToken).ConfigureAwait(false);
        _serviceTrafficProxy.Disable();
        _monitoring.ClearActiveRuntime();
        _activeProfileId = null;
        _activeConfigRevision = string.Empty;
        _activeProfileSince = null;
        _activeSocksPort = 0;
        _activeHttpPort = 0;
        await _logger.InfoAsync("Service traffic proxy disabled.", cancellationToken).ConfigureAwait(false);
        RestoreOrClearProxyState();
        await _logger.InfoAsync("System proxy restored or Loki proxy traces disabled.", cancellationToken).ConfigureAwait(false);

        await _xray.StopAsync(cancellationToken).ConfigureAwait(false);
        await _logger.InfoAsync("Xray process manager stopped.", cancellationToken).ConfigureAwait(false);
        DeleteRuntimeDirectory(_activeRuntimeDirectory);
        _activeRuntimeDirectory = null;
        await CleanupBrowserProxyCompatibilityAsync(cancellationToken).ConfigureAwait(false);
        Snapshot = Snapshot with { State = ConnectionStates.Disconnected, UpdatedAt = DateTimeOffset.UtcNow };
        SnapshotChanged?.Invoke(Snapshot);
        await _logger.InfoAsync("Disconnected | system proxy restored | xray stopped.", cancellationToken).ConfigureAwait(false);
        _ = RecordTelemetryStatusInBackground(Snapshot, "disconnected telemetry");
    }

    public async Task ShutdownAsync(CancellationToken cancellationToken = default)
    {
        await _fullAnalytics.StopAsync().ConfigureAwait(false);
        await _monitoring.StopAsync().ConfigureAwait(false);
        await StopSubscriptionRefreshLoopAsync().ConfigureAwait(false);
        await StopAutoUpdateLoopAsync().ConfigureAwait(false);
        await StopGeoAssetLoopAsync().ConfigureAwait(false);
        await DisconnectAsync(cancellationToken).ConfigureAwait(false);
        await _telemetry.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<UpdateCheckResult> CheckForUpdatesNowAsync(CancellationToken cancellationToken = default)
    {
        return CheckForUpdatesCoreAsync("manual", cancellationToken);
    }

    private async Task<UpdateCheckResult> CheckForUpdatesCoreAsync(
        string trigger,
        CancellationToken cancellationToken)
    {
        await _updateCheckLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var config = UpdateEndpointConfigLoader.Load(AppContext.BaseDirectory, _paths.DataDirectory);
            var result = await _updateService.CheckAndApplyAsync(
                config,
                UpdateService.GetCurrentApplicationVersion(),
                _paths.DataDirectory,
                _paths.RuleSetsDirectory,
                AppContext.BaseDirectory,
                cancellationToken).ConfigureAwait(false);
            await HandleUpdateResultAsync(config, result, cancellationToken).ConfigureAwait(false);
            var reportConfig = UpdateEndpointConfigLoader.Load(AppContext.BaseDirectory, _paths.DataDirectory);
            await ReportUpdateStateAsync(reportConfig, result, cancellationToken).ConfigureAwait(false);
            if (result.Success)
            {
                await _logger.InfoAsync($"Update check ({trigger}): {result.Message}", cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _logger.ErrorAsync($"Update check ({trigger}): {result.Message}", cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
        finally
        {
            _updateCheckLock.Release();
        }
    }

    private async Task HandleActiveProfileFailureAsync(string failedProfileId)
    {
        if (!string.Equals(_activeProfileId, failedProfileId, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var settings = await _settings.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        if (!settings.AutomaticConnectionRotation)
        {
            AppendConnectionJournal(new XrayRuntimeEvent(
                DateTimeOffset.Now,
                "monitor",
                "warning",
                "Активное подключение получило FAIL; авторотация выключена, переключение не выполняется.",
                XrayRuntimeEventKind.Suspicious));
            return;
        }

        await TryRotateAutomaticallyAsync(failedProfileId, emergency: true, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task EvaluateAutomaticRotationAsync()
    {
        var activeProfileId = _activeProfileId;
        if (activeProfileId is null || Snapshot.State != ConnectionStates.Connected)
        {
            return;
        }

        var settings = await _settings.LoadAsync(CancellationToken.None).ConfigureAwait(false);
        if (!settings.AutomaticConnectionRotation)
        {
            return;
        }

        var current = await _monitoring.GetHealthAsync(activeProfileId, CancellationToken.None).ConfigureAwait(false);
        if (current?.Status == ConnectionHealthStatuses.Fail)
        {
            await TryRotateAutomaticallyAsync(activeProfileId, emergency: true, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        if (_activeProfileSince is null || DateTimeOffset.UtcNow - _activeProfileSince < TimeSpan.FromMinutes(15))
        {
            return;
        }

        var best = await _monitoring.GetBestFreshAsync(activeProfileId, CancellationToken.None).ConfigureAwait(false);
        if (best is null || best.ConsecutivePasses < 2 || current is null || best.Relevance < current.Relevance + 15)
        {
            return;
        }

        await TryRotateAutomaticallyAsync(activeProfileId, emergency: false, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task TryRotateAutomaticallyAsync(
        string expectedActiveProfileId,
        bool emergency,
        CancellationToken cancellationToken)
    {
        await _operationLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Snapshot.State != ConnectionStates.Connected ||
                !string.Equals(_activeProfileId, expectedActiveProfileId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (!settings.AutomaticConnectionRotation)
            {
                return;
            }

            var best = await _monitoring.GetBestFreshAsync(expectedActiveProfileId, cancellationToken).ConfigureAwait(false);
            if (best is null)
            {
                AppendConnectionJournal(new XrayRuntimeEvent(
                    DateTimeOffset.Now,
                    "monitor",
                    "warning",
                    "Нет свежего PASS-кандидата для автоматического восстановления.",
                    XrayRuntimeEventKind.Suspicious));
                _monitoring.RequestFullScan("no healthy failover candidate");
                return;
            }

            var profileList = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            var candidate = profileList.FirstOrDefault(item => item.Id == best.ProfileId);
            if (candidate is null)
            {
                _monitoring.RequestFullScan("selected candidate no longer exists");
                return;
            }

            AppendConnectionJournal(new XrayRuntimeEvent(
                DateTimeOffset.Now,
                "monitor",
                "info",
                $"Проверяю кандидата для ротации: {candidate.Name} (релевантность {best.Relevance}).",
                XrayRuntimeEventKind.Info));
            await using var prepared = await _monitoring
                .PrepareCandidateAsync(candidate, settings, cancellationToken)
                .ConfigureAwait(false);
            if (prepared.Health.Status != ConnectionHealthStatuses.Pass)
            {
                AppendConnectionJournal(new XrayRuntimeEvent(
                    DateTimeOffset.Now,
                    "monitor",
                    "warning",
                    $"Кандидат {candidate.Name} не прошёл контрольную проверку.",
                    XrayRuntimeEventKind.Suspicious));
                return;
            }

            var previousManager = _xray;
            var previousRuntimeDirectory = _activeRuntimeDirectory;
            var previousHttpPort = _activeHttpPort;
            var previousSocksPort = _activeSocksPort;

            _serviceTrafficProxy.EnableHttpProxy(prepared.HttpPort);
            var proxyResult = _proxy.EnableHttpProxy(prepared.HttpPort, prepared.SocksPort);
            if (!proxyResult.Success || !_proxy.IsEnabledForLocalHttpProxy(prepared.HttpPort))
            {
                _serviceTrafficProxy.EnableHttpProxy(previousHttpPort);
                if (previousHttpPort > 0 && previousSocksPort > 0)
                {
                    _ = _proxy.EnableHttpProxy(previousHttpPort, previousSocksPort);
                }
                AppendConnectionJournal(new XrayRuntimeEvent(
                    DateTimeOffset.Now,
                    "monitor",
                    "error",
                    "Не удалось применить кандидата; сохранено предыдущее подключение.",
                    XrayRuntimeEventKind.Critical));
                return;
            }

            DetachActiveRuntime(previousManager);
            prepared.TakeOwnership();
            _xray = prepared.Manager;
            AttachActiveRuntime(_xray);
            _activeRuntimeDirectory = prepared.RuntimeDirectory;
            _activeProfileId = candidate.Id;
            _activeConfigRevision = prepared.Health.ConfigRevision;
            _activeProfileSince = DateTimeOffset.UtcNow;
            _activeSocksPort = prepared.SocksPort;
            _activeHttpPort = prepared.HttpPort;
            _lastGeneratedConfig = prepared.Config;
            Interlocked.Increment(ref _operationGeneration);
            _monitoring.SetActiveRuntime(candidate.Id, _activeConfigRevision, prepared.HttpPort);

            var rotatedSettings = settings with
            {
                ActiveProfileId = candidate.Id,
                SocksPort = prepared.SocksPort,
                HttpPort = prepared.HttpPort
            };
            Snapshot = Snapshot with
            {
                State = ConnectionStates.Connected,
                ActiveProfileName = candidate.Name,
                LastError = null,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            SnapshotChanged?.Invoke(Snapshot);
            ActiveProfileChanged?.Invoke(candidate.Id);
            AppendConnectionJournal(new XrayRuntimeEvent(
                DateTimeOffset.Now,
                "monitor",
                "info",
                $"Авторотация переключила подключение на {candidate.Name}" +
                (emergency ? " для восстановления." : "."),
                XrayRuntimeEventKind.Info));

            try
            {
                await _settings.SaveAsync(rotatedSettings, cancellationToken).ConfigureAwait(false);
                await _lastKnownGood.SaveAsync(prepared.Config, cancellationToken).ConfigureAwait(false);
                _telemetry.UpdateContext(rotatedSettings, profileList);
            }
            catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
            {
                AppendConnectionJournal(new XrayRuntimeEvent(
                    DateTimeOffset.Now,
                    "monitor",
                    "warning",
                    "Подключение переключено, но новое состояние не удалось полностью сохранить.",
                    XrayRuntimeEventKind.Suspicious));
                await _logger.ErrorAsync($"Automatic rotation persistence failed: {ex.Message}", CancellationToken.None)
                    .ConfigureAwait(false);
            }
            finally
            {
                await previousManager.StopAsync(CancellationToken.None).ConfigureAwait(false);
                DeleteRuntimeDirectory(previousRuntimeDirectory);
            }
            _ = RecordTelemetryStatusInBackground(Snapshot, "automatic rotation telemetry");
        }
        finally
        {
            _operationLock.Release();
        }
    }

    public async Task<string> BuildPreviewConfigAsync(ProxyProfile profile, CancellationToken cancellationToken = default)
    {
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var ozonRule = _ozonProvider.LoadOrDefault(Path.Combine(_paths.OverridesDirectory, "ozon.direct.json"));
        var ruleSet = _ruleSetProvider.LoadRuleSetOrDefault(_paths.RuleSetsDirectory, settings.RoutingMode, ozonRule);
        return _renderer.Render(profile, settings, ruleSet.Rules, ruleSet.DomainStrategy);
    }

    private static AppSettings EnsureAvailablePorts(AppSettings settings)
    {
        if (IsPortFree(settings.SocksPort) && IsPortFree(settings.HttpPort))
        {
            return settings;
        }

        for (var socks = 18088; socks < 18188; socks += 2)
        {
            var http = socks + 1;
            if (IsPortFree(socks) && IsPortFree(http))
            {
                return settings with { SocksPort = socks, HttpPort = http };
            }
        }

        throw new InvalidOperationException("Не удалось найти свободные локальные порты для Xray.");
    }

    private async Task RefreshTelemetryContextAsync(CancellationToken cancellationToken)
    {
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var profiles = await _profiles.ListAsync(cancellationToken).ConfigureAwait(false);
        _telemetry.UpdateContext(settings, profiles);
    }

    private Task RecordTelemetryStatusInBackground(ConnectionSnapshot snapshot, string operation)
    {
        return RunBackgroundAsync(
            () => _telemetry.RecordStatusAsync(snapshot, CancellationToken.None),
            operation);
    }

    private async Task ConfigureAndReportTelemetryAsync(bool includeLogs)
    {
        await _telemetry.ConfigureAsync(includeLogs, CancellationToken.None).ConfigureAwait(false);
        await _telemetry.ReportContextChangedAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private async Task FinalizeConnectedAsync(
        string config,
        AppSettings connectedSettings,
        string profileName,
        ConnectionSnapshot connectedSnapshot,
        int operationGeneration)
    {
        if (operationGeneration != Volatile.Read(ref _operationGeneration)
            || Snapshot.State != ConnectionStates.Connected)
        {
            return;
        }

        await _lastKnownGood.SaveAsync(config, CancellationToken.None).ConfigureAwait(false);
        await _settings.SaveAsync(connectedSettings, CancellationToken.None).ConfigureAwait(false);
        if (operationGeneration != Volatile.Read(ref _operationGeneration)
            || Snapshot.State != ConnectionStates.Connected)
        {
            return;
        }

        await _logger.InfoAsync($"Connected profile {profileName}.", CancellationToken.None).ConfigureAwait(false);
        await _telemetry.RecordStatusAsync(connectedSnapshot, CancellationToken.None).ConfigureAwait(false);
    }

    private async Task VerifyTelemetryAsync()
    {
        var verification = await _telemetry.VerifyAsync(CancellationToken.None).ConfigureAwait(false);
        if (!verification.Success)
        {
            await _logger.ErrorAsync(
                $"Telemetry verification failed; connection startup was not blocked. {verification.Message}",
                CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task RefreshGeoAssetsAsync(GeoAssetOptions options, CancellationToken cancellationToken)
    {
        var updateResult = await _geoUpdater.EnsureFreshAsync(options, cancellationToken).ConfigureAwait(false);
        if (!updateResult.Success)
        {
            await _logger.ErrorAsync(updateResult.Message, cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartSubscriptionRefreshLoop()
    {
        if (_subscriptionLoopCancellation is not null)
        {
            return;
        }

        _subscriptionLoopCancellation = new CancellationTokenSource();
        _subscriptionLoop = RunSubscriptionRefreshLoopAsync(_subscriptionLoopCancellation.Token);
    }

    private async Task StopSubscriptionRefreshLoopAsync()
    {
        var cancellation = _subscriptionLoopCancellation;
        _subscriptionLoopCancellation = null;
        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_subscriptionLoop is not null)
            {
                await _subscriptionLoop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
            _subscriptionLoop = null;
        }
    }

    private async Task RunSubscriptionRefreshLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(_telemetry.ContactInterval, cancellationToken).ConfigureAwait(false);
            var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            if (settings.ManagedConnectionRequested && string.IsNullOrWhiteSpace(settings.ManagedSubscriptionUrl))
            {
                var initialization = await InitializeManagedConnectionAsync(cancellationToken).ConfigureAwait(false);
                if (!initialization.Success)
                {
                    await _logger.InfoAsync(initialization.Message, cancellationToken).ConfigureAwait(false);
                }
                continue;
            }

            if (!settings.ConnectionUpdatesEnabled)
            {
                try
                {
                    await _telemetry.EnsureEnrolledAsync(cancellationToken).ConfigureAwait(false);
                    settings = settings with
                    {
                        ConnectionUpdateIntervalSeconds = (int)_telemetry.ContactInterval.TotalSeconds
                    };
                    await _settings.SaveAsync(
                        settings,
                        cancellationToken).ConfigureAwait(false);
                    await CheckManagedSubscriptionRemindersAsync(settings, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
                {
                    await _logger.InfoAsync($"Watcher interval refresh skipped: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
                }
                continue;
            }

            var result = await RefreshSubscriptionsNowAsync(cancellationToken).ConfigureAwait(false);
            if (!result.Success)
            {
                await _logger.InfoAsync(result.Message, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void StartGeoAssetLoop()
    {
        if (_geoLoopCancellation is not null)
        {
            return;
        }

        _geoLoopCancellation = new CancellationTokenSource();
        _geoLoop = RunGeoAssetLoopAsync(_geoLoopCancellation.Token);
    }

    private async Task StopGeoAssetLoopAsync()
    {
        var cancellation = _geoLoopCancellation;
        _geoLoopCancellation = null;
        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            if (_geoLoop is not null)
            {
                await _geoLoop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
            _geoLoop = null;
        }
    }

    private async Task RunGeoAssetLoopAsync(CancellationToken cancellationToken)
    {
        var options = new GeoAssetOptions { GeoDirectory = _paths.RuntimeDirectory };
        await RefreshGeoAssetsAsync(options, cancellationToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(options.Ttl);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            await RefreshGeoAssetsAsync(options, cancellationToken).ConfigureAwait(false);
        }
    }

    private void ConfigureAutoUpdateLoop(bool enabled)
    {
        if (enabled)
        {
            lock (_updateLoopStateLock)
            {
                if (_updateLoopCancellation is not null && _updateLoop is { IsCompleted: false })
                {
                    return;
                }

                _updateLoopCancellation?.Dispose();
                _updateLoopCancellation = new CancellationTokenSource();
                _updateLoop = RunAutoUpdateLoopAsync(_updateLoopCancellation.Token);
            }

            return;
        }

        _ = StopAutoUpdateLoopAsync();
    }

    private async Task StopAutoUpdateLoopAsync()
    {
        CancellationTokenSource? cancellation;
        Task? loop;
        lock (_updateLoopStateLock)
        {
            cancellation = _updateLoopCancellation;
            loop = _updateLoop;
            _updateLoopCancellation = null;
            _updateLoop = null;
        }

        if (cancellation is null)
        {
            return;
        }

        await cancellation.CancelAsync().ConfigureAwait(false);
        try
        {
            if (loop is not null)
            {
                await loop.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    private async Task RunAutoUpdateLoopAsync(CancellationToken cancellationToken)
    {
        await _logger.InfoAsync("Auto-update loop started.", cancellationToken).ConfigureAwait(false);
        try
        {
            var initialSucceeded = await RunSingleUpdateCheckAsync(cancellationToken).ConfigureAwait(false);
            if (!initialSucceeded)
            {
                await WaitAndRunStartupUpdateRetryAsync(cancellationToken).ConfigureAwait(false);
            }
            while (!cancellationToken.IsCancellationRequested)
            {
                var config = UpdateEndpointConfigLoader.Load(AppContext.BaseDirectory, _paths.DataDirectory);
                var interval = config.CheckInterval;
                using var timer = new PeriodicTimer(interval);
                if (!await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                await RunSingleUpdateCheckAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            await _logger.ErrorAsync($"Auto-update loop failed: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task WaitAndRunStartupUpdateRetryAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        await RunSingleUpdateCheckAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> RunSingleUpdateCheckAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await CheckForUpdatesCoreAsync("automatic", cancellationToken).ConfigureAwait(false);
            return result.Success && !result.ManifestUnavailable;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            await _logger.ErrorAsync($"Auto-update check failed: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
            return false;
        }
    }

    private async Task HandleUpdateResultAsync(
        UpdateEndpointConfig config,
        UpdateCheckResult result,
        CancellationToken cancellationToken)
    {
        if (!result.Success)
        {
            return;
        }

        if (config.FromWatcherRegister && config.WatcherEndpoint is not null)
        {
            await ApplyWatcherConfigAsync(
                    new UpdateWatcherConfig
                    {
                        Endpoint = config.WatcherEndpoint.ToString().TrimEnd('/'),
                        Sni = config.WatcherSni
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
        else if (result.Watcher is not null)
        {
            await ApplyWatcherConfigAsync(result.Watcher, cancellationToken).ConfigureAwait(false);
        }

        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        var activeRuleSet = RuleSetProvider.GetRuleSetFileId(settings.RoutingMode);
        if (Snapshot.State == ConnectionStates.Connected && result.UpdatedRuleSets.Contains(activeRuleSet))
        {
            await _logger.InfoAsync($"Active rule-set updated remotely: {activeRuleSet}. Reconnecting.", cancellationToken).ConfigureAwait(false);
            await DisconnectAsync(cancellationToken).ConfigureAwait(false);
            await ConnectAsync(settings.ActiveProfileId, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReportUpdateStateAsync(
        UpdateEndpointConfig config,
        UpdateCheckResult result,
        CancellationToken cancellationToken)
    {
        var endpoint = BuildUpdateStateEndpoint(config.WatcherEndpoint ?? config.ManifestUrl);
        if (endpoint is null)
        {
            return;
        }

        try
        {
            var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
            var telemetryDirectory = Path.Combine(_paths.DataDirectory, "telemetry");
            var identity = await TelemetryIdentity.LoadOrCreateAsync(telemetryDirectory, cancellationToken).ConfigureAwait(false);
            var watcherConfig = TelemetryEndpointConfig.Load(AppContext.BaseDirectory, _paths.DataDirectory);
            var activeRuleSet = RuleSetProvider.GetRuleSetFileId(settings.RoutingMode);
            var body = JsonSerializer.Serialize(new
            {
                clientId = identity.ClientId,
                displayId = identity.DisplayId,
                platform = "windows",
                appVersion = UpdateService.GetCurrentApplicationVersion(),
                routingMode = settings.RoutingMode,
                activeRuleSet,
                autoUpdatesEnabled = settings.AutoUpdateRules,
                logsUploadEnabled = settings.LogsConsent,
                watcherEndpoint = watcherConfig.Endpoint.ToString().TrimEnd('/'),
                watcherSni = watcherConfig.SniHost ?? string.Empty,
                updateManifestUrl = config.ManifestUrl?.ToString(),
                updateFallbackManifestUrl = config.FallbackManifestUrl?.ToString(),
                lastCheckSuccess = result.Success,
                lastCheckMessage = result.Message,
                updatedRuleSets = result.UpdatedRuleSets,
                ruleSets = BuildRuleSetState(),
                timestamp = DateTimeOffset.UtcNow
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
            TelemetryTransport.ApplySignature(request, identity, endpoint.AbsolutePath, body);
            using var response = await _updateStateHttpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.NotFound)
            {
                await _telemetry.ReEnrollAsync(cancellationToken).ConfigureAwait(false);
                using var retryRequest = new HttpRequestMessage(HttpMethod.Post, endpoint)
                {
                    Content = new StringContent(body, Encoding.UTF8, "application/json")
                };
                TelemetryTransport.ApplySignature(retryRequest, identity, endpoint.AbsolutePath, body);
                using var retryResponse = await _updateStateHttpClient.SendAsync(retryRequest, cancellationToken).ConfigureAwait(false);
                if (!retryResponse.IsSuccessStatusCode)
                {
                    await _logger.InfoAsync($"Update state report skipped after re-enroll: HTTP {(int)retryResponse.StatusCode}", cancellationToken).ConfigureAwait(false);
                }
            }
            else if (!response.IsSuccessStatusCode)
            {
                await _logger.InfoAsync($"Update state report skipped: HTTP {(int)response.StatusCode}", cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or JsonException)
        {
            await _logger.InfoAsync($"Update state report failed: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
        }
    }

    private IReadOnlyList<object> BuildRuleSetState()
    {
        var ids = new[] { "russia-smart", "global", "whitelist", "blacklist" };
        return ids.Select(id =>
        {
            var zipPath = Path.Combine(_paths.RuleSetsDirectory, id + ".zip");
            var jsonPath = Path.Combine(_paths.RuleSetsDirectory, id + ".json");
            var path = File.Exists(zipPath) ? zipPath : File.Exists(jsonPath) ? jsonPath : null;
            return new
            {
                id,
                source = path is null ? "fallback" : Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase) ? "zip" : "json",
                sha256 = path is null ? string.Empty : FileSha256(path)
            };
        }).ToArray();
    }

    private static Uri? BuildUpdateStateEndpoint(Uri? manifestUrl)
    {
        if (manifestUrl is null || manifestUrl.Host.Contains("github.com", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var builder = new UriBuilder(manifestUrl)
        {
            Path = "/api/v1/update-state",
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri;
    }

    private static string FileSha256(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private async Task ApplyWatcherConfigAsync(UpdateWatcherConfig watcher, CancellationToken cancellationToken)
    {
        var watcherEndpoint = watcher.Endpoint.TrimEnd('/');
        var current = TelemetryEndpointConfig.Load(AppContext.BaseDirectory, _paths.DataDirectory);
        if (string.Equals(current.Endpoint.ToString().TrimEnd('/'), watcherEndpoint, StringComparison.OrdinalIgnoreCase)
            && string.Equals(current.SniHost ?? string.Empty, watcher.Sni ?? string.Empty, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var envPath = Path.Combine(_paths.DataDirectory, "loki.env");
        UpsertEnvValues(envPath, new Dictionary<string, string>
        {
            ["LOKI_WATCHER_ENDPOINT"] = watcherEndpoint,
            ["LOKI_WATCHER_SNI"] = watcher.Sni ?? string.Empty,
            ["LOKI_TELEMETRY_ENDPOINT"] = watcherEndpoint,
            ["LOKI_TELEMETRY_SNI"] = watcher.Sni ?? string.Empty,
            ["LOKI_UPDATE_MANIFEST_URL"] = $"{watcherEndpoint}/manifest.json"
        });
        await _logger.InfoAsync($"Watcher endpoint updated: {watcherEndpoint}", cancellationToken).ConfigureAwait(false);
        var settings = await _settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        await ConfigureAndReportTelemetryAsync(settings.LogsConsent).ConfigureAwait(false);
    }

    private async Task HandleTelemetryCommandAsync(TelemetryCommand command, CancellationToken cancellationToken)
    {
        if (string.Equals(command.Type, "check_updates", StringComparison.OrdinalIgnoreCase))
        {
            await CheckForUpdatesCoreAsync("watcher-command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.Equals(command.Type, "set_watcher_endpoint", StringComparison.OrdinalIgnoreCase)
            && command.Payload is { ValueKind: System.Text.Json.JsonValueKind.Object } payload
            && payload.TryGetProperty("endpoint", out var endpointElement)
            && endpointElement.ValueKind == System.Text.Json.JsonValueKind.String)
        {
            var endpoint = endpointElement.GetString() ?? string.Empty;
            var sni = payload.TryGetProperty("sni", out var sniElement) && sniElement.ValueKind == System.Text.Json.JsonValueKind.String
                ? sniElement.GetString()
                : null;
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out _))
            {
                await ApplyWatcherConfigAsync(new UpdateWatcherConfig { Endpoint = endpoint, Sni = sni }, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void UpsertEnvValues(string path, IReadOnlyDictionary<string, string> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path) ?? ".");
        var lines = File.Exists(path)
            ? File.ReadAllLines(path).ToList()
            : [];
        foreach (var pair in values)
        {
            var prefix = pair.Key + "=";
            var index = lines.FindIndex(line => line.TrimStart().StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
            var line = $"{pair.Key}={pair.Value}";
            if (index >= 0)
            {
                lines[index] = line;
            }
            else
            {
                lines.Add(line);
            }
        }

        File.WriteAllLines(path, lines);
    }

    private async Task VerifyProxyHealthAsync(int httpPort, int operationGeneration)
    {
        if (operationGeneration != Volatile.Read(ref _operationGeneration))
        {
            return;
        }

        var proxyVerification = await _connectivityVerifier
            .VerifySystemProxyAsync(httpPort, CancellationToken.None)
            .ConfigureAwait(false);
        if (operationGeneration != Volatile.Read(ref _operationGeneration))
        {
            return;
        }

        if (proxyVerification.Success)
        {
            await _logger.InfoAsync(proxyVerification.Message, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await _logger.ErrorAsync(proxyVerification.Message, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void AttachActiveRuntime(XrayProcessManager manager)
    {
        manager.RuntimeEventReceived += HandleActiveRuntimeEvent;
        manager.UnexpectedExit += HandleUnexpectedXrayExit;
    }

    private void DetachActiveRuntime(XrayProcessManager manager)
    {
        manager.RuntimeEventReceived -= HandleActiveRuntimeEvent;
        manager.UnexpectedExit -= HandleUnexpectedXrayExit;
    }

    private void HandleActiveRuntimeEvent(XrayRuntimeEvent runtimeEvent)
    {
        AppendConnectionJournal(runtimeEvent);
        _monitoring.ObserveRuntimeEvent(runtimeEvent);
    }

    private void HandleUnexpectedXrayExit(XrayProcessExitEvent exitEvent)
    {
        _monitoring.ObserveUnexpectedExit(exitEvent);
    }

    private void AppendConnectionJournal(XrayRuntimeEvent runtimeEvent)
    {
        lock (_journalLock)
        {
            _connectionJournal.Enqueue(runtimeEvent);
            while (_connectionJournal.Count > 600)
            {
                _connectionJournal.Dequeue();
            }
        }

        ConnectionJournalChanged?.Invoke(runtimeEvent);
    }

    private void DeleteObsoleteXrayLogFiles()
    {
        foreach (var name in new[] { "xray-access.log", "xray-error.log" })
        {
            try
            {
                var path = Path.Combine(_paths.LogsDirectory, name);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static void DeleteRuntimeDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private async Task RunBackgroundAsync(Func<Task> action, string operation)
    {
        try
        {
            await Task.Run(action).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _logger.ErrorAsync($"{operation} failed: {ex.Message}", CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static bool HasUsableGeoAssets(string geoDirectory)
    {
        return IsUsableGeoAsset(Path.Combine(geoDirectory, "geoip.dat"))
            && IsUsableGeoAsset(Path.Combine(geoDirectory, "geosite.dat"));
    }

    private static bool IsUsableGeoAsset(string path)
    {
        return File.Exists(path) && new FileInfo(path).Length >= 1024;
    }

    private async Task PrepareBrowserProxyCompatibilityAsync(CancellationToken cancellationToken)
    {
        var compatibility = _browserProxyCompatibility.EnsureSystemProxyCompatibility();
        if (compatibility.UpdatedProfileCount > 0)
        {
            await _logger.InfoAsync(
                $"Browser proxy compatibility updated | profiles={compatibility.ProfileCount} | updated={compatibility.UpdatedProfileCount} | running={compatibility.RunningProcessCount}",
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var error in compatibility.Errors)
        {
            await _logger.ErrorAsync($"Browser proxy compatibility failed | {error}", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CleanupBrowserProxyCompatibilityAsync(CancellationToken cancellationToken)
    {
        var compatibility = _browserProxyCompatibility.RemoveSystemProxyCompatibility();
        if (compatibility.UpdatedProfileCount > 0)
        {
            await _logger.InfoAsync(
                $"Browser proxy compatibility cleaned | profiles={compatibility.ProfileCount} | updated={compatibility.UpdatedProfileCount} | running={compatibility.RunningProcessCount}",
                cancellationToken).ConfigureAwait(false);
        }

        foreach (var error in compatibility.Errors)
        {
            await _logger.ErrorAsync($"Browser proxy compatibility cleanup failed | {error}", cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task CleanupStaleRuntimeAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        if (_proxy.HasLokiLocalProxyTraces())
        {
            var proxyResult = _proxy.DisableLokiLocalHttpProxy();
            if (!proxyResult.Success)
            {
                await _logger.ErrorAsync(proxyResult.Message, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _logger.InfoAsync("Cleaned local proxy traces before Loki start/connect.", cancellationToken).ConfigureAwait(false);
            }
        }

        var killed = await XrayProcessManager.KillProcessesByExecutablePathAsync(GetXrayExecutablePath(), cancellationToken).ConfigureAwait(false);
        if (killed > 0)
        {
            await _logger.InfoAsync($"Cleaned stale Loki Xray processes | count={killed}", cancellationToken).ConfigureAwait(false);
        }
        DeleteRuntimeDirectory(Path.Combine(_paths.RuntimeDirectory, "probes"));
    }

    private void RestoreOrClearProxyState()
    {
        var previous = _previousProxyState;
        _previousProxyState = null;
        if (previous is not null && !_proxy.HasLokiLocalProxyTraces(previous))
        {
            _ = _proxy.Restore(previous);
            return;
        }

        _ = _proxy.DisableLokiLocalHttpProxy();
    }

    private string GetXrayExecutablePath()
    {
        return Path.Combine(_paths.RuntimeDirectory, "xray.exe");
    }

    private static bool IsPortFree(int port)
    {
        var properties = IPGlobalProperties.GetIPGlobalProperties();
        return properties.GetActiveTcpListeners().All(endpoint => endpoint.Port != port)
            && properties.GetActiveTcpConnections().All(connection => connection.LocalEndPoint.Port != port);
    }

}
