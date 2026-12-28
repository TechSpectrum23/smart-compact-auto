using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SmartCompactAuto;

public partial class MainWindow : Window
{
    private readonly OnlineIntelligence _intel = new();
    private readonly ObservableCollection<ScanTarget> _targets = new();
    private readonly Win32Native.CpuMonitor _cpuMonitor = new();
    private readonly DispatcherTimer _cpuTimer;

    private CancellationTokenSource? _cts;
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private bool _isBusy;
    private bool _isPaused;
    private long _sessionSavedBytes;
    private long _lastProgressUiTick;

    public MainWindow()
    {
        InitializeComponent();
        TargetsGrid.ItemsSource = _targets;

        ConfigureAdminButton();
        RefreshDbBadge();
        LogDriveSummary();

        _cpuTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _cpuTimer.Tick += (_, _) => UpdateCpuGauge();
        _cpuTimer.Start();
        UpdateCpuGauge();

        if (!_intel.IsCacheFresh())
        {
            _ = SyncDbAsync(force: false);
        }
    }

    private void ConfigureAdminButton()
    {
        if (Win32Native.IsAdministrator())
        {
            AdminBtn.Content = "✓ Administrator";
            AdminBtn.Background = new SolidColorBrush(Color.FromRgb(0x14, 0x53, 0x2D));
            AdminBtn.IsEnabled = false;
        }
    }

    private void UpdateCpuGauge()
    {
        double cpu = _cpuMonitor.SampleCpuPercent();
        CpuLabel.Text = $"CPU: {cpu:0}%";
        CpuBar.Value = cpu;

        Color col = cpu switch
        {
            >= 85.0 => Color.FromRgb(0xF8, 0x71, 0x71),
            >= 55.0 => Color.FromRgb(0xFB, 0xBF, 0x24),
            _ => Color.FromRgb(0x4A, 0xDE, 0x80)
        };
        var brush = new SolidColorBrush(col);
        CpuLabel.Foreground = brush;
        CpuBar.Foreground = brush;
    }

    private void RefreshDbBadge()
    {
        DbBadgeText.Text = $"🌐 {_intel.SourceLabel}";
    }

    private void LogDriveSummary()
    {
        var drives = Win32Native.ListNtfsDrives();
        if (drives.Count == 0)
        {
            AppendLog("Warning: No fixed NTFS drives detected.");
            return;
        }
        string desc = string.Join(", ", drives.Select(d =>
            $"{d.Root} ({d.Label}, {Win32Native.FormatBytes(d.FreeBytes)} free / {Win32Native.FormatBytes(d.TotalBytes)})"));
        AppendLog($"Detected NTFS drives: {desc}");
    }

    private void AppendLog(string message)
    {
        Dispatcher.BeginInvoke(() =>
        {
            LogBox.AppendText(message + Environment.NewLine);
            LogBox.ScrollToEnd();
        });
    }

    private void SetBusy(bool busy, bool allowPause = false)
    {
        _isBusy = busy;
        BtnScanPc.IsEnabled = !busy;
        BtnScanFolder.IsEnabled = !busy;
        BtnSyncDb.IsEnabled = !busy;
        BtnCompress.IsEnabled = !busy;
        BtnDecompress.IsEnabled = !busy;
        ProfileCombo.IsEnabled = !busy;
        BtnStop.IsEnabled = busy;
        BtnPause.IsEnabled = busy && allowPause;

        if (!busy)
        {
            _isPaused = false;
            _pauseGate.Set();
            BtnPause.Content = "⏸ Pause";
        }
    }

    private ScanProfile CurrentProfile()
    {
        if (ProfileCombo.SelectedItem is ComboBoxItem item && item.Tag is string tag &&
            Enum.TryParse<ScanProfile>(tag, out var profile))
        {
            return profile;
        }
        return ScanProfile.BalancedAuto;
    }

    private void UpdateKpis()
    {
        int total = _targets.Count;
        int selected = _targets.Count(t => t.Enabled);
        long onDisk = _targets.Where(t => !t.IsUnsafe).Sum(t => t.OnDiskBytes);
        long recoverable = _targets.Where(t => t.Enabled).Sum(t => t.EstimatedSavingsBytes);

        KpiTargets.Text = $"{total} ({selected} selected)";
        KpiOnDisk.Text = Win32Native.FormatBytes(onDisk);
        KpiRecoverable.Text = Win32Native.FormatBytes(recoverable);
        KpiSaved.Text = Win32Native.FormatBytes(_sessionSavedBytes);
        EmptyOverlay.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdminBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Win32Native.RelaunchAsAdmin())
        {
            Close();
        }
        else
        {
            MessageBox.Show(
                "Elevation was cancelled. User folders and secondary drives still work without Administrator.",
                "Elevation Cancelled",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
    }

    private async void BtnSyncDb_Click(object sender, RoutedEventArgs e)
    {
        await SyncDbAsync(force: true);
    }

    private async Task SyncDbAsync(bool force)
    {
        if (_isBusy) return;
        SetBusy(true);
        StatusText.Text = "Syncing online CompactGUI database from GitHub...";
        MainProgressBar.IsIndeterminate = true;

        var (ok, msg) = await _intel.SyncDatabaseAsync(force);
        MainProgressBar.IsIndeterminate = false;
        MainProgressBar.Value = ok ? 100 : 0;
        RefreshDbBadge();
        AppendLog(msg);
        StatusText.Text = ok ? "Online database ready." : msg;
        SetBusy(false);
    }

    private async void BtnScanPc_Click(object sender, RoutedEventArgs e) => await RunScanAsync(null);

    private async void BtnScanFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select Folder to Analyze & Compress" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
        {
            await RunScanAsync(new List<string> { dlg.FolderName });
        }
    }

    private async Task RunScanAsync(List<string>? customPaths)
    {
        if (_isBusy) return;
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        var profile = CurrentProfile();
        bool useWeb = ChkWebLookup.IsChecked == true;
        var sw = Stopwatch.StartNew();

        SetBusy(true);
        _targets.Clear();
        UpdateKpis();

        if (!_intel.IsCacheFresh())
        {
            StatusText.Text = "Refreshing online safety & compression DB...";
            var (_, msg) = await _intel.SyncDatabaseAsync(force: false, token);
            RefreshDbBadge();
            AppendLog(msg);
        }

        AppendLog($"Starting {(customPaths == null ? "whole-PC" : "custom folder")} scan [Profile: {profile}]...");
        MetricsText.Text = "Speed: Scanning...  •  Elapsed: 0s  •  ETA: --";

        var found = await Scanner.ScanPcAsync(
            _intel,
            profile,
            customPaths,
            useWeb,
            progressCb: (idx, total, path) =>
            {
                long now = Environment.TickCount64;
                if (now - _lastProgressUiTick < 110 && idx < total) return;
                _lastProgressUiTick = now;
                Dispatcher.BeginInvoke(() =>
                {
                    MainProgressBar.Value = total > 0 ? (idx * 100.0 / total) : 0;
                    StatusText.Text = $"Scanning ({idx}/{total}): {path}";
                    MetricsText.Text = $"Scanned {idx}/{total} folders  •  Elapsed: {Win32Native.FormatDuration(sw.Elapsed.TotalSeconds)}";
                });
            },
            targetCb: target =>
            {
                Dispatcher.BeginInvoke(() =>
                {
                    _targets.Add(target);
                    UpdateKpis();
                });
            },
            ct: token);

        _targets.Clear();
        foreach (var t in found) _targets.Add(t);
        UpdateKpis();

        MainProgressBar.Value = 100;
        AppendLog($"Scan complete in {sw.Elapsed.TotalSeconds:0.1}s: found {found.Count} targets ({found.Count(t => t.Enabled)} auto-selected safe targets).");
        StatusText.Text = "Scan finished. Review targets or click 'Compress Selected'.";
        MetricsText.Text = $"Done in {Win32Native.FormatDuration(sw.Elapsed.TotalSeconds)}";
        SetBusy(false);
    }

    private async void BtnCompress_Click(object sender, RoutedEventArgs e)
    {
        var selected = _targets.Where(t => t.Enabled && !t.IsUnsafe && t.CompressibleFiles.Count > 0).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Scan your PC or select at least one safe folder with compressible files first.",
                "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int cautionCount = selected.Count(t => t.Safety == SafetyLevel.CAUTION);
        string cautionNote = cautionCount > 0
            ? $"\n\nNote: {cautionCount} CAUTION target(s) selected (may require Admin or closing running apps)."
            : "";

        var confirm = MessageBox.Show(
            $"Compress {selected.Count} selected folder(s) using Windows NTFS WOF?\n" +
            $"Estimated space to recover: {Win32Native.FormatBytes(selected.Sum(t => t.EstimatedSavingsBytes))}." +
            cautionNote,
            "Confirm Auto-Compression",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (confirm != MessageBoxResult.Yes) return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _pauseGate.Set();

        SetBusy(true, allowPause: true);
        var overallSw = Stopwatch.StartNew();

        long overallTotalBytes = selected.Sum(t => Math.Max(1L, t.CompressibleOnDiskBytes));
        long completedTargetBytes = 0;

        for (int i = 0; i < selected.Count; i++)
        {
            if (token.IsCancellationRequested) break;
            var target = selected[i];
            int idx = i + 1;

            AppendLog($"[{idx}/{selected.Count}] Compressing '{target.DisplayName}' with {target.SelectedAlgo} ({target.CompressibleFiles.Count:N0} files)...");

            var res = await Compressor.CompressTargetAsync(
                target,
                progressCb: info =>
                {
                    long now = Environment.TickCount64;
                    if (now - _lastProgressUiTick < 130 && info.FilesProcessed < info.TotalFiles) return;
                    _lastProgressUiTick = now;

                    long globalDone = completedTargetBytes + info.BytesProcessed;
                    double elapsed = Math.Max(0.2, overallSw.Elapsed.TotalSeconds);
                    double globalBps = globalDone / elapsed;
                    double globalEta = globalBps > 1024 ? Math.Max(0, (overallTotalBytes - globalDone) / globalBps) : -1;
                    double pct = overallTotalBytes > 0 ? Math.Clamp(globalDone * 100.0 / overallTotalBytes, 0, 100) : 0;

                    Dispatcher.BeginInvoke(() =>
                    {
                        MainProgressBar.Value = pct;
                        StatusText.Text = _isPaused
                            ? $"Paused on {info.TargetName} ({info.FilesProcessed:N0}/{info.TotalFiles:N0} files)"
                            : $"[{idx}/{selected.Count}] Compressing {info.TargetName}: {info.FilesProcessed:N0}/{info.TotalFiles:N0} files ({pct:0.0}%)";
                        MetricsText.Text =
                            $"Speed: {Win32Native.FormatBytes((long)info.BytesPerSecond)}/s ({info.FilesPerSecond:0} files/s)  •  " +
                            $"Elapsed: {Win32Native.FormatDuration(elapsed)}  •  ETA: {Win32Native.FormatDuration(globalEta)}";
                    });
                },
                pauseGate: _pauseGate,
                ct: token);

            completedTargetBytes += Math.Max(1L, target.CompressibleOnDiskBytes);
            long saved = Math.Max(0, res.BytesSaved);
            _sessionSavedBytes += saved;

            long nonComp = Math.Max(0, target.OnDiskBytes - target.CompressibleOnDiskBytes);
            target.OnDiskBytes = nonComp + res.BytesAfterOnDisk;
            target.EstimatedAfterBytes = target.OnDiskBytes;
            target.CompressibleFiles = new List<string>();
            target.IsCompressedDone = true;
            target.Enabled = false;
            target.NotifyAllChanged();
            UpdateKpis();

            AppendLog($"  ✓ {target.DisplayName}: saved {Win32Native.FormatBytes(saved)} ({res.FilesSucceeded:N0} ok, {res.FilesFailed:N0} skipped/locked) in {res.ElapsedSeconds:0.1}s");
            if (res.Errors.Count > 0)
                AppendLog($"    Note: {res.Errors[0]}");
        }

        MainProgressBar.Value = token.IsCancellationRequested ? MainProgressBar.Value : 100;
        StatusText.Text = token.IsCancellationRequested
            ? $"Stopped. Space saved so far: {Win32Native.FormatBytes(_sessionSavedBytes)}"
            : $"Done! Total space saved this session: {Win32Native.FormatBytes(_sessionSavedBytes)}";
        MetricsText.Text = $"Elapsed: {Win32Native.FormatDuration(overallSw.Elapsed.TotalSeconds)}  •  ETA: 0s";
        SetBusy(false);
    }

    private async void BtnDecompress_Click(object sender, RoutedEventArgs e)
    {
        var selected = _targets.Where(t => t.Enabled && !t.IsUnsafe).Select(t => (t.Path, t.DisplayName)).ToList();
        if (selected.Count == 0)
        {
            var dlg = new OpenFolderDialog { Title = "Select Folder to Decompress / Restore" };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;
            selected.Add((dlg.FolderName, Path.GetFileName(dlg.FolderName) ?? dlg.FolderName));
        }

        if (MessageBox.Show($"Restore (uncompress) {selected.Count} folder(s) back to uncompressed NTFS?",
                "Confirm Decompression", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        SetBusy(true);

        for (int i = 0; i < selected.Count; i++)
        {
            if (token.IsCancellationRequested) break;
            var (path, name) = selected[i];
            StatusText.Text = $"Decompressing ({i + 1}/{selected.Count}): {name}...";
            MainProgressBar.Value = (i + 1) * 100.0 / selected.Count;

            var res = await Compressor.DecompressDirectoryAsync(path, name, token);
            AppendLog($"  ↩ Restored {name}: on-disk {Win32Native.FormatBytes(res.BytesBeforeOnDisk)} → {Win32Native.FormatBytes(res.BytesAfterOnDisk)}");
        }

        StatusText.Text = "Decompression complete.";
        SetBusy(false);
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) return;
        _isPaused = !_isPaused;
        if (_isPaused)
        {
            _pauseGate.Reset();
            BtnPause.Content = "▶ Resume";
            StatusText.Text = "Paused. Click Resume to continue...";
            AppendLog("Compression paused by user.");
        }
        else
        {
            _pauseGate.Set();
            BtnPause.Content = "⏸ Pause";
            AppendLog("Compression resumed.");
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        _pauseGate.Set();
        _cts?.Cancel();
        StatusText.Text = "Stopping safely after current batch...";
        AppendLog("Cancellation requested...");
    }

    private void ProfileCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _targets.Count == 0) return;
        var profile = CurrentProfile();
        foreach (var t in _targets)
        {
            if (t.IsUnsafe) continue;
            var (algo, _) = SafetyEngine.PickBestAlgorithm(t.Category, profile, t.OnlineMatch);
            t.RecommendedAlgo = algo;
            t.RecalculateEstimate(algo);
        }
        UpdateKpis();
    }

    private void RowCheckbox_Changed(object sender, RoutedEventArgs e)
    {
        UpdateKpis();
    }

    private void RowAlgo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) UpdateKpis();
    }

    private void InfoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ScanTarget t }) return;
        string excl = t.ExcludedExtensions.Count > 0 ? string.Join(", ", t.ExcludedExtensions.Take(25)) : "None";
        string dbInfo = t.OnlineMatch != null
            ? $"Matched: {t.OnlineMatch.Name} (Confidence: {t.OnlineMatch.Confidence})"
            : "No exact CompactGUI match (used safety rules + entropy)";

        string msg =
            $"Path: {t.Path}\n" +
            $"Category: {t.Category}\n" +
            $"Safety: {t.Safety} — {t.SafetyReason}\n" +
            $"Source: {t.DecisionSource}\n" +
            $"Online Match: {dbInfo}\n\n" +
            $"Logical Size: {Win32Native.FormatBytes(t.LogicalBytes)}\n" +
            $"Current On-Disk: {Win32Native.FormatBytes(t.OnDiskBytes)}\n" +
            $"Est. After ({t.SelectedAlgo}): {Win32Native.FormatBytes(t.EstimatedAfterBytes)}\n" +
            $"Compressible Files: {t.CompressibleFiles.Count:N0}\n" +
            $"Skipped / Excluded Files: {t.SkippedCount:N0}\n" +
            $"Excluded Extensions: {excl}";

        MessageBox.Show(msg, $"Target Details — {t.DisplayName}", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
