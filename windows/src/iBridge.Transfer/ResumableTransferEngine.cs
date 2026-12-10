using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using iBridge.Core.Errors;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using iBridge.Data.Repositories;
using iBridge.Protocol;

namespace iBridge.Transfer;

public sealed class ResumableTransferEngine : ITransferEngine
{
    private readonly TransferRepository _transferRepository;
    private readonly IDestinationOrganizer _organizer;
    private readonly ICompressionEngine? _compressionEngine;
    private readonly Func<string, bool>? _confirmOverwrite;

    public event EventHandler<TransferProgressEventArgs>? ProgressChanged;

    public ResumableTransferEngine(
        TransferRepository transferRepository,
        IDestinationOrganizer? organizer = null,
        ICompressionEngine? compressionEngine = null,
        Func<string, bool>? confirmOverwrite = null)
    {
        _transferRepository = transferRepository;
        _organizer = organizer ?? new DestinationOrganizer();
        _compressionEngine = compressionEngine;
        _confirmOverwrite = confirmOverwrite;
    }

    public async Task<TransferManifest> TransferFileAsync(
        Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> chunkReader,
        RemoteFileItem item,
        string expectedSourceSha256,
        TransferSettings settings,
        string deviceName,
        CancellationToken cancellationToken = default)
    {
        return await TransferFileInternalAsync(
            transferId: $"{item.DeviceId}_{item.ItemId}_{expectedSourceSha256[..Math.Min(12, expectedSourceSha256.Length)]}",
            chunkReader,
            item,
            expectedSourceSha256,
            settings,
            deviceName,
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<TransferManifest> TransferFileWithIdAsync(
        string transferId,
        Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> chunkReader,
        RemoteFileItem item,
        string expectedSourceSha256,
        TransferSettings settings,
        string deviceName,
        CancellationToken cancellationToken = default)
    {
        return await TransferFileInternalAsync(
            transferId,
            chunkReader,
            item,
            expectedSourceSha256,
            settings,
            deviceName,
            cancellationToken).ConfigureAwait(false);
    }

    private async Task<TransferManifest> TransferFileInternalAsync(
        string transferId,
        Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> chunkReader,
        RemoteFileItem item,
        string expectedSourceSha256,
        TransferSettings settings,
        string deviceName,
        CancellationToken cancellationToken)
    {
        var candidateOriginalPath = _organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: false);
        var (finalOriginalPath, shouldSkip) = _organizer.ApplyDuplicatePolicy(
            candidateOriginalPath,
            expectedSourceSha256,
            settings.DuplicatePolicy,
            _confirmOverwrite);

        if (shouldSkip)
        {
            var skippedManifest = new TransferManifest
            {
                TransferId = transferId,
                DeviceId = item.DeviceId,
                ItemId = item.ItemId,
                Category = item.Category,
                FileName = item.FileName,
                RelativeSourcePath = item.RelativePath,
                OriginalSize = item.SizeBytes,
                TransferredSize = item.SizeBytes,
                CompressionMode = settings.Compression.Mode,
                QualitySetting = settings.Compression.Mode == CompressionMode.Smart ? settings.Compression.ImageQuality : null,
                Sha256 = expectedSourceSha256,
                ChunkSize = settings.ChunkSizeBytes,
                Status = TransferStatus.Completed,
                DestinationPath = finalOriginalPath,
                CompletedUtc = DateTimeOffset.UtcNow
            };
            _transferRepository.UpsertTransferItem(skippedManifest);
            return skippedManifest;
        }

        var isCompressedOnly = !item.CompressionDisabled &&
            settings.Compression.Mode != CompressionMode.Original &&
            _compressionEngine is not null &&
            !settings.Compression.KeepOriginalCopyAlongsideOptimized;

        var stagingBasePath = isCompressedOnly
            ? _organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: true)
            : finalOriginalPath;

        var destDir = Path.GetDirectoryName(stagingBasePath)!;
        Directory.CreateDirectory(destDir);

        EnsureSufficientDiskSpace(destDir, item.SizeBytes);

        // Include a unique transfer token in compressed-only part paths so concurrent uploads with identical filenames never collide.
        var safeTxPrefix = string.Concat(transferId.Where(char.IsLetterOrDigit).Take(10));
        var partPath = isCompressedOnly
            ? Path.Combine(destDir, $".{safeTxPrefix}_{Path.GetFileName(stagingBasePath)}.ibridge.part")
            : stagingBasePath + ".ibridge.part";
        var manifestSidecarPath = stagingBasePath + ".ibridge.manifest.json";
        var chunkSize = Math.Clamp(settings.ChunkSizeBytes, 64 * 1024, 4 * 1024 * 1024);

        var verifiedChunks = new HashSet<int>(_transferRepository.GetVerifiedChunkIndices(transferId));
        if (!File.Exists(partPath))
        {
            verifiedChunks.Clear();
        }

        var totalChunks = item.SizeBytes == 0 ? 0 : (int)Math.Ceiling(item.SizeBytes / (double)chunkSize);
        long bytesAlreadyVerified = 0;
        foreach (var idx in verifiedChunks)
        {
            if (idx >= 0 && idx < totalChunks)
            {
                var cLen = idx == totalChunks - 1
                    ? (int)(item.SizeBytes - (long)idx * chunkSize)
                    : chunkSize;
                bytesAlreadyVerified += cLen;
            }
        }

        var manifest = new TransferManifest
        {
            TransferId = transferId,
            DeviceId = item.DeviceId,
            ItemId = item.ItemId,
            Category = item.Category,
            FileName = item.FileName,
            RelativeSourcePath = item.RelativePath,
            OriginalSize = item.SizeBytes,
            TransferredSize = bytesAlreadyVerified,
            CompressionMode = settings.Compression.Mode,
            QualitySetting = settings.Compression.Mode == CompressionMode.Smart ? settings.Compression.ImageQuality : null,
            Sha256 = expectedSourceSha256,
            ChunkSize = chunkSize,
            VerifiedChunkIndices = verifiedChunks.OrderBy(i => i).ToList(),
            Status = TransferStatus.Transferring,
            DestinationPath = finalOriginalPath
        };
        _transferRepository.UpsertTransferItem(manifest);
        await WriteManifestSidecarAsync(manifestSidecarPath, manifest, cancellationToken).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        long sessionBytes = 0;

        try
        {
            await using (var partStream = new FileStream(
                partPath,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                bufferSize: 1024 * 128,
                useAsync: true))
            {
                partStream.SetLength(item.SizeBytes);

                for (var chunkIndex = 0; chunkIndex < totalChunks; chunkIndex++)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (verifiedChunks.Contains(chunkIndex))
                    {
                        continue;
                    }

                    var offset = (long)chunkIndex * chunkSize;
                    var expectedLen = (int)Math.Min(chunkSize, item.SizeBytes - offset);

                    var chunkData = await ReadWithRetryAsync(
                        () => chunkReader(offset, expectedLen, cancellationToken),
                        settings.MaxRetryCount,
                        cancellationToken).ConfigureAwait(false);

                    if (chunkData.Length != expectedLen)
                    {
                        throw new IBridgeException(
                            IBridgeErrorCode.TransferInterrupted,
                            $"Chunk {chunkIndex} expected {expectedLen} bytes, received {chunkData.Length}");
                    }

                    partStream.Position = offset;
                    await partStream.WriteAsync(chunkData, cancellationToken).ConfigureAwait(false);
                    await partStream.FlushAsync(cancellationToken).ConfigureAwait(false);

                    var chunkSha = Convert.ToHexStringLower(SHA256.HashData(chunkData.Span));
                    _transferRepository.RecordVerifiedChunk(transferId, chunkIndex, offset, expectedLen, chunkSha);
                    verifiedChunks.Add(chunkIndex);

                    bytesAlreadyVerified += expectedLen;
                    sessionBytes += expectedLen;

                    var elapsedSec = Math.Max(0.001, sw.Elapsed.TotalSeconds);
                    var bps = sessionBytes / elapsedSec;
                    var remainingBytes = Math.Max(0, item.SizeBytes - bytesAlreadyVerified);
                    TimeSpan? eta = bps > 1 ? TimeSpan.FromSeconds(remainingBytes / bps) : null;

                    ProgressChanged?.Invoke(this, new TransferProgressEventArgs(
                        transferId,
                        item.FileName,
                        TransferStatus.Transferring,
                        bytesAlreadyVerified,
                        item.SizeBytes,
                        bps,
                        eta));
                }
            }

            ProgressChanged?.Invoke(this, new TransferProgressEventArgs(
                transferId, item.FileName, TransferStatus.Verifying, item.SizeBytes, item.SizeBytes, 0, TimeSpan.Zero));

            // Full-file SHA-256 verification before atomic promotion
            var actualSha = await ComputeFileSha256Async(partPath, cancellationToken).ConfigureAwait(false);
            if (!string.Equals(actualSha, expectedSourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                var failed = manifest with
                {
                    TransferredSize = bytesAlreadyVerified,
                    VerifiedChunkIndices = verifiedChunks.OrderBy(i => i).ToList(),
                    Status = TransferStatus.Failed,
                    ErrorMessage = "SHA-256 verification mismatch."
                };
                _transferRepository.UpsertTransferItem(failed);
                throw new IBridgeException(IBridgeErrorCode.IntegrityVerificationFailed, item.FileName);
            }

            var overwrite = settings.DuplicatePolicy == DuplicatePolicy.ReplaceAfterConfirmation;
            long? compressedSize = null;
            string? optimizedPath = null;
            string? optimizedSha = null;
            string? recordedDestPath = finalOriginalPath;

            if (!item.CompressionDisabled &&
                settings.Compression.Mode != CompressionMode.Original &&
                _compressionEngine is not null)
            {
                ProgressChanged?.Invoke(this, new TransferProgressEventArgs(
                    transferId, item.FileName, TransferStatus.Compressing, item.SizeBytes, item.SizeBytes, 0, TimeSpan.Zero));

                string sourceForCompression;
                if (settings.Compression.KeepOriginalCopyAlongsideOptimized)
                {
                    File.Move(partPath, finalOriginalPath, overwrite);
                    PreserveFileTimestamps(finalOriginalPath, item);
                    sourceForCompression = finalOriginalPath;
                }
                else
                {
                    // Single-copy Compressed Only mode: compress directly from verified .part without creating Original/.
                    PreserveFileTimestamps(partPath, item);
                    sourceForCompression = partPath;
                }

                var candidateOptPath = _organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: true);
                var (finalOptPath, skipOpt) = _organizer.ApplyDuplicatePolicy(
                    candidateOptPath, expectedSourceSha256, settings.DuplicatePolicy, _confirmOverwrite);
                var optDir = Path.GetDirectoryName(finalOptPath)!;
                Directory.CreateDirectory(optDir);

                if (!skipOpt)
                {
                    var compResult = await _compressionEngine.ProcessFileAsync(
                        sourceForCompression,
                        optDir,
                        Path.GetFileName(finalOptPath),
                        settings.Compression,
                        cancellationToken).ConfigureAwait(false);

                    optimizedPath = compResult.OutputPath;
                    compressedSize = compResult.OutputSizeBytes;
                    optimizedSha = compResult.OutputSha256;
                }
                else
                {
                    optimizedPath = finalOptPath;
                    compressedSize = File.Exists(finalOptPath) ? new FileInfo(finalOptPath).Length : item.SizeBytes;
                }

                if (!settings.Compression.KeepOriginalCopyAlongsideOptimized)
                {
                    if (File.Exists(partPath)) File.Delete(partPath);
                    recordedDestPath = optimizedPath;
                }
            }
            else
            {
                File.Move(partPath, finalOriginalPath, overwrite);
                PreserveFileTimestamps(finalOriginalPath, item);
            }

            if (File.Exists(manifestSidecarPath))
            {
                File.Delete(manifestSidecarPath);
            }

            var completed = manifest with
            {
                TransferredSize = item.SizeBytes,
                CompressedSize = compressedSize,
                OptimizedSha256 = optimizedSha,
                VerifiedChunkIndices = verifiedChunks.OrderBy(i => i).ToList(),
                Status = TransferStatus.Completed,
                DestinationPath = recordedDestPath,
                OptimizedDestinationPath = optimizedPath,
                CompletedUtc = DateTimeOffset.UtcNow
            };
            _transferRepository.UpsertTransferItem(completed);
            _transferRepository.RecordHistory(completed, deviceName);

            ProgressChanged?.Invoke(this, new TransferProgressEventArgs(
                transferId, item.FileName, TransferStatus.Completed, item.SizeBytes, item.SizeBytes,
                sessionBytes / Math.Max(0.001, sw.Elapsed.TotalSeconds), TimeSpan.Zero));

            return completed;
        }
        catch (OperationCanceledException)
        {
            var paused = manifest with
            {
                TransferredSize = bytesAlreadyVerified,
                VerifiedChunkIndices = verifiedChunks.OrderBy(i => i).ToList(),
                Status = TransferStatus.Paused
            };
            _transferRepository.UpsertTransferItem(paused);
            await WriteManifestSidecarAsync(manifestSidecarPath, paused, CancellationToken.None).ConfigureAwait(false);
            throw;
        }
        catch (Exception ex) when (ex is not IBridgeException)
        {
            var failed = manifest with
            {
                TransferredSize = bytesAlreadyVerified,
                VerifiedChunkIndices = verifiedChunks.OrderBy(i => i).ToList(),
                Status = TransferStatus.Failed,
                ErrorMessage = ex.Message
            };
            _transferRepository.UpsertTransferItem(failed);
            throw new IBridgeException(IBridgeErrorCode.TransferInterrupted, ex.Message, ex);
        }
    }

    public async Task<IReadOnlyList<TransferManifest>> TransferBatchAsync(
        IReadOnlyList<(RemoteFileItem Item, string ExpectedSha256, Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> Reader)> items,
        TransferSettings settings,
        string deviceName,
        CancellationToken cancellationToken = default)
    {
        var maxConc = Math.Clamp(settings.MaxConcurrentTransfers, 1, 8);
        using var gate = new SemaphoreSlim(maxConc, maxConc);
        var results = new TransferManifest[items.Count];

        var tasks = items.Select(async (entry, index) =>
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await TransferFileAsync(
                    entry.Reader,
                    entry.Item,
                    entry.ExpectedSha256,
                    settings,
                    deviceName,
                    cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks).ConfigureAwait(false);
        return results;
    }

    private static async Task<ReadOnlyMemory<byte>> ReadWithRetryAsync(
        Func<Task<ReadOnlyMemory<byte>>> action,
        int maxRetries,
        CancellationToken ct)
    {
        Exception? last = null;
        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                last = ex;
                if (attempt < maxRetries)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(150 * Math.Pow(2, attempt)), ct).ConfigureAwait(false);
                }
            }
        }
        throw new IBridgeException(IBridgeErrorCode.TransferInterrupted, last?.Message, last);
    }

    private static void EnsureSufficientDiskSpace(string directory, long requiredBytes)
    {
        var root = Path.GetPathRoot(Path.GetFullPath(directory));
        if (string.IsNullOrWhiteSpace(root)) return;
        var drive = new DriveInfo(root);
        if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes + (16 * 1024 * 1024))
        {
            throw new IBridgeException(
                IBridgeErrorCode.InsufficientDestinationStorage,
                $"Need {requiredBytes} bytes, available {drive.AvailableFreeSpace} bytes on {root}");
        }
    }

    private static async Task<string> ComputeFileSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void PreserveFileTimestamps(string filePath, RemoteFileItem item)
    {
        try
        {
            File.SetCreationTimeUtc(filePath, item.CreatedUtc.UtcDateTime);
            File.SetLastWriteTimeUtc(filePath, item.ModifiedUtc.UtcDateTime);
        }
        catch
        {
            // Timestamp adjustment is best-effort on restricted filesystems.
        }
    }

    private static async Task WriteManifestSidecarAsync(string path, TransferManifest manifest, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(manifest, ProtocolJson.Options);
        await File.WriteAllBytesAsync(path, json, ct).ConfigureAwait(false);
    }
}
