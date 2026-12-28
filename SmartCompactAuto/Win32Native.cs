using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace SmartCompactAuto;

public sealed record NtfsDriveInfo(
    string Root,
    string Label,
    long TotalBytes,
    long FreeBytes);

public static class Win32Native
{
    private const uint InvalidFileSize = 0xFFFFFFFF;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;

        public ulong ToUInt64() => ((ulong)HighDateTime << 32) | LowDateTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetCompressedFileSizeW(string lpFileName, out uint lpFileSizeHigh);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(
        out FileTime lpIdleTime,
        out FileTime lpKernelTime,
        out FileTime lpUserTime);

    public static long GetCompressedFileSize(string path, long fallbackSize)
    {
        uint low = GetCompressedFileSizeW(path, out uint high);
        if (low == InvalidFileSize && Marshal.GetLastWin32Error() != 0)
        {
            return fallbackSize;
        }
        return ((long)high << 32) | low;
    }

    public static bool IsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static bool RelaunchAsAdmin()
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static List<NtfsDriveInfo> ListNtfsDrives()
    {
        var list = new List<NtfsDriveInfo>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (d.DriveType == DriveType.Fixed && d.IsReady &&
                    string.Equals(d.DriveFormat, "NTFS", StringComparison.OrdinalIgnoreCase))
                {
                    list.Add(new NtfsDriveInfo(
                        d.RootDirectory.FullName,
                        string.IsNullOrWhiteSpace(d.VolumeLabel) ? "Local Disk" : d.VolumeLabel,
                        d.TotalSize,
                        d.AvailableFreeSpace));
                }
            }
            catch
            {
                // Ignore inaccessible drives
            }
        }
        return list;
    }

    public static List<string> ParseSteamLibraries(IEnumerable<NtfsDriveInfo> drives)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var d in drives)
        {
            foreach (string rel in new[]
            {
                @"Program Files (x86)\Steam\steamapps\libraryfolders.vdf",
                @"Program Files\Steam\steamapps\libraryfolders.vdf",
                @"SteamLibrary\steamapps\libraryfolders.vdf",
                @"Steam\steamapps\libraryfolders.vdf"
            })
            {
                string vdf = Path.Combine(d.Root, rel);
                if (!File.Exists(vdf)) continue;
                try
                {
                    string text = File.ReadAllText(vdf);
                    foreach (Match m in Regex.Matches(text, "\"path\"\\s+\"([^\"]+)\""))
                    {
                        string lib = Path.Combine(m.Groups[1].Value.Replace("\\\\", "\\"), "steamapps", "common");
                        if (Directory.Exists(lib) && seen.Add(lib))
                        {
                            result.Add(lib);
                        }
                    }
                    string? parent = Path.GetDirectoryName(vdf);
                    if (parent != null)
                    {
                        string common = Path.Combine(parent, "common");
                        if (Directory.Exists(common) && seen.Add(common))
                        {
                            result.Add(common);
                        }
                    }
                }
                catch
                {
                    // Ignore parse failures
                }
            }
        }
        return result;
    }

    public static string FormatBytes(long bytes)
    {
        string sign = bytes < 0 ? "-" : "";
        double val = Math.Abs((double)bytes);
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        int idx = 0;
        while (val >= 1024.0 && idx < units.Length - 1)
        {
            val /= 1024.0;
            idx++;
        }
        return idx <= 1 ? $"{sign}{val:0} {units[idx]}" : $"{sign}{val:0.00} {units[idx]}";
    }

    public static string FormatDuration(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
            return "--";
        var ts = TimeSpan.FromSeconds(Math.Ceiling(seconds));
        if (ts.TotalHours >= 1)
            return $"{(int)ts.TotalHours}h {ts.Minutes:00}m";
        if (ts.TotalMinutes >= 1)
            return $"{ts.Minutes}m {ts.Seconds:00}s";
        return $"{ts.Seconds}s";
    }

    public sealed class CpuMonitor
    {
        private ulong _prevIdle;
        private ulong _prevKernel;
        private ulong _prevUser;
        private bool _initialized;

        public double SampleCpuPercent()
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user))
                return 0.0;

            ulong i = idle.ToUInt64();
            ulong k = kernel.ToUInt64();
            ulong u = user.ToUInt64();

            if (!_initialized)
            {
                _prevIdle = i;
                _prevKernel = k;
                _prevUser = u;
                _initialized = true;
                return 0.0;
            }

            ulong idleDiff = i - _prevIdle;
            ulong kernelDiff = k - _prevKernel;
            ulong userDiff = u - _prevUser;

            _prevIdle = i;
            _prevKernel = k;
            _prevUser = u;

            ulong total = kernelDiff + userDiff;
            if (total == 0) return 0.0;
            double busy = (double)(total - idleDiff) / total * 100.0;
            return Math.Clamp(busy, 0.0, 100.0);
        }
    }
}
