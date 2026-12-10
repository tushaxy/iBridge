using iBridge.Core.Models;
using Microsoft.Data.Sqlite;

namespace iBridge.Data.Repositories;

public sealed class TransferRepository
{
    private readonly IBridgeDatabase _db;
    private readonly object _writeGate = new();

    public TransferRepository(IBridgeDatabase db)
    {
        _db = db;
    }

    public void UpsertTransferItem(TransferManifest manifest, string? sessionId = null)
    {
        lock (_writeGate)
        {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO TransferItems (
                TransferId, SessionId, DeviceId, ItemId, Category, FileName, RelativeSourcePath,
                OriginalSize, TransferredSize, CompressedSize, CompressionMode, QualitySetting,
                SourceSha256, OptimizedSha256, ChunkSize, Status, DestinationPath,
                OptimizedDestinationPath, ErrorMessage, CreatedUtc, CompletedUtc
            ) VALUES (
                $tid, $sid, $did, $iid, $cat, $fn, $rel,
                $orig, $xfer, $comp, $cmode, $qual,
                $sha, $osha, $csz, $stat, $dest,
                $odest, $err, $created, $done
            )
            ON CONFLICT(TransferId) DO UPDATE SET
                TransferredSize = excluded.TransferredSize,
                CompressedSize = excluded.CompressedSize,
                SourceSha256 = excluded.SourceSha256,
                OptimizedSha256 = excluded.OptimizedSha256,
                Status = excluded.Status,
                DestinationPath = excluded.DestinationPath,
                OptimizedDestinationPath = excluded.OptimizedDestinationPath,
                ErrorMessage = excluded.ErrorMessage,
                CompletedUtc = excluded.CompletedUtc;
            """;
        cmd.Parameters.AddWithValue("$tid", manifest.TransferId);
        cmd.Parameters.AddWithValue("$sid", (object?)sessionId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$did", manifest.DeviceId);
        cmd.Parameters.AddWithValue("$iid", (object?)manifest.ItemId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cat", (int)manifest.Category);
        cmd.Parameters.AddWithValue("$fn", manifest.FileName);
        cmd.Parameters.AddWithValue("$rel", manifest.RelativeSourcePath);
        cmd.Parameters.AddWithValue("$orig", manifest.OriginalSize);
        cmd.Parameters.AddWithValue("$xfer", manifest.TransferredSize);
        cmd.Parameters.AddWithValue("$comp", (object?)manifest.CompressedSize ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cmode", (int)manifest.CompressionMode);
        cmd.Parameters.AddWithValue("$qual", (object?)manifest.QualitySetting ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$sha", manifest.Sha256);
        cmd.Parameters.AddWithValue("$osha", (object?)manifest.OptimizedSha256 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$csz", manifest.ChunkSize);
        cmd.Parameters.AddWithValue("$stat", (int)manifest.Status);
        cmd.Parameters.AddWithValue("$dest", (object?)manifest.DestinationPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$odest", (object?)manifest.OptimizedDestinationPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$err", (object?)manifest.ErrorMessage ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$created", manifest.CreatedUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$done", (object?)manifest.CompletedUtc?.ToString("O") ?? DBNull.Value);
        cmd.ExecuteNonQuery();
        }
    }

    public void RecordVerifiedChunk(string transferId, int chunkIndex, long offsetBytes, int lengthBytes, string chunkSha256)
    {
        lock (_writeGate)
        {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT OR REPLACE INTO TransferChunks (
                TransferId, ChunkIndex, OffsetBytes, LengthBytes, ChunkSha256, VerifiedUtc
            ) VALUES ($tid, $idx, $off, $len, $sha, $ts);
            """;
        cmd.Parameters.AddWithValue("$tid", transferId);
        cmd.Parameters.AddWithValue("$idx", chunkIndex);
        cmd.Parameters.AddWithValue("$off", offsetBytes);
        cmd.Parameters.AddWithValue("$len", lengthBytes);
        cmd.Parameters.AddWithValue("$sha", chunkSha256);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
        }
    }

    public IReadOnlyList<int> GetVerifiedChunkIndices(string transferId)
    {
        var list = new List<int>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT ChunkIndex FROM TransferChunks WHERE TransferId = $tid ORDER BY ChunkIndex ASC;";
        cmd.Parameters.AddWithValue("$tid", transferId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(reader.GetInt32(0));
        }
        return list;
    }

    public void RecordHistory(TransferManifest manifest, string deviceName)
    {
        var finalSize = manifest.CompressedSize ?? manifest.TransferredSize;
        var saved = Math.Max(0, manifest.OriginalSize - finalSize);

        lock (_writeGate)
        {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO TransferHistory (
                TransferId, DeviceId, DeviceName, FileName, Category,
                OriginalSize, FinalSize, SavedBytes, CompressionMode, Status, DestinationPath, RecordedUtc
            ) VALUES (
                $tid, $did, $dname, $fn, $cat,
                $orig, $final, $saved, $cmode, $stat, $dest, $ts
            );
            """;
        cmd.Parameters.AddWithValue("$tid", manifest.TransferId);
        cmd.Parameters.AddWithValue("$did", manifest.DeviceId);
        cmd.Parameters.AddWithValue("$dname", deviceName);
        cmd.Parameters.AddWithValue("$fn", manifest.FileName);
        cmd.Parameters.AddWithValue("$cat", (int)manifest.Category);
        cmd.Parameters.AddWithValue("$orig", manifest.OriginalSize);
        cmd.Parameters.AddWithValue("$final", finalSize);
        cmd.Parameters.AddWithValue("$saved", saved);
        cmd.Parameters.AddWithValue("$cmode", (int)manifest.CompressionMode);
        cmd.Parameters.AddWithValue("$stat", (int)manifest.Status);
        cmd.Parameters.AddWithValue("$dest", (object?)manifest.OptimizedDestinationPath ?? (object?)manifest.DestinationPath ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ts", DateTimeOffset.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
        }
    }

    public bool HasCompletedHash(string sha256)
    {
        if (string.IsNullOrWhiteSpace(sha256)) return false;
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM TransferItems WHERE SourceSha256 = $sha AND Status = $completed LIMIT 1;";
        cmd.Parameters.AddWithValue("$sha", sha256);
        cmd.Parameters.AddWithValue("$completed", (int)TransferStatus.Completed);
        return cmd.ExecuteScalar() is not null;
    }

    public sealed record PreviousTransferMatch(
        string FileName,
        long OriginalSize,
        DateTimeOffset? CompletedUtc,
        string? DestinationPath);

    public IReadOnlyDictionary<string, PreviousTransferMatch> FindCompletedMatches(
        IReadOnlyList<(string Key, string FileName, long SizeBytes, string? Sha256)> candidates)
    {
        var matches = new Dictionary<string, PreviousTransferMatch>(StringComparer.Ordinal);
        if (candidates.Count == 0) return matches;

        using var conn = _db.OpenConnection();
        var completedByNameSize = new Dictionary<(string Name, long Size), PreviousTransferMatch>();
        var completedBySha = new Dictionary<string, PreviousTransferMatch>(StringComparer.OrdinalIgnoreCase);

        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT FileName, OriginalSize, SourceSha256, CompletedUtc, DestinationPath, OptimizedDestinationPath
            FROM TransferItems
            WHERE Status = $completed
            ORDER BY CompletedUtc DESC;
            """;
        cmd.Parameters.AddWithValue("$completed", (int)TransferStatus.Completed);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fn = reader.GetString(0);
            var sz = reader.GetInt64(1);
            var sha = reader.IsDBNull(2) ? null : reader.GetString(2);
            DateTimeOffset? done = reader.IsDBNull(3) ? null : DateTimeOffset.Parse(reader.GetString(3));
            var dest = !reader.IsDBNull(5) ? reader.GetString(5) : (!reader.IsDBNull(4) ? reader.GetString(4) : null);

            var entry = new PreviousTransferMatch(fn, sz, done, dest);
            completedByNameSize.TryAdd((fn.ToLowerInvariant(), sz), entry);
            if (!string.IsNullOrWhiteSpace(sha))
            {
                completedBySha.TryAdd(sha, entry);
            }
        }

        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c.Sha256) && completedBySha.TryGetValue(c.Sha256, out var shaMatch))
            {
                matches[c.Key] = shaMatch;
            }
            else if (completedByNameSize.TryGetValue((c.FileName.ToLowerInvariant(), c.SizeBytes), out var nameMatch))
            {
                matches[c.Key] = nameMatch;
            }
        }

        return matches;
    }

    public (long TotalTransferredBytes, long TotalSavedBytes, int CompletedCount) GetLifetimeStatistics()
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT
                COALESCE(SUM(FinalSize), 0),
                COALESCE(SUM(SavedBytes), 0),
                COUNT(*)
            FROM TransferHistory
            WHERE Status = $completed;
            """;
        cmd.Parameters.AddWithValue("$completed", (int)TransferStatus.Completed);
        using var reader = cmd.ExecuteReader();
        return reader.Read()
            ? (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt32(2))
            : (0L, 0L, 0);
    }

    public IReadOnlyList<TransferManifest> GetRecentTransfers(int limit = 50)
    {
        var results = new List<TransferManifest>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT TransferId, DeviceId, ItemId, Category, FileName, RelativeSourcePath,
                   OriginalSize, TransferredSize, CompressedSize, CompressionMode, QualitySetting,
                   SourceSha256, OptimizedSha256, ChunkSize, Status, DestinationPath,
                   OptimizedDestinationPath, ErrorMessage, CreatedUtc, CompletedUtc
            FROM TransferItems
            ORDER BY CreatedUtc DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", limit);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadManifest(reader));
        }
        return results;
    }

    private static TransferManifest ReadManifest(SqliteDataReader r) => new()
    {
        TransferId = r.GetString(0),
        DeviceId = r.GetString(1),
        ItemId = r.IsDBNull(2) ? null : r.GetString(2),
        Category = (DataCategory)r.GetInt32(3),
        FileName = r.GetString(4),
        RelativeSourcePath = r.GetString(5),
        OriginalSize = r.GetInt64(6),
        TransferredSize = r.GetInt64(7),
        CompressedSize = r.IsDBNull(8) ? null : r.GetInt64(8),
        CompressionMode = (CompressionMode)r.GetInt32(9),
        QualitySetting = r.IsDBNull(10) ? null : r.GetInt32(10),
        Sha256 = r.GetString(11),
        OptimizedSha256 = r.IsDBNull(12) ? null : r.GetString(12),
        ChunkSize = r.GetInt32(13),
        Status = (TransferStatus)r.GetInt32(14),
        DestinationPath = r.IsDBNull(15) ? null : r.GetString(15),
        OptimizedDestinationPath = r.IsDBNull(16) ? null : r.GetString(16),
        ErrorMessage = r.IsDBNull(17) ? null : r.GetString(17),
        CreatedUtc = DateTimeOffset.Parse(r.GetString(18)),
        CompletedUtc = r.IsDBNull(19) ? null : DateTimeOffset.Parse(r.GetString(19))
    };
}
