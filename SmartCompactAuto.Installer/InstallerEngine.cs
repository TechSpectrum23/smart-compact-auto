using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using Microsoft.Win32;

namespace SmartCompactAuto.Installer;

public static class InstallerEngine
{
    public const string AppDisplayName = "Smart Compact Auto";
    public const string AppVersion = "0.1.0-beta";
    public const string Publisher = "TechSpectrum23";
    public const string UninstallKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SmartCompactAuto";
    public const string ExeName = "SmartCompactAuto.exe";
    public const string InstalledUninstallerName = "SmartCompactAuto-installer.exe";
    private const string PayloadResourceName = "SmartCompactAuto.payload.zip";

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", AppDisplayName);

    private static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), $"{AppDisplayName}.lnk");

    private static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), $"{AppDisplayName}.lnk");

    public static bool RunInstall(
        string installDir,
        bool createDesktopShortcut,
        bool launchAfter,
        Action<int, string>? progress,
        out string message)
    {
        try
        {
            progress?.Invoke(10, "Preparing install directory...");
            string targetDir = Path.GetFullPath(installDir);
            Directory.CreateDirectory(targetDir);

            // Stop running instance if present
            foreach (var proc in Process.GetProcessesByName("SmartCompactAuto"))
            {
                try { proc.Kill(); proc.WaitForExit(3000); } catch { }
            }

            progress?.Invoke(25, "Extracting Smart Compact Auto files...");
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResourceName);
            if (stream == null)
            {
                message = "Embedded application payload is missing from this installer.";
                return false;
            }

            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                int total = Math.Max(1, archive.Entries.Count);
                int done = 0;
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    string destPath = Path.GetFullPath(Path.Combine(targetDir, entry.FullName));
                    if (!destPath.StartsWith(targetDir, StringComparison.OrdinalIgnoreCase)) continue;
                    Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);
                    entry.ExtractToFile(destPath, overwrite: true);
                    done++;
                    progress?.Invoke(25 + (done * 50 / total), $"Extracting {entry.Name}...");
                }
            }

            string appExe = Path.Combine(targetDir, ExeName);
            string uninstallerPath = Path.Combine(targetDir, InstalledUninstallerName);

            progress?.Invoke(80, "Copying uninstaller...");
            string? selfExe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(selfExe) &&
                !string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(uninstallerPath), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfExe, uninstallerPath, overwrite: true);
            }

            progress?.Invoke(88, "Creating Windows shortcuts...");
            CreateShortcut(StartMenuShortcutPath, appExe, targetDir, appExe, "Native Windows NTFS WOF compression utility");
            if (createDesktopShortcut)
                CreateShortcut(DesktopShortcutPath, appExe, targetDir, appExe, "Native Windows NTFS WOF compression utility");

            progress?.Invoke(94, "Registering in Windows Installed Apps...");
            using (var key = Registry.CurrentUser.CreateSubKey(UninstallKeyPath))
            {
                key.SetValue("DisplayName", AppDisplayName);
                key.SetValue("DisplayVersion", AppVersion);
                key.SetValue("Publisher", Publisher);
                key.SetValue("DisplayIcon", appExe);
                key.SetValue("InstallLocation", targetDir);
                key.SetValue("UninstallString", $"\"{uninstallerPath}\" --uninstall");
                key.SetValue("NoModify", 1, RegistryValueKind.DWord);
                key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            }

            progress?.Invoke(100, "Installation complete.");
            if (launchAfter && File.Exists(appExe))
            {
                Process.Start(new ProcessStartInfo(appExe) { UseShellExecute = true, WorkingDirectory = targetDir });
            }

            message = $"Smart Compact Auto {AppVersion} installed to:\n{targetDir}";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Installation failed: {ex.Message}";
            return false;
        }
    }

    public static bool RunUninstall(out string message)
    {
        try
        {
            foreach (var proc in Process.GetProcessesByName("SmartCompactAuto"))
            {
                try { proc.Kill(); proc.WaitForExit(3000); } catch { }
            }

            string? installDir = null;
            using (var key = Registry.CurrentUser.OpenSubKey(UninstallKeyPath))
            {
                installDir = key?.GetValue("InstallLocation") as string;
            }
            Registry.CurrentUser.DeleteSubKeyTree(UninstallKeyPath, throwOnMissingSubKey: false);

            try { if (File.Exists(StartMenuShortcutPath)) File.Delete(StartMenuShortcutPath); } catch { }
            try { if (File.Exists(DesktopShortcutPath)) File.Delete(DesktopShortcutPath); } catch { }

            if (!string.IsNullOrEmpty(installDir) && Directory.Exists(installDir))
            {
                foreach (string f in Directory.EnumerateFiles(installDir, "*", SearchOption.AllDirectories))
                {
                    if (string.Equals(Path.GetFileName(f), InstalledUninstallerName, StringComparison.OrdinalIgnoreCase))
                        continue;
                    try { File.Delete(f); } catch { }
                }

                // Schedule cleanup of uninstaller itself + empty folder after exit
                Process.Start(new ProcessStartInfo
                {
                    FileName = "cmd.exe",
                    Arguments = $"/c timeout /t 2 /nobreak >nul & rmdir /s /q \"{installDir}\"",
                    CreateNoWindow = true,
                    UseShellExecute = false
                });
            }

            message = "Smart Compact Auto has been uninstalled.";
            return true;
        }
        catch (Exception ex)
        {
            message = $"Uninstall failed: {ex.Message}";
            return false;
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetPath, string workingDir, string iconPath, string description)
    {
        Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType == null) return;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        shortcut.TargetPath = targetPath;
        shortcut.WorkingDirectory = workingDir;
        shortcut.IconLocation = $"{iconPath},0";
        shortcut.Description = description;
        shortcut.Save();
    }
}
