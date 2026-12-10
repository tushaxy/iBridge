using iBridge.Core.Models;
using Microsoft.Data.Sqlite;

namespace iBridge.Data.Repositories;

public sealed class DeviceRepository
{
    private readonly IBridgeDatabase _db;

    public DeviceRepository(IBridgeDatabase db)
    {
        _db = db;
    }

    public void UpsertDiscoveredDevice(DiscoveredDevice device)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Devices (
                DeviceId, DeviceName, ModelName, OsVersion, LastConnectionMode,
                LastIpAddress, LastPort, UsbSerial, TotalStorageBytes, AvailableStorageBytes,
                LastSeenUtc, LastSuccessfulConnectionUtc
            ) VALUES (
                $id, $name, $model, $os, $mode,
                $ip, $port, $serial, $total, $avail,
                $seen, $lastConn
            )
            ON CONFLICT(DeviceId) DO UPDATE SET
                DeviceName = excluded.DeviceName,
                ModelName = excluded.ModelName,
                OsVersion = excluded.OsVersion,
                LastConnectionMode = excluded.LastConnectionMode,
                LastIpAddress = COALESCE(excluded.LastIpAddress, Devices.LastIpAddress),
                LastPort = COALESCE(excluded.LastPort, Devices.LastPort),
                UsbSerial = COALESCE(excluded.UsbSerial, Devices.UsbSerial),
                TotalStorageBytes = COALESCE(excluded.TotalStorageBytes, Devices.TotalStorageBytes),
                AvailableStorageBytes = COALESCE(excluded.AvailableStorageBytes, Devices.AvailableStorageBytes),
                LastSeenUtc = excluded.LastSeenUtc,
                LastSuccessfulConnectionUtc = COALESCE(excluded.LastSuccessfulConnectionUtc, Devices.LastSuccessfulConnectionUtc);
            """;
        cmd.Parameters.AddWithValue("$id", device.DeviceId);
        cmd.Parameters.AddWithValue("$name", device.DeviceName);
        cmd.Parameters.AddWithValue("$model", device.ModelName);
        cmd.Parameters.AddWithValue("$os", device.OsVersion);
        cmd.Parameters.AddWithValue("$mode", (int)device.ConnectionMode);
        cmd.Parameters.AddWithValue("$ip", (object?)device.IpAddress ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$port", (object?)device.Port ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$serial", (object?)device.UsbSerial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$total", (object?)device.TotalStorageBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$avail", (object?)device.AvailableStorageBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$seen", device.LastSeenUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$lastConn", (object?)device.LastSuccessfulConnectionUtc?.ToString("O") ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void SavePairedDevice(PairedDeviceRecord record, string? protectedSessionKeyBase64 = null)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO PairedDevices (
                DeviceId, DeviceName, ModelName, OsVersion, PeerSpkiSha256,
                UsbSerial, ProtectedSessionKeyBase64, PairedAtUtc, LastConnectedUtc, IsTrusted
            ) VALUES (
                $id, $name, $model, $os, $fp,
                $serial, $key, $paired, $lastConn, $trusted
            )
            ON CONFLICT(DeviceId) DO UPDATE SET
                DeviceName = excluded.DeviceName,
                ModelName = excluded.ModelName,
                OsVersion = excluded.OsVersion,
                PeerSpkiSha256 = excluded.PeerSpkiSha256,
                UsbSerial = COALESCE(excluded.UsbSerial, PairedDevices.UsbSerial),
                ProtectedSessionKeyBase64 = COALESCE(excluded.ProtectedSessionKeyBase64, PairedDevices.ProtectedSessionKeyBase64),
                LastConnectedUtc = COALESCE(excluded.LastConnectedUtc, PairedDevices.LastConnectedUtc),
                IsTrusted = excluded.IsTrusted;
            """;
        cmd.Parameters.AddWithValue("$id", record.DeviceId);
        cmd.Parameters.AddWithValue("$name", record.DeviceName);
        cmd.Parameters.AddWithValue("$model", record.ModelName);
        cmd.Parameters.AddWithValue("$os", record.OsVersion);
        cmd.Parameters.AddWithValue("$fp", record.PeerSpkiSha256);
        cmd.Parameters.AddWithValue("$serial", (object?)record.UsbSerial ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$key", (object?)protectedSessionKeyBase64 ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$paired", record.PairedAtUtc.ToString("O"));
        cmd.Parameters.AddWithValue("$lastConn", (object?)record.LastConnectedUtc?.ToString("O") ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$trusted", record.IsTrusted ? 1 : 0);
        cmd.ExecuteNonQuery();
    }

    public PairedDeviceRecord? GetPairedDevice(string deviceId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DeviceId, DeviceName, ModelName, OsVersion, PeerSpkiSha256, UsbSerial, PairedAtUtc, LastConnectedUtc, IsTrusted
            FROM PairedDevices WHERE DeviceId = $id;
            """;
        cmd.Parameters.AddWithValue("$id", deviceId);
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? ReadPaired(reader) : null;
    }

    public IReadOnlyList<PairedDeviceRecord> GetAllPairedDevices()
    {
        var results = new List<PairedDeviceRecord>();
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DeviceId, DeviceName, ModelName, OsVersion, PeerSpkiSha256, UsbSerial, PairedAtUtc, LastConnectedUtc, IsTrusted
            FROM PairedDevices ORDER BY PairedAtUtc DESC;
            """;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            results.Add(ReadPaired(reader));
        }
        return results;
    }

    public bool RemovePairedDevice(string deviceId)
    {
        using var conn = _db.OpenConnection();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM PairedDevices WHERE DeviceId = $id;";
        cmd.Parameters.AddWithValue("$id", deviceId);
        return cmd.ExecuteNonQuery() > 0;
    }

    private static PairedDeviceRecord ReadPaired(SqliteDataReader r) => new()
    {
        DeviceId = r.GetString(0),
        DeviceName = r.GetString(1),
        ModelName = r.GetString(2),
        OsVersion = r.GetString(3),
        PeerSpkiSha256 = r.GetString(4),
        UsbSerial = r.IsDBNull(5) ? null : r.GetString(5),
        PairedAtUtc = DateTimeOffset.Parse(r.GetString(6)),
        LastConnectedUtc = r.IsDBNull(7) ? null : DateTimeOffset.Parse(r.GetString(7)),
        IsTrusted = r.GetInt32(8) != 0
    };
}
