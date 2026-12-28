using System.Diagnostics;
using System.Text.Json;
using SmartCompactAuto;

static void Assert(bool cond, string msg)
{
    if (!cond) throw new Exception("ASSERTION FAILED: " + msg);
}

Console.WriteLine("Running SmartCompactAuto C# native tests...");

// 1. Protected paths
foreach (string bad in new[]
{
    @"C:\Windows",
    @"C:\Windows\System32\drivers",
    @"C:\Program Files\Riot Vanguard",
    @"D:\Games\SomeGame\EasyAntiCheat",
    @"C:\pagefile.sys",
    @"C:\$Recycle.Bin"
})
{
    var (prot, _) = SafetyEngine.IsProtectedPath(bad);
    Assert(prot, $"Expected protected: {bad}");
}
var (gameProt, _) = SafetyEngine.IsProtectedPath(@"D:\SteamLibrary\steamapps\common\Counter-Strike");
Assert(!gameProt, "Steam game path should not be protected");
Console.WriteLine("  [PASS] Protected paths check");

// 2. Entropy & file rules
string tmpRoot = Path.Combine(AppContext.BaseDirectory, "_test_tmp_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmpRoot);
try
{
    string lowPath = Path.Combine(tmpRoot, "assets.dat");
    var lowBytes = new byte[300_000];
    byte[] pat = System.Text.Encoding.ASCII.GetBytes("HelloSmartCompact!");
    for (int i = 0; i < lowBytes.Length; i++) lowBytes[i] = pat[i % pat.Length];
    File.WriteAllBytes(lowPath, lowBytes);

    string highPath = Path.Combine(tmpRoot, "encrypted.dat");
    var highBytes = new byte[300_000];
    Random.Shared.NextBytes(highBytes);
    File.WriteAllBytes(highPath, highBytes);

    string zipPath = Path.Combine(tmpRoot, "archive.zip");
    File.WriteAllBytes(zipPath, new byte[20_000]);

    string dbPath = Path.Combine(tmpRoot, "state.sqlite");
    File.WriteAllBytes(dbPath, new byte[20_000]);

    double entLow = SafetyEngine.EstimateFileEntropy(lowPath, lowBytes.Length);
    double entHigh = SafetyEngine.EstimateFileEntropy(highPath, highBytes.Length);
    Assert(entLow < 5.0, $"Expected low entropy <5, got {entLow}");
    Assert(entHigh > 7.62, $"Expected high entropy >7.62, got {entHigh}");

    var (okLow, _, rLow) = SafetyEngine.ShouldCompressFile(lowPath, lowBytes.Length);
    var (okHigh, _, _) = SafetyEngine.ShouldCompressFile(highPath, highBytes.Length);
    var (okZip, _, _) = SafetyEngine.ShouldCompressFile(zipPath, 20_000);
    var (okDb, _, _) = SafetyEngine.ShouldCompressFile(dbPath, 20_000);
    Assert(okLow && rLow < 0.9, "Low-entropy file should be compressible");
    Assert(!okHigh, "High-entropy file must be skipped");
    Assert(!okZip, "ZIP archive must be skipped");
    Assert(!okDb, "SQLite DB must be skipped");
    Console.WriteLine("  [PASS] Entropy sampling & file rules");

    // 3. Online DB lookup & algorithm picker
    string cacheDir = Path.Combine(tmpRoot, "cache");
    Directory.CreateDirectory(cacheDir);
    var sampleDb = new[]
    {
        new
        {
            SteamID = 10,
            GameName = "Counter-Strike",
            FolderName = "Half-Life",
            Confidence = 2,
            CompressionResults = new[]
            {
                new { CompType = 0, BeforeBytes = 1000L, AfterBytes = 650L, TotalResults = 5 },
                new { CompType = 1, BeforeBytes = 1000L, AfterBytes = 600L, TotalResults = 10 },
                new { CompType = 2, BeforeBytes = 1000L, AfterBytes = 580L, TotalResults = 5 },
                new { CompType = 3, BeforeBytes = 1000L, AfterBytes = 480L, TotalResults = 12 },
            },
            PoorlyCompressedExtensions = new Dictionary<string, int> { [".mp3"] = 50, [".bik"] = 2 }
        }
    };
    File.WriteAllText(Path.Combine(cacheDir, "compactgui_database.json"), JsonSerializer.Serialize(sampleDb));
    var intel = new OnlineIntelligence(cacheDir);
    Assert(intel.EntryCount == 1, "Expected 1 DB entry");
    var match = intel.LookupFolder("Half-Life");
    Assert(match != null && match.PoorlyCompressedExtensions.Contains(".mp3"), "Expected Half-Life match with .mp3 exclusion");

    var (aFast, _) = SafetyEngine.PickBestAlgorithm("Game Library", ScanProfile.GamingFast, match);
    var (aBal, _) = SafetyEngine.PickBestAlgorithm("Game Library", ScanProfile.BalancedAuto, match);
    var (aMax, _) = SafetyEngine.PickBestAlgorithm("Game Library", ScanProfile.MaxSpace, match);
    Assert(aFast == CompressionAlgorithm.XPRESS8K, $"Expected XPRESS8K fast, got {aFast}");
    Assert(aBal == CompressionAlgorithm.XPRESS8K, $"Expected XPRESS8K balanced, got {aBal}");
    Assert(aMax == CompressionAlgorithm.LZX, $"Expected LZX max, got {aMax}");
    Console.WriteLine("  [PASS] Online DB lookup & algorithm picker");

    // 4. Scanner + dry run + live estimate recalculation
    string gameDir = Path.Combine(tmpRoot, "Half-Life");
    Directory.CreateDirectory(gameDir);
    File.WriteAllBytes(Path.Combine(gameDir, "engine.dll"), lowBytes);
    File.WriteAllBytes(Path.Combine(gameDir, "music.mp3"), new byte[30_000]);

    var target = await Scanner.AnalyzeDirectoryAsync(gameDir, "Custom Folder", intel, ScanProfile.BalancedAuto, useWebLookup: false);
    Assert(target != null && target.Safety == SafetyLevel.SAFE, "Expected SAFE target");
    Assert(target!.CompressibleFiles.Count == 1 && target.SkippedCount == 1, "Expected 1 compressible + 1 skipped");

    target.RecalculateEstimate(CompressionAlgorithm.XPRESS4K);
    long s4 = target.EstimatedSavingsBytes;
    target.RecalculateEstimate(CompressionAlgorithm.XPRESS8K);
    long s8 = target.EstimatedSavingsBytes;
    target.RecalculateEstimate(CompressionAlgorithm.XPRESS16K);
    long s16 = target.EstimatedSavingsBytes;
    target.RecalculateEstimate(CompressionAlgorithm.LZX);
    long sLzx = target.EstimatedSavingsBytes;
    Assert(s4 < s8 && s8 < s16 && s16 < sLzx, $"Savings should increase 4K({s4}) < 8K({s8}) < 16K({s16}) < LZX({sLzx})");

    var dryRes = await Compressor.CompressTargetAsync(target, dryRun: true);
    Assert(dryRes.Action == "dry_run" && dryRes.FilesSucceeded == 1, "Dry run should succeed");
    Console.WriteLine("  [PASS] Scanner, estimate recalculation & dry-run compression");

    // 5. Offline fallback accuracy checks
    string emptyCache = Path.Combine(tmpRoot, "empty_cache");
    Directory.CreateDirectory(emptyCache);
    var offlineNoCache = new OnlineIntelligence(emptyCache, "http://127.0.0.1:1/unreachable.json");
    var (okNoCache, msgNoCache) = await offlineNoCache.SyncDatabaseAsync(force: true);
    Assert(!okNoCache, "Unreachable URL without cache should return ok=false");
    Assert(offlineNoCache.SourceLabel == "Offline (heuristics)", $"Expected Offline (heuristics), got '{offlineNoCache.SourceLabel}'");
    Assert(msgNoCache.Contains("entropy heuristics", StringComparison.OrdinalIgnoreCase), $"Unexpected msg: {msgNoCache}");

    var offlineTarget = await Scanner.AnalyzeDirectoryAsync(gameDir, "Custom Folder", offlineNoCache, ScanProfile.BalancedAuto, useWebLookup: false);
    Assert(offlineTarget != null && offlineTarget.EstimatedSavingsBytes > 0, "Offline scan must still produce positive entropy estimate");
    Assert(offlineTarget!.EstimateConfidence.Contains("entropy", StringComparison.OrdinalIgnoreCase), $"Expected entropy confidence, got '{offlineTarget.EstimateConfidence}'");

    // Existing valid cache + unreachable URL preserves cache and still matches folders
    var offlineWithCache = new OnlineIntelligence(cacheDir, "http://127.0.0.1:1/unreachable.json");
    var (okWithCache, msgWithCache) = await offlineWithCache.SyncDatabaseAsync(force: true);
    Assert(!okWithCache, "Unreachable URL with cache should return ok=false");
    Assert(offlineWithCache.SourceLabel == "DB offline (1)", $"Expected DB offline (1), got '{offlineWithCache.SourceLabel}'");
    Assert(msgWithCache.Contains("cached database", StringComparison.OrdinalIgnoreCase), $"Unexpected msg: {msgWithCache}");
    Assert(offlineWithCache.LookupFolder("Half-Life") != null, "Cached match must remain usable when offline");
    Console.WriteLine("  [PASS] Offline fallback (no-cache heuristics & cached-DB preservation)");

    // 6. Win32 helpers & CPU monitor
    var drives = Win32Native.ListNtfsDrives();
    Assert(drives.Count > 0, "Expected at least 1 NTFS drive");
    var cpu = new Win32Native.CpuMonitor();
    _ = cpu.SampleCpuPercent();
    Thread.Sleep(50);
    double pct = cpu.SampleCpuPercent();
    Assert(pct is >= 0.0 and <= 100.0, $"Unexpected CPU%: {pct}");
    Assert(Compressor.ChunkPaths(Enumerable.Range(0, 200).Select(i => $@"C:\folder\file_{i}.dat"), 500).Count > 5, "Chunking failed");
    Console.WriteLine("  [PASS] Win32 drives, CPU monitor & batch chunking");
}
finally
{
    try { Directory.Delete(tmpRoot, recursive: true); } catch { }
}

Console.WriteLine("ALL 6 NATIVE C# TEST SUITES PASSED!");
