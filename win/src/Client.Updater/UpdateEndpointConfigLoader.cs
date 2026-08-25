using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Client.Updater;

public static class UpdateEndpointConfigLoader
{
    private static readonly Regex RepositoryPattern = new(
        "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    public static UpdateEndpointConfig Load(string appBaseDirectory, string dataDirectory)
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        LoadFile(values, Path.Combine(appBaseDirectory, "loki.env"));
        LoadFile(values, Path.Combine(dataDirectory, "loki.env"));

        foreach (var name in new[]
                 {
                     "LOKI_UPDATE_REPOSITORY",
                     "LOKI_UPDATE_MANIFEST_URL",
                     "LOKI_UPDATE_FALLBACK_MANIFEST_URL",
                     "LOKI_UPDATE_CHANNEL",
                     "LOKI_UPDATE_PUBLIC_KEY_PEM",
                     "LOKI_UPDATE_REQUIRE_MANIFEST_SIGNATURE",
                     "LOKI_UPDATE_CHECK_INTERVAL_MINUTES"
                 })
        {
            var environmentValue = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(environmentValue))
            {
                values[name] = environmentValue;
            }
        }

        // Once Watcher has delivered a policy, Register is authoritative for update
        // endpoints and repository. Files and process variables remain bootstrap-only.
        var fromWatcherRegister = LoadWatcherPolicy(
            values,
            Path.Combine(dataDirectory, "updates", "watcher-policy.json"));

        var repository = values.TryGetValue("LOKI_UPDATE_REPOSITORY", out var rawRepository)
                         && RepositoryPattern.IsMatch(rawRepository.Trim())
            ? rawRepository.Trim()
            : null;
        var manifestUrl = values.TryGetValue("LOKI_UPDATE_MANIFEST_URL", out var rawUrl)
            && Uri.TryCreate(rawUrl, UriKind.Absolute, out var parsedUrl)
                ? parsedUrl
                : repository is not null
                    ? BuildGitHubManifestUrl(repository)
                    : null;

        return new UpdateEndpointConfig
        {
            Repository = repository,
            ManifestUrl = manifestUrl,
            FallbackManifestUrl = values.TryGetValue("LOKI_UPDATE_FALLBACK_MANIFEST_URL", out var rawFallbackUrl)
                && Uri.TryCreate(rawFallbackUrl, UriKind.Absolute, out var parsedFallbackUrl)
                    ? parsedFallbackUrl
                    : null,
            Channel = values.TryGetValue("LOKI_UPDATE_CHANNEL", out var channel) && !string.IsNullOrWhiteSpace(channel)
                ? channel.Trim()
                : "stable",
            PublicKeyPem = values.TryGetValue("LOKI_UPDATE_PUBLIC_KEY_PEM", out var pem)
                ? NullIfWhiteSpace(pem.Replace("\\n", "\n"))
                : null,
            RequireManifestSignature = ReadBoolean(values, "LOKI_UPDATE_REQUIRE_MANIFEST_SIGNATURE"),
            CheckInterval = ReadMinutes(values, "LOKI_UPDATE_CHECK_INTERVAL_MINUTES", 360, 15, 1440),
            WatcherEndpoint = values.TryGetValue("LOKI_UPDATE_WATCHER_ENDPOINT", out var watcherEndpoint)
                              && Uri.TryCreate(watcherEndpoint, UriKind.Absolute, out var parsedWatcherEndpoint)
                ? parsedWatcherEndpoint
                : null,
            WatcherSni = values.TryGetValue("LOKI_UPDATE_WATCHER_SNI", out var watcherSni)
                ? NullIfWhiteSpace(watcherSni)
                : null,
            FromWatcherRegister = fromWatcherRegister
        };
    }

    private static bool LoadWatcherPolicy(IDictionary<string, string> values, string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var repository = ReadString(root, "repository");
            var manifestUrl = ReadString(root, "manifestUrl");
            if (repository is null
                || !RepositoryPattern.IsMatch(repository)
                || manifestUrl is null
                || !Uri.TryCreate(manifestUrl, UriKind.Absolute, out _))
            {
                return false;
            }

            values["LOKI_UPDATE_REPOSITORY"] = repository;
            values["LOKI_UPDATE_MANIFEST_URL"] = manifestUrl;
            SetOptional(values, "LOKI_UPDATE_FALLBACK_MANIFEST_URL", ReadString(root, "fallbackManifestUrl"));
            SetOptional(values, "LOKI_UPDATE_CHANNEL", ReadString(root, "channel"));
            SetOptional(values, "LOKI_UPDATE_WATCHER_ENDPOINT", ReadString(root, "watcherEndpoint"));
            SetOptional(values, "LOKI_UPDATE_WATCHER_SNI", ReadString(root, "watcherSni"));
            SetOptional(values, "LOKI_UPDATE_PUBLIC_KEY_PEM", ReadString(root, "manifestPublicKeyPem"));
            if (root.TryGetProperty("requireManifestSignature", out var requireSignature)
                && requireSignature.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                values["LOKI_UPDATE_REQUIRE_MANIFEST_SIGNATURE"] = requireSignature.GetBoolean().ToString();
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static string? ReadString(JsonElement root, string propertyName)
    {
        return root.TryGetProperty(propertyName, out var value)
               && value.ValueKind == JsonValueKind.String
            ? NullIfWhiteSpace(value.GetString())
            : null;
    }

    private static void SetOptional(IDictionary<string, string> values, string key, string? value)
    {
        if (value is not null)
        {
            values[key] = value;
        }
    }

    private static Uri BuildGitHubManifestUrl(string repository)
    {
        return new Uri($"https://github.com/{repository}/releases/latest/download/manifest.json");
    }

    private static void LoadFile(IDictionary<string, string> values, string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        foreach (var rawLine in File.ReadAllLines(path))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            var separator = line.IndexOf('=');
            if (separator <= 0)
            {
                continue;
            }

            var key = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim().Trim('"');
            if (key.Length > 0)
            {
                values[key] = value;
            }
        }
    }

    private static TimeSpan ReadMinutes(
        IReadOnlyDictionary<string, string> values,
        string key,
        int fallback,
        int min,
        int max)
    {
        if (!values.TryGetValue(key, out var value)
            || !int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            parsed = fallback;
        }

        return TimeSpan.FromMinutes(Math.Clamp(parsed, min, max));
    }

    private static bool ReadBoolean(IReadOnlyDictionary<string, string> values, string key)
    {
        return values.TryGetValue(key, out var value)
               && bool.TryParse(value, out var parsed)
               && parsed;
    }

    private static string? NullIfWhiteSpace(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
