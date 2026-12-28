using System.Collections.Concurrent;
using System.IO;

namespace SmartCompactAuto;

public static class Scanner
{
    public const long MinAutoTargetBytes = 20L * 1024 * 1024;
    public const double MinSavingsPctForAuto = 4.0;

    private static readonly string[] CommonGameRoots =
    {
        @"Program Files\Epic Games",
        @"Program Files (x86)\Epic Games",
        "XboxGames",
        @"Program Files\GOG Galaxy\Games",
        "GOG Games",
        "Riot Games",
        @"Program Files (x86)\Ubisoft\Ubisoft Game Launcher\games",
        @"Program Files\EA Games",
        "Games"
    };

    private static readonly HashSet<string> SkipGenericTopDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "windows", "$recycle.bin", "system volume information", "recovery", "perflogs",
        "program files", "program files (x86)", "programdata", "users", "boot",
        "msocache", "config.msi", "steamlibrary", "xboxgames", "games", "riot games", "gog games"
    };

    public static List<(string Path, string Category)> DiscoverPcCandidates()
    {
        var drives = Win32Native.ListNtfsDrives();
        var candidates = new List<(string Path, string Category)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCandidate(string path, string category)
        {
            try
            {
                string norm = Path.GetFullPath(path).TrimEnd('\\');
                if (Directory.Exists(norm) && seen.Add(norm))
                    candidates.Add((norm, category));
            }
            catch
            {
                // Ignore invalid paths
            }
        }

        void AddChildren(string parent, string category)
        {
            if (!Directory.Exists(parent)) return;
            try
            {
                foreach (var di in new DirectoryInfo(parent).EnumerateDirectories())
                {
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    AddCandidate(di.FullName, category);
                }
            }
            catch
            {
                // Ignore inaccessible dirs
            }
        }

        // 1. Steam libraries
        foreach (string common in Win32Native.ParseSteamLibraries(drives))
            AddChildren(common, "Game Library");

        // 2. Other game launchers
        foreach (var d in drives)
        {
            foreach (string rel in CommonGameRoots)
                AddChildren(Path.Combine(d.Root, rel), "Game Library");
        }

        // 3. Program Files
        var skipPf = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "steam", "epic games", "gog galaxy", "ubisoft", "ea games", "windowsapps", "common files"
        };
        foreach (var d in drives)
        {
            foreach (string pf in new[] { "Program Files", "Program Files (x86)" })
            {
                string pfPath = Path.Combine(d.Root, pf);
                if (!Directory.Exists(pfPath)) continue;
                try
                {
                    foreach (var di in new DirectoryInfo(pfPath).EnumerateDirectories())
                    {
                        if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if (skipPf.Contains(di.Name)) continue;
                        AddCandidate(di.FullName, "Application");
                    }
                }
                catch
                {
                    // Ignore
                }
            }
        }

        // 4. User folders
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home) && Directory.Exists(home))
        {
            foreach (var (name, cat) in new[]
            {
                ("Documents", "User Documents"),
                ("Downloads", "Downloads"),
                ("Desktop", "User Files"),
                ("Pictures", "Media"),
                ("Videos", "Media"),
                ("Music", "Media")
            })
            {
                AddCandidate(Path.Combine(home, name), cat);
            }

            var skipUser = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "appdata", "documents", "downloads", "desktop", "pictures", "videos", "music",
                "onedrive", "contacts", "favorites", "links", "saved games", "searches", "3d objects"
            };
            var allowDot = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".gradle", ".cargo", ".nuget", ".android", ".vscode", ".conda"
            };

            try
            {
                foreach (var di in new DirectoryInfo(home).EnumerateDirectories())
                {
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (skipUser.Contains(di.Name)) continue;
                    if (di.Name.StartsWith('.'))
                    {
                        if (allowDot.Contains(di.Name))
                            AddCandidate(di.FullName, "Dev / SDK");
                        continue;
                    }
                    AddCandidate(di.FullName, "User / Dev Folder");
                }
            }
            catch
            {
                // Ignore
            }
        }

        // 5. Remaining top-level folders across drives
        foreach (var d in drives)
        {
            try
            {
                foreach (var di in new DirectoryInfo(d.Root).EnumerateDirectories())
                {
                    if ((di.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (SkipGenericTopDirs.Contains(di.Name) || di.Name.StartsWith('$')) continue;
                    string prefix = di.FullName.TrimEnd('\\') + "\\";
                    if (seen.Any(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) continue;
                    AddCandidate(di.FullName, "Drive Folder");
                }
            }
            catch
            {
                // Ignore
            }
        }

        return candidates;
    }

    private static IEnumerable<FileInfo> EnumerateFilesSafe(string rootDir, CancellationToken ct)
    {
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            if (ct.IsCancellationRequested) yield break;
            string current = stack.Pop();

            IEnumerable<FileSystemInfo> entries;
            try
            {
                entries = new DirectoryInfo(current).EnumerateFileSystemInfos();
            }
            catch
            {
                continue;
            }

            foreach (var fsi in entries)
            {
                if (ct.IsCancellationRequested) yield break;
                if ((fsi.Attributes & FileAttributes.ReparsePoint) != 0) continue;

                if (fsi is DirectoryInfo di)
                {
                    var (prot, _) = SafetyEngine.IsProtectedPath(di.FullName);
                    if (!prot) stack.Push(di.FullName);
                }
                else if (fsi is FileInfo fi)
                {
                    yield return fi;
                }
            }
        }
    }

    public static async Task<ScanTarget?> AnalyzeDirectoryAsync(
        string dirPath,
        string category,
        OnlineIntelligence intel,
        ScanProfile profile = ScanProfile.BalancedAuto,
        bool useWebLookup = true,
        bool useEntropy = true,
        Action<int>? fileProgressCb = null,
        CancellationToken ct = default)
    {
        string normPath = Path.GetFullPath(dirPath).TrimEnd('\\');
        string displayName = Path.GetFileName(normPath);
        if (string.IsNullOrEmpty(displayName)) displayName = normPath;

        var (prot, protReason) = SafetyEngine.IsProtectedPath(normPath);
        if (prot)
        {
            return new ScanTarget
            {
                Path = normPath,
                DisplayName = displayName,
                Category = category,
                Safety = SafetyLevel.UNSAFE,
                SafetyReason = protReason,
                DecisionSource = "Hard Safety Rule",
                RecommendedAlgo = CompressionAlgorithm.NONE,
                SelectedAlgo = CompressionAlgorithm.NONE,
                LogicalBytes = 0,
                OnDiskBytes = 0,
                EstimatedAfterBytes = 0,
                TotalFiles = 0,
                Enabled = false
            };
        }

        var onlineMatch = intel.LookupFolder(displayName);
        var poorExts = onlineMatch != null
            ? new HashSet<string>(onlineMatch.PoorlyCompressedExtensions, StringComparer.OrdinalIgnoreCase)
            : null;

        long logicalTotal = 0;
        long onDiskTotal = 0;
        int totalFiles = 0;
        var compressibleFiles = new List<string>();
        var sampleCandidates = new List<(string Path, long Size)>();
        long compressibleOnDisk = 0;
        long heuristicAfterSum = 0;
        int skippedCount = 0;
        var excludedExts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        double ageSumDays = 0.0;
        DateTime nowUtc = DateTime.UtcNow;

        foreach (var fi in EnumerateFilesSafe(normPath, ct))
        {
            if (ct.IsCancellationRequested) return null;

            long fsize;
            DateTime mtimeUtc;
            try
            {
                fsize = fi.Length;
                mtimeUtc = fi.LastWriteTimeUtc;
            }
            catch
            {
                continue;
            }

            long onDisk = fsize >= 65536
                ? Win32Native.GetCompressedFileSize(fi.FullName, fsize)
                : fsize;

            logicalTotal += fsize;
            onDiskTotal += onDisk;
            totalFiles++;

            if (fileProgressCb != null && totalFiles % 2500 == 0)
                fileProgressCb(totalFiles);

            double ageDays = Math.Max(0.0, (nowUtc - mtimeUtc).TotalDays);
            ageSumDays += ageDays;

            double ratio = fsize > 0 ? (double)onDisk / fsize : 1.0;
            if (ratio < 0.90)
            {
                skippedCount++;
                continue;
            }

            // Defer entropy sampling so we can sample the LARGEST files first (much more accurate)
            var (ok, _, estRatio) = SafetyEngine.ShouldCompressFile(
                fi.FullName, fsize, poorExts, useEntropySampling: false, skipPathCheck: true);

            if (ok)
            {
                compressibleFiles.Add(fi.FullName);
                compressibleOnDisk += onDisk;
                heuristicAfterSum += (long)(onDisk * estRatio);
                if (useEntropy && onDisk >= 65536)
                    sampleCandidates.Add((fi.FullName, onDisk));
            }
            else
            {
                skippedCount++;
                if (!string.IsNullOrEmpty(fi.Extension))
                    excludedExts.Add(fi.Extension.ToLowerInvariant());
            }
        }

        if (totalFiles == 0) return null;

        // Byte-weighted Shannon entropy sample across up to 28 of the largest compressible files
        double weightedEntropy = 0.0;
        if (useEntropy && sampleCandidates.Count > 0)
        {
            long weightSum = 0;
            double entropySum = 0.0;
            foreach (var (sPath, sSize) in sampleCandidates.OrderByDescending(x => x.Size).Take(28))
            {
                if (ct.IsCancellationRequested) return null;
                double ent = SafetyEngine.EstimateFileEntropy(sPath, sSize);
                if (ent >= 0.0 && ent <= 8.0)
                {
                    entropySum += ent * sSize;
                    weightSum += sSize;
                }
            }
            if (weightSum > 0)
                weightedEntropy = entropySum / weightSum;
        }

        double avgAge = ageSumDays / Math.Max(1, totalFiles);

        WebIntelEntry? webIntel = null;
        if (onlineMatch == null && useWebLookup && logicalTotal >= 50L * 1024 * 1024)
        {
            webIntel = await intel.LookupWebContextAsync(displayName, ct).ConfigureAwait(false);
        }

        var (safety, safetyReason) = SafetyEngine.EvaluateDirectorySafety(normPath, webIntel);
        if (safety == SafetyLevel.UNSAFE)
        {
            return new ScanTarget
            {
                Path = normPath,
                DisplayName = displayName,
                Category = category,
                Safety = SafetyLevel.UNSAFE,
                SafetyReason = safetyReason,
                DecisionSource = webIntel != null ? webIntel.Source : "Safety Rule",
                RecommendedAlgo = CompressionAlgorithm.NONE,
                SelectedAlgo = CompressionAlgorithm.NONE,
                LogicalBytes = logicalTotal,
                OnDiskBytes = onDiskTotal,
                EstimatedAfterBytes = onDiskTotal,
                TotalFiles = totalFiles,
                SkippedCount = totalFiles,
                ExcludedExtensions = excludedExts.ToList(),
                OnlineMatch = onlineMatch,
                Enabled = false
            };
        }

        var (recAlgo, _) = SafetyEngine.PickBestAlgorithm(category, profile, onlineMatch, avgAge);
        string decisionSource = onlineMatch != null
            ? $"CompactGUI DB (Conf {onlineMatch.Confidence})"
            : webIntel != null
                ? $"{webIntel.Source} + Entropy"
                : weightedEntropy > 0
                    ? $"Entropy ({weightedEntropy:0.0} b/B)"
                    : "Extension Rules";

        string estConf = onlineMatch != null
            ? (onlineMatch.Confidence >= 2 ? "High (CompactGUI DB)" : "Medium (CompactGUI DB)")
            : weightedEntropy > 0
                ? "Medium (Size-weighted entropy)"
                : "Low (Extension heuristic)";

        var target = new ScanTarget
        {
            Path = normPath,
            DisplayName = displayName,
            Category = category,
            Safety = safety,
            SafetyReason = safetyReason,
            DecisionSource = decisionSource,
            RecommendedAlgo = recAlgo,
            SelectedAlgo = recAlgo,
            LogicalBytes = logicalTotal,
            OnDiskBytes = onDiskTotal,
            EstimatedAfterBytes = onDiskTotal,
            TotalFiles = totalFiles,
            CompressibleFiles = compressibleFiles,
            SkippedCount = skippedCount,
            ExcludedExtensions = excludedExts.ToList(),
            OnlineMatch = onlineMatch,
            CompressibleOnDiskBytes = compressibleOnDisk,
            BaseHeuristicAfterBytes = heuristicAfterSum,
            SampledEntropy = weightedEntropy,
            EstimateConfidence = estConf
        };
        target.RecalculateEstimate(recAlgo);
        target.Enabled = safety == SafetyLevel.SAFE &&
                         compressibleFiles.Count > 0 &&
                         target.EstimatedSavingsPct >= MinSavingsPctForAuto;
        return target;
    }

    public static async Task<List<ScanTarget>> ScanPcAsync(
        OnlineIntelligence intel,
        ScanProfile profile = ScanProfile.BalancedAuto,
        List<string>? customPaths = null,
        bool useWebLookup = true,
        long minSizeBytes = MinAutoTargetBytes,
        Action<int, int, string>? progressCb = null,
        Action<ScanTarget>? targetCb = null,
        CancellationToken ct = default)
    {
        List<(string Path, string Category)> candidates = customPaths is { Count: > 0 }
            ? customPaths.Where(Directory.Exists).Select(p => (Path: System.IO.Path.GetFullPath(p).TrimEnd('\\'), Category: "Custom Folder")).ToList()
            : DiscoverPcCandidates();

        long effectiveMin = customPaths is { Count: > 0 } ? 0 : minSizeBytes;
        int total = candidates.Count;
        var results = new ConcurrentBag<ScanTarget>();
        int completed = 0;

        if (total == 0) return new List<ScanTarget>();

        var opts = new ParallelOptions
        {
            MaxDegreeOfParallelism = Math.Min(3, total),
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(candidates, opts, async (cand, token) =>
            {
                var target = await AnalyzeDirectoryAsync(
                    cand.Path, cand.Category, intel, profile, useWebLookup, useEntropy: true,
                    fileProgressCb: fcnt =>
                        progressCb?.Invoke(Volatile.Read(ref completed), total, $"{cand.Path} ({fcnt:N0} files...)"),
                    ct: token).ConfigureAwait(false);

                int done = Interlocked.Increment(ref completed);
                progressCb?.Invoke(done, total, cand.Path);

                if (target == null) return;
                if (target.LogicalBytes < effectiveMin && target.Safety != SafetyLevel.UNSAFE) return;
                if (target.Safety == SafetyLevel.UNSAFE && target.LogicalBytes < effectiveMin && customPaths == null) return;

                results.Add(target);
                targetCb?.Invoke(target);
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Return partial results collected so far
        }

        return results
            .OrderBy(t => t.Safety == SafetyLevel.UNSAFE ? 1 : 0)
            .ThenByDescending(t => t.EstimatedSavingsBytes)
            .ThenByDescending(t => t.OnDiskBytes)
            .ToList();
    }
}
