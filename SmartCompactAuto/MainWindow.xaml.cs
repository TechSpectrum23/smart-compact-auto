using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Microsoft.Win32;

namespace SmartCompactAuto;

public partial class MainWindow : Window
{
    private const int MaxLogLines = 300;

    // Frozen reusable brushes (avoids allocating new brushes on every timer tick)
    private static readonly SolidColorBrush BrushCyan = MakeFrozen(0x00, 0xD4, 0xFF);
    private static readonly SolidColorBrush BrushOrange = MakeFrozen(0xFF, 0x6B, 0x35);
    private static readonly SolidColorBrush BrushRed = MakeFrozen(0xF8, 0x71, 0x71);
    private static readonly SolidColorBrush BrushAdminOkBg = MakeFrozen(0x0C, 0x2E, 0x2B);
    private static readonly SolidColorBrush BrushAdminOkFg = MakeFrozen(0x2D, 0xD4, 0xBF);

    private readonly OnlineIntelligence _intel = new();
    private readonly ObservableCollection<ScanTarget> _targets = new();
    private readonly ICollectionView _targetsView;
    private readonly Win32Native.CpuMonitor _cpuMonitor = new();
    private readonly DispatcherTimer _uiTimer;
    private readonly DispatcherTimer _cpuTimer;

    // Lock-free UI update buffers polled by _uiTimer at Background priority
    private readonly ConcurrentQueue<string> _logQueue = new();
    private readonly ConcurrentQueue<ScanTarget> _incomingTargets = new();
    private readonly Queue<string> _logLines = new();
    private string? _pendingStatus;
    private string? _pendingMetrics;
    private double? _pendingProgress;

    private CancellationTokenSource? _cts;
    private readonly ManualResetEventSlim _pauseGate = new(true);
    private bool _isBusy;
    private bool _isPaused;
    private long _sessionSavedBytes;
    private bool _kpiDirty;

    public MainWindow()
    {
        InitializeComponent();
        _targetsView = CollectionViewSource.GetDefaultView(_targets);
        _targetsView.Filter = FilterPredicate;
        TargetsGrid.ItemsSource = _targetsView;

        ConfigureAdminButton();
        RefreshDbBadge();
        LogDriveSummary();

        // Background-priority UI flush timer prevents dispatcher starvation during compression
        _uiTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _uiTimer.Tick += FlushUiState;
        _uiTimer.Start();

        _cpuTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _cpuTimer.Tick += (_, _) => UpdateCpuGauge();
        _cpuTimer.Start();
        UpdateCpuGauge();

        if (!_intel.IsCacheFresh())
        {
            _ = SyncDbAsync(force: false);
        }
    }

    private static readonly Duration ProgressAnimDuration = new(TimeSpan.FromMilliseconds(220));
    private static readonly QuadraticEase ProgressEase = new() { EasingMode = EasingMode.EaseOut };

    private static SolidColorBrush MakeFrozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        // Trigger already handles smooth entrance fade + subtle slide
    }

    private void AnimateProgress(ProgressBar bar, double targetValue)
    {
        double clamped = Math.Clamp(targetValue, bar.Minimum, bar.Maximum);
        var anim = new DoubleAnimation(clamped, ProgressAnimDuration) { EasingFunction = ProgressEase };
        bar.BeginAnimation(ProgressBar.ValueProperty, anim);
    }

    private void SetActivityPulse(bool active)
    {
        if (active)
        {
            var pulse = new DoubleAnimation(1.0, 0.28, new Duration(TimeSpan.FromMilliseconds(650)))
            {
                AutoReverse = true,
                RepeatBehavior = RepeatBehavior.Forever,
                EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
            };
            ActivityDot.Fill = BrushCyan;
            ActivityDot.BeginAnimation(OpacityProperty, pulse);
        }
        else
        {
            ActivityDot.BeginAnimation(OpacityProperty, null);
            ActivityDot.Fill = _isPaused ? BrushOrange : BrushCyan;
            ActivityDot.Opacity = _isPaused ? 0.9 : 0.35;
        }
    }

    private void FlushUiState(object? sender, EventArgs e)
    {
        // Drain newly scanned targets in small batches
        int added = 0;
        while (added < 12 && _incomingTargets.TryDequeue(out var t))
        {
            _targets.Add(t);
            added++;
            _kpiDirty = true;
        }

        string? st = Interlocked.Exchange(ref _pendingStatus, null);
        if (st != null) StatusText.Text = st;

        string? mt = Interlocked.Exchange(ref _pendingMetrics, null);
        if (mt != null) MetricsText.Text = mt;

        double? pr = _pendingProgress;
        if (pr.HasValue)
        {
            _pendingProgress = null;
            if (!MainProgressBar.IsIndeterminate)
                AnimateProgress(MainProgressBar, pr.Value);
        }

        // Drain pending log lines into bounded ring buffer
        if (!_logQueue.IsEmpty)
        {
            bool changed = false;
            while (_logQueue.TryDequeue(out string? line))
            {
                _logLines.Enqueue(line);
                if (_logLines.Count > MaxLogLines)
                    _logLines.Dequeue();
                changed = true;
            }
            if (changed)
            {
                LogBox.Text = string.Join(Environment.NewLine, _logLines);
                LogBox.ScrollToEnd();
            }
        }

        if (_kpiDirty)
        {
            _kpiDirty = false;
            UpdateKpis();
        }
    }

    private bool FilterPredicate(object obj)
    {
        if (obj is not ScanTarget t) return false;
        string q = FilterBox.Text.Trim();
        if (string.IsNullOrEmpty(q)) return true;
        return t.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               t.Path.Contains(q, StringComparison.OrdinalIgnoreCase) ||
               t.Category.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _targetsView.Refresh();
    }

    private void ConfigureAdminButton()
    {
        if (Win32Native.IsAdministrator())
        {
            AdminBtn.Content = "Administrator";
            AdminBtn.Background = BrushAdminOkBg;
            AdminBtn.BorderBrush = BrushAdminOkFg;
            AdminBtn.Foreground = BrushAdminOkFg;
            AdminBtn.IsEnabled = false;
        }
    }

    private void UpdateCpuGauge()
    {
        double cpu = _cpuMonitor.SampleCpuPercent();
        CpuLabel.Text = $"CPU {cpu:0}%";
        AnimateProgress(CpuBar, cpu);

        var brush = cpu switch
        {
            >= 85.0 => BrushRed,
            >= 55.0 => BrushOrange,
            _ => BrushCyan
        };
        CpuLabel.Foreground = brush;
        CpuBar.Foreground = brush;
    }

    private void RefreshDbBadge()
    {
        DbBadgeText.Text = $"DB: {_intel.SourceLabel}";
    }

    private void LogDriveSummary()
    {
        var drives = Win32Native.ListNtfsDrives();
        if (drives.Count == 0)
        {
            QueueLog("No fixed NTFS drives detected.");
            return;
        }
        string desc = string.Join(", ", drives.Select(d =>
            $"{d.Root} ({d.Label}, {Win32Native.FormatBytes(d.FreeBytes)} free / {Win32Native.FormatBytes(d.TotalBytes)})"));
        QueueLog($"NTFS drives: {desc}");
    }

    private void QueueLog(string message) => _logQueue.Enqueue(message);

    private void SetBusy(bool busy, bool allowPause = false)
    {
        _isBusy = busy;
        BtnScanPc.IsEnabled = !busy;
        BtnScanFolder.IsEnabled = !busy;
        BtnSyncDb.IsEnabled = !busy;
        BtnCompress.IsEnabled = !busy;
        BtnDecompress.IsEnabled = !busy;
        BtnSelectSafe.IsEnabled = !busy;
        BtnClearSelection.IsEnabled = !busy;
        ProfileCombo.IsEnabled = !busy;
        BtnStop.IsEnabled = busy;
        BtnPause.IsEnabled = busy && allowPause;

        if (!busy)
        {
            _isPaused = false;
            _pauseGate.Set();
            BtnPause.Content = "Pause";
        }
        SetActivityPulse(busy && !_isPaused);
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
        int selected = 0;
        long onDisk = 0;
        long recoverable = 0;
        foreach (var t in _targets)
        {
            if (!t.IsUnsafe) onDisk += t.OnDiskBytes;
            if (t.Enabled)
            {
                selected++;
                recoverable += t.EstimatedSavingsBytes;
            }
        }

        KpiTargets.Text = selected > 0 ? $"{total} ({selected} sel)" : total.ToString();
        KpiOnDisk.Text = Win32Native.FormatBytes(onDisk);
        KpiRecoverable.Text = Win32Native.FormatBytes(recoverable);
        KpiSaved.Text = Win32Native.FormatBytes(_sessionSavedBytes);
        EmptyOverlay.Visibility = total == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AdminBtn_Click(object sender, RoutedEventArgs e)
    {
        if (Win32Native.RelaunchAsAdmin())
            Close();
    }

    private void AboutBtn_Click(object sender, RoutedEventArgs e)
    {
        var about = new AboutWindow { Owner = this };
        about.ShowDialog();
    }

    private async void BtnSyncDb_Click(object sender, RoutedEventArgs e) => await SyncDbAsync(force: true);

    private async Task SyncDbAsync(bool force)
    {
        if (_isBusy) return;
        SetBusy(true);
        _pendingStatus = "Syncing CompactGUI community database...";
        MainProgressBar.IsIndeterminate = true;

        var (ok, msg) = await _intel.SyncDatabaseAsync(force);
        MainProgressBar.IsIndeterminate = false;
        _pendingProgress = ok ? 100 : 0;
        RefreshDbBadge();
        QueueLog(msg);
        _pendingStatus = ok ? "Database ready." : "Running offline / cached mode.";
        SetBusy(false);
    }

    private async void BtnScanPc_Click(object sender, RoutedEventArgs e) => await RunScanAsync(null);

    private async void BtnScanFolder_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Select folder to scan" };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            await RunScanAsync(new List<string> { dlg.FolderName });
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
        while (_incomingTargets.TryDequeue(out _)) { }
        UpdateKpis();

        if (!_intel.IsCacheFresh())
        {
            _pendingStatus = "Checking community database...";
            var (_, msg) = await _intel.SyncDatabaseAsync(force: false, token);
            RefreshDbBadge();
            QueueLog(msg);
        }

        QueueLog($"Scanning {(customPaths == null ? "all NTFS drives" : customPaths[0])} ({profile})...");

        var found = await Task.Run(() => Scanner.ScanPcAsync(
            _intel,
            profile,
            customPaths,
            useWeb,
            progressCb: (idx, total, path) =>
            {
                _pendingProgress = total > 0 ? (idx * 100.0 / total) : 0;
                _pendingStatus = $"Scanning ({idx}/{total}): {path}";
                _pendingMetrics = $"{idx}/{total} folders  ·  Elapsed: {Win32Native.FormatDuration(sw.Elapsed.TotalSeconds)}";
            },
            targetCb: target => _incomingTargets.Enqueue(target),
            ct: token), token);

        while (_incomingTargets.TryDequeue(out _)) { }
        _targets.Clear();
        foreach (var t in found) _targets.Add(t);
        _kpiDirty = true;

        _pendingProgress = 100;
        QueueLog($"Scan finished in {sw.Elapsed.TotalSeconds:0.1}s: {found.Count} folders ({found.Count(t => t.Enabled)} pre-selected).");
        _pendingStatus = "Scan complete.";
        _pendingMetrics = $"Completed in {Win32Native.FormatDuration(sw.Elapsed.TotalSeconds)}";
        SetBusy(false);
    }

    private async void BtnCompress_Click(object sender, RoutedEventArgs e)
    {
        var selected = _targets.Where(t => t.Enabled && !t.IsUnsafe && t.CompressibleFiles.Count > 0).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Select at least one safe folder with eligible files first.",
                "Nothing Selected", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        int cautionCount = selected.Count(t => t.Safety == SafetyLevel.CAUTION);
        string note = cautionCount > 0
            ? $"\n\n{cautionCount} CAUTION folder(s) selected — locked files or admin-protected paths will be skipped."
            : "";

        if (MessageBox.Show(
                $"Compress {selected.Count} folder(s) using Windows NTFS WOF?\n" +
                $"Estimated savings: {Win32Native.FormatBytes(selected.Sum(t => t.EstimatedSavingsBytes))}.{note}",
                "Confirm Compression",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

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

            QueueLog($"[{idx}/{selected.Count}] {target.DisplayName} — {target.SelectedAlgo} ({target.CompressibleFiles.Count:N0} files)");

            var res = await Task.Run(() => Compressor.CompressTargetAsync(
                target,
                progressCb: info =>
                {
                    long globalDone = completedTargetBytes + info.BytesProcessed;
                    double elapsed = Math.Max(0.2, overallSw.Elapsed.TotalSeconds);
                    double globalBps = globalDone / elapsed;
                    double globalEta = globalBps > 1024 ? Math.Max(0, (overallTotalBytes - globalDone) / globalBps) : -1;
                    double pct = overallTotalBytes > 0 ? Math.Clamp(globalDone * 100.0 / overallTotalBytes, 0, 100) : 0;

                    _pendingProgress = pct;
                    _pendingStatus = _isPaused
                        ? $"Paused — {info.TargetName} ({info.FilesProcessed:N0}/{info.TotalFiles:N0} files)"
                        : $"[{idx}/{selected.Count}] {info.TargetName}: {info.FilesProcessed:N0}/{info.TotalFiles:N0} files ({pct:0.0}%)";
                    _pendingMetrics =
                        $"Speed: {Win32Native.FormatBytes((long)info.BytesPerSecond)}/s ({info.FilesPerSecond:0} files/s)  ·  " +
                        $"Elapsed: {Win32Native.FormatDuration(elapsed)}  ·  ETA: {Win32Native.FormatDuration(globalEta)}";
                },
                pauseGate: _pauseGate,
                ct: token), token);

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
            _kpiDirty = true;

            QueueLog($"  Done: {Win32Native.FormatBytes(saved)} saved ({res.FilesSucceeded:N0} ok, {res.FilesFailed:N0} skipped) in {res.ElapsedSeconds:0.1}s");
            if (res.Errors.Count > 0)
                QueueLog($"  Note: {res.Errors[0]}");
        }

        if (!token.IsCancellationRequested) _pendingProgress = 100;
        _pendingStatus = token.IsCancellationRequested
            ? $"Stopped. Saved so far: {Win32Native.FormatBytes(_sessionSavedBytes)}"
            : $"Finished. Total saved: {Win32Native.FormatBytes(_sessionSavedBytes)}";
        _pendingMetrics = $"Elapsed: {Win32Native.FormatDuration(overallSw.Elapsed.TotalSeconds)}  ·  ETA: 0s";
        SetBusy(false);
    }

    private async void BtnDecompress_Click(object sender, RoutedEventArgs e)
    {
        var selected = _targets.Where(t => t.Enabled && !t.IsUnsafe).Select(t => (t.Path, t.DisplayName)).ToList();
        if (selected.Count == 0)
        {
            var dlg = new OpenFolderDialog { Title = "Select folder to decompress" };
            if (dlg.ShowDialog() != true || string.IsNullOrWhiteSpace(dlg.FolderName)) return;
            selected.Add((dlg.FolderName, Path.GetFileName(dlg.FolderName) ?? dlg.FolderName));
        }

        if (MessageBox.Show($"Decompress {selected.Count} folder(s) back to standard NTFS?",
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
            _pendingStatus = $"Decompressing ({i + 1}/{selected.Count}): {name}...";
            _pendingProgress = (i + 1) * 100.0 / selected.Count;

            var res = await Task.Run(() => Compressor.DecompressDirectoryAsync(path, name, token), token);
            QueueLog($"Restored {name}: {Win32Native.FormatBytes(res.BytesBeforeOnDisk)} -> {Win32Native.FormatBytes(res.BytesAfterOnDisk)}");
        }

        _pendingStatus = "Decompression finished.";
        SetBusy(false);
    }

    private void BtnPause_Click(object sender, RoutedEventArgs e)
    {
        if (!_isBusy) return;
        _isPaused = !_isPaused;
        if (_isPaused)
        {
            _pauseGate.Reset();
            BtnPause.Content = "Resume";
            _pendingStatus = "Paused.";
            SetActivityPulse(false);
            QueueLog("Paused.");
        }
        else
        {
            _pauseGate.Set();
            BtnPause.Content = "Pause";
            SetActivityPulse(true);
            QueueLog("Resumed.");
        }
    }

    private void BtnStop_Click(object sender, RoutedEventArgs e)
    {
        _pauseGate.Set();
        _cts?.Cancel();
        _pendingStatus = "Stopping after current batch...";
        QueueLog("Stop requested.");
    }

    private void BtnSelectSafe_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _targets)
            t.Enabled = t.Safety == SafetyLevel.SAFE && t.CompressibleFiles.Count > 0 && t.EstimatedSavingsPct >= 4.0;
        _kpiDirty = true;
    }

    private void BtnClearSelection_Click(object sender, RoutedEventArgs e)
    {
        foreach (var t in _targets) t.Enabled = false;
        _kpiDirty = true;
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
        _kpiDirty = true;
    }

    private void RowCheckbox_Changed(object sender, RoutedEventArgs e) => _kpiDirty = true;

    private void RowAlgo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) _kpiDirty = true;
    }

    private void InfoBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ScanTarget t }) return;
        string excl = t.ExcludedExtensions.Count > 0 ? string.Join(", ", t.ExcludedExtensions.Take(25)) : "None";
        string dbInfo = t.OnlineMatch != null
            ? $"{t.OnlineMatch.Name} (Confidence {t.OnlineMatch.Confidence})"
            : "None (local analysis)";
        string entropyLine = t.SampledEntropy > 0
            ? $"{t.SampledEntropy:0.00} bits/byte"
            : "Not sampled";

        string msg =
            $"Path: {t.Path}\n" +
            $"Category: {t.Category}\n" +
            $"Status: {t.Safety} — {t.SafetyReason}\n" +
            $"Source: {t.DecisionSource}\n" +
            $"CompactGUI Match: {dbInfo}\n" +
            $"Estimate Confidence: {t.EstimateConfidence}\n" +
            $"Sampled Entropy: {entropyLine}\n\n" +
            $"Logical Size: {Win32Native.FormatBytes(t.LogicalBytes)}\n" +
            $"On-Disk Size: {Win32Native.FormatBytes(t.OnDiskBytes)}\n" +
            $"Estimated After ({t.SelectedAlgo}): {Win32Native.FormatBytes(t.EstimatedAfterBytes)}\n" +
            $"Eligible Files: {t.CompressibleFiles.Count:N0}\n" +
            $"Skipped Files: {t.SkippedCount:N0}\n" +
            $"Excluded Extensions: {excl}";

        MessageBox.Show(msg, $"Details — {t.DisplayName}", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
