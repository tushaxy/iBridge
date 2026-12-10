namespace iBridge.Core.Errors;

public enum IBridgeErrorCode
{
    Unknown = 0,
    DeviceNotDetected = 1001,
    IphoneNotTrusted = 1002,
    LocalNetworkPermissionMissing = 1003,
    IncorrectPairing = 1004,
    PairingExpired = 1005,
    PairingLockedOut = 1006,
    ConnectionTimeout = 1007,
    UnauthorizedDevice = 1008,
    InsufficientDestinationStorage = 2001,
    FileAccessDenied = 2002,
    UnsupportedFileType = 2003,
    PathTraversalRejected = 2004,
    CompressionFailure = 3001,
    TransferInterrupted = 4001,
    IntegrityVerificationFailed = 4002,
    DuplicateFile = 4003,
    UnsupportedBackupFormat = 5001,
    EncryptedBackupRequiresPassphrase = 5002,
    AppleDriverUnavailable = 5003
}

public sealed record IBridgeError(
    IBridgeErrorCode Code,
    string WhatHappened,
    string WhyItMightHaveHappened,
    string RecommendedAction)
{
    public static IBridgeError Create(IBridgeErrorCode code, string? detail = null)
    {
        var suffix = string.IsNullOrWhiteSpace(detail) ? string.Empty : $" ({detail})";
        return code switch
        {
            IBridgeErrorCode.DeviceNotDetected => new(
                code,
                $"No iPhone was detected{suffix}.",
                "The iPhone companion app may not be open on the same Wi-Fi network, or the USB cable/driver is disconnected.",
                "Ensure both devices are on the same local Wi-Fi network with iBridge Companion open, or connect via USB and unlock the iPhone."),
            IBridgeErrorCode.IphoneNotTrusted => new(
                code,
                $"The connected iPhone has not trusted this Windows computer{suffix}.",
                "iOS blocks USB and backup communication until the user taps 'Trust' on the iPhone prompt.",
                "Unlock your iPhone, tap 'Trust' when prompted, enter your device passcode, and retry."),
            IBridgeErrorCode.LocalNetworkPermissionMissing => new(
                code,
                $"Local network permission is disabled on the iPhone{suffix}.",
                "iOS requires explicit Local Network permission for Bonjour discovery and local Wi-Fi sockets.",
                "Open iPhone Settings > Privacy & Security > Local Network and enable iBridge Companion."),
            IBridgeErrorCode.IncorrectPairing => new(
                code,
                $"The 6-digit pairing PIN did not match{suffix}.",
                "The PIN may have been mistyped or belongs to an older pairing prompt.",
                "Verify the active 6-digit code shown on your iPhone and re-enter it."),
            IBridgeErrorCode.PairingExpired => new(
                code,
                $"The pairing session expired{suffix}.",
                "Pairing codes expire after 120 seconds for security.",
                "Start a new pairing request to generate a fresh 6-digit code."),
            IBridgeErrorCode.PairingLockedOut => new(
                code,
                $"Too many failed pairing attempts{suffix}.",
                "Pairing was temporarily locked to prevent brute-force attempts.",
                "Wait 60 seconds and initiate a fresh pairing session on the iPhone."),
            IBridgeErrorCode.ConnectionTimeout => new(
                code,
                $"The connection to the iPhone timed out{suffix}.",
                "Wi-Fi signal may be weak, the iPhone may have gone to sleep, or Windows Firewall blocked the port.",
                "Keep the iPhone awake on the same Wi-Fi subnet and allow iBridge through Private Network firewall rules."),
            IBridgeErrorCode.UnauthorizedDevice => new(
                code,
                $"Device authentication failed{suffix}.",
                "The peer certificate fingerprint is not paired or the session token expired.",
                "Re-pair the device using the 6-digit PIN flow."),
            IBridgeErrorCode.InsufficientDestinationStorage => new(
                code,
                $"Not enough free disk space on the Windows destination drive{suffix}.",
                "The selected files exceed available space plus required temporary '.part' buffer space.",
                "Free disk space, choose another destination folder, or select fewer items."),
            IBridgeErrorCode.FileAccessDenied => new(
                code,
                $"Permission to read or write a file was denied{suffix}.",
                "iOS photo/file permission was revoked, or the Windows folder is read-only/locked.",
                "Grant permission in iOS Settings or choose a writable destination directory in Windows."),
            IBridgeErrorCode.UnsupportedFileType => new(
                code,
                $"This file format is not supported by the selected processor{suffix}.",
                "The selected codec or container is incompatible with this file type.",
                "Switch to Original Quality mode to transfer the exact unmodified file."),
            IBridgeErrorCode.PathTraversalRejected => new(
                code,
                $"A file or archive entry contained an unsafe path{suffix}.",
                "The path attempted to escape the destination root using '..' or rooted segments.",
                "The transfer/extraction was blocked safely. Inspect the source bundle before retrying."),
            IBridgeErrorCode.CompressionFailure => new(
                code,
                $"Compression failed while encoding a copy{suffix}.",
                "The source media may be corrupted or an encoder component is unavailable.",
                "The original file remains intact. Retry using Original Quality mode."),
            IBridgeErrorCode.TransferInterrupted => new(
                code,
                $"The file transfer was interrupted{suffix}.",
                "The Wi-Fi or USB connection dropped before all chunks completed.",
                "Reconnect the device and click Resume to continue from the last verified chunk."),
            IBridgeErrorCode.IntegrityVerificationFailed => new(
                code,
                $"SHA-256 integrity verification failed{suffix}.",
                "Data was corrupted in transit or modified on disk before completion.",
                "The incomplete '.part' file was not promoted. Retry the transfer."),
            IBridgeErrorCode.DuplicateFile => new(
                code,
                $"A matching file already exists at the destination{suffix}.",
                "A file with the same name or SHA-256 hash is already present.",
                "Adjust the duplicate policy (Skip, Keep Both, Rename, or Replace) and continue."),
            IBridgeErrorCode.UnsupportedBackupFormat => new(
                code,
                $"Unsupported backup structure or version{suffix}.",
                "The selected directory does not match a recognized iBridge or Apple device backup layout.",
                "Choose a valid iBridge backup folder or standard Apple MobileSync Backup folder."),
            IBridgeErrorCode.EncryptedBackupRequiresPassphrase => new(
                code,
                $"This Apple device backup is encrypted{suffix}.",
                "iBridge respects Apple backup encryption and never attempts to bypass it.",
                "Use Apple Devices / iTunes to manage encrypted backups, or inspect an unencrypted backup."),
            IBridgeErrorCode.AppleDriverUnavailable => new(
                code,
                $"Apple Mobile Device Service is unavailable{suffix}.",
                "Apple USB drivers (MobileDevice.dll / usbmuxd) are not installed or the service is stopped.",
                "Install Apple Devices or iTunes for Windows and ensure Apple Mobile Device Service is running."),
            _ => new(
                code,
                $"An unexpected error occurred{suffix}.",
                "An unhandled condition occurred in the pipeline.",
                "Check the transfer log and retry the operation.")
        };
    }
}

public sealed class IBridgeException : Exception
{
    public IBridgeError Error { get; }

    public IBridgeException(IBridgeError error, Exception? innerException = null)
        : base(error.WhatHappened, innerException)
    {
        Error = error;
    }

    public IBridgeException(IBridgeErrorCode code, string? detail = null, Exception? innerException = null)
        : this(IBridgeError.Create(code, detail), innerException)
    {
    }
}
