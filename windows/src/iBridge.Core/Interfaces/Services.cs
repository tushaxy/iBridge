using iBridge.Core.Models;

namespace iBridge.Core.Interfaces;

public interface IDeviceDiscoveryService
{
    event EventHandler<IReadOnlyList<DiscoveredDevice>>? DevicesChanged;
    Task StartAsync(CancellationToken cancellationToken = default);
    Task StopAsync(CancellationToken cancellationToken = default);
    IReadOnlyList<DiscoveredDevice> GetCurrentDevices();
}

public interface IPairingService
{
    Task<PairingSessionResult> BeginPairingAsync(DiscoveredDevice device, CancellationToken cancellationToken = default);
    Task<PairedDeviceRecord> CompletePairingAsync(DiscoveredDevice device, string pin, string sessionChallengeId, CancellationToken cancellationToken = default);
    Task<bool> UnpairAsync(string deviceId, CancellationToken cancellationToken = default);
}

public sealed record PairingSessionResult(
    string ChallengeId,
    string DeviceId,
    string PeerSpkiSha256,
    DateTimeOffset ExpiresAtUtc);

public interface ICompressionEngine
{
    Task<CompressionEstimate> EstimateAsync(
        IReadOnlyList<string> sampleFilePaths,
        long totalSelectedBytes,
        CompressionOptions options,
        CancellationToken cancellationToken = default);

    Task<CompressionResult> ProcessFileAsync(
        string sourceFilePath,
        string destinationDirectory,
        string targetFileName,
        CompressionOptions options,
        CancellationToken cancellationToken = default);
}

public interface IDestinationOrganizer
{
    string ResolveTargetPath(
        TransferSettings settings,
        string deviceName,
        RemoteFileItem item,
        bool isOptimizedCopy);

    (string FinalPath, bool ShouldSkip) ApplyDuplicatePolicy(
        string candidatePath,
        string? sourceSha256,
        DuplicatePolicy policy,
        Func<string, bool>? confirmOverwrite = null);
}

public interface ITransferEngine
{
    event EventHandler<TransferProgressEventArgs>? ProgressChanged;
    Task<TransferManifest> TransferFileAsync(
        Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> chunkReader,
        RemoteFileItem item,
        string expectedSourceSha256,
        TransferSettings settings,
        string deviceName,
        CancellationToken cancellationToken = default);
}

public sealed record TransferProgressEventArgs(
    string TransferId,
    string FileName,
    TransferStatus Status,
    long BytesTransferred,
    long TotalBytes,
    double BytesPerSecond,
    TimeSpan? EstimatedRemaining);
