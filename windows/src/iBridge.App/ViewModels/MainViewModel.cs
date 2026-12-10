using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using CommunityToolkit.Mvvm.ComponentModel;
using iBridge.AppleDevice;
using iBridge.Compression;
using iBridge.Core.Errors;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using iBridge.Data;
using iBridge.Data.Repositories;
using iBridge.Discovery;
using iBridge.Protocol;
using iBridge.Protocol.Security;
using iBridge.Transfer;

namespace iBridge.App.ViewModels;

public sealed partial class SelectableFileRow : ObservableObject
{
    public RemoteFileItem Item { get; }

    [ObservableProperty]
    private bool _isSelected;

    public SelectableFileRow(RemoteFileItem item)
    {
        Item = item;
    }

    public string FileName => Item.FileName;
    public string FolderDisplay => string.IsNullOrWhiteSpace(Item.RelativePath) ? Item.SourceApp : Item.RelativePath;
    public string CategoryName => Item.Category.ToString();
    public string SizeFormatted => FormatBytes(Item.SizeBytes);
    public string CreatedFormatted => Item.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string DimensionsFormatted => Item.Width is > 0 && Item.Height is > 0
        ? $"{Item.Width}×{Item.Height}"
        : Item.SourceApp;

    public static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double val = Math.Max(0, bytes);
        int idx = 0;
        while (val >= 1024 && idx < units.Length - 1)
        {
            val /= 1024;
            idx++;
        }
        return idx == 0 ? $"{bytes} B" : $"{val:F2} {units[idx]}";
    }
}

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly IBridgeDatabase _db;
    private readonly DeviceRepository _deviceRepo;
    private readonly TransferRepository _transferRepo;
    private readonly BackupRepository _backupRepo;
    private readonly SettingsRepository _settingsRepo;
    private X509Certificate2? _identityCert;
    private readonly MdnsDiscoveryService _mdnsDiscovery;
    private PairingService? _pairingService;
    private readonly IntelligentCompressionEngine _compressionEngine = new();
    private readonly ResumableTransferEngine _transferEngine;
    private readonly BackupManager _backupManager;
    private readonly WifiWebBridgeServer _webBridge;
    private readonly Action<Action> _uiDispatch;
    private readonly SemaphoreSlim _webUploadGate = new(2, 2);
    private readonly string _appDataDir;

    private CancellationTokenSource? _activeTransferCts;

    [ObservableProperty] private string _statusBanner = "Ready. Connect your iPhone via USB or start Instant Wi-Fi Share (no iPhone app needed).";
    [ObservableProperty] private string _appleDriverStatus = "Checking Apple Mobile Device Service...";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNotBusy))]
    private bool _isBusy;
    public bool IsNotBusy => !IsBusy;

    // Instant Wi-Fi Web Bridge (No iPhone app or App Store required)
    [ObservableProperty] private bool _isWebBridgeRunning;
    [ObservableProperty] private string _webBridgeUrl = "Not started";
    [ObservableProperty] private string _webBridgePin = "------";

    // Live Windows-style progress bar state
    [ObservableProperty] private bool _isActivityBarVisible;
    [ObservableProperty] private bool _isProgressIndeterminate;
    [ObservableProperty] private double _transferProgressPercent;
    [ObservableProperty] private string _transferHeadline = string.Empty;
    [ObservableProperty] private string _transferDetailsLabel = string.Empty;
    [ObservableProperty] private string _mediaSelectionSummary = "0 items selected";
    [ObservableProperty] private string _filesSelectionSummary = "0 items selected";

    // Dashboard metrics
    [ObservableProperty] private string _connectedDeviceName = "No iPhone Connected";
    [ObservableProperty] private string _connectionTypeLabel = "Idle";
    [ObservableProperty] private string _lastConnectionLabel = "Never";
    [ObservableProperty] private string _totalTransferredLabel = "0 B";
    [ObservableProperty] private string _totalSavedLabel = "0 B";
    [ObservableProperty] private int _completedTransfersCount;

    // Compression & single-output settings
    [ObservableProperty] private TransferOutputPreference _outputPreference = TransferOutputPreference.CompressedOnly;
    [ObservableProperty] private CompressionMode _selectedCompressionMode = CompressionMode.Smart;
    [ObservableProperty] private double _smartQualityPercent = 90;
    [ObservableProperty] private ImageOutputFormat _selectedImageFormat = ImageOutputFormat.PreserveOriginal;
    [ObservableProperty] private VideoOutputCodec _selectedVideoCodec = VideoOutputCodec.PreserveOriginal;
    [ObservableProperty] private bool _preserveExifMetadata = true;
    [ObservableProperty] private bool _preserveTimestamps = true;
    [ObservableProperty] private string _compressionEstimateSummary = "Select local sample files to calculate a real compression estimate.";

    // Destination & settings
    [ObservableProperty] private string _destinationRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "iBridge");
    [ObservableProperty] private FolderOrganizationMode _organizationMode = FolderOrganizationMode.ByCategory;
    [ObservableProperty] private DuplicatePolicy _duplicatePolicy = DuplicatePolicy.Skip;
    [ObservableProperty] private int _maxConcurrentTransfers = 4;
    [ObservableProperty] private string _selectedTheme = "System";

    // Active device & WhatsApp
    [ObservableProperty] private DiscoveredDevice? _activeDevice;
    [ObservableProperty] private string _whatsAppStatusText = "Use One-Click Apple Backup Sync or select an exported WhatsApp folder / .zip.";

    // Search & filter state
    [ObservableProperty] private string _mediaSearchQuery = string.Empty;
    [ObservableProperty] private int _mediaCategoryFilterIndex;
    [ObservableProperty] private string _filesSearchQuery = string.Empty;

    public ObservableCollection<DiscoveredDevice> DiscoveredDevices { get; } = [];
    public ObservableCollection<PairedDeviceRecord> PairedDevices { get; } = [];
    public ObservableCollection<CategorySummary> Categories { get; } = [];
    public ObservableCollection<SelectableFileRow> MediaItems { get; } = [];
    public ObservableCollection<SelectableFileRow> FilteredMediaItems { get; } = [];
    public ObservableCollection<SelectableFileRow> FileItems { get; } = [];
    public ObservableCollection<SelectableFileRow> FilteredFileItems { get; } = [];
    public ObservableCollection<TransferManifest> TransferHistory { get; } = [];
    public ObservableCollection<BackupRecord> Backups { get; } = [];
    public ObservableCollection<AppleBackupSummary> AppleBackups { get; } = [];
    public ObservableCollection<string> WhatsAppGuideSteps { get; } = new(WhatsAppExportProcessor.GetGuidedAcquisitionSteps());

    public MainViewModel(Action<Action>? uiDispatch = null)
    {
        _uiDispatch = uiDispatch ?? (a => a());
        _appDataDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "iBridge");
        Directory.CreateDirectory(_appDataDir);

        _db = new IBridgeDatabase(Path.Combine(_appDataDir, "ibridge.db"));
        _deviceRepo = new DeviceRepository(_db);
        _transferRepo = new TransferRepository(_db);
        _backupRepo = new BackupRepository(_db);
        _settingsRepo = new SettingsRepository(_db);

        _mdnsDiscovery = new MdnsDiscoveryService(_deviceRepo);
        _mdnsDiscovery.DevicesChanged += (_, list) => UpdateDiscoveredList(list);

        _transferEngine = new ResumableTransferEngine(_transferRepo, new DestinationOrganizer(), _compressionEngine);
        _backupManager = new BackupManager(_backupRepo);
        _webBridge = new WifiWebBridgeServer(HandleWebBridgeUploadAsync, null, CheckWebBridgeDuplicates);
    }

    public async Task InitializeAsync()
    {
        await Task.Run(() =>
        {
            _db.Migrate();
            _identityCert = PairingCrypto.CreateOrLoadDeviceIdentity(Path.Combine(_appDataDir, "windows_identity.pfx"));
            var clientId = _settingsRepo.GetSetting("client_device_id");
            if (string.IsNullOrWhiteSpace(clientId))
            {
                clientId = Guid.NewGuid().ToString("N");
                _settingsRepo.SetSetting("client_device_id", clientId);
            }
            _pairingService = new PairingService(_deviceRepo, _identityCert, clientId, Environment.MachineName);
            LoadPersistedStateOnBackground();
        }).ConfigureAwait(false);

        try
        {
            await _mdnsDiscovery.StartAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _uiDispatch(() => StatusBanner = $"mDNS listener unavailable ({ex.Message}); USB and Wi-Fi Share remain available.");
        }

        await RefreshDevicesAndBackupsAsync().ConfigureAwait(false);
    }

    public async Task RefreshDevicesAndBackupsAsync()
    {
        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = true;
            TransferHeadline = "Scanning USB & local Wi-Fi devices...";
            TransferDetailsLabel = "Checking Apple Mobile Device Service, Windows Portable Devices, and Apple backups";
            StatusBanner = "Scanning for connected iPhones...";
        });

        try
        {
            var driverDiag = AppleMobileDeviceDetector.CheckServiceStatus();
            var usbDevices = await AppleMobileDeviceDetector.ListUsbDevicesAsync().ConfigureAwait(false);
            var wpdDevices = WpdIphoneProvider.DiscoverAppleWpdDevices();
            var merged = new List<DiscoveredDevice>(_mdnsDiscovery.GetCurrentDevices());

            foreach (var wpd in wpdDevices)
            {
                merged.Add(new DiscoveredDevice
                {
                    DeviceId = $"wpd:{wpd.PnpDeviceId}",
                    DeviceName = $"{wpd.FriendlyName} (USB)",
                    ModelName = string.IsNullOrWhiteSpace(wpd.Description) ? "Apple iPhone (USB)" : wpd.Description,
                    ConnectionMode = ConnectionMode.WiredUsb,
                    ConnectionState = DeviceConnectionState.Connected,
                    UsbSerial = wpd.PnpDeviceId,
                    IsPaired = true,
                    Capabilities = new DeviceCapabilities
                    {
                        SupportsUsbCompanionTunnel = driverDiag.IsUsbmuxdReachable,
                        SupportsAppleMobileBackup = driverDiag.IsUsbmuxdReachable,
                        PhotosAuthorized = true
                    }
                });
            }

            foreach (var usb in usbDevices)
            {
                if (wpdDevices.Count > 0) break;
                merged.Add(new DiscoveredDevice
                {
                    DeviceId = $"usb:{usb.SerialNumber}",
                    DeviceName = $"iPhone (USB {usb.SerialNumber[..Math.Min(6, usb.SerialNumber.Length)]})",
                    ModelName = $"Product 0x{usb.ProductId:X4}",
                    ConnectionMode = ConnectionMode.WiredUsb,
                    ConnectionState = DeviceConnectionState.Discovered,
                    UsbSerial = usb.SerialNumber,
                    Capabilities = new DeviceCapabilities
                    {
                        SupportsUsbCompanionTunnel = true,
                        SupportsAppleMobileBackup = driverDiag.IsUsbmuxdReachable
                    }
                });
            }

            UpdateDiscoveredList(merged);

            var foundBackups = new List<AppleBackupSummary>();
            foreach (var dir in AppleBackupInspector.DiscoverStandardBackupDirectories())
            {
                try
                {
                    foundBackups.Add(AppleBackupInspector.InspectBackupDirectory(dir));
                }
                catch { }
            }

            var firstWpd = merged.FirstOrDefault(d => d.DeviceId.StartsWith("wpd:", StringComparison.Ordinal));
            _uiDispatch(() =>
            {
                AppleDriverStatus = driverDiag.DiagnosticSummary;
                AppleBackups.Clear();
                foreach (var b in foundBackups) AppleBackups.Add(b);
                if (firstWpd is not null)
                {
                    ActiveDevice = firstWpd;
                    ConnectedDeviceName = firstWpd.DeviceName;
                    ConnectionTypeLabel = "Wired USB (Direct WPD — No PIN Needed)";
                    LastConnectionLabel = DateTimeOffset.Now.ToString("g");
                }
            });

            if (firstWpd is not null)
            {
                await LoadCatalogFromDeviceAsync(firstWpd).ConfigureAwait(false);
            }
            else
            {
                await ScanBackupFilesIntoExplorerAsync(foundBackups).ConfigureAwait(false);
            }
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
                IsActivityBarVisible = false;
            });
        }
    }

    public async Task ScanBackupFilesIntoExplorerAsync(IReadOnlyList<AppleBackupSummary>? backups = null)
    {
        var list = backups ?? AppleBackups.ToList();
        var discoveredFiles = await Task.Run(() =>
        {
            var items = new List<RemoteFileItem>();
            foreach (var b in list.Where(x => !x.IsEncrypted))
            {
                try
                {
                    items.AddRange(WhatsAppBackupExtractor.DiscoverBackupUserFiles(b.BackupFolderPath, b.UniqueIdentifier));
                }
                catch { }
            }
            return items;
        }).ConfigureAwait(false);

        _uiDispatch(() =>
        {
            foreach (var f in discoveredFiles)
            {
                if (FileItems.All(existing => existing.Item.ItemId != f.ItemId))
                {
                    FileItems.Add(CreateTrackedRow(f, isMedia: false));
                }
            }
            UpdateSelectionSummaries();
        });
    }

    public async Task<PairingSessionResult> BeginPairingAsync(DiscoveredDevice device)
    {
        if (_pairingService is null) throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected, "Initializing...");
        _uiDispatch(() => StatusBanner = $"Initiating TLS pairing with {device.DeviceName}...");
        return await _pairingService.BeginPairingAsync(device).ConfigureAwait(false);
    }

    public async Task CompletePairingAsync(DiscoveredDevice device, string challengeId, string pin)
    {
        if (_pairingService is null) throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected, "Initializing...");
        var paired = await _pairingService.CompletePairingAsync(device, pin, challengeId).ConfigureAwait(false);
        var connectedDev = device with { IsPaired = true, ConnectionState = DeviceConnectionState.Connected };
        _uiDispatch(() =>
        {
            ActiveDevice = connectedDev;
            ConnectedDeviceName = paired.DeviceName;
            ConnectionTypeLabel = device.ConnectionMode == ConnectionMode.WiredUsb ? "Wired USB" : "Local Wi-Fi (TLS 1.3)";
            LastConnectionLabel = DateTimeOffset.Now.ToString("g");
            StatusBanner = $"Paired securely with {paired.DeviceName}.";
            LoadPersistedState();
        });
        await LoadCatalogFromDeviceAsync(connectedDev).ConfigureAwait(false);
    }

    public async Task LoadCatalogFromDeviceAsync(DiscoveredDevice device)
    {
        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = true;
            TransferHeadline = $"Reading items from {device.DeviceName}...";
            TransferDetailsLabel = "Enumerating accessible photos, videos, and files";
            StatusBanner = $"Scanning {device.DeviceName}...";
        });

        try
        {
            if (device.DeviceId.StartsWith("wpd:", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(device.UsbSerial))
            {
                var snapshot = await Task.Run(() =>
                    WpdIphoneProvider.EnumerateAllObjects(device.UsbSerial, device.DeviceId, maxItems: 5000))
                    .ConfigureAwait(false);

                var discoveredFiles = await Task.Run(() =>
                {
                    var all = new List<RemoteFileItem>();
                    all.AddRange(snapshot.FileItems);
                    try
                    {
                        all.AddRange(AppleAfcFileSharingProvider.EnumerateSharedAppFiles(device.DeviceId, maxFiles: 5000));
                    }
                    catch (Exception ex)
                    {
                        App.LogCrash("AFC EnumerateSharedAppFiles", ex);
                    }
                    foreach (var b in AppleBackups.Where(x => !x.IsEncrypted))
                    {
                        try
                        {
                            all.AddRange(WhatsAppBackupExtractor.DiscoverBackupUserFiles(b.BackupFolderPath, b.UniqueIdentifier));
                        }
                        catch { }
                    }
                    return all;
                }).ConfigureAwait(false);

                _uiDispatch(() =>
                {
                    ActiveDevice = device;
                    ConnectedDeviceName = device.DeviceName;
                    ConnectionTypeLabel = "Wired USB (Direct WPD + App File Sharing)";
                    LastConnectionLabel = DateTimeOffset.Now.ToString("g");
                    MediaItems.Clear();
                    foreach (var m in snapshot.MediaItems) MediaItems.Add(CreateTrackedRow(m, isMedia: true));
                    FileItems.Clear();
                    foreach (var f in discoveredFiles) FileItems.Add(CreateTrackedRow(f, isMedia: false));
                    ApplyMediaFilter();
                    ApplyFilesFilter();
                    UpdateSelectionSummaries();
                    StatusBanner = $"Ready: {MediaItems.Count} photos/videos and {FileItems.Count} files (including shared app folders like Chrome) found on {device.DeviceName}.";
                });
                return;
            }

            await using var client = await IBridgeDeviceClient.ConnectAuthenticatedAsync(device, _deviceRepo, _identityCert!, CancellationToken.None).ConfigureAwait(false);
            var info = await client.GetDeviceInfoAsync().ConfigureAwait(false);
            var cats = await client.ListCategoriesAsync().ConfigureAwait(false);
            var loadedMedia = new List<SelectableFileRow>();
            var loadedFiles = new List<SelectableFileRow>();

            foreach (var cat in cats.Where(c => c.ItemCount > 0))
            {
                var isMedia = cat.Category is DataCategory.Photos or DataCategory.Videos or DataCategory.Screenshots or DataCategory.ScreenRecordings;
                int offset = 0;
                const int pageSize = 500;
                while (offset < cat.ItemCount)
                {
                    var itemsResp = await client.ListItemsAsync(new ListItemsRequest(cat.Category, offset, pageSize)).ConfigureAwait(false);
                    if (itemsResp.Items.Count == 0) break;
                    foreach (var item in itemsResp.Items)
                    {
                        var row = CreateTrackedRow(item, isMedia);
                        if (isMedia) loadedMedia.Add(row); else loadedFiles.Add(row);
                    }
                    offset += itemsResp.Items.Count;
                }
            }

            _uiDispatch(() =>
            {
                ConnectedDeviceName = info.DeviceName;
                ConnectionTypeLabel = "Local Wi-Fi (TLS 1.3)";
                LastConnectionLabel = DateTimeOffset.Now.ToString("g");
                Categories.Clear();
                foreach (var c in cats) Categories.Add(c);
                MediaItems.Clear();
                foreach (var m in loadedMedia) MediaItems.Add(m);
                FileItems.Clear();
                foreach (var f in loadedFiles) FileItems.Add(f);
                ApplyMediaFilter();
                ApplyFilesFilter();
                UpdateSelectionSummaries();
                StatusBanner = $"Loaded {MediaItems.Count} media items and {FileItems.Count} files from {info.DeviceName}.";
            });
        }
        catch (IBridgeException ex)
        {
            _uiDispatch(() => StatusBanner = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}");
        }
        catch (Exception ex)
        {
            App.LogCrash("LoadCatalogFromDeviceAsync", ex);
            _uiDispatch(() => StatusBanner = $"Could not load device catalog: {ex.Message}");
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
                IsActivityBarVisible = false;
            });
        }
    }

    public sealed record DuplicateBatchReport(
        IReadOnlyList<RemoteFileItem> AllSelected,
        IReadOnlyList<(RemoteFileItem Item, TransferRepository.PreviousTransferMatch Match)> PreviouslyTransferred,
        IReadOnlyList<RemoteFileItem> NewOnly);

    public DuplicateBatchReport AnalyzeSelectionForPreviousTransfers(IEnumerable<SelectableFileRow> rows)
    {
        var selected = rows.Where(r => r.IsSelected).Select(r => r.Item).ToList();
        if (selected.Count == 0)
        {
            return new DuplicateBatchReport(selected, [], []);
        }

        var queryList = selected.Select(i => (i.ItemId, i.FileName, i.SizeBytes, i.Sha256)).ToList();
        var dbMatches = _transferRepo.FindCompletedMatches(queryList);

        var settings = BuildCurrentTransferSettings();
        var organizer = new DestinationOrganizer();
        var deviceName = ActiveDevice?.DeviceName ?? "iPhone";

        var dupList = new List<(RemoteFileItem, TransferRepository.PreviousTransferMatch)>();
        var newList = new List<RemoteFileItem>();

        foreach (var item in selected)
        {
            if (dbMatches.TryGetValue(item.ItemId, out var match))
            {
                dupList.Add((item, match));
                continue;
            }

            // Also check disk directly in case files were copied earlier outside this DB.
            var origCandidate = organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: false);
            var optCandidate = organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: true);
            var existingOnDisk = File.Exists(origCandidate) ? origCandidate : (File.Exists(optCandidate) ? optCandidate : null);

            if (existingOnDisk is not null)
            {
                dupList.Add((item, new TransferRepository.PreviousTransferMatch(item.FileName, item.SizeBytes, null, existingOnDisk)));
            }
            else
            {
                newList.Add(item);
            }
        }

        return new DuplicateBatchReport(selected, dupList, newList);
    }

    public Task TransferSelectedAsync(IEnumerable<SelectableFileRow> rows, bool forceOriginalFormat = false) =>
        TransferItemsAsync(rows.Where(r => r.IsSelected).Select(r => r.Item).ToList(), forceOriginalFormat, null);

    public async Task TransferItemsAsync(
        IReadOnlyList<RemoteFileItem> selected,
        bool forceOriginalFormat = false,
        DuplicatePolicy? overrideDuplicatePolicy = null)
    {
        if (selected.Count == 0)
        {
            _uiDispatch(() => StatusBanner = "Select at least one item first, then click Transfer Selected.");
            return;
        }

        _activeTransferCts?.Dispose();
        _activeTransferCts = new CancellationTokenSource();
        var ct = _activeTransferCts.Token;

        var totalBytes = Math.Max(1L, selected.Sum(i => Math.Max(0L, i.SizeBytes)));
        var sw = Stopwatch.StartNew();

        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = false;
            TransferProgressPercent = 0;
            TransferHeadline = $"Starting transfer of {selected.Count} item(s)...";
            TransferDetailsLabel = $"0 B / {SelectableFileRow.FormatBytes(totalBytes)}";
            StatusBanner = $"Transferring {selected.Count} selected item(s) to {DestinationRoot}...";
        });

        try
        {
            var settings = BuildCurrentTransferSettings();
            if (overrideDuplicatePolicy is not null)
            {
                settings = settings with { DuplicatePolicy = overrideDuplicatePolicy.Value };
            }
            if (forceOriginalFormat)
            {
                settings = settings with
                {
                    Compression = settings.Compression with
                    {
                        Mode = CompressionMode.Original,
                        KeepOriginalCopyAlongsideOptimized = false
                    }
                };
            }
            var organizer = new DestinationOrganizer();
            var deviceName = ActiveDevice?.DeviceName ?? "iPhone";

            var afcItems = selected.Where(i => i.ItemId.StartsWith("afc:", StringComparison.Ordinal)).ToList();
            var backupItems = selected.Where(i => i.ItemId.StartsWith("bkpfile:", StringComparison.Ordinal)).ToList();
            var wpdItems = selected.Where(i => !i.ItemId.StartsWith("afc:", StringComparison.Ordinal) &&
                !i.ItemId.StartsWith("bkpfile:", StringComparison.Ordinal) &&
                ActiveDevice is not null && ActiveDevice.DeviceId.StartsWith("wpd:", StringComparison.Ordinal)).ToList();
            var wifiItems = selected.Where(i => !i.ItemId.StartsWith("afc:", StringComparison.Ordinal) &&
                !i.ItemId.StartsWith("bkpfile:", StringComparison.Ordinal) &&
                (ActiveDevice is null || !ActiveDevice.DeviceId.StartsWith("wpd:", StringComparison.Ordinal))).ToList();

            long completedBytes = 0;
            int completedCount = 0;
            int failedCount = 0;

            if (afcItems.Count > 0)
            {
                await Task.Run(() =>
                {
                    using var afcSession = AppleAfcFileSharingProvider.OpenBatchSession()
                        ?? throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected, "Apple Mobile Device USB session unavailable.");

                    foreach (var afcItem in afcItems)
                    {
                        ct.ThrowIfCancellationRequested();
                        var payload = afcItem.ItemId["afc:".Length..];
                        var sep = payload.IndexOf('|');
                        if (sep <= 0) continue;
                        var bundleId = payload[..sep];
                        var afcPath = payload[(sep + 1)..];
                        var txId = $"afc_{Guid.NewGuid():N}";

                        try
                        {
                            var orgSettings = settings with
                            {
                                OrganizationMode = FolderOrganizationMode.KeepOriginalStructure,
                                Compression = settings.Compression with { Mode = CompressionMode.Original }
                            };
                            var candidate = organizer.ResolveTargetPath(orgSettings, deviceName, afcItem, isOptimizedCopy: false);
                            var (finalPath, skip) = organizer.ApplyDuplicatePolicy(candidate, null, settings.DuplicatePolicy);
                            if (skip)
                            {
                                Interlocked.Add(ref completedBytes, afcItem.SizeBytes);
                                var d = Interlocked.Increment(ref completedCount);
                                ReportLiveProgress(afcItem.FileName, d, selected.Count, Interlocked.Read(ref completedBytes), totalBytes, sw.Elapsed);
                                continue;
                            }

                            long prev = 0;
                            var (written, sha) = afcSession.CopyFile(bundleId, afcPath, finalPath, bytesSoFar =>
                            {
                                var delta = bytesSoFar - prev;
                                if (delta >= 256 * 1024)
                                {
                                    prev = bytesSoFar;
                                    var cur = Interlocked.Add(ref completedBytes, delta);
                                    ReportLiveProgress(afcItem.FileName, Volatile.Read(ref completedCount), selected.Count, cur, totalBytes, sw.Elapsed);
                                }
                            }, ct);

                            if (written > prev) Interlocked.Add(ref completedBytes, written - prev);
                            var manifest = new TransferManifest
                            {
                                TransferId = txId,
                                DeviceId = afcItem.DeviceId,
                                ItemId = afcItem.ItemId,
                                Category = afcItem.Category,
                                FileName = afcItem.FileName,
                                RelativeSourcePath = afcItem.RelativePath,
                                OriginalSize = written,
                                TransferredSize = written,
                                CompressionMode = CompressionMode.Original,
                                Sha256 = sha,
                                Status = TransferStatus.Completed,
                                DestinationPath = finalPath,
                                CompletedUtc = DateTimeOffset.UtcNow
                            };
                            _transferRepo.UpsertTransferItem(manifest);
                            _transferRepo.RecordHistory(manifest, deviceName);
                            var doneNow = Interlocked.Increment(ref completedCount);
                            ReportLiveProgress(afcItem.FileName, doneNow, selected.Count, Interlocked.Read(ref completedBytes), totalBytes, sw.Elapsed);
                            AddHistoryEntryThrottled(manifest);
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failedCount);
                            App.LogCrash($"AFC transfer failed for {afcItem.FileName}", ex);
                            var failManifest = new TransferManifest
                            {
                                TransferId = txId,
                                DeviceId = afcItem.DeviceId,
                                ItemId = afcItem.ItemId,
                                Category = afcItem.Category,
                                FileName = afcItem.FileName,
                                OriginalSize = afcItem.SizeBytes,
                                CompressionMode = CompressionMode.Original,
                                Status = TransferStatus.Failed,
                                ErrorMessage = ex.Message
                            };
                            _transferRepo.UpsertTransferItem(failManifest);
                            AddHistoryEntryThrottled(failManifest);
                        }
                    }
                }, ct).ConfigureAwait(false);
            }

            if (wpdItems.Count > 0 && ActiveDevice is not null && !string.IsNullOrWhiteSpace(ActiveDevice.UsbSerial))
            {
                failedCount += await TransferWpdFastBatchAsync(
                    ActiveDevice.UsbSerial,
                    deviceName,
                    wpdItems,
                    settings,
                    organizer,
                    totalBytes,
                    selected.Count,
                    sw,
                    bytesDelta => Interlocked.Add(ref completedBytes, bytesDelta),
                    () => Interlocked.Increment(ref completedCount),
                    () => (Interlocked.Read(ref completedBytes), Volatile.Read(ref completedCount)),
                    ct).ConfigureAwait(false);
            }

            foreach (var bItem in backupItems)
            {
                ct.ThrowIfCancellationRequested();
                var srcPath = bItem.ItemId["bkpfile:".Length..];
                var sha = DestinationOrganizer.ComputeFileSha256(srcPath);
                var manifest = await _transferEngine.TransferFileWithIdAsync(
                    $"bkp_{Guid.NewGuid():N}",
                    async (off, len, token) =>
                    {
                        var buf = new byte[len];
                        await using var fs = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                        fs.Position = off;
                        var r = await fs.ReadAsync(buf.AsMemory(0, len), token).ConfigureAwait(false);
                        return buf.AsMemory(0, r);
                    },
                    bItem,
                    sha,
                    settings,
                    deviceName,
                    ct).ConfigureAwait(false);

                Interlocked.Add(ref completedBytes, bItem.SizeBytes);
                var doneNow = Interlocked.Increment(ref completedCount);
                ReportLiveProgress(bItem.FileName, doneNow, selected.Count, Interlocked.Read(ref completedBytes), totalBytes, sw.Elapsed);
                _uiDispatch(() => TransferHistory.Insert(0, manifest));
            }

            if (wifiItems.Count > 0)
            {
                if (ActiveDevice is null)
                {
                    throw new IBridgeException(IBridgeErrorCode.DeviceNotDetected);
                }

                failedCount += await TransferWifiFastBatchAsync(
                    ActiveDevice,
                    deviceName,
                    wifiItems,
                    settings,
                    organizer,
                    totalBytes,
                    selected.Count,
                    sw,
                    bytesDelta => Interlocked.Add(ref completedBytes, bytesDelta),
                    () => Interlocked.Increment(ref completedCount),
                    () => (Interlocked.Read(ref completedBytes), Volatile.Read(ref completedCount)),
                    ct).ConfigureAwait(false);
            }

            _uiDispatch(() =>
            {
                TransferProgressPercent = 100;
                RefreshStatisticsOnly();
                StatusBanner = failedCount == 0
                    ? $"Completed transfer of {completedCount} item(s) in {sw.Elapsed.TotalSeconds:F1}s to {DestinationRoot}."
                    : $"Transferred {completedCount} item(s) with {failedCount} failed (unlock iPhone screen & check Transfers tab for details).";
            });
        }
        catch (OperationCanceledException)
        {
            _uiDispatch(() => StatusBanner = "Transfer cancelled. Any completed files remain verified in destination.");
        }
        catch (IBridgeException ex)
        {
            _uiDispatch(() => StatusBanner = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}");
        }
        catch (Exception ex)
        {
            App.LogCrash("TransferSelectedAsync", ex);
            _uiDispatch(() => StatusBanner = $"Transfer stopped safely: {ex.Message}");
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
                IsActivityBarVisible = false;
            });
        }
    }

    private async Task<int> TransferWpdFastBatchAsync(
        string pnpId,
        string deviceName,
        IReadOnlyList<RemoteFileItem> wpdItems,
        TransferSettings settings,
        DestinationOrganizer organizer,
        long totalBytes,
        int totalCount,
        Stopwatch sw,
        Action<long> addCompletedBytes,
        Func<int> incrementDone,
        Func<(long Bytes, int Count)> getCounters,
        CancellationToken ct)
    {
        bool useCompression = settings.Compression.Mode != CompressionMode.Original;
        bool keepBoth = settings.Compression.KeepOriginalCopyAlongsideOptimized;
        int failedCount = 0;

        var stageRoot = Path.Combine(settings.DestinationRoot, ".ibridge_stage");
        var channel = Channel.CreateBounded<(RemoteFileItem Item, string TempOrFinalPath, string Sha256, bool AlreadyAtFinal)>(
            new BoundedChannelOptions(4) { SingleWriter = true });

        var usbReaderTask = Task.Run(async () =>
        {
            try
            {
                using var wpdSession = WpdIphoneProvider.OpenTransferSession(pnpId);
                foreach (var item in wpdItems)
                {
                    ct.ThrowIfCancellationRequested();
                    var txId = $"wpd_{Guid.NewGuid():N}";

                    try
                    {
                        if (!useCompression || keepBoth)
                        {
                            var candidateOrig = organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: false);
                            var (finalOrig, skip) = organizer.ApplyDuplicatePolicy(candidateOrig, item.Sha256, settings.DuplicatePolicy);
                            if (skip)
                            {
                                addCompletedBytes(item.SizeBytes);
                                var done = incrementDone();
                                ReportLiveProgress(item.FileName, done, totalCount, getCounters().Bytes, totalBytes, sw.Elapsed);
                                continue;
                            }

                            long prevReported = 0;
                            var (written, sha) = wpdSession.StreamObjectToFile(item.ItemId, finalOrig, bytesSoFar =>
                            {
                                var delta = bytesSoFar - prevReported;
                                if (delta >= 256 * 1024)
                                {
                                    prevReported = bytesSoFar;
                                    addCompletedBytes(delta);
                                    var cur = getCounters();
                                    ReportLiveProgress(item.FileName, cur.Count, totalCount, cur.Bytes, totalBytes, sw.Elapsed);
                                }
                            }, ct);

                            var tailDelta = written - prevReported;
                            if (tailDelta > 0) addCompletedBytes(tailDelta);
                            await channel.Writer.WriteAsync((item with { SizeBytes = written, Sha256 = sha }, finalOrig, sha, true), ct)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            Directory.CreateDirectory(stageRoot);
                            var tempFile = Path.Combine(stageRoot, $"{txId}_{SafePathValidator.SanitizeFileName(item.FileName)}");

                            long prevReported = 0;
                            var (written, sha) = wpdSession.StreamObjectToFile(item.ItemId, tempFile, bytesSoFar =>
                            {
                                var delta = bytesSoFar - prevReported;
                                if (delta >= 256 * 1024)
                                {
                                    prevReported = bytesSoFar;
                                    addCompletedBytes(delta);
                                    var cur = getCounters();
                                    ReportLiveProgress(item.FileName, cur.Count, totalCount, cur.Bytes, totalBytes, sw.Elapsed);
                                }
                            }, ct);

                            var tailDelta = written - prevReported;
                            if (tailDelta > 0) addCompletedBytes(tailDelta);
                            await channel.Writer.WriteAsync((item with { SizeBytes = written, Sha256 = sha }, tempFile, sha, false), ct)
                                .ConfigureAwait(false);
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref failedCount);
                        App.LogCrash($"USB read failed for {item.FileName}", ex);
                        var failManifest = new TransferManifest
                        {
                            TransferId = txId,
                            DeviceId = item.DeviceId,
                            ItemId = item.ItemId,
                            Category = item.Category,
                            FileName = item.FileName,
                            OriginalSize = item.SizeBytes,
                            CompressionMode = settings.Compression.Mode,
                            Status = TransferStatus.Failed,
                            ErrorMessage = ex.Message
                        };
                        _transferRepo.UpsertTransferItem(failManifest);
                        AddHistoryEntryThrottled(failManifest);
                    }
                }
            }
            finally
            {
                channel.Writer.Complete();
            }
        }, ct);

        var processorTask = RunCompressionStageConsumerAsync(
            channel.Reader,
            "wpd",
            deviceName,
            settings,
            organizer,
            useCompression,
            keepBoth,
            totalBytes,
            totalCount,
            sw,
            incrementDone,
            getCounters,
            () => Interlocked.Increment(ref failedCount),
            ct);

        await Task.WhenAll(usbReaderTask, processorTask).ConfigureAwait(false);
        try { if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, recursive: true); } catch { }
        return failedCount;
    }

    private async Task<int> TransferWifiFastBatchAsync(
        DiscoveredDevice device,
        string deviceName,
        IReadOnlyList<RemoteFileItem> wifiItems,
        TransferSettings settings,
        DestinationOrganizer organizer,
        long totalBytes,
        int totalCount,
        Stopwatch sw,
        Action<long> addCompletedBytes,
        Func<int> incrementDone,
        Func<(long Bytes, int Count)> getCounters,
        CancellationToken ct)
    {
        bool useCompression = settings.Compression.Mode != CompressionMode.Original;
        bool keepBoth = settings.Compression.KeepOriginalCopyAlongsideOptimized;
        int failedCount = 0;

        var stageRoot = Path.Combine(settings.DestinationRoot, ".ibridge_stage");
        Directory.CreateDirectory(stageRoot);
        var channel = Channel.CreateBounded<(RemoteFileItem Item, string TempOrFinalPath, string Sha256, bool AlreadyAtFinal)>(
            new BoundedChannelOptions(6));

        var workQueue = new ConcurrentQueue<RemoteFileItem>(wifiItems);
        int streamConcurrency = Math.Clamp(settings.MaxConcurrentTransfers, 1, Math.Min(3, wifiItems.Count));
        int chunkSize = Math.Max(settings.ChunkSizeBytes, 1024 * 1024);

        var wifiReaderTask = Task.Run(async () =>
        {
            try
            {
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, streamConcurrency),
                    new ParallelOptions { MaxDegreeOfParallelism = streamConcurrency, CancellationToken = ct },
                    async (_, token) =>
                    {
                        IBridgeDeviceClient? client = null;
                        try
                        {
                            while (workQueue.TryDequeue(out var item))
                            {
                                token.ThrowIfCancellationRequested();
                                var txId = $"wifi_{Guid.NewGuid():N}";
                                string? partPath = null;
                                string? finalDestPath = null;
                                bool keepAtFinal = !useCompression || keepBoth;

                                try
                                {
                                    if (keepAtFinal)
                                    {
                                        var candidateOrig = organizer.ResolveTargetPath(settings, deviceName, item, isOptimizedCopy: false);
                                        var (finalOrig, skip) = organizer.ApplyDuplicatePolicy(candidateOrig, item.Sha256, settings.DuplicatePolicy);
                                        if (skip)
                                        {
                                            addCompletedBytes(item.SizeBytes);
                                            var done = incrementDone();
                                            ReportLiveProgress(item.FileName, done, totalCount, getCounters().Bytes, totalBytes, sw.Elapsed);
                                            continue;
                                        }

                                        Directory.CreateDirectory(Path.GetDirectoryName(finalOrig)!);
                                        finalDestPath = finalOrig;
                                        partPath = finalOrig + $".{txId[..12]}.ibridge.part";
                                    }
                                    else
                                    {
                                        partPath = Path.Combine(stageRoot, $"{txId}_{SafePathValidator.SanitizeFileName(item.FileName)}");
                                    }

                                    string serverSha = item.Sha256 ?? string.Empty;
                                    long writtenBytes = 0;
                                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                                    for (int attempt = 0; attempt < 2; attempt++)
                                    {
                                        try
                                        {
                                            client ??= await IBridgeDeviceClient.ConnectAuthenticatedAsync(
                                                device, _deviceRepo, _identityCert!, token).ConfigureAwait(false);

                                            writtenBytes = 0;
                                            _ = hasher.GetHashAndReset();
                                            await using var fs = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true);
                                            var startResp = await client.StartAndStreamFileAsync(
                                                new StartTransferRequest(txId, item.ItemId, chunkSize, 0, []),
                                                async (hdr, chunk) =>
                                                {
                                                    if (hdr.Offset != fs.Position) fs.Position = hdr.Offset;
                                                    await fs.WriteAsync(chunk, token).ConfigureAwait(false);
                                                    hasher.AppendData(chunk.Span);
                                                    writtenBytes += chunk.Length;
                                                    if (!string.IsNullOrEmpty(hdr.FileSha256)) serverSha = hdr.FileSha256;

                                                    addCompletedBytes(chunk.Length);
                                                    var cur = getCounters();
                                                    ReportLiveProgress(item.FileName, cur.Count, totalCount, cur.Bytes, totalBytes, sw.Elapsed);
                                                },
                                                token).ConfigureAwait(false);

                                            await fs.FlushAsync(token).ConfigureAwait(false);
                                            if (string.IsNullOrEmpty(serverSha)) serverSha = startResp.FileSha256;
                                            break;
                                        }
                                        catch (Exception ex) when (attempt == 0 &&
                                            ex is IOException or System.Net.Sockets.SocketException or IBridgeException { Error.Code: IBridgeErrorCode.TransferInterrupted or IBridgeErrorCode.ConnectionTimeout })
                                        {
                                            if (writtenBytes > 0) addCompletedBytes(-writtenBytes);
                                            if (client is not null)
                                            {
                                                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
                                                client = null;
                                            }
                                            await Task.Delay(250, token).ConfigureAwait(false);
                                        }
                                    }

                                    var actualSha = Convert.ToHexStringLower(hasher.GetHashAndReset());
                                    if (!string.IsNullOrWhiteSpace(serverSha) &&
                                        !string.Equals(actualSha, serverSha, StringComparison.OrdinalIgnoreCase))
                                    {
                                        throw new IBridgeException(IBridgeErrorCode.IntegrityVerificationFailed, item.FileName);
                                    }

                                    var outputPath = partPath;
                                    if (keepAtFinal && finalDestPath is not null)
                                    {
                                        File.Move(partPath, finalDestPath, overwrite: true);
                                        outputPath = finalDestPath;
                                        partPath = null;
                                    }

                                    await channel.Writer.WriteAsync(
                                        (item with { SizeBytes = writtenBytes > 0 ? writtenBytes : item.SizeBytes, Sha256 = actualSha },
                                         outputPath,
                                         actualSha,
                                         keepAtFinal),
                                        token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) { throw; }
                                catch (Exception ex)
                                {
                                    if (partPath is not null && File.Exists(partPath))
                                    {
                                        try { File.Delete(partPath); } catch { }
                                    }
                                    Interlocked.Increment(ref failedCount);
                                    App.LogCrash($"Wi-Fi transfer failed for {item.FileName}", ex);
                                    var failManifest = new TransferManifest
                                    {
                                        TransferId = txId,
                                        DeviceId = item.DeviceId,
                                        ItemId = item.ItemId,
                                        Category = item.Category,
                                        FileName = item.FileName,
                                        OriginalSize = item.SizeBytes,
                                        CompressionMode = settings.Compression.Mode,
                                        Status = TransferStatus.Failed,
                                        ErrorMessage = ex.Message
                                    };
                                    _transferRepo.UpsertTransferItem(failManifest);
                                    AddHistoryEntryThrottled(failManifest);
                                }
                            }
                        }
                        finally
                        {
                            if (client is not null)
                            {
                                try { await client.DisposeAsync().ConfigureAwait(false); } catch { }
                            }
                        }
                    }).ConfigureAwait(false);
            }
            finally
            {
                channel.Writer.Complete();
            }
        }, ct);

        var processorTask = RunCompressionStageConsumerAsync(
            channel.Reader,
            "wifi",
            deviceName,
            settings,
            organizer,
            useCompression,
            keepBoth,
            totalBytes,
            totalCount,
            sw,
            incrementDone,
            getCounters,
            () => Interlocked.Increment(ref failedCount),
            ct);

        await Task.WhenAll(wifiReaderTask, processorTask).ConfigureAwait(false);
        try { if (Directory.Exists(stageRoot)) Directory.Delete(stageRoot, recursive: true); } catch { }
        return failedCount;
    }

    private Task RunCompressionStageConsumerAsync(
        ChannelReader<(RemoteFileItem Item, string TempOrFinalPath, string Sha256, bool AlreadyAtFinal)> reader,
        string prefix,
        string deviceName,
        TransferSettings settings,
        DestinationOrganizer organizer,
        bool useCompression,
        bool keepBoth,
        long totalBytes,
        int totalCount,
        Stopwatch sw,
        Func<int> incrementDone,
        Func<(long Bytes, int Count)> getCounters,
        Action incrementFailed,
        CancellationToken ct)
    {
        var workers = Math.Clamp(Environment.ProcessorCount / 2, 1, 2);
        return Parallel.ForEachAsync(
            reader.ReadAllAsync(ct),
            new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct },
            async (work, token) =>
            {
                var txId = $"{prefix}_{Guid.NewGuid():N}";
                string? destPath = work.TempOrFinalPath;
                string? optPath = null;
                long? compSize = null;
                string? optSha = null;

                try
                {
                    if (useCompression && !work.Item.CompressionDisabled)
                    {
                        var candidateOpt = organizer.ResolveTargetPath(settings, deviceName, work.Item, isOptimizedCopy: true);
                        var (finalOpt, skipOpt) = organizer.ApplyDuplicatePolicy(candidateOpt, work.Sha256, settings.DuplicatePolicy);
                        if (!skipOpt)
                        {
                            var res = await _compressionEngine.ProcessFileAsync(
                                work.TempOrFinalPath,
                                Path.GetDirectoryName(finalOpt)!,
                                Path.GetFileName(finalOpt),
                                settings.Compression,
                                token).ConfigureAwait(false);
                            optPath = res.OutputPath;
                            compSize = res.OutputSizeBytes;
                            optSha = res.OutputSha256;
                        }
                        else
                        {
                            optPath = finalOpt;
                            compSize = File.Exists(finalOpt) ? new FileInfo(finalOpt).Length : work.Item.SizeBytes;
                        }

                        if (!keepBoth)
                        {
                            destPath = optPath;
                        }
                    }

                    var manifest = new TransferManifest
                    {
                        TransferId = txId,
                        DeviceId = work.Item.DeviceId,
                        ItemId = work.Item.ItemId,
                        Category = work.Item.Category,
                        FileName = work.Item.FileName,
                        RelativeSourcePath = work.Item.RelativePath,
                        OriginalSize = work.Item.SizeBytes,
                        TransferredSize = work.Item.SizeBytes,
                        CompressedSize = compSize,
                        CompressionMode = settings.Compression.Mode,
                        QualitySetting = settings.Compression.Mode == CompressionMode.Smart ? settings.Compression.ImageQuality : null,
                        Sha256 = work.Sha256,
                        OptimizedSha256 = optSha,
                        ChunkSize = settings.ChunkSizeBytes,
                        Status = TransferStatus.Completed,
                        DestinationPath = destPath,
                        OptimizedDestinationPath = optPath,
                        CompletedUtc = DateTimeOffset.UtcNow
                    };

                    _transferRepo.UpsertTransferItem(manifest);
                    _transferRepo.RecordHistory(manifest, deviceName);

                    var done = incrementDone();
                    ReportLiveProgress(work.Item.FileName, done, totalCount, getCounters().Bytes, totalBytes, sw.Elapsed);
                    AddHistoryEntryThrottled(manifest);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    incrementFailed();
                    App.LogCrash($"Processing failed for {work.Item.FileName}", ex);
                    var failManifest = new TransferManifest
                    {
                        TransferId = txId,
                        DeviceId = work.Item.DeviceId,
                        ItemId = work.Item.ItemId,
                        Category = work.Item.Category,
                        FileName = work.Item.FileName,
                        OriginalSize = work.Item.SizeBytes,
                        CompressionMode = settings.Compression.Mode,
                        Status = TransferStatus.Failed,
                        ErrorMessage = ex.Message
                    };
                    _transferRepo.UpsertTransferItem(failManifest);
                    AddHistoryEntryThrottled(failManifest);
                }
                finally
                {
                    if (!work.AlreadyAtFinal && File.Exists(work.TempOrFinalPath))
                    {
                        try { File.Delete(work.TempOrFinalPath); } catch { }
                    }
                }
            });
    }

    private void AddHistoryEntryThrottled(TransferManifest manifest)
    {
        _uiDispatch(() =>
        {
            TransferHistory.Insert(0, manifest);
            while (TransferHistory.Count > 200)
            {
                TransferHistory.RemoveAt(TransferHistory.Count - 1);
            }
        });
    }

    private DateTime _lastUiProgressTick = DateTime.MinValue;
    private DateTime _speedWindowStartUtc = DateTime.MinValue;
    private long _speedWindowStartBytes;
    private double _rollingBps;
    private readonly object _progressRateGate = new();

    private void ReportLiveProgress(string fileName, int doneCount, int totalCount, long bytesDone, long totalBytes, TimeSpan elapsed)
    {
        var now = DateTime.UtcNow;
        double bps;
        lock (_progressRateGate)
        {
            if (doneCount < totalCount && (now - _lastUiProgressTick).TotalMilliseconds < 100)
            {
                return;
            }
            _lastUiProgressTick = now;

            if (_speedWindowStartUtc == DateTime.MinValue || bytesDone < _speedWindowStartBytes)
            {
                _speedWindowStartUtc = now;
                _speedWindowStartBytes = bytesDone;
                _rollingBps = bytesDone / Math.Max(0.25, elapsed.TotalSeconds);
            }
            else
            {
                var windowSec = (now - _speedWindowStartUtc).TotalSeconds;
                if (windowSec >= 1.2)
                {
                    var instBps = Math.Max(0, bytesDone - _speedWindowStartBytes) / windowSec;
                    _rollingBps = _rollingBps > 0 ? (_rollingBps * 0.4 + instBps * 0.6) : instBps;
                    _speedWindowStartUtc = now;
                    _speedWindowStartBytes = bytesDone;
                }
                else if (_rollingBps <= 0)
                {
                    _rollingBps = bytesDone / Math.Max(0.25, elapsed.TotalSeconds);
                }
            }
            bps = _rollingBps;
        }

        var pct = totalBytes > 0 ? Math.Clamp(bytesDone * 100.0 / totalBytes, 0, 100) : 0;
        var remBytes = Math.Max(0, totalBytes - bytesDone);
        var eta = bps > 1024 ? TimeSpan.FromSeconds(remBytes / bps) : TimeSpan.Zero;

        _uiDispatch(() =>
        {
            TransferProgressPercent = pct;
            TransferHeadline = $"Transferring {Math.Min(doneCount + 1, totalCount)} of {totalCount} — {fileName} ({pct:F0}%)";
            TransferDetailsLabel = $"{SelectableFileRow.FormatBytes(bytesDone)} / {SelectableFileRow.FormatBytes(totalBytes)}  •  {SelectableFileRow.FormatBytes((long)bps)}/s  •  ETA {eta:mm\\:ss}";
        });
    }

    public void CancelActiveTransfer()
    {
        _activeTransferCts?.Cancel();
        _uiDispatch(() => StatusBanner = "Cancelling transfer...");
    }

    public async Task SyncWholeWhatsAppFromAppleBackupAsync()
    {
        var unencrypted = AppleBackups.FirstOrDefault(b => !b.IsEncrypted);
        if (unencrypted is null)
        {
            var encrypted = AppleBackups.FirstOrDefault(b => b.IsEncrypted);
            _uiDispatch(() =>
            {
                WhatsAppStatusText = encrypted is not null
                    ? $"Detected Apple backup '{encrypted.DeviceName}', but it is encrypted. Create an unencrypted backup in iTunes (uncheck 'Encrypt local backup') so iBridge can sync WhatsApp in one click."
                    : "No local Apple backup found yet. Click 'Open iTunes to Back Up iPhone' (uncheck 'Encrypt local backup'), then click Sync Whole WhatsApp Backup again.";
                StatusBanner = WhatsAppStatusText;
            });
            return;
        }

        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = false;
            TransferProgressPercent = 0;
            TransferHeadline = "Syncing whole WhatsApp backup from Apple Backup...";
            TransferDetailsLabel = unencrypted.BackupFolderPath;
        });

        try
        {
            var progress = new Progress<WhatsAppSyncProgress>(p =>
            {
                _uiDispatch(() =>
                {
                    TransferProgressPercent = p.Total > 0 ? (p.Completed * 100.0 / p.Total) : 0;
                    TransferHeadline = $"Syncing WhatsApp ({p.Completed} / {p.Total}) — {p.CurrentFile}";
                });
            });

            var result = await WhatsAppBackupExtractor.SyncWholeWhatsAppFromAppleBackupAsync(
                unencrypted.BackupFolderPath,
                DestinationRoot,
                unencrypted.DeviceName,
                DuplicatePolicy,
                progress).ConfigureAwait(false);

            _uiDispatch(() =>
            {
                WhatsAppStatusText = result.SummaryMessage;
                StatusBanner = result.SummaryMessage;
            });
        }
        catch (IBridgeException ex)
        {
            _uiDispatch(() =>
            {
                WhatsAppStatusText = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}";
                StatusBanner = WhatsAppStatusText;
            });
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsActivityBarVisible = false;
            });
        }
    }

    public async Task SyncWhatsAppExportsFolderAsync(string folderPath)
    {
        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = true;
            TransferHeadline = "Syncing WhatsApp exports folder...";
        });

        try
        {
            var deviceName = ActiveDevice?.DeviceName ?? "iPhone";
            var result = await WhatsAppBackupExtractor.SyncWhatsAppExportsFolderAsync(
                folderPath, DestinationRoot, deviceName, DuplicatePolicy).ConfigureAwait(false);

            _uiDispatch(() =>
            {
                WhatsAppStatusText = result.SummaryMessage;
                StatusBanner = result.SummaryMessage;
            });
        }
        catch (IBridgeException ex)
        {
            _uiDispatch(() => WhatsAppStatusText = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}");
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
                IsActivityBarVisible = false;
            });
        }
    }

    public async Task ImportWhatsAppZipAsync(string zipPath)
    {
        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = true;
            TransferHeadline = $"Importing {Path.GetFileName(zipPath)}...";
        });

        try
        {
            var deviceName = ActiveDevice?.DeviceName ?? "iPhone";
            var result = await WhatsAppExportProcessor.ImportExportZipAsync(
                zipPath, DestinationRoot, deviceName, DuplicatePolicy).ConfigureAwait(false);
            var msg = $"Imported {result.ImportedFilesCount} files ({SelectableFileRow.FormatBytes(result.TotalBytesImported)}) to {result.OutputDirectory}." +
                (result.ChatSummary is not null
                    ? $" Parsed {result.ChatSummary.MessageCount} messages from {result.ChatSummary.Participants.Count} participant(s)."
                    : string.Empty);

            _uiDispatch(() =>
            {
                WhatsAppStatusText = msg;
                StatusBanner = msg;
            });
        }
        catch (IBridgeException ex)
        {
            _uiDispatch(() => WhatsAppStatusText = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}");
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
                IsActivityBarVisible = false;
            });
        }
    }

    public async Task EstimateSampleCompressionAsync(IReadOnlyList<string> filePaths)
    {
        if (filePaths.Count == 0) return;
        _uiDispatch(() =>
        {
            IsBusy = true;
            CompressionEstimateSummary = "Measuring real compression ratio on sample files...";
        });
        try
        {
            long total = filePaths.Where(File.Exists).Sum(f => new FileInfo(f).Length);
            var est = await _compressionEngine.EstimateAsync(filePaths, total, BuildCompressionOptions()).ConfigureAwait(false);
            _uiDispatch(() =>
            {
                CompressionEstimateSummary =
                    $"Original: {SelectableFileRow.FormatBytes(est.OriginalSizeBytes)}  |  " +
                    $"Estimated: {SelectableFileRow.FormatBytes(est.EstimatedCompressedSizeBytes)}  |  " +
                    $"Est. Savings: {SelectableFileRow.FormatBytes(est.EstimatedSavingsBytes)} ({est.EstimatedSavingsPercent}%)  |  " +
                    $"Quality: {est.QualitySetting}%  |  Format: {est.TargetFormatLabel}";
            });
        }
        finally
        {
            _uiDispatch(() => IsBusy = false);
        }
    }

    public async Task CreateLocalBackupAsync(string sourceFolder)
    {
        _uiDispatch(() =>
        {
            IsBusy = true;
            IsActivityBarVisible = true;
            IsProgressIndeterminate = true;
            TransferHeadline = "Creating SHA-256 verified iBridge backup...";
        });
        try
        {
            var backupsDir = Path.Combine(DestinationRoot, "Backups");
            var record = await _backupManager.CreateFileBackupAsync(
                sourceFolder,
                backupsDir,
                ActiveDevice?.DeviceId ?? "local-import",
                ActiveDevice?.DeviceName ?? "iPhone").ConfigureAwait(false);
            _uiDispatch(() =>
            {
                Backups.Insert(0, record);
                StatusBanner = $"Backup {record.BackupId} created ({record.FileCount} files, SHA-256 verified).";
            });
        }
        catch (IBridgeException ex)
        {
            _uiDispatch(() => StatusBanner = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}");
        }
        catch (Exception ex)
        {
            App.LogCrash("LoadCatalogFromDeviceAsync", ex);
            _uiDispatch(() => StatusBanner = $"Could not load device catalog: {ex.Message}");
        }
        finally
        {
            _uiDispatch(() =>
            {
                IsBusy = false;
                IsProgressIndeterminate = false;
                IsActivityBarVisible = false;
            });
        }
    }

    private bool _suppressSelectionSummary;

    public void SetAllSelected(ObservableCollection<SelectableFileRow> rows, bool selected)
    {
        _suppressSelectionSummary = true;
        try
        {
            foreach (var r in rows) r.IsSelected = selected;
        }
        finally
        {
            _suppressSelectionSummary = false;
        }
        UpdateSelectionSummaries();
    }

    public void UpdateSelectionSummaries()
    {
        if (_suppressSelectionSummary) return;
        var mSel = MediaItems.Where(r => r.IsSelected).ToList();
        MediaSelectionSummary = $"{mSel.Count} of {MediaItems.Count} selected ({SelectableFileRow.FormatBytes(mSel.Sum(r => r.Item.SizeBytes))})";

        var fSel = FileItems.Where(r => r.IsSelected).ToList();
        FilesSelectionSummary = $"{fSel.Count} of {FileItems.Count} selected ({SelectableFileRow.FormatBytes(fSel.Sum(r => r.Item.SizeBytes))})";
    }

    private SelectableFileRow CreateTrackedRow(RemoteFileItem item, bool isMedia)
    {
        var row = new SelectableFileRow(item);
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SelectableFileRow.IsSelected))
            {
                UpdateSelectionSummaries();
            }
        };
        return row;
    }

    public void SaveSettings()
    {
        _settingsRepo.SetSetting("destination_root", DestinationRoot);
        _settingsRepo.SetSetting("organization_mode", OrganizationMode.ToString());
        _settingsRepo.SetSetting("duplicate_policy", DuplicatePolicy.ToString());
        _settingsRepo.SetSetting("output_preference", OutputPreference.ToString());
        _settingsRepo.SetSetting("max_concurrent", MaxConcurrentTransfers.ToString());
        _settingsRepo.SetSetting("theme", SelectedTheme);
        StatusBanner = "Settings saved locally.";
    }

    public CompressionOptions BuildCompressionOptions()
    {
        var effectiveMode = OutputPreference == TransferOutputPreference.OriginalOnly
            ? CompressionMode.Original
            : (SelectedCompressionMode == CompressionMode.Original ? CompressionMode.Smart : SelectedCompressionMode);

        return new CompressionOptions
        {
            Mode = effectiveMode,
            ImageQuality = (int)Math.Round(SmartQualityPercent),
            ImageFormat = SelectedImageFormat,
            VideoCodec = SelectedVideoCodec,
            PreserveExifMetadata = PreserveExifMetadata,
            PreserveOrientation = true,
            PreserveTimestamps = PreserveTimestamps,
            KeepOriginalCopyAlongsideOptimized = OutputPreference == TransferOutputPreference.KeepBoth
        };
    }

    public TransferSettings BuildCurrentTransferSettings() => new()
    {
        DestinationRoot = DestinationRoot,
        OrganizationMode = OrganizationMode,
        DuplicatePolicy = DuplicatePolicy,
        MaxConcurrentTransfers = Math.Clamp(MaxConcurrentTransfers, 1, 8),
        Compression = BuildCompressionOptions()
    };

    private void UpdateDiscoveredList(IReadOnlyList<DiscoveredDevice> list)
    {
        _uiDispatch(() =>
        {
            DiscoveredDevices.Clear();
            foreach (var d in list) DiscoveredDevices.Add(d);
        });
    }

    public void ApplyMediaFilter()
    {
        var query = MediaSearchQuery?.Trim() ?? string.Empty;
        FilteredMediaItems.Clear();
        foreach (var row in MediaItems)
        {
            bool catMatch = MediaCategoryFilterIndex switch
            {
                1 => row.Item.Category == DataCategory.Photos,
                2 => row.Item.Category == DataCategory.Videos,
                3 => row.Item.Category == DataCategory.Screenshots,
                _ => true
            };
            bool textMatch = string.IsNullOrEmpty(query) ||
                row.FileName.Contains(query, StringComparison.OrdinalIgnoreCase);
            if (catMatch && textMatch)
            {
                FilteredMediaItems.Add(row);
            }
        }
    }

    public void ApplyFilesFilter()
    {
        var query = FilesSearchQuery?.Trim() ?? string.Empty;
        FilteredFileItems.Clear();
        foreach (var row in FileItems)
        {
            if (string.IsNullOrEmpty(query) ||
                row.FileName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                row.FolderDisplay.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredFileItems.Add(row);
            }
        }
    }

    public async Task RetryFailedTransfersAsync()
    {
        var failedIds = TransferHistory
            .Where(t => t.Status == TransferStatus.Failed && !string.IsNullOrEmpty(t.ItemId))
            .Select(t => t.ItemId!)
            .ToHashSet(StringComparer.Ordinal);

        if (failedIds.Count == 0)
        {
            _uiDispatch(() => StatusBanner = "No failed transfers to retry.");
            return;
        }

        var retryMedia = MediaItems.Where(r => failedIds.Contains(r.Item.ItemId)).ToList();
        var retryFiles = FileItems.Where(r => failedIds.Contains(r.Item.ItemId)).ToList();

        if (retryMedia.Count == 0 && retryFiles.Count == 0)
        {
            _uiDispatch(() => StatusBanner = "Failed items are not in the active device list. Click Scan Now first, then retry.");
            return;
        }

        if (retryMedia.Count > 0)
        {
            SetAllSelected(MediaItems, false);
            foreach (var r in retryMedia) r.IsSelected = true;
            await TransferSelectedAsync(MediaItems).ConfigureAwait(false);
        }
        if (retryFiles.Count > 0)
        {
            SetAllSelected(FileItems, false);
            foreach (var r in retryFiles) r.IsSelected = true;
            await TransferSelectedAsync(FileItems, forceOriginalFormat: true).ConfigureAwait(false);
        }
    }

    private void LoadPersistedStateOnBackground()
    {
        var savedDest = _settingsRepo.GetSetting("destination_root");
        var hasOrg = Enum.TryParse<FolderOrganizationMode>(_settingsRepo.GetSetting("organization_mode"), out var org);
        var hasDup = Enum.TryParse<DuplicatePolicy>(_settingsRepo.GetSetting("duplicate_policy"), out var dup);
        var hasOut = Enum.TryParse<TransferOutputPreference>(_settingsRepo.GetSetting("output_preference"), out var outPref);
        var hasConc = int.TryParse(_settingsRepo.GetSetting("max_concurrent"), out var conc);
        var theme = _settingsRepo.GetSetting("theme");
        var paired = _deviceRepo.GetAllPairedDevices();
        var recent = _transferRepo.GetRecentTransfers(150);
        var backups = _backupRepo.GetBackups();
        var stats = _transferRepo.GetLifetimeStatistics();

        _uiDispatch(() =>
        {
            if (!string.IsNullOrWhiteSpace(savedDest)) DestinationRoot = savedDest;
            if (hasOrg) OrganizationMode = org;
            if (hasDup) DuplicatePolicy = dup;
            if (hasOut) OutputPreference = outPref;
            if (hasConc) MaxConcurrentTransfers = Math.Clamp(conc, 1, 8);
            if (!string.IsNullOrWhiteSpace(theme)) SelectedTheme = theme;

            PairedDevices.Clear();
            foreach (var p in paired) PairedDevices.Add(p);

            TransferHistory.Clear();
            foreach (var t in recent) TransferHistory.Add(t);

            Backups.Clear();
            foreach (var b in backups) Backups.Add(b);

            TotalTransferredLabel = SelectableFileRow.FormatBytes(stats.TotalTransferredBytes);
            TotalSavedLabel = SelectableFileRow.FormatBytes(stats.TotalSavedBytes);
            CompletedTransfersCount = stats.CompletedCount;
        });
    }

    private void RefreshStatisticsOnly()
    {
        var stats = _transferRepo.GetLifetimeStatistics();
        TotalTransferredLabel = SelectableFileRow.FormatBytes(stats.TotalTransferredBytes);
        TotalSavedLabel = SelectableFileRow.FormatBytes(stats.TotalSavedBytes);
        CompletedTransfersCount = stats.CompletedCount;
    }

    private void LoadPersistedState() => LoadPersistedStateOnBackground();

    public void StartWebBridge()
    {
        try
        {
            var url = _webBridge.Start(8787);
            _uiDispatch(() =>
            {
                IsWebBridgeRunning = true;
                WebBridgeUrl = url;
                WebBridgePin = _webBridge.Pin;
                StatusBanner = $"Wi-Fi Share active! Open {url} in iPhone Safari and enter PIN {_webBridge.Pin}.";
            });
        }
        catch (Exception ex)
        {
            App.LogCrash("StartWebBridge", ex);
            _uiDispatch(() => StatusBanner = $"Could not start Wi-Fi Share: {ex.Message}");
        }
    }

    public void StopWebBridge()
    {
        _webBridge.Stop();
        _uiDispatch(() =>
        {
            IsWebBridgeRunning = false;
            WebBridgeUrl = "Stopped";
            WebBridgePin = "------";
            StatusBanner = "Wi-Fi Share stopped.";
        });
    }

    private IReadOnlyList<string> CheckWebBridgeDuplicates(IReadOnlyList<WebBridgeDuplicateCheckItem> items)
    {
        var candidates = items.Select((x, idx) => ($"web_{idx}", x.FileName, x.SizeBytes, (string?)null)).ToList();
        var matches = _transferRepo.FindCompletedMatches(candidates);
        return items
            .Where((x, idx) => matches.ContainsKey($"web_{idx}"))
            .Select(x => x.FileName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private async Task HandleWebBridgeUploadAsync(WebBridgeUploadEvent upload, CancellationToken ct)
    {
        await _webUploadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var ext = Path.GetExtension(upload.FileName).ToLowerInvariant();
            var isImageOrVideo = ext is ".jpg" or ".jpeg" or ".png" or ".webp" or ".bmp" or ".heic" or ".heif" or ".mov" or ".mp4" or ".m4v";
            var category = ext switch
            {
                ".jpg" or ".jpeg" or ".heic" or ".heif" or ".webp" or ".bmp" => DataCategory.Photos,
                ".png" => DataCategory.Screenshots,
                ".mov" or ".mp4" or ".m4v" => DataCategory.Videos,
                ".pdf" => DataCategory.Pdfs,
                ".m4a" or ".mp3" or ".wav" or ".aac" or ".opus" => DataCategory.Audio,
                _ => DataCategory.Documents
            };

            var item = new RemoteFileItem
            {
                ItemId = $"web_{Guid.NewGuid():N}",
                DeviceId = "iphone-wifi-web",
                Category = category,
                FileName = upload.FileName,
                RelativePath = upload.FileName,
                SourceApp = "iPhone Safari Wi-Fi",
                SizeBytes = upload.SizeBytes,
                CreatedUtc = upload.LastModifiedUtc,
                ModifiedUtc = upload.LastModifiedUtc,
                Sha256 = upload.Sha256,
                CompressionDisabled = !isImageOrVideo
            };

            var settings = BuildCurrentTransferSettings();
            if (upload.OverrideDuplicatePolicy is not null)
            {
                settings = settings with { DuplicatePolicy = upload.OverrideDuplicatePolicy.Value };
            }
            if (!isImageOrVideo)
            {
                settings = settings with
                {
                    Compression = settings.Compression with
                    {
                        Mode = CompressionMode.Original,
                        KeepOriginalCopyAlongsideOptimized = false
                    }
                };
            }

            var manifest = await _transferEngine.TransferFileWithIdAsync(
                item.ItemId,
                async (off, len, token) =>
                {
                    var buf = new byte[len];
                    await using var fs = new FileStream(upload.StagingFilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true);
                    fs.Position = off;
                    var r = await fs.ReadAsync(buf.AsMemory(0, len), token).ConfigureAwait(false);
                    return buf.AsMemory(0, r);
                },
                item,
                upload.Sha256,
                settings,
                "iPhone (Wi-Fi)",
                ct).ConfigureAwait(false);

            AddHistoryEntryThrottled(manifest);
            _uiDispatch(() =>
            {
                RefreshStatisticsOnly();
                StatusBanner = $"Received '{upload.FileName}' over Wi-Fi ({SelectableFileRow.FormatBytes(upload.SizeBytes)})!";
            });
        }
        catch (Exception ex)
        {
            App.LogCrash($"HandleWebBridgeUploadAsync ({upload.FileName})", ex);
            _uiDispatch(() => StatusBanner = $"Wi-Fi receive error for {upload.FileName}: {ex.Message}");
        }
        finally
        {
            _webUploadGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _activeTransferCts?.Cancel();
        _activeTransferCts?.Dispose();
        await _webBridge.DisposeAsync().ConfigureAwait(false);
        await _mdnsDiscovery.DisposeAsync().ConfigureAwait(false);
        _identityCert?.Dispose();
    }
}
