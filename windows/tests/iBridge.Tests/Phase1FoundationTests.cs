using System.Security.Cryptography;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Data;
using iBridge.Data.Repositories;
using iBridge.Protocol;
using iBridge.Protocol.Security;
using Xunit;

namespace iBridge.Tests;

public sealed class Phase1FoundationTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase1FoundationTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "iBridgeTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore transient SQLite handle release on Windows teardown.
        }
    }

    [Fact]
    public void Database_MigratesIdempotently_AndPersistsAllEntities()
    {
        var dbPath = Path.Combine(_tempRoot, "test.db");
        var db = new IBridgeDatabase(dbPath);
        db.Migrate();
        db.Migrate(); // Idempotent second call

        var deviceRepo = new DeviceRepository(db);
        var transferRepo = new TransferRepository(db);
        var backupRepo = new BackupRepository(db);
        var settingsRepo = new SettingsRepository(db);

        var paired = new PairedDeviceRecord
        {
            DeviceId = "iphone-001",
            DeviceName = "Tushar's iPhone",
            ModelName = "iPhone 15 Pro",
            OsVersion = "18.2",
            PeerSpkiSha256 = new string('a', 64),
            PairedAtUtc = DateTimeOffset.UtcNow
        };
        deviceRepo.SavePairedDevice(paired);
        var loadedDevice = deviceRepo.GetPairedDevice("iphone-001");
        Assert.NotNull(loadedDevice);
        Assert.Equal("Tushar's iPhone", loadedDevice!.DeviceName);

        var manifest = new TransferManifest
        {
            TransferId = "tx-1",
            DeviceId = "iphone-001",
            Category = DataCategory.Photos,
            FileName = "IMG_0001.HEIC",
            OriginalSize = 4_000_000,
            TransferredSize = 4_000_000,
            CompressionMode = CompressionMode.Original,
            Sha256 = new string('b', 64),
            Status = TransferStatus.Completed,
            CompletedUtc = DateTimeOffset.UtcNow
        };
        transferRepo.UpsertTransferItem(manifest);
        transferRepo.RecordVerifiedChunk("tx-1", 0, 0, 1024, new string('c', 64));
        transferRepo.RecordHistory(manifest, paired.DeviceName);

        Assert.True(transferRepo.HasCompletedHash(manifest.Sha256));
        Assert.Equal([0], transferRepo.GetVerifiedChunkIndices("tx-1"));
        var stats = transferRepo.GetLifetimeStatistics();
        Assert.Equal(4_000_000, stats.TotalTransferredBytes);
        Assert.Equal(1, stats.CompletedCount);

        backupRepo.SaveBackup(new BackupRecord
        {
            BackupId = "bkp-1",
            DeviceId = "iphone-001",
            DeviceName = "Tushar's iPhone",
            Kind = BackupKind.IBridgeFileBackup,
            DestinationPath = Path.Combine(_tempRoot, "bkp"),
            TotalSizeBytes = 1024,
            FileCount = 1,
            IsEncrypted = false,
            IntegrityVerified = true,
            CreatedUtc = DateTimeOffset.UtcNow
        });
        Assert.Single(backupRepo.GetBackups());

        settingsRepo.SetSetting("theme", "dark");
        Assert.Equal("dark", settingsRepo.GetSetting("theme"));
    }

    [Fact]
    public async Task FrameCodec_RoundTripsRawAndZstdCompressedPayloads()
    {
        using var ms = new MemoryStream();
        var originalPayload = new byte[4096];
        Array.Fill(originalPayload, (byte)'A');

        await FrameCodec.WriteFrameAsync(
            ms,
            FrameType.ControlRequest,
            streamId: 7,
            originalPayload,
            FrameFlags.ZstdCompressed | FrameFlags.FinalFrame);

        ms.Position = 0;
        var decoded = await FrameCodec.ReadFrameAsync(ms);
        Assert.NotNull(decoded);
        Assert.Equal(FrameType.ControlRequest, decoded!.Type);
        Assert.Equal((uint)7, decoded.StreamId);
        Assert.Equal(originalPayload, decoded.Payload);
    }

    [Fact]
    public async Task FrameCodec_RejectsInvalidMagic()
    {
        using var ms = new MemoryStream(new byte[] { 0x00, 0x01, 0x02, 0x03, 1, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadFrameAsync(ms));
    }

    [Fact]
    public void PairingCrypto_GeneratesValidIdentity_AndVerifiesPinBoundProofs()
    {
        var pfxPath = Path.Combine(_tempRoot, "identity.pfx");
        using var cert1 = PairingCrypto.CreateOrLoadDeviceIdentity(pfxPath);
        using var cert2 = PairingCrypto.CreateOrLoadDeviceIdentity(pfxPath);

        var fp1 = PairingCrypto.ComputeSpkiSha256(cert1);
        var fp2 = PairingCrypto.ComputeSpkiSha256(cert2);
        Assert.Equal(64, fp1.Length);
        Assert.Equal(fp1, fp2);

        var clientNonce = RandomNumberGenerator.GetBytes(32);
        var serverNonce = RandomNumberGenerator.GetBytes(32);
        var pin = PairingCrypto.GenerateSixDigitPin();
        Assert.Equal(6, pin.Length);

        var keyCorrect = PairingCrypto.DerivePairingKey(pin, clientNonce, serverNonce);
        var wrongPin = pin == "000000" ? "000001" : "000000";
        var keyWrong = PairingCrypto.DerivePairingKey(wrongPin, clientNonce, serverNonce);

        var proof = PairingCrypto.ComputePairingProof(keyCorrect, "client", fp1, new string('f', 64));
        Assert.True(PairingCrypto.VerifyPairingProof(keyCorrect, "client", fp1, new string('f', 64), proof));
        Assert.False(PairingCrypto.VerifyPairingProof(keyWrong, "client", fp1, new string('f', 64), proof));
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("C:\\Windows\\system32\\cmd.exe")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("bad\0name.txt")]
    public void SafePathValidator_BlocksTraversalAndRootedPaths(string unsafePath)
    {
        var ex = Assert.Throws<IBridgeException>(() =>
            SafePathValidator.ResolveSafeChildPath(_tempRoot, unsafePath));
        Assert.Equal(IBridgeErrorCode.PathTraversalRejected, ex.Error.Code);
    }

    [Fact]
    public void SafePathValidator_PreservesUnicodeAndSanitizesReservedNames()
    {
        var safe = SafePathValidator.ResolveSafeChildPath(_tempRoot, "Photos/2026/IMG_東京_01.HEIC");
        Assert.StartsWith(Path.GetFullPath(_tempRoot), safe);
        Assert.Equal("_CON.txt", SafePathValidator.SanitizeFileName("CON.txt"));
        Assert.Equal("IMG_東京_01.HEIC", SafePathValidator.SanitizeFileName("IMG_東京_01.HEIC"));
    }
}
