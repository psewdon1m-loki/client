using System.Text.Json;
using Client.Core;

namespace Client.Storage;

public sealed class ConnectionHealthRepository(ClientDatabase database)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<ConnectionHealthSnapshot>> ListAsync(
        CancellationToken cancellationToken = default)
    {
        var results = new List<ConnectionHealthSnapshot>();
        await using var connection = database.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM connection_health ORDER BY updated_at DESC;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var value = JsonSerializer.Deserialize<ConnectionHealthSnapshot>(reader.GetString(0), JsonOptions);
            if (value is not null)
            {
                results.Add(value);
            }
        }

        return results;
    }

    public async Task<ConnectionHealthSnapshot?> GetAsync(
        string profileId,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT json FROM connection_health WHERE profile_id = $profileId;";
        command.Parameters.AddWithValue("$profileId", profileId);
        var json = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        return string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<ConnectionHealthSnapshot>(json, JsonOptions);
    }

    public async Task SaveCurrentAsync(
        ConnectionHealthSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.OpenConnection();
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO connection_health (profile_id, json, updated_at)
            VALUES ($profileId, $json, $updatedAt)
            ON CONFLICT(profile_id) DO UPDATE SET
                json = excluded.json,
                updated_at = excluded.updated_at;
            """;
        command.Parameters.AddWithValue("$profileId", snapshot.ProfileId);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(snapshot, JsonOptions));
        command.Parameters.AddWithValue("$updatedAt", snapshot.CheckedAt.ToString("O"));
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task RecordAsync(
        ConnectionHealthSnapshot snapshot,
        CancellationToken cancellationToken = default)
    {
        await using var connection = database.OpenConnection();
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using (var current = connection.CreateCommand())
        {
            current.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            current.CommandText = """
                INSERT INTO connection_health (profile_id, json, updated_at)
                VALUES ($profileId, $json, $updatedAt)
                ON CONFLICT(profile_id) DO UPDATE SET
                    json = excluded.json,
                    updated_at = excluded.updated_at;
                """;
            current.Parameters.AddWithValue("$profileId", snapshot.ProfileId);
            current.Parameters.AddWithValue("$json", JsonSerializer.Serialize(snapshot, JsonOptions));
            current.Parameters.AddWithValue("$updatedAt", snapshot.CheckedAt.ToString("O"));
            await current.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var history = connection.CreateCommand())
        {
            history.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            history.CommandText = """
                INSERT INTO connection_health_history
                    (profile_id, status, reason_code, checked_at, json)
                VALUES ($profileId, $status, $reasonCode, $checkedAt, $json);
                """;
            history.Parameters.AddWithValue("$profileId", snapshot.ProfileId);
            history.Parameters.AddWithValue("$status", snapshot.Status);
            history.Parameters.AddWithValue("$reasonCode", snapshot.ReasonCode);
            history.Parameters.AddWithValue("$checkedAt", snapshot.CheckedAt.ToString("O"));
            history.Parameters.AddWithValue("$json", JsonSerializer.Serialize(snapshot, JsonOptions));
            await history.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var trim = connection.CreateCommand())
        {
            trim.Transaction = (Microsoft.Data.Sqlite.SqliteTransaction)transaction;
            trim.CommandText = """
                DELETE FROM connection_health_history
                WHERE profile_id = $profileId
                  AND id NOT IN (
                      SELECT id FROM connection_health_history
                      WHERE profile_id = $profileId
                      ORDER BY checked_at DESC
                      LIMIT 100
                  );
                """;
            trim.Parameters.AddWithValue("$profileId", snapshot.ProfileId);
            await trim.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }
}
