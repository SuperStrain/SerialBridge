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

/// <summary>导出选项对话框：范围（全部 / 时间范围 / 当前加载）与时间戳开关（默认包含）。
/// 时间范围通过下拉选择日期与时分秒，不使用文本输入；仅“指定时间范围”下显示时间控件。</summary>
public sealed class ReplayExportDialog : Window
{
    private readonly ComboBox _scope = new() { HorizontalAlignment = HorizontalAlignment.Stretch };
    private readonly ComboBox _startDate = new() { Width = 128 };
    private readonly ComboBox _startHour = new() { Width = 66 };
    private readonly ComboBox _startMinute = new() { Width = 66 };
    private readonly ComboBox _startSecond = new() { Width = 66 };
    private readonly ComboBox _endDate = new() { Width = 128 };
    private readonly ComboBox _endHour = new() { Width = 66 };
    private readonly ComboBox _endMinute = new() { Width = 66 };
    private readonly ComboBox _endSecond = new() { Width = 66 };
    private readonly CheckBox _stamp = new() { Content = "包含时间戳（完整日期、时分秒及毫秒）", IsChecked = true };
    private readonly StackPanel _startRow, _endRow;
    private readonly TextBlock _hint;
    private readonly TextBlock _error = new() { Foreground = Brushes.IndianRed, Margin = new Thickness(0, 6, 0, 0) };
    private readonly long _first, _last;
    private readonly int _loadedLines;

    private long _rangeStart, _rangeEnd;

    public ReplayExportDialog(long first, long last, int loadedLines, IReadOnlyList<DateTime> datesWithLog,
        bool hasMissingData, bool evicted)
    {
        _first = first; _last = last; _loadedLines = loadedLines;
        Title = "导出日志";
        Width = 560;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        var root = new StackPanel { Margin = new Thickness(22) };
        Content = root;

        root.Children.Add(new TextBlock { Text = "选择导出范围", Margin = new Thickness(0, 0, 0, 8) });
        _scope.Items.Add($"全部有效日志（{ToLocal(first):yyyy-MM-dd HH:mm:ss} ~ {ToLocal(last):yyyy-MM-dd HH:mm:ss}）");
        _scope.Items.Add("指定时间范围");
        _scope.Items.Add($"当前窗口已加载日志（{_loadedLines} 行）");
        _scope.SelectedIndex = 0;
        _scope.SelectionChanged += (_, _) => UpdateCustomEnabled();
        root.Children.Add(_scope);

        // 时间控件仅在“指定时间范围”下显示；日期与时分秒均为下拉选择
        _startRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 4) };
        _startRow.Children.Add(new TextBlock { Text = "开始时间：", VerticalAlignment = VerticalAlignment.Center, MinWidth = 66 });
        _startRow.Children.Add(_startDate);
        _startRow.Children.Add(_startHour);
        _startRow.Children.Add(_startMinute);
        _startRow.Children.Add(_startSecond);
        _endRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        _endRow.Children.Add(new TextBlock { Text = "结束时间：", VerticalAlignment = VerticalAlignment.Center, MinWidth = 66 });
        _endRow.Children.Add(_endDate);
        _endRow.Children.Add(_endHour);
        _endRow.Children.Add(_endMinute);
        _endRow.Children.Add(_endSecond);
        root.Children.Add(_startRow);
        root.Children.Add(_endRow);

        _hint = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0) };
        root.Children.Add(_hint);
        if (hasMissingData || evicted)
        {
            root.Children.Add(new TextBlock
            {
                Text = (evicted ? "部分早期日志已按容量上限淘汰。" : "") +
                       (hasMissingData ? "历史记录中存在已知缺失，导出仅包含可读取的内容。" : ""),
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
                Foreground = Brushes.DarkOrange
            });
        }

        _stamp.Margin = new Thickness(0, 10, 0, 0);
        root.Children.Add(_stamp);
        root.Children.Add(_error);
        FillTimeSelectors(datesWithLog);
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

    /// <summary>填充日期/时/分/秒下拉：日期仅列出有日志的日子（无数据时退化为
    /// 首末日期间的自然日）；时分秒默认定位到数据的首末时刻。</summary>
    private void FillTimeSelectors(IReadOnlyList<DateTime> datesWithLog)
    {
        var dates = datesWithLog.Count > 0
            ? datesWithLog
            : EnumerateDays(ToLocal(_first).Date, ToLocal(_last).Date).ToList();
        foreach (var day in dates)
        {
            var item = day.ToString("yyyy-MM-dd");
            _startDate.Items.Add(item);
            _endDate.Items.Add(item);
        }
        for (var h = 0; h < 24; h++) { var item = $"{h:00}时"; _startHour.Items.Add(item); _endHour.Items.Add(item); }
        for (var m = 0; m < 60; m++) { var item = $"{m:00}分"; _startMinute.Items.Add(item); _endMinute.Items.Add(item); }
        for (var s = 0; s < 60; s++) { var item = $"{s:00}秒"; _startSecond.Items.Add(item); _endSecond.Items.Add(item); }

        var firstLocal = ToLocal(_first);
        var lastLocal = ToLocal(_last);
        SelectNearest(_startDate, firstLocal.Date);
        SelectTime(_startHour, _startMinute, _startSecond, firstLocal);
        SelectNearest(_endDate, lastLocal.Date);
        SelectTime(_endHour, _endMinute, _endSecond, lastLocal);
    }

    private static IEnumerable<DateTime> EnumerateDays(DateTime start, DateTime end)
    {
        for (var day = start; day <= end && day <= start.AddDays(800); day = day.AddDays(1))
            yield return day;
    }

    /// <summary>选中与目标日期最近的项（数据只在部分日期存在时自动贴近边界）。</summary>
    private static void SelectNearest(ComboBox combo, DateTime day)
    {
        var best = -1;
        var bestDelta = long.MaxValue;
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is not string text || !DateTime.TryParseExact(text, "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var value)) continue;
            var delta = Math.Abs(value.Ticks - day.Ticks);
            if (delta < bestDelta) { bestDelta = delta; best = i; }
        }
        if (best >= 0) combo.SelectedIndex = best;
    }

    private static void SelectTime(ComboBox hour, ComboBox minute, ComboBox second, DateTime time)
    {
        hour.SelectedIndex = Math.Clamp(time.Hour, 0, 23);
        minute.SelectedIndex = Math.Clamp(time.Minute, 0, 59);
        second.SelectedIndex = Math.Clamp(time.Second, 0, 59);
    }

    private static bool TryCompose(ComboBox date, ComboBox hour, ComboBox minute, ComboBox second, out DateTime value)
    {
        value = default;
        if (date.SelectedItem is not string day || hour.SelectedItem is not string h ||
            minute.SelectedItem is not string m || second.SelectedItem is not string s) return false;
        return DateTime.TryParseExact($"{day} {h}{m}{s}", "yyyy-MM-dd HH时mm分ss秒",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out value);
    }

    private void UpdateCustomEnabled()
    {
        var custom = _scope.SelectedIndex == 1;
        var vis = custom ? Visibility.Visible : Visibility.Collapsed;
        _startRow.Visibility = vis;
        _endRow.Visibility = vis;
        _hint.Text = _scope.SelectedIndex switch
        {
            1 => $"有效范围 {ToLocal(_first):yyyy-MM-dd HH:mm:ss} ~ {ToLocal(_last):yyyy-MM-dd HH:mm:ss}\n" +
                 "按行首时间导出整行，包含开始和结束的整秒。",
            2 => "导出打开此对话框时窗口已加载的所有行，包括滚动区域中未显示的行。",
            _ => "导出打开此对话框时已保存的全部有效日志，不受窗口加载行数限制。"
        };
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        ExportScope scope;
        _rangeStart = _first;
        _rangeEnd = _last;
        switch (_scope.SelectedIndex)
        {
            case 1:
                if (!TryCompose(_startDate, _startHour, _startMinute, _startSecond, out var start) ||
                    !TryCompose(_endDate, _endHour, _endMinute, _endSecond, out var end))
                {
                    _error.Text = "请选择开始与结束时间";
                    return;
                }
                _rangeStart = LocalToUtcMs(start);
                _rangeEnd = LocalToUtcMs(end) + 999;
                if (_rangeStart > _rangeEnd)
                {
                    _error.Text = "开始时间不能晚于结束时间";
                    return;
                }
                _rangeStart = Math.Max(_rangeStart, _first);
                _rangeEnd = Math.Min(_rangeEnd, _last);
                if (_rangeStart > _rangeEnd)
                {
                    _error.Text = "所选时间不在有效日志范围内";
                    return;
                }
                scope = ExportScope.Range;
                break;
            case 2:
                if (_loadedLines == 0)
                {
                    _error.Text = "当前窗口尚未加载日志";
                    return;
                }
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

    private static long LocalToUtcMs(DateTime local) =>
        new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();
}
