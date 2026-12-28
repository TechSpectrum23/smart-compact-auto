using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace SmartCompactAuto;

public sealed record CompressionProgressInfo(
    string TargetName,
    int FilesProcessed,
    int TotalFiles,
    long BytesProcessed,
    long TotalBytes,
    double BytesPerSecond,
    double FilesPerSecond,
    double EtaSeconds);

public sealed class Compressor
{
    private const int MaxCmdChars = 6000;

    private static string HistoryPath => Path.Combine(OnlineIntelligence.GetAppDataDir(), "history.json");

    public static void AppendHistory(object entry)
    {
        try
        {
            var list = new List<JsonElement>();
            if (File.Exists(HistoryPath))
            {
                var existing = JsonSerializer.Deserialize<List<JsonElement>>(File.ReadAllText(HistoryPath));
                if (existing != null) list.AddRange(existing);
            }
            var newEl = JsonSerializer.SerializeToElement(entry);
            list.Insert(0, newEl);
            if (list.Count > 200) list = list.Take(200).ToList();

            string tmp = HistoryPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(list, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, HistoryPath, overwrite: true);
        }
        catch
        {
            // History write is best-effort
        }
    }

    public static List<List<string>> ChunkPaths(IEnumerable<string> paths, int maxChars = MaxCmdChars)
    {
        var chunks = new List<List<string>>();
        var cur = new List<string>();
        int curLen = 0;

        foreach (string p in paths)
        {
            int plen = p.Length + 3;
            if (cur.Count > 0 && curLen + plen > maxChars)
            {
                chunks.Add(cur);
                cur = new List<string> { p };
                curLen = plen;
            }
            else
            {
                cur.Add(p);
                curLen += plen;
            }
        }
        if (cur.Count > 0) chunks.Add(cur);
        return chunks;
    }

    private static long MeasureFilesOnDisk(IEnumerable<string> files)
    {
        long total = 0;
        foreach (string f in files)
        {
            try
            {
                long sz = new FileInfo(f).Length;
                total += sz >= 65536 ? Win32Native.GetCompressedFileSize(f, sz) : sz;
            }
            catch
            {
                // Ignore missing or locked files
            }
        }
        return total;
    }

    public static async Task<CompressionResult> CompressTargetAsync(
        ScanTarget target,
        bool forceRecompress = false,
        bool dryRun = false,
        Action<CompressionProgressInfo>? progressCb = null,
        ManualResetEventSlim? pauseGate = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var algo = target.SelectedAlgo;

        var existingFiles = new List<(string Path, long Size)>();
        long totalCompressibleBytes = 0;
        foreach (string f in target.CompressibleFiles)
        {
            try
            {
                var fi = new FileInfo(f);
                if (fi.Exists)
                {
                    existingFiles.Add((f, fi.Length));
                    totalCompressibleBytes += fi.Length;
                }
            }
            catch
            {
                // File removed between scan and compress
            }
        }

        if (algo == CompressionAlgorithm.NONE || existingFiles.Count == 0)
        {
            return new CompressionResult(
                target.Path, target.DisplayName, algo, "compress",
                0, 0, 0, target.OnDiskBytes, target.OnDiskBytes, 0.0, new List<string>());
        }

        long beforeOnDisk = await Task.Run(() => MeasureFilesOnDisk(existingFiles.Select(x => x.Path)), ct)
            .ConfigureAwait(false);

        if (dryRun)
        {
            return new CompressionResult(
                target.Path, target.DisplayName, algo, "dry_run",
                existingFiles.Count, existingFiles.Count, 0,
                beforeOnDisk, target.EstimatedAfterBytes, sw.Elapsed.TotalSeconds, new List<string>());
        }

        var sizeMap = existingFiles.ToDictionary(x => x.Path, x => x.Size, StringComparer.OrdinalIgnoreCase);
        var batches = ChunkPaths(existingFiles.Select(x => x.Path));

        int processed = 0;
        int succeeded = 0;
        int failed = 0;
        long bytesDone = 0;
        var errors = new ConcurrentQueue<string>();

        int maxParallel = batches.Count >= 4 ? Math.Min(2, Math.Max(1, Environment.ProcessorCount / 4)) : 1;
        var opts = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxParallel,
            CancellationToken = ct
        };

        try
        {
            await Parallel.ForEachAsync(batches, opts, async (batch, token) =>
            {
                pauseGate?.Wait(token);
                token.ThrowIfCancellationRequested();

                var psi = new ProcessStartInfo
                {
                    FileName = "compact.exe",
                    CreateNoWindow = true,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                psi.ArgumentList.Add("/C");
                psi.ArgumentList.Add("/I");
                psi.ArgumentList.Add("/Q");
                psi.ArgumentList.Add($"/EXE:{algo}");
                if (forceRecompress) psi.ArgumentList.Add("/F");
                foreach (string f in batch) psi.ArgumentList.Add(f);

                try
                {
                    using var proc = Process.Start(psi);
                    if (proc == null)
                    {
                        Interlocked.Add(ref failed, batch.Count);
                    }
                    else
                    {
                        // Keep worker priority below normal so desktop UI stays responsive
                        try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }

                        var outTask = proc.StandardOutput.ReadToEndAsync(token);
                        var errTask = proc.StandardError.ReadToEndAsync(token);
                        await proc.WaitForExitAsync(token).ConfigureAwait(false);
                        string stderr = await errTask.ConfigureAwait(false);
                        _ = await outTask.ConfigureAwait(false);

                        if (proc.ExitCode == 0)
                        {
                            Interlocked.Add(ref succeeded, batch.Count);
                        }
                        else
                        {
                            var errLines = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                            int batchFails = Math.Min(batch.Count, Math.Max(1, errLines.Length));
                            Interlocked.Add(ref failed, batchFails);
                            Interlocked.Add(ref succeeded, Math.Max(0, batch.Count - batchFails));
                            foreach (string ln in errLines.Take(3))
                            {
                                if (errors.Count < 15) errors.Enqueue(ln);
                            }
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Add(ref failed, batch.Count);
                    if (errors.Count < 15) errors.Enqueue(ex.Message);
                }

                long batchBytes = batch.Sum(f => sizeMap.GetValueOrDefault(f, 0L));
                int doneFiles = Interlocked.Add(ref processed, batch.Count);
                long doneB = Interlocked.Add(ref bytesDone, batchBytes);
                double elapsed = Math.Max(0.1, sw.Elapsed.TotalSeconds);
                double bps = doneB / elapsed;
                double fps = doneFiles / elapsed;
                double eta = bps > 1024 ? Math.Max(0, (totalCompressibleBytes - doneB) / bps) : -1;

                progressCb?.Invoke(new CompressionProgressInfo(
                    target.DisplayName,
                    doneFiles,
                    existingFiles.Count,
                    doneB,
                    totalCompressibleBytes,
                    bps,
                    fps,
                    eta));
            }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Cancelled cleanly
        }

        long afterOnDisk = await Task.Run(() => MeasureFilesOnDisk(existingFiles.Select(x => x.Path)), CancellationToken.None)
            .ConfigureAwait(false);

        var res = new CompressionResult(
            target.Path,
            target.DisplayName,
            algo,
            "compress",
            processed,
            succeeded,
            failed,
            beforeOnDisk,
            afterOnDisk,
            sw.Elapsed.TotalSeconds,
            errors.ToList());

        AppendHistory(new
        {
            timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            action = "compress",
            path = target.Path,
            name = target.DisplayName,
            algorithm = algo.ToString(),
            files_succeeded = succeeded,
            files_failed = failed,
            bytes_before = beforeOnDisk,
            bytes_after = afterOnDisk,
            bytes_saved = res.BytesSaved
        });

        return res;
    }

    public static async Task<CompressionResult> DecompressDirectoryAsync(
        string dirPath,
        string? displayName = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string norm = Path.GetFullPath(dirPath).TrimEnd('\\');
        string name = displayName ?? Path.GetFileName(norm);
        if (string.IsNullOrEmpty(name)) name = norm;

        var allFiles = await Task.Run(() =>
        {
            var list = new List<string>();
            try
            {
                list.AddRange(Directory.EnumerateFiles(norm, "*", SearchOption.AllDirectories));
            }
            catch
            {
                // Ignore partial access errors
            }
            return list;
        }, ct).ConfigureAwait(false);

        long beforeBytes = await Task.Run(() => MeasureFilesOnDisk(allFiles), ct).ConfigureAwait(false);
        var errors = new List<string>();

        foreach (string[] args in new[]
        {
            new[] { "/U", $"/S:{norm}", "/I", "/Q", "/EXE" },
            new[] { "/U", $"/S:{norm}", "/I", "/Q" }
        })
        {
            ct.ThrowIfCancellationRequested();
            var psi = new ProcessStartInfo
            {
                FileName = "compact.exe",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (string a in args) psi.ArgumentList.Add(a);

            using var proc = Process.Start(psi);
            if (proc != null)
            {
                try { proc.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
                string err = await proc.StandardError.ReadToEndAsync(ct).ConfigureAwait(false);
                _ = await proc.StandardOutput.ReadToEndAsync(ct).ConfigureAwait(false);
                await proc.WaitForExitAsync(ct).ConfigureAwait(false);
                if (proc.ExitCode != 0 && !string.IsNullOrWhiteSpace(err))
                {
                    errors.AddRange(err.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(5));
                }
            }
        }

        long afterBytes = await Task.Run(() => MeasureFilesOnDisk(allFiles), CancellationToken.None).ConfigureAwait(false);
        var res = new CompressionResult(
            norm, name, CompressionAlgorithm.NONE, "decompress",
            allFiles.Count, allFiles.Count, 0, beforeBytes, afterBytes, sw.Elapsed.TotalSeconds, errors);

        AppendHistory(new
        {
            timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            action = "decompress",
            path = norm,
            name,
            algorithm = "NONE",
            files_succeeded = allFiles.Count,
            files_failed = 0,
            bytes_before = beforeBytes,
            bytes_after = afterBytes,
            bytes_saved = res.BytesSaved
        });

        return res;
    }
}
