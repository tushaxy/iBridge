using System.Security.Cryptography;
using iBridge.Core.Errors;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using iBridge.Protocol.Security;

namespace iBridge.Transfer;

public sealed class DestinationOrganizer : IDestinationOrganizer
{
    public string ResolveTargetPath(
        TransferSettings settings,
        string deviceName,
        RemoteFileItem item,
        bool isOptimizedCopy)
    {
        var safeDevice = SafePathValidator.SanitizeFileName(string.IsNullOrWhiteSpace(deviceName) ? "iPhone" : deviceName);
        var safeFileName = SafePathValidator.SanitizeFileName(item.FileName);
        var deviceRoot = SafePathValidator.ResolveSafeChildPath(settings.DestinationRoot, safeDevice);

        string relativeSubfolder = settings.OrganizationMode switch
        {
            FolderOrganizationMode.ByCategory => ResolveCategoryFolder(item, isOptimizedCopy),
            FolderOrganizationMode.ByDate => Path.Combine(
                ResolveCategoryFolder(item, isOptimizedCopy),
                item.CreatedUtc.ToString("yyyy"),
                item.CreatedUtc.ToString("yyyy-MM")),
            FolderOrganizationMode.ByOriginalFolder => ResolveOriginalFolder(item, isOptimizedCopy),
            FolderOrganizationMode.BySourceApp => Path.Combine(
                SafePathValidator.SanitizeFileName(string.IsNullOrWhiteSpace(item.SourceApp) ? "iOS" : item.SourceApp),
                isOptimizedCopy ? "Optimized" : "Original"),
            FolderOrganizationMode.KeepOriginalStructure => ResolveOriginalFolder(item, isOptimizedCopy),
            _ => ResolveCategoryFolder(item, isOptimizedCopy)
        };

        var relativeFile = string.IsNullOrWhiteSpace(relativeSubfolder)
            ? safeFileName
            : Path.Combine(relativeSubfolder, safeFileName);

        return SafePathValidator.ResolveSafeChildPath(deviceRoot, relativeFile);
    }

    public (string FinalPath, bool ShouldSkip) ApplyDuplicatePolicy(
        string candidatePath,
        string? sourceSha256,
        DuplicatePolicy policy,
        Func<string, bool>? confirmOverwrite = null)
    {
        if (!File.Exists(candidatePath))
        {
            return (candidatePath, false);
        }

        switch (policy)
        {
            case DuplicatePolicy.Skip:
                return (candidatePath, true);

            case DuplicatePolicy.ReplaceAfterConfirmation:
                if (confirmOverwrite is not null && !confirmOverwrite(candidatePath))
                {
                    return (candidatePath, true);
                }
                return (candidatePath, false);

            case DuplicatePolicy.KeepBoth:
            case DuplicatePolicy.RenameAutomatically:
                if (policy == DuplicatePolicy.KeepBoth && !string.IsNullOrWhiteSpace(sourceSha256))
                {
                    var existingHash = ComputeFileSha256(candidatePath);
                    if (string.Equals(existingHash, sourceSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return (candidatePath, true);
                    }
                }
                return (GenerateUniqueName(candidatePath), false);

            default:
                return (candidatePath, true);
        }
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128);
        return Convert.ToHexStringLower(SHA256.HashData(fs));
    }

    private static string ResolveCategoryFolder(RemoteFileItem item, bool isOptimizedCopy)
    {
        var qualityTier = isOptimizedCopy ? "Optimized" : "Original";
        return item.Category switch
        {
            DataCategory.Photos => Path.Combine("Photos", qualityTier),
            DataCategory.Screenshots => Path.Combine("Photos", "Screenshots", qualityTier),
            DataCategory.Videos => Path.Combine("Videos", qualityTier),
            DataCategory.ScreenRecordings => Path.Combine("Videos", "Screen Recordings", qualityTier),
            DataCategory.WhatsAppMedia => ResolveWhatsAppSubfolder(item.MimeType, item.FileName),
            DataCategory.Documents => "Documents",
            DataCategory.Pdfs => Path.Combine("Documents", "PDFs"),
            DataCategory.Audio => "Audio",
            DataCategory.Downloads => "Downloads",
            DataCategory.Contacts => "Contacts",
            DataCategory.Calendars => "Calendars",
            DataCategory.UserAccessibleAppFiles => Path.Combine("App Files", SafePathValidator.SanitizeFileName(item.SourceApp)),
            DataCategory.SupportedBackupContents => "Backups",
            _ => "Other"
        };
    }

    private static string ResolveWhatsAppSubfolder(string mimeType, string fileName)
    {
        var ext = Path.GetExtension(fileName).ToLowerInvariant();
        if (ext == ".txt" || ext == ".chat")
            return Path.Combine("WhatsApp", "Chat Exports");
        if (mimeType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".heic")
            return Path.Combine("WhatsApp", "Images");
        if (mimeType.StartsWith("video/", StringComparison.OrdinalIgnoreCase) || ext is ".mp4" or ".mov" or ".m4v")
            return Path.Combine("WhatsApp", "Videos");
        if (mimeType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || ext is ".opus" or ".m4a" or ".ogg" or ".aac" or ".mp3")
            return Path.Combine("WhatsApp", "Audio");
        return Path.Combine("WhatsApp", "Documents");
    }

    private static string ResolveOriginalFolder(RemoteFileItem item, bool isOptimizedCopy)
    {
        var relDir = Path.GetDirectoryName(item.RelativePath) ?? string.Empty;
        var cleanSegs = relDir
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Select(SafePathValidator.SanitizeFileName)
            .ToArray();

        var baseDir = cleanSegs.Length > 0 ? Path.Combine(cleanSegs) : ResolveCategoryFolder(item, isOptimizedCopy);
        return isOptimizedCopy ? Path.Combine(baseDir, "Optimized") : baseDir;
    }

    private static string GenerateUniqueName(string candidatePath)
    {
        var dir = Path.GetDirectoryName(candidatePath)!;
        var stem = Path.GetFileNameWithoutExtension(candidatePath);
        var ext = Path.GetExtension(candidatePath);
        for (var i = 1; i < 100_000; i++)
        {
            var next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next))
            {
                return next;
            }
        }
        throw new IBridgeException(IBridgeErrorCode.DuplicateFile, candidatePath);
    }
}
