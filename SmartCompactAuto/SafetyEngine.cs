using System.IO;

namespace SmartCompactAuto;

public static class SafetyEngine
{
    public const long MinFileSizeBytes = 8 * 1024;
    public const double EntropyIncompressibleThreshold = 7.62;

    private static readonly HashSet<string> ProtectedExactTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "$recycle.bin", "system volume information", "recovery",
        "perflogs", "boot", "efi", "msocache", "config.msi", "windows.old"
    };

    private static readonly string[] ProtectedSubpathKeywords =
    {
        @"\windows\boot", @"\windows\system32\drivers", @"\windows\system32\config",
        @"\windows\syswow64\drivers", @"\windows\winsxs", @"\windows\installer",
        @"\windows\softwaredistribution", @"\windows\servicing",
        @"\programdata\microsoft\windows defender",
        @"\appdata\local\temp", @"\appdata\local\microsoft\windows\inetcache",
        @"\riot vanguard", @"\easyanticheat", @"\battleye", @"\faceit",
        @"\gameguard", @"\nprotect", @"\wellbia", @"\anticheat",
        @"\crowdstrike", @"\kaspersky", @"\bitdefender", @"\malwarebytes",
        @"\norton", @"\mcafee", @"\virtualbox vms", @"\vmware", @"\hyper-v",
        @"\.git\objects"
    };

    public static readonly HashSet<string> ProtectedFilenames = new(StringComparer.OrdinalIgnoreCase)
    {
        "pagefile.sys", "hiberfil.sys", "swapfile.sys", "dumpstack.log",
        "dumpstack.log.tmp", "bootmgr", "bootnxt", "ntldr",
        "ntuser.dat", "usrclass.dat", "desktop.ini", "thumbs.db"
    };

    public static readonly HashSet<string> UnsafeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sys", ".drv", ".efi", ".vxd", ".rom", ".bin",
        ".vhdx", ".vhd", ".vmdk", ".vdi", ".ova", ".ovf", ".qcow2", ".iso", ".img",
        ".db", ".db-wal", ".db-shm", ".sqlite", ".sqlite3", ".sqlite-wal", ".sqlite-shm",
        ".ldb", ".mdb", ".accdb", ".ldf", ".mdf", ".frm", ".ibd",
        ".lock", ".lck", ".pid", ".tmp", ".temp", ".swp", ".swo",
        ".etl", ".evtx", ".regtrans-ms", ".blf", ".dmp", ".mdmp", ".hdmp",
        ".cat", ".mui"
    };

    public static readonly HashSet<string> IncompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".gz", ".bz2", ".xz", ".zst", ".lz4", ".lzma", ".cab",
        ".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".flv", ".m4v", ".ts", ".m2ts",
        ".mp3", ".aac", ".ogg", ".opus", ".flac", ".m4a", ".wma", ".alac",
        ".jpg", ".jpeg", ".png", ".webp", ".heic", ".avif", ".jxl", ".gif",
        ".pdf", ".woff2", ".br", ".jar", ".apk", ".xapk", ".aab", ".whl", ".nupkg",
        ".bik", ".bk2", ".usm"
    };

    public static readonly HashSet<string> CompressibleExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".pdb", ".lib", ".a", ".so", ".dylib", ".ocx", ".pyd", ".pyc", ".pyi",
        ".pch", ".ilk", ".ipdb", ".iobj", ".exp", ".res", ".rc", ".def", ".map", ".wasm",
        ".txt", ".md", ".log", ".json", ".xml", ".yaml", ".yml", ".csv", ".tsv", ".ini", ".cfg", ".toml",
        ".html", ".htm", ".css", ".js", ".ts", ".jsx", ".tsx", ".py", ".c", ".cpp", ".cc", ".h", ".hpp", ".cs", ".rs", ".go", ".java",
        ".sln", ".vcxproj", ".props", ".targets", ".cmake", ".ninja", ".tlog", ".uplugin", ".uproject",
        ".bmp", ".tga", ".dds", ".tif", ".tiff", ".psd", ".svg", ".raw", ".exr", ".hdr",
        ".wav", ".aiff", ".pcm",
        ".uasset", ".umap", ".uexp", ".ubulk", ".upk", ".pak", ".assets", ".ress", ".unity3d", ".bundle", ".vpk", ".bsa", ".ba2", ".esm", ".esp",
        ".ush", ".usf", ".shader", ".hlsl", ".glsl", ".spv",
        ".obj", ".fbx", ".stl", ".dae", ".gltf", ".ply", ".blend",
        ".doc", ".xls", ".ppt", ".rtf", ".sql", ".bak", ".tar"
    };

    private static readonly HashSet<string> HighGainTextExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".txt", ".md", ".log", ".json", ".xml", ".csv", ".sql", ".bmp", ".wav", ".tga", ".ush", ".usf"
    };

    private static readonly HashSet<string> LargeContainerExts = new(StringComparer.OrdinalIgnoreCase)
    {
        ".pak", ".vpk", ".bundle", ".unity3d", ".assets", ".tar", ".bak"
    };

    /// <summary>
    /// Maps measured Shannon entropy (0..8 b/B) to a calibrated NTFS WOF output ratio.
    /// </summary>
    public static double EntropyToWofRatio(double entropy, CompressionAlgorithm algo)
    {
        if (entropy >= EntropyIncompressibleThreshold) return 1.0;

        // Baseline normalized ratio at XPRESS8K calibrated against typical Windows WOF results
        double norm = Math.Clamp(entropy / 8.0, 0.05, 1.0);
        double x8Ratio = norm < 0.55
            ? 0.16 + norm * 0.62          // text / source / repetitive shaders
            : 0.50 + (norm - 0.55) * 1.12; // binaries / textures / dense assets

        double algoFactor = algo switch
        {
            CompressionAlgorithm.XPRESS4K => 1.09,
            CompressionAlgorithm.XPRESS8K => 1.00,
            CompressionAlgorithm.XPRESS16K => 0.92,
            CompressionAlgorithm.LZX => 0.80,
            _ => 1.0
        };

        return Math.Clamp(x8Ratio * algoFactor, 0.18, 0.98);
    }

    public static (bool IsProtected, string Reason) IsProtectedPath(string path)
    {
        string norm = Path.GetFullPath(path).TrimEnd('\\').ToLowerInvariant();
        string[] parts = norm.Split('\\', StringSplitOptions.RemoveEmptyEntries);

        if (parts.Length <= 1)
            return (true, "Drive root is protected; scan subfolders instead.");

        if (parts.Length >= 2 && ProtectedExactTopDirs.Contains(parts[1]))
            return (true, $"Critical Windows directory ({parts[1]}).");

        foreach (string kw in ProtectedSubpathKeywords)
        {
            if (norm.Contains(kw, StringComparison.Ordinal))
                return (true, $"Protected system, anti-cheat, or VM path ({kw.Trim('\\')}).");
        }

        string baseName = Path.GetFileName(norm);
        if (ProtectedFilenames.Contains(baseName))
            return (true, $"Protected OS file ({baseName}).");

        return (false, "");
    }

    public static double EstimateFileEntropy(string filePath, long fileSize)
    {
        const int chunk = 8192;
        Span<int> counts = stackalloc int[256];
        int totalRead = 0;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            byte[] buf = new byte[chunk];

            if (fileSize <= chunk * 4)
            {
                int read;
                while ((read = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    for (int i = 0; i < read; i++) counts[buf[i]]++;
                    totalRead += read;
                }
            }
            else
            {
                // Sample 4 evenly distributed slices across the file for better accuracy
                long[] offsets =
                {
                    0,
                    fileSize / 4,
                    fileSize / 2,
                    Math.Max(0, fileSize - chunk)
                };
                foreach (long off in offsets)
                {
                    fs.Seek(off, SeekOrigin.Begin);
                    int read = fs.Read(buf, 0, chunk);
                    for (int i = 0; i < read; i++) counts[buf[i]]++;
                    totalRead += read;
                }
            }
        }
        catch
        {
            return 8.0;
        }

        if (totalRead == 0) return 0.0;

        double entropy = 0.0;
        double inv = 1.0 / totalRead;
        for (int i = 0; i < 256; i++)
        {
            if (counts[i] == 0) continue;
            double p = counts[i] * inv;
            entropy -= p * Math.Log2(p);
        }
        return entropy;
    }

    public static (bool ShouldCompress, string Reason, double EstRatio) ShouldCompressFile(
        string filePath,
        long fileSize,
        HashSet<string>? extraPoorExts = null,
        bool useEntropySampling = true,
        bool skipPathCheck = false)
    {
        if (fileSize < MinFileSizeBytes)
            return (false, "Below 8 KB minimum", 1.0);

        if (!skipPathCheck)
        {
            var (prot, reason) = IsProtectedPath(filePath);
            if (prot) return (false, reason, 1.0);
        }
        else if (ProtectedFilenames.Contains(Path.GetFileName(filePath)))
        {
            return (false, "Protected OS file", 1.0);
        }

        string ext = Path.GetExtension(filePath);
        if (UnsafeExtensions.Contains(ext))
            return (false, $"Unsafe/active extension ({ext})", 1.0);

        if (IncompressibleExtensions.Contains(ext))
            return (false, $"Already compressed format ({ext})", 1.0);

        if (extraPoorExts != null && extraPoorExts.Contains(ext))
            return (false, $"Flagged poorly compressible ({ext})", 1.0);

        if (CompressibleExtensions.Contains(ext))
        {
            if (useEntropySampling && fileSize >= 16L * 1024 * 1024 && LargeContainerExts.Contains(ext))
            {
                double ent = EstimateFileEntropy(filePath, fileSize);
                if (ent >= EntropyIncompressibleThreshold)
                    return (false, $"High entropy ({ent:0.00} b/B)", 1.0);
                return (true, $"Asset ({ext}, {ent:0.00} b/B)", EntropyToWofRatio(ent, CompressionAlgorithm.XPRESS8K));
            }
            return HighGainTextExts.Contains(ext)
                ? (true, $"Text/uncompressed ({ext})", 0.44)
                : (true, $"Binary/asset ({ext})", 0.64);
        }

        if (useEntropySampling && fileSize >= 256 * 1024)
        {
            double ent = EstimateFileEntropy(filePath, fileSize);
            if (ent >= EntropyIncompressibleThreshold)
                return (false, $"High entropy ({ent:0.00} b/B)", 1.0);
            return (true, $"Entropy-checked ({ent:0.00} b/B)", EntropyToWofRatio(ent, CompressionAlgorithm.XPRESS8K));
        }

        return (true, "Default heuristic", 0.72);
    }

    public static (CompressionAlgorithm Algo, double Ratio) PickBestAlgorithm(
        string category,
        ScanProfile profile,
        OnlineMatch? onlineMatch,
        double avgAgeDays = 0.0)
    {
        bool isGameOrActive = category is "Game Library" or "Application" or "Dev / SDK";
        bool isCold = avgAgeDays >= 90.0 && !isGameOrActive;

        if (onlineMatch is { Estimates.Count: > 0 })
        {
            var ests = onlineMatch.Estimates;
            if (profile == ScanProfile.GamingFast)
            {
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS8K, out var e8) &&
                    ests.TryGetValue(CompressionAlgorithm.XPRESS4K, out var e4))
                    return (e4.Ratio - e8.Ratio) >= 0.04
                        ? (CompressionAlgorithm.XPRESS8K, e8.Ratio)
                        : (CompressionAlgorithm.XPRESS4K, e4.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS8K, out e8)) return (CompressionAlgorithm.XPRESS8K, e8.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS4K, out e4)) return (CompressionAlgorithm.XPRESS4K, e4.Ratio);
            }
            else if (profile == ScanProfile.BalancedAuto)
            {
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS8K, out var e8) &&
                    ests.TryGetValue(CompressionAlgorithm.XPRESS16K, out var e16))
                    return (e8.Ratio - e16.Ratio) >= 0.06
                        ? (CompressionAlgorithm.XPRESS16K, e16.Ratio)
                        : (CompressionAlgorithm.XPRESS8K, e8.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS8K, out e8)) return (CompressionAlgorithm.XPRESS8K, e8.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS16K, out e16)) return (CompressionAlgorithm.XPRESS16K, e16.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS4K, out var e4)) return (CompressionAlgorithm.XPRESS4K, e4.Ratio);
            }
            else if (profile == ScanProfile.MaxSpace)
            {
                if (ests.TryGetValue(CompressionAlgorithm.LZX, out var e3) &&
                    ests.TryGetValue(CompressionAlgorithm.XPRESS16K, out var e16))
                    return (!isGameOrActive || (e16.Ratio - e3.Ratio) >= 0.07)
                        ? (CompressionAlgorithm.LZX, e3.Ratio)
                        : (CompressionAlgorithm.XPRESS16K, e16.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.LZX, out e3)) return (CompressionAlgorithm.LZX, e3.Ratio);
                if (ests.TryGetValue(CompressionAlgorithm.XPRESS16K, out e16)) return (CompressionAlgorithm.XPRESS16K, e16.Ratio);
            }

            foreach (var fallback in new[]
            {
                CompressionAlgorithm.XPRESS8K,
                CompressionAlgorithm.XPRESS16K,
                CompressionAlgorithm.XPRESS4K,
                CompressionAlgorithm.LZX
            })
            {
                if (ests.TryGetValue(fallback, out var est))
                    return (fallback, est.Ratio);
            }
        }

        return profile switch
        {
            ScanProfile.GamingFast => (isGameOrActive ? CompressionAlgorithm.XPRESS4K : CompressionAlgorithm.XPRESS8K, 0.70),
            ScanProfile.MaxSpace => (isGameOrActive ? CompressionAlgorithm.XPRESS16K : CompressionAlgorithm.LZX, 0.54),
            _ when isCold => (CompressionAlgorithm.XPRESS16K, 0.58),
            _ when isGameOrActive => (CompressionAlgorithm.XPRESS8K, 0.66),
            _ => (CompressionAlgorithm.XPRESS8K, 0.64)
        };
    }

    public static (SafetyLevel Safety, string Reason) EvaluateDirectorySafety(
        string folderPath,
        WebIntelEntry? webIntel = null)
    {
        var (prot, reason) = IsProtectedPath(folderPath);
        if (prot) return (SafetyLevel.UNSAFE, reason);

        string lower = folderPath.ToLowerInvariant();
        if (webIntel != null)
        {
            if (webIntel.Classification == "unsafe_kernel_security")
                return (SafetyLevel.UNSAFE, $"Flagged as kernel/security software ({webIntel.Source}).");
            if (webIntel.Classification == "unsafe_db_vm")
                return (SafetyLevel.CAUTION, $"Flagged as database/VM software ({webIntel.Source}).");
        }

        if (lower.Contains(@"\program files", StringComparison.Ordinal))
            return (SafetyLevel.CAUTION, "Program Files folder (requires Admin; locked files skipped).");

        if (lower.Contains(@"\appdata\", StringComparison.Ordinal))
            return (SafetyLevel.CAUTION, "AppData folder (active caches and DBs skipped).");

        return (SafetyLevel.SAFE, "Standard folder; protected, active, and incompressible files skipped.");
    }
}
