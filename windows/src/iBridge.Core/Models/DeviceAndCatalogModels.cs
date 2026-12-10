namespace iBridge.Core.Models;

public sealed record DeviceCapabilities
{
    public bool SupportsWifiTransfer { get; init; }
    public bool SupportsUsbCompanionTunnel { get; init; }
    public bool SupportsAppleMobileBackup { get; init; }
    public bool PhotosAuthorized { get; init; }
    public bool ContactsAuthorized { get; init; }
    public bool CalendarsAuthorized { get; init; }
    public bool DocumentsPickerAvailable { get; init; } = true;
    public bool SupportsZstdControlCompression { get; init; } = true;
    public int MaxConcurrentStreams { get; init; } = 4;
}

public sealed record DiscoveredDevice
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public string ModelName { get; init; } = "iPhone";
    public string OsVersion { get; init; } = string.Empty;
    public ConnectionMode ConnectionMode { get; init; }
    public DeviceConnectionState ConnectionState { get; init; }
    public string? IpAddress { get; init; }
    public int? Port { get; init; }
    public string? UsbSerial { get; init; }
    public string? CertificateFingerprintPrefix { get; init; }
    public bool IsPaired { get; init; }
    public long? TotalStorageBytes { get; init; }
    public long? AvailableStorageBytes { get; init; }
    public DateTimeOffset LastSeenUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastSuccessfulConnectionUtc { get; init; }
    public DeviceCapabilities Capabilities { get; init; } = new();
}

public sealed record PairedDeviceRecord
{
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public string ModelName { get; init; } = "iPhone";
    public string OsVersion { get; init; } = string.Empty;
    public required string PeerSpkiSha256 { get; init; }
    public string? UsbSerial { get; init; }
    public DateTimeOffset PairedAtUtc { get; init; }
    public DateTimeOffset? LastConnectedUtc { get; init; }
    public bool IsTrusted { get; init; } = true;
}

public sealed record CategorySummary
{
    public required DataCategory Category { get; init; }
    public required string DisplayName { get; init; }
    public int ItemCount { get; init; }
    public long TotalSizeBytes { get; init; }
    public long EstimatedTransferBytes { get; init; }
    public required string SupportedTransferMethod { get; init; }
    public CategorySupportLevel SupportLevel { get; init; }
    public string? AvailabilityNote { get; init; }
    public string? RecommendedAlternative { get; init; }
}

public sealed record RemoteFileItem
{
    public required string ItemId { get; init; }
    public required string DeviceId { get; init; }
    public required DataCategory Category { get; init; }
    public required string FileName { get; init; }
    public string RelativePath { get; init; } = string.Empty;
    public string SourceApp { get; init; } = "iOS";
    public string MimeType { get; init; } = "application/octet-stream";
    public long SizeBytes { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public DateTimeOffset ModifiedUtc { get; init; }
    public string? Sha256 { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public double? DurationSeconds { get; init; }
    public bool IsScreenshot { get; init; }
    public bool IsScreenRecording { get; init; }
    public bool CompressionDisabled { get; init; }
}
