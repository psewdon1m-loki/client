using System.Security.Cryptography;
using System.Text.Json;

namespace Client.Telemetry;

public sealed record TelemetryIdentity
{
    private const string Alphabet = "23456789ABCDEFGHJKLMNPQRSTUVWXYZ";
    private const string IdentityFileName = "identity.json";
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private static readonly SemaphoreSlim FileGate = new(1, 1);

    public required string ClientId { get; init; }
    public required string DisplayId { get; init; }
    public required string ClientSecret { get; init; }
    public DateTimeOffset InstalledAt { get; init; } = DateTimeOffset.UtcNow;
    public long TotalTrafficBytes { get; init; }
    public bool EnrollmentConfirmed { get; init; }

    public static async Task<TelemetryIdentity> LoadOrCreateAsync(string telemetryDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(telemetryDirectory);
        var path = Path.Combine(telemetryDirectory, IdentityFileName);
        var backupPath = path + ".bak";
        await FileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var primaryExists = File.Exists(path);
            var identity = await TryLoadAsync(path, cancellationToken).ConfigureAwait(false);
            if (IsValid(identity))
            {
                return identity!;
            }

            var backupExists = File.Exists(backupPath);
            var backup = await TryLoadAsync(backupPath, cancellationToken).ConfigureAwait(false);
            if (IsValid(backup))
            {
                await WriteAtomicAsync(path, backup!, createBackup: false, cancellationToken).ConfigureAwait(false);
                return backup!;
            }

            if (primaryExists || backupExists)
            {
                throw new InvalidDataException("Telemetry identity is corrupt and no valid backup is available.");
            }

            var created = Create();
            await WriteAtomicAsync(path, created, createBackup: false, cancellationToken).ConfigureAwait(false);
            return created;
        }
        finally
        {
            FileGate.Release();
        }
    }

    public static async Task SaveAsync(
        string telemetryDirectory,
        TelemetryIdentity identity,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(telemetryDirectory);
        var path = Path.Combine(telemetryDirectory, IdentityFileName);
        await FileGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAtomicAsync(path, identity, createBackup: true, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            FileGate.Release();
        }
    }

    private static async Task<TelemetryIdentity?> TryLoadAsync(string path, CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
            return JsonSerializer.Deserialize<TelemetryIdentity>(json, JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsValid(TelemetryIdentity? identity)
    {
        return identity is not null
               && !string.IsNullOrWhiteSpace(identity.ClientId)
               && !string.IsNullOrWhiteSpace(identity.DisplayId)
               && !string.IsNullOrWhiteSpace(identity.ClientSecret);
    }

    private static async Task WriteAtomicAsync(
        string path,
        TelemetryIdentity identity,
        bool createBackup,
        CancellationToken cancellationToken)
    {
        var suffix = Guid.NewGuid().ToString("N");
        var temporaryPath = path + $".{suffix}.tmp";
        var backupPath = path + ".bak";
        var backupTemporaryPath = backupPath + $".{suffix}.tmp";
        try
        {
            await File.WriteAllTextAsync(
                    temporaryPath,
                    JsonSerializer.Serialize(identity, JsonOptions),
                    cancellationToken)
                .ConfigureAwait(false);

            if (createBackup && File.Exists(path))
            {
                File.Copy(path, backupTemporaryPath, overwrite: true);
                File.Move(backupTemporaryPath, backupPath, overwrite: true);
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            TryDelete(temporaryPath);
            TryDelete(backupTemporaryPath);
        }
    }

    private static void TryDelete(string path)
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

    private static TelemetryIdentity Create()
    {
        var clientIdBytes = RandomNumberGenerator.GetBytes(16);
        var secretBytes = RandomNumberGenerator.GetBytes(32);

        return new TelemetryIdentity
        {
            ClientId = Convert.ToHexString(clientIdBytes).ToLowerInvariant(),
            DisplayId = CreateDisplayId(),
            ClientSecret = Base64UrlEncode(secretBytes),
            InstalledAt = DateTimeOffset.UtcNow
        };
    }

    private static string CreateDisplayId()
    {
        Span<byte> bytes = stackalloc byte[16];
        RandomNumberGenerator.Fill(bytes);
        return new string(bytes.ToArray().Select(value => Alphabet[value % Alphabet.Length]).ToArray());
    }

    private static string Base64UrlEncode(byte[] bytes)
    {
        return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
