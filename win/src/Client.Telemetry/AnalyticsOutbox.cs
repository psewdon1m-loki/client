using System.Text;
using System.Text.Json;

namespace Client.Telemetry;

public sealed class AnalyticsOutbox
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const long MaximumQueueBytes = 64L * 1024 * 1024;
    private const long TargetQueueBytes = 48L * 1024 * 1024;
    private readonly string _pendingDirectory;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public AnalyticsOutbox(string analyticsDirectory)
    {
        _pendingDirectory = Path.Combine(analyticsDirectory, "pending");
    }

    public async Task EnqueueAsync(AnalyticsReport report, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_pendingDirectory);
        var fileName = $"{report.OccurredAt.UtcTicks:D19}-{report.ReportId}.json";
        var path = Path.Combine(_pendingDirectory, fileName);
        var temporaryPath = path + ".tmp";
        var payload = JsonSerializer.Serialize(report, JsonOptions);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.WriteAllTextAsync(temporaryPath, payload, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: true);
            TrimIfNeeded();
        }
        finally
        {
            TryDelete(temporaryPath);
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<AnalyticsReport>> ReadBatchAsync(
        int maxCount,
        long maxBytes,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!Directory.Exists(_pendingDirectory))
            {
                return [];
            }

            var reports = new List<AnalyticsReport>();
            long selectedBytes = 0;
            foreach (var path in PendingFiles())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = new FileInfo(path).Length;
                if (reports.Count > 0 && selectedBytes + length > maxBytes)
                {
                    break;
                }

                try
                {
                    var report = JsonSerializer.Deserialize<AnalyticsReport>(
                        await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false),
                        JsonOptions);
                    if (report is not null)
                    {
                        reports.Add(report);
                        selectedBytes += length;
                    }
                }
                catch (JsonException)
                {
                    TryDelete(path);
                }

                if (reports.Count >= maxCount)
                {
                    break;
                }
            }

            return reports;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAcceptedAsync(
        IReadOnlyCollection<string> acceptedReportIds,
        CancellationToken cancellationToken = default)
    {
        if (acceptedReportIds.Count == 0)
        {
            return;
        }

        var accepted = acceptedReportIds.ToHashSet(StringComparer.Ordinal);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var path in PendingFiles())
            {
                var fileName = Path.GetFileNameWithoutExtension(path);
                if (accepted.Any(id => fileName.EndsWith("-" + id, StringComparison.Ordinal)))
                {
                    TryDelete(path);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private IEnumerable<string> PendingFiles()
    {
        return Directory.Exists(_pendingDirectory)
            ? Directory.EnumerateFiles(_pendingDirectory, "*.json", SearchOption.TopDirectoryOnly)
                .OrderBy(path => Path.GetFileName(path), StringComparer.Ordinal)
            : [];
    }

    private void TrimIfNeeded()
    {
        var files = PendingFiles().Select(path => new FileInfo(path)).ToArray();
        var total = files.Sum(file => file.Length);
        if (total <= MaximumQueueBytes)
        {
            return;
        }

        foreach (var file in files)
        {
            TryDelete(file.FullName);
            total -= file.Length;
            if (total <= TargetQueueBytes)
            {
                break;
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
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
