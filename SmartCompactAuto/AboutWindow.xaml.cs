using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Navigation;

namespace SmartCompactAuto;

public partial class AboutWindow : Window
{
    public AboutWindow()
    {
        InitializeComponent();
        var infoVer = Assembly.GetExecutingAssembly()
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.1.0-beta";
        // Strip +commit metadata suffix if present
        int plus = infoVer.IndexOf('+');
        if (plus > 0) infoVer = infoVer[..plus];
        VersionText.Text = $"Version {infoVer}  ·  TechSpectrum23";
    }

    private void Hyperlink_RequestNavigate(object sender, RequestNavigateEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open failure
        }
        e.Handled = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
