using System.Text.Json;
using Client.Core;

namespace Client.Storage;

public static class ClientStateReset
{
    public const string ResetId = "production-state-reset-v1";
    public const string MinimumResetVersion = "0.1.68";

    public static bool ApplyIfNeeded(AppPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var dataDirectory = ValidateDataDirectory(paths.DataDirectory);
        Directory.CreateDirectory(dataDirectory);

        var migrationsDirectory = Path.Combine(dataDirectory, "migrations");
        Directory.CreateDirectory(migrationsDirectory);
        var markerPath = Path.Combine(migrationsDirectory, ResetId + ".done.json");
        if (File.Exists(markerPath))
        {
            if (File.GetAttributes(markerPath).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new InvalidOperationException("Client state reset refused a reparse-point migration marker.");
            }

            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(markerPath));
                if (document.RootElement.TryGetProperty("resetId", out var resetId)
                    && string.Equals(resetId.GetString(), ResetId, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            catch (JsonException)
            {
            }
            catch (InvalidOperationException)
            {
            }

            File.Delete(markerPath);
        }

        foreach (var entry in Directory.EnumerateFileSystemEntries(dataDirectory))
        {
            if (string.Equals(
                    Path.GetFullPath(entry).TrimEnd(Path.DirectorySeparatorChar),
                    Path.GetFullPath(migrationsDirectory).TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            DeleteEntry(entry);
        }

        var marker = JsonSerializer.Serialize(new
        {
            resetId = ResetId,
            minimumVersion = MinimumResetVersion,
            completedAt = DateTimeOffset.UtcNow
        });
        var temporaryPath = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
            {
                writer.Write(marker);
                writer.Flush();
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporaryPath, markerPath, overwrite: false);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }

        return true;
    }

    private static string ValidateDataDirectory(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException("Client data directory is not configured.");
        }

        var fullPath = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar);
        var root = Path.GetPathRoot(fullPath)?.TrimEnd(Path.DirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(root)
            || string.Equals(fullPath, root, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(Path.GetFileName(fullPath), "LokiClient", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Client state reset refused an unexpected data directory.");
        }

        if (Directory.Exists(fullPath)
            && File.GetAttributes(fullPath).HasFlag(FileAttributes.ReparsePoint))
        {
            throw new InvalidOperationException("Client state reset refused a reparse-point data directory.");
        }

        return fullPath;
    }

    private static void DeleteEntry(string path)
    {
        var attributes = File.GetAttributes(path);
        if (attributes.HasFlag(FileAttributes.Directory))
        {
            if (attributes.HasFlag(FileAttributes.ReparsePoint))
            {
                Directory.Delete(path, recursive: false);
                return;
            }

            foreach (var child in Directory.EnumerateFileSystemEntries(path))
            {
                DeleteEntry(child);
            }

            Directory.Delete(path, recursive: false);
            return;
        }

        if (attributes.HasFlag(FileAttributes.ReadOnly))
        {
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        }

        File.Delete(path);
    }

    private static void TryDeleteFile(string path)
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
