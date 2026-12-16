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
    private readonly Func<IReadOnlyList<string>, CancellationToken, Task<int[]>> _countRendered;
    public ReplayLineIndex Index { get; }
    public long Count => _blocks.Count == 0 ? 0 : _blocks[^1].EndCount;
    public sealed record Hit(long Row, int Occurrence);

    private ReplaySearch(ReplayLineIndex index, string needle, bool stamp,
        Func<IReadOnlyList<string>, CancellationToken, Task<int[]>> countRendered)
    {
        Index = index;
        _needle = needle;
        _stamp = stamp;
        _countRendered = countRendered;
    }

    // 常见颜色序列不改变字符位置。其余控制符交给与回溯窗口相同的终端解析。
    [GeneratedRegex(@"\x1B\[[0-9;:]*m",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking)]
    private static partial Regex Colors();

    private int Occurrences(string text)
    {
        int count = 0, start = 0;
        while ((start = text.IndexOf(_needle, start, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            start += _needle.Length;
        }
        return count;
    }

    // 计数和按序号查找共用同一条路径。只按块传递需要终端处理的行。
    private async Task<int[]> CountBlockAsync(ReplayQuery.Line[] lines, CancellationToken ct)
    {
        var counts = new int[lines.Length];
        List<string> pending = [];
        List<int> positions = [];
        int pendingChars = 0;
        async Task FlushAsync()
        {
            var rendered = await _countRendered(pending, ct).ConfigureAwait(false);
            if (rendered.Length != pending.Count) throw new IOException("Incomplete replay search results");
            for (int i = 0; i < pending.Count; i++) counts[positions[i]] = rendered[i];
            pending.Clear();
            positions.Clear();
            pendingChars = 0;
        }

        for (int i = 0; i < lines.Length; i++)
        {
            var raw = ReplayQuery.FormatForTerminal(lines[i], _stamp);
            var text = raw.Contains('\x1b') ? Colors().Replace(raw, "") : raw;
            if (text.AsSpan().IndexOfAnyInRange('\0', '\x1f') < 0 &&
                text.AsSpan().IndexOfAnyInRange('\x7f', '\x9f') < 0)
                counts[i] = Occurrences(text);
            else
            {
                // 单行可达 16K，限制 WebView 每次序列化的文本量。
                if (pendingChars + raw.Length > 128 * 1024 && pending.Count > 0)
                    await FlushAsync().ConfigureAwait(false);
                positions.Add(i);
                pending.Add(raw);
                pendingChars += raw.Length;
            }
        }
        if (pending.Count > 0) await FlushAsync().ConfigureAwait(false);
        return counts;
    }

    public static async Task<ReplaySearch> RunAsync(MappingRuntime mapping, ReplayLineIndex index,
        string needle, bool stamp, Func<IReadOnlyList<string>, CancellationToken, Task<int[]>> countRendered,
        CancellationToken ct, IProgress<int>? progress = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(needle);
        var search = new ReplaySearch(index, needle, stamp, countRendered);
        long row = 0, hits = 0;
        int reported = 0;
        var lines = ReplayQuery.Read(mapping, long.MinValue, long.MaxValue, ct, snapshot: index.Range.Snapshot);
        foreach (var block in lines.Chunk(BlockSize))
        {
            var counts = await search.CountBlockAsync(block, ct).ConfigureAwait(false);
            hits += counts.Sum();
            if (hits != search.Count) search._blocks.Add((row, hits));
            row += block.Length;
            int percent = (int)(row * 100 / Math.Max(1, index.Count));
            if (percent > reported) progress?.Report(reported = percent);
        }
        if (row != index.Count) throw new IOException("Replay snapshot invalidated");
        return search;
    }

    public async Task<Hit> FindAsync(MappingRuntime mapping, long ordinal, CancellationToken ct)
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
        var block = Index.Read(mapping, row, BlockSize, ct).ToArray();
        foreach (var hits in await CountBlockAsync(block, ct).ConfigureAwait(false))
        {
            if (remaining < hits) return new Hit(row, (int)remaining);
            remaining -= hits;
            row++;
        }
        throw new IOException("Replay search result invalidated");
    }
}
