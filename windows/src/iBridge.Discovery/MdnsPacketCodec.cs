using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace iBridge.Discovery;

public enum DnsRecordType : ushort
{
    A = 1,
    PTR = 12,
    TXT = 16,
    AAAA = 28,
    SRV = 33,
    ANY = 255
}

public sealed record MdnsServiceRecord(
    string ServiceInstanceName,
    string HostName,
    ushort Port,
    IPAddress? Address,
    IReadOnlyDictionary<string, string> TxtProperties,
    TimeSpan Ttl);

public static class MdnsPacketCodec
{
    public const string IBridgeServiceType = "_ibridge._tcp.local";

    public static byte[] BuildPtrQuery(string serviceName = IBridgeServiceType)
    {
        using var ms = new MemoryStream();
        Span<byte> hdr = stackalloc byte[12];
        hdr.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(hdr[4..6], 1); // QDCOUNT = 1
        ms.Write(hdr);

        WriteDnsName(ms, serviceName);
        Span<byte> qMeta = stackalloc byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(qMeta[0..2], (ushort)DnsRecordType.PTR);
        BinaryPrimitives.WriteUInt16BigEndian(qMeta[2..4], 1); // IN class
        ms.Write(qMeta);
        return ms.ToArray();
    }

    public static byte[] BuildServiceAnnouncement(
        string instanceName,
        string hostName,
        ushort port,
        IPAddress ipAddress,
        IReadOnlyDictionary<string, string> txtProperties,
        uint ttlSeconds = 120)
    {
        using var ms = new MemoryStream();
        Span<byte> hdr = stackalloc byte[12];
        hdr.Clear();
        BinaryPrimitives.WriteUInt16BigEndian(hdr[2..4], 0x8400); // Standard query response, authoritative
        BinaryPrimitives.WriteUInt16BigEndian(hdr[6..8], 4); // ANCOUNT = 4 (PTR, SRV, TXT, A/AAAA)
        ms.Write(hdr);

        var fullInstance = instanceName.EndsWith(IBridgeServiceType, StringComparison.OrdinalIgnoreCase)
            ? instanceName
            : $"{instanceName}.{IBridgeServiceType}";

        // 1. PTR
        WriteRecordHeader(ms, IBridgeServiceType, DnsRecordType.PTR, ttlSeconds, out var lenPos);
        var start = ms.Position;
        WriteDnsName(ms, fullInstance);
        PatchLength(ms, lenPos, (ushort)(ms.Position - start));

        // 2. SRV
        WriteRecordHeader(ms, fullInstance, DnsRecordType.SRV, ttlSeconds, out lenPos);
        start = ms.Position;
        Span<byte> srvPrefix = stackalloc byte[6];
        BinaryPrimitives.WriteUInt16BigEndian(srvPrefix[0..2], 0); // priority
        BinaryPrimitives.WriteUInt16BigEndian(srvPrefix[2..4], 0); // weight
        BinaryPrimitives.WriteUInt16BigEndian(srvPrefix[4..6], port);
        ms.Write(srvPrefix);
        WriteDnsName(ms, hostName);
        PatchLength(ms, lenPos, (ushort)(ms.Position - start));

        // 3. TXT
        WriteRecordHeader(ms, fullInstance, DnsRecordType.TXT, ttlSeconds, out lenPos);
        start = ms.Position;
        if (txtProperties.Count == 0)
        {
            ms.WriteByte(0);
        }
        else
        {
            foreach (var kv in txtProperties)
            {
                var entry = Encoding.UTF8.GetBytes($"{kv.Key}={kv.Value}");
                if (entry.Length > 255) continue;
                ms.WriteByte((byte)entry.Length);
                ms.Write(entry);
            }
        }
        PatchLength(ms, lenPos, (ushort)(ms.Position - start));

        // 4. A or AAAA
        var recType = ipAddress.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6
            ? DnsRecordType.AAAA
            : DnsRecordType.A;
        var addrBytes = ipAddress.GetAddressBytes();
        WriteRecordHeader(ms, hostName, recType, ttlSeconds, out lenPos);
        ms.Write(addrBytes);
        PatchLength(ms, lenPos, (ushort)addrBytes.Length);

        return ms.ToArray();
    }

    public static MdnsServiceRecord? TryParseAnnouncement(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < 12) return null;

        var qdCount = BinaryPrimitives.ReadUInt16BigEndian(packet[4..6]);
        var anCount = BinaryPrimitives.ReadUInt16BigEndian(packet[6..8]);
        var nsCount = BinaryPrimitives.ReadUInt16BigEndian(packet[8..10]);
        var arCount = BinaryPrimitives.ReadUInt16BigEndian(packet[10..12]);

        var offset = 12;
        for (var i = 0; i < qdCount; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out _)) return null;
            if (offset + 4 > packet.Length) return null;
            offset += 4;
        }

        string? instanceName = null;
        string? hostName = null;
        ushort port = 0;
        var ttl = TimeSpan.FromSeconds(120);
        var txt = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var addresses = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);

        var totalRecords = anCount + nsCount + arCount;
        for (var i = 0; i < totalRecords; i++)
        {
            if (!TryReadDnsName(packet, ref offset, out var name)) break;
            if (offset + 10 > packet.Length) break;

            var type = (DnsRecordType)BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            offset += 2;
            offset += 2; // class
            var recTtl = BinaryPrimitives.ReadUInt32BigEndian(packet.Slice(offset, 4));
            offset += 4;
            var rdLen = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(offset, 2));
            offset += 2;

            if (offset + rdLen > packet.Length) break;
            var rdataStart = offset;

            switch (type)
            {
                case DnsRecordType.PTR when name.Equals(IBridgeServiceType, StringComparison.OrdinalIgnoreCase):
                    var ptrOff = rdataStart;
                    if (TryReadDnsName(packet, ref ptrOff, out var ptrTarget))
                    {
                        instanceName = ptrTarget;
                        ttl = TimeSpan.FromSeconds(recTtl);
                    }
                    break;

                case DnsRecordType.SRV:
                    if (rdLen >= 6)
                    {
                        port = BinaryPrimitives.ReadUInt16BigEndian(packet.Slice(rdataStart + 4, 2));
                        var srvHostOff = rdataStart + 6;
                        if (TryReadDnsName(packet, ref srvHostOff, out var targetHost))
                        {
                            hostName = targetHost;
                            instanceName ??= name;
                            ttl = TimeSpan.FromSeconds(recTtl);
                        }
                    }
                    break;

                case DnsRecordType.TXT:
                    var p = rdataStart;
                    var end = rdataStart + rdLen;
                    while (p < end)
                    {
                        var len = packet[p++];
                        if (p + len > end) break;
                        var entry = Encoding.UTF8.GetString(packet.Slice(p, len));
                        p += len;
                        var eq = entry.IndexOf('=');
                        if (eq > 0)
                        {
                            txt[entry[..eq]] = entry[(eq + 1)..];
                        }
                    }
                    break;

                case DnsRecordType.A when rdLen == 4:
                    addresses[name] = new IPAddress(packet.Slice(rdataStart, 4));
                    break;

                case DnsRecordType.AAAA when rdLen == 16:
                    addresses[name] = new IPAddress(packet.Slice(rdataStart, 16));
                    break;
            }

            offset = rdataStart + rdLen;
        }

        if (string.IsNullOrWhiteSpace(instanceName) || port == 0)
        {
            return null;
        }

        IPAddress? resolvedIp = null;
        if (!string.IsNullOrWhiteSpace(hostName) && addresses.TryGetValue(hostName, out var ip))
        {
            resolvedIp = ip;
        }
        else if (addresses.Count > 0)
        {
            resolvedIp = addresses.Values.First();
        }

        return new MdnsServiceRecord(
            instanceName,
            hostName ?? string.Empty,
            port,
            resolvedIp,
            txt,
            ttl);
    }

    private static void WriteRecordHeader(MemoryStream ms, string name, DnsRecordType type, uint ttl, out long lenPos)
    {
        WriteDnsName(ms, name);
        Span<byte> meta = stackalloc byte[10];
        BinaryPrimitives.WriteUInt16BigEndian(meta[0..2], (ushort)type);
        BinaryPrimitives.WriteUInt16BigEndian(meta[2..4], 0x8001); // Cache-flush + IN
        BinaryPrimitives.WriteUInt32BigEndian(meta[4..8], ttl);
        BinaryPrimitives.WriteUInt16BigEndian(meta[8..10], 0);
        ms.Write(meta);
        lenPos = ms.Position - 2;
    }

    private static void PatchLength(MemoryStream ms, long lenPos, ushort len)
    {
        var saved = ms.Position;
        ms.Position = lenPos;
        Span<byte> buf = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buf, len);
        ms.Write(buf);
        ms.Position = saved;
    }

    private static void WriteDnsName(Stream ms, string name)
    {
        var labels = name.TrimEnd('.').Split('.', StringSplitOptions.RemoveEmptyEntries);
        foreach (var label in labels)
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            if (bytes.Length > 63) throw new ArgumentException($"DNS label exceeds 63 bytes: {label}");
            ms.WriteByte((byte)bytes.Length);
            ms.Write(bytes);
        }
        ms.WriteByte(0);
    }

    private static bool TryReadDnsName(ReadOnlySpan<byte> packet, ref int offset, out string name)
    {
        var parts = new List<string>();
        var current = offset;
        var jumped = false;
        var jumps = 0;

        while (current < packet.Length)
        {
            var len = packet[current];
            if (len == 0)
            {
                if (!jumped) offset = current + 1;
                name = string.Join('.', parts);
                return true;
            }

            if ((len & 0xC0) == 0xC0)
            {
                if (current + 1 >= packet.Length)
                {
                    name = string.Empty;
                    return false;
                }
                if (!jumped) offset = current + 2;
                var ptr = ((len & 0x3F) << 8) | packet[current + 1];
                if (ptr >= packet.Length || ++jumps > 16)
                {
                    name = string.Empty;
                    return false;
                }
                current = ptr;
                jumped = true;
                continue;
            }

            current++;
            if (current + len > packet.Length)
            {
                name = string.Empty;
                return false;
            }
            parts.Add(Encoding.UTF8.GetString(packet.Slice(current, len)));
            current += len;
        }

        name = string.Empty;
        return false;
    }
}
