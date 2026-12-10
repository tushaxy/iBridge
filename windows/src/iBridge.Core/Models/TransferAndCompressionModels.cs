namespace iBridge.Core.Models;

public sealed record CompressionOptions
{
    public CompressionMode Mode { get; init; } = CompressionMode.Original;
    public int ImageQuality { get; init; } = 90;
    public ImageOutputFormat ImageFormat { get; init; } = ImageOutputFormat.PreserveOriginal;
    public VideoOutputCodec VideoCodec { get; init; } = VideoOutputCodec.PreserveOriginal;
    public int? MaxVideoHeight { get; init; }
    public bool PreserveExifMetadata { get; init; } = true;
    public bool PreserveOrientation { get; init; } = true;
    public bool PreserveTimestamps { get; init; } = true;
    public bool KeepOriginalCopyAlongsideOptimized { get; init; } = false;
    public bool CompressDocumentsLosslessly { get; init; } = false;
    public bool AllowLossyAudioConversion { get; init; } = false;
}

public sealed record CompressionEstimate
{
    public required long OriginalSizeBytes { get; init; }
    public required long EstimatedCompressedSizeBytes { get; init; }
    public long EstimatedSavingsBytes => Math.Max(0, OriginalSizeBytes - EstimatedCompressedSizeBytes);
    public double EstimatedSavingsPercent => OriginalSizeBytes > 0
        ? Math.Round(EstimatedSavingsBytes * 100.0 / OriginalSizeBytes, 1)
        : 0.0;
    public required int QualitySetting { get; init; }
    public required string TargetFormatLabel { get; init; }
    public bool IsSampleMeasured { get; init; }
    public string? Explanation { get; init; }
}

public sealed record CompressionResult
{
    public required string SourcePath { get; init; }
    public required string OutputPath { get; init; }
    public required CompressionMode AppliedMode { get; init; }
    public required long OriginalSizeBytes { get; init; }
    public required long OutputSizeBytes { get; init; }
    public long ActualSavingsBytes => OriginalSizeBytes - OutputSizeBytes;
    public required string SourceSha256 { get; init; }
    public required string OutputSha256 { get; init; }
    public required string OutputFormat { get; init; }
    public bool WasReencoded { get; init; }
    public bool KeptOriginalDueToNoGain { get; init; }
    public string? Notes { get; init; }
}

public sealed record TransferSettings
{
    public string DestinationRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        "iBridge");
    public FolderOrganizationMode OrganizationMode { get; init; } = FolderOrganizationMode.ByCategory;
    public DuplicatePolicy DuplicatePolicy { get; init; } = DuplicatePolicy.Skip;
    public int MaxConcurrentTransfers { get; init; } = 3;
    public int ChunkSizeBytes { get; init; } = 1024 * 1024;
    public int MaxRetryCount { get; init; } = 3;
    public CompressionOptions Compression { get; init; } = new();
}

public sealed record TransferManifest
{
    public required string TransferId { get; init; }
    public required string DeviceId { get; init; }
    public string? ItemId { get; init; }
    public DataCategory Category { get; init; }
    public required string FileName { get; init; }
    public string RelativeSourcePath { get; init; } = string.Empty;
    public long OriginalSize { get; init; }
    public long TransferredSize { get; init; }
    public long? CompressedSize { get; init; }
    public CompressionMode CompressionMode { get; init; }
    public int? QualitySetting { get; init; }
    public string Sha256 { get; init; } = string.Empty;
    public string? OptimizedSha256 { get; init; }
    public int ChunkSize { get; init; } = 1024 * 1024;
    public List<int> VerifiedChunkIndices { get; init; } = [];
    public TransferStatus Status { get; init; } = TransferStatus.Queued;
    public string? DestinationPath { get; init; }
    public string? OptimizedDestinationPath { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedUtc { get; init; }
}

public sealed record BackupRecord
{
    public required string BackupId { get; init; }
    public required string DeviceId { get; init; }
    public required string DeviceName { get; init; }
    public required BackupKind Kind { get; init; }
    public required string DestinationPath { get; init; }
    public long TotalSizeBytes { get; init; }
    public int FileCount { get; init; }
    public bool IsEncrypted { get; init; }
    public bool IntegrityVerified { get; init; }
    public string? ManifestSha256 { get; init; }
    public DateTimeOffset CreatedUtc { get; init; }
    public string? Notes { get; init; }
}
