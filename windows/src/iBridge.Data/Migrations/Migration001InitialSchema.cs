using Microsoft.Data.Sqlite;

namespace iBridge.Data.Migrations;

internal sealed class Migration001InitialSchema : IDatabaseMigration
{
    public int Version => 1;
    public string Name => "InitialSchema";

    public void Apply(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Devices (
                DeviceId TEXT PRIMARY KEY,
                DeviceName TEXT NOT NULL,
                ModelName TEXT NOT NULL,
                OsVersion TEXT NOT NULL,
                LastConnectionMode INTEGER NOT NULL,
                LastIpAddress TEXT NULL,
                LastPort INTEGER NULL,
                UsbSerial TEXT NULL,
                TotalStorageBytes INTEGER NULL,
                AvailableStorageBytes INTEGER NULL,
                LastSeenUtc TEXT NOT NULL,
                LastSuccessfulConnectionUtc TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS PairedDevices (
                DeviceId TEXT PRIMARY KEY,
                DeviceName TEXT NOT NULL,
                ModelName TEXT NOT NULL,
                OsVersion TEXT NOT NULL,
                PeerSpkiSha256 TEXT NOT NULL,
                UsbSerial TEXT NULL,
                ProtectedSessionKeyBase64 TEXT NULL,
                PairedAtUtc TEXT NOT NULL,
                LastConnectedUtc TEXT NULL,
                IsTrusted INTEGER NOT NULL DEFAULT 1
            );

            CREATE TABLE IF NOT EXISTS Files (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                DeviceId TEXT NOT NULL,
                ItemId TEXT NOT NULL,
                Category INTEGER NOT NULL,
                FileName TEXT NOT NULL,
                RelativePath TEXT NOT NULL,
                SourceApp TEXT NOT NULL,
                MimeType TEXT NOT NULL,
                SizeBytes INTEGER NOT NULL,
                CreatedUtc TEXT NOT NULL,
                ModifiedUtc TEXT NOT NULL,
                Sha256 TEXT NULL,
                Width INTEGER NULL,
                Height INTEGER NULL,
                DurationSeconds REAL NULL,
                UNIQUE(DeviceId, ItemId)
            );
            CREATE INDEX IF NOT EXISTS IX_Files_Device_Category ON Files(DeviceId, Category);
            CREATE INDEX IF NOT EXISTS IX_Files_Sha256 ON Files(Sha256);

            CREATE TABLE IF NOT EXISTS TransferSessions (
                SessionId TEXT PRIMARY KEY,
                DeviceId TEXT NOT NULL,
                DestinationRoot TEXT NOT NULL,
                OrganizationMode INTEGER NOT NULL,
                DuplicatePolicy INTEGER NOT NULL,
                CompressionMode INTEGER NOT NULL,
                QualitySetting INTEGER NULL,
                TotalFiles INTEGER NOT NULL,
                CompletedFiles INTEGER NOT NULL,
                TotalBytes INTEGER NOT NULL,
                TransferredBytes INTEGER NOT NULL,
                SavedBytes INTEGER NOT NULL,
                Status INTEGER NOT NULL,
                StartedUtc TEXT NOT NULL,
                CompletedUtc TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS TransferItems (
                TransferId TEXT PRIMARY KEY,
                SessionId TEXT NULL,
                DeviceId TEXT NOT NULL,
                ItemId TEXT NULL,
                Category INTEGER NOT NULL,
                FileName TEXT NOT NULL,
                RelativeSourcePath TEXT NOT NULL,
                OriginalSize INTEGER NOT NULL,
                TransferredSize INTEGER NOT NULL,
                CompressedSize INTEGER NULL,
                CompressionMode INTEGER NOT NULL,
                QualitySetting INTEGER NULL,
                SourceSha256 TEXT NOT NULL,
                OptimizedSha256 TEXT NULL,
                ChunkSize INTEGER NOT NULL,
                Status INTEGER NOT NULL,
                DestinationPath TEXT NULL,
                OptimizedDestinationPath TEXT NULL,
                ErrorMessage TEXT NULL,
                CreatedUtc TEXT NOT NULL,
                CompletedUtc TEXT NULL,
                FOREIGN KEY (SessionId) REFERENCES TransferSessions(SessionId) ON DELETE SET NULL
            );
            CREATE INDEX IF NOT EXISTS IX_TransferItems_Status ON TransferItems(Status);
            CREATE INDEX IF NOT EXISTS IX_TransferItems_SourceSha256 ON TransferItems(SourceSha256);

            CREATE TABLE IF NOT EXISTS TransferChunks (
                TransferId TEXT NOT NULL,
                ChunkIndex INTEGER NOT NULL,
                OffsetBytes INTEGER NOT NULL,
                LengthBytes INTEGER NOT NULL,
                ChunkSha256 TEXT NOT NULL,
                VerifiedUtc TEXT NOT NULL,
                PRIMARY KEY (TransferId, ChunkIndex),
                FOREIGN KEY (TransferId) REFERENCES TransferItems(TransferId) ON DELETE CASCADE
            );

            CREATE TABLE IF NOT EXISTS CompressionJobs (
                JobId TEXT PRIMARY KEY,
                TransferId TEXT NULL,
                SourcePath TEXT NOT NULL,
                OutputPath TEXT NOT NULL,
                AppliedMode INTEGER NOT NULL,
                QualitySetting INTEGER NULL,
                OriginalSizeBytes INTEGER NOT NULL,
                OutputSizeBytes INTEGER NOT NULL,
                SourceSha256 TEXT NOT NULL,
                OutputSha256 TEXT NOT NULL,
                OutputFormat TEXT NOT NULL,
                WasReencoded INTEGER NOT NULL,
                CreatedUtc TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS BackupSessions (
                BackupId TEXT PRIMARY KEY,
                DeviceId TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                Kind INTEGER NOT NULL,
                DestinationPath TEXT NOT NULL,
                TotalSizeBytes INTEGER NOT NULL,
                FileCount INTEGER NOT NULL,
                IsEncrypted INTEGER NOT NULL,
                IntegrityVerified INTEGER NOT NULL,
                ManifestSha256 TEXT NULL,
                CreatedUtc TEXT NOT NULL,
                Notes TEXT NULL
            );

            CREATE TABLE IF NOT EXISTS TransferHistory (
                HistoryId INTEGER PRIMARY KEY AUTOINCREMENT,
                TransferId TEXT NOT NULL,
                DeviceId TEXT NOT NULL,
                DeviceName TEXT NOT NULL,
                FileName TEXT NOT NULL,
                Category INTEGER NOT NULL,
                OriginalSize INTEGER NOT NULL,
                FinalSize INTEGER NOT NULL,
                SavedBytes INTEGER NOT NULL,
                CompressionMode INTEGER NOT NULL,
                Status INTEGER NOT NULL,
                DestinationPath TEXT NULL,
                RecordedUtc TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_TransferHistory_RecordedUtc ON TransferHistory(RecordedUtc DESC);

            CREATE TABLE IF NOT EXISTS ApplicationSettings (
                SettingKey TEXT PRIMARY KEY,
                SettingValue TEXT NOT NULL,
                UpdatedUtc TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();
    }
}
