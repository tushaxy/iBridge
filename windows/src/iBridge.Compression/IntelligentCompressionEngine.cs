using System.Diagnostics;
using System.Security.Cryptography;
using iBridge.Core.Errors;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using iBridge.Protocol.Security;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using ZstdSharp;

namespace iBridge.Compression;

public sealed class IntelligentCompressionEngine : ICompressionEngine
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".heif"
    };

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mov", ".m4v", ".avi", ".mkv"
    };

    private static readonly HashSet<string> AudioExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".m4a", ".mp3", ".aac", ".wav", ".flac", ".opus", ".ogg"
    };

    private static readonly HashSet<string> AlreadyCompressedMediaExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".heic", ".heif", ".webp", ".mp4", ".mov", ".m4v", ".m4a", ".mp3", ".aac", ".opus", ".ogg", ".zip", ".zst"
    };

    public async Task<CompressionEstimate> EstimateAsync(
        IReadOnlyList<string> sampleFilePaths,
        long totalSelectedBytes,
        CompressionOptions options,
        CancellationToken cancellationToken = default)
    {
        var clampedQuality = Math.Clamp(options.ImageQuality, 80, 100);
        var formatLabel = ResolveTargetFormatLabel(options);

        if (options.Mode == CompressionMode.Original || (options.Mode == CompressionMode.Smart && clampedQuality >= 100))
        {
            return new CompressionEstimate
            {
                OriginalSizeBytes = totalSelectedBytes,
                EstimatedCompressedSizeBytes = totalSelectedBytes,
                QualitySetting = 100,
                TargetFormatLabel = "Original (Unmodified)",
                IsSampleMeasured = false,
                Explanation = "Original mode preserves exact source bytes with zero re-encoding."
            };
        }

        var existingSamples = sampleFilePaths.Where(File.Exists).Take(5).ToList();
        if (existingSamples.Count == 0 || totalSelectedBytes == 0)
        {
            return new CompressionEstimate
            {
                OriginalSizeBytes = totalSelectedBytes,
                EstimatedCompressedSizeBytes = totalSelectedBytes,
                QualitySetting = clampedQuality,
                TargetFormatLabel = formatLabel,
                IsSampleMeasured = false,
                Explanation = "No local sample bytes available yet; actual savings will be measured during processing."
            };
        }

        var tempDir = Path.Combine(Path.GetTempPath(), "iBridgeEst_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            long sampleInputBytes = 0;
            long sampleOutputBytes = 0;

            foreach (var sample in existingSamples)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var result = await ProcessFileAsync(
                    sample,
                    tempDir,
                    Path.GetFileName(sample),
                    options,
                    cancellationToken).ConfigureAwait(false);
                sampleInputBytes += result.OriginalSizeBytes;
                sampleOutputBytes += result.OutputSizeBytes;
            }

            var ratio = sampleInputBytes > 0 ? (double)sampleOutputBytes / sampleInputBytes : 1.0;
            var estimatedTotal = Math.Min(totalSelectedBytes, (long)Math.Round(totalSelectedBytes * ratio));

            return new CompressionEstimate
            {
                OriginalSizeBytes = totalSelectedBytes,
                EstimatedCompressedSizeBytes = estimatedTotal,
                QualitySetting = clampedQuality,
                TargetFormatLabel = formatLabel,
                IsSampleMeasured = true,
                Explanation = $"Measured from {existingSamples.Count} representative sample file(s)."
            };
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    public async Task<CompressionResult> ProcessFileAsync(
        string sourceFilePath,
        string destinationDirectory,
        string targetFileName,
        CompressionOptions options,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourceFilePath))
        {
            throw new IBridgeException(IBridgeErrorCode.FileAccessDenied, sourceFilePath);
        }

        Directory.CreateDirectory(destinationDirectory);
        var safeFileName = SafePathValidator.SanitizeFileName(targetFileName);
        var sourceInfo = new FileInfo(sourceFilePath);
        var sourceSha = await ComputeSha256Async(sourceFilePath, cancellationToken).ConfigureAwait(false);
        var ext = Path.GetExtension(safeFileName);

        // Mode 1: Original Quality (or Smart @ 100%)
        if (options.Mode == CompressionMode.Original ||
            (options.Mode == CompressionMode.Smart && options.ImageQuality >= 100))
        {
            var dest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, dest, cancellationToken).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, dest, options.PreserveTimestamps);

            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = dest,
                AppliedMode = CompressionMode.Original,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = ext.TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = false
            };
        }

        // Mode 2: Lossless Compression
        if (options.Mode == CompressionMode.Lossless)
        {
            return await ProcessLosslessAsync(
                sourceFilePath, sourceInfo, sourceSha, destinationDirectory, safeFileName, options, cancellationToken)
                .ConfigureAwait(false);
        }

        // Mode 3: Smart Compression
        if (ImageExtensions.Contains(ext))
        {
            return await ProcessSmartImageAsync(
                sourceFilePath, sourceInfo, sourceSha, destinationDirectory, safeFileName, options, cancellationToken)
                .ConfigureAwait(false);
        }

        if (VideoExtensions.Contains(ext))
        {
            return await ProcessSmartVideoAsync(
                sourceFilePath, sourceInfo, sourceSha, destinationDirectory, safeFileName, options, cancellationToken)
                .ConfigureAwait(false);
        }

        if (AudioExtensions.Contains(ext) && !options.AllowLossyAudioConversion)
        {
            var dest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, dest, cancellationToken).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, dest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = dest,
                AppliedMode = CompressionMode.Original,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = ext.TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = false,
                Notes = "Audio defaults to original quality."
            };
        }

        // Documents & general files: never alter document contents; optionally wrap losslessly
        if (options.CompressDocumentsLosslessly)
        {
            return await ProcessLosslessAsync(
                sourceFilePath, sourceInfo, sourceSha, destinationDirectory, safeFileName, options, cancellationToken)
                .ConfigureAwait(false);
        }

        var docDest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
        await CopyAtomicAsync(sourceFilePath, docDest, cancellationToken).ConfigureAwait(false);
        CopyTimestampsIfRequested(sourceInfo, docDest, options.PreserveTimestamps);

        return new CompressionResult
        {
            SourcePath = sourceFilePath,
            OutputPath = docDest,
            AppliedMode = CompressionMode.Original,
            OriginalSizeBytes = sourceInfo.Length,
            OutputSizeBytes = sourceInfo.Length,
            SourceSha256 = sourceSha,
            OutputSha256 = sourceSha,
            OutputFormat = ext.TrimStart('.').ToUpperInvariant(),
            WasReencoded = false,
            KeptOriginalDueToNoGain = false,
            Notes = "Document contents preserved unmodified."
        };
    }

    public static async Task<string> DecompressZstdToFileAsync(
        string zstFilePath,
        string outputFilePath,
        CancellationToken ct = default)
    {
        var partPath = outputFilePath + ".ibridge.part";
        await using (var input = new FileStream(zstFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, useAsync: true))
        await using (var decompressionStream = new DecompressionStream(input))
        await using (var output = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
        {
            await decompressionStream.CopyToAsync(output, ct).ConfigureAwait(false);
        }
        File.Move(partPath, outputFilePath, overwrite: true);
        return await ComputeSha256Async(outputFilePath, ct).ConfigureAwait(false);
    }

    private static async Task<CompressionResult> ProcessLosslessAsync(
        string sourceFilePath,
        FileInfo sourceInfo,
        string sourceSha,
        string destinationDirectory,
        string safeFileName,
        CompressionOptions options,
        CancellationToken ct)
    {
        var ext = Path.GetExtension(safeFileName);
        if (AlreadyCompressedMediaExtensions.Contains(ext))
        {
            var dest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, dest, ct).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, dest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = dest,
                AppliedMode = CompressionMode.Lossless,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = ext.TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = true,
                Notes = "Already-compressed format retained unmodified to avoid futile re-wrapping."
            };
        }

        // Compress via Zstandard into a temp file and verify it actually reduces size
        var zstPath = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName + ".zst");
        var tempZst = zstPath + ".ibridge.part";

        await using (var input = new FileStream(sourceFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, useAsync: true))
        await using (var output = new FileStream(tempZst, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
        await using (var zstd = new CompressionStream(output, level: 6))
        {
            await input.CopyToAsync(zstd, ct).ConfigureAwait(false);
        }

        var zstLen = new FileInfo(tempZst).Length;
        if (zstLen >= sourceInfo.Length)
        {
            File.Delete(tempZst);
            var origDest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, origDest, ct).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, origDest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = origDest,
                AppliedMode = CompressionMode.Lossless,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = ext.TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = true,
                Notes = "Lossless compression yielded no size reduction; original bytes kept."
            };
        }

        File.Move(tempZst, zstPath, overwrite: true);
        CopyTimestampsIfRequested(sourceInfo, zstPath, options.PreserveTimestamps);
        var zstSha = await ComputeSha256Async(zstPath, ct).ConfigureAwait(false);

        return new CompressionResult
        {
            SourcePath = sourceFilePath,
            OutputPath = zstPath,
            AppliedMode = CompressionMode.Lossless,
            OriginalSizeBytes = sourceInfo.Length,
            OutputSizeBytes = zstLen,
            SourceSha256 = sourceSha,
            OutputSha256 = zstSha,
            OutputFormat = "ZSTD",
            WasReencoded = true,
            KeptOriginalDueToNoGain = false
        };
    }

    private static async Task<CompressionResult> ProcessSmartImageAsync(
        string sourceFilePath,
        FileInfo sourceInfo,
        string sourceSha,
        string destinationDirectory,
        string safeFileName,
        CompressionOptions options,
        CancellationToken ct)
    {
        var quality = Math.Clamp(options.ImageQuality, 80, 100);
        var srcExt = Path.GetExtension(safeFileName).ToLowerInvariant();

        // ImageSharp handles JPEG, PNG, WebP, BMP, TIFF, GIF natively; HEIC requires Windows WIC or external codec
        if (srcExt is ".heic" or ".heif")
        {
            var fallbackDest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, fallbackDest, ct).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, fallbackDest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = fallbackDest,
                AppliedMode = CompressionMode.Original,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = "HEIC",
                WasReencoded = false,
                KeptOriginalDueToNoGain = false,
                Notes = "HEIC preserved in native high-efficiency format."
            };
        }

        try
        {
            using var image = await Image.LoadAsync(sourceFilePath, ct).ConfigureAwait(false);
            var hasAlpha = ImageHasTransparency(image, srcExt);

            if (options.PreserveOrientation)
            {
                image.Mutate(ctx => ctx.AutoOrient());
            }

            if (!options.PreserveExifMetadata)
            {
                image.Metadata.ExifProfile = null;
            }

            var targetFormat = ResolveTargetImageFormat(srcExt, hasAlpha, options.ImageFormat);
            var targetExt = targetFormat switch
            {
                ImageOutputFormat.Jpeg => ".jpg",
                ImageOutputFormat.Png => ".png",
                ImageOutputFormat.WebP => ".webp",
                _ => srcExt
            };

            var outFileName = Path.GetFileNameWithoutExtension(safeFileName) + targetExt;
            var finalOutPath = SafePathValidator.ResolveSafeChildPath(destinationDirectory, outFileName);
            var tempOutPath = finalOutPath + ".ibridge.part";

            IImageEncoder encoder = targetFormat switch
            {
                ImageOutputFormat.Jpeg => new JpegEncoder { Quality = quality },
                ImageOutputFormat.WebP => new WebpEncoder
                {
                    Quality = quality,
                    FileFormat = hasAlpha ? WebpFileFormatType.Lossless : WebpFileFormatType.Lossy
                },
                ImageOutputFormat.Png => new PngEncoder
                {
                    CompressionLevel = PngCompressionLevel.BestCompression,
                    ColorType = hasAlpha ? PngColorType.RgbWithAlpha : PngColorType.Rgb
                },
                _ => new JpegEncoder { Quality = quality }
            };

            await image.SaveAsync(tempOutPath, encoder, ct).ConfigureAwait(false);
            var outLen = new FileInfo(tempOutPath).Length;

            if (outLen >= sourceInfo.Length)
            {
                File.Delete(tempOutPath);
                var origDest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
                await CopyAtomicAsync(sourceFilePath, origDest, ct).ConfigureAwait(false);
                CopyTimestampsIfRequested(sourceInfo, origDest, options.PreserveTimestamps);

                return new CompressionResult
                {
                    SourcePath = sourceFilePath,
                    OutputPath = origDest,
                    AppliedMode = CompressionMode.Smart,
                    OriginalSizeBytes = sourceInfo.Length,
                    OutputSizeBytes = sourceInfo.Length,
                    SourceSha256 = sourceSha,
                    OutputSha256 = sourceSha,
                    OutputFormat = srcExt.TrimStart('.').ToUpperInvariant(),
                    WasReencoded = false,
                    KeptOriginalDueToNoGain = true,
                    Notes = "Smart re-encoding did not reduce file size; original bytes retained."
                };
            }

            File.Move(tempOutPath, finalOutPath, overwrite: true);
            CopyTimestampsIfRequested(sourceInfo, finalOutPath, options.PreserveTimestamps);
            var outSha = await ComputeSha256Async(finalOutPath, ct).ConfigureAwait(false);

            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = finalOutPath,
                AppliedMode = CompressionMode.Smart,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = outLen,
                SourceSha256 = sourceSha,
                OutputSha256 = outSha,
                OutputFormat = targetExt.TrimStart('.').ToUpperInvariant(),
                WasReencoded = true,
                KeptOriginalDueToNoGain = false
            };
        }
        catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException)
        {
            throw new IBridgeException(IBridgeErrorCode.UnsupportedFileType, safeFileName, ex);
        }
    }

    private static async Task<CompressionResult> ProcessSmartVideoAsync(
        string sourceFilePath,
        FileInfo sourceInfo,
        string sourceSha,
        string destinationDirectory,
        string safeFileName,
        CompressionOptions options,
        CancellationToken ct)
    {
        if (options.VideoCodec == VideoOutputCodec.PreserveOriginal || options.ImageQuality >= 100)
        {
            var dest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, dest, ct).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, dest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = dest,
                AppliedMode = CompressionMode.Original,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = Path.GetExtension(safeFileName).TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = false
            };
        }

        var ffmpegPath = FindFfmpegExecutable();
        if (ffmpegPath is null)
        {
            var dest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, dest, ct).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, dest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = dest,
                AppliedMode = CompressionMode.Original,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = Path.GetExtension(safeFileName).TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = false,
                Notes = "FFmpeg executable not found on PATH; preserved original video unmodified."
            };
        }

        var outName = Path.GetFileNameWithoutExtension(safeFileName) + ".mp4";
        var finalOutPath = SafePathValidator.ResolveSafeChildPath(destinationDirectory, outName);
        var tempOutPath = finalOutPath + ".ibridge.part.mp4";

        var crf = options.ImageQuality switch
        {
            >= 95 => 18,
            >= 90 => 21,
            >= 85 => 23,
            _ => 26
        };
        var codecArg = options.VideoCodec == VideoOutputCodec.Hevc ? "libx265" : "libx264";
        var scaleArg = options.MaxVideoHeight is > 0
            ? $"-vf \"scale=-2:min(ih\\,{options.MaxVideoHeight.Value})\""
            : string.Empty;

        var psi = new ProcessStartInfo
        {
            FileName = ffmpegPath,
            Arguments = $"-y -i \"{sourceFilePath}\" -c:v {codecArg} -crf {crf} -preset medium {scaleArg} -c:a copy -movflags +faststart \"{tempOutPath}\"",
            CreateNoWindow = true,
            UseShellExecute = false,
            RedirectStandardError = true
        };

        using var proc = Process.Start(psi)
            ?? throw new IBridgeException(IBridgeErrorCode.CompressionFailure, "Failed to start FFmpeg.");
        await proc.WaitForExitAsync(ct).ConfigureAwait(false);

        if (proc.ExitCode != 0 || !File.Exists(tempOutPath))
        {
            if (File.Exists(tempOutPath)) File.Delete(tempOutPath);
            throw new IBridgeException(IBridgeErrorCode.CompressionFailure, $"FFmpeg exited with code {proc.ExitCode}");
        }

        var outLen = new FileInfo(tempOutPath).Length;
        if (outLen >= sourceInfo.Length)
        {
            File.Delete(tempOutPath);
            var dest = SafePathValidator.ResolveSafeChildPath(destinationDirectory, safeFileName);
            await CopyAtomicAsync(sourceFilePath, dest, ct).ConfigureAwait(false);
            CopyTimestampsIfRequested(sourceInfo, dest, options.PreserveTimestamps);
            return new CompressionResult
            {
                SourcePath = sourceFilePath,
                OutputPath = dest,
                AppliedMode = CompressionMode.Smart,
                OriginalSizeBytes = sourceInfo.Length,
                OutputSizeBytes = sourceInfo.Length,
                SourceSha256 = sourceSha,
                OutputSha256 = sourceSha,
                OutputFormat = Path.GetExtension(safeFileName).TrimStart('.').ToUpperInvariant(),
                WasReencoded = false,
                KeptOriginalDueToNoGain = true,
                Notes = "Video re-encode did not save space; original kept."
            };
        }

        File.Move(tempOutPath, finalOutPath, overwrite: true);
        CopyTimestampsIfRequested(sourceInfo, finalOutPath, options.PreserveTimestamps);
        var outSha = await ComputeSha256Async(finalOutPath, ct).ConfigureAwait(false);

        return new CompressionResult
        {
            SourcePath = sourceFilePath,
            OutputPath = finalOutPath,
            AppliedMode = CompressionMode.Smart,
            OriginalSizeBytes = sourceInfo.Length,
            OutputSizeBytes = outLen,
            SourceSha256 = sourceSha,
            OutputSha256 = outSha,
            OutputFormat = options.VideoCodec == VideoOutputCodec.Hevc ? "HEVC" : "H.264",
            WasReencoded = true,
            KeptOriginalDueToNoGain = false
        };
    }

    private static ImageOutputFormat ResolveTargetImageFormat(string srcExt, bool hasAlpha, ImageOutputFormat requested)
    {
        if (requested != ImageOutputFormat.PreserveOriginal)
        {
            if (requested == ImageOutputFormat.Jpeg && hasAlpha)
                return ImageOutputFormat.WebP; // Preserve transparency!
            return requested;
        }

        return srcExt switch
        {
            ".png" => ImageOutputFormat.Png,
            ".webp" => ImageOutputFormat.WebP,
            _ => ImageOutputFormat.Jpeg
        };
    }

    private static bool ImageHasTransparency(Image image, string ext)
    {
        if (ext is ".jpg" or ".jpeg") return false;
        if (image.PixelType.AlphaRepresentation == SixLabors.ImageSharp.PixelFormats.PixelAlphaRepresentation.None)
            return false;

        if (image is Image<Rgba32> rgba)
        {
            var hasAlpha = false;
            rgba.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height && !hasAlpha; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var x = 0; x < row.Length; x++)
                    {
                        if (row[x].A < 255)
                        {
                            hasAlpha = true;
                            break;
                        }
                    }
                }
            });
            return hasAlpha;
        }

        return true;
    }

    private static string ResolveTargetFormatLabel(CompressionOptions options) => options.Mode switch
    {
        CompressionMode.Original => "Original",
        CompressionMode.Lossless => "Zstandard / Lossless",
        CompressionMode.Smart => options.ImageFormat == ImageOutputFormat.PreserveOriginal
            ? "Smart Adaptive (JPEG/PNG/WebP)"
            : options.ImageFormat.ToString().ToUpperInvariant(),
        _ => "Original"
    };

    private static string? FindFfmpegExecutable()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe");
        if (File.Exists(local)) return local;

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(dir.Trim(), OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static async Task CopyAtomicAsync(string source, string dest, CancellationToken ct)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(dest), StringComparison.OrdinalIgnoreCase))
            return;

        var part = dest + ".ibridge.part";
        await using (var src = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 64, useAsync: true))
        await using (var dst = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 1024 * 64, useAsync: true))
        {
            await src.CopyToAsync(dst, ct).ConfigureAwait(false);
        }
        File.Move(part, dest, overwrite: true);
    }

    private static async Task<string> ComputeSha256Async(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1024 * 128, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false));
    }

    private static void CopyTimestampsIfRequested(FileInfo source, string dest, bool preserve)
    {
        if (!preserve) return;
        try
        {
            File.SetCreationTimeUtc(dest, source.CreationTimeUtc);
            File.SetLastWriteTimeUtc(dest, source.LastWriteTimeUtc);
        }
        catch { }
    }
}
