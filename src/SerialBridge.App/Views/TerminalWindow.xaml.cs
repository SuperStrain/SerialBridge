using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SerialBridge.App.Services;
using SerialBridge.App.ViewModels;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Models;
using SerialBridge.Core.Tcp;

namespace SerialBridge.App.Views;

/// <summary>
/// 串口终端（Xshell 式哑终端）：WebView2 + xterm.js 渲染设备输出，
/// 用户按键（onData）逐字节透传 MappingRuntime.WriteLocal 到设备。
/// 本地不回显——与真实串口一致，所见即设备回显。
/// </summary>
public partial class TerminalWindow : Wpf.Ui.Controls.FluentWindow
{
    private static readonly Dictionary<Guid, TerminalWindow> OpenWindows = new();

    private static readonly SolidColorBrush CommandBarMuted = FrozenBrush("#9399B2");
    private static readonly SolidColorBrush CommandBarError = FrozenBrush("#F38BA8");
    private const string EmptyCommandBarHint = "暂无快捷命令，点击「编辑」创建";
    private const string HiddenCommandBarHint = "快捷命令均已隐藏，点击「编辑」设置";

    private readonly TerminalViewModel _viewModel;
    private readonly ITerminalSession _session;
    private readonly TerminalWindowLifetime _lifetime = new();
    private CancellationTokenSource? _commandBarCancellation;
    private Task? _initializationTask;
    private bool _ready;
    private readonly TerminalOutputBuffer _output = new();
    private readonly DispatcherTimer _flushTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(12) };
    private readonly DispatcherTimer _statusTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(200) };
    private int _outputVersion;
    private long? _sentAt;
    private long _skippedBytes;

    /// <summary>Chromium 焦点落位是异步的：给 IME 线程挂接留出短重试窗口。</summary>
    private const int ImeBridgeRetryCount = 8;

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    /// <summary>Direct local COM terminal (existing behavior).</summary>
    public static void OpenFor(MappingRuntime runtime) =>
        OpenForSession(runtime.Config.Id, () => new LocalTerminalSession(runtime));

    /// <summary>Remote TCP terminal; closing the window leaves its connection running.</summary>
    public static void OpenFor(RemoteTcpSession remote) =>
        OpenForSession(remote.Config.Id, () => new RemoteTerminalSession(remote));

    private static void OpenForSession(Guid id, Func<ITerminalSession> create)
    {
        if (OpenWindows.TryGetValue(id, out var existing))
        {
            existing._viewModel.RefreshStatus();
            existing.BringTerminalToFront();
            return;
        }
        var window = new TerminalWindow(create());
        OpenWindows[id] = window;
        window.Show();
    }

    // A user explicitly clicked the terminal button. Restore the existing
    // window and raise its native Z-order, without moving it to another monitor
    // or leaving it permanently topmost.
    private void BringTerminalToFront()
    {
        if (_lifetime.IsClosing) return;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            const uint SwpNoSize = 0x0001;
            const uint SwpNoMove = 0x0002;
            const uint SwpNoActivate = 0x0010;
            const uint SwpNoOwnerZOrder = 0x0200;
            // HWND_TOP is a one-time raise in the ordinary window band.
            SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0,
                SwpNoSize | SwpNoMove | SwpNoActivate | SwpNoOwnerZOrder);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter,
        int x, int y, int width, int height, uint flags);

    private TerminalWindow(ITerminalSession session)
    {
        InitializeComponent();
        _session = session;
        _viewModel = new TerminalViewModel(session);
        DataContext = _viewModel;
        if (session is LocalTerminalSession) OpenHistoryButton.Visibility = Visibility.Visible;
        _flushTimer.Tick += (_, _) => FlushOutput(flush: true);
        _statusTimer.Tick += (_, _) =>
        {
            _viewModel.RefreshCounters();
            if (!_ready) return;
            OutputWarning.Text = _sentAt is long sent && Environment.TickCount64 - sent > 30_000
                ? "等待终端响应…"
                : _skippedBytes == 0 ? "" : $"显示过载，已跳过 {MappingViewModel.FormatBytes(_skippedBytes)}";
        };

        Loaded += (_, _) =>
            _initializationTask ??= InitializeWebViewAsync(_lifetime.Token);
        Closed += (_, _) =>
        {
            _viewModel.Detach();
            _session.Received -= OnDeviceData;
            (_session as IDisposable)?.Dispose();
            CommandPaletteWindow.PresetsSaved -= OnPresetsSaved;
            _commandBarCancellation?.Cancel();
            OpenWindows.Remove(session.Id);
            WebView2ImeThreadBridge.Detach();
            _ = CleanupWebViewAsync();
        };
        // IME 浮窗拖动修复：焦点进出 WebView2 时维护 Chromium 线程的输入队列挂接
        // （详见 WebView2ImeThreadBridge——浮窗宿主线程与前台窗口线程不同会拿不到完整捕获）。
        Web.GotFocus += (_, _) => AttachImeBridgeWithRetry();
        Web.LostFocus += (_, _) => WebView2ImeThreadBridge.Detach();
        Activated += (_, _) => AttachImeBridgeWithRetry();
        Deactivated += (_, _) => WebView2ImeThreadBridge.Detach();
        _session.Received += OnDeviceData;
        CommandPaletteWindow.PresetsSaved += OnPresetsSaved;
        CommandBarHost.Visibility = AppServices.Settings.General.ShowCommandBar
            ? Visibility.Visible : Visibility.Collapsed;
        if (CommandBarHost.Visibility == Visibility.Visible) RebuildCommandBar();
    }

    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        // The HWND starts transparent so Windows never presents its default light surface.
        // At this point WPF has already painted the dark placeholder.
        Opacity = 1;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel) return;

        _lifetime.BeginClose();
        _flushTimer.Stop();
        _statusTimer.Stop();
        TerminalWindowPresentation.HideForClose(
            isCancelled: false,
            () => Web.Visibility = Visibility.Hidden,
            () =>
            {
                Opacity = 0;
                Hide();
            });
    }

    private async Task InitializeWebViewAsync(CancellationToken cancellationToken)
    {
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SerialBridge", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            cancellationToken.ThrowIfCancellationRequested();
            await Web.EnsureCoreWebView2Async(env);
            cancellationToken.ThrowIfCancellationRequested();

            // 终端接管按键，避免 Ctrl+Shift+C 打开 DevTools、Ctrl+R 刷新页面等。
            Web.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

            // 本地资源映射（免 HTTP 服务、离线可用）
            var terminalDir = Path.Combine(AppContext.BaseDirectory, "Assets", "terminal");
            Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "terminal.serialbridge.local", terminalDir,
                CoreWebView2HostResourceAccessKind.Allow);

            Web.CoreWebView2.WebMessageReceived += OnWebMessage;
            Web.CoreWebView2.NavigationCompleted += OnNavigationCompleted;
            cancellationToken.ThrowIfCancellationRequested();
            Web.Source = new Uri("https://terminal.serialbridge.local/index.html");
        }
        catch (OperationCanceledException) when (_lifetime.IsClosing)
        {
            // The user closed the terminal while WebView2 was still initializing.
        }
        catch (Exception) when (_lifetime.IsClosing)
        {
            // Closing/disposal can make an in-flight WebView2 operation fail; stay silent.
        }
        catch (Exception ex)
        {
            TerminalLoadingText.Text = "终端组件初始化失败。";
            MessageBox.Show(
                "终端组件初始化失败（可能缺少 Microsoft Edge WebView2 运行时）。\n" +
                "请安装 WebView2 Runtime 后重试：https://developer.microsoft.com/microsoft-edge/webview2/\n\n" +
                ex.Message, "串口终端", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs args)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (_lifetime.IsClosing) return;
            if (!args.IsSuccess)
            {
                TerminalLoadingText.Text = "终端页面加载失败，请关闭后重试。";
                return;
            }

            _ready = true;
            _sentAt = null;
            TerminalWindowPresentation.RevealBrowser(
                () => Web.Visibility = Visibility.Visible,
                () => TerminalLoadingHost.Visibility = Visibility.Collapsed);
            Web.Focus();
            AttachImeBridgeWithRetry();
            _viewModel.RefreshStatus();
            _statusTimer.Start();
            FlushOutput(flush: true); // 包括 WebView 初始化期间收到的输出。
        });
    }

    /// <summary>焦点进入 WebView2 后，等待跨进程焦点 hwnd 稳定再挂接 IME 浮窗线程。</summary>
    private async void AttachImeBridgeWithRetry()
    {
        for (var attempt = 0; attempt < ImeBridgeRetryCount && !_lifetime.IsClosing; attempt++)
        {
            await Task.Delay(120);
            if (_lifetime.IsClosing) return;
            WebView2ImeThreadBridge.AttachForFocusInside(
                new System.Windows.Interop.WindowInteropHelper(this).Handle);
        }
    }

    private async Task CleanupWebViewAsync()
    {
        try
        {
            await _lifetime.DisposeAfterInitializationAsync(_initializationTask, () =>
            {
                if (Web.CoreWebView2 is { } core)
                {
                    core.WebMessageReceived -= OnWebMessage;
                    core.NavigationCompleted -= OnNavigationCompleted;
                }
                Web.Dispose();
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("terminal cleanup: " + ex.Message);
        }
    }

    // ---------- 快捷命令栏（Xshell 式） ----------

    // 工具栏按钮切换命令栏显隐；编辑入口在栏内「编辑」。
    private void OnCommandsClick(object sender, RoutedEventArgs e)
    {
        if (_lifetime.IsClosing) return;
        var show = CommandBarHost.Visibility != Visibility.Visible;
        CommandBarHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        AppServices.Settings.General.ShowCommandBar = show;
        AppServices.SaveSettingsSafe();
        if (show) RebuildCommandBar();
        RefocusTerminal();
    }

    private void OnCommandBarEditClick(object sender, RoutedEventArgs e)
    {
        if (_lifetime.IsClosing) return;
        var dialog = new CommandPaletteWindow(_session.Title) { Owner = this };
        dialog.ShowDialog();
        RefocusTerminal();
    }

    private void OnCommandBarStopClick(object sender, RoutedEventArgs e) =>
        _commandBarCancellation?.Cancel();

    private void OnPresetsSaved()
    {
        if (_lifetime.IsClosing) return;
        RebuildCommandBar();
    }

    private void RebuildCommandBar()
    {
        if (CommandBarHost.Visibility != Visibility.Visible || _lifetime.IsClosing) return;
        CommandBarButtons.Children.Clear();
        var presets = AppServices.Settings.CommandPresets;
        var visiblePresets = presets.Where(p => p.ShowInCommandBar).ToList();
        if (visiblePresets.Count == 0)
        {
            if (_commandBarCancellation is null)
                SetCommandBarStatus(presets.Count == 0 ? EmptyCommandBarHint : HiddenCommandBarHint);
            return;
        }
        if (CommandBarStatus.Text is EmptyCommandBarHint or HiddenCommandBarHint) SetCommandBarStatus("");
        foreach (var preset in visiblePresets)
        {
            var title = new TextBlock
            {
                Text = CommandPresetText.ButtonTitle(preset),
                TextTrimming = TextTrimming.CharacterEllipsis,
                MaxWidth = 160
            };
            var button = new Wpf.Ui.Controls.Button
            {
                Content = title,
                Margin = new Thickness(0, 0, 8, 0),
                ToolTip = CommandPresetText.Describe(preset)
            };
            button.Click += async (_, _) => await SendPresetFromBarAsync(preset);
            CommandBarButtons.Children.Add(button);
        }
        // 重建可能发生在宏运行中（保存预设触发），恢复禁用状态。
        if (_commandBarCancellation is not null) SetCommandBarButtonStates(false);
    }

    private async Task SendPresetFromBarAsync(CommandPreset preset)
    {
        if (_lifetime.IsClosing || _commandBarCancellation is not null) return;
        CancellationTokenSource? cancellation = null;
        try
        {
            // 冻结点击时刻的预设快照，运行期间的编辑/删除不影响本次发送。
            var snapshot = JsonSerializer.Deserialize<CommandPreset>(JsonSerializer.Serialize(preset));
            if (snapshot is null) return;
            try
            {
                foreach (var step in snapshot.Steps) CommandMacroRunner.Encode(step);
            }
            catch (FormatException ex)
            {
                SetCommandBarStatus($"「{CommandPresetText.ButtonTitle(snapshot)}」配置无效：{ex.Message}", error: true);
                return;
            }
            try
            {
                if (!_session.IsConnected) throw new IOException("连接已断开，已取消发送。");
            }
            catch (IOException ex)
            {
                SetCommandBarStatus(ex.Message, error: true);
                return;
            }

            // 点击即发送（无确认弹窗）；多步宏可用「停止」中断后续步骤。
            // 取消源与窗口生命周期关联：关闭终端（BeginClose）立即中止宏，
            // 不会在窗口关闭后继续向设备发送剩余步骤。
            cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            _commandBarCancellation = cancellation;
            SetCommandBarButtonStates(false);
            CommandBarStop.Visibility = Visibility.Visible;
            SetCommandBarStatus(snapshot.Steps.Count == 1
                ? $"发送「{CommandPresetText.ButtonTitle(snapshot)}」…"
                : $"执行宏「{CommandPresetText.ButtonTitle(snapshot)}」…");
            // 断开/停止映射后永久中止；单步命令瞬时入队，多步宏可用「停止」中断。
            void OnDisconnected()
            {
                if (!_session.IsConnected)
                    try { cancellation.Cancel(); } catch (ObjectDisposedException) { }
            }
            _session.StateChanged += OnDisconnected;
            try
            {
                OnDisconnected();
                cancellation.Token.ThrowIfCancellationRequested();
                await CommandMacroRunner.RunAsync(snapshot, bytes =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    return _session.IsConnected && _session.Send(bytes);
                }, cancellation.Token);
            }
            finally { _session.StateChanged -= OnDisconnected; }
            SetCommandBarStatus($"已发送「{CommandPresetText.ButtonTitle(snapshot)}」");
        }
        catch (OperationCanceledException)
        {
            SetCommandBarStatus("宏已中止。");
        }
        catch (Exception ex)
        {
            SetCommandBarStatus("发送失败：" + ex.Message, error: true);
        }
        finally
        {
            _commandBarCancellation = null;
            cancellation?.Dispose();   // 执行结束后释放取消源
            SetCommandBarButtonStates(true);
            CommandBarStop.Visibility = Visibility.Collapsed;
            RefocusTerminal();
        }
    }

    private void SetCommandBarButtonStates(bool enabled)
    {
        foreach (var child in CommandBarButtons.Children.OfType<UIElement>())
            child.IsEnabled = enabled;
    }

    private void SetCommandBarStatus(string text, bool error = false)
    {
        CommandBarStatus.Text = text;
        CommandBarStatus.Foreground = error ? CommandBarError : CommandBarMuted;
        CommandBarStatus.ToolTip = text;
    }

    private void RefocusTerminal()
    {
        if (!_ready || _lifetime.IsClosing) return;
        Web.Focus();
        _ = Web.ExecuteScriptAsync("window.focusTerm()");
    }

    private void OnOpenHistory(object sender, RoutedEventArgs e)
    {
        if (_lifetime.IsClosing || _session is not LocalTerminalSession) return;
        // 终端可以在删除映射后继续打开，点击时确认映射仍存在。
        var mapping = AppServices.Manager.Mappings.FirstOrDefault(m => m.Config.Id == _session.Id);
        if (mapping is null)
        {
            OpenHistoryButton.Visibility = Visibility.Collapsed;
            MessageBox.Show(this, "该串口映射已删除，无法打开日志回溯。", "查看完整历史",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ReplayWindow.OpenFor(mapping);
    }

    private void OnFindText(object sender, RoutedEventArgs e)
    {
        if (_ready && !_lifetime.IsClosing)
        {
            Web.Focus();
            _ = Web.ExecuteScriptAsync("window.openTerminalFind()");
        }
    }

    private void OnClearScreen(object sender, System.Windows.RoutedEventArgs e)
    {
        if (!_ready) return;
        _output.RequestClear();
        FlushOutput(flush: true);
    }

    // ---------- 自绘标题栏 ----------

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch (InvalidOperationException) { /* 已在拖动中 */ }
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxRestoreButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            if (_lifetime.IsClosing) return;
            using var message = JsonDocument.Parse(e.WebMessageAsJson);
            var root = message.RootElement;
            switch (root.GetProperty("type").GetString())
            {
                case "outputRendered":
                    if (_sentAt is null || root.GetProperty("version").GetInt32() != _outputVersion) break;
                    _sentAt = null;
                    FlushOutput(flush: false);
                    break;
                case "copy":
                    var selection = root.GetProperty("text").GetString();
                    if (!string.IsNullOrEmpty(selection)) Clipboard.SetText(selection);
                    break;
                case "paste":
                    if (!_ready || !Clipboard.ContainsText()) return;
                    var clipboardText = Clipboard.GetText();
                    // 使用 xterm 的粘贴入口，保留换行处理及 bracketed paste 模式。
                    await Web.ExecuteScriptAsync($"window.pasteText({JsonSerializer.Serialize(clipboardText)})");
                    break;
                case "input":
                    var text = root.GetProperty("text").GetString();
                    if (text is null) return;
                    var bytes = Encoding.UTF8.GetBytes(text);
                    if (!_session.Send(bytes))
                        _viewModel.StateText = "连接已断开或发送队列已满，输入未发送";
                    else if (_viewModel.StateText != "已连接")
                        _viewModel.RefreshStatus();
                    break;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("terminal message: " + ex.Message);
            if (!_lifetime.IsClosing) _viewModel.StateText = "终端操作失败：" + ex.Message;
        }
    }

    // 本机串口和远端 TCP 共用显示队列。不要在接收回调中编码或等待 UI。
    private void OnDeviceData(byte[] bytes)
    {
        if (_lifetime.IsClosing || Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished) return;
        if (_output.Enqueue(bytes))
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => FlushOutput(flush: false));
    }

    private void FlushOutput(bool flush)
    {
        if (!_ready || _lifetime.IsClosing || _sentAt is not null) return;
        var bytes = _output.Read(flush, out var defer, out var clear, out var skipped);
        if (defer)
        {
            _flushTimer.Start();
            return;
        }
        _flushTimer.Stop();
        if (bytes is null) return;

        // JsonSerializer 将 byte[] 编为 Base64。必须等 xterm.write 的回调，不能仅等脚本返回。
        _skippedBytes += skipped;
        _sentAt = Environment.TickCount64;
        try
        {
            Web.CoreWebView2.PostWebMessageAsJson(JsonSerializer.Serialize(new
            {
                type = "output", version = ++_outputVersion, bytes, clear, gap = skipped > 0
            }));
        }
        catch (Exception ex)
        {
            _sentAt = null;
            _ready = false;
            OutputWarning.Text = "显示失败，请重新打开终端";
            OutputWarning.ToolTip = ex.Message;
        }
    }
}

/// <summary>
/// Orders terminal surface transitions so the dark WPF layer always covers WebView2 creation/destruction.
/// Kept UI-framework agnostic so the ordering can be regression-tested without starting a window.
/// </summary>
internal static class TerminalWindowPresentation
{
    internal static void RevealBrowser(Action showBrowser, Action hidePlaceholder)
    {
        showBrowser();
        hidePlaceholder();
    }

    internal static bool HideForClose(bool isCancelled, Action hideBrowser, Action hideWindow)
    {
        if (isCancelled) return false;
        hideBrowser();
        hideWindow();
        return true;
    }
}

/// <summary>Coordinates cancellation and deferred WebView2 disposal for one terminal window.</summary>
internal sealed class TerminalWindowLifetime
{
    private readonly CancellationTokenSource _cancellation = new();

    internal bool IsClosing { get; private set; }
    internal CancellationToken Token => _cancellation.Token;

    internal void BeginClose()
    {
        if (IsClosing) return;
        IsClosing = true;
        _cancellation.Cancel();
    }

    internal async Task DisposeAfterInitializationAsync(Task? initialization, Action dispose)
    {
        BeginClose();
        if (initialization is not null)
        {
            try
            {
                await initialization;
            }
            catch
            {
                // Cleanup must continue even when initialization ended with an error.
            }
        }

        try
        {
            dispose();
        }
        finally
        {
            _cancellation.Dispose();
        }
    }
}
