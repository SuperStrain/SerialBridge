using System.Text.RegularExpressions;
using SerialBridge.Core.Bridge;

namespace SerialBridge.Core.Capture;

/// <summary>全文查找只保存每块累计命中数，常见关键字不会产生数百万个结果对象。</summary>
public sealed partial class ReplaySearch
{
    private const int BlockSize = 512;
    private readonly List<(long Start, long EndCount)> _blocks = [];
    private readonly string _needle;
    private readonly bool _stamp;
    public ReplayLineIndex Index { get; }
    public long Count => _blocks.Count == 0 ? 0 : _blocks[^1].EndCount;
    public sealed record Hit(long Row, int Occurrence);

    private ReplaySearch(ReplayLineIndex index, string needle, bool stamp)
    {
        Index = index;
        _needle = needle;
        _stamp = stamp;
    }

    // 不让设备输出的颜色和 OSC 标题序列分隔可见文本。
    [GeneratedRegex(@"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\x07\x1B]*(?:\x07|\x1B\\)|[ -/]*[@-~])",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex EscapeSequences();

    private int Occurrences(ReplayQuery.Line line)
    {
        var text = ReplayQuery.Format(line, _stamp);
        if (text.Contains('\x1b')) text = EscapeSequences().Replace(text, "");
        int count = 0, start = 0;
        while ((start = text.IndexOf(_needle, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            start += _needle.Length;
        }
        return count;
    }

    public static ReplaySearch Run(MappingRuntime mapping, ReplayLineIndex index, string needle, bool stamp,
        CancellationToken ct, IProgress<int>? progress = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(needle);
        var search = new ReplaySearch(index, needle, stamp);
        long row = 0, hits = 0;
        int reported = 0;
        foreach (var line in ReplayQuery.Read(mapping, long.MinValue, long.MaxValue, ct, snapshot: index.Range.Snapshot))
        {
            hits += search.Occurrences(line);
            row++;
            if (row % BlockSize != 0 && row != index.Count) continue;
            if (hits != search.Count) search._blocks.Add(((row - 1) / BlockSize * BlockSize, hits));
            int percent = (int)(row * 100 / Math.Max(1, index.Count));
            if (percent > reported) progress?.Report(reported = percent);
        }
        if (row != index.Count) throw new IOException("Replay snapshot invalidated");
        return search;
    }

    public Hit Find(MappingRuntime mapping, long ordinal, CancellationToken ct)
    {
        if (ordinal < 0 || ordinal >= Count) throw new ArgumentOutOfRangeException(nameof(ordinal));
        int lo = 0, hi = _blocks.Count - 1;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (_blocks[mid].EndCount <= ordinal) lo = mid + 1;
            else hi = mid;
        }
        long row = _blocks[lo].Start;
        long remaining = ordinal - (lo == 0 ? 0 : _blocks[lo - 1].EndCount);
        foreach (var line in Index.Read(mapping, row, BlockSize, ct))
        {
            var hits = Occurrences(line);
            if (remaining < hits) return new Hit(row, (int)remaining);
            remaining -= hits;
            row++;
        }
        throw new IOException("Replay search result invalidated");
    }
}
