using iBridge.Core.Models;
using Microsoft.Data.Sqlite;

namespace iBridge.Data.Repositories;

public sealed class BackupRepository
{
    private readonly IBridgeDatabase _db;

    public BackupRepository(IBridgeDatabase db)
    {
        _db = db;
    }

    public void SaveBackup(BackupRecord backup)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO BackupSessions (
                BackupId, DeviceId, DeviceName, Kind, DestinationPath,
                TotalSizeBytes, FileCount, IsEncrypted, IntegrityVerified,
                ManifestSha256, CreatedUtc, Notes
            ) VALUES (
                $id, $did, $dname, $kind, $dest,
                $sz, $cnt, $enc, $ver,
                $sha, $ts, $notes
            );
            """;
        cmd.Parameters.AddWithValue("$id", backup.BackupId);
        cmd.Parameters.AddWithValue("$did", backup.DeviceId);
        cmd.Parameters.AddWithValue("$dname", backup.DeviceName);
        cmd.Parameters.AddWithValue("$kind", (int)backup.Kind);
        cmd.Parameters.AddWithValue("$dest", backup.DestinationPath);
        cmd.Parameters.AddWithValue("$sz", backup.TotalSizeBytes);
        cmd.Parameters.AddWithValue("$cnt", backup.FileCount);
        cmd.Parameters.AddWithValue("$enc", backup.IsEncrypted ? 1 : 0);
        cmd.Parameters.AddWithValue("$ver", backup.IntegrityVerified ? 1 : 0);
        cmd.Parameters.AddWithValue("$sha", (object?)backup.ManifestSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", backup.CreatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$notes", (object?)backup.Notes ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public IReadOnlyList<BackupRecord> GetBackups()
    {
        var results = new List<BackupRecord>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT BackupId, DeviceId, DeviceName, Kind, DestinationPath,
                   TotalSizeBytes, FileCount, IsEncrypted, IntegrityVerified,
                   ManifestSha256, CreatedUtc, Notes
            FROM BackupSessions
            ORDER BY CreatedUtc DESC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(new BackupRecord
            {
                BackupId = reader.GetString(0),
                DeviceId = reader.GetString(1),
                DeviceName = reader.GetString(2),
                Kind = (BackupKind)reader.GetInt32(3),
                DestinationPath = reader.GetString(4),
                TotalSizeBytes = reader.GetInt64(5),
                FileCount = reader.GetInt32(6),
                IsEncrypted = reader.GetInt32(7) != 0,
                IntegrityVerified = reader.GetInt32(8) != 0,
                ManifestSha256 = reader.IsDBNull(9) ? null : reader.GetString(9),
                CreatedUtc = DateTimeOffset.Parse(reader.GetString(10)),
                Notes = reader.IsDBNull(11) ? null : reader.GetString(11)
            });
        }
        return results;
    }
}

public sealed class SettingsRepository
{
    private readonly IBridgeDatabase _db;

    public SettingsRepository(IBridgeDatabase db)
    {
        _db = db;
    }

    public void SetSetting(string key, string value)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO ApplicationSettings (SettingKey, SettingValue, UpdatedUtc)
            VALUES ($k, $v, $t);
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.Parameters.AddWithValue("$t", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public string? GetSetting(string key)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT SettingValue FROM ApplicationSettings WHERE SettingKey = $k;";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string;
    }
}
