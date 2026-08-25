using System.IO;
using System.Text;
using System.Text.Json;
using Client.Core;
using Client.Profiles;
using Client.Storage;
using Client.Telemetry;
using LokiTrafficLab;

namespace Client.App.Win.Services;

public sealed class FullAnalyticsService(
    AppPaths paths,
    ProfileRepository profiles,
    TelemetryService telemetry,
    SimpleFileLogger logger)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly string _statePath = Path.Combine(paths.DataDirectory, "analytics", "schedule.json");
    private readonly SemaphoreSlim _configurationGate = new(1, 1);
    private readonly SemaphoreSlim _runGate = new(1, 1);
    private CancellationTokenSource? _loopCancellation;
    private Task? _loop;

    public async Task ConfigureAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        await _configurationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (enabled && _loopCancellation is not null)
            {
                return;
            }
            if (!enabled)
            {
                await StopLoopAsync().ConfigureAwait(false);
                return;
            }

            _loopCancellation = new CancellationTokenSource();
            _loop = RunLoopAsync(_loopCancellation.Token);
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _configurationGate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopLoopAsync().ConfigureAwait(false);
        }
        finally
        {
            _configurationGate.Release();
        }
    }

    internal async Task RunOnceAsync(DateTime localNow, CancellationToken cancellationToken)
    {
        if (!await _runGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await SaveLastAttemptDateAsync(DateOnly.FromDateTime(localNow), cancellationToken).ConfigureAwait(false);
            var profileList = await profiles.ListAsync(cancellationToken).ConfigureAwait(false);
            var vlessUris = profileList.Where(profile => profile.IsVless).Select(VlessFormatter.Format).ToArray();
            if (vlessUris.Length == 0)
            {
                await QueueExecutionFailureAsync("NO_PROFILES", "No VLESS profiles were available for the scheduled run.", localNow, cancellationToken).ConfigureAwait(false);
                return;
            }

            await logger.InfoAsync($"Full analytics started | profiles={vlessUris.Length} | local={localNow:O}", cancellationToken).ConfigureAwait(false);
            var result = await EmbeddedAnalyticsRunner.RunNormalJsonAsync(
                vlessUris,
                Path.Combine(paths.RuntimeDirectory, "xray.exe"),
                "cake-client-scheduled-05-00",
                cancellationToken: cancellationToken).ConfigureAwait(false);
            await telemetry.EnqueueFullAnalyticsAsync(
                result.Report,
                result.Outcome,
                $"traffic-lab-{EmbeddedAnalyticsRunner.EngineVersion}",
                new Dictionary<string, object?>
                {
                    ["runId"] = result.RunId,
                    ["outcome"] = result.Outcome,
                    ["profileCount"] = vlessUris.Length,
                    ["exitCode"] = result.ExitCode
                },
                result.StartedAt,
                cancellationToken).ConfigureAwait(false);
            await logger.InfoAsync($"Full analytics queued | run={result.RunId} | outcome={result.Outcome}", cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            await QueueExecutionFailureAsync(
                "EXECUTION_FAILED",
                new SecretRedactor().Redact(ex.Message),
                localNow,
                CancellationToken.None).ConfigureAwait(false);
            await logger.InfoAsync($"Full analytics failed: {new SecretRedactor().Redact(ex.Message)}", CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var scheduledLocalTime = AdvancedAnalyticsSchedule.NextLocalRun(DateTime.Now);
            var delay = scheduledLocalTime - DateTime.Now;
            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            var localNow = DateTime.Now;
            if (!AdvancedAnalyticsSchedule.IsWithinStartWindow(localNow, scheduledLocalTime))
            {
                continue;
            }
            if (await LoadLastAttemptDateAsync(cancellationToken).ConfigureAwait(false) == DateOnly.FromDateTime(localNow))
            {
                continue;
            }
            await RunOnceAsync(localNow, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task StopLoopAsync()
    {
        var cancellation = _loopCancellation;
        var loop = _loop;
        _loopCancellation = null;
        _loop = null;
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

    private async Task<DateOnly?> LoadLastAttemptDateAsync(CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(_statePath))
            {
                return null;
            }
            var state = JsonSerializer.Deserialize<ScheduleState>(
                await File.ReadAllTextAsync(_statePath, cancellationToken).ConfigureAwait(false),
                JsonOptions);
            return state?.LastAttemptLocalDate;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SaveLastAttemptDateAsync(DateOnly localDate, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_statePath)!);
        var temporaryPath = _statePath + ".tmp";
        try
        {
            await File.WriteAllTextAsync(
                temporaryPath,
                JsonSerializer.Serialize(new ScheduleState { LastAttemptLocalDate = localDate }, JsonOptions),
                new UTF8Encoding(false),
                cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, _statePath, overwrite: true);
        }
        finally
        {
            try { if (File.Exists(temporaryPath)) File.Delete(temporaryPath); } catch (IOException) { }
        }
    }

    private Task QueueExecutionFailureAsync(
        string reasonCode,
        string message,
        DateTime localNow,
        CancellationToken cancellationToken)
    {
        var occurredAt = new DateTimeOffset(localNow);
        return telemetry.EnqueueFullAnalyticsAsync(
            JsonSerializer.SerializeToElement(new
            {
                schemaVersion = "1.0",
                testType = "normal",
                source = "scheduled_local_05_00",
                reasonCode,
                message,
                localTime = localNow,
                timeZone = TimeZoneInfo.Local.Id
            }, JsonOptions),
            "ERROR",
            $"traffic-lab-{EmbeddedAnalyticsRunner.EngineVersion}",
            new Dictionary<string, object?> { ["outcome"] = "ERROR", ["reasonCode"] = reasonCode },
            occurredAt,
            cancellationToken);
    }

    private sealed record ScheduleState
    {
        public DateOnly LastAttemptLocalDate { get; init; }
    }
}
