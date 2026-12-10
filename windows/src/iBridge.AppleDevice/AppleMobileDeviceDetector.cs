using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.ServiceProcess;
using System.Text;
using System.Xml.Linq;
using iBridge.Core.Errors;
using iBridge.Core.Models;

namespace iBridge.AppleDevice;

public sealed record UsbMuxDeviceInfo(
    int DeviceMuxId,
    string SerialNumber,
    string ConnectionType,
    int ProductId);

public sealed record AppleDriverDiagnostics(
    bool IsAppleMobileDeviceServiceInstalled,
    bool IsAppleMobileDeviceServiceRunning,
    bool IsUsbmuxdReachable,
    string DiagnosticSummary);

public static class AppleMobileDeviceDetector
{
    public const string UsbmuxdHost = "127.0.0.1";
    public const int UsbmuxdPort = 27015;

    public static AppleDriverDiagnostics CheckServiceStatus()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new AppleDriverDiagnostics(false, false, false, "Apple Mobile Device Service check applies to Windows hosts.");
        }

        bool installed = false;
        bool running = false;

        try
        {
            using var sc = new ServiceController("Apple Mobile Device Service");
            _ = sc.Status;
            installed = true;
            running = sc.Status == ServiceControllerStatus.Running;
        }
        catch
        {
            installed = false;
            running = false;
        }

        bool muxReachable = false;
        if (running)
        {
            try
            {
                using var tcp = new TcpClient();
                var connectTask = tcp.ConnectAsync(UsbmuxdHost, UsbmuxdPort);
                if (connectTask.Wait(TimeSpan.FromMilliseconds(500)) && tcp.Connected)
                {
                    muxReachable = true;
                }
            }
            catch
            {
                muxReachable = false;
            }
        }

        var summary = (installed, running, muxReachable) switch
        {
            (false, _, _) => "Apple Mobile Device Service is not installed. Install Apple Devices or iTunes for Windows to enable USB iPhone connectivity.",
            (true, false, _) => "Apple Mobile Device Service is installed but stopped. Start the service to detect USB-connected iPhones.",
            (true, true, false) => "Apple Mobile Device Service is running, but usbmuxd port 27015 did not respond.",
            (true, true, true) => "Apple Mobile Device Service and usbmuxd (127.0.0.1:27015) are active and ready for USB iPhone detection."
        };

        return new AppleDriverDiagnostics(installed, running, muxReachable, summary);
    }

    public static async Task<IReadOnlyList<UsbMuxDeviceInfo>> ListUsbDevicesAsync(CancellationToken ct = default)
    {
        using var tcp = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));
            await tcp.ConnectAsync(IPAddress.Loopback, UsbmuxdPort, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return [];
        }

        await using var stream = tcp.GetStream();
        const string plist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
                <key>BundleID</key><string>com.ibridge.windows</string>
                <key>ClientVersionString</key><string>iBridge-1.0</string>
                <key>MessageType</key><string>ListDevices</string>
                <key>ProgName</key><string>iBridge</string>
                <key>kLibUSBMuxVersion</key><integer>3</integer>
            </dict>
            </plist>
            """;

        await WriteUsbmuxPlistPacketAsync(stream, tag: 1, plist, ct).ConfigureAwait(false);
        var responseXml = await ReadUsbmuxPlistPacketAsync(stream, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(responseXml))
        {
            return [];
        }

        return ParseDeviceListPlist(responseXml);
    }

    public static async Task<TcpClient> ConnectUsbCompanionPortAsync(
        int deviceMuxId,
        int iPhonePort,
        CancellationToken ct = default)
    {
        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, UsbmuxdPort, ct).ConfigureAwait(false);
            var stream = tcp.GetStream();

            var networkByteOrderPort = (ushort)IPAddress.HostToNetworkOrder((short)(ushort)iPhonePort);
            var plist = $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
                <plist version="1.0">
                <dict>
                    <key>BundleID</key><string>com.ibridge.windows</string>
                    <key>ClientVersionString</key><string>iBridge-1.0</string>
                    <key>DeviceID</key><integer>{deviceMuxId}</integer>
                    <key>MessageType</key><string>Connect</string>
                    <key>PortNumber</key><integer>{networkByteOrderPort}</integer>
                    <key>ProgName</key><string>iBridge</string>
                    <key>kLibUSBMuxVersion</key><integer>3</integer>
                </dict>
                </plist>
                """;

            await WriteUsbmuxPlistPacketAsync(stream, tag: 2, plist, ct).ConfigureAwait(false);
            var responseXml = await ReadUsbmuxPlistPacketAsync(stream, ct).ConfigureAwait(false);
            if (!TryReadUsbmuxResultNumber(responseXml, out var resultCode) || resultCode != 0)
            {
                throw new IBridgeException(
                    IBridgeErrorCode.DeviceNotDetected,
                    $"usbmuxd Connect failed with code {resultCode}");
            }

            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public static IReadOnlyList<UsbMuxDeviceInfo> ParseDeviceListPlist(string plistXml)
    {
        var results = new List<UsbMuxDeviceInfo>();
        var doc = XDocument.Parse(plistXml);
        var rootDict = doc.Root?.Element("dict");
        if (rootDict is null) return results;

        var deviceListArray = FindDictValue(rootDict, "DeviceList");
        if (deviceListArray is null) return results;

        foreach (var entryDict in deviceListArray.Elements("dict"))
        {
            var props = FindDictValue(entryDict, "Properties");
            if (props is null) continue;

            var idStr = FindDictValue(props, "DeviceID")?.Value;
            var serial = FindDictValue(props, "SerialNumber")?.Value ?? string.Empty;
            var connType = FindDictValue(props, "ConnectionType")?.Value ?? "USB";
            var prodStr = FindDictValue(props, "ProductID")?.Value;

            if (int.TryParse(idStr, out var devId) &&
                connType.Equals("USB", StringComparison.OrdinalIgnoreCase))
            {
                _ = int.TryParse(prodStr, out var prodId);
                results.Add(new UsbMuxDeviceInfo(devId, serial, connType, prodId));
            }
        }

        return results;
    }

    private static bool TryReadUsbmuxResultNumber(string? plistXml, out int resultCode)
    {
        resultCode = -1;
        if (string.IsNullOrWhiteSpace(plistXml)) return false;
        var doc = XDocument.Parse(plistXml);
        var dict = doc.Root?.Element("dict");
        if (dict is null) return false;
        var val = FindDictValue(dict, "Number")?.Value;
        return int.TryParse(val, out resultCode);
    }

    internal static XElement? FindDictValue(XElement dict, string key)
    {
        var children = dict.Elements().ToList();
        for (var i = 0; i < children.Count - 1; i++)
        {
            if (children[i].Name == "key" && children[i].Value == key)
            {
                return children[i + 1];
            }
        }
        return null;
    }

    private static async Task WriteUsbmuxPlistPacketAsync(Stream stream, uint tag, string plistXml, CancellationToken ct)
    {
        var xmlBytes = Encoding.UTF8.GetBytes(plistXml);
        var totalLen = (uint)(16 + xmlBytes.Length);
        var header = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(0, 4), totalLen);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), 1); // version = 1
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), 8); // message = plist (8)
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), tag);

        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(xmlBytes, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string?> ReadUsbmuxPlistPacketAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[16];
        var read = 0;
        while (read < 16)
        {
            var n = await stream.ReadAsync(header.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) return null;
            read += n;
        }

        var totalLen = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4));
        if (totalLen < 16 || totalLen > 4 * 1024 * 1024) return null;

        var payloadLen = (int)(totalLen - 16);
        var payload = new byte[payloadLen];
        var bodyRead = 0;
        while (bodyRead < payloadLen)
        {
            var n = await stream.ReadAsync(payload.AsMemory(bodyRead), ct).ConfigureAwait(false);
            if (n == 0) break;
            bodyRead += n;
        }

        return Encoding.UTF8.GetString(payload, 0, bodyRead);
    }
}
