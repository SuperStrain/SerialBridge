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
/// 打开时定位到最早的有效日志；拖动到两端直达首末页，滚轮逐页续读；
/// 已加载内容达上限后继续向底/顶滚动以滑窗方式淘汰另一端已加载行，
/// 保证无论日志积累多久都能滚到最新、也能翻回最早；
/// 日志无时间限制，仅按存储容量淘汰最旧数据（状态栏有淘汰提示）。
/// 视图只随手动滚动移动，绝不自动滚动。
/// </summary>
public partial class ReplayWindow : Wpf.Ui.Controls.FluentWindow
{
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
    // 直接使用窗口首尾行的 RecordId 续读，同毫秒内的记录也能精确定位。
    private bool _tailPending, _hasMoreOlder, _hasMoreNewer;
    private ReplayQuery.Range? _range;
    private int _rangeVersion;
    private bool _refreshing, _clearing;
    private CancellationTokenSource? _pageCts;
    private bool _webViewReady;
    private readonly SemaphoreSlim _historyRenderGate = new(1, 1);
    private int _historyVersion;
    private TaskCompletionSource? _historyRendered;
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
        _refreshTimer.Tick += async (_, _) => await RefreshRangeAsync();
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
        _webViewReady = false;
        _rangeVersion++;
        _pageCts?.Cancel();
        ResetNavigation();
        _historyRendered?.TrySetCanceled();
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
                    _ = LoadPageAsync(older: true, jump: true, initial: true);
                    break;
                case "loadOlder":
                case "loadNewer":
                    _ = LoadPageAsync(type == "loadOlder", root.GetProperty("jump").GetBoolean());
                    break;
                case "cancelPage":
                    _pageCts?.Cancel();
                    break;
                case "seek":
                    _ = SeekAsync(root.GetProperty("row").GetInt64());
                    break;
                case "cancelSeek":
                    _seeking?.Cancel();
                    break;
                case "search":
                    _ = SearchAsync(root.GetProperty("text").GetString() ?? "", root.GetProperty("id").GetInt32());
                    break;
                case "renderCounts":
                    if (root.GetProperty("batch").GetInt32() == _renderBatch)
                    {
                        _renderCounts?.TrySetResult(root.GetProperty("counts").EnumerateArray()
                            .Select(value => value.GetInt32()).ToArray());
                        _renderCounts = null;
                    }
                    break;
                case "findHit":
                    _ = SeekAsync(0, root.GetProperty("id").GetInt32(), root.GetProperty("ordinal").GetInt64());
                    break;
                case "historyRendered":
                    var version = root.GetProperty("version").GetInt32();
                    if (version != _historyVersion) break;
                    _historyRendered?.TrySetResult();
                    // 先确认写入，翻页/定位才能释放分页锁。溢出恢复随同一次渲染排队。
                    if (root.GetProperty("overflow").GetBoolean())
                        await HandleBufferOverflowAsync(version, root.GetProperty("keepStart").GetBoolean());
                    break;
                case "viewportTime":
                    _viewportUtcMs = root.TryGetProperty("utcMs", out var utcEl) &&
                        utcEl.ValueKind == System.Text.Json.JsonValueKind.Number
                        ? utcEl.GetInt64() : null;
                    if (_index is { Count: > 0 } index && _windowStart is long start &&
                        root.TryGetProperty("localRow", out var local) && local.GetInt32() >= 0)
                        RowPosition.Text = $"第 {Math.Min(index.Count, start + local.GetInt32() + 1):N0} 行 / 共 {index.Count:N0} 行";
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

    private async Task RefreshRangeAsync()
    {
        if (!IsLoaded || _refreshing || _clearing || _exporting || _pageCts is not null) return;
        _refreshing = true;
        var version = _rangeVersion;
        try
        {
            var range = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (version != _rangeVersion || !IsLoaded) return;
            var changedStore = _range is not null && range.CaptureGeneration != _range.CaptureGeneration;
            if (changedStore || range.Earliest is null)
            {
                if (_history.Count > 0)
                {
                    ResetHistory();
                    await SendSetHistoryAsync([], "top");
                }
                _nextGapsRefresh = DateTime.MinValue;
            }
            ApplyRange(range);
            if (_webViewReady && _history.Count == 0 && _first > 0)
                await LoadPageAsync(older: true, jump: true, initial: true);
        }
        catch (Exception ex) { StatusText.Text = "刷新失败：" + ex.Message; }
        finally { _refreshing = false; }
    }

    private void ApplyRange(ReplayQuery.Range range)
    {
        var previous = _range;
        if (previous is not null && (previous.Revision != range.Revision ||
            previous.CaptureGeneration != range.CaptureGeneration || range.Earliest is null && previous.Earliest is not null ||
            _index is not null && !_index.Matches(_index.Range, _mapping.Config.DataLog)))
            ResetNavigation();
        _range = range;
        _ = UpdateIndexAsync();
        _first = range.Earliest ?? 0;
        _last = range.Latest ?? 0;
        _evicted = range.Evicted;
        if (range.Earliest is null)
        {
            _gaps = [];
            StatusText.Text = "暂无历史日志（未启用记录或尚无数据）";
            StorageText.Text = "";
            return;
        }
        // 追加可能与上一条记录同毫秒。刷新只开放下一次手动续读，不移动视口。
        if (_history.Count > 0 && previous is not null)
        {
            if (previous.Bytes != range.Bytes || previous.Latest != range.Latest)
                _hasMoreNewer = true;
            // 淘汰可能移动有效起点，即使上一页已到顶也应允许重新定位。
            if (previous.Revision != range.Revision || previous.Earliest != range.Earliest)
                _hasMoreOlder = true;
        }
        if (previous?.Revision != range.Revision || DateTime.UtcNow >= _nextGapsRefresh)
        {
            _gaps = ReplayQuery.GetGaps(_mapping, capturedRange: range);
            _nextGapsRefresh = DateTime.UtcNow.AddSeconds(30);
        }
        StorageText.Text = $"已用 {MappingViewModel.FormatBytes(range.Bytes)} / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
        UpdateCaptureStatus();
    }

    private void ResetHistory()
    {
        _history.Clear();
        _windowStart = null;
        _hasMoreOlder = _hasMoreNewer = _tailPending = false;
        _viewportUtcMs = null;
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
        StatusText.ToolTip = StatusText.Text;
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

    // 拖动滚动条到边缘直接换到首/末页。滚轮和翻页键只取相邻一页，
    // 保留当前阅读位置，避免为了跨越大量历史而逐页解码、传输和重绘。
    private async Task LoadPageAsync(bool older, bool jump, bool initial = false)
    {
        if (!_webViewReady || _clearing || _pageCts is not null || _range is null ||
            (initial ? _history.Count != 0 : _history.Count == 0) ||
            (!initial && !jump && !(older ? _hasMoreOlder : _hasMoreNewer)) || !_pageGate.Wait(0))
        {
            if (!initial) SendEdgeHandled();
            return;
        }

        using var cts = new CancellationTokenSource();
        _pageCts = cts;
        _rangeVersion++;
        var ct = cts.Token;
        try
        {
            var range = _range;
            var anchor = initial ? null : older ? _history[0] : _history[^1];
            var pendingTail = _tailPending;
            // 翻页和回顶复用定时刷新的快照。主动回底时立即发布最新范围。
            var refresh = jump && !older;
            ReplayQuery.PagedLines? result = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (refresh) range = await Task.Run(() => ReplayQuery.GetRange(_mapping), ct);
                ct.ThrowIfCancellationRequested();
                if (range.Earliest is null) break;
                var changed = range.CaptureGeneration != _range.CaptureGeneration ||
                    range.Revision != _range.Revision || range.Earliest != _range.Earliest;
                if (range.CaptureGeneration != _range.CaptureGeneration) jump = true;
                if (!initial && !changed && (older ? !_hasMoreOlder :
                    !_hasMoreNewer && range.Latest == _range.Latest && range.Bytes == _range.Bytes))
                    return;

                try
                {
                    result = await Task.Run(() =>
                    {
                        if (jump && !older)
                            return ReplayQuery.ReadLatestPage(_mapping, ChunkLines, range, ct);
                        if (!jump && older)
                            return ReplayQuery.ReadLinesBefore(_mapping, anchor!.RecordId, anchor.UtcMs,
                                ChunkLines, ct, range);
                        return ReplayQuery.ReadLinesAfter(_mapping, jump ? null : anchor!.RecordId,
                            anchor?.UtcMs ?? 0, range.Latest!.Value, ChunkLines,
                            anchor?.Text.Length ?? 0, !jump && pendingTail, ct, range);
                    }, ct);
                    break;
                }
                catch (IOException) when (attempt == 0)
                {
                    // 分段可能刚被淘汰。丢弃旧快照，最多重查一次。
                    refresh = true;
                }
            }
            ct.ThrowIfCancellationRequested();
            if (!_webViewReady || range.CaptureGeneration != ReplayQuery.StorageIdentity(_mapping)) return;
            if (result is null)
            {
                ResetHistory();
                await SendSetHistoryAsync([], "top");
                ApplyRange(range);
                return;
            }
            if (!ReferenceEquals(range, _range)) ApplyRange(range);
            if (jump || !result.AnchorFound)
            {
                // 锚点丢失时，查询返回的是存储起点，不能拼接到旧窗口。
                bool latest = !older && result.AnchorFound;
                ResetHistory();
                _history.AddRange(result.Lines);
                if (!latest) _windowStart = 0;
                else if (_index?.Matches(range, _mapping.Config.DataLog) == true)
                    _windowStart = _index.Count - result.Lines.Count;
                _hasMoreOlder = latest && !result.Exhausted;
                _hasMoreNewer = !latest && !result.Exhausted;
                _tailPending = result.PendingTail;
                await SendSetHistoryAsync(_history, latest ? "bottom" : "top");
            }
            else
            {
                await MergePageAsync(result, older);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { StatusText.Text = "加载失败：" + ex.Message; }
        finally
        {
            _pageCts = null;
            _pageGate.Release();
            if (!initial) SendEdgeHandled();
            _ = SyncOverviewAsync();
        }
    }

    private async Task MergePageAsync(ReplayQuery.PagedLines page, bool older)
    {
        if (older) _hasMoreOlder = !page.Exhausted;
        else _hasMoreNewer = !page.Exhausted;
        if (page.Lines.Count == 0) return;

        if (older)
        {
            _history.InsertRange(0, page.Lines);
            _windowStart -= page.Lines.Count;
            if (_history.Count > MaxHistoryLines)
            {
                _history.RemoveRange(MaxHistoryLines, _history.Count - MaxHistoryLines);
                _tailPending = false;
                _hasMoreNewer = true;
            }
            await SendSetHistoryAsync(_history, new { shift = page.Lines.Count, step = -3 });
            return;
        }

        // 未完成尾行增长时，按记录位置替换，长行换行后也不会残留旧内容。
        bool replace = _tailPending && page.Lines[0].RecordId == _history[^1].RecordId;
        if (replace) _history.RemoveAt(_history.Count - 1);
        _history.AddRange(page.Lines);
        _tailPending = page.PendingTail;
        int trim = Math.Max(0, _history.Count - MaxHistoryLines);
        if (trim > 0)
        {
            _history.RemoveRange(0, trim);
            _windowStart += trim;
            _hasMoreOlder = true;
        }
        if (trim == 0 && !replace)
            await SendAppendAsync(page.Lines);
        else
            await SendSetHistoryAsync(_history, new { shift = -trim, step = 3 });
    }

    private async Task HandleBufferOverflowAsync(int version, bool keepStart)
    {
        await _pageGate.WaitAsync();
        try
        {
            // 排队期间若已换页，新渲染有自己的溢出状态，不能再按旧通知裁剪。
            if (!_webViewReady || _clearing || version != _historyVersion || _history.Count < 2) return;
            int trim = Math.Min(ChunkLines, _history.Count / 2);
            if (keepStart)
            {
                // 向上翻页时保留刚读出的历史，否则长行会让回顶永远停在同一页。
                _history.RemoveRange(_history.Count - trim, trim);
                _tailPending = false;
                _hasMoreNewer = true;
            }
            else
            {
                _history.RemoveRange(0, trim);
                _windowStart += trim;
                _hasMoreOlder = true;
            }
            await SendSetHistoryAsync(_history, keepStart ? "top" : "keep");
            await SyncOverviewAsync();
            UpdateCaptureStatus();
        }
        finally { _pageGate.Release(); }
    }

    // ---------- 与页面的桥接 ----------

    private async Task SendHistoryScriptAsync(Func<int, string> script)
    {
        // ExecuteScriptAsync 返回时 xterm 可能还在异步写入。等本次重绘完成再翻页，
        // 防止下一次 reset 打断前一页，或把写入期间的临时滚动当成用户滚离。
        await _historyRenderGate.WaitAsync();
        try
        {
            if (!_webViewReady) return;
            var version = ++_historyVersion;
            var rendered = _historyRendered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            await Web.ExecuteScriptAsync(script(version));
            await rendered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            _historyRendered = null;
            _historyRenderGate.Release();
        }
    }

    private Task SendSetHistoryAsync(IReadOnlyList<ReplayQuery.Line> lines, object scrollTop)
    {
        var b64 = ToBase64(SerializeLines(lines));
        var times = System.Text.Json.JsonSerializer.Serialize(lines.Select(l => l.UtcMs));
        var arg = System.Text.Json.JsonSerializer.Serialize(scrollTop);
        return SendHistoryScriptAsync(version => $"window.setHistoryB64('{b64}', {arg}, {times}, {version})");
    }

    private Task SendAppendAsync(IReadOnlyList<ReplayQuery.Line> lines)
    {
        var b64 = ToBase64(SerializeLines(lines));
        var times = System.Text.Json.JsonSerializer.Serialize(lines.Select(l => l.UtcMs));
        return SendHistoryScriptAsync(version => $"window.appendB64('{b64}', {times}, {version})");
    }


    // 宿主→页面消息必须用 PostWebMessageAsJson；ExecuteScriptAsync 里的
    // window.chrome.webview.postMessage 只会发回宿主，页面收不到（曾导致
    // pendingEdge 永久卡死、回溯窗口只能翻一页）。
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
            sb.Append(ReplayQuery.FormatForTerminal(line, stamp)).Append('\n');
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
        CancelSearch();
        NotifyPage(new { type = "stampChanged" });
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
        _clearing = true;
        ResetNavigation();
        _rangeVersion++;
        _pageCts?.Cancel();
        try
        {
            var fullyCleared = await Task.Run(() => ReplayQuery.Reset(_mapping));
            if (!fullyCleared)
            {
                // 部分文件被外部句柄占用，删除失败：文件和索引保持一致，
                // 数据不会被 Recover 重新发现，但也不算清空成功
                StatusText.Text = "清空未完成：部分日志文件被占用，请关闭相关窗口后重试";
                UpdateCaptureStatus();
                return;
            }
            _range = null;
            ResetHistory();
            _gaps = [];
            _evicted = false;
            _first = _last = 0;
            _nextGapsRefresh = DateTime.MinValue;
            await SendSetHistoryAsync([], "top");
            UpdateCaptureStatus();
            StorageText.Text = $"已用 0 B / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
        }
        catch (Exception ex) { StatusText.Text = "清空失败：" + ex.Message; }
        finally { _clearing = false; }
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
        if (_exporting || _clearing) return;
        _exporting = true; // also guard asynchronous preparation against re-entry
        try
        {
            var (range, dates) = await Task.Run(() =>
            {
                var snapshot = ReplayQuery.GetRange(_mapping);
                return (snapshot, ReplayQuery.GetDatesWithData(snapshot));
            });
            if (!IsLoaded) return;
            if (range.Earliest is not long first || range.Latest is not long last)
            {
                StatusText.Text = "暂无有效日志可导出";
                return;
            }
            // 对话框打开后，仍可能收到之前发起的翻页、定位或缓冲区裁剪回执。
            var buffer = _history.ToArray();
            var index = _index;
            var dialog = new ReplayExportDialog(first, last, buffer.Length, dates,
                range.HasMissingData || range.DroppedBlocks > 0, range.Evicted) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            bool loaded = dialog.ScopeResult == ExportScope.Loaded;
            var start = loaded ? buffer[0].UtcMs : dialog.RangeStart;
            var end = dialog.RangeEnd;
            var includeStamp = dialog.IncludeStamp;
            var save = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "日志文件|*.log|文本文件|*.txt",
                FileName = SanitizeFileName(_mapping.Config.Name) + "_" +
                    ToLocal(start).ToString("yyyyMMdd_HHmmss") + ".log",
            };
            if (save.ShowDialog(this) != true || !IsLoaded) return;
            var path = save.FileName;

            ExportButton.Visibility = Visibility.Collapsed;
            ExportCancelButton.Visibility = Visibility.Visible;
            _exportCts = new CancellationTokenSource();
            var ct = _exportCts.Token;
            var progress = new Progress<long>(count =>
            {
                if (_exportCts?.Token == ct) StatusText.Text = $"导出中… 已写入 {count} 行";
            });
            var exported = await Task.Run(() =>
            {
                var source = loaded ? buffer : ReplayQuery.ReadForExport(_mapping, range, start, end, ct, index);
                return ReplayExport.Save(path, source, includeStamp, ct, progress);
            }, ct);
            StatusText.Text = exported == 0 ? "所选范围没有日志，未写入文件" : $"导出完成：{exported} 行 → {path}";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "导出已取消，目标文件未更改";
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
