using System.Text;
using SerialBridge.Core.Capture;

namespace SerialBridge.App.Services;

/// <summary>一行解析后的显示属性段：文本片段 + 颜色/样式。</summary>
public sealed record AnsiRun(string Text, string? Foreground, string? Background, bool Bold, bool Underline)
{
    /// <summary>前景色带透明度（暗淡效果）。</summary>
    public bool Dim { get; init; }
}

/// <summary>
/// ANSI 转义序列渲染器：把设备输出的原始文本（含 CSI/OSC 序列）解析为
/// 颜色与样式段，使回溯窗口与 xterm.js 实时终端显示一致。
/// 颜色解析覆盖 16 色 / 256 色 / 真彩色，SGR 状态跨行保持（与终端一致）；
/// 非显示类序列（光标移动、清屏等）被剥离，不产生多余字符。
/// </summary>
public static class AnsiTextRenderer
{
    // xterm.js 默认 16 色（终端未覆盖色板）
    private static readonly string[] Standard =
    [
        "#2E3436", "#CC0000", "#4E9A06", "#C4A000", "#3465A4", "#75507B", "#06989A", "#D3D7CF",
    ];

    private static readonly string[] Bright =
    [
        "#555753", "#EF2929", "#8AE234", "#FCE94F", "#729FCF", "#AD7FA8", "#34E2E2", "#EEEEEC",
    ];

    /// <summary>xterm.js 终端前景/背景（index.html theme）。</summary>
    public const string DefaultForeground = "#DCD7CF";

    public static readonly System.Windows.Media.SolidColorBrush DefaultForegroundBrush =
        CreateFrozen(DefaultForeground);

    private static System.Windows.Media.SolidColorBrush CreateFrozen(string hex)
    {
        var brush = new System.Windows.Media.SolidColorBrush(
            (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    /// <summary>把整段缓冲的行渲染为带样式的段；SGR 状态跨行延续。</summary>
    public static List<List<AnsiRun>> Render(IReadOnlyList<ReplayQuery.Line> lines)
    {
        var sequencer = new Sequencer();
        var result = new List<List<AnsiRun>>(lines.Count);
        foreach (var line in lines)
            result.Add(sequencer.ParseLine(line.Text));
        return result;
    }

    /// <summary>剥离 ANSI 序列，返回纯文本（HEX 视图等不需要样式的场景）。</summary>
    public static string Strip(string text)
    {
        var sb = new StringBuilder(text.Length);
        var sequencer = new Sequencer();
        sequencer.ParseLine(text, sb);
        return sb.ToString();
    }

    private sealed class Sequencer
    {
        private string? _fg;
        private string? _bg;
        private bool _bold, _dim, _underline;

        public List<AnsiRun> ParseLine(string text, StringBuilder? plain = null)
        {
            var runs = new List<AnsiRun>();
            var run = new StringBuilder();
            int start = 0, i = 0;
            void Flush()
            {
                if (run.Length == 0) return;
                var segment = run.ToString();
                runs.Add(new AnsiRun(segment, ResolveForeground(), _bg, _bold, _underline) { Dim = _dim });
                plain?.Append(segment);
                run.Clear();
            }

            while (i < text.Length)
            {
                if (text[i] != '\x1b')
                {
                    run.Append(text[i]);
                    i++;
                    continue;
                }
                // 转义序列：解析并更新状态，序列本身不进入显示文本
                i = HandleEscape(text, i);
                if (i < 0) { i = text.Length; break; }
            }
            Flush();
            return runs;
        }

        /// <summary>从 text[start] 的 ESC 开始解析一个序列，返回序列之后的下标；不完整序列返回 -1。</summary>
        private int HandleEscape(string text, int start)
        {
            if (start + 1 >= text.Length) return -1;
            switch (text[start + 1])
            {
                case '[':   // CSI …final
                    int i = start + 2;
                    var body = new StringBuilder();
                    while (i < text.Length && text[i] is >= (char)0x20 and <= (char)0x3F)
                        body.Append(text[i++]);
                    if (i >= text.Length) return -1;              // 序列跨行被截断：丢弃残余
                    var final = text[i];
                    if (final == 'm') ApplySgr(body.ToString());
                    return i + 1;
                case ']':   // OSC …BEL 或 ESC\
                    int j = start + 2;
                    while (j < text.Length)
                    {
                        if (text[j] == '\x07') return j + 1;
                        if (text[j] == '\x1b' && j + 1 < text.Length && text[j + 1] == '\\') return j + 2;
                        j++;
                    }
                    return -1;
                case '(':   // 字符集选择：ESC ( X
                case ')':
                    return start + 3 <= text.Length ? start + 3 : -1;
                default:    // 其余两字节转义（ESC 7、ESC M 等）
                    return start + 2;
            }
        }

        private void ApplySgr(string body)
        {
            if (body.Length == 0) { Reset(); return; }
            var parts = body.Split(';', ':');
            for (int k = 0; k < parts.Length; k++)
            {
                var raw = parts[k];
                if (!int.TryParse(raw, out var p)) { Reset(); continue; }
                switch (p)
                {
                    case 0: Reset(); break;
                    case 1: _bold = true; break;
                    case 2: _dim = true; break;
                    case 4: _underline = true; break;
                    case 22: _bold = false; _dim = false; break;
                    case 24: _underline = false; break;
                    case >= 30 and <= 37: _fg = Pick(p - 30, bright: _bold); break;
                    case 39: _fg = null; break;
                    case 90 or >= 91 and <= 97: _fg = Bright[p - 90]; break;
                    case >= 40 and <= 47: _bg = Pick(p - 40, bright: false); break;
                    case 49: _bg = null; break;
                    case >= 100 and <= 107: _bg = Bright[p - 100]; break;
                    case 38 or 48:
                    {
                        var target = p == 38;
                        // 38;5;n（256 色）或 38;2;r;g;b（真彩色）；冒号子参数同样支持
                        if (k + 1 >= parts.Length) return;
                        var mode = parts[++k];
                        if (mode == "5" && k + 1 < parts.Length && int.TryParse(parts[++k], out var n))
                        {
                            var color = Color256(n);
                            if (target) _fg = color; else _bg = color;
                        }
                        else if (mode == "2" && k + 3 < parts.Length
                            && int.TryParse(parts[++k], out var r) && int.TryParse(parts[++k], out var g)
                            && int.TryParse(parts[++k], out var b))
                        {
                            var color = $"#{Clamp(r):X2}{Clamp(g):X2}{Clamp(b):X2}";
                            if (target) _fg = color; else _bg = color;
                        }
                        else k = parts.Length;   // 未知模式：放弃本序列剩余参数
                        break;
                    }
                }
            }
        }

        private void Reset()
        {
            _fg = null; _bg = null;
            _bold = _dim = _underline = false;
        }

        private string Pick(int index, bool bright)
        {
            // xterm 默认 drawBoldTextInBrightColors：粗体下的标准色提亮
            return bright ? Bright[index] : Standard[index];
        }

        private static int Clamp(int v) => Math.Clamp(v, 0, 255);

        private static string Color256(int n)
        {
            if (n < 0) return Standard[0];
            if (n < 8) return Standard[n];
            if (n < 16) return Bright[n - 8];
            if (n < 232)
            {
                int c = n - 16;
                int[] level = [0, 95, 135, 175, 215, 255];
                return $"#{level[c / 36]:X2}{level[c / 6 % 6]:X2}{level[c % 6]:X2}";
            }
            var gray = Math.Min(255, 8 + 10 * (n - 232));
            return $"#{gray:X2}{gray:X2}{gray:X2}";
        }

        private string? ResolveForeground()
        {
            if (_fg is null) return null;
            return _dim ? Dim0f(_fg) : _fg;
        }

        private static string Dim0f(string color) => color;   // 暗淡在前景解析处按透明度处理（见 AnsiRun.Dim）
    }
}
