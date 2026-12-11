using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SerialBridge.App.Views;

/// <summary>导出范围选项。</summary>
public enum ExportScope
{
    All,
    Range,
    Loaded,
}

/// <summary>搜索/统计时间范围选择对话框（默认全部有效历史）。</summary>
public sealed class ReplaySearchScopeDialog : Window
{
    private readonly ComboBox _scope = new() { Width = 190 };
    private readonly TextBox _start = new() { Width = 150 };
    private readonly TextBox _end = new() { Width = 150 };
    private readonly TextBlock _error = new() { Foreground = Brushes.IndianRed, Margin = new Thickness(0, 6, 0, 0) };

    public SearchScope Scope { get; private set; }
    public long RangeStart { get; private set; }
    public long RangeEnd { get; private set; }

    public ReplaySearchScopeDialog(SearchScope current, long customStart, long customEnd)
    {
        Title = "搜索范围";
        Width = 420;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(22) };
        Content = root;

        root.Children.Add(new TextBlock { Text = "选择搜索与匹配统计的时间范围", Margin = new Thickness(0, 0, 0, 8) });
        _scope.Items.Add("全部有效历史");
        _scope.Items.Add("当前时间轴视图");
        _scope.Items.Add("自定义时间范围");
        _scope.SelectedIndex = current switch
        {
            SearchScope.ViewRange => 1,
            SearchScope.Custom => 2,
            _ => 0,
        };
        _scope.SelectionChanged += (_, _) => UpdateCustomEnabled();
        // 回填上次自定义范围，便于微调
        if (customStart is > 0 and < long.MaxValue && customEnd is > 0 and < long.MaxValue)
        {
            _start.Text = DateTimeOffset.FromUnixTimeMilliseconds(customStart).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss");
            _end.Text = DateTimeOffset.FromUnixTimeMilliseconds(customEnd).ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss");
        }
        root.Children.Add(_scope);

        var startRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 4) };
        startRow.Children.Add(new TextBlock { Text = "开始时间：", VerticalAlignment = VerticalAlignment.Center, MinWidth = 70 });
        startRow.Children.Add(_start);
        var endRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        endRow.Children.Add(new TextBlock { Text = "结束时间：", VerticalAlignment = VerticalAlignment.Center, MinWidth = 70 });
        endRow.Children.Add(_end);
        root.Children.Add(startRow);
        root.Children.Add(endRow);
        root.Children.Add(new TextBlock
        {
            Text = "格式 yyyy-MM-dd HH:mm:ss，精确到秒。",
            FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 4, 0, 0),
        });
        root.Children.Add(_error);
        UpdateCustomEnabled();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var ok = new Button { Content = "确定", Padding = new Thickness(18, 5, 18, 5), IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += (_, _) => Confirm();
        var cancel = new Button { Content = "取消", Padding = new Thickness(18, 5, 18, 5), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
    }

    private void UpdateCustomEnabled()
    {
        var custom = _scope.SelectedIndex == 2;
        _start.IsEnabled = custom;
        _end.IsEnabled = custom;
    }

    private void Confirm()
    {
        Scope = _scope.SelectedIndex switch
        {
            1 => SearchScope.ViewRange,
            2 => SearchScope.Custom,
            _ => SearchScope.AllHistory,
        };
        RangeStart = long.MinValue;
        RangeEnd = long.MaxValue;
        if (Scope == SearchScope.Custom)
        {
            if (!TryParseTime(_start.Text, out var start) || !TryParseTime(_end.Text, out var end))
            {
                _error.Text = "时间格式应为 yyyy-MM-dd HH:mm:ss";
                return;
            }
            RangeStart = ToUtcMs(start);
            RangeEnd = ToUtcMs(end.AddSeconds(1)) - 1;   // 结束时间含当秒
            if (RangeStart >= RangeEnd)
            {
                _error.Text = "开始时间必须早于结束时间";
                return;
            }
        }
        DialogResult = true;
        Close();
    }

    internal static bool TryParseTime(string text, out DateTime value) =>
        DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd HH:mm:ss",
            CultureInfo.CurrentCulture, DateTimeStyles.None, out value);

    internal static long ToUtcMs(DateTime local) =>
        new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();
}

/// <summary>导出选项对话框：范围（全部 / 时间范围 / 当前加载）与时间戳开关（默认包含）。</summary>
public sealed class ReplayExportDialog : Window
{
    private readonly ComboBox _scope = new() { Width = 190 };
    private readonly TextBox _start = new() { Width = 150 };
    private readonly TextBox _end = new() { Width = 150 };
    private readonly CheckBox _stamp = new() { Content = "包含时间戳（完整日期、时分秒及毫秒）", IsChecked = true };
    private readonly TextBlock _hint;
    private readonly TextBlock _error = new() { Foreground = Brushes.IndianRed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly long _first, _last;
    private readonly int _loadedLines;

    private long _rangeStart, _rangeEnd;

    public ReplayExportDialog(long first, long last, int loadedLines)
    {
        _first = first; _last = last; _loadedLines = loadedLines;
        Title = "导出日志";
        Width = 460;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(22) };
        Content = root;

        root.Children.Add(new TextBlock { Text = "选择导出范围", Margin = new Thickness(0, 0, 0, 8) });
        _scope.Items.Add($"全部有效日志（{ToLocal(first):yyyy-MM-dd HH:mm:ss} ~ {ToLocal(last):HH:mm:ss}）");
        _scope.Items.Add($"指定时间范围");
        _scope.Items.Add($"当前窗口已加载日志（{_loadedLines} 行）");
        _scope.SelectedIndex = 0;
        _scope.SelectionChanged += (_, _) => UpdateCustomEnabled();
        root.Children.Add(_scope);

        var startRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 4) };
        startRow.Children.Add(new TextBlock { Text = "开始时间：", VerticalAlignment = VerticalAlignment.Center, MinWidth = 70 });
        startRow.Children.Add(_start);
        var endRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        endRow.Children.Add(new TextBlock { Text = "结束时间：", VerticalAlignment = VerticalAlignment.Center, MinWidth = 70 });
        endRow.Children.Add(_end);
        root.Children.Add(startRow);
        root.Children.Add(endRow);

        root.Children.Add(new TextBlock
        {
            Text = "流式导出，不占用内存；导出文件不受滚动清理影响。",
            FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 4, 0, 0),
        });
        _hint = new TextBlock { FontSize = 11, Foreground = Brushes.Gray, Margin = new Thickness(0, 2, 0, 0) };
        root.Children.Add(_hint);

        _stamp.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(_stamp);
        root.Children.Add(_error);
        UpdateCustomEnabled();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        var ok = new Button { Content = "导出…", Padding = new Thickness(18, 5, 18, 5), IsDefault = true, Margin = new Thickness(0, 0, 6, 0) };
        ok.Click += OnOk;
        var cancel = new Button { Content = "取消", Padding = new Thickness(18, 5, 18, 5), IsCancel = true };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
    }

    private static DateTime ToLocal(long utcMs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime().DateTime;

    private void UpdateCustomEnabled()
    {
        var custom = _scope.SelectedIndex == 1;
        _start.IsEnabled = custom;
        _end.IsEnabled = custom;
        _hint.Text = custom
            ? $"有效范围 {ToLocal(_first):yyyy-MM-dd HH:mm:ss} ~ {ToLocal(_last):yyyy-MM-dd HH:mm:ss}"
            : "";
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        ExportScope scope;
        _rangeStart = _first;
        _rangeEnd = _last;
        switch (_scope.SelectedIndex)
        {
            case 1:
                if (!ReplaySearchScopeDialog.TryParseTime(_start.Text, out var start) ||
                    !ReplaySearchScopeDialog.TryParseTime(_end.Text, out var end))
                {
                    _error.Text = "时间格式应为 yyyy-MM-dd HH:mm:ss";
                    return;
                }
                _rangeStart = ReplaySearchScopeDialog.ToUtcMs(start);
                _rangeEnd = ReplaySearchScopeDialog.ToUtcMs(end.AddSeconds(1)) - 1;
                if (_rangeStart >= _rangeEnd)
                {
                    _error.Text = "开始时间必须早于结束时间";
                    return;
                }
                _rangeStart = Math.Max(_rangeStart, _first);
                _rangeEnd = Math.Min(_rangeEnd, _last);
                scope = ExportScope.Range;
                break;
            case 2:
                scope = ExportScope.Loaded;
                break;
            default:
                scope = ExportScope.All;
                break;
        }
        ScopeResult = scope;
        IncludeStamp = _stamp.IsChecked == true;
        DialogResult = true;
        Close();
    }

    public ExportScope ScopeResult { get; private set; }
    public bool IncludeStamp { get; private set; }
    public long RangeStart => _rangeStart;
    public long RangeEnd => _rangeEnd;
}
