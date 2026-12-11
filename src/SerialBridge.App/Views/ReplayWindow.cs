using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using SerialBridge.App.Services;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Capture;

namespace SerialBridge.App.Views;

public sealed class ReplayWindow : Window
{
    private readonly MappingRuntime _mapping;
    private readonly TextBox _log = new() { IsReadOnly = true, AcceptsReturn = true,
        FontFamily = new FontFamily("Consolas"), FontSize = 13,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox _search = new() { Width = 180 };
    private readonly TextBox _keywords = new() { Width = 220 };
    private readonly TextBlock _status = new();
    private readonly Slider _timeline = new() { Minimum = 0, Maximum = 10000 };
    private readonly Canvas _density = new() { Height = 48, Background = Brushes.Transparent };
    private readonly CheckBox _stamp = new() { Content = "显示时间戳", IsChecked = true };
    private long _first, _last, _viewStart, _viewEnd;
    private bool _updating;
    private CancellationTokenSource? _load;
    private readonly System.Windows.Threading.DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private static readonly Dictionary<Guid, ReplayWindow> Windows = new();

    public static void OpenFor(MappingRuntime mapping)
    {
        if (Windows.TryGetValue(mapping.Config.Id, out var existing))
        { existing.Activate(); return; }
        var window = new ReplayWindow(mapping);
        Windows[mapping.Config.Id] = window;
        window.Closed += (_, _) => Windows.Remove(mapping.Config.Id);
        window.Show();
    }

    private ReplayWindow(MappingRuntime mapping)
    {
        _mapping = mapping;
        Title = mapping.Config.Name + " — 日志回溯";
        Width = 1000; Height = 650; MinWidth = 600; MinHeight = 360;
        _keywords.Text = AppServices.Settings.General.ReplayKeywords;
        var root = new DockPanel { Margin = new Thickness(10) };
        Content = root;
        var top = new WrapPanel { Margin = new Thickness(0,0,0,8) };
        DockPanel.SetDock(top, Dock.Top); root.Children.Add(top);
        top.Children.Add(_search);
        top.Children.Add(Button("搜索下一处", async () => await SearchAsync()));
        top.Children.Add(Button("刷新", async () => await RefreshAsync(false)));
        top.Children.Add(Button("最新", async () => await RefreshAsync(true)));
        top.Children.Add(_stamp);
        top.Children.Add(Button("导出", async () => await ExportAsync()));
        top.Children.Add(new TextBlock { Text = "异常关键字（逗号分隔）", VerticalAlignment = VerticalAlignment.Center });
        top.Children.Add(_keywords);
        top.Children.Add(Button("保存规则", async () => {
            AppServices.Settings.General.ReplayKeywords = _keywords.Text;
            AppServices.SaveSettingsSafe(); await RefreshAsync(false);
        }));
        var bottom = new StackPanel();
        DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        var zoom = new WrapPanel();
        foreach (var hours in new[] { 1, 6, 12, 24 })
            zoom.Children.Add(Button(hours + "h", async () => {
                var anchor = Position();
                _viewStart = Math.Max(_first, anchor - hours * 1800000L);
                _viewEnd = Math.Min(_last, _viewStart + hours * 3600000L);
                _viewStart = Math.Max(_first, _viewEnd - hours * 3600000L);
                SetPosition(anchor); await LoadAsync(anchor); await DrawDensityAsync();
            }));
        zoom.Children.Add(Button("全部", async () => { _viewStart = _first; _viewEnd = _last; SetPosition(_first); await LoadAsync(_first); await DrawDensityAsync(); }));
        bottom.Children.Add(zoom);
        bottom.Children.Add(_density); bottom.Children.Add(_timeline); bottom.Children.Add(_status);
        root.Children.Add(_log);
        _timeline.ValueChanged += async (_, _) => { if (!_updating) await LoadAsync(Position()); };
        _stamp.Checked += async (_, _) => await LoadAsync(Position());
        _stamp.Unchecked += async (_, _) => await LoadAsync(Position());
        _density.SizeChanged += async (_, _) => await DrawDensityAsync();
        Loaded += async (_, _) => await RefreshAsync(true);
        Closed += (_, _) => { _timer.Stop(); _load?.Cancel(); };
    }

    private Button Button(string text, Func<Task> action)
    {
        var b = new Button { Content = text, Margin = new Thickness(3), Padding = new Thickness(8,3,8,3) };
        b.Click += async (_, _) => { try { await action(); } catch (Exception ex) { _status.Text = ex.Message; } };
        return b;
    }

    private long Position() => _viewStart + (long)((_viewEnd - _viewStart) * _timeline.Value / 10000);
    private void SetPosition(long time)
    {
        _updating = true;
        _timeline.Value = _viewEnd <= _viewStart ? 0 : Math.Clamp((time - _viewStart) * 10000.0 / (_viewEnd - _viewStart), 0, 10000);
        _updating = false;
    }

    private async Task RefreshAsync(bool latest)
    {
        try
        {
            var r = await Task.Run(() => ReplayQuery.GetRange(_mapping));
            if (r.Earliest is null || r.Latest is null)
            { _log.Clear(); _status.Text = "暂无历史日志"; return; }
            var old = Position();
            _first = _viewStart = r.Earliest.Value; _last = _viewEnd = r.Latest.Value;
            var anchor = latest ? Math.Max(_first, _last - 60000) : Math.Clamp(old, _first, _last);
            SetPosition(anchor);
            await LoadAsync(anchor);
            await DrawDensityAsync();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task LoadAsync(long time)
    {
        _load?.Cancel();
        var source = new CancellationTokenSource();
        _load = source;
        var stamp = _stamp.IsChecked == true;
        var end = _last;
        try
        {
            var lines = await Task.Run(() => ReplayQuery.Read(_mapping, time, end, source.Token)
                .Take(2000).Select(l => ReplayQuery.Format(l, stamp)).ToArray(), source.Token);
            if (!source.IsCancellationRequested)
            {
                _log.Text = string.Join(Environment.NewLine, lines);
                _status.Text = $"{DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime():yyyy-MM-dd HH:mm:ss} | 当前加载 {lines.Length} 行（最多2000行）";
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _status.Text = ex.Message; }
        finally { if (ReferenceEquals(_load, source)) _load = null; source.Dispose(); }
    }

    private async Task SearchAsync()
    {
        var keyword = _search.Text;
        if (string.IsNullOrWhiteSpace(keyword)) return;
        var start = Position(); var end = _last;
        var found = await Task.Run(() => ReplayQuery.Read(_mapping, start, end)
            .FirstOrDefault(l => l.Text.Contains(keyword, StringComparison.OrdinalIgnoreCase)));
        if (found is null) { _status.Text = "未找到匹配日志"; return; }
        SetPosition(found.UtcMs); await LoadAsync(found.UtcMs);
        int i = _log.Text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        if (i >= 0) { _log.Focus(); _log.Select(i, keyword.Length); }
    }

    private async Task DrawDensityAsync()
    {
        var from = _viewStart; var to = _viewEnd;
        if (to <= from || _density.ActualWidth <= 0) return;
        var keys = _keywords.Text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var bins = await Task.Run(() => {
            var counts = new long[100]; var marks = new bool[100];
            foreach (var line in ReplayQuery.Read(_mapping, from, to))
            {
                int i = Math.Clamp((int)((line.UtcMs - from) * 100.0 / (to - from)), 0, 99);
                counts[i] += line.Text.Length;
                if (keys.Any(k => line.Text.Contains(k, StringComparison.OrdinalIgnoreCase))) marks[i] = true;
            }
            return (counts, marks);
        });
        if (from != _viewStart || to != _viewEnd) return;
        _density.Children.Clear();
        double w = _density.ActualWidth / 100, max = Math.Max(1, bins.counts.Max());
        for (int i = 0; i < 100; i++)
        {
            double h = 40 * bins.counts[i] / max;
            var bar = new System.Windows.Shapes.Rectangle { Width = Math.Max(1,w-1), Height = Math.Max(bins.marks[i] ? 5 : 0,h),
                Fill = bins.marks[i] ? Brushes.IndianRed : Brushes.Teal,
                ToolTip = DateTimeOffset.FromUnixTimeMilliseconds(from + (to-from)*i/100).ToLocalTime().ToString() };
            int bucket = i;
            bar.MouseLeftButtonDown += async (_, _) => { var t = from + (to-from)*bucket/100; SetPosition(t); await LoadAsync(t); };
            Canvas.SetLeft(bar, i*w); Canvas.SetBottom(bar, 0); _density.Children.Add(bar);
        }
    }

    private async Task ExportAsync()
    {
        var choice = MessageBox.Show(this, "导出全部有效历史日志，是否包含时间戳？", "导出日志", MessageBoxButton.YesNoCancel);
        if (choice == MessageBoxResult.Cancel) return;
        var dialog = new Microsoft.Win32.SaveFileDialog { Filter = "日志文件|*.log", FileName = _mapping.Config.Name + ".log" };
        if (dialog.ShowDialog(this) != true) return;
        var first = _first; var last = _last;
        await Task.Run(() => {
            using var writer = new StreamWriter(dialog.FileName, false, new UTF8Encoding(false));
            foreach (var line in ReplayQuery.Read(_mapping, first, last))
                writer.WriteLine(ReplayQuery.Format(line, choice == MessageBoxResult.Yes));
        });
        _status.Text = "导出完成";
    }
}
