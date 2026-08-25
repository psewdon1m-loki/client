namespace Client.Telemetry;

public sealed class TelemetryLogCollector(string logsDirectory, SecretRedactor redactor)
{
    private const int MaximumTailBytes = 256 * 1024;
    private const long MaximumLocalLogBytes = 32L * 1024 * 1024;

    public async Task<IReadOnlyList<string>> ReadRecentAsync(int maxLines, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(logsDirectory) || maxLines <= 0)
        {
            return [];
        }

        var lines = new List<string>();
        foreach (var file in Directory
                     .GetFiles(logsDirectory, "*.log")
                     .Where(path => !Path.GetFileName(path).Equals("xray-access.log", StringComparison.OrdinalIgnoreCase)
                                    && !Path.GetFileName(path).Equals("xray-error.log", StringComparison.OrdinalIgnoreCase))
                     .OrderByDescending(File.GetLastWriteTimeUtc)
                     .Take(3))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var recent = await ReadTailAsync(file, Math.Max(1, maxLines - lines.Count), cancellationToken).ConfigureAwait(false);
            TruncateIfOversized(file);
            foreach (var line in recent)
            {
                lines.Add(redactor.Redact($"{Path.GetFileName(file)} | {line}"));
                if (lines.Count >= maxLines)
                {
                    return lines;
                }
            }
        }

        return lines;
    }

    private static async Task<IReadOnlyList<string>> ReadTailAsync(string path, int maxLines, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            useAsync: true);
        var offset = Math.Max(0, stream.Length - MaximumTailBytes);
        stream.Seek(offset, SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        var content = await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        if (offset > 0)
        {
            var firstLineEnd = content.IndexOfAny(['\r', '\n']);
            content = firstLineEnd >= 0 ? content[(firstLineEnd + 1)..] : string.Empty;
        }

        var allLines = content.Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        return allLines.TakeLast(maxLines).ToArray();
    }

    private static void TruncateIfOversized(string path)
    {
        try
        {
            if (new FileInfo(path).Length <= MaximumLocalLogBytes)
            {
                return;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            stream.SetLength(0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Log maintenance must never block telemetry or the proxy connection.
        }
    }
}
