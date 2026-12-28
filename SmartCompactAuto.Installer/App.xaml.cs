using System.Windows;

namespace SmartCompactAuto.Installer;

public partial class App : Application
{
    private void Application_Startup(object sender, StartupEventArgs e)
    {
        if (e.Args.Any(a => string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            bool ok = InstallerEngine.RunUninstall(out string msg);
            MessageBox.Show(msg, "Uninstall Smart Compact Auto", MessageBoxButton.OK,
                ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            Shutdown(ok ? 0 : 1);
            return;
        }

        if (e.Args.Any(a => string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase)))
        {
            bool ok = InstallerEngine.RunInstall(
                InstallerEngine.DefaultInstallDir,
                createDesktopShortcut: true,
                launchAfter: false,
                progress: null,
                out string msg);
            Shutdown(ok ? 0 : 1);
            return;
        }

        var win = new InstallerWindow();
        win.Show();
    }
}
