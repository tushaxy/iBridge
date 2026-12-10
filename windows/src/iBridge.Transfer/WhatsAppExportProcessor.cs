using System.IO.Compression;
using System.Text.RegularExpressions;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Protocol.Security;

namespace iBridge.Transfer;

public sealed record WhatsAppChatSummary(
    string ChatTitle,
    int MessageCount,
    int AttachmentReferenceCount,
    IReadOnlyList<string> Participants,
    DateTimeOffset? EarliestMessageUtc,
    DateTimeOffset? LatestMessageUtc);

public sealed record WhatsAppImportResult(
    string OutputDirectory,
    WhatsAppChatSummary? ChatSummary,
    int ImportedFilesCount,
    long TotalBytesImported,
    IReadOnlyList<string> ImportedPaths);

public static partial class WhatsAppExportProcessor
{
    private const long MaxArchiveUncompressedBytes = 4L * 1024 * 1024 * 1024; // 4 GiB Zip-Bomb guard

    [GeneratedRegex(@"^\[?(\d{1,2}[./-]\d{1,2}[./-]\d{2,4}),?\s+(\d{1,2}:\d{2}(?::\d{2})?(?:\s?[APMapm]{2})?)\]?\s*(?:-?\s*)?([^:]+):\s*(.*)$")]
    private static partial Regex ChatLineRegex();

    [GeneratedRegex(@"(?:<attached:\s*([^>]+)>|([^\s]+\.(?:jpg|jpeg|png|webp|mp4|mov|opus|m4a|pdf|docx|vcf))\s*\(file attached\))", RegexOptions.IgnoreCase)]
    private static partial Regex AttachmentRegex();

    public static IReadOnlyList<string> GetGuidedAcquisitionSteps() =>
    [
        "1. Open WhatsApp on your iPhone and navigate to the chat you want to transfer.",
        "2. Tap the contact or group name at the top, scroll down, and tap 'Export Chat'.",
        "3. Choose 'Attach Media' to include photos, videos, voice notes, and documents (or 'Without Media' for text only).",
        "4. In the iOS Share Sheet, tap 'Send to iBridge' (or 'Save to Files' -> 'iBridge').",
        "5. On Windows, click 'Import WhatsApp Export' or transfer the shared bundle directly over Wi-Fi/USB."
    ];

    public static async Task<WhatsAppImportResult> ImportExportZipAsync(
        string zipFilePath,
        string destinationRoot,
        string deviceName,
        DuplicatePolicy duplicatePolicy = DuplicatePolicy.KeepBoth,
        CancellationToken ct = default)
    {
        if (!File.Exists(zipFilePath))
        {
            throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, zipFilePath);
        }

        var safeDevice = SafePathValidator.SanitizeFileName(string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName);
        var deviceDir = SafePathValidator.ResolveSafeChildPath(destinationRoot, safeDevice);
        var chatExportName = SafePathValidator.SanitizeFileName(Path.GetFileNameWithoutExtension(zipFilePath));
        var organizer = new DestinationOrganizer();
        var importedPaths = new List<string>();
        long totalBytes = 0;
        WhatsAppChatSummary? summary = null;

        using var archive = ZipFile.OpenRead(zipFilePath);
        long cumulativeUncompressed = 0;

        foreach (var entry in archive.Entries)
        {
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.Name)) continue; // Directory entry

            // Validate entry path against Zip-Slip traversal
            _ = SafePathValidator.ResolveSafeChildPath(deviceDir, entry.FullName);

            cumulativeUncompressed += entry.Length;
            if (cumulativeUncompressed > MaxArchiveUncompressedBytes)
            {
                throw new IBridgeException(IBridgeErrorCode.PathTraversalRejected, "Archive exceeds uncompressed safety limit.");
            }

            var safeEntryName = SafePathValidator.SanitizeFileName(entry.Name);
            var isChatTxt = safeEntryName.Equals("_chat.txt", StringComparison.OrdinalIgnoreCase) ||
                            safeEntryName.EndsWith(".txt", StringComparison.OrdinalIgnoreCase);

            var subItem = new RemoteFileItem
            {
                ItemId = entry.FullName,
                DeviceId = safeDevice,
                Category = DataCategory.WhatsAppMedia,
                FileName = isChatTxt && safeEntryName.Equals("_chat.txt", StringComparison.OrdinalIgnoreCase)
                    ? $"{chatExportName}_chat.txt"
                    : safeEntryName,
                MimeType = InferMimeType(safeEntryName),
                SizeBytes = entry.Length,
                CreatedUtc = entry.LastWriteTime,
                ModifiedUtc = entry.LastWriteTime
            };

            var settings = new TransferSettings
            {
                DestinationRoot = destinationRoot,
                OrganizationMode = FolderOrganizationMode.ByCategory,
                DuplicatePolicy = duplicatePolicy
            };
            var candidatePath = organizer.ResolveTargetPath(settings, deviceName, subItem, isOptimizedCopy: false);
            var (finalPath, shouldSkip) = organizer.ApplyDuplicatePolicy(candidatePath, null, duplicatePolicy);
            if (shouldSkip) continue;

            Directory.CreateDirectory(Path.GetDirectoryName(finalPath)!);
            var partPath = finalPath + ".ibridge.part";

            await using (var entryStream = entry.Open())
            await using (var outStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
            {
                await entryStream.CopyToAsync(outStream, ct).ConfigureAwait(false);
            }

            File.Move(partPath, finalPath, overwrite: duplicatePolicy == DuplicatePolicy.ReplaceAfterConfirmation);
            try { File.SetLastWriteTimeUtc(finalPath, entry.LastWriteTime.UtcDateTime); } catch { }

            totalBytes += new FileInfo(finalPath).Length;
            importedPaths.Add(finalPath);

            if (isChatTxt && summary is null)
            {
                var chatText = await File.ReadAllTextAsync(finalPath, ct).ConfigureAwait(false);
                summary = ParseChatText(chatExportName, chatText);
            }
        }

        return new WhatsAppImportResult(
            Path.Combine(deviceDir, "WhatsApp"),
            summary,
            importedPaths.Count,
            totalBytes,
            importedPaths);
    }

    public static WhatsAppChatSummary ParseChatText(string chatTitle, string chatText)
    {
        var participants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int messages = 0;
        int attachments = 0;
        DateTimeOffset? earliest = null;
        DateTimeOffset? latest = null;

        using var reader = new StringReader(chatText);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var m = ChatLineRegex().Match(line);
            if (m.Success)
            {
                messages++;
                var sender = m.Groups[3].Value.Trim();
                if (!string.IsNullOrWhiteSpace(sender))
                    participants.Add(sender);

                if (DateTimeOffset.TryParse($"{m.Groups[1].Value} {m.Groups[2].Value}", out var ts))
                {
                    earliest = earliest is null || ts < earliest ? ts : earliest;
                    latest = latest is null || ts > latest ? ts : latest;
                }
            }

            if (AttachmentRegex().IsMatch(line))
            {
                attachments++;
            }
        }

        return new WhatsAppChatSummary(
            chatTitle,
            messages,
            attachments,
            participants.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList(),
            earliest,
            latest);
    }

    private static string InferMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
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
