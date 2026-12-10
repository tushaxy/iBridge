using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using iBridge.AppleDevice.Wpd;
using iBridge.Core.Errors;
using iBridge.Core.Models;

namespace iBridge.AppleDevice;

public sealed record WpdDeviceSummary(
    string PnpDeviceId,
    string FriendlyName,
    string Manufacturer,
    string Description);

public sealed record WpdCatalogSnapshot(
    IReadOnlyList<RemoteFileItem> MediaItems,
    IReadOnlyList<RemoteFileItem> FileItems);

[SupportedOSPlatform("windows")]
public static class WpdIphoneProvider
{
    private const uint STGM_READ = 0;

    public static IReadOnlyList<WpdDeviceSummary> DiscoverAppleWpdDevices()
    {
        if (!OperatingSystem.IsWindows()) return [];

        var manager = (IPortableDeviceManager)new PortableDeviceManagerClass();
        try
        {
            manager.RefreshDeviceList();
            uint count = 0;
            manager.GetDevices(null, ref count);
            if (count == 0) return [];

            var ids = new string[count];
            manager.GetDevices(ids, ref count);

            var results = new List<WpdDeviceSummary>();
            for (var i = 0; i < count; i++)
            {
                var id = ids[i];
                if (string.IsNullOrWhiteSpace(id)) continue;

                var friendly = ReadManagerString((char[]? buf, ref uint len) => manager.GetDeviceFriendlyName(id, buf, ref len));
                var mfg = ReadManagerString((char[]? buf, ref uint len) => manager.GetDeviceManufacturer(id, buf, ref len));
                var desc = ReadManagerString((char[]? buf, ref uint len) => manager.GetDeviceDescription(id, buf, ref len));

                if (id.Contains("vid_05ac", StringComparison.OrdinalIgnoreCase) ||
                    friendly.Contains("iPhone", StringComparison.OrdinalIgnoreCase) ||
                    friendly.Contains("iPad", StringComparison.OrdinalIgnoreCase) ||
                    mfg.Contains("Apple", StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new WpdDeviceSummary(
                        id,
                        string.IsNullOrWhiteSpace(friendly) ? "Apple iPhone" : friendly,
                        mfg,
                        desc));
                }
            }

            return results;
        }
        finally
        {
            Marshal.ReleaseComObject(manager);
        }
    }

    public static IReadOnlyList<RemoteFileItem> EnumerateMedia(
        string pnpDeviceId,
        string deviceId,
        int maxItems = 2500,
        CancellationToken ct = default) =>
        EnumerateAllObjects(pnpDeviceId, deviceId, maxItems, ct).MediaItems;

    public static WpdCatalogSnapshot EnumerateAllObjects(
        string pnpDeviceId,
        string deviceId,
        int maxItems = 5000,
        CancellationToken ct = default)
    {
        if (!OperatingSystem.IsWindows()) return new([], []);

        var device = OpenDevice(pnpDeviceId);
        try
        {
            device.Content(out var content);
            content.Properties(out var properties);
            var keys = CreateReadKeys();

            var media = new List<RemoteFileItem>();
            var files = new List<RemoteFileItem>();
            var stack = new Stack<(string ObjectId, string RelPath)>();
            stack.Push(("DEVICE", string.Empty));

            while (stack.Count > 0 && (media.Count + files.Count) < maxItems)
            {
                ct.ThrowIfCancellationRequested();
                var (parentId, parentPath) = stack.Pop();

                content.EnumObjects(0, parentId, null, out var enumIds);
                try
                {
                    const uint batchSize = 64;
                    var objIds = new string[batchSize];
                    while ((media.Count + files.Count) < maxItems)
                    {
                        ct.ThrowIfCancellationRequested();
                        uint fetched = 0;
                        var hr = enumIds.Next(batchSize, objIds, ref fetched);
                        if (fetched == 0) break;

                        for (var i = 0; i < fetched && (media.Count + files.Count) < maxItems; i++)
                        {
                            var objId = objIds[i];
                            if (string.IsNullOrWhiteSpace(objId)) continue;

                            var meta = TryReadObjectMetadata(properties, keys, objId);
                            if (meta is null) continue;

                            if (meta.IsFolder)
                            {
                                var nextPath = string.IsNullOrEmpty(parentPath)
                                    ? meta.Name
                                    : $"{parentPath}/{meta.Name}";
                                stack.Push((objId, nextPath));
                            }
                            else if (IsSupportedMediaFile(meta.FileName))
                            {
                                var category = ClassifyMediaCategory(meta.FileName);
                                media.Add(new RemoteFileItem
                                {
                                    ItemId = objId,
                                    DeviceId = deviceId,
                                    Category = category,
                                    FileName = meta.FileName,
                                    RelativePath = string.IsNullOrEmpty(parentPath) ? meta.FileName : $"{parentPath}/{meta.FileName}",
                                    SourceApp = "USB Camera Roll (WPD)",
                                    MimeType = InferMimeType(meta.FileName),
                                    SizeBytes = (long)meta.SizeBytes,
                                    CreatedUtc = meta.CreatedUtc,
                                    ModifiedUtc = meta.ModifiedUtc,
                                    IsScreenshot = category == DataCategory.Screenshots,
                                    IsScreenRecording = category == DataCategory.ScreenRecordings
                                });
                            }
                            else
                            {
                                var ext = Path.GetExtension(meta.FileName);
                                // Skip Apple's XML photo-edit sidecars (.AAE) — they are not user documents.
                                if (ext.Equals(".aae", StringComparison.OrdinalIgnoreCase)) continue;

                                var fileCat = ClassifyNonMediaCategory(meta.FileName);
                                files.Add(new RemoteFileItem
                                {
                                    ItemId = objId,
                                    DeviceId = deviceId,
                                    Category = fileCat,
                                    FileName = meta.FileName,
                                    RelativePath = string.IsNullOrEmpty(parentPath) ? meta.FileName : $"{parentPath}/{meta.FileName}",
                                    SourceApp = "USB Storage (WPD)",
                                    MimeType = InferMimeType(meta.FileName),
                                    SizeBytes = (long)meta.SizeBytes,
                                    CreatedUtc = meta.CreatedUtc,
                                    ModifiedUtc = meta.ModifiedUtc,
                                    CompressionDisabled = true
                                });
                            }
                        }

                        if (hr != 0) break;
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(enumIds);
                }
            }

            Marshal.ReleaseComObject(keys);
            Marshal.ReleaseComObject(properties);
            Marshal.ReleaseComObject(content);
            return new WpdCatalogSnapshot(media, files);
        }
        finally
        {
            device.Close();
            Marshal.ReleaseComObject(device);
        }
    }

    /// <summary>
    /// Opens a persistent WPD session so batch transfers avoid reopening the USB device per file.
    /// </summary>
    public static WpdTransferSession OpenTransferSession(string pnpDeviceId) => new(pnpDeviceId);

    public sealed class WpdTransferSession : IDisposable
    {
        private readonly IPortableDevice _device;
        private readonly IPortableDeviceContent _content;
        private readonly IPortableDeviceResources _resources;
        private byte[] _sharedBuffer = new byte[1024 * 1024];

        internal WpdTransferSession(string pnpDeviceId)
        {
            _device = OpenDevice(pnpDeviceId);
            _device.Content(out _content);
            _content.Transfer(out _resources);
        }

        public (long BytesWritten, string Sha256) StreamObjectToFile(
            string objectId,
            string targetFilePath,
            Action<long>? onBytesWritten = null,
            CancellationToken ct = default)
        {
            var resKey = WpdKeys.WPD_RESOURCE_DEFAULT;
            uint bufferSize = 1024 * 1024; // 1 MiB high-throughput USB buffer
            _resources.GetStream(objectId, ref resKey, STGM_READ, ref bufferSize, out var comStream);
            try
            {
                var dir = Path.GetDirectoryName(targetFilePath);
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);

                var partPath = targetFilePath + ".ibridge.part";
                var bufLen = Math.Max(256 * 1024, (int)bufferSize);
                if (_sharedBuffer.Length < bufLen)
                {
                    _sharedBuffer = new byte[bufLen];
                }
                var buf = _sharedBuffer;
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                long total = 0;

                using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, bufLen))
                {
                    var pcbReadPtr = Marshal.AllocCoTaskMem(sizeof(int));
                    try
                    {
                        while (true)
                        {
                            ct.ThrowIfCancellationRequested();
                            comStream.Read(buf, bufLen, pcbReadPtr);
                            var bytesRead = Marshal.ReadInt32(pcbReadPtr);
                            if (bytesRead <= 0) break;

                            fs.Write(buf, 0, bytesRead);
                            sha.AppendData(buf, 0, bytesRead);
                            total += bytesRead;
                            onBytesWritten?.Invoke(total);
                        }
                    }
                    finally
                    {
                        Marshal.FreeCoTaskMem(pcbReadPtr);
                    }
                }

                File.Move(partPath, targetFilePath, overwrite: true);
                return (total, Convert.ToHexStringLower(sha.GetHashAndReset()));
            }
            catch
            {
                try
                {
                    var partPath = targetFilePath + ".ibridge.part";
                    if (File.Exists(partPath)) File.Delete(partPath);
                }
                catch { }
                throw;
            }
            finally
            {
                Marshal.ReleaseComObject(comStream);
            }
        }

        public void Dispose()
        {
            Marshal.ReleaseComObject(_resources);
            Marshal.ReleaseComObject(_content);
            _device.Close();
            Marshal.ReleaseComObject(_device);
        }
    }

    public static async Task<(string StagingFilePath, string Sha256)> CopyObjectToStagingFileAsync(
        string pnpDeviceId,
        string objectId,
        string stagingFilePath,
        Action<long>? onBytesWritten = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            using var session = OpenTransferSession(pnpDeviceId);
            session.StreamObjectToFile(objectId, stagingFilePath, onBytesWritten, ct);
            using var fs = new FileStream(stagingFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128);
            var sha = Convert.ToHexStringLower(SHA256.HashData(fs));
            return (stagingFilePath, sha);
        }, ct).ConfigureAwait(false);
    }

    private static IPortableDevice OpenDevice(string pnpDeviceId)
    {
        var clientInfo = (IPortableDeviceValues)new PortableDeviceValuesClass();
        var kName = WpdKeys.WPD_CLIENT_NAME;
        var kMaj = WpdKeys.WPD_CLIENT_MAJOR_VERSION;
        var kMin = WpdKeys.WPD_CLIENT_MINOR_VERSION;
        var kRev = WpdKeys.WPD_CLIENT_REVISION;
        var kQos = WpdKeys.WPD_CLIENT_SECURITY_QUALITY_OF_SERVICE;

        clientInfo.SetStringValue(ref kName, "iBridge");
        clientInfo.SetUnsignedIntegerValue(ref kMaj, 1);
        clientInfo.SetUnsignedIntegerValue(ref kMin, 0);
        clientInfo.SetUnsignedIntegerValue(ref kRev, 0);
        clientInfo.SetUnsignedIntegerValue(ref kQos, 0x00020000);

        var device = (IPortableDevice)new PortableDeviceFtmClass();
        try
        {
            device.Open(pnpDeviceId, clientInfo);
            return device;
        }
        catch (Exception ex)
        {
            Marshal.ReleaseComObject(device);
            throw new IBridgeException(IBridgeErrorCode.IphoneNotTrusted, ex.Message, ex);
        }
        finally
        {
            Marshal.ReleaseComObject(clientInfo);
        }
    }

    private static IPortableDeviceKeyCollection CreateReadKeys()
    {
        var keys = (IPortableDeviceKeyCollection)new PortableDeviceKeyCollectionClass();
        var kName = WpdKeys.WPD_OBJECT_NAME;
        var kOrig = WpdKeys.WPD_OBJECT_ORIGINAL_FILE_NAME;
        var kType = WpdKeys.WPD_OBJECT_CONTENT_TYPE;
        var kSize = WpdKeys.WPD_OBJECT_SIZE;
        var kCreated = WpdKeys.WPD_OBJECT_DATE_CREATED;
        var kMod = WpdKeys.WPD_OBJECT_DATE_MODIFIED;
        keys.Add(ref kName);
        keys.Add(ref kOrig);
        keys.Add(ref kType);
        keys.Add(ref kSize);
        keys.Add(ref kCreated);
        keys.Add(ref kMod);
        return keys;
    }

    private sealed record WpdObjMeta(string Name, string FileName, bool IsFolder, ulong SizeBytes, DateTimeOffset CreatedUtc, DateTimeOffset ModifiedUtc);

    private static WpdObjMeta? TryReadObjectMetadata(IPortableDeviceProperties props, IPortableDeviceKeyCollection keys, string objId)
    {
        try
        {
            props.GetValues(objId, keys, out var vals);
            try
            {
                var kName = WpdKeys.WPD_OBJECT_NAME;
                var kOrig = WpdKeys.WPD_OBJECT_ORIGINAL_FILE_NAME;
                var kType = WpdKeys.WPD_OBJECT_CONTENT_TYPE;
                var kSize = WpdKeys.WPD_OBJECT_SIZE;
                var kCreated = WpdKeys.WPD_OBJECT_DATE_CREATED;
                var kMod = WpdKeys.WPD_OBJECT_DATE_MODIFIED;

                string name = TryGetString(vals, ref kName) ?? objId;
                string origName = TryGetString(vals, ref kOrig) ?? name;
                Guid contentType = TryGetGuid(vals, ref kType);
                bool isFolder = contentType == WpdKeys.WPD_CONTENT_TYPE_FOLDER ||
                                contentType == WpdKeys.WPD_CONTENT_TYPE_FUNCTIONAL_OBJECT;
                ulong size = TryGetUInt64(vals, ref kSize);
                var created = TryGetDate(vals, ref kCreated) ?? DateTimeOffset.UtcNow;
                var modified = TryGetDate(vals, ref kMod) ?? created;

                return new WpdObjMeta(name, origName, isFolder, size, created, modified);
            }
            finally
            {
                Marshal.ReleaseComObject(vals);
            }
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetString(IPortableDeviceValues vals, ref PropertyKey key)
    {
        try { vals.GetStringValue(ref key, out var s); return s; } catch { return null; }
    }

    private static Guid TryGetGuid(IPortableDeviceValues vals, ref PropertyKey key)
    {
        try { vals.GetGuidValue(ref key, out var g); return g; } catch { return Guid.Empty; }
    }

    private static ulong TryGetUInt64(IPortableDeviceValues vals, ref PropertyKey key)
    {
        try { vals.GetUnsignedLargeIntegerValue(ref key, out var u); return u; } catch { return 0; }
    }

    private static DateTimeOffset? TryGetDate(IPortableDeviceValues vals, ref PropertyKey key)
    {
        try
        {
            vals.GetValue(ref key, out var pv);
            if (pv.Vt == 7)
            {
                return new DateTimeOffset(DateTime.FromOADate(pv.DoubleVal), TimeSpan.Zero);
            }
            if (pv.Vt == 64)
            {
                var ft = ((long)pv.FileTime.dwHighDateTime << 32) | (uint)pv.FileTime.dwLowDateTime;
                return DateTimeOffset.FromFileTime(ft);
            }
            return null;
        }
        catch { return null; }
    }

    private delegate void ManagerStringGetter(char[]? buf, ref uint len);

    private static string ReadManagerString(ManagerStringGetter getter)
    {
        uint len = 0;
        getter(null, ref len);
        if (len <= 1) return string.Empty;
        var buf = new char[len];
        getter(buf, ref len);
        return new string(buf).TrimEnd('\0');
    }

    private static bool IsSupportedMediaFile(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" or ".heic" or ".heif" or ".png" or ".webp" or ".dng" or ".gif"
            or ".mov" or ".mp4" or ".m4v" => true,
        _ => false
    };

    private static DataCategory ClassifyMediaCategory(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".mov" or ".mp4" or ".m4v" => DataCategory.Videos,
        ".png" => DataCategory.Screenshots,
        _ => DataCategory.Photos
    };

    private static DataCategory ClassifyNonMediaCategory(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => DataCategory.Pdfs,
        ".m4a" or ".mp3" or ".wav" or ".aac" or ".opus" => DataCategory.Audio,
        _ => DataCategory.Documents
    };

    private static string InferMimeType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".jpg" or ".jpeg" => "image/jpeg",
        ".heic" or ".heif" => "image/heic",
        ".png" => "image/png",
        ".webp" => "image/webp",
        ".mov" => "video/quicktime",
        ".mp4" or ".m4v" => "video/mp4",
        ".pdf" => "application/pdf",
        ".txt" => "text/plain",
        _ => "application/octet-stream"
    };
}
