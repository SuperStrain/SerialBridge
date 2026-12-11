using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using SerialBridge.App.Services;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Models;

namespace SerialBridge.App.Views;

/// <summary>
/// 异常关键字规则管理对话框：新增、编辑、删除、启用/禁用、颜色设置，
/// 支持普通字符串与正则匹配，全局共用，保存后通知所有回溯窗口重扫。
/// </summary>
public sealed class ReplayRulesWindow : Window
{
    /// <summary>规则集保存成功后触发（回溯窗口重绘高亮并重扫时间轴标记）。</summary>
    public static event Action? RulesChanged;

    /// <summary>预置高亮颜色（终端色板，与正文深色背景协调）。</summary>
    private static readonly string[] Palette = ["#F38BA8", "#FAB387", "#F9E2AF", "#F5C2E7", "#89B4FA", "#94E2D5", "#A6E3A1"];

    private readonly ListBox _list = new() { MinHeight = 190, MinWidth = 340 };
    private readonly TextBox _pattern = new() { MinWidth = 230 };
    private readonly ComboBox _type = new() { Width = 130 };
    private readonly ComboBox _color = new() { Width = 130 };
    private readonly CheckBox _enabled = new() { Content = "启用", VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _error = new()
    {
        Foreground = Brushes.IndianRed,
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 0),
    };
    private readonly List<ReplayRule> _rules;

    private int _selectedIndex = -1;
    private bool _updating;

    private ReplayRulesWindow(Window owner)
    {
        Title = "异常关键字规则";
        Width = 680;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        Owner = owner;
        // 编辑副本，保存时才写回设置
        _rules = AppServices.Settings.General.ReplayRules.Select(r => r.Clone()).ToList();

        _type.Items.Add("普通字符串");
        _type.Items.Add("正则表达式");
        for (int i = 0; i < Palette.Length; i++) _color.Items.Add(BuildColorItem(Palette[i]));

        var root = new StackPanel { Margin = new Thickness(22) };
        Content = root;

        root.Children.Add(new TextBlock
        {
            Text = "命中的日志行会在正文高亮并在时间轴上生成标记；修改规则保存后会自动重扫有效历史。匹配默认忽略大小写，正则表达式限制执行时间，避免阻塞采集。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            Margin = new Thickness(0, 0, 0, 10),
        });
        root.Children.Add(new GroupBox { Header = "规则列表", Content = _list });
        root.Children.Add(BuildEditor());
        root.Children.Add(_error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var add = new Button { Content = "新增", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0) };
        add.Click += (_, _) => BeginAdd();
        var delete = new Button { Content = "删除", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0) };
        delete.Click += (_, _) => DeleteSelected();
        var save = new Button { Content = "保存并应用", Padding = new Thickness(14, 5, 14, 5), Margin = new Thickness(0, 0, 6, 0), IsDefault = true };
        save.Click += (_, _) => Save();
        var close = new Button { Content = "关闭", Padding = new Thickness(14, 5, 14, 5), IsCancel = true };
        buttons.Children.Add(add);
        buttons.Children.Add(delete);
        buttons.Children.Add(save);
        buttons.Children.Add(close);
        root.Children.Add(buttons);

        _list.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            _selectedIndex = _list.SelectedIndex;
            LoadEditor();
        };
        _pattern.TextChanged += (_, _) => { if (!_updating) ApplyEditor(); };
        _type.SelectionChanged += (_, _) => { if (!_updating) ApplyEditor(); };
        _color.SelectionChanged += (_, _) => { if (!_updating) ApplyEditor(); };
        _enabled.Checked += (_, _) => { if (!_updating) ApplyEditor(); };
        _enabled.Unchecked += (_, _) => { if (!_updating) ApplyEditor(); };

        ReloadList(select: _rules.Count - 1);
    }

    public static void ShowDialog(Window owner) => new ReplayRulesWindow(owner).ShowDialog();

    private UIElement BuildColorItem(string hex) => new StackPanel { Orientation = Orientation.Horizontal }.Also(p =>
    {
        p.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Width = 14, Height = 14, RadiusX = 3, RadiusY = 3,
            Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex)),
            Margin = new Thickness(0, 0, 6, 0),
        });
        p.Children.Add(new TextBlock { Text = hex });
    });

    private UIElement BuildEditor()
    {
        var editor = new GroupBox { Header = "规则内容", Margin = new Thickness(0, 10, 0, 0) };
        var grid = new Grid { Margin = new Thickness(10, 8, 4, 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var rows = new RowDefinition[4];
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i] = new RowDefinition { Height = GridLength.Auto };
            grid.RowDefinitions.Add(rows[i]);
        }

        AddCell(grid, BuildLabel("匹配内容"), 0);
        AddCell(grid, _pattern, 0);
        AddCell(grid, BuildLabel("匹配方式"), 1);
        AddCell(grid, _type, 1);
        AddCell(grid, BuildLabel("高亮颜色"), 2);
        AddCell(grid, _color, 2);
        AddCell(grid, new System.Windows.Controls.StackPanel(), 3);
        AddCell(grid, _enabled, 3);
        editor.Content = grid;
        return editor;
    }

    private static void AddCell(Grid grid, UIElement element, int row)
    {
        Grid.SetRow(element, row);
        Grid.SetColumn(element, 1);
        grid.Children.Add(element);
    }

    private static TextBlock BuildLabel(string text) => new()
    {
        Text = text,
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 2, 14, 2),
    };

    private void ReloadList(int select = -1)
    {
        _updating = true;
        _list.Items.Clear();
        foreach (var rule in _rules)
        {
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(new System.Windows.Shapes.Rectangle
            {
                Width = 12, Height = 12, RadiusX = 2, RadiusY = 2,
                Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(rule.Color)),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0),
            });
            panel.Children.Add(new TextBlock
            {
                Text = (rule.Enabled ? "" : "[已禁用] ") + rule.Pattern + (rule.IsRegex ? "（正则）" : ""),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = rule.Enabled ? Brushes.Black : Brushes.Gray,
            });
            _list.Items.Add(panel);
        }
        _selectedIndex = Math.Clamp(select, -1, _rules.Count - 1);
        _list.SelectedIndex = _selectedIndex;
        _updating = false;
        LoadEditor();
    }

    private void LoadEditor()
    {
        _updating = true;
        if (_selectedIndex >= 0 && _selectedIndex < _rules.Count)
        {
            var rule = _rules[_selectedIndex];
            _pattern.Text = rule.Pattern;
            _type.SelectedIndex = rule.IsRegex ? 1 : 0;
            var colorIndex = Array.FindIndex(Palette, p => string.Equals(p, rule.Color, StringComparison.OrdinalIgnoreCase));
            _color.SelectedIndex = colorIndex >= 0 ? colorIndex : 0;
            _enabled.IsChecked = rule.Enabled;
        }
        _updating = false;
    }

    private void BeginAdd()
    {
        _rules.Add(new ReplayRule { Pattern = "", Enabled = true, Color = Palette[0] });
        ReloadList(select: _rules.Count - 1);
        _pattern.Focus();
    }

    private void DeleteSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rules.Count) return;
        _rules.RemoveAt(_selectedIndex);
        ReloadList(select: Math.Min(_selectedIndex, _rules.Count - 1));
    }

    private void ApplyEditor()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rules.Count) return;
        var rule = _rules[_selectedIndex];
        rule.Pattern = _pattern.Text.Trim();
        rule.IsRegex = _type.SelectedIndex == 1;
        rule.Enabled = _enabled.IsChecked == true;
        if (_color.SelectedIndex is >= 0 and var ci) rule.Color = Palette[Math.Min(ci, Palette.Length - 1)];
        ValidateRegex(rule);
        // 仅刷新当前项文本与颜色，不整表重建，避免打断输入焦点
        if (_list.SelectedItem is StackPanel panel && panel.Children.Count >= 2)
        {
            if (panel.Children[0] is System.Windows.Shapes.Rectangle swatch)
                swatch.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(rule.Color));
            if (panel.Children[1] is TextBlock text)
            {
                text.Text = (rule.Enabled ? "" : "[已禁用] ") + rule.Pattern + (rule.IsRegex ? "（正则）" : "");
                text.Foreground = rule.Enabled ? Brushes.Black : Brushes.Gray;
            }
        }
    }

    private void ValidateRegex(ReplayRule rule)
    {
        if (!rule.IsRegex || rule.Pattern.Length == 0)
        {
            _error.Text = "";
            return;
        }
        try
        {
            _ = new System.Text.RegularExpressions.Regex(rule.Pattern,
                System.Text.RegularExpressions.RegexOptions.IgnoreCase, ReplayRuleMatcher.RegexTimeout);
            _error.Text = "";
        }
        catch (Exception ex)
        {
            _error.Text = "正则表达式无效：" + ex.Message;
        }
    }

    private void Save()
    {
        var valid = _rules.Where(r => !string.IsNullOrWhiteSpace(r.Pattern)).ToList();
        if (valid.Count == 0)
        {
            _error.Text = "至少需要一条非空规则；如需停用请禁用规则而不是清空全部";
            return;
        }
        AppServices.Settings.General.ReplayRules = valid.Select(r => r.Clone()).ToList();
        AppServices.SaveSettingsSafe();
        RulesChanged?.Invoke();
        Close();
    }
}

file static class Extensions
{
    public static T Also<T>(this T obj, Action<T> action)
    {
        action(obj);
        return obj;
    }
}
