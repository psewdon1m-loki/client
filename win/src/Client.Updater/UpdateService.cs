using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Client.Routing;

namespace Client.Updater;

public sealed record UpdateInstallerLaunchRequest(
    string InstallerPath,
    string CurrentVersion,
    string TargetVersion,
    string DataDirectory,
    string AppBaseDirectory);

public interface IUpdateInstallerLauncher
{
    void Start(UpdateInstallerLaunchRequest request);
}

public sealed class DetachedUpdateInstallerLauncher : IUpdateInstallerLauncher
{
    public void Start(UpdateInstallerLaunchRequest request)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The Windows installer can only be launched on Windows.");
        }

        var jobPath = UpdateRollbackCoordinator.Prepare(request);
        var startInfo = new ProcessStartInfo
        {
            FileName = "powershell.exe",
            WorkingDirectory = Path.GetDirectoryName(jobPath)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden
        };
        startInfo.ArgumentList.Add("-NoLogo");
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-ExecutionPolicy");
        startInfo.ArgumentList.Add("Bypass");
        startInfo.ArgumentList.Add("-File");
        startInfo.ArgumentList.Add(Path.Combine(Path.GetDirectoryName(jobPath)!, "apply-update.ps1"));
        startInfo.ArgumentList.Add("-JobPath");
        startInfo.ArgumentList.Add(jobPath);

        if (Process.Start(startInfo) is null)
        {
            throw new InvalidOperationException("The detached update supervisor could not be started.");
        }
    }
}

public sealed class UpdateService
{
    private const long MaxManifestBytes = 1024 * 1024;
    private const long MaxSignatureBytes = 64 * 1024;
    private const long MaxInstallerBytes = 512L * 1024 * 1024;
    private const long MaxRuleSetBytes = 32L * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly HttpClient _httpClient;
    private readonly IUpdateInstallerLauncher _installerLauncher;

    public UpdateService(HttpClient httpClient)
        : this(httpClient, new DetachedUpdateInstallerLauncher())
    {
    }

    public UpdateService(HttpClient httpClient, IUpdateInstallerLauncher installerLauncher)
    {
        _httpClient = httpClient;
        _installerLauncher = installerLauncher;
    }

    public async Task<UpdateCheckResult> CheckAndApplyAsync(
        UpdateEndpointConfig config,
        string currentVersion,
        string dataDirectory,
        string ruleSetsDirectory,
        string appBaseDirectory,
        CancellationToken cancellationToken = default)
    {
        if (!config.IsConfigured)
        {
            return UpdateCheckResult.Skipped("Update policy has not been received from Watcher yet.");
        }

        if (config.RequireManifestSignature && string.IsNullOrWhiteSpace(config.PublicKeyPem))
        {
            return UpdateCheckResult.Fail("Manifest signatures are required, but no public key is configured.");
        }

        UpdateManifest manifest;
        Uri manifestSource;
        try
        {
            var (manifestBytes, source) = await DownloadManifestWithFallbackAsync(config, cancellationToken).ConfigureAwait(false);
            manifest = JsonSerializer.Deserialize<UpdateManifest>(StripUtf8Bom(manifestBytes), JsonOptions)
                       ?? throw new InvalidDataException("Update manifest is empty.");
            manifestSource = source;
            ValidateManifest(config, manifest, currentVersion);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   or IOException
                                   or UnauthorizedAccessException
                                   or TaskCanceledException
                                   or JsonException
                                   or CryptographicException
                                   or InvalidDataException)
        {
            return UpdateCheckResult.Fail($"Update check failed: {ex.Message}");
        }

        if (!string.Equals(manifest.Channel, config.Channel, StringComparison.OrdinalIgnoreCase))
        {
            return UpdateCheckResult.Ok(
                $"Update manifest channel '{manifest.Channel}' ignored.",
                availableVersion: manifest.Version,
                manifestSource: manifestSource);
        }

        var updateAvailable = IsNewerVersion(manifest.Version, currentVersion);
        var mandatoryUpdate = updateAvailable
                              && (manifest.Installer?.Mandatory is true
                                  || IsNewerVersion(manifest.MinimumVersion, currentVersion));

        try
        {
            var updatedRuleSets = await ApplyRuleSetUpdatesAsync(
                    config,
                    manifest,
                    ruleSetsDirectory,
                    cancellationToken)
                .ConfigureAwait(false);

            var appInstallerStarted = false;
            if (updateAvailable)
            {
                if (manifest.Installer is null)
                {
                    return UpdateCheckResult.Fail(
                        $"Update {manifest.Version} is available, but the installer is missing.",
                        updateAvailable: true,
                        mandatoryUpdate,
                        manifest.Version);
                }

                await StartAppUpdateAsync(
                        config,
                        manifest,
                        currentVersion,
                        dataDirectory,
                        appBaseDirectory,
                        cancellationToken)
                    .ConfigureAwait(false);
                appInstallerStarted = true;
            }

            return UpdateCheckResult.Ok(
                appInstallerStarted
                    ? $"App update {manifest.Version} installer started."
                    : $"Client is up to date ({currentVersion}).",
                appInstallerStarted: appInstallerStarted,
                updateAvailable: updateAvailable,
                mandatoryUpdate: mandatoryUpdate,
                availableVersion: manifest.Version,
                watcherChanged: manifest.Watcher is not null,
                updatedRuleSets: updatedRuleSets,
                watcher: manifest.Watcher,
                manifestSource: manifestSource);
        }
        catch (Exception ex) when (ex is HttpRequestException
                                   or IOException
                                   or UnauthorizedAccessException
                                   or TaskCanceledException
                                   or InvalidDataException
                                   or InvalidOperationException
                                   or System.ComponentModel.Win32Exception)
        {
            return UpdateCheckResult.Fail(
                $"Update apply failed: {ex.Message}",
                updateAvailable,
                mandatoryUpdate,
                manifest.Version);
        }
    }

    public static string GetCurrentApplicationVersion()
    {
        var assembly = Assembly.GetEntryAssembly();
        var informationalVersion = assembly?
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?
            .InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informationalVersion))
        {
            return informationalVersion.Split('+', 2)[0];
        }

        return assembly?.GetName().Version?.ToString() ?? "0.0.0";
    }

    private async Task<(byte[] ManifestBytes, Uri Source)> DownloadManifestWithFallbackAsync(
        UpdateEndpointConfig config,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (var manifestUrl in new[] { config.ManifestUrl, config.FallbackManifestUrl }
                     .Where(item => item is not null)
                     .Cast<Uri>()
                     .Distinct())
        {
            try
            {
                ValidateTransportUri(manifestUrl);
                var manifestBytes = await DownloadBytesBoundedAsync(
                        manifestUrl,
                        MaxManifestBytes,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(config.PublicKeyPem))
                {
                    var signatureBytes = await DownloadBytesBoundedAsync(
                            BuildSignatureUri(manifestUrl),
                            MaxSignatureBytes,
                            cancellationToken)
                        .ConfigureAwait(false);
                    if (!VerifySignature(manifestBytes, signatureBytes, config.PublicKeyPem))
                    {
                        throw new CryptographicException("Update manifest signature is invalid.");
                    }
                }
                else if (config.RequireManifestSignature)
                {
                    throw new CryptographicException("Update manifest signature is required.");
                }

                return (manifestBytes, manifestUrl);
            }
            catch (Exception ex) when (ex is HttpRequestException
                                       or IOException
                                       or TaskCanceledException
                                       or CryptographicException
                                       or InvalidDataException)
            {
                lastError = ex;
            }
        }

        throw lastError ?? new HttpRequestException("Update manifest URL is not configured.");
    }

    private async Task<IReadOnlyList<string>> ApplyRuleSetUpdatesAsync(
        UpdateEndpointConfig config,
        UpdateManifest manifest,
        string ruleSetsDirectory,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(ruleSetsDirectory);
        var updated = new List<string>();
        foreach (var asset in manifest.RuleSets)
        {
            var id = RuleSetProvider.GetRuleSetFileId(asset.Id);
            if (string.IsNullOrWhiteSpace(asset.Url) || !IsSha256(asset.Sha256))
            {
                throw new InvalidDataException($"Rule-set '{id}' has incomplete update metadata.");
            }

            var targetPath = Path.Combine(ruleSetsDirectory, id + ".zip");
            if (File.Exists(targetPath)
                && FileHashMatches(targetPath, asset.Sha256)
                && IsValidRuleSetZip(targetPath, id))
            {
                continue;
            }

            await DownloadVerifiedFileAsync(
                    config,
                    CandidateUris(asset.Url, asset.FallbackUrl),
                    targetPath,
                    asset.Sha256,
                    asset.Bytes,
                    MaxRuleSetBytes,
                    path => IsValidRuleSetZip(path, id),
                    cancellationToken)
                .ConfigureAwait(false);
            updated.Add(id);
        }

        return updated;
    }

    private async Task StartAppUpdateAsync(
        UpdateEndpointConfig config,
        UpdateManifest manifest,
        string currentVersion,
        string dataDirectory,
        string appBaseDirectory,
        CancellationToken cancellationToken)
    {
        var installer = manifest.Installer
                        ?? throw new InvalidDataException("Update installer metadata is missing.");
        if (string.IsNullOrWhiteSpace(installer.Url) || !IsSha256(installer.Sha256))
        {
            throw new InvalidDataException("Update installer metadata is incomplete.");
        }

        var installerUri = new Uri(installer.Url, UriKind.Absolute);
        var fileName = Path.GetFileName(Uri.UnescapeDataString(installerUri.AbsolutePath));
        if (string.IsNullOrWhiteSpace(fileName) || !fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            fileName = $"LokiClientSetup-{manifest.Version}-win-x64.exe";
        }

        var updatesDirectory = Path.Combine(dataDirectory, "updates");
        Directory.CreateDirectory(updatesDirectory);
        var installerPath = Path.Combine(updatesDirectory, fileName);
        if (!File.Exists(installerPath) || !FileHashMatches(installerPath, installer.Sha256))
        {
            await DownloadVerifiedFileAsync(
                    config,
                    CandidateUris(installer.Url, installer.FallbackUrl),
                    installerPath,
                    installer.Sha256,
                    installer.Bytes,
                    MaxInstallerBytes,
                    validator: null,
                    cancellationToken)
                .ConfigureAwait(false);
        }

        _installerLauncher.Start(new UpdateInstallerLaunchRequest(
            installerPath,
            currentVersion,
            manifest.Version,
            dataDirectory,
            appBaseDirectory));
    }

    private async Task DownloadVerifiedFileAsync(
        UpdateEndpointConfig config,
        IReadOnlyList<Uri> candidates,
        string targetPath,
        string expectedSha256,
        long? expectedBytes,
        long maxBytes,
        Func<string, bool>? validator,
        CancellationToken cancellationToken)
    {
        Exception? lastError = null;
        foreach (var uri in candidates)
        {
            var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".download";
            try
            {
                ValidateAssetUri(config, uri);
                await DownloadFileBoundedAsync(uri, temporaryPath, maxBytes, cancellationToken).ConfigureAwait(false);
                if (expectedBytes is not null && new FileInfo(temporaryPath).Length != expectedBytes.Value)
                {
                    throw new InvalidDataException($"Size mismatch for '{uri}'.");
                }
                if (!FileHashMatches(temporaryPath, expectedSha256))
                {
                    throw new InvalidDataException($"SHA-256 mismatch for '{uri}'.");
                }

                if (validator is not null && !validator(temporaryPath))
                {
                    throw new InvalidDataException($"Downloaded asset '{uri}' failed validation.");
                }

                File.Move(temporaryPath, targetPath, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is HttpRequestException
                                       or IOException
                                       or UnauthorizedAccessException
                                       or TaskCanceledException
                                       or InvalidDataException)
            {
                lastError = ex;
            }
            finally
            {
                TryDelete(temporaryPath);
            }
        }

        throw lastError ?? new HttpRequestException("No download URL is available for the update asset.");
    }

    private async Task<byte[]> DownloadBytesBoundedAsync(
        Uri uri,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        EnsureContentLength(response, maxBytes);
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var target = new MemoryStream();
        await CopyBoundedAsync(source, target, maxBytes, cancellationToken).ConfigureAwait(false);
        return target.ToArray();
    }

    private async Task DownloadFileBoundedAsync(
        Uri uri,
        string targetPath,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        using var response = await _httpClient
            .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        EnsureContentLength(response, maxBytes);
        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using var target = new FileStream(
            targetPath,
            FileMode.CreateNew,
            FileAccess.Write,
            FileShare.None,
            81920,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        await CopyBoundedAsync(source, target, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    private static async Task CopyBoundedAsync(
        Stream source,
        Stream target,
        long maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            var read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return;
            }

            total += read;
            if (total > maxBytes)
            {
                throw new InvalidDataException($"Update asset exceeds the {maxBytes}-byte limit.");
            }

            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    private static void ValidateManifest(
        UpdateEndpointConfig config,
        UpdateManifest manifest,
        string currentVersion)
    {
        if (manifest.SchemaVersion is < 1 or > 2)
        {
            throw new InvalidDataException("Update manifest schema is unsupported.");
        }

        if (manifest.SchemaVersion == 2
            && (!string.Equals(manifest.ProductRole, "vpn-enus-windows-client", StringComparison.Ordinal)
                || !string.Equals(manifest.Runtime, "win-x64", StringComparison.Ordinal)
                || !string.Equals(manifest.ApiCompatibility, "watcher-v1", StringComparison.Ordinal)))
        {
            throw new InvalidDataException("Update manifest product identity is invalid.");
        }

        if (ParseVersion(manifest.Version) is null)
        {
            throw new InvalidDataException("Update manifest version is invalid.");
        }

        if (ParseVersion(currentVersion) is null)
        {
            throw new InvalidDataException("Current client version is invalid.");
        }

        if (!string.IsNullOrWhiteSpace(manifest.MinimumVersion)
            && ParseVersion(manifest.MinimumVersion) is null)
        {
            throw new InvalidDataException("Minimum client version is invalid.");
        }

        if (!string.IsNullOrWhiteSpace(config.Repository)
            && !string.IsNullOrWhiteSpace(manifest.Repository)
            && !string.Equals(config.Repository, manifest.Repository, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                $"Manifest repository '{manifest.Repository}' does not match Watcher policy '{config.Repository}'.");
        }

        if (manifest.SchemaVersion == 2
            && (manifest.Installer is null
                || string.IsNullOrWhiteSpace(manifest.Installer.Url)
                || !Uri.TryCreate(manifest.Installer.Url, UriKind.Absolute, out _)
                || !IsSha256(manifest.Installer.Sha256)
                || manifest.Installer.Bytes is null or <= 0 or > MaxInstallerBytes))
        {
            throw new InvalidDataException("Update installer contract is invalid.");
        }

        if (manifest.SchemaVersion == 2
            && (manifest.RuleSets.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != manifest.RuleSets.Count
                || manifest.RuleSets.Any(item => string.IsNullOrWhiteSpace(item.Id)
                                                 || string.IsNullOrWhiteSpace(item.Url)
                                                 || !Uri.TryCreate(item.Url, UriKind.Absolute, out _)
                                                 || !IsSha256(item.Sha256)
                                                 || item.Bytes is null or <= 0 or > MaxRuleSetBytes)))
        {
            throw new InvalidDataException("Update rule-set contract is invalid.");
        }
    }

    private static void ValidateTransportUri(Uri uri)
    {
        if (uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) && uri.IsLoopback)
        {
            return;
        }

        throw new InvalidDataException($"Update URL '{uri}' must use HTTPS or loopback HTTP.");
    }

    private static void ValidateAssetUri(UpdateEndpointConfig config, Uri uri)
    {
        ValidateTransportUri(uri);
        if (uri.IsLoopback)
        {
            return;
        }

        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            && !string.IsNullOrWhiteSpace(config.Repository))
        {
            var expectedPrefix = $"/{config.Repository}/releases/download/";
            if (uri.AbsolutePath.StartsWith(expectedPrefix, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            throw new InvalidDataException(
                $"GitHub update asset does not belong to Watcher repository '{config.Repository}'.");
        }

        var trustedHosts = new[]
        {
            config.ManifestUrl?.Host,
            config.FallbackManifestUrl?.Host,
            config.WatcherEndpoint?.Host
        };
        if (trustedHosts.Any(host =>
                !string.IsNullOrWhiteSpace(host)
                && string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        throw new InvalidDataException($"Update asset host '{uri.Host}' is not allowed by Watcher policy.");
    }

    private static IReadOnlyList<Uri> CandidateUris(string primary, string? fallback)
    {
        return new[] { primary, fallback }
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => new Uri(value!, UriKind.Absolute))
            .Distinct()
            .ToArray();
    }

    private static Uri BuildSignatureUri(Uri manifestUri)
    {
        var builder = new UriBuilder(manifestUri)
        {
            Path = manifestUri.AbsolutePath + ".sig"
        };
        return builder.Uri;
    }

    private static void EnsureContentLength(HttpResponseMessage response, long maxBytes)
    {
        var length = response.Content.Headers.ContentLength;
        if (length.HasValue && length.Value > maxBytes)
        {
            throw new InvalidDataException($"Update asset exceeds the {maxBytes}-byte limit.");
        }
    }

    private static bool IsValidRuleSetZip(string zipPath, string id)
    {
        try
        {
            return new RuleSetProvider().LoadRemoteArchive(zipPath, id) is { Rules.Count: > 0 };
        }
        catch (Exception ex) when (ex is IOException
                                   or InvalidDataException
                                   or UnauthorizedAccessException
                                   or JsonException)
        {
            return false;
        }
    }

    private static bool FileHashMatches(string path, string expectedSha256)
    {
        if (!File.Exists(path) || !IsSha256(expectedSha256))
        {
            return false;
        }

        using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        return string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSha256(string? value)
    {
        return value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }

    private static bool VerifySignature(byte[] payload, byte[] signaturePayload, string publicKeyPem)
    {
        var signatureText = Encoding.UTF8.GetString(signaturePayload).Trim();
        var signature = TryFromBase64(signatureText) ?? signaturePayload;
        using var rsa = RSA.Create();
        rsa.ImportFromPem(publicKeyPem);
        return rsa.VerifyData(payload, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static ReadOnlySpan<byte> StripUtf8Bom(byte[] value)
    {
        return value.Length >= 3 && value[0] == 0xEF && value[1] == 0xBB && value[2] == 0xBF
            ? value.AsSpan(3)
            : value;
    }

    private static byte[]? TryFromBase64(string value)
    {
        try
        {
            return Convert.FromBase64String(value);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static bool IsNewerVersion(string? candidate, string current)
    {
        var candidateVersion = ParseVersion(candidate);
        var currentVersion = ParseVersion(current);
        return candidateVersion is not null && currentVersion is not null && candidateVersion > currentVersion;
    }

    private static Version? ParseVersion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().TrimStart('v', 'V').Split('-', '+')[0];
        return Version.TryParse(normalized, out var version) ? version : null;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
