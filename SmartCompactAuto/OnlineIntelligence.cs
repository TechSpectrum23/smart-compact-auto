using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SmartCompactAuto;

public sealed class WebIntelEntry
{
    public double Ts { get; set; }
    public string Source { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Classification { get; set; } = "general_app";
}

public sealed class OnlineIntelligence
{
    public const string CompactGuiRepoUrl = "https://github.com/IridiumIO/CompactGUI";
    private const string CompactGuiDbUrl =
        "https://raw.githubusercontent.com/IridiumIO/CompactGUI/database/database.json";
    private const string WikipediaSummaryUrl =
        "https://en.wikipedia.org/api/rest_v1/page/summary/";
    private const string DdgInstantUrl =
        "https://api.duckduckgo.com/?q={0}&format=json&no_html=1&skip_disambig=1";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly string _cacheDir;
    private readonly string _dbCachePath;
    private readonly string _webCachePath;
    private readonly string _dbUrl;
    private readonly object _lock = new();

    private Dictionary<string, List<JsonElement>> _folderIndex = new();
    private Dictionary<string, JsonElement> _gameIndex = new();
    private Dictionary<string, WebIntelEntry> _webCache = new(StringComparer.OrdinalIgnoreCase);

    public int EntryCount { get; private set; }
    public string SourceLabel { get; private set; } = "Local heuristics";

    public OnlineIntelligence(string? customCacheDir = null, string? dbUrlOverride = null)
    {
        _cacheDir = customCacheDir ?? Path.Combine(GetAppDataDir(), "cache");
        Directory.CreateDirectory(_cacheDir);
        _dbCachePath = Path.Combine(_cacheDir, "compactgui_database.json");
        _webCachePath = Path.Combine(_cacheDir, "web_intel_cache.json");
        _dbUrl = string.IsNullOrWhiteSpace(dbUrlOverride) ? CompactGuiDbUrl : dbUrlOverride;

        LoadWebCache();
        LoadCachedDb();
    }

    public static string GetAppDataDir()
    {
        string? env = Environment.GetEnvironmentVariable("SMARTCOMPACT_DATA_DIR");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string candidate in new[]
        {
            env ?? "",
            string.IsNullOrWhiteSpace(local) ? "" : Path.Combine(local, "SmartCompact"),
            Path.Combine(AppContext.BaseDirectory, ".smartcompact_data")
        })
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            try
            {
                Directory.CreateDirectory(candidate);
                string probe = Path.Combine(candidate, ".write_probe");
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return candidate;
            }
            catch
            {
                // Try next fallback location
            }
        }
        return AppContext.BaseDirectory;
    }

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("SmartCompactAuto/0.1.0-beta (+https://github.com/TechSpectrum23/smart-compact-auto)");
        return c;
    }

    private static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        string s = name.ToLowerInvariant().Trim();
        s = Regex.Replace(s, @"\(.*?\)|\[.*?\]", " ");
        s = Regex.Replace(s, @"[^a-z0-9]+", "");
        return s;
    }

    public bool IsCacheFresh()
    {
        if (!File.Exists(_dbCachePath)) return false;
        return (DateTime.UtcNow - File.GetLastWriteTimeUtc(_dbCachePath)) < CacheTtl;
    }

    private void LoadWebCache()
    {
        if (!File.Exists(_webCachePath)) return;
        try
        {
            var data = JsonSerializer.Deserialize<Dictionary<string, WebIntelEntry>>(File.ReadAllText(_webCachePath));
            if (data != null)
                _webCache = new Dictionary<string, WebIntelEntry>(data, StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            _webCache = new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveWebCache()
    {
        try
        {
            string tmp = _webCachePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_webCache));
            File.Move(tmp, _webCachePath, overwrite: true);
        }
        catch
        {
            // Cache write is best-effort
        }
    }

    private bool LoadCachedDb()
    {
        if (!File.Exists(_dbCachePath)) return false;
        try
        {
            string json = File.ReadAllText(_dbCachePath);
            BuildIndex(json);
            SourceLabel = IsCacheFresh()
                ? $"DB cached ({EntryCount:N0})"
                : $"DB stale ({EntryCount:N0})";
            return EntryCount > 0;
        }
        catch
        {
            EntryCount = 0;
            SourceLabel = "Offline (heuristics)";
            return false;
        }
    }

    private void BuildIndex(string json)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Database payload is not a JSON array.");

        var fIdx = new Dictionary<string, List<JsonElement>>();
        var gIdx = new Dictionary<string, JsonElement>();
        int count = 0;

        foreach (var item in doc.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var cloned = item.Clone();
            count++;

            string fname = cloned.TryGetProperty("FolderName", out var fn) ? fn.GetString() ?? "" : "";
            string gname = cloned.TryGetProperty("GameName", out var gn) ? gn.GetString() ?? "" : "";

            string nf = NormalizeName(fname);
            string ng = NormalizeName(gname);

            if (!string.IsNullOrEmpty(nf))
            {
                if (!fIdx.TryGetValue(nf, out var list))
                {
                    list = new List<JsonElement>();
                    fIdx[nf] = list;
                }
                list.Add(cloned);
            }

            if (!string.IsNullOrEmpty(ng))
            {
                int conf = cloned.TryGetProperty("Confidence", out var c) && c.TryGetInt32(out int cv) ? cv : 0;
                if (!gIdx.TryGetValue(ng, out var existing))
                {
                    gIdx[ng] = cloned;
                }
                else
                {
                    int exConf = existing.TryGetProperty("Confidence", out var ec) && ec.TryGetInt32(out int ecv) ? ecv : 0;
                    if (conf > exConf) gIdx[ng] = cloned;
                }
            }
        }

        lock (_lock)
        {
            _folderIndex = fIdx;
            _gameIndex = gIdx;
            EntryCount = count;
        }
    }

    public async Task<(bool Ok, string Message)> SyncDatabaseAsync(bool force = false, CancellationToken ct = default)
    {
        if (!force && IsCacheFresh() && EntryCount > 0)
            return (true, $"Using cached CompactGUI database ({EntryCount:N0} entries).");

        try
        {
            using var resp = await Http.GetAsync(_dbUrl, ct).ConfigureAwait(false);
            if (resp.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
            {
                return FallbackOnSyncError("Database endpoint moved or is unavailable (HTTP " + (int)resp.StatusCode + ")");
            }
            if (!resp.IsSuccessStatusCode)
            {
                return FallbackOnSyncError("HTTP " + (int)resp.StatusCode + " " + resp.ReasonPhrase);
            }

            string text = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text) || text.Length < 100)
                return FallbackOnSyncError("Empty or truncated database response");

            // Validate before swapping live index or overwriting local cache
            BuildIndex(text);
            if (EntryCount < 50)
                return FallbackOnSyncError("Unexpected database schema");

            try
            {
                string tmp = _dbCachePath + ".tmp";
                await File.WriteAllTextAsync(tmp, text, ct).ConfigureAwait(false);
                File.Move(tmp, _dbCachePath, overwrite: true);
            }
            catch
            {
                // Still usable in memory for this session
            }

            SourceLabel = $"DB synced ({EntryCount:N0})";
            return (true, $"Synced {EntryCount:N0} community profiles from CompactGUI.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return FallbackOnSyncError("Request timed out");
        }
        catch (HttpRequestException ex)
        {
            return FallbackOnSyncError(ex.Message);
        }
        catch (JsonException)
        {
            return FallbackOnSyncError("Invalid JSON received from database host");
        }
        catch (Exception ex)
        {
            return FallbackOnSyncError(ex.Message);
        }
    }

    private (bool Ok, string Message) FallbackOnSyncError(string reason)
    {
        if (EntryCount > 0)
        {
            SourceLabel = $"DB offline ({EntryCount:N0})";
            return (false, $"DB sync skipped ({reason}). Using cached database ({EntryCount:N0} entries).");
        }
        SourceLabel = "Offline (heuristics)";
        return (false, $"DB sync skipped ({reason}). Continuing with local entropy heuristics.");
    }

    public OnlineMatch? LookupFolder(string folderName)
    {
        string norm = NormalizeName(folderName);
        if (string.IsNullOrEmpty(norm)) return null;

        JsonElement? best = null;
        lock (_lock)
        {
            if (_folderIndex.TryGetValue(norm, out var candidates) && candidates.Count > 0)
            {
                best = candidates.OrderByDescending(GetEntryScore).First();
            }
            else if (_gameIndex.TryGetValue(norm, out var gameMatch))
            {
                best = gameMatch;
            }
        }

        if (best is not { } item) return null;

        var estimates = new Dictionary<CompressionAlgorithm, AlgoEstimate>();
        if (item.TryGetProperty("CompressionResults", out var resArr) && resArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in resArr.EnumerateArray())
            {
                int compType = r.TryGetProperty("CompType", out var ctEl) && ctEl.TryGetInt32(out int ctVal) ? ctVal : -1;
                long before = r.TryGetProperty("BeforeBytes", out var bEl) && bEl.TryGetInt64(out long bVal) ? bVal : 0;
                long after = r.TryGetProperty("AfterBytes", out var aEl) && aEl.TryGetInt64(out long aVal) ? aVal : 0;
                int count = r.TryGetProperty("TotalResults", out var trEl) && trEl.TryGetInt32(out int trVal) ? trVal : 0;

                if (before > 0 && after > 0 && compType is >= 0 and <= 3)
                {
                    var algo = compType switch
                    {
                        0 => CompressionAlgorithm.XPRESS4K,
                        1 => CompressionAlgorithm.XPRESS8K,
                        2 => CompressionAlgorithm.XPRESS16K,
                        _ => CompressionAlgorithm.LZX
                    };
                    estimates[algo] = new AlgoEstimate(algo, before, after, count);
                }
            }
        }

        var poorExts = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        if (item.TryGetProperty("PoorlyCompressedExtensions", out var poorObj) && poorObj.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in poorObj.EnumerateObject())
            {
                if (prop.Value.TryGetInt32(out int cnt) && cnt >= 1)
                {
                    string ext = prop.Name.StartsWith('.') ? prop.Name.ToLowerInvariant() : "." + prop.Name.ToLowerInvariant();
                    poorExts.Add(ext);
                }
            }
        }

        string gameName = item.TryGetProperty("GameName", out var gn) ? gn.GetString() ?? folderName : folderName;
        string fName = item.TryGetProperty("FolderName", out var fn) ? fn.GetString() ?? folderName : folderName;
        int conf = item.TryGetProperty("Confidence", out var cf) && cf.TryGetInt32(out int cfv) ? cfv : 0;
        int? steamId = item.TryGetProperty("SteamID", out var sid) && sid.TryGetInt32(out int sidv) ? sidv : null;

        return new OnlineMatch
        {
            Name = gameName,
            FolderName = fName,
            Source = "CompactGUI DB",
            Confidence = conf,
            Estimates = estimates,
            PoorlyCompressedExtensions = poorExts.ToList(),
            SteamId = steamId
        };
    }

    private static (int Conf, long TotalResults) GetEntryScore(JsonElement el)
    {
        int conf = el.TryGetProperty("Confidence", out var c) && c.TryGetInt32(out int cv) ? cv : 0;
        long total = 0;
        if (el.TryGetProperty("CompressionResults", out var res) && res.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in res.EnumerateArray())
            {
                if (r.TryGetProperty("TotalResults", out var tr) && tr.TryGetInt32(out int tv))
                    total += tv;
            }
        }
        return (conf, total);
    }

    public async Task<WebIntelEntry?> LookupWebContextAsync(string appOrFolderName, CancellationToken ct = default)
    {
        string clean = Regex.Replace(appOrFolderName, @"[_.\-]+", " ").Trim();
        if (clean.Length < 3) return null;

        double nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        lock (_lock)
        {
            if (_webCache.TryGetValue(clean, out var cached) && (nowUnix - cached.Ts) < 7 * 86400)
                return cached;
        }

        string summary = "";
        string source = "";

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(3.5));

        try
        {
            string url = string.Format(DdgInstantUrl, Uri.EscapeDataString($"{clean} software"));
            string body = await Http.GetStringAsync(url, timeoutCts.Token).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("AbstractText", out var abs))
            {
                string txt = (abs.GetString() ?? "").Trim();
                if (!string.IsNullOrEmpty(txt))
                {
                    summary = txt[..Math.Min(400, txt.Length)];
                    source = "Web Lookup";
                }
            }
        }
        catch
        {
            // Ignore transient lookup errors
        }

        if (string.IsNullOrEmpty(summary))
        {
            try
            {
                string url = WikipediaSummaryUrl + Uri.EscapeDataString(clean.Replace(' ', '_'));
                string body = await Http.GetStringAsync(url, timeoutCts.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("extract", out var ext))
                {
                    string txt = (ext.GetString() ?? "").Trim();
                    if (!string.IsNullOrEmpty(txt))
                    {
                        summary = txt[..Math.Min(400, txt.Length)];
                        source = "Web Lookup";
                    }
                }
            }
            catch
            {
                // Ignore
            }
        }

        if (string.IsNullOrEmpty(summary)) return null;

        string lower = summary.ToLowerInvariant();
        string cls = "general_app";
        if (ContainsAny(lower, "anti-cheat", "anticheat", "kernel-level", "kernel driver", "antivirus", "endpoint security", "firewall"))
            cls = "unsafe_kernel_security";
        else if (ContainsAny(lower, "relational database", "database management", "sql server", "nosql", "virtual machine", "hypervisor", "virtualization"))
            cls = "unsafe_db_vm";
        else if (ContainsAny(lower, "video game", "action role-playing", "first-person shooter", "multiplayer", "game engine"))
            cls = "game";
        else if (ContainsAny(lower, "software development", "integrated development", "compiler", "programming language", "sdk"))
            cls = "devtools";

        var entry = new WebIntelEntry
        {
            Ts = nowUnix,
            Source = source,
            Summary = summary,
            Classification = cls
        };

        lock (_lock)
        {
            _webCache[clean] = entry;
            SaveWebCache();
        }
        return entry;
    }

    private static bool ContainsAny(string haystack, params string[] needles)
    {
        foreach (string n in needles)
            if (haystack.Contains(n, StringComparison.Ordinal)) return true;
        return false;
    }
}
