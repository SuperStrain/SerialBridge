using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using SerialBridge.App.Services;
using SerialBridge.App.ViewModels;
using SerialBridge.Core.Logging;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;

namespace SerialBridge.App.Views;

/// <summary>主窗口内嵌的设置页面，直接读写全局 Settings（属性 setter 即时保存）。</summary>
public partial class SettingsPage : UserControl
{
    private readonly SettingsViewModel _viewModel = new();

    public SettingsPage()
    {
        InitializeComponent();
        _viewModel.AutoCheckUpdates = AppServices.Settings.General.AutoCheckUpdates;
        DataContext = _viewModel;
    }

    internal void BindUpdate(UpdateViewModel? update) => _viewModel.Update = update;

    private void OnOpenLogDir(object sender, RoutedEventArgs e)
    {
        try
        {
            System.IO.Directory.CreateDirectory(LogService.LogDir);
            Process.Start(new ProcessStartInfo(LogService.LogDir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开日志目录：{ex.Message}", "设置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenReplayDir(object sender, RoutedEventArgs e)
    {
        try
        {
            var dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SerialBridge", "captures");
            System.IO.Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"无法打开回溯数据目录：{ex.Message}", "设置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenGitHub(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(AppServices.GitHubUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开浏览器：" + ex.Message, "设置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}

/// <summary>设置 ViewModel：直接读写全局 Settings，关闭时由属性 setter 保存。</summary>
public partial class SettingsViewModel : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    private readonly SerialBridge.Core.Models.GeneralSettings _general;
    private bool _synchronizingTheme;

    public SettingsViewModel()
    {
        _general = AppServices.Settings.General;
        _themeIndex = _general.Theme switch { "Dark" => 1, "Auto" => 2, _ => 0 };
        App.ThemeChanged += SynchronizeTheme;
        _restoreMappingsOnStartup = _general.RestoreMappingsOnStartup;
        _allowLanDiscovery = _general.AllowLanDiscovery;
        _synchronizingReplayApi = true;
        _replayApiRemote = _general.ReplayApiRemote;
        _replayApiPortText = _general.ReplayApiPort.ToString();
        _synchronizingReplayApi = false;
    }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private int _themeIndex;
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _launchOnStartup = StartupHelper.IsLaunchOnStartupEnabled();
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _restoreMappingsOnStartup;
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _allowLanDiscovery;
    private bool _restoringDiscoverySetting;
    private int _discoveryChangeVersion;

    partial void OnAllowLanDiscoveryChanged(bool value)
    {
        if (!_restoringDiscoverySetting) _ = ApplyDiscoveryAsync(value, ++_discoveryChangeVersion);
    }

    private async Task ApplyDiscoveryAsync(bool value, int version)
    {
        try { await AppServices.SetLanDiscoveryEnabledAsync(value); }
        catch (Exception ex)
        {
            // Ignore stale failures if a newer user choice is already queued.
            if (version != _discoveryChangeVersion) return;
            MessageBox.Show("局域网发现服务切换失败：" + ex.Message, "设置",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            _restoringDiscoverySetting = true;
            try { AllowLanDiscovery = _general.AllowLanDiscovery; }
            finally { _restoringDiscoverySetting = false; }
        }
    }
    public string LogDirText => LogService.LogDir;

    /// <summary>日志回溯默认存储根：未单独指定目录的映射共用此处。</summary>
    public string ReplayDirText => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SerialBridge", "captures");
    public string AppVersion => AppServices.AppVersion;

    public UpdateViewModel? Update { get; set; }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _autoCheckUpdates = true;
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private string _updateStatusText = "";

    partial void OnAutoCheckUpdatesChanged(bool value)
    {
        _general.AutoCheckUpdates = value;
        AppServices.SaveSettingsSafe();
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private async Task CheckUpdatesAsync()
    {
        if (Update is not { } update) return;
        UpdateStatusText = "检查中…";
        var result = await update.CheckManuallyAsync();
        UpdateStatusText = result.Status switch
        {
            UpdateCheckStatus.UpdateAvailable => $"新版本 v{result.Info!.Version} 可用" +
                (result.Info.IsPortableAssetOnly ? "（请从 GitHub 下载）" : "（点击左上角 NEW 徽章升级）"),
            UpdateCheckStatus.UpToDate => "已是最新版本",
            _ => $"检查失败：{result.FailureReason}",
        };
    }

    private void SynchronizeTheme(string theme)
    {
        var index = theme switch { "Dark" => 1, "Auto" => 2, _ => 0 };
        if (ThemeIndex == index) return;
        _synchronizingTheme = true;
        try { ThemeIndex = index; }
        finally { _synchronizingTheme = false; }
    }

    partial void OnThemeIndexChanged(int value)
    {
        if (_synchronizingTheme) return;
        var theme = value switch { 1 => "Dark", 2 => "Auto", _ => "Light" };
        if (_general.Theme != theme)
        {
            _general.Theme = theme;
            App.ApplyTheme(theme);
            AppServices.SaveSettingsSafe();
        }
    }

    partial void OnLaunchOnStartupChanged(bool value)
    {
        StartupHelper.SetLaunchOnStartup(value);
        _general.LaunchOnStartup = value;
        AppServices.SaveSettingsSafe();
    }

    partial void OnRestoreMappingsOnStartupChanged(bool value)
    {
        _general.RestoreMappingsOnStartup = value;
        AppServices.SaveSettingsSafe();
    }

    // ---------- 历史日志 API ----------

    public string ReplayApiToken => _general.ReplayApiToken;
    public string ReplayApiInfoText =>
        (_general.ReplayApiRemote
            ? $"局域网 http://<本机IP>:{_general.ReplayApiPort}/api/v1/history/…（Agent 使用与设备 TCP 映射相同的主机地址）"
            : $"本机 http://127.0.0.1:{_general.ReplayApiPort}/api/v1/history/…")
        + "（只读，需 Bearer 令牌）";

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _replayApiRemote;
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private string _replayApiPortText = "";

    partial void OnReplayApiRemoteChanged(bool value)
    {
        if (_synchronizingReplayApi) return;
        _general.ReplayApiRemote = value;
        AppServices.SaveSettingsSafe();
        OnPropertyChanged(nameof(ReplayApiInfoText));
    }

    partial void OnReplayApiPortTextChanged(string value)
    {
        if (_synchronizingReplayApi) return;
        if (int.TryParse(value?.Trim(), out var port) && port is >= 1024 and <= 65535)
        {
            if (_general.ReplayApiPort != port)
            {
                _general.ReplayApiPort = port;
                AppServices.SaveSettingsSafe();
                OnPropertyChanged(nameof(ReplayApiInfoText));
            }
            _errorPort = false;
        }
        else if (!string.IsNullOrWhiteSpace(value))
        {
            _errorPort = true;
        }
        PortHintText = _errorPort
            ? "端口无效（1024–65535）"
            : "端口与远程访问开关在重启应用后生效";
    }

    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private string _portHintText = "端口与远程访问开关在重启应用后生效";
    private bool _errorPort;
    private bool _synchronizingReplayApi;

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void CopyToken()
    {
        try
        {
            Clipboard.SetText(_general.ReplayApiToken);
            PortHintText = "访问令牌已复制到剪贴板";
        }
        catch (Exception) { PortHintText = "复制失败，请手动选择令牌复制"; }
    }

    [CommunityToolkit.Mvvm.Input.RelayCommand]
    private void RegenerateToken()
    {
        _general.ReplayApiToken = Convert.ToHexString(
            System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        AppServices.UpdateReplayApiToken(_general.ReplayApiToken);   // 运行中的服务立即换用新令牌
        _synchronizingReplayApi = true;
        try { OnPropertyChanged(nameof(ReplayApiToken)); }
        finally { _synchronizingReplayApi = false; }
        AppServices.SaveSettingsSafe();
        PortHintText = "已生成新令牌（旧令牌立即失效，注意更新 Agent 配置）";
    }
}
