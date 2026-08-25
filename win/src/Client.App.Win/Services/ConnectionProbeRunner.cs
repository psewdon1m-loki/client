using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using Client.Core;
using Client.Routing;
using Client.Transport.Xray;

namespace Client.App.Win.Services;

public sealed class PreparedConnectionRuntime : IAsyncDisposable
{
    private int _disposed;

    public required ProxyProfile Profile { get; init; }
    public required XrayProcessManager Manager { get; init; }
    public required ConnectionHealthSnapshot Health { get; init; }
    public required string Config { get; init; }
    public required string RuntimeDirectory { get; init; }
    public required int SocksPort { get; init; }
    public required int HttpPort { get; init; }

    public void TakeOwnership()
    {
        Interlocked.Exchange(ref _disposed, 1);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await Manager.StopAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (Directory.Exists(RuntimeDirectory))
            {
                Directory.Delete(RuntimeDirectory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}

public sealed class ConnectionProbeRunner(
    AppPaths paths,
    XrayConfigRenderer renderer,
    XrayConfigValidator validator,
    RuleSetProvider ruleSetProvider,
    OzonDirectRuleProvider ozonProvider)
{
    private static readonly string[] ProbeTargets =
    [
        "https://www.gstatic.com/generate_204",
        "https://www.google.com/generate_204",
        "https://www.cloudflare.com/cdn-cgi/trace"
    ];

    public async Task<PreparedConnectionRuntime> PrepareAsync(
        ProxyProfile profile,
        AppSettings settings,
        ConnectionHealthSnapshot? previous,
        CancellationToken cancellationToken = default)
    {
        var ports = ReserveProbePorts();
        var runtimeDirectory = Path.Combine(paths.RuntimeDirectory, "probes", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runtimeDirectory);
        var probeSettings = settings with
        {
            SocksPort = ports.Socks,
            HttpPort = ports.Http
        };
        var ozonRule = ozonProvider.LoadOrDefault(Path.Combine(paths.OverridesDirectory, "ozon.direct.json"));
        var ruleSet = ruleSetProvider.LoadRuleSetOrDefault(paths.RuleSetsDirectory, settings.RoutingMode, ozonRule);
        var probeRule = new RoutingRule
        {
            OutboundTag = "proxy",
            Domains =
            [
                "www.gstatic.com",
                "www.google.com",
                "www.cloudflare.com",
                "speed.cloudflare.com"
            ],
            Remarks = "Connection health probes"
        };
        var config = renderer.Render(profile, probeSettings, [probeRule, .. ruleSet.Rules], ruleSet.DomainStrategy);
        var revision = ConnectionProfileRevision.Compute(profile);
        var manager = new XrayProcessManager();
        var configPath = Path.Combine(runtimeDirectory, "config.json");

        var jsonValidation = validator.ValidateJson(config);
        if (!jsonValidation.Success)
        {
            return FailedRuntime(profile, manager, config, runtimeDirectory, ports, revision, previous, "CONFIG_INVALID");
        }

        await File.WriteAllTextAsync(configPath, config, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
        var coreValidation = await ValidateWithXrayAsync(
            Path.Combine(paths.RuntimeDirectory, "xray.exe"),
            configPath,
            paths.RuntimeDirectory,
            cancellationToken).ConfigureAwait(false);
        if (!coreValidation)
        {
            return FailedRuntime(profile, manager, config, runtimeDirectory, ports, revision, previous, "XRAY_CONFIG_REJECTED");
        }

        var started = await manager.StartAsync(new XrayRuntimeOptions
        {
            XrayExecutablePath = Path.Combine(paths.RuntimeDirectory, "xray.exe"),
            WorkingDirectory = paths.RuntimeDirectory,
            ConfigPath = configPath,
            SocksPort = ports.Socks,
            HttpPort = ports.Http
        }, cancellationToken).ConfigureAwait(false);
        if (!started.Success)
        {
            return FailedRuntime(profile, manager, config, runtimeDirectory, ports, revision, previous, "XRAY_START_FAILED");
        }

        var health = await MeasureAsync(
            profile.Id,
            revision,
            ports.Http,
            previous,
            cancellationToken).ConfigureAwait(false);
        return new PreparedConnectionRuntime
        {
            Profile = profile,
            Manager = manager,
            Health = health,
            Config = config,
            RuntimeDirectory = runtimeDirectory,
            SocksPort = ports.Socks,
            HttpPort = ports.Http
        };
    }

    public Task<ConnectionHealthSnapshot> VerifyActiveAsync(
        string profileId,
        string configRevision,
        int httpPort,
        ConnectionHealthSnapshot? previous,
        CancellationToken cancellationToken = default)
    {
        return MeasureAsync(profileId, configRevision, httpPort, previous, cancellationToken, includeThroughput: false);
    }

    private static PreparedConnectionRuntime FailedRuntime(
        ProxyProfile profile,
        XrayProcessManager manager,
        string config,
        string runtimeDirectory,
        (int Socks, int Http) ports,
        string revision,
        ConnectionHealthSnapshot? previous,
        string reasonCode)
    {
        return new PreparedConnectionRuntime
        {
            Profile = profile,
            Manager = manager,
            Config = config,
            RuntimeDirectory = runtimeDirectory,
            SocksPort = ports.Socks,
            HttpPort = ports.Http,
            Health = new ConnectionHealthSnapshot
            {
                ProfileId = profile.Id,
                ConfigRevision = revision,
                Status = ConnectionHealthStatuses.Fail,
                ReasonCode = reasonCode,
                Attempts = 0,
                SuccessfulAttempts = 0,
                Relevance = 0,
                ConsecutiveFailures = (previous?.ConsecutiveFailures ?? 0) + 1
            }
        };
    }

    private static async Task<ConnectionHealthSnapshot> MeasureAsync(
        string profileId,
        string configRevision,
        int httpPort,
        ConnectionHealthSnapshot? previous,
        CancellationToken cancellationToken,
        bool includeThroughput = true)
    {
        var observations = new List<double>();
        var attempts = 0;
        using var client = CreateProxyClient(httpPort, TimeSpan.FromSeconds(4));
        foreach (var target in ProbeTargets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            attempts++;
            var watch = Stopwatch.StartNew();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, target);
                using var response = await client.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken).ConfigureAwait(false);
                watch.Stop();
                if (response.IsSuccessStatusCode)
                {
                    observations.Add(watch.Elapsed.TotalMilliseconds);
                }
            }
            catch (Exception ex) when (
                !cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or TaskCanceledException or IOException)
            {
            }
        }

        var successful = observations.Count;
        if (successful == 0)
        {
            var directAvailable = await HasDirectInternetAsync(cancellationToken).ConfigureAwait(false);
            var status = directAvailable ? ConnectionHealthStatuses.Fail : ConnectionHealthStatuses.Unknown;
            return new ConnectionHealthSnapshot
            {
                ProfileId = profileId,
                ConfigRevision = configRevision,
                Status = status,
                ReasonCode = directAvailable ? "AUTHENTICATED_E2E_FAILED" : "DIRECT_NETWORK_UNAVAILABLE",
                Attempts = attempts,
                SuccessfulAttempts = 0,
                Relevance = 0,
                ConsecutivePasses = 0,
                ConsecutiveFailures = directAvailable
                    ? (previous?.ConsecutiveFailures ?? 0) + 1
                    : previous?.ConsecutiveFailures ?? 0
            };
        }

        var latency = Median(observations);
        var throughput = includeThroughput
            ? await MeasureSmallDownloadAsync(client, cancellationToken).ConfigureAwait(false)
            : previous?.ThroughputMbps;
        var consecutivePasses = (previous?.ConsecutivePasses ?? 0) + 1;
        return new ConnectionHealthSnapshot
        {
            ProfileId = profileId,
            ConfigRevision = configRevision,
            Status = ConnectionHealthStatuses.Pass,
            ReasonCode = "AUTHENTICATED_E2E_SUCCEEDED",
            Attempts = attempts,
            SuccessfulAttempts = successful,
            MedianLatencyMs = Math.Round(latency, 1),
            ThroughputMbps = throughput.HasValue ? Math.Round(throughput.Value, 2) : null,
            Relevance = ConnectionRelevanceCalculator.Calculate(
                attempts,
                successful,
                latency,
                throughput,
                consecutivePasses),
            ConsecutivePasses = consecutivePasses,
            ConsecutiveFailures = 0
        };
    }

    private static HttpClient CreateProxyClient(int port, TimeSpan timeout)
    {
        return new HttpClient(new SocketsHttpHandler
        {
            UseProxy = true,
            Proxy = new WebProxy($"http://127.0.0.1:{port}"),
            ConnectTimeout = timeout,
            AutomaticDecompression = DecompressionMethods.None
        })
        {
            Timeout = timeout
        };
    }

    private static async Task<bool> HasDirectInternetAsync(CancellationToken cancellationToken)
    {
        using var client = new HttpClient(new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3)
        })
        {
            Timeout = TimeSpan.FromSeconds(3)
        };
        foreach (var target in new[] { ProbeTargets[0], ProbeTargets[2] })
        {
            try
            {
                using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                    .ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    return true;
                }
            }
            catch (Exception ex) when (
                !cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or TaskCanceledException or IOException)
            {
            }
        }

        return false;
    }

    private static async Task<double?> MeasureSmallDownloadAsync(
        HttpClient client,
        CancellationToken cancellationToken)
    {
        const int requestedBytes = 256 * 1024;
        try
        {
            var target = $"https://speed.cloudflare.com/__down?bytes={requestedBytes}&cache={Guid.NewGuid():N}";
            var watch = Stopwatch.StartNew();
            using var response = await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            var total = 0;
            while (total < requestedBytes)
            {
                var read = await stream.ReadAsync(
                    buffer.AsMemory(0, Math.Min(buffer.Length, requestedBytes - total)),
                    cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
            }

            watch.Stop();
            return total <= 0 || watch.Elapsed.TotalSeconds <= 0
                ? null
                : total * 8d / watch.Elapsed.TotalSeconds / 1_000_000d;
        }
        catch (Exception ex) when (
            !cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    private static async Task<bool> ValidateWithXrayAsync(
        string executablePath,
        string configPath,
        string workingDirectory,
        CancellationToken cancellationToken)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = executablePath,
                Arguments = $"run -test -config \"{configPath}\"",
                WorkingDirectory = workingDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            }
        };
        if (!process.Start())
        {
            return false;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            return false;
        }
    }

    private static (int Socks, int Http) ReserveProbePorts()
    {
        var socks = GetFreeTcpPort();
        var http = GetFreeTcpPort();
        while (http == socks)
        {
            http = GetFreeTcpPort();
        }

        return (socks, http);
    }

    private static int GetFreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static double Median(IReadOnlyCollection<double> values)
    {
        var sorted = values.Order().ToArray();
        var middle = sorted.Length / 2;
        return sorted.Length % 2 == 0
            ? (sorted[middle - 1] + sorted[middle]) / 2
            : sorted[middle];
    }
}
