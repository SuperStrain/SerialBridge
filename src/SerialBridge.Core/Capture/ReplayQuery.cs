using System.IO;
using System.Text;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Capture;

/// <summary>Read-only snapshots shared by the UI and history API.</summary>
public static class ReplayQuery
{
    static ReplayQuery() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    public sealed record Range(long? Earliest, long? Latest, long Bytes);
    public sealed record Line(long UtcMs, string Text);
    /// <summary>[Start, End) 之间无任何记录的缺失区间（毫秒）。</summary>
    public sealed record Gap(long StartUtcMs, long EndUtcMs);
    public static long Cutoff(MappingRuntime mapping) =>
        DateTimeOffset.UtcNow.AddSeconds(-mapping.Config.DataLog.RetentionSeconds).ToUnixTimeMilliseconds();

    // Owned stores only open for stopped mappings, so running recovery here is
    // race-free: it re-indexes a pending file left by a crash so history stays
    // queryable even before the mapping restarts.
    private static ReplaySegmentStore? Open(MappingRuntime mapping, out bool owned)
    {
        var active = mapping.Capture?.ReplayStore;
        owned = active is null;
        if (active is not null) return active;
        var directory = mapping.Config.DataLog.ReplayDirectory(mapping.Config.Id);
        return Directory.Exists(directory) ? new ReplaySegmentStore(directory, recover: true) : null;
    }

    /// <summary>打开一次只读存储；映射停止（无活动采集）时顺带执行保留策略清理，
    /// 让停用映射的历史同样按时间与容量淘汰。运行中的映射由写线程周期清理。</summary>
    private static ReplaySegmentStore? OpenWithPrune(MappingRuntime mapping, out bool owned)
    {
        var store = Open(mapping, out owned);
        if (store is null) return null;
        if (!owned) return store;
        try
        {
            store.Prune(Cutoff(mapping), (long)mapping.Config.DataLog.MaxStorageMB * 1024 * 1024);
        }
        catch (Exception) { /* 清理失败不影响查询 */ }
        return store;
    }

    public static Range GetRange(MappingRuntime mapping)
    {
        var store = OpenWithPrune(mapping, out var owned);
        if (store is null) return new(null, null, 0);
        try
        {
            var cutoff = Cutoff(mapping);
            var segments = store.GetSegments(cutoff, long.MaxValue);
            if (segments.Count == 0) return new(null, null, 0);
            var first = store.Read(cutoff, segments[0].LastUtcMs).FirstOrDefault();
            return new(first?.UtcMs, segments.Max(s => s.LastUtcMs), segments.Sum(s => s.SizeBytes));
        }
        finally { if (owned) store.Dispose(); }
    }

    public static IEnumerable<Line> Read(MappingRuntime mapping, long start, long end,
        CancellationToken ct = default)
    {
        start = Math.Max(start, Cutoff(mapping));
        if (end < start) yield break;
        var store = Open(mapping, out var owned);
        if (store is null) yield break;
        var config = mapping.Config.DataLog;
        var encoding = config.TextEncoding == DataLogTextEncoding.Gbk ? Encoding.GetEncoding("GBK") : Encoding.UTF8;
        var decoder = encoding.GetDecoder();
        var line = new StringBuilder();
        long time = 0;
        try
        {
            foreach (var record in store.Read(start, end, ct))
            {
                if (config.Format == DataLogFormat.Hex)
                {
                    yield return new(record.UtcMs, (record.Direction == 0 ? "OUT " : "IN ") +
                        Convert.ToHexString(record.Data));
                    continue;
                }
                if (record.Direction != 0) continue;
                var chars = new char[encoding.GetMaxCharCount(record.Data.Length)];
                int count = decoder.GetChars(record.Data, 0, record.Data.Length, chars, 0, false);
                for (int i = 0; i < count; i++)
                {
                    if (line.Length == 0) time = record.UtcMs;
                    if (chars[i] == '\n' || line.Length >= 16384)
                    {
                        yield return new(time, line.ToString().TrimEnd('\r'));
                        line.Clear();
                        if (chars[i] == '\n') continue;
                        time = record.UtcMs;
                    }
                    line.Append(chars[i]);
                }
            }
            if (line.Length > 0) yield return new(time, line.ToString());
        }
        finally { if (owned) store.Dispose(); }
    }

    /// <summary>读取 anchor 之前（严格小于 anchor 毫秒）的最后 count 行，供窗口向上翻页。</summary>
    /// 查询窗口从 1 分钟起成倍回扩，直到凑满行数或到达有效历史起点。
    public static IReadOnlyList<Line> ReadLastLines(MappingRuntime mapping, long anchor, int count,
        CancellationToken ct = default, Func<Line, bool>? filter = null)
    {
        var floor = Cutoff(mapping);
        if (count <= 0 || anchor <= floor) return [];
        long span = 60_000;
        List<Line> lines = [];
        while (true)
        {
            var start = Math.Max(floor, anchor - span);
            IEnumerable<Line> enumerable = Read(mapping, start, anchor - 1, ct);
            if (filter is not null) enumerable = enumerable.Where(filter);
            lines = enumerable.ToList();
            if (lines.Count >= count || start <= floor) break;
            span = span > long.MaxValue / 4 ? long.MaxValue : span * 4;
        }
        return lines.Count <= count ? lines : lines.GetRange(lines.Count - count, count);
    }

    /// <summary>把 [start, end) 的原始字节量按时间均分为 bucketCount 桶统计，
    /// 直接扫原始记录（不建行、不解码），用于时间轴密度可视化。</summary>
    public static long[] CountBytes(MappingRuntime mapping, long start, long end, int bucketCount,
        CancellationToken ct = default)
    {
        var result = new long[Math.Max(1, bucketCount)];
        if (end <= start) return result;
        var store = Open(mapping, out var owned);
        if (store is null) return result;
        try
        {
            var floor = Cutoff(mapping);
            if (end <= floor) return result;
            start = Math.Max(start, floor);
            var span = end - start;
            store.Scan(start, end, (utc, length) =>
            {
                var bucket = Math.Clamp((utc - start) * bucketCount / span, 0, bucketCount - 1);
                result[bucket] += length;
            }, ct);
            return result;
        }
        finally { if (owned) store.Dispose(); }
    }

    /// <summary>统计有效历史范围内的缺失区间：相邻分段覆盖之间超过阈值的空隙。
    /// 缺失可能来自串口无输出、断开、停机或记录故障，调用方按上下文说明。</summary>
    public static IReadOnlyList<Gap> GetGaps(MappingRuntime mapping, long gapThresholdMs = 60_000)
    {
        var range = GetRange(mapping);
        if (range.Earliest is null || range.Latest is null) return [];
        var store = Open(mapping, out var owned);
        if (store is null) return [];
        try
        {
            var segments = store.GetSegments(range.Earliest.Value, range.Latest.Value);
            var gaps = new List<Gap>();
            long covered = range.Earliest.Value;
            foreach (var segment in segments)
            {
                if (segment.FirstUtcMs - covered >= gapThresholdMs)
                    gaps.Add(new Gap(covered, segment.FirstUtcMs));
                covered = Math.Max(covered, segment.LastUtcMs);
            }
            if (range.Latest.Value - covered >= gapThresholdMs)
                gaps.Add(new Gap(covered, range.Latest.Value));
            return gaps;
        }
        finally { if (owned) store.Dispose(); }
    }

    public static string Format(Line line, bool timestamp) => timestamp
        ? $"[{DateTimeOffset.FromUnixTimeMilliseconds(line.UtcMs).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}] {line.Text}"
        : line.Text;
}
