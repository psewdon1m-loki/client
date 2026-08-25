using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Client.Updater;

internal sealed record UpdateRollbackJob(
    string JobId,
    string Token,
    string CurrentVersion,
    string TargetVersion,
    string InstallerPath,
    string AppBaseDirectory,
    string AppExecutablePath,
    string RollbackDirectory,
    string DataDirectory,
    string DataRollbackDirectory,
    string HealthyMarkerPath,
    string StatePath,
    string InstallerLogPath,
    int ParentProcessId);

internal static class UpdateRollbackCoordinator
{
    private const long MaxRollbackBytes = 1024L * 1024 * 1024;
    private const int MaxRollbackFiles = 50000;
    private const int RetainedJobs = 5;
    private static readonly TimeSpan RetainedAge = TimeSpan.FromDays(30);

    private const string SupervisorScript = """
        param([Parameter(Mandatory = $true)][string]$JobPath)
        $ErrorActionPreference = "Stop"
        $job = Get-Content -LiteralPath $JobPath -Raw | ConvertFrom-Json
        $candidate = $null

        function Write-State([string]$State, [string]$Message) {
            $payload = [ordered]@{
                jobId = $job.JobId
                state = $State
                message = $Message
                updatedAt = [DateTime]::UtcNow.ToString("o")
                currentVersion = $job.CurrentVersion
                targetVersion = $job.TargetVersion
            } | ConvertTo-Json -Compress
            $pending = "$($job.StatePath).$([Guid]::NewGuid().ToString('N')).tmp"
            [IO.File]::WriteAllText($pending, $payload, [Text.UTF8Encoding]::new($false))
            Move-Item -LiteralPath $pending -Destination $job.StatePath -Force
        }

        try {
            Write-State "WAITING_FOR_EXIT" "Waiting for the current client process to exit."
            $parent = Get-Process -Id $job.ParentProcessId -ErrorAction SilentlyContinue
            if ($null -ne $parent -and -not $parent.WaitForExit(30000)) {
                Stop-Process -Id $job.ParentProcessId -Force -ErrorAction SilentlyContinue
            }

            Write-State "INSTALLING" "Running the verified installer."
            $arguments = "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /LOG=`"$($job.InstallerLogPath)`""
            $installer = Start-Process -FilePath $job.InstallerPath -ArgumentList $arguments -Wait -PassThru
            if ($installer.ExitCode -ne 0) {
                throw "Installer exited with code $($installer.ExitCode)."
            }

            Remove-Item -LiteralPath $job.HealthyMarkerPath -Force -ErrorAction SilentlyContinue
            Write-State "CANDIDATE_HEALTH" "Waiting for candidate startup health."
            $candidateArguments = "--update-candidate-job `"$JobPath`""
            $candidate = Start-Process -FilePath $job.AppExecutablePath -ArgumentList $candidateArguments -PassThru
            $deadline = [DateTime]::UtcNow.AddSeconds(90)
            while ([DateTime]::UtcNow -lt $deadline) {
                if (Test-Path -LiteralPath $job.HealthyMarkerPath) {
                    $marker = Get-Content -LiteralPath $job.HealthyMarkerPath -Raw | ConvertFrom-Json
                    if ($marker.token -eq $job.Token -and $marker.version -eq $job.TargetVersion) {
                        Remove-Item -LiteralPath $job.RollbackDirectory -Recurse -Force -ErrorAction SilentlyContinue
                        Remove-Item -LiteralPath $job.DataRollbackDirectory -Recurse -Force -ErrorAction SilentlyContinue
                        Write-State "SUCCEEDED" "Candidate reported healthy startup."
                        exit 0
                    }
                }
                if ($candidate.HasExited) {
                    throw "Candidate exited before reporting healthy startup."
                }
                Start-Sleep -Seconds 2
                $candidate.Refresh()
            }
            throw "Candidate health timeout expired."
        }
        catch {
            $failure = $_.Exception.Message
            Write-State "ROLLING_BACK" $failure
            if ($null -ne $candidate -and -not $candidate.HasExited) {
                Stop-Process -Id $candidate.Id -Force -ErrorAction SilentlyContinue
                $candidate.WaitForExit(15000) | Out-Null
            }
            & robocopy.exe $job.RollbackDirectory $job.AppBaseDirectory /MIR /R:2 /W:1 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP | Out-Null
            if ($LASTEXITCODE -gt 7) {
                Write-State "ROLLBACK_FAILED" "Rollback copy failed with robocopy code $LASTEXITCODE after: $failure"
                exit 2
            }
            & robocopy.exe $job.DataRollbackDirectory $job.DataDirectory /MIR /R:2 /W:1 /COPY:DAT /DCOPY:DAT /NFL /NDL /NJH /NJS /NP | Out-Null
            if ($LASTEXITCODE -gt 7) {
                Write-State "ROLLBACK_FAILED" "Client-state rollback failed with robocopy code $LASTEXITCODE after: $failure"
                exit 2
            }
            Start-Process -FilePath $job.AppExecutablePath | Out-Null
            Write-State "ROLLED_BACK" $failure
            exit 1
        }
        """;

    public static string Prepare(UpdateInstallerLaunchRequest request)
    {
        var installerPath = Path.GetFullPath(request.InstallerPath);
        var dataDirectory = Path.GetFullPath(request.DataDirectory);
        var appBaseDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(request.AppBaseDirectory));
        var appExecutablePath = Path.Combine(appBaseDirectory, "Client.App.Win.exe");
        EnsureSafeRoot(dataDirectory, "data");
        EnsureSafeRoot(appBaseDirectory, "application");
        EnsureDescendant(installerPath, Path.Combine(dataDirectory, "updates"), "installer");
        if (!File.Exists(installerPath) || !File.Exists(appExecutablePath))
        {
            throw new FileNotFoundException("Update installer or current application executable is missing.");
        }

        var dataParent = Directory.GetParent(dataDirectory)?.FullName
                         ?? throw new InvalidDataException("Client data directory has no parent.");
        var hostRoot = Path.Combine(dataParent, "LokiClientUpdateHost");
        Directory.CreateDirectory(hostRoot);
        PruneJobs(hostRoot);

        var jobId = Guid.NewGuid().ToString("N");
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var jobDirectory = Path.Combine(hostRoot, jobId);
        var rollbackDirectory = Path.Combine(jobDirectory, "previous");
        var dataRollbackDirectory = Path.Combine(jobDirectory, "previous-data");
        Directory.CreateDirectory(rollbackDirectory);
        CopyDirectoryBounded(appBaseDirectory, rollbackDirectory);
        Directory.CreateDirectory(dataRollbackDirectory);
        CopyDirectoryBounded(dataDirectory, dataRollbackDirectory);

        var job = new UpdateRollbackJob(
            jobId,
            token,
            request.CurrentVersion,
            request.TargetVersion,
            installerPath,
            appBaseDirectory,
            appExecutablePath,
            rollbackDirectory,
            dataDirectory,
            dataRollbackDirectory,
            Path.Combine(jobDirectory, "healthy.json"),
            Path.Combine(jobDirectory, "state.json"),
            Path.Combine(jobDirectory, "installer.log"),
            Environment.ProcessId);
        var jobPath = Path.Combine(jobDirectory, "job.json");
        WriteTextAtomic(jobPath, JsonSerializer.Serialize(job));
        WriteTextAtomic(Path.Combine(jobDirectory, "apply-update.ps1"), SupervisorScript);
        return jobPath;
    }

    private static void CopyDirectoryBounded(string sourceRoot, string targetRoot)
    {
        long totalBytes = 0;
        var fileCount = 0;
        var pending = new Stack<(string Source, string Target)>();
        pending.Push((sourceRoot, targetRoot));
        while (pending.Count > 0)
        {
            var (source, target) = pending.Pop();
            Directory.CreateDirectory(target);
            foreach (var entry in Directory.EnumerateFileSystemEntries(source))
            {
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new InvalidDataException($"Rollback source contains a reparse point: {entry}");
                }

                var destination = Path.Combine(target, Path.GetFileName(entry));
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    pending.Push((entry, destination));
                    continue;
                }

                totalBytes += new FileInfo(entry).Length;
                fileCount++;
                if (totalBytes > MaxRollbackBytes || fileCount > MaxRollbackFiles)
                {
                    throw new InvalidDataException("Installed application exceeds the rollback snapshot limit.");
                }

                using var input = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }
    }

    private static void PruneJobs(string hostRoot)
    {
        var cutoff = DateTime.UtcNow - RetainedAge;
        var directories = new DirectoryInfo(hostRoot).EnumerateDirectories()
            .OrderByDescending(item => item.LastWriteTimeUtc)
            .ToArray();
        var stale = directories
            .Skip(RetainedJobs)
            .Concat(directories.Where(item => item.LastWriteTimeUtc < cutoff))
            .GroupBy(item => item.FullName, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First());
        foreach (var directory in stale)
        {
            try
            {
                if ((directory.Attributes & FileAttributes.ReparsePoint) == 0)
                {
                    directory.Delete(recursive: true);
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

    private static void EnsureSafeRoot(string path, string label)
    {
        var root = Path.GetPathRoot(path);
        if (string.IsNullOrWhiteSpace(root)
            || string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Unsafe {label} directory.");
        }
    }

    private static void EnsureDescendant(string path, string parent, string label)
    {
        var fullParent = Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar;
        if (!path.StartsWith(fullParent, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException($"Update {label} is outside the client update directory.");
        }
    }

    private static void WriteTextAtomic(string path, string value)
    {
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(pending, value, new UTF8Encoding(false));
        File.Move(pending, path);
    }
}

public static class UpdateCandidateHealth
{
    public static void MarkHealthyIfCandidate(string[] arguments, string currentVersion, string dataDirectory)
    {
        var index = Array.FindIndex(arguments, value => string.Equals(value, "--update-candidate-job", StringComparison.Ordinal));
        if (index < 0 || index + 1 >= arguments.Length)
        {
            return;
        }

        var dataParent = Directory.GetParent(Path.GetFullPath(dataDirectory))?.FullName
                         ?? throw new InvalidDataException("Client data directory has no parent.");
        var hostRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(dataParent, "LokiClientUpdateHost")))
                       + Path.DirectorySeparatorChar;
        var jobPath = Path.GetFullPath(arguments[index + 1]);
        if (!jobPath.StartsWith(hostRoot, StringComparison.OrdinalIgnoreCase) || !File.Exists(jobPath))
        {
            throw new InvalidDataException("Candidate update job path is invalid.");
        }

        var job = JsonSerializer.Deserialize<UpdateRollbackJob>(File.ReadAllText(jobPath))
                  ?? throw new InvalidDataException("Candidate update job is invalid.");
        if (!string.Equals(job.TargetVersion, currentVersion, StringComparison.OrdinalIgnoreCase)
            || job.Token.Length != 64
            || job.Token.Any(value => !Uri.IsHexDigit(value)))
        {
            throw new InvalidDataException("Candidate update identity does not match the running application.");
        }

        var markerPath = Path.GetFullPath(job.HealthyMarkerPath);
        if (!string.Equals(Path.GetDirectoryName(markerPath), Path.GetDirectoryName(jobPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Candidate health marker path is invalid.");
        }

        var pending = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(
            pending,
            JsonSerializer.Serialize(new { token = job.Token, version = currentVersion, healthyAt = DateTimeOffset.UtcNow }),
            new UTF8Encoding(false));
        File.Move(pending, markerPath, overwrite: true);
    }
}
