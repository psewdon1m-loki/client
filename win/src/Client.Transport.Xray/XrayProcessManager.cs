using System.Diagnostics;
using System.Net.Sockets;
using Client.Core;

namespace Client.Transport.Xray;

public sealed class XrayProcessManager
{
    private static readonly TimeSpan ProcessExitTimeout = TimeSpan.FromSeconds(3);
    private const int MaxCapturedOutputChars = 64 * 1024;
    private Process? _process;
    private int _expectedStop;

    public bool IsRunning => _process is { HasExited: false };
    public event Action<XrayRuntimeEvent>? RuntimeEventReceived;
    public event Action<XrayProcessExitEvent>? UnexpectedExit;

    public async Task<OperationResult> StartAsync(XrayRuntimeOptions options, CancellationToken cancellationToken = default)
    {
        if (IsRunning)
        {
            return OperationResult.Ok("Xray уже запущен.");
        }

        if (!File.Exists(options.XrayExecutablePath))
        {
            return OperationResult.Fail($"Не найден xray.exe: {options.XrayExecutablePath}");
        }

        if (!File.Exists(options.ConfigPath))
        {
            return OperationResult.Fail($"Не найден config.json: {options.ConfigPath}");
        }

        if (_process is not null)
        {
            _process.Dispose();
            _process = null;
        }

        Directory.CreateDirectory(options.WorkingDirectory);
        var startInfo = new ProcessStartInfo
        {
            FileName = options.XrayExecutablePath,
            Arguments = $"run -config \"{options.ConfigPath}\"",
            WorkingDirectory = options.WorkingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var output = new BoundedTextBuffer(MaxCapturedOutputChars);
        var error = new BoundedTextBuffer(MaxCapturedOutputChars);
        Interlocked.Exchange(ref _expectedStop, 0);
        _process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        _process.OutputDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                output.AppendLine(args.Data);
                PublishRuntimeEvent("stdout", args.Data);
            }
        };
        _process.ErrorDataReceived += (_, args) =>
        {
            if (!string.IsNullOrWhiteSpace(args.Data))
            {
                error.AppendLine(args.Data);
                PublishRuntimeEvent("stderr", args.Data);
            }
        };
        _process.Exited += (sender, _) => PublishUnexpectedExit(sender as Process);

        if (!_process.Start())
        {
            _process.Dispose();
            _process = null;
            return OperationResult.Fail("Не удалось запустить Xray.");
        }

        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        if (_process is null)
        {
            return OperationResult.Fail("Не удалось запустить Xray.");
        }

        var healthy = await WaitForPortAsync(options.HttpPort, TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
        if (!healthy)
        {
            var exited = _process.HasExited;
            var exitCode = exited ? _process.ExitCode : (int?)null;
            var details = error.Length > 0 ? error.ToString().Trim() : output.ToString().Trim();
            await StopAsync(cancellationToken).ConfigureAwait(false);
            return exited
                ? OperationResult.Fail($"Xray завершился при запуске. ExitCode={exitCode}. {details}")
                : OperationResult.Fail("Xray запущен, но локальный HTTP inbound не ответил.");
        }

        return OperationResult.Ok("Xray запущен.");
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        Interlocked.Exchange(ref _expectedStop, 1);
        try
        {
            if (_process is { HasExited: false })
            {
                _process.Kill(entireProcessTree: true);
                await WaitForExitAsync(_process, ProcessExitTimeout, cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            _process?.Dispose();
            _process = null;
        }
    }

    private void PublishRuntimeEvent(string source, string line)
    {
        var runtimeEvent = new XrayRuntimeEvent(
            DateTimeOffset.Now,
            source,
            XrayRuntimeLogClassifier.DetectLevel(line, source),
            line.Trim(),
            XrayRuntimeLogClassifier.Classify(line));
        try
        {
            RuntimeEventReceived?.Invoke(runtimeEvent);
        }
        catch
        {
            // Runtime logging must never terminate the Xray output pumps.
        }
    }

    private void PublishUnexpectedExit(Process? process)
    {
        if (Volatile.Read(ref _expectedStop) != 0)
        {
            return;
        }

        int? exitCode = null;
        try
        {
            exitCode = process?.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        try
        {
            UnexpectedExit?.Invoke(new XrayProcessExitEvent(DateTimeOffset.Now, exitCode));
        }
        catch
        {
            // A subscriber failure must not escape the process exit callback.
        }
    }

    public static async Task<int> KillProcessesByExecutablePathAsync(string executablePath, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(executablePath);
        var processName = Path.GetFileNameWithoutExtension(fullPath);
        var killed = 0;

        foreach (var process in Process.GetProcessesByName(processName))
        {
            using (process)
            {
                try
                {
                    if (!Path.Equals(process.MainModule?.FileName, fullPath))
                    {
                        continue;
                    }

                    process.Kill(entireProcessTree: true);
                    await WaitForExitAsync(process, ProcessExitTimeout, cancellationToken).ConfigureAwait(false);
                    killed++;
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
                {
                    // Processes can exit or deny module access while we enumerate them.
                }
            }
        }

        return killed;
    }

    private static async Task WaitForExitAsync(Process process, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waitTask = process.WaitForExitAsync(cancellationToken);
        var exited = await Task.WhenAny(
                waitTask,
                Task.Delay(timeout, cancellationToken))
            .ConfigureAwait(false);
        if (ReferenceEquals(exited, waitTask))
        {
            await waitTask.ConfigureAwait(false);
        }
        else if (!process.HasExited)
        {
            return;
        }
    }

    private static async Task<bool> WaitForPortAsync(int port, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < until && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync("127.0.0.1", port, cancellationToken).ConfigureAwait(false);
                return true;
            }
            catch (SocketException)
            {
                await Task.Delay(200, cancellationToken).ConfigureAwait(false);
            }
        }

        return false;
    }

    private sealed class BoundedTextBuffer(int capacity)
    {
        private readonly char[] _buffer = new char[capacity];
        private readonly object _lock = new();
        private int _start;
        private int _length;

        public int Length
        {
            get
            {
                lock (_lock)
                {
                    return _length;
                }
            }
        }

        public void AppendLine(string value)
        {
            lock (_lock)
            {
                foreach (var character in value)
                {
                    Append(character);
                }
                Append('\n');
            }
        }

        public override string ToString()
        {
            lock (_lock)
            {
                var result = new char[_length];
                for (var index = 0; index < _length; index++)
                {
                    result[index] = _buffer[(_start + index) % _buffer.Length];
                }
                return new string(result);
            }
        }

        private void Append(char value)
        {
            if (_length < _buffer.Length)
            {
                _buffer[(_start + _length) % _buffer.Length] = value;
                _length++;
                return;
            }

            _buffer[_start] = value;
            _start = (_start + 1) % _buffer.Length;
        }
    }
}
