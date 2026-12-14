using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using SerialBridge.App.Services;
using SerialBridge.App.ViewModels;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Models;

namespace SerialBridge.App.Views;

/// <summary>
/// 日志回溯窗口：正文与实时串口终端使用同一套 WebView2 + xterm.js 渲染
/// （设备原始字节含 ANSI 颜色直接进 xterm），滚动条、查找栏（Ctrl+F、
/// Enter/Shift+Enter、Esc）、字体、换行、配色因此逐像素一致。
/// 打开时定位到最早的有效日志；滚动到上下边缘自动加载前/后内容；
/// 已加载内容达上限后继续向底/顶滚动以滑窗方式淘汰另一端已加载行，
/// 保证无论日志积累多久都能滚到最新、也能翻回最早；
/// 日志无时间限制，仅按存储容量淘汰最旧数据（状态栏有淘汰提示）。
/// 视图只随手动滚动移动，绝不自动滚动。
/// </summary>
public partial class ReplayWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int InitialChunkLines = 1500;   // 打开时加载的行数
    private const int ChunkLines = 1500;          // 每次翻页加载的行数
    private const int MaxHistoryLines = 20000;    // 已加载内容上限（防大日志占满内存）

    private static readonly Dictionary<Guid, ReplayWindow> Windows = new();

    private readonly MappingRuntime _mapping;
    private readonly DispatcherTimer _refreshTimer;
    private DateTime _nextGapsRefresh = DateTime.MinValue;

    // 有效历史范围
    private long _first, _last;
    private IReadOnlyList<ReplayQuery.Gap> _gaps = [];
    private bool _evicted;                            // 早期日志已按容量淘汰

    // 已加载的历史窗口（原始文本；时间戳在发送时按开关拼接）
    private readonly List<ReplayQuery.Line> _history = [];
    private int _consumedLines;                        // 自枚举起点到已加载窗口末尾的绝对行数（滑窗裁剪不回退）
    private bool _hasMoreOlder, _hasMoreNewer;
    private bool _loadingChunk;
    private bool _webViewReady;
    private long? _viewportUtcMs;                     // 页面回报的视口首行时间（状态栏“定位”）

    private CancellationTokenSource? _exportCts;
    private bool _exporting;

    public ReplayWindow(MappingRuntime mapping)
    {
        _mapping = mapping;
        InitializeComponent();
        Title = mapping.Config.Name + " — 日志回溯";
        Opacity = 1;
        Loaded += OnLoaded;
        Closed += OnWindowClosed;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += async (_, _) => await OnRefreshTickAsync();
    }

    public static void OpenFor(MappingRuntime mapping)
    {
        if (Windows.TryGetValue(mapping.Config.Id, out var existing))
        {
            if (existing.WindowState == WindowState.Minimized) existing.WindowState = WindowState.Normal;
            existing.Activate();
            return;
        }
        var window = new ReplayWindow(mapping);
        Windows[mapping.Config.Id] = window;
        window.Show();
    }

    /// <summary>映射被删除时由删除流程调用，关闭对应回溯窗口。</summary>
    public static void CloseFor(Guid mappingId)
    {
        if (Windows.TryGetValue(mappingId, out var window)) window.Close();
    }

    // ---------- 初始化与生命周期 ----------

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        _refreshTimer.Start();
        await InitializeWebViewAsync();
        await RefreshRangeAsync();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Windows.Remove(_mapping.Config.Id);
        _refreshTimer.Stop();
        _exportCts?.Cancel();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var userDataFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SerialBridge", "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
            await Web.EnsureCoreWebView2Async(env);

            // 浏览器快捷键交给页面处理（页面已实现 Ctrl+F / F3 / Esc）。
            Web.CoreWebView2.Settings.AreBrowserAcceleratorKeysEnabled = false;

            // 本地资源映射（与实时终端共用同一套 xterm.js 资源）
            var terminalDir = Path.Combine(AppContext.BaseDirectory, "Assets", "terminal");
            Web.CoreWebView2.SetVirtualHostNameToFolderMapping(
                "terminal.serialbridge.local", terminalDir,
                CoreWebView2HostResourceAccessKind.Allow);

            Web.CoreWebView2.WebMessageReceived += OnWebMessage;
            Web.Source = new Uri("https://terminal.serialbridge.local/replay.html");
        }
        catch (Exception ex)
        {
            WebViewLoadingText.Text = "日志视图组件初始化失败。";
            MessageBox.Show(
                "日志视图组件初始化失败（可能缺少 Microsoft Edge WebView2 运行时）。\n" +
                "请安装 WebView2 Runtime 后重试：https://developer.microsoft.com/microsoft-edge/webview2/\n\n" +
                ex.Message, "日志回溯", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnWebMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            // 页面发送小写 "type"（与实时终端的消息协议一致）
            using var message = System.Text.Json.JsonDocument.Parse(e.WebMessageAsJson);
            var root = message.RootElement;
            var type = root.GetProperty("type").GetString();
            switch (type)
            {
                case "ready":
                    _webViewReady = true;
                    WebViewLoadingHost.Visibility = Visibility.Collapsed;
                    Web.Visibility = Visibility.Visible;
                    _ = LoadInitialAsync();
                    break;
                case "loadOlder":
                    _ = LoadOlderAsync();
                    break;
                case "loadNewer":
                    _ = LoadNewerAsync();
                    break;
                case "viewportTime":
                    _viewportUtcMs = root.TryGetProperty("utcMs", out var utcEl) &&
                        utcEl.ValueKind == System.Text.Json.JsonValueKind.Number
                        ? utcEl.GetInt64() : null;
                    UpdateCaptureStatus();
                    break;
                case "pasteFind":
                    var clip = "";
                    try { if (Clipboard.ContainsText()) clip = Clipboard.GetText(); } catch { }
                    if (!string.IsNullOrEmpty(clip))
                        await Web.ExecuteScriptAsync("window.setFindText(" +
                            System.Text.Json.JsonSerializer.Serialize(clip) + ")");
                    break;
                case "copy":
                    var selection = root.TryGetProperty("text", out var textEl)
                        ? textEl.GetString() : null;
                    if (!string.IsNullOrEmpty(selection))
                    {
                        try { Clipboard.SetText(selection); } catch { }
                    }
                    break;
            }
        }
        catch (Exception ex) { StatusText.Text = "日志视图消息处理失败：" + ex.Message; }
    }

    // ---------- 范围刷新与状态栏 ----------

    private async Task OnRefreshTickAsync()
    {
        if (!IsLoaded || _exporting) return;
        try
        {
            var range = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (range.Earliest is null || range.Latest is null)
            {
                if (_history.Count > 0 || _first > 0)
                {
                    _history.Clear();
                    _consumedLines = 0;
                    _first = _last = 0;
                    await SendSetHistoryAsync([], "top");
                }
                StatusText.Text = "暂无历史日志（未启用记录或尚无数据）";
                StorageText.Text = "";
                return;
            }
            _last = range.Latest.Value;
            if (_first == 0 || range.Earliest.Value < _first) _first = range.Earliest.Value;
            // 已到过数据末尾后又来了新日志：重新允许贴底补齐（下一次滚动到
            // 底部时即可追上），仍然不自动滚动
            if (!_hasMoreNewer && _history.Count > 0 && _history[^1].UtcMs < _last)
                _hasMoreNewer = true;
            // 滑窗可能已把窗口头部推进到最早记录之后：保持“向上翻页”可用，
            // 被淘汰的行靠 ReadLastLines 重新加载（窗口头就是最早行时不可再向前）
            if (_history.Count > 0) _hasMoreOlder = _history[0].UtcMs > _first;
            _evicted = range.Evicted;
            StorageText.Text = $"已用 {MappingViewModel.FormatBytes(range.Bytes)} / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
            if (DateTime.UtcNow >= _nextGapsRefresh)
            {
                _gaps = await Task.Run(() => ReplayQuery.GetGaps(_mapping));
                _nextGapsRefresh = DateTime.UtcNow.AddSeconds(30);
            }
            // 刷新只更新状态，不移动正文视图
            UpdateCaptureStatus();
            if (_history.Count == 0 && !_loadingChunk && _webViewReady)
                await LoadInitialAsync();   // 打开时还没有数据，之后数据到达
        }
        catch (Exception ex) { StatusText.Text = "刷新失败：" + ex.Message; }
    }

    private async Task RefreshRangeAsync()
    {
        try
        {
            var range = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (range.Earliest is null || range.Latest is null)
            {
                _history.Clear();
                _first = _last = 0;
                StatusText.Text = "暂无历史日志（未启用记录或尚无数据）";
                StorageText.Text = "";
                return;
            }
            _first = range.Earliest.Value;
            _last = range.Latest.Value;
            _evicted = range.Evicted;
            StorageText.Text = $"已用 {MappingViewModel.FormatBytes(range.Bytes)} / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
            _gaps = await Task.Run(() => ReplayQuery.GetGaps(_mapping));
            _nextGapsRefresh = DateTime.UtcNow.AddSeconds(30);
            UpdateCaptureStatus();
            if (_webViewReady && _history.Count == 0 && !_loadingChunk)
                await LoadInitialAsync();   // 打开窗口：显示距离当前时间最远的日志
        }
        catch (Exception ex) { StatusText.Text = "加载失败：" + ex.Message; }
    }

    private void UpdateCaptureStatus()
    {
        var capture = _mapping.Capture;
        var state = capture is null
            ? (_mapping.Config.DataLog.Enabled ? "记录已停止（映射未运行）" : "记录未启用")
            : capture.State switch
            {
                CaptureState.Recording => "记录中",
                CaptureState.DiskShortage => "记录暂停：磁盘空间不足",
                _ => $"记录异常：{capture.StateReason}",
            };
        var position = _viewportUtcMs is long v ? $"定位 {ToLocal(v):MM-dd HH:mm:ss}" : "";
        var range = _first > 0 && _last > 0
            ? $"可回溯 {ToLocal(_first):yyyy-MM-dd HH:mm} ~ {ToLocal(_last):MM-dd HH:mm}" +
              GapsNote() +
              (_evicted ? "（早期日志已按容量淘汰）" : "")
            : "";
        // 常驻显示（不被定时刷新覆盖）：达上限后窗口双向滑窗，两端内容会交替滑出加载区
        var cap = _history.Count >= MaxHistoryLines
            ? $"已加载达 {MaxHistoryLines:N0} 行上限（上下续滚自动滑窗，全文可导出）" : "";
        StatusText.Text = string.Join("   ",
            new[] { state, position, range, cap }.Where(p => p.Length > 0));
        StatusText.ToolTip = StatusText.Text;   // 过长被省略号截断时可悬停看全文
    }

    // 面向用户的无记录区间提示：设备短暂静默（数十秒到几分钟）很常见，逐条罗列
    // 反而淹没真正重要的“停机/未运行”时段。只统计 ≥10 分钟的区间数量，并附最长
    // 区间的时间范围，直观回答“某段时间为什么没有日志”。
    private string GapsNote()
    {
        const long notableMs = 10 * 60_000, visibleMs = 60_000;
        var notable = 0;
        var hasLongest = false;
        long start = 0, end = 0, longest = 0;
        foreach (var g in _gaps)
        {
            var span = g.EndUtcMs - g.StartUtcMs;
            if (span < visibleMs) continue;
            if (span > longest)
            {
                longest = span;
                start = g.StartUtcMs;
                end = g.EndUtcMs;
                hasLongest = true;
            }
            if (span >= notableMs) notable++;
        }
        return hasLongest
            ? $"（无记录间隙 {notable} 处 · 最长 {ToLocal(start):MM-dd HH:mm} ~ {ToLocal(end):MM-dd HH:mm}）"
            : "";
    }

    private static DateTime ToLocal(long utcMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime().DateTime;

    // ---------- 历史分块加载（滚动到上下边缘触发，来自页面） ----------

    private async Task LoadInitialAsync()
    {
        if (!_webViewReady || _loadingChunk || _history.Count > 0 || _first <= 0) return;
        _loadingChunk = true;
        try
        {
            var chunk = await Task.Run(() => ReplayQuery.Read(_mapping, _first, _last)
                .Take(InitialChunkLines).ToList());
            if (chunk.Count == 0) return;
            _history.AddRange(chunk);
            _hasMoreOlder = false;   // 从最早开始加载
            _consumedLines = chunk.Count;
            _hasMoreNewer = _consumedLines >= InitialChunkLines;
            await SendSetHistoryAsync(_history, "top");
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { _loadingChunk = false; }
    }

    // 用户滚动到最顶部 = 想看最早：连续向前补齐分片直到有效历史起点（用户滚离
    // 顶部立即停止）。已加载行数达上限时淘汰最新的已加载行腾位置（与触底方向
    // 对称的双向滑窗）；_consumedLines 随尾部裁剪同步回退，之后向下翻页会重新
    // 服务被淘汰的行，不会跳过或重复。
    private async Task LoadOlderAsync()
    {
        if (!_webViewReady || _loadingChunk || _history.Count == 0) return;
        _loadingChunk = true;
        try
        {
            while (_hasMoreOlder && await TopIntentAsync())
            {
                if (_history.Count >= MaxHistoryLines)
                {
                    var trim = Math.Min(ChunkLines, _history.Count);
                    _history.RemoveRange(_history.Count - trim, trim);
                    _consumedLines -= trim;
                    _hasMoreNewer = true;
                }
                var take = Math.Min(ChunkLines, MaxHistoryLines - _history.Count);
                var older = await Task.Run(() =>
                    ReplayQuery.ReadLastLines(_mapping, _history[0].UtcMs, take));
                if (older.Count == 0)
                {
                    _hasMoreOlder = false;
                    break;
                }
                _history.InsertRange(0, older);
                // 前插后整体重设并贴顶：这是完成"拖到顶部"的手动意图（与触底对称），
                // 视口落在补齐后真正最早的内容上，级联得以继续
                await SendSetHistoryAsync(_history, "top");
            }
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally
        {
            _loadingChunk = false;
            SendEdgeHandled();   // 页面贴顶挂起一个待回执，务必应答，否则翻页永久卡死
        }
    }

    // 用户滚动到最底部 = 想看最新：连续补齐后续分片直到数据末尾（用户滚离
    // 底部立即停止，绝不移动用户已定位的视口）；补齐完成后视口仍贴底才跳到
    // 真正的底部——这是完成"拖到底部"的手动意图，不是自动跟随。
    // 已加载行数达上限时不再停止，而是淘汰最旧的已加载行腾位置（滑窗），
    // 保证无论日志积累多久都能滚到最新；被淘汰的行往上翻时会重新加载。
    private async Task LoadNewerAsync()
    {
        if (!_webViewReady || _loadingChunk || _history.Count == 0) return;
        _loadingChunk = true;
        try
        {
            var cascaded = false;
            while (_hasMoreNewer && await BottomIntentAsync())
            {
                if (_history.Count >= MaxHistoryLines)
                {
                    // 滑窗重置页面：视口本就贴底，淘汰顶部行不影响定位。
                    // 续读用 _consumedLines 绝对游标（Skip 行数），不受裁剪影响，
                    // 否则裁掉最旧行后会把已读过的行再读一遍。
                    _history.RemoveRange(0, Math.Min(ChunkLines, _history.Count));
                    _hasMoreOlder = true;   // 顶部行被淘汰：向上翻页（ReadLastLines）重新加载
                    await SendSetHistoryAsync(_history, "bottom");
                }
                var take = Math.Min(ChunkLines, MaxHistoryLines - _history.Count);
                var newer = await Task.Run(() => ReplayQuery.Read(_mapping, _first, _last)
                    .Skip(_consumedLines).Take(take).ToList());
                if (newer.Count == 0)
                {
                    _hasMoreNewer = false;
                    break;
                }
                _history.AddRange(newer);
                _consumedLines += newer.Count;
                await SendAppendAsync(newer);
                cascaded = true;
            }
            if (cascaded && !await BottomIntentAsync())
                return;   // 用户中途滚走了：保持其定位，不移动视口
            if (cascaded)
            {
                try { await Web.ExecuteScriptAsync("window.scrollToEnd()"); } catch { }
            }
        }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally
        {
            _loadingChunk = false;
            SendEdgeHandled();   // 页面贴底挂起一个待回执，务必应答，否则翻页永久卡死
        }
    }

    private async Task<bool> BottomIntentAsync()
    {
        if (!_webViewReady) return false;
        try { return (await Web.ExecuteScriptAsync("window.bottomIntent()")).Trim() == "true"; }
        catch { return false; }
    }

    private async Task<bool> TopIntentAsync()
    {
        if (!_webViewReady) return false;
        try { return (await Web.ExecuteScriptAsync("window.topIntent()")).Trim() == "true"; }
        catch { return false; }
    }

    // ---------- 与页面的桥接 ----------

    private async Task SendSetHistoryAsync(IReadOnlyList<ReplayQuery.Line> lines, object scrollTop)
    {
        var b64 = ToBase64(SerializeLines(lines));
        var times = System.Text.Json.JsonSerializer.Serialize(lines.Select(l => l.UtcMs));
        var arg = scrollTop is string s ? $"'{s}'" : scrollTop.ToString();
        await Web.ExecuteScriptAsync($"window.setHistoryB64('{b64}', {arg}, {times})");
    }

    private async Task SendAppendAsync(IReadOnlyList<ReplayQuery.Line> lines)
    {
        var b64 = ToBase64(SerializeLines(lines));
        var times = System.Text.Json.JsonSerializer.Serialize(lines.Select(l => l.UtcMs));
        await Web.ExecuteScriptAsync($"window.appendB64('{b64}', {times})");
    }

    // 宿主→页面消息必须用 PostWebMessageAsJson；ExecuteScriptAsync 里的
    // window.chrome.webview.postMessage 只会发回宿主，页面收不到（曾导致
    // edgePostPending 永久卡死、回溯窗口只能翻一页）。
    private void SendEdgeHandled()
    {
        if (!_webViewReady) return;
        try { Web.CoreWebView2.PostWebMessageAsJson("{\"type\":\"edgeHandled\"}"); }
        catch { /* 页面可能在关闭中 */ }
    }

    private string SerializeLines(IReadOnlyList<ReplayQuery.Line> lines)
    {
        var stamp = StampCheck.IsChecked == true;
        var sb = new StringBuilder();
        foreach (var line in lines)
            sb.Append(ReplayQuery.Format(line, stamp)).Append('\n');
        return sb.ToString();
    }

    private static string ToBase64(string text) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    // ---------- 工具栏 ----------

    private void OnFindOpenClick(object sender, RoutedEventArgs e) => _ = OpenTerminalFindAsync();

    private async Task OpenTerminalFindAsync()
    {
        if (!_webViewReady) return;
        try { await Web.ExecuteScriptAsync("window.openTerminalFind()"); } catch { }
    }

    private void OnStampChanged(object sender, RoutedEventArgs e)
    {
        if (!_webViewReady || _history.Count == 0) return;
        _ = SendSetHistoryAsync(_history, "keep");   // 切换时间戳保持浏览位置
    }

    // ---------- 清空 ----------

    private async void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (_exporting) return;
        long bytes = 0;
        var since = "";
        try
        {
            var range = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (range.Earliest is null)
            {
                StatusText.Text = "暂无历史日志，无需清空";
                return;
            }
            bytes = range.Bytes;
            since = $"\n记录自 {ToLocal(range.Earliest.Value):yyyy-MM-dd HH:mm} 起，已用 {MappingViewModel.FormatBytes(bytes)}";
        }
        catch (Exception ex) { StatusText.Text = "读取日志占用失败：" + ex.Message; return; }

        var ask = MessageBox.Show(this,
            $"确定清空映射「{_mapping.Config.Name}」的全部回溯日志吗？{since}\n\n" +
            "清空后不可恢复；清空后映射将继续记录新日志。",
            "清空回溯日志", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (ask != MessageBoxResult.Yes) return;
        try
        {
            await Task.Run(() =>
            {
                var store = _mapping.Capture?.ReplayStore;
                if (store is not null)
                {
                    store.Reset();   // 映射运行中：直接重置活跃存储，记录不中断
                    return;
                }
                var dir = _mapping.Config.DataLog.ReplayDirectory(_mapping.Config.Id);
                using var temp = new ReplaySegmentStore(dir, recover: false);
                temp.Reset();
            });
            // 立即清空视图与状态（不等 2 秒刷新）
            _history.Clear();
            _consumedLines = 0;
            _hasMoreOlder = _hasMoreNewer = false;
            _viewportUtcMs = null;
            _gaps = [];
            _evicted = false;
            _first = _last = 0;
            _nextGapsRefresh = DateTime.MinValue;
            await SendSetHistoryAsync([], "top");
            UpdateCaptureStatus();
            StorageText.Text = $"已用 0 B / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
        }
        catch (Exception ex) { StatusText.Text = "清空失败：" + ex.Message; }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _ = OpenTerminalFindAsync();
            e.Handled = true;
        }
    }

    // ---------- 导出 ----------

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_first <= 0 || _exporting) return;
        var dialog = new ReplayExportDialog(_first, _last, _history.Count,
            ReplayQuery.GetDatesWithData(_mapping)) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var start = dialog.RangeStart;
        var end = dialog.RangeEnd;
        var includeStamp = dialog.IncludeStamp;
        var save = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "日志文件|*.log|文本文件|*.txt",
            FileName = SanitizeFileName(_mapping.Config.Name) + "_" +
                ToLocal(start).ToString("yyyyMMdd_HHmmss") + ".log",
        };
        if (save.ShowDialog(this) != true) return;

        _exporting = true;
        ExportButton.Visibility = Visibility.Collapsed;
        ExportCancelButton.Visibility = Visibility.Visible;
        _exportCts = new CancellationTokenSource();
        var ct = _exportCts.Token;
        var exported = 0;
        var buffer = _history.ToList();
        try
        {
            await Task.Run(() =>
            {
                using var writer = new StreamWriter(save.FileName, false, new UTF8Encoding(false), 65536);
                IEnumerable<ReplayQuery.Line> source = dialog.ScopeResult switch
                {
                    ExportScope.Loaded => buffer,
                    _ => ReplayQuery.Read(_mapping, start, end, ct),
                };
                foreach (var line in source)
                {
                    ct.ThrowIfCancellationRequested();
                    writer.WriteLine(ReplayQuery.Format(line, includeStamp));
                    exported++;
                    if (exported % 5000 == 0)
                        Dispatcher.BeginInvoke(() => StatusText.Text = $"导出中… 已写入 {exported} 行");
                }
            }, ct);
            StatusText.Text = $"导出完成：{exported} 行 → {save.FileName}";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = $"导出已取消（已写入 {exported} 行）";
            try { File.Delete(save.FileName); } catch { /* 半成品清理失败可忽略 */ }
        }
        catch (Exception ex)
        {
            StatusText.Text = "导出失败：" + ex.Message;
        }
        finally
        {
            _exporting = false;
            ExportButton.Visibility = Visibility.Visible;
            ExportCancelButton.Visibility = Visibility.Collapsed;
            _exportCts?.Dispose();
            _exportCts = null;
        }
    }

    private void OnExportCancelClick(object sender, RoutedEventArgs e) => _exportCts?.Cancel();

    private static string SanitizeFileName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            var invalid = Path.GetInvalidFileNameChars();
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        return sb.ToString().Trim();
    }

    // ---------- 自绘标题栏 ----------

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { ToggleMaximize(); return; }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch (InvalidOperationException) { /* 已在拖动中 */ }
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void OnMaximizeClick(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        MaxRestoreButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
    }
}
