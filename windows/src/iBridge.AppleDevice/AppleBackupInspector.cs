using System.Xml.Linq;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Protocol.Security;
using Microsoft.Data.Sqlite;

namespace iBridge.AppleDevice;

public sealed record AppleBackupSummary(
    string BackupFolderPath,
    string DeviceName,
    string ProductType,
    string IosVersion,
    string SerialNumber,
    string UniqueIdentifier,
    bool IsEncrypted,
    DateTimeOffset? LastBackupUtc,
    long TotalSizeBytes,
    int IndexedFileCount);

public sealed record AppleBackupEntry(
    string FileId,
    string Domain,
    string RelativePath,
    string PhysicalBlobPath);

public static class AppleBackupInspector
{
    public static IReadOnlyList<string> DiscoverStandardBackupDirectories()
    {
        var candidates = new List<string>();
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        var paths = new[]
        {
            Path.Combine(appData, "Apple Computer", "MobileSync", "Backup"),
            Path.Combine(userProfile, "Apple", "MobileSync", "Backup")
        };

        foreach (var root in paths)
        {
            if (!Directory.Exists(root)) continue;
            foreach (var dir in Directory.GetDirectories(root))
            {
                if (File.Exists(Path.Combine(dir, "Info.plist")) ||
                    File.Exists(Path.Combine(dir, "Manifest.plist")))
                {
                    candidates.Add(dir);
                }
            }
        }

        return candidates;
    }

    public static AppleBackupSummary InspectBackupDirectory(string backupDir)
    {
        if (!Directory.Exists(backupDir))
        {
            throw new IBridgeException(IBridgeErrorCode.UnsupportedBackupFormat, backupDir);
        }

        var infoPlist = Path.Combine(backupDir, "Info.plist");
        var manifestPlist = Path.Combine(backupDir, "Manifest.plist");
        var manifestDb = Path.Combine(backupDir, "Manifest.db");

        if (!File.Exists(infoPlist) && !File.Exists(manifestPlist))
        {
            throw new IBridgeException(IBridgeErrorCode.UnsupportedBackupFormat, "Missing Info.plist and Manifest.plist");
        }

        string deviceName = Path.GetFileName(backupDir);
        string productType = "iPhone";
        string iosVersion = string.Empty;
        string serial = string.Empty;
        string udid = Path.GetFileName(backupDir);
        DateTimeOffset? lastBackup = null;

        if (File.Exists(infoPlist))
        {
            var doc = XDocument.Load(infoPlist);
            var dict = doc.Root?.Element("dict");
            if (dict is not null)
            {
                deviceName = AppleMobileDeviceDetector.FindDictValue(dict, "Device Name")?.Value ?? deviceName;
                productType = AppleMobileDeviceDetector.FindDictValue(dict, "Product Type")?.Value ?? productType;
                iosVersion = AppleMobileDeviceDetector.FindDictValue(dict, "Product Version")?.Value ?? iosVersion;
                serial = AppleMobileDeviceDetector.FindDictValue(dict, "Serial Number")?.Value ?? serial;
                udid = AppleMobileDeviceDetector.FindDictValue(dict, "Unique Identifier")?.Value ?? udid;
                var dateVal = AppleMobileDeviceDetector.FindDictValue(dict, "Last Backup Date")?.Value;
                if (DateTimeOffset.TryParse(dateVal, out var parsedDate))
                {
                    lastBackup = parsedDate;
                }
            }
        }

        bool isEncrypted = false;
        if (File.Exists(manifestPlist))
        {
            var mdoc = XDocument.Load(manifestPlist);
            var mdict = mdoc.Root?.Element("dict");
            if (mdict is not null)
            {
                var encNode = AppleMobileDeviceDetector.FindDictValue(mdict, "IsEncrypted");
                isEncrypted = encNode?.Name.LocalName.Equals("true", StringComparison.OrdinalIgnoreCase) == true;
            }
        }

        int indexedCount = 0;
        if (!isEncrypted && File.Exists(manifestDb))
        {
            try
            {
                using var conn = new SqliteConnection($"Data Source={manifestDb};Mode=ReadOnly");
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Files WHERE flags = 1;";
                indexedCount = Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch
            {
                indexedCount = 0;
            }
        }

        long totalBytes = 0;
        foreach (var file in Directory.EnumerateFiles(backupDir, "*", SearchOption.AllDirectories))
        {
            try { totalBytes += new FileInfo(file).Length; } catch { }
        }

        return new AppleBackupSummary(
            backupDir,
            deviceName,
            productType,
            iosVersion,
            serial,
            udid,
            isEncrypted,
            lastBackup,
            totalBytes,
            indexedCount);
    }

    public static IReadOnlyList<AppleBackupEntry> QueryDomainFiles(
        string backupDir,
        string domainFilter,
        int limit = 500)
    {
        var summary = InspectBackupDirectory(backupDir);
        if (summary.IsEncrypted)
        {
            throw new IBridgeException(IBridgeErrorCode.EncryptedBackupRequiresPassphrase, summary.DeviceName);
        }

        var manifestDb = Path.Combine(backupDir, "Manifest.db");
        if (!File.Exists(manifestDb))
        {
            throw new IBridgeException(IBridgeErrorCode.UnsupportedBackupFormat, "Manifest.db not found.");
        }

        var entries = new List<AppleBackupEntry>();
        using var conn = new SqliteConnection($"Data Source={manifestDb};Mode=ReadOnly");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT fileID, domain, relativePath
            FROM Files
            WHERE flags = 1 AND domain LIKE $domain
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$domain", domainFilter);
        cmd.Parameters.AddWithValue("$limit", limit);

        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var fileId = reader.GetString(0);
            var domain = reader.GetString(1);
            var rel = reader.IsDBNull(2) ? string.Empty : reader.GetString(2);
            if (fileId.Length < 2) continue;

            var blobPath = SafePathValidator.ResolveSafeChildPath(
                backupDir,
                Path.Combine(fileId[..2], fileId));

            if (File.Exists(blobPath))
            {
                entries.Add(new AppleBackupEntry(fileId, domain, rel, blobPath));
            }
        }

        return entries;
    }
}
