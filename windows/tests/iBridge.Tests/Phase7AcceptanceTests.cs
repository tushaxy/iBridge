using System.Net;
using System.Security.Cryptography;
using iBridge.AppleDevice;
using iBridge.Compression;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Data;
using iBridge.Data.Repositories;
using iBridge.Discovery;
using iBridge.Protocol;
using iBridge.Protocol.Security;
using iBridge.Transfer;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Xunit;

namespace iBridge.Tests;

public sealed class Phase7AcceptanceTests : IDisposable
{
    private readonly string _tempRoot;

    public Phase7AcceptanceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "iBridgeP7_" + Guid.NewGuid().ToString("N"));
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

    private sealed class HundredPhotoDeviceCatalog : IDeviceCatalogProvider
    {
        public string DeviceId => "iphone-acceptance-001";
        private readonly Dictionary<string, byte[]> _files = new();
        private readonly List<RemoteFileItem> _items = [];

        public HundredPhotoDeviceCatalog()
        {
            for (var i = 1; i <= 100; i++)
            {
                // Generate real 320x240 BMP photos (~230 KB each -> ~23 MB total)
                // so Smart JPEG 90% compression achieves real measurable compression savings.
                using var img = new Image<Rgb24>(320, 240);
                var hue = new Rgb24((byte)((i * 7) % 255), (byte)((i * 13) % 255), (byte)((i * 23) % 255));
                img.Mutate(ctx => ctx.BackgroundColor(hue));
                using var ms = new MemoryStream();
                img.SaveAsBmp(ms);
                var bytes = ms.ToArray();
                var sha = Convert.ToHexStringLower(SHA256.HashData(bytes));
                var itemId = $"photo-{i:D3}";
                var fileName = i == 42 ? "IMG_東京_042.bmp" : $"IMG_{i:D4}.bmp";

                _files[itemId] = bytes;
                _items.Add(new RemoteFileItem
                {
                    ItemId = itemId,
                    DeviceId = DeviceId,
                    Category = DataCategory.Photos,
                    FileName = fileName,
                    RelativePath = $"2026/12/{fileName}",
                    MimeType = "image/bmp",
                    SizeBytes = bytes.Length,
                    CreatedUtc = DateTimeOffset.UtcNow.AddMinutes(-i),
                    ModifiedUtc = DateTimeOffset.UtcNow.AddMinutes(-i),
                    Sha256 = sha,
                    Width = 320,
                    Height = 240
                });
            }
        }

        public IReadOnlyList<RemoteFileItem> AllItems => _items;

        public DeviceInfoResponse GetDeviceInfo() => new(
            DeviceId,
            "Acceptance iPhone 16 Pro",
            "iPhone17,1",
            "18.2",
            512_000_000_000,
            240_000_000_000,
            new DeviceCapabilities { SupportsWifiTransfer = true, PhotosAuthorized = true });

        public IReadOnlyList<CategorySummary> GetCategories() =>
        [
            new CategorySummary
            {
                Category = DataCategory.Photos,
                DisplayName = "Photos",
                ItemCount = _items.Count,
                TotalSizeBytes = _items.Sum(i => i.SizeBytes),
                EstimatedTransferBytes = _items.Sum(i => i.SizeBytes),
                SupportedTransferMethod = "PhotoKit over TLS 1.3",
                SupportLevel = CategorySupportLevel.Supported
            }
        ];

        public ListItemsResponse ListItems(ListItemsRequest request) =>
            new(request.Category, _items.Count, _items);

        public Task<Stream> OpenItemStreamAsync(string itemId, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream(_files[itemId], writable: false));

        public Task<string> ComputeItemSha256Async(string itemId, CancellationToken ct) =>
            Task.FromResult(Convert.ToHexStringLower(SHA256.HashData(_files[itemId])));

        public byte[] GetSourceBytes(string itemId) => _files[itemId];
    }

    [Fact]
    public async Task EndToEndAcceptance_100Photos_MdnsTlsPair_Smart90EstimateTransferVerifyAndOrganize()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "acceptance.db"));
        db.Migrate();
        var deviceRepo = new DeviceRepository(db);
        var transferRepo = new TransferRepository(db);

        using var serverCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "ios.pfx"), "iPhone");
        using var clientCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "win.pfx"), "Windows");

        var catalog = new HundredPhotoDeviceCatalog();
        const string pin = "739204";
        await using var server = new IBridgeProtocolServer(serverCert, catalog, () => pin);
        server.Start();

        // 1. mDNS discovery ingestion
        var mdns = new MdnsDiscoveryService(deviceRepo);
        var announcement = MdnsPacketCodec.BuildServiceAnnouncement(
            "Acceptance-iPhone",
            "acceptance-iphone.local",
            (ushort)server.ListeningPort,
            IPAddress.Loopback,
            new Dictionary<string, string>
            {
                ["device_id"] = catalog.DeviceId,
                ["name"] = "Acceptance iPhone 16 Pro",
                ["model"] = "iPhone17,1",
                ["ios_ver"] = "18.2",
                ["fp_prefix"] = server.ServerSpkiSha256[..8]
            });
        mdns.IngestAnnouncement(announcement, IPAddress.Loopback);
        var discovered = Assert.Single(mdns.GetCurrentDevices());
        Assert.Equal(catalog.DeviceId, discovered.DeviceId);

        // 2. Secure 6-digit PIN pairing
        var pairing = new PairingService(deviceRepo, clientCert, "win-acc-1", "WindowsPC");
        var challenge = await pairing.BeginPairingAsync(discovered);
        var paired = await pairing.CompletePairingAsync(discovered, pin, challenge.ChallengeId);
        Assert.True(paired.IsTrusted);

        // 3. Connect authenticated & list 100 photos
        await using var client = await IBridgeDeviceClient.ConnectAuthenticatedAsync(discovered, deviceRepo, clientCert);
        var cats = await client.ListCategoriesAsync();
        Assert.Equal(100, cats[0].ItemCount);
        var listed = await client.ListItemsAsync(new ListItemsRequest(DataCategory.Photos, 0, 200));
        Assert.Equal(100, listed.Items.Count);

        // 4. Sample-based compression estimate at 90% Smart Quality
        var compressionEngine = new IntelligentCompressionEngine();
        var sampleDir = Path.Combine(_tempRoot, "Sample");
        Directory.CreateDirectory(sampleDir);
        var samplePaths = new List<string>();
        foreach (var sampleItem in listed.Items.Take(3))
        {
            var sp = Path.Combine(sampleDir, sampleItem.FileName);
            await File.WriteAllBytesAsync(sp, catalog.GetSourceBytes(sampleItem.ItemId));
            samplePaths.Add(sp);
        }

        var compOptions = new CompressionOptions
        {
            Mode = CompressionMode.Smart,
            ImageQuality = 90,
            ImageFormat = ImageOutputFormat.Jpeg,
            KeepOriginalCopyAlongsideOptimized = true,
            PreserveTimestamps = true
        };
        var estimate = await compressionEngine.EstimateAsync(
            samplePaths,
            listed.Items.Sum(i => i.SizeBytes),
            compOptions);
        Assert.True(estimate.IsSampleMeasured);
        Assert.True(estimate.EstimatedCompressedSizeBytes < estimate.OriginalSizeBytes);

        // 5. Execute real 100-photo transfer with SHA-256 verification + Smart compression
        var destRoot = Path.Combine(_tempRoot, "WindowsDestination");
        var settings = new TransferSettings
        {
            DestinationRoot = destRoot,
            OrganizationMode = FolderOrganizationMode.ByCategory,
            DuplicatePolicy = DuplicatePolicy.Skip,
            MaxConcurrentTransfers = 4,
            ChunkSizeBytes = 128 * 1024,
            Compression = compOptions
        };

        var transferEngine = new ResumableTransferEngine(transferRepo, new DestinationOrganizer(), compressionEngine);
        int progressEvents = 0;
        transferEngine.ProgressChanged += (_, _) => Interlocked.Increment(ref progressEvents);

        var batch = listed.Items.Select(item =>
        {
            var sourceBytes = catalog.GetSourceBytes(item.ItemId);
            Func<long, int, CancellationToken, Task<ReadOnlyMemory<byte>>> reader =
                (off, len, _) => Task.FromResult<ReadOnlyMemory<byte>>(sourceBytes.AsMemory((int)off, len));
            return (item, item.Sha256!, reader);
        }).ToList();

        var results = await transferEngine.TransferBatchAsync(batch, settings, discovered.DeviceName);

        Assert.Equal(100, results.Count);
        Assert.All(results, r =>
        {
            Assert.Equal(TransferStatus.Completed, r.Status);
            Assert.True(File.Exists(r.DestinationPath));
            Assert.True(File.Exists(r.OptimizedDestinationPath));
            Assert.True(r.CompressedSize < r.OriginalSize);
        });
        Assert.True(progressEvents >= 100);

        // Verify Unicode filename preserved in Original and Optimized tiers
        var unicodeResult = results.Single(r => r.FileName == "IMG_東京_042.bmp");
        Assert.Contains(Path.Combine("Photos", "Original"), unicodeResult.DestinationPath!);
        Assert.Contains(Path.Combine("Photos", "Optimized"), unicodeResult.OptimizedDestinationPath!);

        // Verify SQLite lifetime statistics accurately match measured bytes
        var stats = transferRepo.GetLifetimeStatistics();
        Assert.Equal(100, stats.CompletedCount);
        Assert.True(stats.TotalSavedBytes > 0);
        Assert.Equal(results.Sum(r => r.OriginalSize - r.CompressedSize!.Value), stats.TotalSavedBytes);
    }

    [Fact]
    public async Task PairingLockout_BlocksAfterFiveWrongAttempts()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "lockout.db"));
        db.Migrate();
        var deviceRepo = new DeviceRepository(db);

        using var serverCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "s.pfx"));
        using var clientCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "c.pfx"));

        await using var server = new IBridgeProtocolServer(serverCert, new HundredPhotoDeviceCatalog(), () => "999999");
        server.Start();

        var device = new DiscoveredDevice
        {
            DeviceId = "iphone-acceptance-001",
            DeviceName = "Lockout Test",
            ConnectionMode = ConnectionMode.WirelessWifi,
            IpAddress = "127.0.0.1",
            Port = server.ListeningPort
        };

        var pairing = new PairingService(deviceRepo, clientCert, "win-1");
        var session = await pairing.BeginPairingAsync(device);

        for (var i = 0; i < 4; i++)
        {
            var err = await Assert.ThrowsAsync<IBridgeException>(() =>
                pairing.CompletePairingAsync(device, "000001", session.ChallengeId));
            Assert.Equal(IBridgeErrorCode.IncorrectPairing, err.Error.Code);
        }

        var lockedErr = await Assert.ThrowsAsync<IBridgeException>(() =>
            pairing.CompletePairingAsync(device, "000001", session.ChallengeId));
        Assert.Equal(IBridgeErrorCode.PairingLockedOut, lockedErr.Error.Code);
    }

    [Fact]
    public void AppleServiceDiagnostics_RunsSafelyWithoutSimulation()
    {
        var diag = AppleMobileDeviceDetector.CheckServiceStatus();
        Assert.False(string.IsNullOrWhiteSpace(diag.DiagnosticSummary));
    }

    [Fact]
    public void WpdIphoneProvider_DiscoversAndEnumeratesReadOnlyWithoutThrowing()
    {
        var devices = WpdIphoneProvider.DiscoverAppleWpdDevices();
        if (devices.Count > 0)
        {
            var snap = WpdIphoneProvider.EnumerateAllObjects(devices[0].PnpDeviceId, "wpd-test", maxItems: 50);
            Assert.NotNull(snap.MediaItems);
            Assert.DoesNotContain(snap.FileItems, f => f.FileName.EndsWith(".aae", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void AppleAfcFileSharingProvider_EnumeratesSharedAppFilesWithoutThrowing()
    {
        if (AppleAfcFileSharingProvider.IsSupportedHost())
        {
            var shared = AppleAfcFileSharingProvider.EnumerateSharedAppFiles("usb-test", maxFiles: 100);
            Assert.NotNull(shared);
        }
    }

    [Fact]
    public async Task WifiWebBridgeServer_RejectsWrongPin_AndStreamsOriginalUploadWithSha256()
    {
        WebBridgeUploadEvent? received = null;
        string? capturedCopy = null;

        await using var bridge = new WifiWebBridgeServer((ev, _) =>
        {
            received = ev;
            capturedCopy = Path.Combine(_tempRoot, "received_" + ev.FileName);
            File.Copy(ev.StagingFilePath, capturedCopy, overwrite: true);
            return Task.CompletedTask;
        });

        bridge.Start(0);
        var baseUrl = $"http://127.0.0.1:{bridge.Port}";
        using var http = new HttpClient();

        // 1. Wrong PIN must fail with 401
        var badAuth = await http.PostAsync($"{baseUrl}/api/auth",
            new StringContent("{\"pin\":\"000000\"}", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, badAuth.StatusCode);

        // 2. Correct PIN issues token
        var goodAuth = await http.PostAsync($"{baseUrl}/api/auth",
            new StringContent($"{{\"pin\":\"{bridge.Pin}\"}}", System.Text.Encoding.UTF8, "application/json"));
        goodAuth.EnsureSuccessStatusCode();
        var authJson = System.Text.Json.JsonDocument.Parse(await goodAuth.Content.ReadAsStringAsync());
        var token = authJson.RootElement.GetProperty("token").GetString()!;

        // 3. Stream PDF upload over HTTP & verify exact bytes + SHA-256
        var pdfBytes = System.Text.Encoding.UTF8.GetBytes("%PDF-1.7\nSample iPhone Document Content");
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(pdfBytes));
        var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload")
        {
            Content = new ByteArrayContent(pdfBytes)
        };
        req.Headers.Add("X-Bridge-Token", token);
        req.Headers.Add("X-File-Name", Uri.EscapeDataString("Bank Statement.pdf"));

        var uploadResp = await http.SendAsync(req);
        uploadResp.EnsureSuccessStatusCode();
        Assert.NotNull(received);
        Assert.Equal("Bank Statement.pdf", received!.FileName);
        Assert.Equal(expectedSha, received.Sha256);
        Assert.Equal(pdfBytes, await File.ReadAllBytesAsync(capturedCopy!));
    }

    [Fact]
    public void TransferRepository_FindCompletedMatches_DetectsMultiplePastTransfersInOneQuery()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "dup_batch.db"));
        db.Migrate();
        var repo = new TransferRepository(db);

        var query = new List<(string Key, string FileName, long SizeBytes, string? Sha256)>();
        for (int i = 1; i <= 12; i++)
        {
            var sha = i <= 6 ? $"deadbeef{i:D56}" : $"otherhash{i:D55}";
            var fileName = $"IMG_{i:D4}.HEIC";
            long size = 1_000_000 + i;

            repo.UpsertTransferItem(new TransferManifest
            {
                TransferId = $"tx-{i:D3}",
                DeviceId = "iphone-1",
                ItemId = $"item-{i:D3}",
                Category = DataCategory.Photos,
                FileName = fileName,
                RelativeSourcePath = fileName,
                OriginalSize = size,
                TransferredSize = size,
                CompressionMode = CompressionMode.Original,
                Sha256 = sha,
                ChunkSize = 65536,
                Status = TransferStatus.Completed,
                DestinationPath = Path.Combine(_tempRoot, fileName),
                CreatedUtc = DateTimeOffset.UtcNow.AddDays(-1),
                CompletedUtc = DateTimeOffset.UtcNow.AddDays(-1)
            });

            // Half matched by SHA-256 (even if renamed), half matched by (FileName, OriginalSize)
            query.Add(i <= 6
                ? ($"k-{i}", $"RENAMED_{i:D4}.HEIC", size, sha)
                : ($"k-{i}", fileName, size, null));
        }

        // Also add 3 brand-new items that were never transferred before
        for (int i = 13; i <= 15; i++)
        {
            query.Add(($"k-{i}", $"NEW_{i:D4}.HEIC", 2_000_000 + i, $"newhash{i:D57}"));
        }

        var matches = repo.FindCompletedMatches(query);
        Assert.Equal(12, matches.Count);
        for (int i = 1; i <= 12; i++)
        {
            Assert.True(matches.ContainsKey($"k-{i}"));
        }
        Assert.False(matches.ContainsKey("k-13"));
    }

    [Fact]
    public async Task WifiWebBridgeServer_ServesAppleStyledUi_AndParsesKeepBothDuplicateHeader()
    {
        WebBridgeUploadEvent? received = null;

        await using var bridge = new WifiWebBridgeServer((ev, _) =>
        {
            received = ev;
            return Task.CompletedTask;
        });

        bridge.Start(0);
        var baseUrl = $"http://127.0.0.1:{bridge.Port}";
        using var http = new HttpClient();

        // 1. Verify mobile Safari UI exposes Apple aesthetics + consolidated duplicate modal endpoint
        var html = await http.GetStringAsync($"{baseUrl}/");
        Assert.Contains("prefers-color-scheme", html);
        Assert.Contains("/api/check-duplicates", html);
        Assert.Contains("dupModal", html);

        // 2. Authenticate with PIN and upload with X-Duplicate-Mode: keep_both
        var authResp = await http.PostAsync($"{baseUrl}/api/auth",
            new StringContent($"{{\"pin\":\"{bridge.Pin}\"}}", System.Text.Encoding.UTF8, "application/json"));
        authResp.EnsureSuccessStatusCode();
        var authJson = System.Text.Json.JsonDocument.Parse(await authResp.Content.ReadAsStringAsync());
        var token = authJson.RootElement.GetProperty("token").GetString()!;

        var payload = System.Text.Encoding.UTF8.GetBytes("sample photo bytes");
        var req = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/api/upload")
        {
            Content = new ByteArrayContent(payload)
        };
        req.Headers.Add("X-Bridge-Token", token);
        req.Headers.Add("X-File-Name", Uri.EscapeDataString("IMG_9999.JPG"));
        req.Headers.Add("X-Duplicate-Mode", "keep_both");

        var uploadResp = await http.SendAsync(req);
        uploadResp.EnsureSuccessStatusCode();
        Assert.NotNull(received);
        Assert.Equal(DuplicatePolicy.KeepBoth, received!.OverrideDuplicatePolicy);
    }
}
