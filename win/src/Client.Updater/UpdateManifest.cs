using System.Text.Json.Serialization;

namespace Client.Updater;

public sealed record UpdateManifest
{
    public int SchemaVersion { get; init; } = 1;
    public string? ProductRole { get; init; }
    public string? Runtime { get; init; }
    public string? ApiCompatibility { get; init; }
    public string Channel { get; init; } = "stable";
    public string? Repository { get; init; }
    public string Version { get; init; } = string.Empty;
    public string? MinimumVersion { get; init; }
    public DateTimeOffset? PublishedAt { get; init; }
    public UpdateInstallerAsset? Installer { get; init; }
    public IReadOnlyList<UpdateRuleSetAsset> RuleSets { get; init; } = [];
    public UpdateWatcherConfig? Watcher { get; init; }
}

public sealed record UpdateInstallerAsset
{
    public string Url { get; init; } = string.Empty;
    public string? FallbackUrl { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public long? Bytes { get; init; }
    public bool Mandatory { get; init; }
}

public sealed record UpdateRuleSetAsset
{
    public string Id { get; init; } = string.Empty;
    public string Version { get; init; } = string.Empty;
    public string Url { get; init; } = string.Empty;
    public string? FallbackUrl { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public long? Bytes { get; init; }
}

public sealed record UpdateWatcherConfig
{
    public string Endpoint { get; init; } = string.Empty;
    public string? Sni { get; init; }
}

public sealed record UpdateCheckResult
{
    public bool Success { get; init; }
    public string Message { get; init; } = string.Empty;
    public bool ManifestUnavailable { get; init; }
    public bool AppInstallerStarted { get; init; }
    public bool UpdateAvailable { get; init; }
    public bool MandatoryUpdate { get; init; }
    public string? AvailableVersion { get; init; }
    public bool WatcherChanged { get; init; }
    public IReadOnlyList<string> UpdatedRuleSets { get; init; } = [];
    public UpdateWatcherConfig? Watcher { get; init; }
    public Uri? ManifestSource { get; init; }

    public static UpdateCheckResult Ok(
        string message,
        bool appInstallerStarted = false,
        bool updateAvailable = false,
        bool mandatoryUpdate = false,
        string? availableVersion = null,
        bool watcherChanged = false,
        IReadOnlyList<string>? updatedRuleSets = null,
        UpdateWatcherConfig? watcher = null,
        Uri? manifestSource = null)
    {
        return new UpdateCheckResult
        {
            Success = true,
            Message = message,
            AppInstallerStarted = appInstallerStarted,
            UpdateAvailable = updateAvailable,
            MandatoryUpdate = mandatoryUpdate,
            AvailableVersion = availableVersion,
            WatcherChanged = watcherChanged,
            UpdatedRuleSets = updatedRuleSets ?? [],
            Watcher = watcher,
            ManifestSource = manifestSource
        };
    }

    public static UpdateCheckResult Skipped(string message)
    {
        return new UpdateCheckResult { Success = true, Message = message, ManifestUnavailable = true };
    }

    public static UpdateCheckResult Fail(
        string message,
        bool updateAvailable = false,
        bool mandatoryUpdate = false,
        string? availableVersion = null)
    {
        return new UpdateCheckResult
        {
            Success = false,
            Message = message,
            UpdateAvailable = updateAvailable,
            MandatoryUpdate = mandatoryUpdate,
            AvailableVersion = availableVersion
        };
    }
}

public sealed record UpdateEndpointConfig
{
    public string? Repository { get; init; }
    public Uri? ManifestUrl { get; init; }
    public Uri? FallbackManifestUrl { get; init; }
    public string Channel { get; init; } = "stable";
    public string? PublicKeyPem { get; init; }
    public bool RequireManifestSignature { get; init; }
    public TimeSpan CheckInterval { get; init; } = TimeSpan.FromHours(6);
    public Uri? WatcherEndpoint { get; init; }
    public string? WatcherSni { get; init; }
    public bool FromWatcherRegister { get; init; }

    [JsonIgnore]
    public bool IsConfigured => ManifestUrl is not null || FallbackManifestUrl is not null;
}
