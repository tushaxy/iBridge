using iBridge.AppleDevice;
using iBridge.Core.Models;
using iBridge.Protocol.Security;

namespace iBridge.Transfer;

public sealed record WhatsAppSyncProgress(int Completed, int Total, string CurrentFile);

public sealed record WhatsAppBatchSyncResult(
    string OutputDirectory,
    int FilesImported,
    int ChatsParsed,
    long TotalBytes,
    string SummaryMessage);

public static class WhatsAppBackupExtractor
{
    public static async Task<WhatsAppBatchSyncResult> SyncWholeWhatsAppFromAppleBackupAsync(
        string appleBackupDir,
        string destinationRoot,
        string deviceName,
        DuplicatePolicy duplicatePolicy = DuplicatePolicy.Skip,
        IProgress<WhatsAppSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        var summary = AppleBackupInspector.InspectBackupDirectory(appleBackupDir);
        var entries = new List<AppleBackupEntry>();
        entries.AddRange(AppleBackupInspector.QueryDomainFiles(appleBackupDir, "AppDomainGroup-group.net.whatsapp.WhatsApp.shared", 25_000));
        entries.AddRange(AppleBackupInspector.QueryDomainFiles(appleBackupDir, "AppDomain-net.whatsapp.WhatsApp", 10_000));

        var safeDevice = SafePathValidator.SanitizeFileName(string.IsNullOrWhiteSpace(deviceName) ? summary.DeviceName : deviceName);
        var waRoot = SafePathValidator.ResolveSafeChildPath(destinationRoot, Path.Combine(safeDevice, "WhatsApp"));
        var organizer = new DestinationOrganizer();
        var settings = new TransferSettings
        {
            DestinationRoot = destinationRoot,
            OrganizationMode = FolderOrganizationMode.ByCategory,
            DuplicatePolicy = duplicatePolicy
        };

        int imported = 0;
        long totalBytes = 0;

        for (var i = 0; i < entries.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var entry = entries[i];
            var fileName = SafePathValidator.SanitizeFileName(Path.GetFileName(entry.RelativePath));
            if (string.IsNullOrWhiteSpace(fileName)) continue;

            progress?.Report(new WhatsAppSyncProgress(i + 1, entries.Count, fileName));

            string destPath;
            if (fileName.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".sqlite-wal", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith(".sqlite-shm", StringComparison.OrdinalIgnoreCase))
            {
                destPath = SafePathValidator.ResolveSafeChildPath(waRoot, Path.Combine("Database", fileName));
            }
            else
            {
                var item = new RemoteFileItem
                {
                    ItemId = entry.FileId,
                    DeviceId = summary.UniqueIdentifier,
                    Category = DataCategory.WhatsAppMedia,
                    FileName = fileName,
                    RelativePath = entry.RelativePath,
                    MimeType = InferMime(fileName),
                    SizeBytes = new FileInfo(entry.PhysicalBlobPath).Length,
                    CreatedUtc = DateTimeOffset.UtcNow,
                    ModifiedUtc = DateTimeOffset.UtcNow
                };
                var candidate = organizer.ResolveTargetPath(settings, safeDevice, item, isOptimizedCopy: false);
                var (resolved, shouldSkip) = organizer.ApplyDuplicatePolicy(candidate, null, duplicatePolicy);
                if (shouldSkip) continue;
                destPath = resolved;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
            var part = destPath + ".ibridge.part";
            await using (var s = new FileStream(entry.PhysicalBlobPath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, useAsync: true))
            await using (var d = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
            {
                await s.CopyToAsync(d, ct).ConfigureAwait(false);
            }
            File.Move(part, destPath, overwrite: true);
            imported++;
            totalBytes += new FileInfo(destPath).Length;
        }

        return new WhatsAppBatchSyncResult(
            waRoot,
            imported,
            0,
            totalBytes,
            $"Synced {imported} WhatsApp files ({totalBytes / (1024.0 * 1024.0):F2} MB) from Apple backup '{summary.DeviceName}' to {waRoot}.");
    }

    public static async Task<WhatsAppBatchSyncResult> SyncWhatsAppExportsFolderAsync(
        string folderPath,
        string destinationRoot,
        string deviceName,
        DuplicatePolicy duplicatePolicy = DuplicatePolicy.Skip,
        IProgress<WhatsAppSyncProgress>? progress = null,
        CancellationToken ct = default)
    {
        var zips = Directory.EnumerateFiles(folderPath, "*.zip", SearchOption.AllDirectories).ToList();
        var txts = Directory.EnumerateFiles(folderPath, "*_chat.txt", SearchOption.AllDirectories).ToList();
        int totalSteps = zips.Count + txts.Count;
        int step = 0;
        int filesImported = 0;
        int chatsParsed = 0;
        long totalBytes = 0;

        foreach (var zip in zips)
        {
            ct.ThrowIfCancellationRequested();
            step++;
            progress?.Report(new WhatsAppSyncProgress(step, Math.Max(1, totalSteps), Path.GetFileName(zip)));
            var res = await WhatsAppExportProcessor.ImportExportZipAsync(zip, destinationRoot, deviceName, duplicatePolicy, ct)
                .ConfigureAwait(false);
            filesImported += res.ImportedFilesCount;
            totalBytes += res.TotalBytesImported;
            if (res.ChatSummary is not null) chatsParsed++;
        }

        var safeDevice = SafePathValidator.SanitizeFileName(string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName);
        var waChatDir = SafePathValidator.ResolveSafeChildPath(destinationRoot, Path.Combine(safeDevice, "WhatsApp", "Chat Exports"));
        Directory.CreateDirectory(waChatDir);

        foreach (var txt in txts)
        {
            ct.ThrowIfCancellationRequested();
            step++;
            var name = SafePathValidator.SanitizeFileName(Path.GetFileName(txt));
            progress?.Report(new WhatsAppSyncProgress(step, Math.Max(1, totalSteps), name));
            var dst = SafePathValidator.ResolveSafeChildPath(waChatDir, name);
            if (!File.Exists(dst) || duplicatePolicy == DuplicatePolicy.ReplaceAfterConfirmation)
            {
                File.Copy(txt, dst, overwrite: true);
                filesImported++;
                chatsParsed++;
                totalBytes += new FileInfo(dst).Length;
            }
        }

        var waRoot = SafePathValidator.ResolveSafeChildPath(destinationRoot, Path.Combine(safeDevice, "WhatsApp"));
        return new WhatsAppBatchSyncResult(
            waRoot,
            filesImported,
            chatsParsed,
            totalBytes,
            $"Synced {filesImported} files and {chatsParsed} chat transcript(s) into {waRoot}.");
    }

    public static IReadOnlyList<RemoteFileItem> DiscoverBackupUserFiles(string appleBackupDir, string deviceId)
    {
        var summary = AppleBackupInspector.InspectBackupDirectory(appleBackupDir);
        if (summary.IsEncrypted) return [];

        var entries = AppleBackupInspector.QueryDomainFiles(appleBackupDir, "AppDomain-%", 1000)
            .Concat(AppleBackupInspector.QueryDomainFiles(appleBackupDir, "HomeDomain", 500));

        var results = new List<RemoteFileItem>();
        foreach (var e in entries)
        {
            var ext = Path.GetExtension(e.RelativePath).ToLowerInvariant();
            if (ext is not (".pdf" or ".doc" or ".docx" or ".xls" or ".xlsx" or ".ppt" or ".pptx"
                or ".txt" or ".csv" or ".zip" or ".m4a" or ".mp3" or ".wav" or ".vcf" or ".ics" or ".epub"))
            {
                continue;
            }

            var fileName = Path.GetFileName(e.RelativePath);
            var size = File.Exists(e.PhysicalBlobPath) ? new FileInfo(e.PhysicalBlobPath).Length : 0;
            results.Add(new RemoteFileItem
            {
                ItemId = $"bkpfile:{e.PhysicalBlobPath}",
                DeviceId = deviceId,
                Category = ext == ".pdf" ? DataCategory.Pdfs :
                           ext is ".m4a" or ".mp3" or ".wav" ? DataCategory.Audio :
                           ext == ".vcf" ? DataCategory.Contacts :
                           ext == ".ics" ? DataCategory.Calendars : DataCategory.Documents,
                FileName = fileName,
                RelativePath = e.RelativePath,
                SourceApp = e.Domain.Replace("AppDomain-", string.Empty),
                MimeType = InferMime(fileName),
                SizeBytes = size,
                CreatedUtc = DateTimeOffset.UtcNow,
                ModifiedUtc = DateTimeOffset.UtcNow
            });
        }

        return results;
    }

    private static string InferMime(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".heic" => "image/heic",
        ".mp4" or ".m4v" => "video/mp4",
        ".mov" => "video/quicktime",
        ".opus" or ".ogg" => "audio/ogg",
        ".m4a" or ".aac" => "audio/mp4",
        ".mp3" => "audio/mpeg",
        ".pdf" => "application/pdf",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };
}
