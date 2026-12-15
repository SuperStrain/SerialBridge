using System.IO;
using System.Text;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Capture;

/// <summary>Read-only snapshots shared by the UI and history API.</summary>
public static class ReplayQuery
{
    static ReplayQuery() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    /// <summary>Earliest/Latest 为当前存活数据的边界；Evicted 表示已有早期日志
    /// 因容量到达被淘汰（Earliest 之下曾有过数据）。CaptureGeneration 是存储
    /// 身份令牌（规范化后的存储目录路径）：映射启停不改变它，因此不破坏快照
    /// 一致性的启停不会使游标失效；存储路径变化则必然失效。数据级变化由
    /// Revision/Earliest/HasMissingData/Evicted 把关。</summary>
    public sealed record Range(long? Earliest, long? Latest, long Bytes, bool Evicted)
    {
        public bool HasMissingData { get; init; }
        public long Revision { get; init; }
        public ReplaySegmentStore.Snapshot? Snapshot { get; init; }
        public string? CaptureGeneration { get; init; }
        public long DroppedBlocks { get; init; }
        public long DroppedBytes { get; init; }
    }
    public sealed record Line(long UtcMs, string Text)
    {
        public string RecordId { get; init; } = "";
        public bool Complete { get; init; } = true;
    }
    /// <summary>[Start, End) 之间无任何记录的缺失区间（毫秒）。</summary>
    public sealed record Gap(long StartUtcMs, long EndUtcMs);

    // The mapping lifecycle gate covers stopped-store recovery and capture
    // publication. A capture with no published ReplayStore may still be
    // initializing (or stopping); browsing shares its initializer, while
    // HTTP queries only open a read-only view.
    private static ReplaySegmentStore? Open(MappingRuntime mapping, out bool owned, bool readOnly = false)
    {
        lock (mapping.ReplayLifecycleGate)
        {
            var capture = mapping.Capture;
            var active = capture is { WriterCompleted: false }
                ? (readOnly ? capture.ReplayStore : capture.OpenReplayForBrowsing())
                : null;
            owned = active is null;
            if (active is not null) return active;
            var directory = mapping.Config.DataLog.ReplayDirectory(mapping.Config.Id);
            if (readOnly || capture is { WriterCompleted: false })
                return File.Exists(Path.Combine(directory, "index.db"))
                    ? new ReplaySegmentStore(directory, recover: false, readOnly: true) : null;
            return Directory.Exists(directory) ? new ReplaySegmentStore(directory, recover: true) : null;
        }
    }

    /// <summary>停止采集时顺带按容量清理；活动采集由写线程维护。
    /// 初始化中的采集即使尚未发布 ReplayStore，也不得由查询侧恢复或淘汰。</summary>
    private static ReplaySegmentStore? OpenWithPrune(MappingRuntime mapping, out bool owned)
    {
        lock (mapping.ReplayLifecycleGate)
        {
            var store = Open(mapping, out owned);
            if (store is null || !owned || mapping.Capture is { WriterCompleted: false }) return store;
            try
            {
                store.Prune((long)mapping.Config.DataLog.MaxStorageMB * 1024 * 1024);
            }
            catch (Exception) { /* 清理失败不影响查询 */ }
            return store;
        }
    }

    /// <summary>Coordinate explicit reset with capture initialization, shutdown
    /// and pending loss summaries. Stopped mappings have no active writer.</summary>
    public static bool Reset(MappingRuntime mapping)
    {
        lock (mapping.ReplayLifecycleGate)
        {
            if (mapping.Capture is { WriterCompleted: false } capture)
                return capture.ResetReplay();
            var directory = mapping.Config.DataLog.ReplayDirectory(mapping.Config.Id);
            using var store = new ReplaySegmentStore(directory, recover: false);
            return store.Reset();
        }
    }

    /// <summary>存储身份令牌：解析后的存储目录绝对路径（大小写不敏感，
    /// 去尾部分隔符）。与采集服务实例无关——启停映射令牌不变。</summary>
    public static string StorageIdentity(MappingRuntime mapping)
    {
        var dir = Path.GetFullPath(mapping.Config.DataLog.ReplayDirectory(mapping.Config.Id))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return dir.ToUpperInvariant();
    }

    public static Range GetRange(MappingRuntime mapping, bool readOnly = false)
    {
        var generation = mapping.Capture;   // 竞态守卫用：快照前后实例不得被替换
        var identity = StorageIdentity(mapping);
        bool owned;
        var store = readOnly ? Open(mapping, out owned, readOnly: true) : OpenWithPrune(mapping, out owned);
        if (store is null) return new(null, null, 0, false) { CaptureGeneration = identity };
        try
        {
            var snapshot = store.CaptureSnapshot(publishedOnly: readOnly);
            if (readOnly && !ReferenceEquals(generation, mapping.Capture))
                throw new IOException("Mapping capture changed during snapshot");
            var segments = snapshot.Segments;
            return new(segments.Count == 0 ? null : segments.Min(s => s.FirstUtcMs),
                segments.Count == 0 ? null : segments.Max(s => s.LastUtcMs),
                segments.Sum(s => s.SizeBytes), snapshot.Evicted)
            {
                Snapshot = snapshot, CaptureGeneration = identity, HasMissingData = snapshot.Missing, Revision = snapshot.Revision,
                DroppedBlocks = snapshot.DroppedBlocks, DroppedBytes = snapshot.DroppedBytes
            };
        }
        finally { if (owned) store.Dispose(); }
    }

    public static IReadOnlyList<ReplaySegmentIndex.Loss> GetLoss(MappingRuntime mapping)
    {
        var store = Open(mapping, out var owned);
        if (store is null) return [];
        try { return store.GetLoss(); }
        finally { if (owned) store.Dispose(); }
    }

    public static IEnumerable<Line> Read(MappingRuntime mapping, long start, long end,
        CancellationToken ct = default, Action<long, int>? onRawRecord = null, bool strict = false, ReplaySegmentStore.Snapshot? snapshot = null,
        bool startMidLine = false)
    {
        if (end < start) yield break;
        var store = Open(mapping, out var owned, readOnly: strict);
        if (store is null) yield break;
        var config = mapping.Config.DataLog.Clone();
        var encoding = config.TextEncoding == DataLogTextEncoding.Gbk ? Encoding.GetEncoding("GBK") : Encoding.UTF8;
        if (strict)
        {
            try
            {
                foreach (var item in ReadByteAnchored(store, start, end, config.Format, encoding, ct, onRawRecord, snapshot))
                    yield return item;
            }
            finally { if (owned) store.Dispose(); }
            yield break;
        }
        var decoder = encoding.GetDecoder();
        var line = new StringBuilder();
        long time = 0;
        string recordId = "";
        // startMidLine：起点位于一条已知未完成尾行的中间（GUI 向下续读）。
        // 此时该行以换行结束时应视为 Complete=true——行首虽不在本段枚举内，
        // 但内容与宿主已显示的尾行相接，重组后即为完整行。
        bool knownStart = startMidLine;
        bool splitLine = false;
        try
        {
            foreach (var record in store.Read(start, end, ct, strict))
            {
                onRawRecord?.Invoke(record.UtcMs, record.Data.Length);
                if (config.Format == DataLogFormat.Hex)
                {
                    yield return new(record.UtcMs, (record.Direction == 0 ? "OUT " : "IN ") +
                        Convert.ToHexString(record.Data)) { RecordId = $"{record.SegmentId:N}:{record.FileOffset}:0" };
                    continue;
                }
                if (record.Direction != 0) continue;
                var chars = new char[encoding.GetMaxCharCount(record.Data.Length)];
                int count = decoder.GetChars(record.Data, 0, record.Data.Length, chars, 0, false);
                for (int i = 0; i < count; i++)
                {
                    if (line.Length == 0)
                    {
                        time = record.UtcMs;
                        recordId = $"{record.SegmentId:N}:{record.FileOffset}:{i}";
                    }
                    if (chars[i] == '\n' || line.Length >= 16384)
                    {
                        yield return new(time, line.ToString().TrimEnd('\r'))
                        {
                            RecordId = recordId,
                            Complete = chars[i] == '\n' && knownStart && !splitLine
                        };
                        line.Clear();
                        if (chars[i] == '\n')
                        {
                            knownStart = true;
                            splitLine = false;
                            continue;
                        }
                        splitLine = true;
                        time = record.UtcMs;
                        recordId = $"{record.SegmentId:N}:{record.FileOffset}:{i}";
                    }
                    line.Append(chars[i]);
                }
            }
            if (line.Length > 0) yield return new(time, line.ToString()) { RecordId = recordId, Complete = false };
        }
        finally { if (owned) store.Dispose(); }
    }

    private static IEnumerable<Line> ReadByteAnchored(ReplaySegmentStore store, long start, long end,
        DataLogFormat format, Encoding encoding, CancellationToken ct, Action<long, int>? onRawRecord, ReplaySegmentStore.Snapshot? snapshot)
    {
        const int MaxLineBytes = 16384;
        using var line = new MemoryStream(MaxLineBytes + 4);
        var decoder = encoding.GetDecoder();
        // Keep decoder state across size-limited fragments. A multibyte
        // sequence split by the fragment limit is completed in the next one.
        string DecodeFragment(bool flush)
        {
            var chars = new char[encoding.GetMaxCharCount((int)line.Length)];
            int count = decoder.GetChars(line.GetBuffer(), 0, (int)line.Length, chars, 0, flush);
            return new string(chars, 0, count);
        }
        long time = 0;
        string recordId = "";
        bool knownStart = false;
        bool splitLine = false;
        {
            foreach (var record in store.Read(start, end, ct, strict: true, snapshot: snapshot))
            {
                onRawRecord?.Invoke(record.UtcMs, record.Data.Length);
                if (format == DataLogFormat.Hex)
                {
                    yield return new(record.UtcMs, (record.Direction == 0 ? "OUT " : "IN ") +
                        Convert.ToHexString(record.Data)) { RecordId = $"{record.SegmentId:N}:{record.FileOffset}:0" };
                    continue;
                }
                if (record.Direction != 0) continue;
                for (int i = 0; i < record.Data.Length; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    byte value = record.Data[i];
                    if (line.Length == 0)
                    {
                        time = record.UtcMs;
                        recordId = $"{record.SegmentId:N}:{record.FileOffset}:{i}";
                    }
                    if (value == (byte)'\n')
                    {
                        yield return new(time, DecodeFragment(true).TrimEnd('\r'))
                        {
                            RecordId = recordId,
                            Complete = knownStart && !splitLine
                        };
                        line.SetLength(0);
                        knownStart = true;
                        splitLine = false;
                        continue;
                    }
                    if (line.Length >= MaxLineBytes)
                    {
                        // Keep fragments bounded without flushing pending multibyte bytes.
                        yield return new(time, DecodeFragment(false))
                        {
                            RecordId = recordId, Complete = false
                        };
                        line.SetLength(0);
                        splitLine = true;
                        time = record.UtcMs;
                        recordId = $"{record.SegmentId:N}:{record.FileOffset}:{i}";
                    }
                    line.WriteByte(value);
                }
            }
            if (line.Length > 0)
                yield return new(time, DecodeFragment(true))
                { RecordId = recordId, Complete = false };
        }
    }

    /// <summary>存在分段数据覆盖的本地日期（升序去重），供导出对话框的日期下拉使用。</summary>
    public static IReadOnlyList<DateTime> GetDatesWithData(MappingRuntime mapping)
    {
        var range = GetRange(mapping);
        if (range.Earliest is null || range.Latest is null) return [];
        var store = Open(mapping, out var owned);
        if (store is null) return [];
        try
        {
            var days = new SortedSet<DateTime>();
            foreach (var segment in store.GetSegments(range.Earliest.Value, range.Latest.Value))
            {
                var start = DateTimeOffset.FromUnixTimeMilliseconds(segment.FirstUtcMs).LocalDateTime.Date;
                var end = DateTimeOffset.FromUnixTimeMilliseconds(segment.LastUtcMs).LocalDateTime.Date;
                for (var day = start; day <= end; day = day.AddDays(1)) days.Add(day);
            }
            return [.. days];
        }
        finally { if (owned) store.Dispose(); }
    }

    /// <summary>GUI 日志回溯分页结果。
    /// AnchorFound=false 表示分页锚点所在分段已被容量淘汰（调用方应重新定位到
    /// 有效历史范围）；Exhausted=true 表示已到达存储末尾（After）/有效起点（Before）；
    /// PendingTail=true 表示末行是仍在增长的未完成尾行（HEX 记录恒为 false）。</summary>
    public sealed record PagedLines(IReadOnlyList<Line> Lines, bool AnchorFound, bool Exhausted, bool PendingTail);

    /// <summary>从记录位置锚点之后继续读取（不含锚点行本身），供 GUI 向下翻页。
    /// 与逐毫秒时间锚不同，RecordId（分段:偏移:字符位）在同一字节内容下稳定，
    /// 同一毫秒内的多条日志不会互相遮蔽。锚点所在分段被容量淘汰时 AnchorFound=false，
    /// 返回的是从当前有效数据起点起能取到的行——调用方据此重新定位并更新状态提示。
    /// anchorId 为 null 时从有效历史起点读取（首次加载）。</summary>
    public static PagedLines ReadLinesAfter(MappingRuntime mapping, string? anchorId, long anchorMs,
        long end, int count, int anchorTextLength = int.MaxValue, bool anchorIncomplete = false,
        CancellationToken ct = default)
    {
        if (count <= 0) return new PagedLines([], true, true, false);
        var range = GetRange(mapping);
        if (range.Earliest is not long earliest) return new PagedLines([], true, true, false);
        var start = anchorId is null ? earliest : Math.Max(earliest, anchorMs);
        var lines = new List<Line>(count + 1);
        bool seen = anchorId is null;
        bool stale = false;
        bool exhausted = true;
        var en = Read(mapping, start, end, ct, startMidLine: anchorIncomplete).GetEnumerator();
        try
        {
            while (en.MoveNext())
            {
                var line = en.Current;
                if (!seen && !stale)
                {
                    if (line.RecordId == anchorId)
                    {
                        if (anchorIncomplete && line.Text.Length > anchorTextLength)
                        {
                            // 尾行已增长：该行是待原位替换的重组结果（其前的同毫秒行
                            // 均已显示），清掉暂存前缀后从这行开始返回
                            seen = true;
                            lines.Clear();
                        }
                        else
                        {
                            seen = true;                                  // 锚点行原样重现：跳过
                            lines.Clear();
                            continue;
                        }
                    }
                    else if (line.UtcMs > anchorMs) stale = true;         // 锚点已被淘汰：已扫过的行即有效数据
                }
                if (!seen && !stale) { lines.Add(line); continue; }       // 锚点前的行暂存（stale 时它们是有效数据）
                lines.Add(line);
                if (lines.Count > count) { lines.RemoveAt(lines.Count - 1); exhausted = false; break; }
            }
        }
        finally { en.Dispose(); }
        var pendingTail = exhausted && lines.Count > 0 && !lines[^1].Complete;
        return new PagedLines(lines, seen, exhausted, pendingTail);
    }

    /// <summary>读取记录位置锚点之前的最后 count 行（不含锚点行），供 GUI 向上翻页。
    /// 同一毫秒内位于锚点之前的日志一并返回，不会因时间锚被整批跳过。锚点所在分段
    /// 被容量淘汰时 AnchorFound=false，返回从当前有效历史起点起的行——调用方据此把
    /// 窗口头部裁剪到有效起点。扫描窗从锚点前 1 分钟起成倍回扩，避免全库扫描。</summary>
    public static PagedLines ReadLinesBefore(MappingRuntime mapping, string anchorId, long anchorMs,
        int count, CancellationToken ct = default)
    {
        if (count <= 0) return new PagedLines([], true, true, false);
        var range = GetRange(mapping);
        if (range.Earliest is not long earliest) return new PagedLines([], true, true, false);
        long span = 60_000;
        long scanStart = Math.Max(earliest, anchorMs - span);
        while (true)
        {
            var pre = new List<Line>();
            bool seen = false, overshot = false;
            foreach (var line in Read(mapping, scanStart, anchorMs, ct))
            {
                if (line.RecordId == anchorId) { seen = true; break; }
                if (line.UtcMs > anchorMs) { overshot = true; break; }     // 锚点已被淘汰
                pre.Add(line);
            }
            if (seen)
            {
                var from = Math.Max(0, pre.Count - count);
                var page = pre.GetRange(from, pre.Count - from);
                bool atStart = from == 0 && scanStart <= earliest;
                return new PagedLines(page, true, atStart, false);
            }
            if (overshot || scanStart <= earliest)
            {
                // 锚点已被淘汰：重新定位——从有效历史起点返回前 count 行
                var page = new List<Line>(count);
                bool exhausted = true;
                foreach (var line in Read(mapping, earliest, anchorMs, ct))
                {
                    if (page.Count >= count) { exhausted = false; break; }
                    page.Add(line);
                }
                return new PagedLines(page, false, exhausted, false);
            }
            span = Math.Min(anchorMs - earliest, span * 4);
            scanStart = Math.Max(earliest, anchorMs - span);
        }
    }

    /// <summary>读取 anchor 之前（严格小于 anchor 毫秒）的最后 count 行，供窗口向上翻页。</summary>
    /// 查询窗口从 1 分钟起成倍回扩，直到凑满行数或到达有效历史起点。
    public static IReadOnlyList<Line> ReadLastLines(MappingRuntime mapping, long anchor, int count,
        CancellationToken ct = default, Func<Line, bool>? filter = null, bool strict = false, Range? capturedRange = null)
    {
        if (count <= 0 || anchor == long.MinValue) return [];
        var range = capturedRange ?? GetRange(mapping);
        if (range.Earliest is not long earliest || anchor <= earliest) return [];
        long span = 60_000;
        long end = Math.Min(anchor - 1, range.Latest!.Value);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            long start = Math.Max(earliest, end - Math.Min(span, end - earliest));
            if (strict && range.Snapshot is { } snapshot)
            {
                // Jump over empty time spans using the captured index.
                var candidates = snapshot.Segments.Where(x => x.FirstUtcMs <= end).ToArray();
                if (candidates.Length == 0) return [];
                var nearest = candidates.Max(x => Math.Min(end, x.LastUtcMs));
                if (nearest < start) start = Math.Max(earliest, nearest - span);
            }
            var lines = new Queue<Line>(Math.Min(count, 4096));
            foreach (var line in Read(mapping, start, end, ct, strict: strict, snapshot: range.Snapshot))
            {
                if (filter is not null && !filter(line)) continue;
                if (lines.Count == count) lines.Dequeue();
                lines.Enqueue(line);
            }
            if (lines.Count >= count || start == earliest) return lines.ToArray();
            span = Math.Min(end - earliest, Math.Max(end - start, span) > long.MaxValue / 4 ? long.MaxValue : Math.Max(end - start, span) * 4);
        }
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
            var span = end - start;
            store.Scan(start, end - 1, (utc, length) =>
            {
                var bucket = (int)Math.Clamp((utc - start) / (double)span * bucketCount, 0, bucketCount - 1);
                result[bucket] += length;
            }, ct);
            return result;
        }
        finally { if (owned) store.Dispose(); }
    }

    /// <summary>统计有效历史范围内的缺失区间：相邻分段覆盖之间超过阈值的空隙。
    /// 缺失可能来自串口无输出、断开、停机或记录故障，调用方按上下文说明。</summary>
    public static IReadOnlyList<Gap> GetGaps(MappingRuntime mapping, long gapThresholdMs = 60_000, Range? capturedRange = null)
    {
        var range = capturedRange ?? GetRange(mapping);
        if (range.Earliest is null || range.Latest is null) return [];
        var segments = range.Snapshot?.Segments;
        if (segments is null) return [];
        {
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
    }

    public static string Format(Line line, bool timestamp) => timestamp
        ? $"[{DateTimeOffset.FromUnixTimeMilliseconds(line.UtcMs).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}] {line.Text}"
        : line.Text;
}
