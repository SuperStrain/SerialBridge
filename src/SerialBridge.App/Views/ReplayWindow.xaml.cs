using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SerialBridge.App.Services;
using SerialBridge.App.ViewModels;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Models;

namespace SerialBridge.App.Views;

/// <summary>
/// 日志回溯窗口：只读历史查看，沿用串口终端的深色视觉与 Consolas 字体。
/// 时间轴定位/缩放/密度/异常标记，正文连续分页加载与跟随最新。
/// 回溯不向设备发送任何数据，也不占用实时串口连接名额。
/// </summary>
public partial class ReplayWindow : Wpf.Ui.Controls.FluentWindow
{
    private const int BackPageLines = 400;      // 向上翻页行数
    private const int ForwardPageLines = 600;   // 初始向后加载行数
    private const int MaxBufferLines = 1200;    // 正文缓冲上限（防大日志占满内存）
    private const int MaxSearchPages = 2000;    // 单次“下一处”最多向下翻页数
    private const double LineHeightPx = 19;     // 与 FlowDocument LineHeight 保持一致

    private static readonly Dictionary<Guid, ReplayWindow> Windows = new();

    private readonly MappingRuntime _mapping;
    private readonly DispatcherTimer _refreshTimer;
    private DateTime _nextGapsRefresh = DateTime.MinValue;

    // 有效历史范围与当前时间轴视图
    private long _first, _last;
    private long _viewStart, _viewEnd;
    private IReadOnlyList<ReplayQuery.Gap> _gaps = [];

    // 正文缓冲与翻页状态
    private List<ReplayQuery.Line> _lines = [];
    private bool _hasMoreBefore, _hasMoreAfter;
    private bool _follow;

    // 异常规则匹配器（规则集指纹变化时重建并重扫）
    private ReplayRuleMatcher? _matcher;
    private string _rulesFingerprint = "";

    // 后台任务取消
    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _viewCts;      // 密度 + 异常标记扫描
    private CancellationTokenSource? _searchCountCts;
    private CancellationTokenSource? _exportCts;
    private bool _exporting;
    private int _scanViewHash;                      // 进行中扫描的视图指纹

    // 搜索状态
    private SearchScope _searchScope = SearchScope.AllHistory;
    private long _searchRangeStart, _searchRangeEnd;
    private Func<string, bool>? _searchPredicate;
    private readonly List<(int Line, int Start, int Length)> _searchMatches = [];
    private int _searchCurrent = -1;
    private long _searchPosTime = long.MinValue;    // 已扫描到的位置（上一命中时间）
    private int _searchPosStart;
    private bool _searchWrapped;
    private int _searchTotal = -1;                  // 范围内命中行数（后台统计）

    private ScrollViewer? _logScroll;
    private bool _renderQueued;
    private readonly DispatcherTimer _searchDebounce;   // 搜索输入防抖
    private readonly DispatcherTimer _sliderDebounce;   // 拖动时间轴防抖

    public ReplayWindow(MappingRuntime mapping)
    {
        _mapping = mapping;
        InitializeComponent();
        Title = mapping.Config.Name + " — 日志回溯";
        Opacity = 1;
        Loaded += OnLoaded;
        Closed += OnWindowClosed;
        ReplayRulesWindow.RulesChanged += OnRulesChanged;

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _refreshTimer.Tick += async (_, _) => await OnRefreshTickAsync();
        _searchDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _searchDebounce.Tick += async (_, _) =>
        {
            _searchDebounce.Stop();
            await RestartSearchAsync();
        };
        _sliderDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _sliderDebounce.Tick += async (_, _) =>
        {
            _sliderDebounce.Stop();
            await JumpToTimeAsync(PositionTime());
        };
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
        _logScroll = LogBox.Template?.FindName("PART_ContentHost", LogBox) as ScrollViewer;
        if (_logScroll is not null) _logScroll.ScrollChanged += OnLogScrollChanged;
        _refreshTimer.Start();
        await RefreshRangeAsync(jumpLatest: true);
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        Windows.Remove(_mapping.Config.Id);
        _refreshTimer.Stop();
        _searchDebounce.Stop();
        _sliderDebounce.Stop();
        ReplayRulesWindow.RulesChanged -= OnRulesChanged;
        _loadCts?.Cancel();
        _viewCts?.Cancel();
        _searchCountCts?.Cancel();
        _exportCts?.Cancel();
    }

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

    // ---------- 范围刷新与跟随 ----------

    private async Task OnRefreshTickAsync()
    {
        if (!IsLoaded || _exporting) return;
        try
        {
            var range = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (range.Earliest is null || range.Latest is null)
            {
                if (_lines.Count > 0 || _first > 0)
                {
                    _lines = []; _first = _last = 0; _viewStart = _viewEnd = 0;
                    RenderLog();
                }
                StatusText.Text = "暂无历史日志（未启用记录或尚无数据）";
                StorageText.Text = "";
                return;
            }
            _last = range.Latest.Value;
            if (_first == 0 || range.Earliest.Value < _first) _first = range.Earliest.Value;
            StorageText.Text = $"已用 {MappingViewModel.FormatBytes(range.Bytes)} / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
            if (_viewEnd == 0)
            {
                _gaps = await Task.Run(() => ReplayQuery.GetGaps(_mapping));
                _nextGapsRefresh = DateTime.UtcNow.AddSeconds(30);
                SetView(_first, _last);
                await JumpToTimeAsync(_last, follow: true);
            }
            else
            {
                if (DateTime.UtcNow >= _nextGapsRefresh)
                {
                    _gaps = await Task.Run(() => ReplayQuery.GetGaps(_mapping));
                    _nextGapsRefresh = DateTime.UtcNow.AddSeconds(30);
                    _scanViewHash = 0;   // 缺失区间变化时重绘时间轴
                }
                if (_follow) await JumpToTimeAsync(_last, follow: true);
                else if (_last - _first <= 2 * 3600_000L) await DrawViewAsync();
                // 大范围（>2h）视图不做周期重扫：只在打开、缩放或规则变化时扫描
            }
            UpdateCaptureStatus();
        }
        catch (Exception ex) { StatusText.Text = "刷新失败：" + ex.Message; }
    }

    private async Task RefreshRangeAsync(bool jumpLatest)
    {
        try
        {
            var range = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (range.Earliest is null || range.Latest is null)
            {
                _lines = []; _first = _last = 0; _viewStart = _viewEnd = 0;
                RenderLog();
                StatusText.Text = "暂无历史日志（未启用记录或尚无数据）";
                StorageText.Text = "";
                return;
            }
            _first = range.Earliest.Value;
            _last = range.Latest.Value;
            StorageText.Text = $"已用 {MappingViewModel.FormatBytes(range.Bytes)} / 上限 {_mapping.Config.DataLog.MaxStorageMB} MB";
            _gaps = await Task.Run(() => ReplayQuery.GetGaps(_mapping));
            _nextGapsRefresh = DateTime.UtcNow.AddSeconds(30);
            UpdateCaptureStatus();
            SetView(_first, _last);
            await JumpToTimeAsync(jumpLatest ? _last : Math.Clamp(PositionTime(), _first, _last),
                follow: jumpLatest);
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
        var range = _first > 0 && _last > 0
            ? $"可回溯 {ToLocal(_first):yyyy-MM-dd HH:mm:ss} ~ {ToLocal(_last):HH:mm:ss}" +
              (_gaps.Count > 0 ? $"（缺失 {_gaps.Count} 段）" : "")
            : "";
        StatusText.Text = $"{state}   {range}";
    }

    private static DateTime ToLocal(long utcMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime().DateTime;

    // ---------- 正文加载与分页 ----------

    private async Task JumpToTimeAsync(long time, bool follow = false, long? selectTime = null)
    {
        SetFollow(follow);
        SetSliderPosition(time);
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try
        {
            var anchor = Math.Clamp(time, _first, _last);
            var window = await Task.Run(() => LoadWindowCore(anchor, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) return;
            _lines = window.Lines;
            _hasMoreBefore = window.HasMoreBefore;
            _hasMoreAfter = window.HasMoreAfter;
            RenderLog();
            if (selectTime is { } target)
            {
                var idx = _lines.FindIndex(l => l.UtcMs >= target);
                if (idx >= 0)
                {
                    var offset = (idx - VisibleLineCount() / 3) * LineHeightPx;
                    _logScroll?.ScrollToVerticalOffset(Math.Max(0, offset));
                }
            }
            else _logScroll?.ScrollToHome();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { if (ReferenceEquals(_loadCts, cts)) _loadCts = null; cts.Dispose(); }
    }

    /// <summary>围绕锚点装配一页正文：锚点前至多 BackPage+1 行（用于判断是否还有更早数据），
    /// 之后从锚点前最后一行顺序续读。时间相同的多行按枚举顺序衔接，不丢不重。</summary>
    private (List<ReplayQuery.Line> Lines, bool HasMoreBefore, bool HasMoreAfter) LoadWindowCore(
        long anchor, CancellationToken ct)
    {
        var rawBack = ReplayQuery.ReadLastLines(_mapping, anchor, BackPageLines + 2, ct,
            filter: IsDisplayLine).ToList();
        var truncated = rawBack.Count > BackPageLines;
        var back = truncated
            ? rawBack.Skip(rawBack.Count - BackPageLines).ToList()
            : rawBack;
        var resume = back.Count > 0 ? back[^1].UtcMs : anchor;
        var forward = DisplayLines(ReplayQuery.Read(_mapping, resume, _last, ct))
            .Skip(back.Count > 0 ? 1 : 0)
            .Take(ForwardPageLines + 1).ToList();
        var hasMoreAfter = forward.Count > ForwardPageLines;
        if (hasMoreAfter) forward.RemoveAt(forward.Count - 1);
        var lines = new List<ReplayQuery.Line>(back.Count + forward.Count);
        lines.AddRange(back);
        lines.AddRange(forward);
        return (lines, truncated, hasMoreAfter);
    }

    private async Task PageUpAsync()
    {
        if (_lines.Count == 0 || !_hasMoreBefore || _exporting) return;
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try
        {
            var raw = await Task.Run(() =>
                ReplayQuery.ReadLastLines(_mapping, _lines[0].UtcMs, BackPageLines + 1, cts.Token,
                    filter: IsDisplayLine).ToList(),
                cts.Token);
            if (cts.IsCancellationRequested || raw.Count == 0) return;
            _hasMoreBefore = raw.Count > BackPageLines;
            if (_hasMoreBefore) raw.RemoveAt(raw.Count - 1);
            _lines.InsertRange(0, raw);
            TrimBuffer();
            RenderLog();
            // 重建文档后恢复滚动位置到原先首行
            _logScroll?.ScrollToVerticalOffset(raw.Count * LineHeightPx);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { if (ReferenceEquals(_loadCts, cts)) _loadCts = null; cts.Dispose(); }
    }

    private async Task PageDownAsync()
    {
        if (_lines.Count == 0 || !_hasMoreAfter || _exporting) return;
        _loadCts?.Cancel();
        var cts = new CancellationTokenSource();
        _loadCts = cts;
        try
        {
            var last = _lines[^1].UtcMs;
            var raw = await Task.Run(() => DisplayLines(ReplayQuery.Read(_mapping, last, _last, cts.Token))
                .Skip(1).Take(BackPageLines + 1).ToList(), cts.Token);
            if (cts.IsCancellationRequested) return;
            if (raw.Count == 0) { _hasMoreAfter = false; return; }
            _hasMoreAfter = raw.Count > BackPageLines;
            if (_hasMoreAfter) raw.RemoveAt(raw.Count - 1);
            _lines.AddRange(raw);
            TrimBuffer();
            RenderLog();
            _logScroll?.ScrollToVerticalOffset(_logScroll.VerticalOffset);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally { if (ReferenceEquals(_loadCts, cts)) _loadCts = null; cts.Dispose(); }
    }

    private void TrimBuffer()
    {
        // 缓冲超限时丢最旧一行；搜索匹配按行号平移，避免高亮错位
        while (_lines.Count > MaxBufferLines)
        {
            _lines.RemoveAt(0);
            for (int i = 0; i < _searchMatches.Count; i++)
                _searchMatches[i] = (_searchMatches[i].Line - 1, _searchMatches[i].Start, _searchMatches[i].Length);
            while (_searchMatches.Count > 0 && _searchMatches[0].Line < 0) _searchMatches.RemoveAt(0);
        }
    }

    private int VisibleLineCount() =>
        _logScroll is { } s && s.ViewportHeight > 0
            ? Math.Max(5, (int)(s.ViewportHeight / LineHeightPx))
            : 30;

    private void OnLogScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_lines.Count == 0 || _exporting || _logScroll is null) return;
        SyncSliderToFirstVisibleLine();
        if (_logScroll.VerticalOffset <= 1 && _hasMoreBefore)
            _ = PageUpAsync();
        else if (_logScroll.VerticalOffset + _logScroll.ViewportHeight >= _logScroll.ExtentHeight - 1)
        {
            if (_hasMoreAfter) _ = PageDownAsync();
            else SetFollow(true);
        }
    }

    private void SyncSliderToFirstVisibleLine()
    {
        if (_viewEnd <= _viewStart || _lines.Count == 0) return;
        var idx = (int)Math.Clamp(_logScroll!.VerticalOffset / LineHeightPx, 0, _lines.Count - 1);
        SetSliderPosition(_lines[idx].UtcMs);
    }

    // ---------- 渲染 ----------

    private void RenderLog()
    {
        if (_renderQueued) return;
        _renderQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, RenderLogCore);
    }

    private void RenderLogCore()
    {
        _renderQueued = false;
        EnsureMatcher();
        var stamp = StampCheck.IsChecked == true;
        var isHex = _mapping.Config.DataLog.Format == DataLogFormat.Hex;
        // 文本格式按 ANSI 序列渲染（与 xterm.js 实时终端同色板）；HEX 行为纯文本
        var rendered = isHex ? null : AnsiTextRenderer.Render(_lines);
        var doc = new System.Windows.Documents.FlowDocument
        {
            PagePadding = new Thickness(0),
            PageWidth = 160000,   // 不换行：超长行横向滚动，行高恒定便于滚动联动
        };
        var paragraph = new System.Windows.Documents.Paragraph { Margin = new Thickness(0), LineHeight = LineHeightPx };
        var inlines = paragraph.Inlines;
        for (int i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (i > 0) inlines.Add(new System.Windows.Documents.LineBreak());
            if (stamp)
                inlines.Add(new System.Windows.Documents.Run(
                    $"[{ToLocal(line.UtcMs):yyyy-MM-dd HH:mm:ss.fff}] ") { Foreground = BrushFromHex("#6C7086") });
            if (rendered is not null)
                AppendAnsiRuns(inlines, i, rendered[i]);
            else
                AppendHighlightedText(inlines, i, line.Text);
        }
        doc.Blocks.Add(paragraph);
        LogBox.Document = doc;
    }

    /// <summary>搜索命中与规则高亮统一在“剥离转义后的显示文本”上计算，
    /// 保证高亮区间与渲染字符对齐。</summary>
    private string DisplayText(int index) =>
        _mapping.Config.DataLog.Format == DataLogFormat.Hex
            ? _lines[index].Text
            : AnsiTextRenderer.Strip(_lines[index].Text);

    /// <summary>显示行过滤：文本格式下剥离转义序列与残余控制字符后没有任何
    /// 可见字符的行不进入正文。设备的进度刷新/清屏等控制片段保留会形成
    /// 大片“只有时间戳的空行”，看起来像日志丢失。原始数据与导出、API 不受影响。</summary>
    private bool IsDisplayLine(ReplayQuery.Line line)
    {
        if (_mapping.Config.DataLog.Format == DataLogFormat.Hex) return true;
        var text = AnsiTextRenderer.Strip(line.Text);
        foreach (var c in text)
            if (c >= ' ' && c != '\u007f' && !char.IsWhiteSpace(c)) return true;
        return false;
    }

    private IEnumerable<ReplayQuery.Line> DisplayLines(IEnumerable<ReplayQuery.Line> source)
    {
        foreach (var line in source)
            if (IsDisplayLine(line)) yield return line;
    }

    /// <summary>输出一行的 ANSI 样式段，并把搜索命中区间叠加为背景色。</summary>
    private void AppendAnsiRuns(System.Windows.Documents.InlineCollection inlines, int lineIndex, List<AnsiRun> runs)
    {
        (int Line, int Start, int Length) current = _searchCurrent >= 0 && _searchCurrent < _searchMatches.Count
            ? _searchMatches[_searchCurrent] : (-1, 0, 0);
        var spans = _searchMatches.Where(m => m.Line == lineIndex)
            .Select(m => (m.Start, End: m.Start + m.Length, IsCurrent: (m.Line, m.Start, m.Length) == current))
            .ToList();
        int offset = 0;
        foreach (var run in runs)
        {
            int runStart = offset, runEnd = offset + run.Text.Length;
            var cuts = new SortedSet<int> { runStart, runEnd };
            foreach (var (start, end, _) in spans)
            {
                if (start > runStart && start < runEnd) cuts.Add(start);
                if (end > runStart && end < runEnd) cuts.Add(end);
            }
            var ordered = cuts.ToList();
            for (int k = 0; k < ordered.Count - 1; k++)
            {
                int a = ordered[k], b = ordered[k + 1];
                if (b <= a) continue;
                var text = run.Text[(a - runStart)..(b - runStart)];
                var hit = spans.FirstOrDefault(x => x.Start <= a && x.End >= b);
                var run2 = new System.Windows.Documents.Run(text)
                {
                    // 显式终端默认前景：主题的隐式文本色在深底上不可见，不能依赖继承
                    Foreground = run.Foreground is { } fg
                        ? ForegroundBrush(fg, run.Dim)
                        : AnsiTextRenderer.DefaultForegroundBrush,
                    Background = hit != default
                        ? BrushFromHex(hit.IsCurrent ? "#FFB86C" : "#FFF3A3")
                        : run.Background is { } bg ? BrushFromHex(bg) : null,
                    FontWeight = run.Bold ? System.Windows.FontWeights.Bold : FontWeights.Normal,
                };
                if (run.Underline)
                    run2.TextDecorations = System.Windows.TextDecorations.Underline;
                inlines.Add(run2);
            }
            offset = runEnd;
        }
    }

    private static readonly Dictionary<string, SolidColorBrush> ForegroundCache = new();

    /// <summary>前景色（含暗淡透明度），与终端主题前景一致。</summary>
    private static SolidColorBrush ForegroundBrush(string hex, bool dim)
    {
        var key = dim ? hex + ":dim" : hex;
        if (ForegroundCache.TryGetValue(key, out var cached)) return cached;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        if (dim) brush.Opacity = 0.55;
        brush.Freeze();
        ForegroundCache[key] = brush;
        return brush;
    }

    /// <summary>按异常规则与搜索命中把一行拆成带背景色的 Run 序列。
    /// 优先级：当前搜索命中 > 其他搜索命中 > 异常规则。</summary>
    private void AppendHighlightedText(System.Windows.Documents.InlineCollection inlines, int lineIndex, string text)
    {
        if (text.Length == 0) return;
        // ruleIdx：命中的规则序号（+1，0 表示无），逐规则使用各自颜色；
        // searchLevel：2 搜索命中、3 当前搜索命中，优先级高于规则色。
        var ruleIdx = new byte[text.Length];
        var ruleColors = new List<string>();
        var searchLevel = new byte[text.Length];
        if (_matcher is not null)
        {
            var display = _mapping.Config.DataLog.Format == DataLogFormat.Hex
                ? text : AnsiTextRenderer.Strip(text);
            foreach (var (start, end, rule) in _matcher.Matches(display))
            {
                var idx = ruleColors.FindIndex(c => c == rule.Color);
                if (idx < 0)
                {
                    ruleColors.Add(rule.Color);
                    idx = ruleColors.Count - 1;
                }
                for (int i = start; i < Math.Min(end, text.Length); i++)
                    if (ruleIdx[i] == 0) ruleIdx[i] = (byte)(idx + 1);
            }
        }
        (int Line, int Start, int Length) current = _searchCurrent >= 0 && _searchCurrent < _searchMatches.Count
            ? _searchMatches[_searchCurrent] : (-1, 0, 0);
        foreach (var (line, start, length) in _searchMatches)
        {
            if (line != lineIndex) continue;
            var level = (line, start, length) == current ? (byte)3 : (byte)2;
            for (int i = start; i < Math.Min(start + length, text.Length); i++)
                searchLevel[i] = Math.Max(searchLevel[i], level);
        }
        int runStart = 0;
        Brush? BackgroundFor(int i) => searchLevel[i] switch
        {
            3 => BrushFromHex("#FFB86C"),
            2 => BrushFromHex("#FFF3A3"),
            _ => ruleIdx[i] > 0 ? BrushFromHex(ruleColors[ruleIdx[i] - 1]) : null,
        };
        for (int i = 1; i <= text.Length; i++)
        {
            if (i < text.Length && searchLevel[i] == searchLevel[runStart] && ruleIdx[i] == ruleIdx[runStart]) continue;
            inlines.Add(new System.Windows.Documents.Run(text[runStart..i])
            {
                Foreground = AnsiTextRenderer.DefaultForegroundBrush,
                Background = BackgroundFor(runStart),
            });
            runStart = i;
        }
    }

    private static readonly Dictionary<string, SolidColorBrush> BrushCache = new();

    private static SolidColorBrush BrushFromHex(string hex)
    {
        if (BrushCache.TryGetValue(hex, out var cached)) return cached;
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        BrushCache[hex] = brush;
        return brush;
    }

    // ---------- 异常规则 ----------

    private void EnsureMatcher()
    {
        var rules = AppServices.Settings.General.ReplayRules;
        var fingerprint = string.Join("|", rules.Select(r =>
            $"{r.Pattern}\u0001{r.IsRegex}\u0001{r.Enabled}\u0001{r.Color}"));
        if (fingerprint == _rulesFingerprint && _matcher is not null) return;
        _rulesFingerprint = fingerprint;
        _matcher = ReplayRuleMatcher.Create(rules, (invalid, _) =>
            StatusText.Text = $"无效正则已跳过：{invalid.Pattern}");
    }

    private void OnRulesClick(object sender, RoutedEventArgs e) => ReplayRulesWindow.ShowDialog(this);

    private async void OnRulesChanged()
    {
        // 规则修改后：重建匹配器，重绘正文高亮并后台重扫时间轴标记
        _rulesFingerprint = "";
        RenderLog();
        await DrawViewAsync(force: true);
    }

    // ---------- 时间轴 ----------

    private void SetView(long start, long end)
    {
        _viewStart = start;
        _viewEnd = Math.Max(end, start + 1);
        _ = DrawViewAsync();
    }

    private long PositionTime() =>
        _viewStart + (long)((_viewEnd - _viewStart) * TimelineSlider.Value / 10000);

    private void SetSliderPosition(long time)
    {
        TimelineSlider.ValueChanged -= OnSliderValueChanged;
        var span = _viewEnd - _viewStart;
        TimelineSlider.Value = span <= 0 ? 0 : Math.Clamp((time - _viewStart) * 10000.0 / span, 0, 10000);
        TimelineSlider.ValueChanged += OnSliderValueChanged;
    }

    private void OnSliderValueChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _viewEnd <= _viewStart || _exporting) return;
        SetFollow(false);
        HoverTimeText.Text = ToLocal(PositionTime()).ToString("yyyy-MM-dd HH:mm:ss.fff");
        // 拖动过程只更新悬停时间，停顿后一次加载，避免拖动期间反复全窗扫描
        _sliderDebounce.Stop();
        _sliderDebounce.Start();
    }

    private async void OnQuickRangeClick(object sender, RoutedEventArgs e)
    {
        if (_last <= 0) return;
        if (int.TryParse((string)((Button)sender).Tag, out var minutes))
        {
            var span = minutes * 60_000L;
            SetView(Math.Max(_first, _last - span), _last);
            await JumpToTimeAsync(_last, follow: true);
        }
    }

    private async void OnZoomAllClick(object sender, RoutedEventArgs e)
    {
        if (_first <= 0) return;
        var keep = PositionTime();
        SetView(_first, _last);
        await JumpToTimeAsync(Math.Clamp(keep, _first, _last));
    }

    private async void OnJumpLatestClick(object sender, RoutedEventArgs e)
    {
        if (_last <= 0) return;
        await JumpToTimeAsync(_last, follow: true);
    }

    private void SetFollow(bool follow)
    {
        if (_follow == follow) { FollowCheck.IsChecked = follow; return; }
        _follow = follow;
        FollowCheck.IsChecked = follow;
    }

    private async void OnFollowChanged(object sender, RoutedEventArgs e)
    {
        var follow = FollowCheck.IsChecked == true;
        if (_follow == follow) return;
        _follow = follow;
        if (follow && _last > 0) await JumpToTimeAsync(_last, follow: true);
    }

    private void OnExactTimeGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (ExactTimeBox.Text == "yyyy-MM-dd HH:mm:ss")
        {
            ExactTimeBox.Text = ToLocal(_last > 0 ? _last : 0).ToString("yyyy-MM-dd HH:mm:ss");
            ExactTimeBox.Foreground = BrushFromHex("#DCD7CF");
        }
    }

    private void OnExactTimeLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(ExactTimeBox.Text))
        {
            ExactTimeBox.Text = "yyyy-MM-dd HH:mm:ss";
            ExactTimeBox.Foreground = BrushFromHex("#6C7086");
        }
    }

    private async void OnExactJumpClick(object sender, RoutedEventArgs e) => await JumpExactAsync();

    private async Task JumpExactAsync()
    {
        if (_first <= 0) return;
        if (!DateTime.TryParseExact(ExactTimeBox.Text.Trim(), "yyyy-MM-dd HH:mm:ss",
                CultureInfo.CurrentCulture, DateTimeStyles.None, out var local))
        {
            StatusText.Text = "时间格式应为 yyyy-MM-dd HH:mm:ss";
            return;
        }
        var target = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local))
            .ToUnixTimeMilliseconds();
        SetFollow(false);
        await JumpToTimeAsync(Math.Clamp(target, _first, _last));
    }

    // ---------- 密度 / 缺失 / 异常标记 ----------

    /// <summary>重绘当前视图的密度柱、缺失区间与异常标记（后台扫描，视图变化时取消旧任务）。</summary>
    private async Task DrawViewAsync(bool force = false)
    {
        if (_viewEnd <= _viewStart || DensityCanvas.ActualWidth <= 0) return;
        // 30 秒量化：跟随模式下避免每 2 秒重启同一视图的大范围扫描
        var from = _viewStart / 30_000 * 30_000;
        var to = (_viewEnd + 29_999) / 30_000 * 30_000;
        var hash = HashCode.Combine(from, to, _rulesFingerprint);
        if (!force && hash == _scanViewHash) return;
        _scanViewHash = hash;
        _viewCts?.Cancel();
        var cts = new CancellationTokenSource();
        _viewCts = cts;
        EnsureMatcher();
        try
        {
            var width = (int)Math.Max(50, DensityCanvas.ActualWidth);
            var densityTask = Task.Run(() => ReplayQuery.CountBytes(_mapping, from, to, width / 3, cts.Token), cts.Token);
            var markerTask = Task.Run(() => ScanMarkers(from, to, width / 4, cts.Token), cts.Token);
            var density = await densityTask.ConfigureAwait(true);
            var markers = await markerTask.ConfigureAwait(true);
            if (cts.IsCancellationRequested) return;
            DrawDensityCanvas(density, markers, from, to);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = "时间轴绘制失败：" + ex.Message; }
        finally { if (ReferenceEquals(_viewCts, cts)) _viewCts = null; cts.Dispose(); }
    }

    /// <summary>扫描视图范围内的异常规则命中，按时间桶聚合（每桶记录前 64 处命中时间供点击逐处定位）。</summary>
    private (long Time, string Color, int Count, List<long> Hits)[] ScanMarkers(
        long from, long to, int buckets, CancellationToken ct)
    {
        if (_matcher is null) return [];
        var result = new (long, string, int, List<long>)[buckets];
        var span = to - from;
        foreach (var line in ReplayQuery.Read(_mapping, from, to, ct))
        {
            var bucket = Math.Clamp((int)((line.UtcMs - from) * buckets / Math.Max(1, span)), 0, buckets - 1);
            var rule = _matcher.FirstMatch(line.Text);
            if (rule is null) continue;
            ref var slot = ref result[bucket];
            if (slot.Item3 == 0)
                slot = (line.UtcMs, rule.Color, 1, [line.UtcMs]);
            else
            {
                slot.Item3++;
                if (slot.Item4.Count < 64) slot.Item4.Add(line.UtcMs);
            }
        }
        return result;
    }

    private void DrawDensityCanvas(
        long[] density, (long Time, string Color, int Count, List<long> Hits)[] markers, long from, long to)
    {
        DensityCanvas.Children.Clear();
        double w = DensityCanvas.ActualWidth;
        double h = DensityCanvas.ActualHeight;
        if (w <= 0 || to <= from) return;

        // 缺失区间：红色横带（无输出与断开/停机/记录故障在状态栏与提示中说明）
        foreach (var gap in _gaps)
        {
            if (gap.EndUtcMs <= from || gap.StartUtcMs >= to) continue;
            var x1 = Math.Max(0, (gap.StartUtcMs - from) * w / (to - from));
            var x2 = Math.Min(w, (gap.EndUtcMs - from) * w / (to - from));
            if (x2 - x1 < 1) continue;
            var gapBar = new System.Windows.Shapes.Rectangle
            {
                Width = x2 - x1, Height = 5,
                Fill = BrushFromHex("#94707870"),
                ToolTip = $"缺失区间 {ToLocal(gap.StartUtcMs):HH:mm:ss} ~ {ToLocal(gap.EndUtcMs):HH:mm:ss}\n（串口无输出、断开、停机或记录中断）",
            };
            Canvas.SetLeft(gapBar, x1); Canvas.SetTop(gapBar, 0);
            DensityCanvas.Children.Add(gapBar);
        }

        // 密度柱
        long max = Math.Max(1, density.Max());
        double barW = w / density.Length;
        for (int i = 0; i < density.Length; i++)
        {
            if (density[i] <= 0) continue;
            var bucketSeconds = Math.Max(1, (to - from) / density.Length / 1000);
            var bar = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(1, barW - 1),
                Height = Math.Max(2, (h - 14) * density[i] / max),
                Fill = BrushFromHex("#89B4FA"),
                ToolTip = $"{ToLocal(from + (to - from) * i / density.Length):HH:mm:ss} 起 {bucketSeconds} 秒内 {MappingViewModel.FormatBytes(density[i])}",
            };
            Canvas.SetLeft(bar, i * barW);
            Canvas.SetBottom(bar, 0);
            DensityCanvas.Children.Add(bar);
        }

        // 异常标记（聚合到时间桶，点击在桶内逐处定位）
        double markW = w / Math.Max(1, markers.Length);
        for (int i = 0; i < markers.Length; i++)
        {
            var (firstTime, color, count, hits) = markers[i];
            if (count == 0) continue;
            int bucket = i;
            var tick = new System.Windows.Shapes.Rectangle
            {
                Width = Math.Max(2, markW - 1), Height = 6,
                Fill = BrushFromHex(color),
                ToolTip = $"{count} 处异常命中（点击定位）\n首次 {ToLocal(firstTime):yyyy-MM-dd HH:mm:ss.fff}",
            };
            tick.MouseLeftButtonDown += async (_, _) =>
            {
                var jump = hits.Count > 0 ? hits[0] : firstTime;
                SetFollow(false);
                await JumpToTimeAsync(jump, selectTime: jump);
            };
            Canvas.SetLeft(tick, i * markW);
            Canvas.SetTop(tick, 6);
            DensityCanvas.Children.Add(tick);
        }
    }

    private void OnDensityMouseMove(object sender, MouseEventArgs e)
    {
        if (_viewEnd <= _viewStart || DensityCanvas.ActualWidth <= 0) return;
        var pos = e.GetPosition(DensityCanvas);
        var time = _viewStart + (long)(pos.X / DensityCanvas.ActualWidth * (_viewEnd - _viewStart));
        HoverTimeText.Text = ToLocal(time).ToString("yyyy-MM-dd HH:mm:ss.fff");
    }

    private void OnDensityMouseLeave(object sender, MouseEventArgs e) => HoverTimeText.Text = "";

    private async void OnDensityClick(object sender, MouseButtonEventArgs e)
    {
        if (_viewEnd <= _viewStart || DensityCanvas.ActualWidth <= 0) return;
        var pos = e.GetPosition(DensityCanvas);
        var time = _viewStart + (long)(pos.X / DensityCanvas.ActualWidth * (_viewEnd - _viewStart));
        SetFollow(false);
        await JumpToTimeAsync(time);
    }

    // ---------- 搜索 ----------

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _ = SearchNextAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape) { SearchBox.Clear(); ClearSearch(); }
    }

    private async void OnSearchNextClick(object sender, RoutedEventArgs e) => await SearchNextAsync();
    private async void OnSearchPrevClick(object sender, RoutedEventArgs e) => await SearchPrevAsync();

    private void OnSearchBoxTextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;
        // 输入防抖：停顿 500ms 后再重置匹配序列并重新统计，避免逐键全量扫描
        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private async void OnSearchOptionChanged(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        await RestartSearchAsync();
    }

    private async void OnSearchScopeClick(object sender, RoutedEventArgs e)
    {
        var dialog = new ReplaySearchScopeDialog(_searchScope, _searchRangeStart, _searchRangeEnd) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _searchScope = dialog.Scope;
        _searchRangeStart = dialog.RangeStart;
        _searchRangeEnd = dialog.RangeEnd;
        SearchScopeText.Text = _searchScope switch
        {
            SearchScope.ViewRange => "搜索范围：当前时间轴视图",
            SearchScope.Custom => $"搜索范围：{ToLocal(_searchRangeStart):MM-dd HH:mm:ss} ~ {ToLocal(_searchRangeEnd):MM-dd HH:mm:ss}",
            _ => "搜索范围：全部有效历史",
        };
        await RestartSearchAsync();
    }

    private (long Start, long End) SearchBounds()
    {
        if (_searchScope == SearchScope.ViewRange && _viewEnd > _viewStart) return (_viewStart, _viewEnd);
        if (_searchScope == SearchScope.Custom && _searchRangeEnd > _searchRangeStart)
            return (_searchRangeStart, _searchRangeEnd);
        return (_first, _last);
    }

    private Func<string, bool>? BuildSearchPredicate()
    {
        var keyword = SearchBox.Text;
        if (string.IsNullOrWhiteSpace(keyword)) return null;
        var caseSensitive = SearchCaseCheck.IsChecked == true;
        if (SearchRegexCheck.IsChecked == true)
        {
            try
            {
                var regex = new Regex(keyword,
                    caseSensitive ? RegexOptions.CultureInvariant : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    ReplayRuleMatcher.RegexTimeout);
                return text => { try { return regex.IsMatch(text); } catch (RegexMatchTimeoutException) { return false; } };
            }
            catch (Exception ex) when (ex is ArgumentException or RegexParseException)
            {
                StatusText.Text = "正则表达式无效：" + ex.Message;
                return null;
            }
        }
        return text => text.Contains(keyword, caseSensitive ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
    }

    private void ClearSearch()
    {
        _searchMatches.Clear();
        _searchCurrent = -1;
        _searchTotal = -1;
        _searchPosTime = long.MinValue;
        _searchWrapped = false;
        SearchCountText.Text = "";
        RenderLog();
    }

    /// <summary>关键词或范围变化：重置匹配序列并后台统计范围内命中行数。</summary>
    private async Task RestartSearchAsync()
    {
        _searchCountCts?.Cancel();
        _searchMatches.Clear();
        _searchCurrent = -1;
        _searchTotal = -1;
        _searchPosTime = long.MinValue;
        _searchWrapped = false;
        _searchPredicate = BuildSearchPredicate();
        if (_searchPredicate is null) { SearchCountText.Text = ""; RenderLog(); return; }
        RenderLog();
        var cts = new CancellationTokenSource();
        _searchCountCts = cts;
        SearchCountText.Text = "统计中…";
        try
        {
            var (start, end) = SearchBounds();
            var predicate = _searchPredicate;
            var isHex = _mapping.Config.DataLog.Format == DataLogFormat.Hex;
            var total = await Task.Run(() =>
            {
                int count = 0;
                foreach (var line in ReplayQuery.Read(_mapping, start, end, cts.Token))
                    if (predicate(isHex ? line.Text : AnsiTextRenderer.Strip(line.Text))) count++;
                return count;
            }, cts.Token);
            if (cts.IsCancellationRequested) return;
            _searchTotal = total;
            UpdateSearchCountText();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { StatusText.Text = "搜索统计失败：" + ex.Message; }
        finally { if (ReferenceEquals(_searchCountCts, cts)) _searchCountCts = null; cts.Dispose(); }
    }

    private void UpdateSearchCountText()
    {
        if (_searchTotal < 0) { SearchCountText.Text = "统计中…"; return; }
        if (_searchCurrent >= 0 && _searchCurrent < _searchMatches.Count)
        {
            var line = _searchMatches[_searchCurrent].Line;
            var time = line < _lines.Count ? ToLocal(_lines[line].UtcMs).ToString("HH:mm:ss") : "";
            SearchCountText.Text = $"共 {_searchTotal} 行命中 · 当前 {time}";
        }
        else SearchCountText.Text = $"共 {_searchTotal} 行命中";
    }

    /// <summary>下一处：先在缓冲内找；耗尽则按页向下加载直到命中或到达范围末尾；
    /// 到末尾仍未命中则跳回历史起点环绕一次。</summary>
    private async Task SearchNextAsync()
    {
        if (_lines.Count == 0 || _exporting) return;
        if (_searchPredicate is null)
        {
            _searchPredicate = BuildSearchPredicate();
            if (_searchPredicate is null) return;
        }
        var attempts = 0;
        // 首次“下一处”从当前可视首行开始；后续从上一命中之后继续
        if (_searchPosTime == long.MinValue && _lines.Count > 0)
        {
            var topIdx = (int)Math.Clamp((_logScroll?.VerticalOffset ?? 0) / LineHeightPx, 0, _lines.Count - 1);
            _searchPosTime = _lines[topIdx].UtcMs - 1;
            _searchPosStart = -1;
        }
        while (true)
        {
            RecomputeSearchMatches();
            var idx = _searchMatches.FindIndex(m =>
                _lines[m.Line].UtcMs > _searchPosTime ||
                (_lines[m.Line].UtcMs == _searchPosTime && m.Start > _searchPosStart));
            if (idx >= 0)
            {
                _searchCurrent = idx;
                _searchWrapped = false;
                UpdateSearchCountText();
                await JumpToMatchAsync(_searchMatches[idx].Line);
                return;
            }
            if (!_hasMoreAfter)
            {
                if (_searchWrapped || _first <= 0)
                {
                    StatusText.Text = _searchWrapped ? "已环绕搜索，未找到更多匹配" : "未找到匹配日志";
                    return;
                }
                _searchWrapped = true;   // 环绕：跳到历史起点重新向后搜
                _searchPosTime = long.MinValue;
                _searchPosStart = -1;
                await JumpToTimeAsync(_first);
                continue;
            }
            if (++attempts > MaxSearchPages) { StatusText.Text = "匹配过多，已停止向下搜索"; return; }
            await PageDownAsync();
        }
    }

    private async Task SearchPrevAsync()
    {
        if (_lines.Count == 0 || _exporting) return;
        if (_searchPredicate is null)
        {
            _searchPredicate = BuildSearchPredicate();
            if (_searchPredicate is null) return;
        }
        var attempts = 0;
        // 首次“上一处”从当前可视末行向前；后续从上一命中之前继续
        if (_searchPosTime == long.MinValue && _lines.Count > 0)
        {
            var bottomIdx = (int)Math.Clamp((_logScroll?.VerticalOffset ?? 0) / LineHeightPx + VisibleLineCount() - 1,
                0, _lines.Count - 1);
            _searchPosTime = _lines[bottomIdx].UtcMs + 1;
            _searchPosStart = int.MaxValue;
        }
        while (true)
        {
            RecomputeSearchMatches();
            for (int i = _searchMatches.Count - 1; i >= 0; i--)
            {
                var m = _searchMatches[i];
                var time = _lines[m.Line].UtcMs;
                if (time > _searchPosTime || (time == _searchPosTime && m.Start >= _searchPosStart))
                    continue;
                _searchCurrent = i;
                _searchWrapped = false;
                UpdateSearchCountText();
                await JumpToMatchAsync(m.Line);
                return;
            }
            if (!_hasMoreBefore)
            {
                if (_searchWrapped || _last <= 0)
                {
                    StatusText.Text = _searchWrapped ? "已环绕搜索，未找到更多匹配" : "未找到匹配日志";
                    return;
                }
                _searchWrapped = true;   // 环绕：跳到历史末尾重新向前搜
                _searchPosTime = long.MaxValue;
                _searchPosStart = int.MaxValue;
                await JumpToTimeAsync(_last);
                continue;
            }
            if (++attempts > MaxSearchPages) { StatusText.Text = "匹配过多，已停止向上搜索"; return; }
            await PageUpAsync();
        }
    }

    /// <summary>跳到缓冲内第 target 行：必要时整窗重载，正文居中并高亮当前匹配。</summary>
    private async Task JumpToMatchAsync(int target)
    {
        var line = _lines[target];
        (int Line, int Start, int Length) current = _searchCurrent >= 0 && _searchCurrent < _searchMatches.Count
            ? _searchMatches[_searchCurrent] : (-1, 0, 0);
        _searchPosTime = line.UtcMs;
        _searchPosStart = current.Start;
        SetFollow(false);
        SetSliderPosition(line.UtcMs);   // 时间轴联动
        if (target < VisibleLineCount() / 3 || target > _lines.Count - VisibleLineCount() / 3)
            await JumpToTimeAsync(line.UtcMs, selectTime: line.UtcMs);
        else
        {
            RenderLog();
            _logScroll?.ScrollToVerticalOffset(target * LineHeightPx - _logScroll.ViewportHeight / 2);
        }
        UpdateSearchCountText();
    }

    /// <summary>在缓冲行上重新计算搜索命中区间（渲染用精确区间；按显示文本坐标）。</summary>
    private void RecomputeSearchMatches()
    {
        _searchMatches.Clear();
        if (_searchPredicate is null) return;
        for (int i = 0; i < _lines.Count; i++)
        {
            var text = DisplayText(i);
            if (!_searchPredicate(text)) continue;
            foreach (var (start, length) in MatchSpans(text))
                _searchMatches.Add((i, start, length));
        }
    }

    private IEnumerable<(int Start, int Length)> MatchSpans(string text)
    {
        var keyword = SearchBox.Text;
        if (SearchRegexCheck.IsChecked == true)
        {
            Regex? regex = null;
            try
            {
                regex = new Regex(keyword, SearchCaseCheck.IsChecked == true
                    ? RegexOptions.CultureInvariant
                    : RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                    ReplayRuleMatcher.RegexTimeout);
            }
            catch (Exception) { yield break; }
            foreach (Match m in regex.Matches(text))
                if (m.Length > 0) yield return (m.Index, m.Length);
        }
        else
        {
            var comparison = SearchCaseCheck.IsChecked == true
                ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
            var start = 0;
            while ((start = text.IndexOf(keyword, start, comparison)) >= 0)
            {
                yield return (start, keyword.Length);
                start += keyword.Length;
            }
        }
    }

    private void OnStampChanged(object sender, RoutedEventArgs e) => RenderLog();

    // ---------- 导出 ----------

    private async void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (_first <= 0 || _exporting) return;
        var dialog = new ReplayExportDialog(_first, _last, _lines.Count) { Owner = this };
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
        var buffer = _lines.ToList();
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
}

/// <summary>搜索范围选项。</summary>
public enum SearchScope
{
    AllHistory,
    ViewRange,
    Custom,
}
