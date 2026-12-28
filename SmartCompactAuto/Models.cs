using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace SmartCompactAuto;

public enum CompressionAlgorithm
{
    NONE,
    XPRESS4K,
    XPRESS8K,
    XPRESS16K,
    LZX
}

public enum SafetyLevel
{
    SAFE,
    CAUTION,
    UNSAFE
}

public enum ScanProfile
{
    GamingFast,
    BalancedAuto,
    MaxSpace
}

public sealed record AlgoEstimate(
    CompressionAlgorithm Algorithm,
    long BeforeBytes,
    long AfterBytes,
    int SampleCount)
{
    public double Ratio => BeforeBytes <= 0
        ? 1.0
        : Math.Clamp((double)AfterBytes / BeforeBytes, 0.05, 1.0);
}

public sealed class OnlineMatch
{
    public required string Name { get; init; }
    public required string FolderName { get; init; }
    public required string Source { get; init; }
    public int Confidence { get; init; }
    public Dictionary<CompressionAlgorithm, AlgoEstimate> Estimates { get; init; } = new();
    public List<string> PoorlyCompressedExtensions { get; init; } = new();
    public int? SteamId { get; init; }
}

public sealed class ScanTarget : INotifyPropertyChanged
{
    // Empirical NTFS WOF scaling relative to XPRESS8K when no exact benchmark exists
    private static readonly Dictionary<CompressionAlgorithm, double> AlgoScale = new()
    {
        [CompressionAlgorithm.XPRESS4K] = 1.09,
        [CompressionAlgorithm.XPRESS8K] = 1.00,
        [CompressionAlgorithm.XPRESS16K] = 0.92,
        [CompressionAlgorithm.LZX] = 0.80,
    };

    private bool _enabled;
    private CompressionAlgorithm _selectedAlgo;
    private long _onDiskBytes;
    private long _estimatedAfterBytes;
    private bool _isCompressedDone;

    public required string Path { get; init; }
    public required string DisplayName { get; init; }
    public required string Category { get; init; }
    public required SafetyLevel Safety { get; init; }
    public required string SafetyReason { get; init; }
    public required string DecisionSource { get; init; }
    public CompressionAlgorithm RecommendedAlgo { get; set; }
    public long LogicalBytes { get; init; }
    public int TotalFiles { get; init; }
    public List<string> CompressibleFiles { get; set; } = new();
    public int SkippedCount { get; set; }
    public List<string> ExcludedExtensions { get; init; } = new();
    public OnlineMatch? OnlineMatch { get; init; }
    public long CompressibleOnDiskBytes { get; set; }
    public long BaseHeuristicAfterBytes { get; set; }
    public string EstimateConfidence { get; set; } = "Medium";
    public double SampledEntropy { get; set; }

    public bool IsUnsafe => Safety == SafetyLevel.UNSAFE;
    public bool IsSelectable => !IsUnsafe;

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled != value)
            {
                _enabled = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SavingsText));
            }
        }
    }

    public CompressionAlgorithm SelectedAlgo
    {
        get => _selectedAlgo;
        set
        {
            if (_selectedAlgo != value)
            {
                _selectedAlgo = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SelectedAlgoName));
            }
        }
    }

    public string SelectedAlgoName
    {
        get => (_selectedAlgo == CompressionAlgorithm.NONE ? CompressionAlgorithm.XPRESS8K : _selectedAlgo).ToString();
        set
        {
            if (Enum.TryParse<CompressionAlgorithm>(value, out var parsed) && parsed != CompressionAlgorithm.NONE)
            {
                RecalculateEstimate(parsed);
            }
        }
    }

    public long OnDiskBytes
    {
        get => _onDiskBytes;
        set
        {
            if (_onDiskBytes != value)
            {
                _onDiskBytes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EstimatedSavingsBytes));
                OnPropertyChanged(nameof(EstimatedSavingsPct));
                OnPropertyChanged(nameof(SavingsText));
            }
        }
    }

    public long EstimatedAfterBytes
    {
        get => _estimatedAfterBytes;
        set
        {
            if (_estimatedAfterBytes != value)
            {
                _estimatedAfterBytes = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(EstimatedSavingsBytes));
                OnPropertyChanged(nameof(EstimatedSavingsPct));
                OnPropertyChanged(nameof(SavingsText));
            }
        }
    }

    public bool IsCompressedDone
    {
        get => _isCompressedDone;
        set
        {
            if (_isCompressedDone != value)
            {
                _isCompressedDone = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SavingsText));
            }
        }
    }

    public long EstimatedSavingsBytes => Math.Max(0, _onDiskBytes - _estimatedAfterBytes);

    public double EstimatedSavingsPct => _onDiskBytes <= 0
        ? 0.0
        : (EstimatedSavingsBytes / (double)_onDiskBytes) * 100.0;

    public string SubtitleText =>
        $"{Path}  ·  {CompressibleFiles.Count:N0} eligible / {SkippedCount:N0} skipped";

    public string SafetyBadgeText => Safety.ToString();

    public string SavingsText
    {
        get
        {
            if (IsUnsafe) return "Skipped (protected)";
            if (IsCompressedDone || CompressibleFiles.Count == 0)
            {
                long savedAlready = Math.Max(0, LogicalBytes - _onDiskBytes);
                return savedAlready > 0
                    ? $"{Win32Native.FormatBytes(_onDiskBytes)} on disk ({Win32Native.FormatBytes(savedAlready)} saved)"
                    : $"{Win32Native.FormatBytes(_onDiskBytes)} (no change needed)";
            }
            return $"{Win32Native.FormatBytes(_onDiskBytes)} -> {Win32Native.FormatBytes(_estimatedAfterBytes)}  (-{Win32Native.FormatBytes(EstimatedSavingsBytes)}, {EstimatedSavingsPct:0}%)";
        }
    }

    public void RecalculateEstimate(CompressionAlgorithm algo)
    {
        SelectedAlgo = algo;
        if (IsUnsafe || algo == CompressionAlgorithm.NONE || CompressibleFiles.Count == 0)
        {
            EstimatedAfterBytes = _onDiskBytes;
            return;
        }

        long compBytes = CompressibleOnDiskBytes > 0 ? CompressibleOnDiskBytes : _onDiskBytes;
        long nonCompBytes = Math.Max(0, _onDiskBytes - compBytes);
        long estCompAfter;

        if (OnlineMatch is { Estimates.Count: > 0 })
        {
            if (OnlineMatch.Estimates.TryGetValue(algo, out var est))
            {
                estCompAfter = (long)(compBytes * est.Ratio);
            }
            else
            {
                var refEntry = OnlineMatch.Estimates
                    .OrderByDescending(kv => kv.Value.SampleCount)
                    .First();
                double scale = AlgoScale.GetValueOrDefault(algo, 1.0) /
                               AlgoScale.GetValueOrDefault(refEntry.Key, 1.0);
                double scaledRatio = Math.Clamp(refEntry.Value.Ratio * scale, 0.22, 0.96);
                estCompAfter = (long)(compBytes * scaledRatio);
            }
        }
        else if (SampledEntropy > 0.0)
        {
            double ratio = SafetyEngine.EntropyToWofRatio(SampledEntropy, algo);
            // Account for NTFS 4 KB cluster alignment per compressible file
            long aligned = (long)(compBytes * ratio);
            long minClusterBytes = CompressibleFiles.Count * 4096L;
            estCompAfter = Math.Clamp(Math.Max(aligned, minClusterBytes), (long)(compBytes * 0.20), compBytes);
        }
        else
        {
            long baseAfter = BaseHeuristicAfterBytes > 0 ? BaseHeuristicAfterBytes : (long)(compBytes * 0.65);
            long scaled = (long)(baseAfter * AlgoScale.GetValueOrDefault(algo, 1.0));
            estCompAfter = Math.Clamp(scaled, (long)(compBytes * 0.22), (long)(compBytes * 0.96));
        }

        // Only count whole-cluster savings
        long roundedAfter = Math.Min(_onDiskBytes, nonCompBytes + RoundUpToCluster(estCompAfter));
        EstimatedAfterBytes = roundedAfter;
    }

    private static long RoundUpToCluster(long bytes)
    {
        const long cluster = 4096;
        return bytes <= 0 ? 0 : ((bytes + cluster - 1) / cluster) * cluster;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void NotifyAllChanged()
    {
        OnPropertyChanged(nameof(SubtitleText));
        OnPropertyChanged(nameof(SavingsText));
        OnPropertyChanged(nameof(EstimatedSavingsBytes));
        OnPropertyChanged(nameof(EstimatedSavingsPct));
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

public sealed record CompressionResult(
    string TargetPath,
    string DisplayName,
    CompressionAlgorithm Algorithm,
    string Action,
    int FilesProcessed,
    int FilesSucceeded,
    int FilesFailed,
    long BytesBeforeOnDisk,
    long BytesAfterOnDisk,
    double ElapsedSeconds,
    List<string> Errors)
{
    public long BytesSaved => BytesBeforeOnDisk - BytesAfterOnDisk;
}
