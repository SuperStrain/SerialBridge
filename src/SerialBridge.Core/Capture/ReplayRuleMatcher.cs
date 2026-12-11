using System.Text.RegularExpressions;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Capture;

/// <summary>
/// 已启用规则的匹配器：构造时编译一次，避免逐行重复解析；
/// 正则带执行时间上限，防止异常表达式阻塞采集与查询。
/// </summary>
public sealed class ReplayRuleMatcher
{
    private sealed record CompiledRule(ReplayRule Source, Regex? Regex)
    {
        public bool Hit(string text) => Regex is not null
            ? Regex.IsMatch(text)
            : text.Contains(Source.Pattern, StringComparison.OrdinalIgnoreCase);

        public void Collect(string text, List<(int Start, int End, ReplayRule Rule)> output)
        {
            if (Regex is not null)
            {
                foreach (Match m in Regex.Matches(text))
                    if (m.Length > 0) output.Add((m.Index, m.Index + m.Length, Source));
            }
            else
            {
                var start = 0;
                while ((start = text.IndexOf(Source.Pattern, start,
                    StringComparison.OrdinalIgnoreCase)) >= 0)
                {
                    output.Add((start, start + Source.Pattern.Length, Source));
                    start += Source.Pattern.Length;
                }
            }
        }
    }

    private readonly List<CompiledRule> _rules = [];
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    private ReplayRuleMatcher() { }

    /// <summary>编译启用的规则；无效正则被跳过并通过 onInvalid 上报，其余规则继续生效。</summary>
    public static ReplayRuleMatcher? Create(IEnumerable<ReplayRule> rules,
        Action<ReplayRule, Exception>? onInvalid = null)
    {
        var matcher = new ReplayRuleMatcher();
        foreach (var rule in rules)
        {
            if (!rule.Enabled || string.IsNullOrEmpty(rule.Pattern)) continue;
            Regex? regex = null;
            if (rule.IsRegex)
            {
                try
                {
                    regex = new Regex(rule.Pattern,
                        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, RegexTimeout);
                }
                catch (Exception ex) when (ex is ArgumentException or RegexParseException)
                {
                    onInvalid?.Invoke(rule, ex);
                    continue;
                }
            }
            matcher._rules.Add(new CompiledRule(rule, regex));
        }
        return matcher._rules.Count > 0 ? matcher : null;
    }

    /// <summary>返回命中的第一条规则；未命中返回 null。</summary>
    public ReplayRule? FirstMatch(string text)
    {
        foreach (var rule in _rules)
        {
            bool hit;
            try { hit = rule.Hit(text); }
            catch (RegexMatchTimeoutException) { hit = false; }
            if (hit) return rule.Source;
        }
        return null;
    }

    /// <summary>计算一行文本的全部高亮区间（可交叉），供正文着色。</summary>
    public IReadOnlyList<(int Start, int End, ReplayRule Rule)> Matches(string text)
    {
        var result = new List<(int, int, ReplayRule)>();
        if (text.Length == 0) return result;
        foreach (var rule in _rules)
        {
            try { rule.Collect(text, result); }
            catch (RegexMatchTimeoutException) { /* 超时放弃本行本规则 */ }
        }
        return result;
    }
}
