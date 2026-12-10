using System.Security.Cryptography;
using System.Text.Json;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Data.Repositories;
using iBridge.Protocol;
using iBridge.Protocol.Security;

namespace iBridge.Transfer;

public sealed record BackupManifestFileEntry(
    string RelativePath,
    long SizeBytes,
    string Sha256);

public sealed record BackupPackageManifest(
    string BackupId,
    string DeviceId,
    string DeviceName,
    BackupKind Kind,
    DateTimeOffset CreatedUtc,
    IReadOnlyList<BackupManifestFileEntry> Files);

public sealed class BackupManager
{
    private readonly BackupRepository _backupRepository;

    public BackupManager(BackupRepository backupRepository)
    {
        _backupRepository = backupRepository;
    }

    public async Task<BackupRecord> CreateFileBackupAsync(
        string sourceDirectory,
        string backupsRootDirectory,
        string deviceId,
        string deviceName,
        BackupKind kind = BackupKind.IBridgeFileBackup,
        CancellationToken ct = default)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, sourceDirectory);
        }

        var backupId = $"bkp_{DateTimeOffset.UtcNow:yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
        var safeDevice = SafePathValidator.SanitizeFileName(deviceName);
        var backupDir = SafePathValidator.ResolveSafeChildPath(backupsRootDirectory, Path.Combine(safeDevice, backupId));
        var payloadDir = Path.Combine(backupDir, "Payload");
        Directory.CreateDirectory(payloadDir);

        var entries = new List<BackupManifestFileEntry>();
        long totalBytes = 0;

        foreach (var srcFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();
            var rel = Path.GetRelativePath(sourceDirectory, srcFile);
            if (rel.EndsWith(".ibridge.part", StringComparison.OrdinalIgnoreCase) ||
                rel.EndsWith(".ibridge.manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var dstFile = SafePathValidator.ResolveSafeChildPath(payloadDir, rel);
            Directory.CreateDirectory(Path.GetDirectoryName(dstFile)!);
            var part = dstFile + ".ibridge.part";

            await using (var s = new FileStream(srcFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, useAsync: true))
            await using (var d = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
            {
                await s.CopyToAsync(d, ct).ConfigureAwait(false);
            }
            File.Move(part, dstFile, overwrite: true);

            var sha = DestinationOrganizer.ComputeFileSha256(dstFile);
            var len = new FileInfo(dstFile).Length;
            totalBytes += len;
            entries.Add(new BackupManifestFileEntry(rel.Replace('\\', '/'), len, sha));
        }

        var manifest = new BackupPackageManifest(backupId, deviceId, deviceName, kind, DateTimeOffset.UtcNow, entries);
        var manifestPath = Path.Combine(backupDir, "backup.manifest.json");
        var manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest, ProtocolJson.Options);
        await File.WriteAllBytesAsync(manifestPath, manifestBytes, ct).ConfigureAwait(false);
        var manifestSha = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));

        var record = new BackupRecord
        {
            BackupId = backupId,
            DeviceId = deviceId,
            DeviceName = deviceName,
            Kind = kind,
            DestinationPath = backupDir,
            TotalSizeBytes = totalBytes,
            FileCount = entries.Count,
            IsEncrypted = false,
            IntegrityVerified = true,
            ManifestSha256 = manifestSha,
            CreatedUtc = manifest.CreatedUtc,
            Notes = kind == BackupKind.IBridgeFileBackup
                ? "iBridge user-accessible file backup (photos, documents, WhatsApp exports). Does not replace Apple full system backup."
                : "Exported application data archive."
        };

        _backupRepository.SaveBackup(record);
        return record;
    }

    public async Task<bool> VerifyBackupIntegrityAsync(string backupDirectory, CancellationToken ct = default)
    {
        var manifestPath = Path.Combine(backupDirectory, "backup.manifest.json");
        var payloadDir = Path.Combine(backupDirectory, "Payload");
        if (!File.Exists(manifestPath) || !Directory.Exists(payloadDir))
        {
            throw new IBridgeException(IBridgeErrorCode.UnsupportedBackupFormat, backupDirectory);
        }

        var bytes = await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false);
        var manifest = JsonSerializer.Deserialize<BackupPackageManifest>(bytes, ProtocolJson.Options)
            ?? throw new IBridgeException(IBridgeErrorCode.UnsupportedBackupFormat, "Corrupt backup manifest.");

        foreach (var entry in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            var target = SafePathValidator.ResolveSafeChildPath(payloadDir, entry.RelativePath);
            if (!File.Exists(target)) return false;

            var actualSha = DestinationOrganizer.ComputeFileSha256(target);
            if (!string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    public async Task<int> RestoreBackupFilesAsync(
        string backupDirectory,
        string restoreDestinationDirectory,
        CancellationToken ct = default)
    {
        if (!await VerifyBackupIntegrityAsync(backupDirectory, ct).ConfigureAwait(false))
        {
            throw new IBridgeException(IBridgeErrorCode.IntegrityVerificationFailed, backupDirectory);
        }

        var manifestPath = Path.Combine(backupDirectory, "backup.manifest.json");
        var payloadDir = Path.Combine(backupDirectory, "Payload");
        var manifest = JsonSerializer.Deserialize<BackupPackageManifest>(
            await File.ReadAllBytesAsync(manifestPath, ct).ConfigureAwait(false),
            ProtocolJson.Options)!;

        Directory.CreateDirectory(restoreDestinationDirectory);
        var count = 0;

        foreach (var entry in manifest.Files)
        {
            ct.ThrowIfCancellationRequested();
            var src = SafePathValidator.ResolveSafeChildPath(payloadDir, entry.RelativePath);
            var dst = SafePathValidator.ResolveSafeChildPath(restoreDestinationDirectory, entry.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);

            var part = dst + ".ibridge.part";
            await using (var s = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, useAsync: true))
            await using (var d = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
            {
                await s.CopyToAsync(d, ct).ConfigureAwait(false);
            }
            File.Move(part, dst, overwrite: true);
            count++;
        }

        return count;
    }
}
