using System.Diagnostics;
using System.Windows;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace SerialBridge.App.Services;

internal static class ExternalLinks
{
    internal const string LinuxGuide = AppServices.GitHubUrl +
        "/blob/main/docs/%E7%94%A8%E6%88%B7%E4%BD%BF%E7%94%A8%E8%AF%B4%E6%98%8E.md#8-linux-%E4%BA%BA%E5%B7%A5%E4%BA%A4%E4%BA%92%E4%B8%8E%E5%85%B6%E4%BB%96%E8%BF%9E%E6%8E%A5%E6%96%B9%E5%BC%8F";
    internal const string AgentGuide = AppServices.GitHubUrl + "/tree/main/skills/serial-tcp-uart";
    internal const string Issues = AppServices.GitHubUrl + "/issues";

    internal static void Open(Window owner, string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show(owner, "无法打开浏览器：" + ex.Message, "SerialBridge",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
