using System.Text.Json;

namespace Client.Telemetry;

public sealed class TelemetryQueue(string telemetryDirectory)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private const long MaximumQueueBytes = 8L * 1024 * 1024;
    private const long TargetQueueBytes = 6L * 1024 * 1024;
    private readonly string _queuePath = Path.Combine(telemetryDirectory, "events.jsonl");
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task EnqueueAsync(TelemetryEvent telemetryEvent, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_queuePath)!);
        var line = JsonSerializer.Serialize(telemetryEvent, JsonOptions) + Environment.NewLine;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await File.AppendAllTextAsync(_queuePath, line, cancellationToken).ConfigureAwait(false);
            await TrimQueueIfNeededAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<IReadOnlyList<TelemetryEvent>> ReadBatchAsync(int maxCount, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_queuePath))
            {
                return [];
            }

            var events = new List<TelemetryEvent>(maxCount);
            foreach (var line in File.ReadLines(_queuePath).Take(maxCount))
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var telemetryEvent = JsonSerializer.Deserialize<TelemetryEvent>(line, JsonOptions);
                if (telemetryEvent is not null)
                {
                    events.Add(telemetryEvent);
                }
            }

            return events;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveSentAsync(int count, CancellationToken cancellationToken = default)
    {
        if (count <= 0)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!File.Exists(_queuePath))
            {
                return;
            }

            var tempPath = _queuePath + ".rewrite";
            var remaining = 0;
            try
            {
                await using (var source = new FileStream(
                                 _queuePath,
                                 FileMode.Open,
                                 FileAccess.Read,
                                 FileShare.Read,
                                 bufferSize: 16 * 1024,
                                 useAsync: true))
                using (var reader = new StreamReader(source))
                await using (var target = new FileStream(
                                 tempPath,
                                 FileMode.Create,
                                 FileAccess.Write,
                                 FileShare.None,
                                 bufferSize: 16 * 1024,
                                 useAsync: true))
                await using (var writer = new StreamWriter(target))
                {
                    var skipped = 0;
                    while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                    {
                        if (skipped < count)
                        {
                            skipped++;
                            continue;
                        }

                        await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                        remaining++;
                    }
                }

                if (remaining == 0)
                {
                    File.Delete(_queuePath);
                    File.Delete(tempPath);
                    return;
                }

                File.Move(tempPath, _queuePath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task TrimQueueIfNeededAsync(CancellationToken cancellationToken)
    {
        var info = new FileInfo(_queuePath);
        if (info.Length <= MaximumQueueBytes)
        {
            return;
        }

        var tempPath = _queuePath + ".trim";
        try
        {
            await using (var source = new FileStream(
                             _queuePath,
                             FileMode.Open,
                             FileAccess.Read,
                             FileShare.Read,
                             bufferSize: 16 * 1024,
                             useAsync: true))
            {
                source.Seek(Math.Max(0, source.Length - TargetQueueBytes), SeekOrigin.Begin);
                using var reader = new StreamReader(source);
                if (source.Position > 0)
                {
                    _ = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
                }

                await using var target = new FileStream(
                    tempPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 16 * 1024,
                    useAsync: true);
                await using var writer = new StreamWriter(target);
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
                {
                    await writer.WriteLineAsync(line.AsMemory(), cancellationToken).ConfigureAwait(false);
                }
            }

            File.Move(tempPath, _queuePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }
}
