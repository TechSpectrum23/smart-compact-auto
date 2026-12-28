using System.Windows;
using Microsoft.Win32;

namespace SmartCompactAuto.Installer;

public partial class InstallerWindow : Window
{
    public InstallerWindow()
    {
        InitializeComponent();
        PathBox.Text = InstallerEngine.DefaultInstallDir;
    }

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose install folder for Smart Compact Auto",
            InitialDirectory = PathBox.Text
        };
        if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FolderName))
            PathBox.Text = dlg.FolderName;
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        InstallBtn.IsEnabled = false;
        BrowseBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;

        string dir = PathBox.Text.Trim();
        bool desktop = ChkDesktop.IsChecked == true;
        bool launch = ChkLaunch.IsChecked == true;

        var (ok, msg) = await Task.Run(() =>
        {
            bool res = InstallerEngine.RunInstall(
                dir, desktop, launch,
                (pct, text) => Dispatcher.BeginInvoke(() =>
                {
                    ProgressBar.Value = pct;
                    StatusText.Text = text;
                }),
                out string outMsg);
            return (res, outMsg);
        });

        CancelBtn.IsEnabled = true;
        if (ok)
        {
            StatusText.Text = "Installed successfully.";
            MessageBox.Show(msg, "Smart Compact Auto Setup", MessageBoxButton.OK, MessageBoxImage.Information);
            Close();
        }
        else
        {
            InstallBtn.IsEnabled = true;
            BrowseBtn.IsEnabled = true;
            StatusText.Text = msg;
            MessageBox.Show(msg, "Installation Failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => Close();
}
