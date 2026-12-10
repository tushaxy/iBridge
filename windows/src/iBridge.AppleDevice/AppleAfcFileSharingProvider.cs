using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using iBridge.Core.Errors;
using iBridge.Core.Models;

namespace iBridge.AppleDevice;

[SupportedOSPlatform("windows")]
public static class AppleAfcFileSharingProvider
{
    private const string MobileDeviceSupportDir = @"C:\Program Files\Common Files\Apple\Mobile Device Support";
    private const string MobileDeviceDll = "MobileDevice.dll";
    private const string CoreFoundationDll = "CoreFoundation.dll";
    private const uint kCFStringEncodingUTF8 = 0x08000100;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string lpPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi)]
    private static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport(CoreFoundationDll)]
    private static extern IntPtr CFStringCreateWithCString(IntPtr alloc, byte[] cStr, uint encoding);

    [DllImport(CoreFoundationDll)]
    private static extern bool CFStringGetCString(IntPtr theString, byte[] buffer, int bufferSize, uint encoding);

    [DllImport(CoreFoundationDll)]
    private static extern int CFDictionaryGetCount(IntPtr theDict);

    [DllImport(CoreFoundationDll)]
    private static extern void CFDictionaryGetKeysAndValues(IntPtr theDict, IntPtr[] keys, IntPtr[] values);

    [DllImport(CoreFoundationDll)]
    private static extern IntPtr CFDictionaryGetValue(IntPtr theDict, IntPtr key);

    [DllImport(CoreFoundationDll)]
    private static extern IntPtr CFDictionaryCreate(IntPtr alloc, IntPtr[] keys, IntPtr[] values, int numValues, IntPtr kcb, IntPtr vcb);

    [DllImport(CoreFoundationDll)]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(CoreFoundationDll)]
    private static extern int CFGetTypeID(IntPtr cf);

    [DllImport(CoreFoundationDll)]
    private static extern int CFBooleanGetTypeID();

    [DllImport(CoreFoundationDll)]
    private static extern bool CFBooleanGetValue(IntPtr boolean);

    [DllImport(CoreFoundationDll)]
    private static extern int CFRunLoopRunInMode(IntPtr mode, double seconds, bool returnAfterSourceHandled);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NotifyCallback(ref AMDeviceNotificationCallbackInfo info, IntPtr arg);

    [StructLayout(LayoutKind.Sequential)]
    private struct AMDeviceNotificationCallbackInfo
    {
        public IntPtr dev;
        public uint msg;
    }

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceNotificationSubscribe(NotifyCallback cb, uint u0, uint u1, IntPtr u2, out IntPtr notif);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceNotificationUnsubscribe(IntPtr notif);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceConnect(IntPtr d);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceDisconnect(IntPtr d);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceIsPaired(IntPtr d);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceValidatePairing(IntPtr d);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceStartSession(IntPtr d);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceStopSession(IntPtr d);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceLookupApplications(IntPtr device, IntPtr options, out IntPtr appDict);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AMDeviceCreateHouseArrestService(IntPtr d, IntPtr bundleId, IntPtr options, out IntPtr afcConn);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCDirectoryOpen(IntPtr conn, byte[] pathUtf8, out IntPtr dir);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCDirectoryRead(IntPtr conn, IntPtr dir, out IntPtr namePtr);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCDirectoryClose(IntPtr conn, IntPtr dir);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCFileInfoOpen(IntPtr conn, byte[] pathUtf8, out IntPtr dict);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCKeyValueRead(IntPtr dict, out IntPtr keyPtr, out IntPtr valPtr);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCKeyValueClose(IntPtr dict);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCFileRefOpen(IntPtr conn, byte[] pathUtf8, ulong mode, out long fileRef);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCFileRefRead(IntPtr conn, long fileRef, byte[] buf, ref nint len);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCFileRefClose(IntPtr conn, long fileRef);

    [DllImport(MobileDeviceDll, CallingConvention = CallingConvention.Cdecl)]
    private static extern int AFCConnectionClose(IntPtr conn);

    public static bool IsSupportedHost() =>
        OperatingSystem.IsWindows() &&
        File.Exists(Path.Combine(MobileDeviceSupportDir, MobileDeviceDll));

    public static IReadOnlyList<RemoteFileItem> EnumerateSharedAppFiles(
        string deviceId,
        int maxFiles = 5000,
        CancellationToken ct = default)
    {
        if (!IsSupportedHost()) return [];

        SetDllDirectory(MobileDeviceSupportDir);
        var results = new List<RemoteFileItem>();

        return RunWithConnectedDevice(dev =>
        {
            if (AMDeviceLookupApplications(dev, IntPtr.Zero, out var apps) != 0 || apps == IntPtr.Zero)
            {
                return results;
            }

            var sharedApps = new List<(string BundleId, string DisplayName)>();
            try
            {
                int cnt = CFDictionaryGetCount(apps);
                var keys = new IntPtr[cnt];
                var vals = new IntPtr[cnt];
                CFDictionaryGetKeysAndValues(apps, keys, vals);

                var kSharing = CfStr("UIFileSharingEnabled");
                var kName = CfStr("CFBundleDisplayName");
                var kExec = CfStr("CFBundleName");
                try
                {
                    for (int i = 0; i < cnt; i++)
                    {
                        var sharingVal = CFDictionaryGetValue(vals[i], kSharing);
                        if (sharingVal != IntPtr.Zero &&
                            CFGetTypeID(sharingVal) == CFBooleanGetTypeID() &&
                            CFBooleanGetValue(sharingVal))
                        {
                            var bundle = CfToString(keys[i]);
                            var disp = CfToString(CFDictionaryGetValue(vals[i], kName));
                            if (string.IsNullOrWhiteSpace(disp)) disp = CfToString(CFDictionaryGetValue(vals[i], kExec));
                            if (string.IsNullOrWhiteSpace(disp)) disp = bundle;
                            if (!string.IsNullOrWhiteSpace(bundle))
                            {
                                sharedApps.Add((bundle, disp));
                            }
                        }
                    }
                }
                finally
                {
                    CFRelease(kSharing);
                    CFRelease(kName);
                    CFRelease(kExec);
                }
            }
            finally
            {
                CFRelease(apps);
            }

            foreach (var (bundleId, displayName) in sharedApps)
            {
                ct.ThrowIfCancellationRequested();
                if (results.Count >= maxFiles) break;

                var afcConn = OpenHouseArrestVendDocuments(dev, bundleId);
                if (afcConn == IntPtr.Zero) continue;

                try
                {
                    WalkAfcDirectory(afcConn, bundleId, displayName, deviceId, "/Documents", results, maxFiles, ct);
                }
                finally
                {
                    AFCConnectionClose(afcConn);
                }
            }

            return results;
        }) ?? results;
    }

    public static async Task<(long BytesWritten, string Sha256)> CopyAfcFileToDiskAsync(
        string bundleId,
        string afcPath,
        string destinationFilePath,
        Action<long>? onBytesWritten = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            if (!IsSupportedHost())
                throw new IBridgeException(IBridgeErrorCode.AppleDriverUnavailable);

            SetDllDirectory(MobileDeviceSupportDir);
            var outcome = RunWithConnectedDevice<(long, string)?>(dev =>
            {
                var afcConn = OpenHouseArrestVendDocuments(dev, bundleId);
                if (afcConn == IntPtr.Zero)
                    throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, $"{bundleId}:{afcPath}");

                try
                {
                    return StreamAfcFileInternal(afcConn, afcPath, destinationFilePath, onBytesWritten, ct);
                }
                finally
                {
                    AFCConnectionClose(afcConn);
                }
            });

            return outcome ?? throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected);
        }, ct).ConfigureAwait(false);
    }

    public static AfcBatchSession? OpenBatchSession()
    {
        if (!IsSupportedHost()) return null;
        SetDllDirectory(MobileDeviceSupportDir);

        IntPtr dev = FindConnectedDevice();
        if (dev == IntPtr.Zero) return null;

        if (AMDeviceConnect(dev) != 0 ||
            AMDeviceIsPaired(dev) != 1 ||
            AMDeviceValidatePairing(dev) != 0 ||
            AMDeviceStartSession(dev) != 0)
        {
            AMDeviceDisconnect(dev);
            return null;
        }

        return new AfcBatchSession(dev);
    }

    public sealed class AfcBatchSession : IDisposable
    {
        private readonly IntPtr _dev;
        private string? _activeBundleId;
        private IntPtr _activeConn;
        private readonly byte[] _sharedBuffer = new byte[1024 * 1024];

        internal AfcBatchSession(IntPtr dev)
        {
            _dev = dev;
        }

        public (long BytesWritten, string Sha256) CopyFile(
            string bundleId,
            string afcPath,
            string destinationFilePath,
            Action<long>? onBytesWritten = null,
            CancellationToken ct = default)
        {
            // Keep only one house_arrest service connection open at a time so iOS lockdownd does not drop subsequent apps.
            if (!string.Equals(_activeBundleId, bundleId, StringComparison.Ordinal) || _activeConn == IntPtr.Zero)
            {
                if (_activeConn != IntPtr.Zero)
                {
                    AFCConnectionClose(_activeConn);
                    _activeConn = IntPtr.Zero;
                    _activeBundleId = null;
                }

                _activeConn = OpenHouseArrestVendDocuments(_dev, bundleId);
                if (_activeConn == IntPtr.Zero)
                    throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, $"{bundleId}:{afcPath} (Could not open HouseArrest service; keep iPhone unlocked)");
                _activeBundleId = bundleId;
            }

            return StreamAfcFileInternal(_activeConn, afcPath, destinationFilePath, onBytesWritten, ct, _sharedBuffer);
        }

        public void Dispose()
        {
            if (_activeConn != IntPtr.Zero)
            {
                AFCConnectionClose(_activeConn);
                _activeConn = IntPtr.Zero;
            }
            AMDeviceStopSession(_dev);
            AMDeviceDisconnect(_dev);
        }
    }

    private static (long BytesWritten, string Sha256) StreamAfcFileInternal(
        IntPtr afcConn,
        string afcPath,
        string destinationFilePath,
        Action<long>? onBytesWritten,
        CancellationToken ct,
        byte[]? reusableBuffer = null)
    {
        var pathBytes = NullTermUtf8(afcPath);
        var openRc = AFCFileRefOpen(afcConn, pathBytes, 1 /* ReadOnly */, out var fileRef);
        if (openRc != 0 || fileRef == 0)
        {
            throw new IBridgeException(
                IBridgeErrorCode.FileAccessDenied,
                $"{afcPath} (AFC rc=0x{openRc:X}; unlock iPhone screen if Data-Protected)");
        }

        var dir = Path.GetDirectoryName(destinationFilePath);
        if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
        var partPath = destinationFilePath + ".ibridge.part";

        try
        {
            var buf = reusableBuffer ?? new byte[1024 * 1024];
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long total = 0;

            using (var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, buf.Length))
            {
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    nint toRead = buf.Length;
                    var rc = AFCFileRefRead(afcConn, fileRef, buf, ref toRead);
                    if (rc != 0 || toRead <= 0) break;

                    var count = (int)toRead;
                    fs.Write(buf, 0, count);
                    sha.AppendData(buf, 0, count);
                    total += count;
                    onBytesWritten?.Invoke(total);
                }
            }

            File.Move(partPath, destinationFilePath, overwrite: true);
            return (total, Convert.ToHexStringLower(sha.GetHashAndReset()));
        }
        catch
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            throw;
        }
        finally
        {
            AFCFileRefClose(afcConn, fileRef);
        }
    }

    private static void WalkAfcDirectory(
        IntPtr afcConn,
        string bundleId,
        string displayName,
        string deviceId,
        string currentPath,
        List<RemoteFileItem> results,
        int maxFiles,
        CancellationToken ct)
    {
        if (results.Count >= maxFiles) return;
        ct.ThrowIfCancellationRequested();

        if (AFCDirectoryOpen(afcConn, NullTermUtf8(currentPath), out var dir) != 0 || dir == IntPtr.Zero)
        {
            return;
        }

        var children = new List<string>();
        try
        {
            while (AFCDirectoryRead(afcConn, dir, out var namePtr) == 0 && namePtr != IntPtr.Zero)
            {
                var name = Marshal.PtrToStringUTF8(namePtr);
                if (!string.IsNullOrWhiteSpace(name) && name != "." && name != "..")
                {
                    children.Add(name);
                }
            }
        }
        finally
        {
            AFCDirectoryClose(afcConn, dir);
        }

        foreach (var name in children)
        {
            if (results.Count >= maxFiles) break;
            ct.ThrowIfCancellationRequested();

            var fullPath = currentPath.EndsWith('/') ? $"{currentPath}{name}" : $"{currentPath}/{name}";
            var info = ReadAfcInfo(afcConn, fullPath);
            if (info.IsDirectory)
            {
                // Skip internal hidden Chrome/browser metadata directories if empty or dot-prefixed
                if (!name.StartsWith('.'))
                {
                    WalkAfcDirectory(afcConn, bundleId, displayName, deviceId, fullPath, results, maxFiles, ct);
                }
            }
            else
            {
                var relAfterDocs = fullPath.StartsWith("/Documents/", StringComparison.Ordinal)
                    ? fullPath["/Documents/".Length..]
                    : fullPath.TrimStart('/');

                results.Add(new RemoteFileItem
                {
                    ItemId = $"afc:{bundleId}|{fullPath}",
                    DeviceId = deviceId,
                    Category = ClassifyCategory(name),
                    FileName = name,
                    RelativePath = $"{displayName}/{relAfterDocs}",
                    SourceApp = displayName,
                    MimeType = InferMime(name),
                    SizeBytes = info.SizeBytes,
                    CreatedUtc = info.ModifiedUtc,
                    ModifiedUtc = info.ModifiedUtc,
                    CompressionDisabled = true // Keep Files in exact original format!
                });
            }
        }
    }

    private static (bool IsDirectory, long SizeBytes, DateTimeOffset ModifiedUtc) ReadAfcInfo(IntPtr afcConn, string path)
    {
        if (AFCFileInfoOpen(afcConn, NullTermUtf8(path), out var dict) != 0 || dict == IntPtr.Zero)
        {
            return (false, 0, DateTimeOffset.UtcNow);
        }

        try
        {
            bool isDir = false;
            long size = 0;
            DateTimeOffset mtime = DateTimeOffset.UtcNow;

            while (AFCKeyValueRead(dict, out var kPtr, out var vPtr) == 0 && kPtr != IntPtr.Zero && vPtr != IntPtr.Zero)
            {
                var k = Marshal.PtrToStringUTF8(kPtr);
                var v = Marshal.PtrToStringUTF8(vPtr);
                if (k == "st_ifmt" && v == "S_IFDIR") isDir = true;
                else if (k == "st_size" && long.TryParse(v, out var s)) size = s;
                else if (k == "st_mtime" && long.TryParse(v, out var ns))
                {
                    try { mtime = DateTimeOffset.FromUnixTimeMilliseconds(ns / 1_000_000); } catch { }
                }
            }

            return (isDir, size, mtime);
        }
        finally
        {
            AFCKeyValueClose(dict);
        }
    }

    private static IntPtr OpenHouseArrestVendDocuments(IntPtr dev, string bundleId)
    {
        var hCf = GetModuleHandle(CoreFoundationDll);
        var kcb = GetProcAddress(hCf, "kCFTypeDictionaryKeyCallBacks");
        var vcb = GetProcAddress(hCf, "kCFTypeDictionaryValueCallBacks");

        var bid = CfStr(bundleId);
        var kCmd = CfStr("Command");
        var vCmd = CfStr("VendDocuments");
        var opts = CFDictionaryCreate(IntPtr.Zero, [kCmd], [vCmd], 1, kcb, vcb);
        try
        {
            var rc = AMDeviceCreateHouseArrestService(dev, bid, opts, out var afcConn);
            return rc == 0 ? afcConn : IntPtr.Zero;
        }
        finally
        {
            CFRelease(opts);
            CFRelease(kCmd);
            CFRelease(vCmd);
            CFRelease(bid);
        }
    }

    private static T? RunWithConnectedDevice<T>(Func<IntPtr, T> work)
    {
        var dev = FindConnectedDevice();
        if (dev == IntPtr.Zero) return default;

        if (AMDeviceConnect(dev) != 0) return default;
        try
        {
            if (AMDeviceIsPaired(dev) != 1 || AMDeviceValidatePairing(dev) != 0)
            {
                throw new IBridgeException(IBridgeErrorCode.IphoneNotTrusted);
            }
            if (AMDeviceStartSession(dev) != 0)
            {
                throw new IBridgeException(IBridgeErrorCode.IphoneNotTrusted, "Could not start Apple device session.");
            }
            try
            {
                return work(dev);
            }
            finally
            {
                AMDeviceStopSession(dev);
            }
        }
        finally
        {
            AMDeviceDisconnect(dev);
        }
    }

    private static IntPtr FindConnectedDevice()
    {
        IntPtr foundDev = IntPtr.Zero;
        NotifyCallback cb = (ref AMDeviceNotificationCallbackInfo info, IntPtr _) =>
        {
            if (info.msg == 1 && foundDev == IntPtr.Zero)
            {
                foundDev = info.dev;
            }
        };

        if (AMDeviceNotificationSubscribe(cb, 0, 0, IntPtr.Zero, out var notif) != 0 || notif == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        try
        {
            var mode = CfStr("kCFRunLoopDefaultMode");
            try
            {
                for (int i = 0; i < 15 && foundDev == IntPtr.Zero; i++)
                {
                    CFRunLoopRunInMode(mode, 0.15, false);
                }
            }
            finally
            {
                CFRelease(mode);
            }
            GC.KeepAlive(cb);
            return foundDev;
        }
        finally
        {
            AMDeviceNotificationUnsubscribe(notif);
        }
    }

    private static IntPtr CfStr(string value) =>
        CFStringCreateWithCString(IntPtr.Zero, NullTermUtf8(value), kCFStringEncodingUTF8);

    private static string CfToString(IntPtr cf)
    {
        if (cf == IntPtr.Zero) return string.Empty;
        var buf = new byte[1024];
        if (!CFStringGetCString(cf, buf, buf.Length, kCFStringEncodingUTF8)) return string.Empty;
        var zero = Array.IndexOf(buf, (byte)0);
        return Encoding.UTF8.GetString(buf, 0, zero >= 0 ? zero : buf.Length);
    }

    private static byte[] NullTermUtf8(string value)
    {
        var utf8 = Encoding.UTF8.GetBytes(value);
        var buf = new byte[utf8.Length + 1];
        utf8.CopyTo(buf, 0);
        return buf;
    }

    private static DataCategory ClassifyCategory(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => DataCategory.Pdfs,
        ".m4a" or ".mp3" or ".wav" or ".aac" or ".opus" or ".flac" => DataCategory.Audio,
        ".vcf" => DataCategory.Contacts,
        ".ics" => DataCategory.Calendars,
        _ => DataCategory.UserAccessibleAppFiles
    };

    private static string InferMime(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".pdf" => "application/pdf",
        ".doc" or ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        ".xls" or ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        ".ppt" or ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        ".zip" => "application/zip",
        ".txt" => "text/plain",
        ".jpg" or ".jpeg" => "image/jpeg",
        ".png" => "image/png",
        ".mp4" => "video/mp4",
        _ => "application/octet-stream"
    };
}
