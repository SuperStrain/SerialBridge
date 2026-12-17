using System.Windows;
using SerialBridge.App.Services;
using Wpf.Ui.Controls;

namespace SerialBridge.App.Views;

public partial class AboutWindow : FluentWindow
{
    public AboutWindow(Window owner)
    {
        InitializeComponent();
        Owner = owner;
        VersionText.Text = $"v{AppServices.AppVersion}";
    }

    private void OnOpenRepository(object sender, RoutedEventArgs e)
        => ExternalLinks.Open(this, AppServices.GitHubUrl);

    private void OnOpenIssues(object sender, RoutedEventArgs e)
        => ExternalLinks.Open(this, ExternalLinks.Issues);
}
