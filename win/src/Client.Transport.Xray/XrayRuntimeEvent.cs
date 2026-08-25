using System.Text.RegularExpressions;

namespace Client.Transport.Xray;

public enum XrayRuntimeEventKind
{
    Info,
    Benign,
    Suspicious,
    Critical
}

public sealed record XrayRuntimeEvent(
    DateTimeOffset Timestamp,
    string Source,
    string Level,
    string Message,
    XrayRuntimeEventKind Kind)
{
    public string DisplayText => $"{Timestamp:yyyy/MM/dd HH:mm:ss} [{Level}] {Message}";
}

public sealed record XrayProcessExitEvent(DateTimeOffset Timestamp, int? ExitCode);

public static partial class XrayRuntimeLogClassifier
{
    public static XrayRuntimeEventKind Classify(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return XrayRuntimeEventKind.Info;
        }

        var value = line.ToLowerInvariant();
        if (value.Contains("panic") || value.Contains("fatal"))
        {
            return XrayRuntimeEventKind.Critical;
        }

        if (IsBenign(value))
        {
            return XrayRuntimeEventKind.Benign;
        }

        return IsSuspicious(value)
            ? XrayRuntimeEventKind.Suspicious
            : XrayRuntimeEventKind.Info;
    }

    public static string DetectLevel(string line, string source)
    {
        var value = line.ToLowerInvariant();
        if (value.Contains("[error]") || value.Contains(" error ") || value.StartsWith("error"))
        {
            return "error";
        }

        if (value.Contains("[warning]") || value.Contains("[warn]") || value.Contains(" warning "))
        {
            return "warning";
        }

        return source.Equals("stderr", StringComparison.OrdinalIgnoreCase) ? "warning" : "info";
    }

    private static bool IsBenign(string value)
    {
        if (value.Contains("proxy/http: failed to read http request > eof"))
        {
            return true;
        }

        var loopbackFlow = LoopbackFlowRegex().IsMatch(value);
        if (loopbackFlow && (
                value.Contains("broken pipe") ||
                value.Contains("closed pipe") ||
                value.Contains("connection reset by peer") ||
                value.Contains("forcibly closed by the remote host") ||
                value.Contains("aborted by the software in your host machine") ||
                value.Contains("wsasend")))
        {
            return true;
        }

        return value.Contains("websocket: close 1000") ||
               value.Contains("failed to handle udp input") &&
               (value.Contains("closed pipe") || value.EndsWith("eof"));
    }

    private static bool IsSuspicious(string value)
    {
        return value.Contains("failed to find an available destination") ||
               value.Contains("all retry attempts failed") ||
               value.Contains("i/o timeout") ||
               value.Contains("timed out") ||
               value.Contains("timeout") ||
               value.Contains("connection refused") ||
               value.Contains("closed pipe") ||
               value.Contains("broken pipe") ||
               value.Contains("connection reset by peer") ||
               value.Contains("authentication failed") ||
               value.Contains("handshake failed") ||
               value.Contains("reality") && value.Contains("failed") ||
               value.Contains("proxy/vless/outbound") && value.Contains("failed");
    }

    [GeneratedRegex(@"(?:write|read) tcp 127\.0\.0\.1:[0-9]+->127\.0\.0\.1:[0-9]+:", RegexOptions.IgnoreCase)]
    private static partial Regex LoopbackFlowRegex();
}

public sealed class XrayFailureSignalDetector
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan TriggerCooldown = TimeSpan.FromSeconds(20);
    private readonly Queue<DateTimeOffset> _suspicious = new();
    private DateTimeOffset _lastTrigger = DateTimeOffset.MinValue;

    public bool Observe(XrayRuntimeEvent runtimeEvent)
    {
        if (runtimeEvent.Kind == XrayRuntimeEventKind.Critical)
        {
            return TryTrigger(runtimeEvent.Timestamp);
        }

        if (runtimeEvent.Kind != XrayRuntimeEventKind.Suspicious)
        {
            return false;
        }

        _suspicious.Enqueue(runtimeEvent.Timestamp);
        while (_suspicious.Count > 0 && runtimeEvent.Timestamp - _suspicious.Peek() > Window)
        {
            _suspicious.Dequeue();
        }

        return _suspicious.Count >= 3 && TryTrigger(runtimeEvent.Timestamp);
    }

    public void Reset()
    {
        _suspicious.Clear();
        _lastTrigger = DateTimeOffset.MinValue;
    }

    private bool TryTrigger(DateTimeOffset timestamp)
    {
        if (timestamp - _lastTrigger < TriggerCooldown)
        {
            return false;
        }

        _lastTrigger = timestamp;
        _suspicious.Clear();
        return true;
    }
}
