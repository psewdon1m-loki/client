using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Client.Routing;
using Client.Updater;

namespace Client.Tests;

public sealed class UpdateServiceTests
{
    [Fact]
    public async Task CheckAndApplyAsync_UpdatesRuleSetZipAndReturnsWatcherConfig()
    {
        var directory = Path.Combine(Path.GetTempPath(), "loki-update-test-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(directory, "data");
        var ruleSetsDirectory = Path.Combine(dataDirectory, "assets", "rule-sets");
        Directory.CreateDirectory(ruleSetsDirectory);

        try
        {
            var zipBytes = CreateRuleSetZip();
            var manifest = new
            {
                channel = "stable",
                version = "0.1.0",
                ruleSets = new[]
                {
                    new
                    {
                        id = "global",
                        version = "test",
                        url = "https://updates.example.test/global.zip",
                        sha256 = Sha256(zipBytes)
                    }
                },
                watcher = new
                {
                    endpoint = "https://watcher.example.test",
                    sni = ""
                }
            };

            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
            {
                ["https://updates.example.test/manifest.json"] = manifestBytes,
                ["https://updates.example.test/global.zip"] = zipBytes
            })));

            var result = await service.CheckAndApplyAsync(
                new UpdateEndpointConfig
                {
                    ManifestUrl = new Uri("https://updates.example.test/manifest.json")
                },
                "0.1.0",
                dataDirectory,
                ruleSetsDirectory,
                directory);

            Assert.True(result.Success, result.Message);
            Assert.Contains("global", result.UpdatedRuleSets);
            Assert.Equal("https://watcher.example.test", result.Watcher?.Endpoint);
            Assert.Equal("https://updates.example.test/manifest.json", result.ManifestSource?.ToString());
            Assert.True(File.Exists(Path.Combine(ruleSetsDirectory, "global.zip")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RuleSetProvider_RejectsInvalidRemoteArchiveInsteadOfUsingFallbackRules()
    {
        var path = Path.Combine(Path.GetTempPath(), "loki-invalid-rules-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("global.json");
                using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
                writer.Write("{not-valid-json}");
            }

            Assert.Null(new RuleSetProvider().LoadRemoteArchive(path, "global"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task CheckAndApplyAsync_SkipsWhenManifestUrlIsMissing()
    {
        var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>())));

        var result = await service.CheckAndApplyAsync(
            new UpdateEndpointConfig(),
            "0.1.0",
            Path.GetTempPath(),
            Path.GetTempPath(),
            Path.GetTempPath());

        Assert.True(result.Success);
        Assert.True(result.ManifestUnavailable);
    }

    [Fact]
    public async Task CheckAndApplyAsync_AcceptsUtf8BomManifest()
    {
        var manifest = new
        {
            channel = "stable",
            version = "0.1.0"
        };
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var bomManifestBytes = Encoding.UTF8.GetPreamble().Concat(manifestBytes).ToArray();
        var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
        {
            ["https://updates.example.test/manifest.json"] = bomManifestBytes
        })));

        var result = await service.CheckAndApplyAsync(
            new UpdateEndpointConfig
            {
                ManifestUrl = new Uri("https://updates.example.test/manifest.json")
            },
            "0.1.0",
            Path.GetTempPath(),
            Path.GetTempPath(),
            Path.GetTempPath());

        Assert.True(result.Success, result.Message);
        Assert.False(result.ManifestUnavailable);
    }

    [Fact]
    public async Task CheckAndApplyAsync_UsesFallbackManifestWhenPrimaryUnavailable()
    {
        var manifest = new
        {
            channel = "stable",
            version = "0.1.0",
            watcher = new
            {
                endpoint = "https://watcher-fallback.example.test"
            }
        };
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
        {
            ["https://updates.example.test/fallback-manifest.json"] = manifestBytes
        })));

        var result = await service.CheckAndApplyAsync(
            new UpdateEndpointConfig
            {
                ManifestUrl = new Uri("https://updates.example.test/primary-manifest.json"),
                FallbackManifestUrl = new Uri("https://updates.example.test/fallback-manifest.json")
            },
            "0.1.0",
            Path.GetTempPath(),
            Path.GetTempPath(),
            Path.GetTempPath());

        Assert.True(result.Success, result.Message);
        Assert.Equal("https://watcher-fallback.example.test", result.Watcher?.Endpoint);
        Assert.Equal("https://updates.example.test/fallback-manifest.json", result.ManifestSource?.ToString());
    }

    [Fact]
    public async Task CheckAndApplyAsync_DownloadsVerifiedNewerInstallerAndUsesLauncher()
    {
        var directory = Path.Combine(Path.GetTempPath(), "loki-installer-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var installerBytes = Encoding.UTF8.GetBytes("verified installer payload");
            const string installerUrl = "https://github.com/owner/client/releases/download/v0.2.0/LokiClientSetup-0.2.0-win-x64.exe";
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                channel = "stable",
                repository = "owner/client",
                version = "0.2.0",
                minimumVersion = "0.2.0",
                installer = new
                {
                    url = installerUrl,
                    sha256 = Sha256(installerBytes),
                    mandatory = true
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var launcher = new RecordingInstallerLauncher();
            var service = new UpdateService(
                new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
                {
                    ["https://updates.example.test/manifest.json"] = manifestBytes,
                    [installerUrl] = installerBytes
                })),
                launcher);

            var result = await service.CheckAndApplyAsync(
                new UpdateEndpointConfig
                {
                    Repository = "owner/client",
                    ManifestUrl = new Uri("https://updates.example.test/manifest.json")
                },
                "0.1.0",
                directory,
                Path.Combine(directory, "rules"),
                Path.Combine(directory, "app"));

            Assert.True(result.Success, result.Message);
            Assert.True(result.UpdateAvailable);
            Assert.True(result.MandatoryUpdate);
            Assert.True(result.AppInstallerStarted);
            Assert.Equal("0.2.0", result.AvailableVersion);
            var launch = Assert.Single(launcher.Requests);
            Assert.Equal("0.2.0", launch.TargetVersion);
            Assert.Equal("0.1.0", launch.CurrentVersion);
            Assert.True(File.Exists(launch.InstallerPath));
            Assert.Equal(Sha256(installerBytes), Sha256(await File.ReadAllBytesAsync(launch.InstallerPath)));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void RollbackCoordinator_SnapshotsOutsideResetDirectoryAndAcceptsMatchingCandidate()
    {
        var root = Path.Combine(Path.GetTempPath(), "loki-update-rollback-" + Guid.NewGuid().ToString("N"));
        var dataDirectory = Path.Combine(root, "LokiClient");
        var appDirectory = Path.Combine(root, "app");
        var updatesDirectory = Path.Combine(dataDirectory, "updates");
        Directory.CreateDirectory(updatesDirectory);
        Directory.CreateDirectory(appDirectory);
        var installerPath = Path.Combine(updatesDirectory, "LokiClientSetup-0.2.0-win-x64.exe");
        File.WriteAllText(installerPath, "installer");
        File.WriteAllText(Path.Combine(dataDirectory, "client.db"), "old-state");
        File.WriteAllText(Path.Combine(appDirectory, "Client.App.Win.exe"), "old-app");
        File.WriteAllText(Path.Combine(appDirectory, "old.dll"), "old-library");

        try
        {
            var jobPath = UpdateRollbackCoordinator.Prepare(new UpdateInstallerLaunchRequest(
                installerPath,
                "0.1.0",
                "0.2.0",
                dataDirectory,
                appDirectory));

            Assert.DoesNotContain(dataDirectory + Path.DirectorySeparatorChar, jobPath, StringComparison.OrdinalIgnoreCase);
            var job = JsonSerializer.Deserialize<UpdateRollbackJob>(File.ReadAllText(jobPath));
            Assert.NotNull(job);
            Assert.True(File.Exists(Path.Combine(job!.RollbackDirectory, "Client.App.Win.exe")));
            Assert.True(File.Exists(Path.Combine(job.DataRollbackDirectory, "client.db")));
            Assert.StartsWith(
                Path.GetDirectoryName(jobPath),
                job.DataRollbackDirectory,
                StringComparison.OrdinalIgnoreCase);
            Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(jobPath)!, "apply-update.ps1")));

            UpdateCandidateHealth.MarkHealthyIfCandidate(
                ["--update-candidate-job", jobPath],
                "0.2.0",
                dataDirectory);
            var marker = JsonDocument.Parse(File.ReadAllText(job.HealthyMarkerPath));
            Assert.Equal(job.Token, marker.RootElement.GetProperty("token").GetString());
            Assert.Equal("0.2.0", marker.RootElement.GetProperty("version").GetString());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CheckAndApplyAsync_RejectsSchemaTwoWithWrongProductRole()
    {
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 2,
            productRole = "watcher-control-plane",
            runtime = "win-x64",
            apiCompatibility = "watcher-v1",
            channel = "stable",
            version = "0.2.0"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
        {
            ["https://updates.example.test/manifest.json"] = manifestBytes
        })));

        var result = await service.CheckAndApplyAsync(
            new UpdateEndpointConfig { ManifestUrl = new Uri("https://updates.example.test/manifest.json") },
            "0.1.0",
            Path.GetTempPath(),
            Path.GetTempPath(),
            Path.GetTempPath());

        Assert.False(result.Success);
        Assert.Contains("product identity", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckAndApplyAsync_UsesAssetFallbackAndCleansFailedTemporaryFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), "loki-asset-fallback-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var installerBytes = Encoding.UTF8.GetBytes("fallback installer payload");
            const string primaryUrl = "https://watcher.example.test/assets/LokiClientSetup-0.2.0-win-x64.exe";
            const string fallbackUrl = "https://github.com/owner/client/releases/download/v0.2.0/LokiClientSetup-0.2.0-win-x64.exe";
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                channel = "stable",
                repository = "owner/client",
                version = "0.2.0",
                installer = new
                {
                    url = primaryUrl,
                    fallbackUrl,
                    sha256 = Sha256(installerBytes)
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var launcher = new RecordingInstallerLauncher();
            var service = new UpdateService(
                new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
                {
                    ["https://updates.example.test/manifest.json"] = manifestBytes,
                    [fallbackUrl] = installerBytes
                })),
                launcher);

            var result = await service.CheckAndApplyAsync(
                new UpdateEndpointConfig
                {
                    Repository = "owner/client",
                    ManifestUrl = new Uri("https://updates.example.test/manifest.json")
                },
                "0.1.0",
                directory,
                Path.Combine(directory, "rules"),
                Path.Combine(directory, "app"));

            Assert.True(result.Success, result.Message);
            Assert.Single(launcher.Requests);
            Assert.Empty(Directory.GetFiles(Path.Combine(directory, "updates"), "*.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckAndApplyAsync_RejectsHashMismatchWithoutLaunchingInstaller()
    {
        var directory = Path.Combine(Path.GetTempPath(), "loki-installer-hash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var installerBytes = Encoding.UTF8.GetBytes("corrupt installer payload");
            const string installerUrl = "https://github.com/owner/client/releases/download/v0.2.0/LokiClientSetup-0.2.0-win-x64.exe";
            var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
            {
                channel = "stable",
                repository = "owner/client",
                version = "0.2.0",
                installer = new
                {
                    url = installerUrl,
                    sha256 = new string('a', 64)
                }
            }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            var launcher = new RecordingInstallerLauncher();
            var service = new UpdateService(
                new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
                {
                    ["https://updates.example.test/manifest.json"] = manifestBytes,
                    [installerUrl] = installerBytes
                })),
                launcher);

            var result = await service.CheckAndApplyAsync(
                new UpdateEndpointConfig
                {
                    Repository = "owner/client",
                    ManifestUrl = new Uri("https://updates.example.test/manifest.json")
                },
                "0.1.0",
                directory,
                Path.Combine(directory, "rules"),
                Path.Combine(directory, "app"));

            Assert.False(result.Success);
            Assert.True(result.UpdateAvailable);
            Assert.Contains("SHA-256 mismatch", result.Message, StringComparison.Ordinal);
            Assert.Empty(launcher.Requests);
            Assert.Empty(Directory.GetFiles(Path.Combine(directory, "updates"), "*.download"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public void EndpointConfig_LoadsRepositoryPolicyReceivedFromWatcher()
    {
        var directory = Path.Combine(Path.GetTempPath(), "loki-update-policy-" + Guid.NewGuid().ToString("N"));
        var appDirectory = Path.Combine(directory, "app");
        var dataDirectory = Path.Combine(directory, "data");
        Directory.CreateDirectory(appDirectory);
        Directory.CreateDirectory(Path.Combine(dataDirectory, "updates"));
        var previousRepository = Environment.GetEnvironmentVariable("LOKI_UPDATE_REPOSITORY");
        var previousManifestUrl = Environment.GetEnvironmentVariable("LOKI_UPDATE_MANIFEST_URL");
        try
        {
            Environment.SetEnvironmentVariable("LOKI_UPDATE_REPOSITORY", "environment/legacy-client");
            Environment.SetEnvironmentVariable(
                "LOKI_UPDATE_MANIFEST_URL",
                "https://github.com/environment/legacy-client/releases/latest/download/manifest.json");
            File.WriteAllText(
                Path.Combine(appDirectory, "loki.env"),
                "LOKI_UPDATE_MANIFEST_URL=https://legacy.example.test/manifest.json\n" +
                "LOKI_UPDATE_FALLBACK_MANIFEST_URL=https://github.com/legacy/repository/releases/latest/download/manifest.json\n");
            File.WriteAllText(
                Path.Combine(dataDirectory, "updates", "watcher-policy.json"),
                """
                {
                  "repository": "owner/client",
                  "manifestUrl": "https://github.com/owner/client/releases/latest/download/manifest.json",
                  "fallbackManifestUrl": "https://watcher.example.test/manifest.json",
                  "channel": "stable",
                  "watcherEndpoint": "https://watcher.example.test",
                  "watcherSni": "watcher.example.test"
                }
                """);

            var config = UpdateEndpointConfigLoader.Load(appDirectory, dataDirectory);

            Assert.True(config.FromWatcherRegister);
            Assert.Equal("owner/client", config.Repository);
            Assert.Equal("https://github.com/owner/client/releases/latest/download/manifest.json", config.ManifestUrl?.ToString());
            Assert.Equal("https://watcher.example.test/manifest.json", config.FallbackManifestUrl?.ToString());
            Assert.Equal("https://watcher.example.test/", config.WatcherEndpoint?.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("LOKI_UPDATE_REPOSITORY", previousRepository);
            Environment.SetEnvironmentVariable("LOKI_UPDATE_MANIFEST_URL", previousManifestUrl);
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task CheckAndApplyAsync_VerifiesRequiredManifestSignature()
    {
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            channel = "stable",
            repository = "owner/client",
            version = "0.1.0"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        using var rsa = RSA.Create(2048);
        var signature = Convert.ToBase64String(
            rsa.SignData(manifestBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
        {
            ["https://updates.example.test/manifest.json"] = manifestBytes,
            ["https://updates.example.test/manifest.json.sig"] = Encoding.UTF8.GetBytes(signature)
        })));

        var result = await service.CheckAndApplyAsync(
            new UpdateEndpointConfig
            {
                Repository = "owner/client",
                ManifestUrl = new Uri("https://updates.example.test/manifest.json"),
                PublicKeyPem = rsa.ExportSubjectPublicKeyInfoPem(),
                RequireManifestSignature = true
            },
            "0.1.0",
            Path.GetTempPath(),
            Path.GetTempPath(),
            Path.GetTempPath());

        Assert.True(result.Success, result.Message);
    }

    [Fact]
    public async Task CheckAndApplyAsync_RejectsManifestFromDifferentRepository()
    {
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            channel = "stable",
            repository = "attacker/repository",
            version = "0.2.0"
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var service = new UpdateService(new HttpClient(new StaticResponseHandler(new Dictionary<string, byte[]>
        {
            ["https://updates.example.test/manifest.json"] = manifestBytes
        })));

        var result = await service.CheckAndApplyAsync(
            new UpdateEndpointConfig
            {
                Repository = "owner/client",
                ManifestUrl = new Uri("https://updates.example.test/manifest.json")
            },
            "0.1.0",
            Path.GetTempPath(),
            Path.GetTempPath(),
            Path.GetTempPath());

        Assert.False(result.Success);
        Assert.Contains("does not match Watcher policy", result.Message, StringComparison.Ordinal);
    }

    private static byte[] CreateRuleSetZip()
    {
        using var stream = new MemoryStream();
        using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry("global.json");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("""
            {
              "id": "global",
              "rules": [
                {
                  "outboundTag": "proxy",
                  "port": "0-65535",
                  "remarks": "proxy everything"
                }
              ]
            }
            """);
        }

        return stream.ToArray();
    }

    private static string Sha256(byte[] value)
    {
        return Convert.ToHexString(SHA256.HashData(value)).ToLowerInvariant();
    }

    private sealed class StaticResponseHandler(IReadOnlyDictionary<string, byte[]> responses) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (!responses.TryGetValue(request.RequestUri?.ToString() ?? string.Empty, out var body))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(body)
            });
        }
    }

    private sealed class RecordingInstallerLauncher : IUpdateInstallerLauncher
    {
        public List<UpdateInstallerLaunchRequest> Requests { get; } = [];

        public void Start(UpdateInstallerLaunchRequest request)
        {
            Requests.Add(request);
        }
    }
}
