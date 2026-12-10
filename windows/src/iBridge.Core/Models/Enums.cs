namespace iBridge.Core.Models;

public enum ConnectionMode
{
    Unknown = 0,
    WirelessWifi = 1,
    WiredUsb = 2
}

public enum DeviceConnectionState
{
    Disconnected = 0,
    Discovered = 1,
    PairingRequired = 2,
    PairingInProgress = 3,
    Connecting = 4,
    Connected = 5,
    Reconnecting = 6,
    TrustRequired = 7,
    Error = 8
}

public enum DataCategory
{
    Photos = 1,
    Videos = 2,
    Screenshots = 3,
    ScreenRecordings = 4,
    WhatsAppMedia = 5,
    Documents = 6,
    Pdfs = 7,
    Audio = 8,
    Downloads = 9,
    Contacts = 10,
    Calendars = 11,
    UserAccessibleAppFiles = 12,
    SupportedBackupContents = 13
}

public enum CategorySupportLevel
{
    Supported = 1,
    PartiallySupported = 2,
    PermissionRequired = 3,
    UnavailableRestricted = 4
}

public enum CompressionMode
{
    Original = 0,
    Lossless = 1,
    Smart = 2
}

public enum TransferOutputPreference
{
    CompressedOnly = 0,
    OriginalOnly = 1,
    KeepBoth = 2
}

public enum SmartQualityPreset
{
    Original100 = 100,
    VeryHigh95 = 95,
    High90 = 90,
    Balanced85 = 85,
    MaximumRecommended80 = 80
}

public enum ImageOutputFormat
{
    PreserveOriginal = 0,
    Jpeg = 1,
    Png = 2,
    WebP = 3,
    Heic = 4
}

public enum VideoOutputCodec
{
    PreserveOriginal = 0,
    H264 = 1,
    Hevc = 2
}

public enum FolderOrganizationMode
{
    ByCategory = 0,
    ByDate = 1,
    ByOriginalFolder = 2,
    BySourceApp = 3,
    KeepOriginalStructure = 4
}

public enum DuplicatePolicy
{
    Skip = 0,
    KeepBoth = 1,
    ReplaceAfterConfirmation = 2,
    RenameAutomatically = 3
}

public enum TransferStatus
{
    Queued = 0,
    Transferring = 1,
    Paused = 2,
    Verifying = 3,
    Compressing = 4,
    Completed = 5,
    Failed = 6,
    Cancelled = 7
}

public enum BackupKind
{
    IBridgeFileBackup = 0,
    AppleDeviceBackup = 1,
    ExportedAppData = 2
}
