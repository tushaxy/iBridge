using System.IO.Compression;
using iBridge.Compression;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Data;
using iBridge.Data.Repositories;
using iBridge.Transfer;
using Microsoft.Data.Sqlite;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Xunit;

namespace iBridge.Tests;

public sealed class Phase5WhatsAppAndBackupTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase5WhatsAppAndBackupTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "iBridgeP5_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task WhatsAppExportProcessor_ImportsChatAndMedia_OrganizesFolders_AndBlocksZipSlip()
    {
        var zipPath = Path.Combine(_tempRoot, "WhatsApp Chat - Family.zip");
        using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var chat = archive.CreateEntry("_chat.txt");
            using (var sw = new StreamWriter(chat.Open()))
            {
                await sw.WriteLineAsync("[09/12/26, 10:01:00 AM] Mom: Good morning!");
                await sw.WriteLineAsync("[09/12/26, 10:02:15 AM] Alex: <attached: 00000001-PHOTO-2026.jpg>");
            }

            var photo = archive.CreateEntry("00000001-PHOTO-2026.jpg");
            await using (var s = photo.Open())
            {
                await s.WriteAsync(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0 });
            }

            var pdf = archive.CreateEntry("itinerary.pdf");
            await using (var s = pdf.Open())
            {
                await s.WriteAsync(new byte[] { 0x25, 0x50, 0x44, 0x46 });
            }
        }

        var destRoot = Path.Combine(_tempRoot, "iBridgeDest");
        var res = await WhatsAppExportProcessor.ImportExportZipAsync(zipPath, destRoot, "Tushar iPhone");

        Assert.Equal(3, res.ImportedFilesCount);
        Assert.NotNull(res.ChatSummary);
        Assert.Equal(2, res.ChatSummary!.MessageCount);
        Assert.Equal(1, res.ChatSummary.AttachmentReferenceCount);
        Assert.Contains("Mom", res.ChatSummary.Participants);
        Assert.Contains("Alex", res.ChatSummary.Participants);
        Assert.Contains(res.ImportedPaths, p => p.Contains(Path.Combine("WhatsApp", "Chat Exports")));
        Assert.Contains(res.ImportedPaths, p => p.Contains(Path.Combine("WhatsApp", "Images")));
        Assert.Contains(res.ImportedPaths, p => p.Contains(Path.Combine("WhatsApp", "Documents")));

        // Zip-Slip check
        var maliciousZip = Path.Combine(_tempRoot, "malicious.zip");
        using (var archive = ZipFile.Open(maliciousZip, ZipArchiveMode.Create))
        {
            var bad = archive.CreateEntry("../../evil.txt");
            using var sw = new StreamWriter(bad.Open());
            await sw.WriteLineAsync("pwn");
        }

        var ex = await Assert.ThrowsAsync<IBridgeException>(() =>
            WhatsAppExportProcessor.ImportExportZipAsync(maliciousZip, destRoot, "Tushar iPhone"));
        Assert.Equal(IBridgeErrorCode.PathTraversalRejected, ex.Error.Code);
    }

    [Fact]
    public async Task BackupManager_CreatesVerifiesDetectsTamperingAndRestores()
    {
        var srcDir = Path.Combine(_tempRoot, "SourceData");
        Directory.CreateDirectory(Path.Combine(srcDir, "Photos"));
        await File.WriteAllTextAsync(Path.Combine(srcDir, "Photos", "note.txt"), "Vacation memory");
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "doc.bin"), new byte[] { 1, 2, 3, 4, 5 });

        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "bkp.db"));
        db.Migrate();
        var repo = new BackupRepository(db);
        var manager = new BackupManager(repo);

        var backupsRoot = Path.Combine(_tempRoot, "Backups");
        var record = await manager.CreateFileBackupAsync(srcDir, backupsRoot, "dev-1", "Tushar iPhone");

        Assert.Equal(2, record.FileCount);
        Assert.True(record.IntegrityVerified);
        Assert.True(await manager.VerifyBackupIntegrityAsync(record.DestinationPath));

        // Restore works
        var restoreDir = Path.Combine(_tempRoot, "Restored");
        var restoredCount = await manager.RestoreBackupFilesAsync(record.DestinationPath, restoreDir);
        Assert.Equal(2, restoredCount);
        Assert.Equal("Vacation memory", await File.ReadAllTextAsync(Path.Combine(restoreDir, "Photos", "note.txt")));

        // Tamper detection works
        await File.WriteAllTextAsync(Path.Combine(record.DestinationPath, "Payload", "Photos", "note.txt"), "Tampered!");
        Assert.False(await manager.VerifyBackupIntegrityAsync(record.DestinationPath));
    }

    [Fact]
    public async Task SingleCopyCompressedOnly_SavesOnlyOneFile_WithoutCreatingOriginalCopy()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "single.db"));
        db.Migrate();
        var engine = new ResumableTransferEngine(
            new TransferRepository(db),
            new DestinationOrganizer(),
            new IntelligentCompressionEngine());

        using var img = new Image<Rgb24>(320, 240);
        img.Mutate(ctx => ctx.BackgroundColor(Color.Teal));
        using var ms = new MemoryStream();
        await img.SaveAsBmpAsync(ms);
        var bytes = ms.ToArray();
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

        var item = new RemoteFileItem
        {
            ItemId = "img-single",
            DeviceId = "dev-1",
            Category = DataCategory.Photos,
            FileName = "pic.bmp",
            SizeBytes = bytes.Length,
            CreatedUtc = DateTimeOffset.UtcNow,
            ModifiedUtc = DateTimeOffset.UtcNow
        };
        var destRoot = Path.Combine(_tempRoot, "SingleDest");
        var settings = new TransferSettings
        {
            DestinationRoot = destRoot,
            Compression = new CompressionOptions
            {
                Mode = iBridge.Core.Models.CompressionMode.Smart,
                ImageQuality = 90,
                ImageFormat = ImageOutputFormat.Jpeg,
                KeepOriginalCopyAlongsideOptimized = false
            }
        };

        var result = await engine.TransferFileAsync(
            (off, len, _) => Task.FromResult<ReadOnlyMemory<byte>>(bytes.AsMemory((int)off, len)),
            item,
            sha,
            settings,
            "MyPhone");

        Assert.Equal(TransferStatus.Completed, result.Status);
        Assert.True(File.Exists(result.OptimizedDestinationPath));
        Assert.False(Directory.Exists(Path.Combine(destRoot, "MyPhone", "Photos", "Original")));
        Assert.Single(Directory.GetFiles(destRoot, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task WhatsAppBackupExtractor_SyncsWholeBackupAndDiscoversFiles()
    {
        var bkpDir = Path.Combine(_tempRoot, "AppleBkp");
        Directory.CreateDirectory(Path.Combine(bkpDir, "aa"));
        Directory.CreateDirectory(Path.Combine(bkpDir, "bb"));
        File.WriteAllText(Path.Combine(bkpDir, "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>Device Name</key><string>BackupPhone</string>
              <key>Unique Identifier</key><string>udid-123</string>
            </dict></plist>
            """);
        File.WriteAllText(Path.Combine(bkpDir, "Manifest.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict><key>IsEncrypted</key><false/></dict></plist>
            """);

        var waImgId = "aa" + new string('1', 38);
        var docId = "bb" + new string('2', 38);
        await File.WriteAllBytesAsync(Path.Combine(bkpDir, "aa", waImgId), new byte[] { 1, 2, 3, 4 });
        await File.WriteAllBytesAsync(Path.Combine(bkpDir, "bb", docId), new byte[] { 5, 6, 7, 8 });

        using (var conn = new SqliteConnection($"Data Source={Path.Combine(bkpDir, "Manifest.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Files (fileID TEXT PRIMARY KEY, domain TEXT, relativePath TEXT, flags INTEGER, file BLOB);
                INSERT INTO Files VALUES ($wa, 'AppDomainGroup-group.net.whatsapp.WhatsApp.shared', 'Message/Media/photo.jpg', 1, X'00');
                INSERT INTO Files VALUES ($doc, 'AppDomain-com.apple.DocumentsApp', 'Documents/receipt.pdf', 1, X'00');
                """;
            cmd.Parameters.AddWithValue("$wa", waImgId);
            cmd.Parameters.AddWithValue("$doc", docId);
            cmd.ExecuteNonQuery();
        }

        var outDest = Path.Combine(_tempRoot, "WaSyncOut");
        var syncRes = await WhatsAppBackupExtractor.SyncWholeWhatsAppFromAppleBackupAsync(bkpDir, outDest, "BackupPhone");
        Assert.Equal(1, syncRes.FilesImported);
        Assert.True(File.Exists(Path.Combine(outDest, "BackupPhone", "WhatsApp", "Images", "photo.jpg")));

        var userFiles = WhatsAppBackupExtractor.DiscoverBackupUserFiles(bkpDir, "udid-123");
        Assert.Single(userFiles);
        Assert.Equal("receipt.pdf", userFiles[0].FileName);
    }
}
