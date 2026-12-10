using System.Diagnostics;
using iBridge.App.ViewModels;
using iBridge.Core.Errors;
using iBridge.Core.Interfaces;
using iBridge.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace iBridge.App;

public sealed partial class MainWindow : Window
{
    public MainViewModel ViewModel { get; }
    private PairingSessionResult? _pendingPairing;
    private DiscoveredDevice? _pendingPairDevice;
    private bool _syncingCombos;

    public MainWindow()
    {
        ViewModel = new MainViewModel(action => DispatcherQueue.TryEnqueue(() => action()));
        InitializeComponent();

        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);

        NavView.SelectedItem = NavView.MenuItems[0];
        SyncOutputPreferenceCombos();

        DispatcherQueue.TryEnqueue(() => _ = ViewModel.InitializeAsync());
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItemContainer is not NavigationViewItem item) return;
        var tag = item.Tag?.ToString();

        DashboardPanel.Visibility = tag == "dashboard" ? Visibility.Visible : Visibility.Collapsed;
        DevicesPanel.Visibility = tag == "devices" ? Visibility.Visible : Visibility.Collapsed;
        MediaPanel.Visibility = tag == "media" ? Visibility.Visible : Visibility.Collapsed;
        FilesPanel.Visibility = tag == "files" ? Visibility.Visible : Visibility.Collapsed;
        WhatsAppPanel.Visibility = tag == "whatsapp" ? Visibility.Visible : Visibility.Collapsed;
        CompressionPanel.Visibility = tag == "compression" ? Visibility.Visible : Visibility.Collapsed;
        TransfersPanel.Visibility = tag == "transfers" ? Visibility.Visible : Visibility.Collapsed;
        BackupsPanel.Visibility = tag == "backups" ? Visibility.Visible : Visibility.Collapsed;
        SettingsPanel.Visibility = tag == "settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void RefreshDevices_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.RefreshDevicesAndBackupsAsync();

    private void StartWebBridge_Click(object sender, RoutedEventArgs e) =>
        ViewModel.StartWebBridge();

    private void StopWebBridge_Click(object sender, RoutedEventArgs e) =>
        ViewModel.StopWebBridge();

    private void CopyWebUrl_Click(object sender, RoutedEventArgs e)
    {
        if (!ViewModel.IsWebBridgeRunning)
        {
            ViewModel.StartWebBridge();
        }
        var pkg = new DataPackage();
        pkg.SetText(ViewModel.WebBridgeUrl);
        Clipboard.SetContent(pkg);
        ViewModel.StatusBanner = $"Copied {ViewModel.WebBridgeUrl} (PIN: {ViewModel.WebBridgePin}) to clipboard.";
    }

    private void OpenDestination_Click(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(ViewModel.DestinationRoot);
        Process.Start(new ProcessStartInfo("explorer.exe", ViewModel.DestinationRoot) { UseShellExecute = true });
    }

    private async void ConnectSelected_Click(object sender, RoutedEventArgs e)
    {
        if (DiscoveredDevicesList.SelectedItem is not DiscoveredDevice dev)
        {
            ViewModel.StatusBanner = "Select a discovered iPhone first.";
            return;
        }
        await ViewModel.LoadCatalogFromDeviceAsync(dev);
    }

    private async void StartPairing_Click(object sender, RoutedEventArgs e)
    {
        if (DiscoveredDevicesList.SelectedItem is not DiscoveredDevice dev)
        {
            ViewModel.StatusBanner = "Select a discovered iPhone first.";
            return;
        }
        try
        {
            _pendingPairDevice = dev;
            _pendingPairing = await ViewModel.BeginPairingAsync(dev);
            var enteredPin = PairingPinBox.Text.Trim();
            if (enteredPin.Length == 6 && enteredPin.All(char.IsDigit))
            {
                await ViewModel.CompletePairingAsync(dev, _pendingPairing.ChallengeId, enteredPin);
                _pendingPairing = null;
                _pendingPairDevice = null;
                return;
            }
            ViewModel.StatusBanner = $"Enter the 6-digit PIN shown on {dev.DeviceName} and click Verify PIN.";
        }
        catch (IBridgeException ex)
        {
            ViewModel.StatusBanner = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}";
        }
    }

    private async void CompletePairing_Click(object sender, RoutedEventArgs e)
    {
        var enteredPin = PairingPinBox.Text.Trim();
        if (enteredPin.Length != 6 || !enteredPin.All(char.IsDigit))
        {
            ViewModel.StatusBanner = "Enter the 6-digit PIN shown on your iPhone first.";
            return;
        }
        try
        {
            if (_pendingPairing is null || _pendingPairDevice is null)
            {
                if (DiscoveredDevicesList.SelectedItem is not DiscoveredDevice dev)
                {
                    ViewModel.StatusBanner = "Select a discovered iPhone first.";
                    return;
                }
                _pendingPairDevice = dev;
                _pendingPairing = await ViewModel.BeginPairingAsync(dev);
            }

            await ViewModel.CompletePairingAsync(_pendingPairDevice, _pendingPairing.ChallengeId, enteredPin);
            _pendingPairing = null;
            _pendingPairDevice = null;
        }
        catch (IBridgeException ex)
        {
            _pendingPairing = null;
            ViewModel.StatusBanner = $"{ex.Error.WhatHappened} {ex.Error.RecommendedAction}";
        }
    }

    private void MediaFilter_Changed(object sender, object e) => ViewModel.ApplyMediaFilter();

    private void FilesFilter_Changed(object sender, object e) => ViewModel.ApplyFilesFilter();

    private void SelectAllMedia_Click(object sender, RoutedEventArgs e) =>
        ViewModel.SetAllSelected(ViewModel.FilteredMediaItems, true);

    private void ClearMediaSelection_Click(object sender, RoutedEventArgs e) =>
        ViewModel.SetAllSelected(ViewModel.MediaItems, false);

    private async void TransferSelectedMedia_Click(object sender, RoutedEventArgs e) =>
        await TransferWithSingleBatchDuplicatePromptAsync(ViewModel.MediaItems, forceOriginalFormat: false);

    private async void ScanFiles_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveDevice is not null)
            await ViewModel.LoadCatalogFromDeviceAsync(ViewModel.ActiveDevice);
        else
            await ViewModel.RefreshDevicesAndBackupsAsync();
    }

    private void SelectAllFiles_Click(object sender, RoutedEventArgs e) =>
        ViewModel.SetAllSelected(ViewModel.FilteredFileItems, true);

    private void ClearFilesSelection_Click(object sender, RoutedEventArgs e) =>
        ViewModel.SetAllSelected(ViewModel.FileItems, false);

    private async void TransferSelectedFiles_Click(object sender, RoutedEventArgs e) =>
        await TransferWithSingleBatchDuplicatePromptAsync(ViewModel.FileItems, forceOriginalFormat: true);

    /// <summary>
    /// Checks all selected files upfront and presents ONE consolidated popup listing every file
    /// that was already transferred previously, letting the user skip duplicates, keep both, or cancel.
    /// </summary>
    private async Task TransferWithSingleBatchDuplicatePromptAsync(IEnumerable<SelectableFileRow> rows, bool forceOriginalFormat)
    {
        var report = ViewModel.AnalyzeSelectionForPreviousTransfers(rows);
        if (report.AllSelected.Count == 0)
        {
            ViewModel.StatusBanner = "Select at least one item first, then click Transfer Selected.";
            return;
        }

        if (report.PreviouslyTransferred.Count == 0)
        {
            await ViewModel.TransferItemsAsync(report.AllSelected, forceOriginalFormat, null);
            return;
        }

        var count = report.PreviouslyTransferred.Count;
        var title = count == 1
            ? "1 file was already transferred"
            : $"{count} files were already transferred";

        var intro = new TextBlock
        {
            Text = count == 1
                ? "This file already exists on your PC from an earlier transfer. Would you like to transfer it once more (Keep Both) or skip it?"
                : $"These {count} files were already transferred previously. Choose whether to skip them or transfer them once more (Keep Both):",
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        };

        var lines = report.PreviouslyTransferred.Select(entry =>
        {
            var when = entry.Match.CompletedUtc?.ToLocalTime().ToString("g") ?? "On disk";
            return $"{entry.Item.FileName}  ({SelectableFileRow.FormatBytes(entry.Item.SizeBytes)} • {when})";
        }).ToList();

        var listView = new ListView
        {
            ItemsSource = lines,
            MaxHeight = 240,
            SelectionMode = ListViewSelectionMode.None
        };

        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(intro);
        panel.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            BorderBrush = (Brush)Application.Current.Resources["AppleHairlineBrush"],
            Padding = new Thickness(8),
            Child = listView
        });

        var dialog = new ContentDialog
        {
            XamlRoot = RootGrid.XamlRoot,
            Title = title,
            Content = panel,
            PrimaryButtonText = report.NewOnly.Count > 0 ? $"Skip Existing ({report.NewOnly.Count} New)" : "Skip All",
            SecondaryButtonText = "Transfer Anyway (Keep Both)",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            if (report.NewOnly.Count == 0)
            {
                ViewModel.StatusBanner = "Skipped all already-transferred files — nothing new left to transfer.";
                return;
            }
            await ViewModel.TransferItemsAsync(report.NewOnly, forceOriginalFormat, null);
        }
        else if (result == ContentDialogResult.Secondary)
        {
            await ViewModel.TransferItemsAsync(report.AllSelected, forceOriginalFormat, DuplicatePolicy.KeepBoth);
        }
        else
        {
            ViewModel.StatusBanner = "Transfer cancelled.";
        }
    }

    private async void RetryFailed_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.RetryFailedTransfersAsync();

    private async void SyncWholeWhatsApp_Click(object sender, RoutedEventArgs e) =>
        await ViewModel.SyncWholeWhatsAppFromAppleBackupAsync();

    private async void SyncWhatsAppFolder_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            await ViewModel.SyncWhatsAppExportsFolderAsync(folder.Path);
        }
    }

    private async void ImportWhatsAppZip_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".zip");
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            await ViewModel.ImportWhatsAppZipAsync(file.Path);
        }
    }

    private void OpenItunes_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("shell:AppsFolder\\AppleInc.iTunes_nzyj5cx40ttqa!iTunes") { UseShellExecute = true });
        }
        catch
        {
            ViewModel.StatusBanner = "Open iTunes or Apple Devices from the Start Menu to create an unencrypted local iPhone backup.";
        }
    }

    private async void EstimateSample_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add(".jpg");
        picker.FileTypeFilter.Add(".jpeg");
        picker.FileTypeFilter.Add(".png");
        picker.FileTypeFilter.Add(".bmp");
        picker.FileTypeFilter.Add(".webp");
        var files = await picker.PickMultipleFilesAsync();
        if (files.Count > 0)
        {
            await ViewModel.EstimateSampleCompressionAsync(files.Select(f => f.Path).ToList());
        }
    }

    private void CancelTransfer_Click(object sender, RoutedEventArgs e) =>
        ViewModel.CancelActiveTransfer();

    private async void CreateBackup_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(this));
        picker.FileTypeFilter.Add("*");
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            await ViewModel.CreateLocalBackupAsync(folder.Path);
        }
    }

    private void OutputModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingCombos || ViewModel is null || sender is not ComboBox combo) return;
        ViewModel.OutputPreference = (TransferOutputPreference)Math.Clamp(combo.SelectedIndex, 0, 2);
        SyncOutputPreferenceCombos();
    }

    private void SyncOutputPreferenceCombos()
    {
        _syncingCombos = true;
        var idx = (int)ViewModel.OutputPreference;
        if (MediaOutputModeCombo is not null) MediaOutputModeCombo.SelectedIndex = idx;
        if (OutputPrefCombo is not null) OutputPrefCombo.SelectedIndex = idx;
        _syncingCombos = false;
    }

    private void CompressionModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.SelectedCompressionMode = CompressionModeCombo.SelectedIndex switch
        {
            0 => CompressionMode.Original,
            1 => CompressionMode.Lossless,
            _ => CompressionMode.Smart
        };
    }

    private void OrgModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.OrganizationMode = (FolderOrganizationMode)Math.Clamp(OrgModeCombo.SelectedIndex, 0, 4);
    }

    private void DupPolicyCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ViewModel is null) return;
        ViewModel.DuplicatePolicy = (DuplicatePolicy)Math.Clamp(DupPolicyCombo.SelectedIndex, 0, 3);
    }

    private void ThemeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RootGrid is null || ViewModel is null) return;
        RootGrid.RequestedTheme = ThemeCombo.SelectedIndex switch
        {
            1 => ElementTheme.Light,
            2 => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        ViewModel.SelectedTheme = RootGrid.RequestedTheme.ToString();
    }

    private void SaveSettings_Click(object sender, RoutedEventArgs e) => ViewModel.SaveSettings();
}
