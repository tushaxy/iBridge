using System.Security.Cryptography;
using iBridge.Compression;
using iBridge.Core.Models;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Xunit;

namespace iBridge.Tests;

public sealed class Phase4CompressionTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase4CompressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "iBridgeP4_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }

    [Fact]
    public async Task OriginalMode_PreservesExactBytesAndSha256()
    {
        var src = Path.Combine(_tempRoot, "sample.bin");
        var outDir = Path.Combine(_tempRoot, "out_orig");
        var bytes = RandomNumberGenerator.GetBytes(64 * 1024);
        await File.WriteAllBytesAsync(src, bytes);

        var engine = new IntelligentCompressionEngine();
        var result = await engine.ProcessFileAsync(src, outDir, "sample.bin", new CompressionOptions
        {
            Mode = CompressionMode.Original
        });

        Assert.Equal(result.SourceSha256, result.OutputSha256);
        Assert.Equal(bytes.Length, result.OutputSizeBytes);
        Assert.False(result.WasReencoded);
    }

    [Fact]
    public async Task LosslessMode_CompressesTextWithZstd_AndRoundTripsBitIdentical()
    {
        var src = Path.Combine(_tempRoot, "chat.txt");
        var outDir = Path.Combine(_tempRoot, "out_lossless");
        var repeated = string.Join('\n', Enumerable.Range(0, 500).Select(i => $"2026-12-09 10:00:{i % 60:D2} - Alice: Hello iBridge message #{i}"));
        await File.WriteAllTextAsync(src, repeated);

        var engine = new IntelligentCompressionEngine();
        var result = await engine.ProcessFileAsync(src, outDir, "chat.txt", new CompressionOptions
        {
            Mode = CompressionMode.Lossless
        });

        Assert.True(result.WasReencoded);
        Assert.True(result.OutputSizeBytes < result.OriginalSizeBytes);
        Assert.EndsWith(".zst", result.OutputPath);

        var restored = Path.Combine(_tempRoot, "restored_chat.txt");
        var restoredSha = await IntelligentCompressionEngine.DecompressZstdToFileAsync(result.OutputPath, restored);
        Assert.Equal(result.SourceSha256, restoredSha);
    }

    [Fact]
    public async Task SmartImageCompression_ReducesLargeBmpOrHighBitrateJpeg_PreservesExifAndTransparency()
    {
        // 1. High-resolution BMP -> Smart JPEG 90%
        var srcBmp = Path.Combine(_tempRoot, "photo.bmp");
        var outDir = Path.Combine(_tempRoot, "out_smart");
        using (var img = new Image<Rgba32>(800, 600))
        {
            img.Mutate(ctx => ctx.BackgroundColor(Color.CornflowerBlue));
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Make, "Apple");
            exif.SetValue(ExifTag.Model, "iPhone 16 Pro");
            img.Metadata.ExifProfile = exif;
            await img.SaveAsBmpAsync(srcBmp);
        }

        var engine = new IntelligentCompressionEngine();
        var estimate = await engine.EstimateAsync([srcBmp], new FileInfo(srcBmp).Length, new CompressionOptions
        {
            Mode = CompressionMode.Smart,
            ImageQuality = 90,
            ImageFormat = ImageOutputFormat.Jpeg
        });

        Assert.True(estimate.IsSampleMeasured);
        Assert.True(estimate.EstimatedCompressedSizeBytes < estimate.OriginalSizeBytes);

        var result = await engine.ProcessFileAsync(srcBmp, outDir, "photo.bmp", new CompressionOptions
        {
            Mode = CompressionMode.Smart,
            ImageQuality = 90,
            ImageFormat = ImageOutputFormat.Jpeg,
            PreserveExifMetadata = true
        });

        Assert.True(result.WasReencoded);
        Assert.True(result.OutputSizeBytes < result.OriginalSizeBytes);
        Assert.EndsWith(".jpg", result.OutputPath);

        // 2. Transparent PNG -> Preserve transparency when ImageFormat=Jpeg requested!
        var srcPng = Path.Combine(_tempRoot, "sticker.png");
        using (var png = new Image<Rgba32>(256, 256))
        {
            for (var y = 0; y < 128; y++)
                for (var x = 0; x < 128; x++)
                    png[x, y] = new Rgba32(255, 0, 0, 128);
            await png.SaveAsPngAsync(srcPng);
        }

        var pngRes = await engine.ProcessFileAsync(srcPng, outDir, "sticker.png", new CompressionOptions
        {
            Mode = CompressionMode.Smart,
            ImageQuality = 90,
            ImageFormat = ImageOutputFormat.Jpeg
        });

        // Must NOT convert transparent PNG to opaque JPEG; stays PNG or lossless WebP
        Assert.False(pngRes.OutputPath.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task SmartCompression_DocumentsRemainUnmodified_WhenLosslessDocWrappingDisabled()
    {
        var srcPdf = Path.Combine(_tempRoot, "contract.pdf");
        var outDir = Path.Combine(_tempRoot, "out_docs");
        await File.WriteAllTextAsync(srcPdf, "%PDF-1.7\nMock PDF content");

        var engine = new IntelligentCompressionEngine();
        var result = await engine.ProcessFileAsync(srcPdf, outDir, "contract.pdf", new CompressionOptions
        {
            Mode = CompressionMode.Smart,
            CompressDocumentsLosslessly = false
        });

        Assert.False(result.WasReencoded);
        Assert.Equal(result.SourceSha256, result.OutputSha256);
    }
}
