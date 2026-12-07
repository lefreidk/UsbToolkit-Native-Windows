using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using UsbToolkit.Windows.Engine;

namespace UsbToolkit.Windows;

public partial class MainWindow : Window
{
    private List<UsbDriveInfo> _drives = new();
    private UsbDriveInfo? _activeDrive;
    private IsoInspectionResult? _selectedIso;
    private ChecksumBundle? _lastHashes;

    private readonly VentoyConfig _ventoyConfig = new();
    private readonly List<VentoyIsoEntry> _ventoyIsos = new();

    private CancellationTokenSource? _flashCts;
    private CancellationTokenSource? _hashCts;
    private bool _isArabic = false;

    public MainWindow()
    {
        InitializeComponent();
        CheckAdministratorStatus();
        RefreshDrives();
        RefreshVentoyIsoList();
        AddLog("UsbToolkit Windows Desktop initialized (Developer: Lefreid Khalil).");
    }

    private void CheckAdministratorStatus()
    {
        bool isAdmin = false;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            isAdmin = false;
        }

        AdminStatusText.Text = isAdmin
            ? "Win32 Raw Disk Access: Administrator (Ready)"
            : "Win32 Raw Disk Access: Standard User (Elevate for raw write)";
        AdminStatusText.Foreground = isAdmin
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("AmberBrush");
    }

    private void OnNavClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tab)
        {
            SwitchTab(tab);
        }
    }

    private void OnQuickToolClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag)
        {
            SwitchTab(tag switch
            {
                "Bootable" or "Ventoy" => "Bootable",
                "Devices" or "Wue" => "Devices",
                _ => "Home"
            });
        }
    }

    private void SwitchTab(string tab)
    {
        HomeTabPanel.Visibility = tab == "Home" ? Visibility.Visible : Visibility.Collapsed;
        BootableTabPanel.Visibility = tab == "Bootable" ? Visibility.Visible : Visibility.Collapsed;
        DevicesTabPanel.Visibility = tab == "Devices" ? Visibility.Visible : Visibility.Collapsed;
        SettingsTabPanel.Visibility = tab == "Settings" ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        _isArabic = !_isArabic;
        FlowDirection = _isArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        GreetingTitle.Text = _isArabic
            ? "مركز التحكم الأصلي لأقراص USB على ويندوز."
            : "Windows Native USB Control Center.";
        GreetingSub.Text = _isArabic
            ? "كتابة مباشرة على أقراص Win32 وفحص ISO-9660 وتوليد Rufus WUE وحزم Ventoy."
            : "Direct Win32 PhysicalDrive flashing, ISO-9660 inspection, Rufus WUE, and Ventoy boot packs.";
        ScanUsbBtn.Content = _isArabic ? "فحص USB" : "Scan USB";
    }

    private void OnScanUsbClick(object sender, RoutedEventArgs e)
    {
        RefreshDrives();
    }

    private void RefreshDrives()
    {
        bool includeUsbHdd = OptListUsbHdd?.IsChecked ?? true;
        _drives = Win32DiskEngine.ScanUsbDrives(includeUsbHdd);

        DriveSelectorCombo.Items.Clear();
        foreach (var d in _drives)
        {
            DriveSelectorCombo.Items.Add(d.DisplayTitle);
        }

        if (_drives.Count > 0)
        {
            DriveSelectorCombo.SelectedIndex = 0;
            ApplyActiveDrive(_drives[0]);
            AddLog($"Scanned {_drives.Count} removable/USB drive(s).");
        }
        else
        {
            _activeDrive = null;
            ActiveDriveTitle.Text = "No removable USB drive detected";
            ActiveDriveMeta.Text = "Insert a USB flash drive or external USB disk and click Scan USB";
            ActiveDriveCapacityBar.Value = 0;
            FooterStatusText.Text = "No USB drive attached · Developer: Lefreid Khalil";
        }
    }

    private void OnDriveSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        int idx = DriveSelectorCombo.SelectedIndex;
        if (idx >= 0 && idx < _drives.Count)
        {
            ApplyActiveDrive(_drives[idx]);
        }
    }

    private void ApplyActiveDrive(UsbDriveInfo drive)
    {
        _activeDrive = drive;
        ActiveDriveTitle.Text = string.IsNullOrWhiteSpace(drive.VolumeLabel)
            ? drive.FriendlyName
            : $"{drive.VolumeLabel} ({drive.DriveLetter.TrimEnd('\\')})";

        double usedPct = drive.TotalBytes > 0
            ? Math.Clamp(((drive.TotalBytes - drive.FreeBytes) * 100.0) / drive.TotalBytes, 0, 100)
            : 0;

        ActiveDriveMeta.Text = $"{drive.PhysicalPath} · {drive.FileSystem} · {drive.DisplaySize} · {drive.BusTypeName}";
        ActiveDriveCapacityBar.Value = usedPct;
        FooterStatusText.Text = $"Target: {drive.PhysicalPath} ({drive.DisplaySize}) · Developer: Lefreid Khalil";
    }

    private async void OnPickIsoClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Bootable ISO / IMG Image",
            Filter = "Disk Images (*.iso;*.img;*.vhd)|*.iso;*.img;*.vhd|All files (*.*)|*.*"
        };

        if (dlg.ShowDialog() != true) return;

        try
        {
            var inspected = await IsoAndHashEngine.InspectImageAsync(dlg.FileName, CancellationToken.None);
            _selectedIso = inspected;
            _lastHashes = null;

            SelectedIsoNameText.Text = $"{inspected.FileName} ({inspected.FormattedSize})";
            SelectedIsoMetaText.Text = $"VolID: {inspected.VolumeId} · {(inspected.IsIso9660 ? "ISO-9660" : "Raw Image")} · ElTorito: {(inspected.HasElToritoBoot ? "Yes" : "No")} · Rec: {inspected.RecommendedScheme}/{inspected.RecommendedFileSystem}";

            PartitionSchemeCombo.SelectedIndex = inspected.RecommendedScheme == "GPT" ? 0 : 1;
            TargetSystemCombo.SelectedIndex = inspected.RecommendedScheme == "GPT" ? 0 : 1;
            FileSystemCombo.SelectedIndex = inspected.RecommendedFileSystem == "NTFS" ? 1 : 0;
            VolumeLabelBox.Text = inspected.VolumeId.Length > 11 ? inspected.VolumeId[..11] : inspected.VolumeId;

            AddLog($"Inspected {inspected.FileName} ({inspected.FormattedSize}) — {inspected.RecommendedScheme}.");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "ISO Inspection Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnStartFlashClick(object sender, RoutedEventArgs e)
    {
        if (_activeDrive is null)
        {
            MessageBox.Show(this, "Please connect and select a USB target drive first.", "No USB Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_selectedIso is null)
        {
            MessageBox.Show(this, "Please select an ISO or IMG file first.", "No Image Selected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = MessageBox.Show(
            this,
            $"WARNING: All data on {_activeDrive.DisplayTitle} ({_activeDrive.PhysicalPath}) will be permanently erased.\n\nProceed writing {_selectedIso.FileName}?",
            "Confirm Raw USB Write",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        _flashCts?.Cancel();
        _flashCts = new CancellationTokenSource();

        StartFlashBtn.IsEnabled = false;
        CancelFlashBtn.IsEnabled = true;
        WriteProgressBar.Value = 0;

        var progress = new Progress<WriteProgressInfo>(p =>
        {
            WriteProgressBar.Value = p.Percent;
            WriteStatusText.Text = p.StatusMessage;
        });

        try
        {
            AddLog($"Started writing {_selectedIso.FileName} -> {_activeDrive.PhysicalPath}");
            await Win32DiskEngine.WriteRawImageToDriveAsync(_activeDrive, _selectedIso.FullPath, progress, _flashCts.Token);
            WriteProgressBar.Value = 100;
            WriteStatusText.Text = "Completed cleanly. Safe to eject USB.";
            AddLog($"Completed raw write to {_activeDrive.PhysicalPath}.");
        }
        catch (OperationCanceledException)
        {
            WriteStatusText.Text = "Cancelled by user.";
            AddLog("USB raw write cancelled by user.");
        }
        catch (Exception ex)
        {
            WriteStatusText.Text = $"Failed: {ex.Message}";
            AddLog($"Error: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Win32 Raw Write Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            StartFlashBtn.IsEnabled = true;
            CancelFlashBtn.IsEnabled = false;
        }
    }

    private void OnCancelFlashClick(object sender, RoutedEventArgs e)
    {
        _flashCts?.Cancel();
    }

    private void OnSelectVentoyTheme(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string themeId) return;

        _ventoyConfig.ThemeId = themeId;
        _ventoyConfig.CustomBackgroundPath = null;

        foreach (var preset in VentoyEngine.Presets)
        {
            if (preset.Id == themeId)
            {
                _ventoyConfig.AccentColor = preset.AccentHex;
                VentoyPreviewImage.Source = new BitmapImage(new Uri(preset.ResourceUri, UriKind.Absolute));
                AddLog($"Ventoy boot theme set to {preset.Name}.");
                break;
            }
        }
    }

    private void OnPickCustomVentoyBg(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select Custom Ventoy Boot Wallpaper",
            Filter = "Images (*.png;*.jpg;*.jpeg)|*.png;*.jpg;*.jpeg"
        };
        if (dlg.ShowDialog() != true) return;

        _ventoyConfig.CustomBackgroundPath = dlg.FileName;
        VentoyPreviewImage.Source = new BitmapImage(new Uri(dlg.FileName, UriKind.Absolute));
        AddLog($"Loaded custom Ventoy boot background: {Path.GetFileName(dlg.FileName)}");
    }

    private void OnAddVentoyIsoClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Add Bootable ISO to Ventoy Queue",
            Multiselect = true,
            Filter = "ISO Images (*.iso;*.img)|*.iso;*.img"
        };
        if (dlg.ShowDialog() != true) return;

        foreach (string path in dlg.FileNames)
        {
            var fi = new FileInfo(path);
            _ventoyIsos.Add(new VentoyIsoEntry(
                FileName: fi.Name,
                FullPath: fi.FullName,
                SizeBytes: fi.Length,
                Alias: Path.GetFileNameWithoutExtension(fi.Name),
                Persistent: false
            ));
        }

        if (_ventoyIsos.Count > 0 && string.IsNullOrWhiteSpace(_ventoyConfig.DefaultImage))
        {
            _ventoyConfig.DefaultImage = _ventoyIsos[0].FileName;
        }

        RefreshVentoyIsoList();
        AddLog($"Added {dlg.FileNames.Length} ISO(s) to Ventoy queue.");
    }

    private void RefreshVentoyIsoList()
    {
        VentoyIsoList.Items.Clear();
        if (_ventoyIsos.Count == 0)
        {
            VentoyIsoList.Items.Add("Queue is empty — click '+ Add ISO' or export visual theme pack directly.");
            return;
        }

        foreach (var item in _ventoyIsos)
        {
            double gb = item.SizeBytes / (1024.0 * 1024.0 * 1024.0);
            VentoyIsoList.Items.Add($"/{item.FileName}  ({gb:F2} GB)");
        }
    }

    private async void OnExportVentoyPackClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Ventoy Visual Boot Pack",
            FileName = "UsbToolkit-Ventoy-Pack.zip",
            Filter = "ZIP Archive (*.zip)|*.zip"
        };
        if (dlg.ShowDialog() != true) return;

        try
        {
            await VentoyEngine.ExportVentoyPackZipAsync(dlg.FileName, _ventoyConfig, _ventoyIsos, CancellationToken.None);
            AddLog($"Exported Ventoy Boot Pack ZIP to {Path.GetFileName(dlg.FileName)}.");
            MessageBox.Show(this, "Ventoy visual boot pack exported cleanly. Extract 'ventoy' onto your Ventoy USB root.", "Export Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Ventoy Export Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnComputeHashesClick(object sender, RoutedEventArgs e)
    {
        if (_selectedIso is null)
        {
            MessageBox.Show(this, "Please select an ISO/IMG file in the Bootable tab first.", "No Image Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _hashCts?.Cancel();
        _hashCts = new CancellationTokenSource();

        ComputeHashBtn.IsEnabled = false;
        CancelHashBtn.IsEnabled = true;
        HashProgressBar.Value = 0;

        var progress = new Progress<int>(pct => HashProgressBar.Value = pct);

        try
        {
            var result = await IsoAndHashEngine.ComputeChecksumsAsync(_selectedIso.FullPath, progress, _hashCts.Token);
            _lastHashes = result;
            HashResultsBox.Text =
                $"File:    {_selectedIso.FileName}\n" +
                $"Elapsed: {result.ElapsedSeconds:F2} s\n\n" +
                $"MD5:     {result.Md5}\n" +
                $"SHA-1:   {result.Sha1}\n" +
                $"SHA-256: {result.Sha256}\n" +
                $"SHA-512: {result.Sha512}";
            EvaluateExpectedHashMatch();
            AddLog($"Computed SHA-256/MD5 for {_selectedIso.FileName} in {result.ElapsedSeconds:F2}s.");
        }
        catch (OperationCanceledException)
        {
            HashResultsBox.Text = "Checksum calculation cancelled.";
        }
        catch (Exception ex)
        {
            HashResultsBox.Text = $"Error: {ex.Message}";
        }
        finally
        {
            ComputeHashBtn.IsEnabled = true;
            CancelHashBtn.IsEnabled = false;
        }
    }

    private void OnCancelHashClick(object sender, RoutedEventArgs e)
    {
        _hashCts?.Cancel();
    }

    private void OnExpectedHashChanged(object sender, TextChangedEventArgs e)
    {
        EvaluateExpectedHashMatch();
    }

    private void EvaluateExpectedHashMatch()
    {
        string expected = ExpectedHashBox.Text.Trim().ToLowerInvariant();
        if (_lastHashes is null || string.IsNullOrEmpty(expected))
        {
            HashMatchStatusText.Text = _lastHashes is null
                ? "Run checksum calculation to verify image integrity."
                : "Paste an expected MD5 / SHA-1 / SHA-256 / SHA-512 above to compare.";
            HashMatchStatusText.Foreground = (System.Windows.Media.Brush)FindResource("TextSecondaryBrush");
            return;
        }

        bool match = expected == _lastHashes.Md5
            || expected == _lastHashes.Sha1
            || expected == _lastHashes.Sha256
            || expected == _lastHashes.Sha512;

        HashMatchStatusText.Text = match
            ? "Checksum verified — exact match!"
            : "Checksum mismatch — verify file integrity.";
        HashMatchStatusText.Foreground = match
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("DangerBrush");
    }

    private void OnSaveAutounattendClick(object sender, RoutedEventArgs e)
    {
        var opts = new WueOptions
        {
            BypassTpmAndSecureBoot = WueBypassTpm.IsChecked == true,
            BypassMicrosoftAccount = WueBypassNro.IsChecked == true,
            CreateLocalAccount = WueCreateLocal.IsChecked == true,
            LocalUsername = WueLocalUserBox.Text,
            DisableBitLocker = WueDisableBitlocker.IsChecked == true,
            DisableDataCollection = WueDisableTelemetry.IsChecked == true,
            RestoreClassicContextMenu = WueClassicMenu.IsChecked == true
        };

        string xml = WueGenerator.BuildAutounattendXml(opts);
        var dlg = new SaveFileDialog
        {
            Title = "Save autounattend.xml",
            FileName = "autounattend.xml",
            Filter = "XML Files (*.xml)|*.xml"
        };
        if (dlg.ShowDialog() != true) return;

        File.WriteAllText(dlg.FileName, xml, new UTF8Encoding(false));
        AddLog($"Saved autounattend.xml to {Path.GetFileName(dlg.FileName)}.");
        MessageBox.Show(this, "Saved autounattend.xml cleanly. Place it in the root of your Windows USB drive.", "WUE Saved", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnClearLogClick(object sender, RoutedEventArgs e)
    {
        ActivityLogList.Items.Clear();
    }

    private void AddLog(string message)
    {
        string timestamp = DateTime.Now.ToString("HH:mm:ss");
        ActivityLogList.Items.Insert(0, $"[{timestamp}] {message}");
        if (ActivityLogList.Items.Count > 60)
        {
            ActivityLogList.Items.RemoveAt(ActivityLogList.Items.Count - 1);
        }
    }
}
