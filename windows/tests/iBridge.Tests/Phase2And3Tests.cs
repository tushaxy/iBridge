using System.Net;
using System.Security.Cryptography;
using iBridge.AppleDevice;
using iBridge.Core.Errors;
using iBridge.Core.Models;
using iBridge.Data;
using iBridge.Data.Repositories;
using iBridge.Discovery;
using iBridge.Protocol;
using iBridge.Protocol.Security;
using iBridge.Transfer;
using Microsoft.Data.Sqlite;
using Xunit;

namespace iBridge.Tests;

public sealed class Phase2And3Tests : IDisposable
{
    private readonly string _tempRoot;

    public Phase2And3Tests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "iBridgeP23_" + Guid.NewGuid().ToString("N"));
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

    private sealed class TempCatalogProvider : IDeviceCatalogProvider
    {
        private readonly Dictionary<string, byte[]> _blobs = new();
        private readonly List<RemoteFileItem> _items = new();

        public string DeviceId => "ios-test-device";

        public void AddFile(RemoteFileItem item, byte[] content)
        {
            _items.Add(item);
            _blobs[item.ItemId] = content;
        }

        public DeviceInfoResponse GetDeviceInfo() => new(
            DeviceId,
            "Test iPhone 15",
            "iPhone16,1",
            "18.2",
            256_000_000_000,
            120_000_000_000,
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
            Task.FromResult<Stream>(new MemoryStream(_blobs[itemId], writable: false));

        public Task<string> ComputeItemSha256Async(string itemId, CancellationToken ct) =>
            Task.FromResult(Convert.ToHexStringLower(SHA256.HashData(_blobs[itemId])));
    }

    [Fact]
    public void MdnsPacketCodec_BuildsAndParsesServiceAnnouncement()
    {
        var txt = new Dictionary<string, string>
        {
            ["device_id"] = "dev-99",
            ["name"] = "Elena's iPhone",
            ["model"] = "iPhone 16 Pro",
            ["ios_ver"] = "18.1",
            ["fp_prefix"] = "abcd1234"
        };
        var packet = MdnsPacketCodec.BuildServiceAnnouncement(
            "Elenas-iPhone",
            "elenas-iphone.local",
            51822,
            IPAddress.Parse("192.168.1.42"),
            txt);

        var parsed = MdnsPacketCodec.TryParseAnnouncement(packet);
        Assert.NotNull(parsed);
        Assert.Equal((ushort)51822, parsed!.Port);
        Assert.Equal(IPAddress.Parse("192.168.1.42"), parsed.Address);
        Assert.Equal("dev-99", parsed.TxtProperties["device_id"]);
        Assert.Equal("Elena's iPhone", parsed.TxtProperties["name"]);
    }

    [Fact]
    public async Task TlsPairingAndTransfer_RejectsWrongPinAndUnauthorizedClient_AndTransfersWithSha256()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "ibridge.db"));
        db.Migrate();
        var deviceRepo = new DeviceRepository(db);
        var transferRepo = new TransferRepository(db);

        using var serverCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "server.pfx"), "iPhone-Test");
        using var clientCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "client.pfx"), "Windows-Test");
        using var rogueCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_tempRoot, "rogue.pfx"), "Rogue-PC");

        var catalog = new TempCatalogProvider();
        var fileBytes = RandomNumberGenerator.GetBytes(1_500_000); // 1.5 MB (> 1 chunk)
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(fileBytes));
        var item = new RemoteFileItem
        {
            ItemId = "photo-1",
            DeviceId = catalog.DeviceId,
            Category = DataCategory.Photos,
            FileName = "IMG_日本語_001.jpg",
            RelativePath = "2026/05/IMG_日本語_001.jpg",
            MimeType = "image/jpeg",
            SizeBytes = fileBytes.Length,
            CreatedUtc = DateTimeOffset.UtcNow.AddDays(-2),
            ModifiedUtc = DateTimeOffset.UtcNow.AddDays(-2),
            Sha256 = expectedSha
        };
        catalog.AddFile(item, fileBytes);

        const string pin = "482913";
        await using var server = new IBridgeProtocolServer(serverCert, catalog, () => pin);
        server.Start();

        var discovered = new DiscoveredDevice
        {
            DeviceId = catalog.DeviceId,
            DeviceName = "Test iPhone 15",
            ConnectionMode = ConnectionMode.WirelessWifi,
            ConnectionState = DeviceConnectionState.PairingRequired,
            IpAddress = "127.0.0.1",
            Port = server.ListeningPort
        };

        // 1. Unauthorized client before pairing must fail
        var rogueRepo = new DeviceRepository(db);
        await Assert.ThrowsAsync<IBridgeException>(() =>
            IBridgeDeviceClient.ConnectAuthenticatedAsync(discovered, rogueRepo, rogueCert));

        // 2. Wrong PIN must fail
        var pairingService = new PairingService(deviceRepo, clientCert, "win-client-1", "TestPC");
        var challenge = await pairingService.BeginPairingAsync(discovered);
        await Assert.ThrowsAsync<IBridgeException>(() =>
            pairingService.CompletePairingAsync(discovered, "000000", challenge.ChallengeId));

        // 3. Correct PIN succeeds
        var paired = await pairingService.CompletePairingAsync(discovered, pin, challenge.ChallengeId);
        Assert.True(paired.IsTrusted);

        // 4. Authenticated transfer over TLS 1.3 succeeds and passes SHA-256
        await using var client = await IBridgeDeviceClient.ConnectAuthenticatedAsync(discovered, deviceRepo, clientCert);
        var info = await client.GetDeviceInfoAsync();
        Assert.Equal("Test iPhone 15", info.DeviceName);

        var destRoot = Path.Combine(_tempRoot, "Dest");
        var settings = new TransferSettings
        {
            DestinationRoot = destRoot,
            OrganizationMode = FolderOrganizationMode.ByCategory,
            ChunkSizeBytes = 256 * 1024
        };

        var engine = new ResumableTransferEngine(transferRepo);
        var txId = "tx-tls-1";
        transferRepo.UpsertTransferItem(new TransferManifest
        {
            TransferId = txId,
            DeviceId = catalog.DeviceId,
            ItemId = item.ItemId,
            Category = item.Category,
            FileName = item.FileName,
            OriginalSize = item.SizeBytes,
            CompressionMode = CompressionMode.Original,
            Sha256 = expectedSha,
            Status = TransferStatus.Transferring
        });
        var destPath = new DestinationOrganizer().ResolveTargetPath(settings, info.DeviceName, item, false);
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
        var partPath = destPath + ".ibridge.part";

        await using (var partFs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            partFs.SetLength(fileBytes.Length);
            await client.StartAndStreamFileAsync(
                new StartTransferRequest(txId, item.ItemId, 256 * 1024, 0, []),
                async (hdr, chunk) =>
                {
                    partFs.Position = hdr.Offset;
                    await partFs.WriteAsync(chunk);
                    transferRepo.RecordVerifiedChunk(txId, hdr.ChunkIndex, hdr.Offset, hdr.Length, hdr.ChunkSha256);
                });
        }

        Assert.Equal(fileBytes.Length, new FileInfo(partPath).Length);
        var actualSha = DestinationOrganizer.ComputeFileSha256(partPath);
        Assert.Equal(expectedSha, actualSha);
    }

    [Fact]
    public async Task ResumableTransferEngine_ResumesFromVerifiedChunks_AndDetectsCorruption()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "resume.db"));
        db.Migrate();
        var repo = new TransferRepository(db);
        var engine = new ResumableTransferEngine(repo);

        var data = RandomNumberGenerator.GetBytes(600_000);
        var expectedSha = Convert.ToHexStringLower(SHA256.HashData(data));
        var item = new RemoteFileItem
        {
            ItemId = "vid-1",
            DeviceId = "dev-1",
            Category = DataCategory.Videos,
            FileName = "clip.mov",
            SizeBytes = data.Length,
            CreatedUtc = DateTimeOffset.UtcNow,
            ModifiedUtc = DateTimeOffset.UtcNow
        };
        var settings = new TransferSettings
        {
            DestinationRoot = Path.Combine(_tempRoot, "Out"),
            ChunkSizeBytes = 128 * 1024,
            MaxRetryCount = 0
        };

        int callsAttempt1 = 0;
        await Assert.ThrowsAsync<IBridgeException>(() => engine.TransferFileWithIdAsync(
            "tx-resume-1",
            (offset, len, _) =>
            {
                callsAttempt1++;
                if (callsAttempt1 == 3)
                    throw new IOException("Simulated Wi-Fi drop");
                return Task.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)offset, len));
            },
            item,
            expectedSha,
            settings,
            "My iPhone"));

        // Chunks 0 and 1 should already be verified in SQLite!
        var verified = repo.GetVerifiedChunkIndices("tx-resume-1");
        Assert.Equal([0, 1], verified);

        int callsAttempt2 = 0;
        var completed = await engine.TransferFileWithIdAsync(
            "tx-resume-1",
            (offset, len, _) =>
            {
                callsAttempt2++;
                return Task.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)offset, len));
            },
            item,
            expectedSha,
            settings,
            "My iPhone");

        Assert.Equal(TransferStatus.Completed, completed.Status);
        // 600,000 / 131,072 = 5 chunks total; chunks 0 & 1 skipped -> only 3 chunk reads!
        Assert.Equal(3, callsAttempt2);
        Assert.True(File.Exists(completed.DestinationPath));
        Assert.False(File.Exists(completed.DestinationPath + ".ibridge.part"));
        Assert.Equal(expectedSha, DestinationOrganizer.ComputeFileSha256(completed.DestinationPath!));
    }

    [Fact]
    public async Task ResumableTransferEngine_RejectsCorruptedFile_AndDoesNotPromotePart()
    {
        var db = new IBridgeDatabase(Path.Combine(_tempRoot, "corrupt.db"));
        db.Migrate();
        var engine = new ResumableTransferEngine(new TransferRepository(db));

        var data = RandomNumberGenerator.GetBytes(100_000);
        var wrongSha = new string('0', 64);
        var item = new RemoteFileItem
        {
            ItemId = "doc-bad",
            DeviceId = "dev-1",
            Category = DataCategory.Documents,
            FileName = "report.pdf",
            SizeBytes = data.Length,
            CreatedUtc = DateTimeOffset.UtcNow,
            ModifiedUtc = DateTimeOffset.UtcNow
        };
        var settings = new TransferSettings { DestinationRoot = Path.Combine(_tempRoot, "CorruptOut") };

        var ex = await Assert.ThrowsAsync<IBridgeException>(() => engine.TransferFileAsync(
            (off, len, _) => Task.FromResult<ReadOnlyMemory<byte>>(data.AsMemory((int)off, len)),
            item,
            wrongSha,
            settings,
            "iPhone"));

        Assert.Equal(IBridgeErrorCode.IntegrityVerificationFailed, ex.Error.Code);
        var expectedDest = new DestinationOrganizer().ResolveTargetPath(settings, "iPhone", item, false);
        Assert.False(File.Exists(expectedDest));
    }

    [Fact]
    public void DestinationOrganizer_EnforcesDuplicatePolicies_AndFolderModes()
    {
        var organizer = new DestinationOrganizer();
        var settings = new TransferSettings
        {
            DestinationRoot = Path.Combine(_tempRoot, "Org"),
            OrganizationMode = FolderOrganizationMode.ByCategory
        };
        var item = new RemoteFileItem
        {
            ItemId = "wa-1",
            DeviceId = "dev",
            Category = DataCategory.WhatsAppMedia,
            FileName = "photo.jpg",
            MimeType = "image/jpeg",
            SizeBytes = 10,
            CreatedUtc = DateTimeOffset.UtcNow,
            ModifiedUtc = DateTimeOffset.UtcNow
        };

        var target = organizer.ResolveTargetPath(settings, "My iPhone", item, false);
        Assert.Contains(Path.Combine("WhatsApp", "Images"), target);

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        File.WriteAllBytes(target, [1, 2, 3]);

        var (_, skip) = organizer.ApplyDuplicatePolicy(target, null, DuplicatePolicy.Skip);
        Assert.True(skip);

        var (renamed, skipRename) = organizer.ApplyDuplicatePolicy(target, null, DuplicatePolicy.RenameAutomatically);
        Assert.False(skipRename);
        Assert.EndsWith("photo (1).jpg", renamed);
    }

    [Fact]
    public void AppleBackupInspector_DetectsEncryptedBackup_AndQueriesUnencryptedManifest()
    {
        var encDir = Path.Combine(_tempRoot, "EncryptedBackup");
        Directory.CreateDirectory(encDir);
        File.WriteAllText(Path.Combine(encDir, "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>Device Name</key><string>Locked iPhone</string>
              <key>Product Type</key><string>iPhone15,2</string>
              <key>Product Version</key><string>18.0</string>
            </dict></plist>
            """);
        File.WriteAllText(Path.Combine(encDir, "Manifest.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>IsEncrypted</key><true/>
            </dict></plist>
            """);

        var summary = AppleBackupInspector.InspectBackupDirectory(encDir);
        Assert.True(summary.IsEncrypted);
        var ex = Assert.Throws<IBridgeException>(() =>
            AppleBackupInspector.QueryDomainFiles(encDir, "AppDomainGroup-group.net.whatsapp.WhatsApp.shared"));
        Assert.Equal(IBridgeErrorCode.EncryptedBackupRequiresPassphrase, ex.Error.Code);

        // Unencrypted backup test
        var openDir = Path.Combine(_tempRoot, "OpenBackup");
        Directory.CreateDirectory(Path.Combine(openDir, "ab"));
        File.WriteAllText(Path.Combine(openDir, "Info.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>Device Name</key><string>Open iPhone</string>
            </dict></plist>
            """);
        File.WriteAllText(Path.Combine(openDir, "Manifest.plist"), """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0"><dict>
              <key>IsEncrypted</key><false/>
            </dict></plist>
            """);
        var fileId = "ab" + new string('1', 38);
        File.WriteAllText(Path.Combine(openDir, "ab", fileId), "media-blob");

        using (var conn = new SqliteConnection($"Data Source={Path.Combine(openDir, "Manifest.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE Files (fileID TEXT PRIMARY KEY, domain TEXT, relativePath TEXT, flags INTEGER, file BLOB);
                INSERT INTO Files VALUES ($id, 'CameraRollDomain', 'Media/DCIM/100APPLE/IMG_0001.JPG', 1, X'00');
                """;
            cmd.Parameters.AddWithValue("$id", fileId);
            cmd.ExecuteNonQuery();
        }

        var entries = AppleBackupInspector.QueryDomainFiles(openDir, "CameraRollDomain");
        Assert.Single(entries);
        Assert.Equal("Media/DCIM/100APPLE/IMG_0001.JPG", entries[0].RelativePath);
    }

    [Fact]
    public void UsbmuxdParser_ParsesAppleDeviceListPlist()
    {
        const string samplePlist = """
            <?xml version="1.0" encoding="UTF-8"?>
            <plist version="1.0">
            <dict>
                <key>DeviceList</key>
                <array>
                    <dict>
                        <key>DeviceID</key><integer>42</integer>
                        <key>MessageType</key><string>Attached</string>
                        <key>Properties</key>
                        <dict>
                            <key>ConnectionType</key><string>USB</string>
                            <key>DeviceID</key><integer>42</integer>
                            <key>ProductID</key><integer>4776</integer>
                            <key>SerialNumber</key><string>0000813000123456</string>
                        </dict>
                    </dict>
                </array>
            </dict>
            </plist>
            """;

        var list = AppleMobileDeviceDetector.ParseDeviceListPlist(samplePlist);
        Assert.Single(list);
        Assert.Equal(42, list[0].DeviceMuxId);
        Assert.Equal("0000813000123456", list[0].SerialNumber);
    }
}
