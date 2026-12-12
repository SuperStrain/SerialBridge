using System.Windows;
using SerialBridge.App.Services;
using SerialBridge.App.Views;
using Wpf.Ui.Appearance;

namespace SerialBridge.App;

public partial class App : Application
{
    private IDisposable? _releaseGuard;
    private Task? _shutdownTask;

    internal bool IsShutdownReady { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 同一时刻仅允许一个实例
        if (!SingleInstanceGuard.TryAcquire(out var releaseGuard))
        {
            releaseGuard.Dispose();
            MessageBox.Show("SerialBridge 已经在运行中。", "SerialBridge",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }
        _releaseGuard = releaseGuard;

        AppServices.Initialize();
        _ = Task.Run(AppServices.SweepOrphanReplayDirectories);   // 后台清扫孤儿回溯目录

        ApplyTheme(AppServices.Settings.General.Theme);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        // 自动恢复映射（UI 显示后再执行，避免阻塞启动）
        _ = AppServices.RestoreMappingsAsync();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try
        {
            // 托盘退出已经 await 清理；直接 Shutdown 或系统关闭也必须完成清理。
            // AppServices 的任务在后台运行，不会等待当前 UI 上下文。
            AppServices.ShutdownAsync().GetAwaiter().GetResult();
        }
        finally
        {
            _releaseGuard?.Dispose();
            base.OnExit(e);
        }
    }

    internal Task RequestShutdownAsync() => _shutdownTask ??= ShutdownAfterCleanupAsync();

    private async Task ShutdownAfterCleanupAsync()
    {
        await AppServices.ShutdownAsync();
        IsShutdownReady = true;
        Shutdown();
    }

    /// <summary>Raised after every theme application so all theme selectors stay in sync.</summary>
    public static event Action<string>? ThemeChanged;

    public static ApplicationTheme GetEffectiveTheme(string theme) => theme switch
    {
        "Dark" => ApplicationTheme.Dark,
        "Auto" => ApplicationThemeManager.GetSystemTheme().ToString().Contains("Dark")
            ? ApplicationTheme.Dark
            : ApplicationTheme.Light,
        _ => ApplicationTheme.Light,
    };

    public static void ApplyTheme(string theme)
    {
        var mode = GetEffectiveTheme(theme);
        ApplicationThemeManager.Apply(mode);

        // WPF-UI 的填充刷子带透明度，弹层需要完全不透明的底色才可读；
        // 这里按主题维护一个纯色刷子供弹层使用。
        var surface = mode == ApplicationTheme.Dark
            ? System.Windows.Media.Color.FromRgb(0x20, 0x20, 0x20)
            : System.Windows.Media.Color.FromRgb(0xFF, 0xFF, 0xFF);
        Current.Resources["PopupSurfaceBrush"] = new System.Windows.Media.SolidColorBrush(surface);

        // WPF-UI writes a local Window.Background when switching themes.
        // Reattach the original dynamic resource *after* its theme update, or
        // the title strip can remain black after switching Dark -> Light.
        // Centralize this for both the toolbar button and Settings selector.
        foreach (Window window in Current.Windows)
        {
            window.Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ContextIdle,
                new Action(() =>
                {
                    if (!window.IsLoaded) return;
                    window.ClearValue(Window.BackgroundProperty);
                    window.SetResourceReference(Window.BackgroundProperty,
                        "ApplicationBackgroundBrush");
                }));
        }

        ThemeChanged?.Invoke(theme);
    }
}
