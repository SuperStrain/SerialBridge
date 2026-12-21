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
            if (mapping.IsRemoving)
            {
                owned = false;
                return null;
            }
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
            if (mapping.IsRemoving) return false;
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
        bool startMidLine = false, bool resumable = false) =>
        ReadCore(mapping, start, end, ct, onRawRecord, strict, snapshot, startMidLine, resumable: resumable);

    internal static IEnumerable<Line> ReadIndexed(MappingRuntime mapping, Range range,
        ReplayLineIndex.Point point, CancellationToken ct, ReplayLineIndex.Builder? builder = null) =>
        ReadCore(mapping, long.MinValue, long.MaxValue, ct, null, false, range.Snapshot,
            point.Row != 0, point, builder);

    private static IEnumerable<Line> ReadCore(MappingRuntime mapping, long start, long end,
        CancellationToken ct, Action<long, int>? onRawRecord, bool strict, ReplaySegmentStore.Snapshot? snapshot,
        bool startMidLine, ReplayLineIndex.Point? point = null, ReplayLineIndex.Builder? builder = null, bool resumable = false)
    {
        if (end < start) yield break;
        // 已捕获的分段清单无需再次恢复存储、发布活动段或查询索引。
        var store = Open(mapping, out var owned, readOnly: strict || snapshot is not null);
        if (store is null && snapshot?.Segments.Count > 0)
            throw new IOException("Replay snapshot invalidated");
        if (store is null) yield break;
        var config = mapping.Config.DataLog.Clone();
        var encoding = config.TextEncoding == DataLogTextEncoding.Gbk ? Encoding.GetEncoding("GBK") : Encoding.UTF8;
        if (strict)
        {
            try
            {
                foreach (var item in ReadByteAnchored(store, start, end, config.Format, encoding, ct, onRawRecord, snapshot, resumable))
                    yield return item;
            }
            finally { if (owned) store.Dispose(); }
            yield break;
        }
        var decoder = encoding.GetDecoder();
        var line = new StringBuilder();
        int length = 0;
        long time = 0;
        string recordId = "";
        // startMidLine：起点位于一条已知未完成尾行的中间（GUI 向下续读）。
        // 此时该行以换行结束时应视为 Complete=true——行首虽不在本段枚举内，
        // 但内容与宿主已显示的尾行相接，重组后即为完整行。
        bool knownStart = startMidLine;
        bool splitLine = false;
        try
        {
            var records = point is null
                ? store.Read(start, end, ct, snapshot: snapshot)
                : store.ReadFrom(snapshot!, point.Segment, point.Offset, ct);
            foreach (var record in records)
            {
                onRawRecord?.Invoke(record.UtcMs, record.Data.Length);
                if (config.Format == DataLogFormat.Hex)
                {
                    if (builder is not null) builder.CountHex(record);
                    else yield return new(record.UtcMs, (record.Direction == 0 ? "OUT " : "IN ") +
                        Convert.ToHexString(record.Data)) { RecordId = $"{record.SegmentId:N}:{record.FileOffset}:0" };
                    continue;
                }
                if (record.Direction != 0) continue;
                // 检查点总在 LF 后。跳过同一记录中已读的字节，仍保留原字符偏移；
                // 段首即使是跨记录的 UTF-8/GBK 续字节也不会改变 RecordId。
                int byteStart = 0, charBase = 0, newlines = 0;
                if (point is not null)
                {
                    charBase = point.CharOffset;
                    newlines = point.Newlines;
                    for (int n = 0; n < newlines; n++)
                    {
                        int lf = Array.IndexOf(record.Data, (byte)'\n', byteStart);
                        if (lf < 0) throw new IOException("Invalid replay line checkpoint");
                        byteStart = lf + 1;
                    }
                    point = null;
                }
                var chars = new char[encoding.GetMaxCharCount(record.Data.Length - byteStart)];
                int count = decoder.GetChars(record.Data, byteStart, record.Data.Length - byteStart, chars, 0, false);
                for (int i = 0; i < count; i++)
                {
                    if ((i & 4095) == 0) ct.ThrowIfCancellationRequested();
                    if (length == 0 && builder is null)
                    {
                        time = record.UtcMs;
                        recordId = $"{record.SegmentId:N}:{record.FileOffset}:{charBase + i}";
                    }
                    if (chars[i] == '\n' || length >= 16384)
                    {
                        bool lf = chars[i] == '\n';
                        if (lf) newlines++;
                        if (builder is not null) builder.CountText(record, lf, newlines, charBase + i + 1);
                        else yield return new(time, line.ToString().TrimEnd('\r'))
                        {
                            RecordId = recordId,
                            Complete = lf && knownStart && !splitLine
                        };
                        line.Clear();
                        length = 0;
                        if (lf)
                        {
                            knownStart = true;
                            splitLine = false;
                            continue;
                        }
                        splitLine = true;
                        if (builder is null)
                        {
                            time = record.UtcMs;
                            recordId = $"{record.SegmentId:N}:{record.FileOffset}:{charBase + i}";
                        }
                    }
                    length++;
                    if (builder is null) line.Append(chars[i]);
                }
            }
            if (length > 0)
            {
                if (builder is not null) builder.CountTail();
                else yield return new(time, line.ToString()) { RecordId = recordId, Complete = false };
            }
        }
        finally { if (owned) store.Dispose(); }
    }

    // 首个候选分段可能从半行开始。只在本段首个命中块之前没有 LF 时往前找，
    // 保证跨段行、超长行分片和多字节字符的起点与全量查询一致。
    private static int AlignedSegment(ReplaySegmentStore store, ReplaySegmentStore.Snapshot snapshot,
        int first, long start, CancellationToken ct, Microsoft.Data.Sqlite.SqliteConnection? revisions)
    {
        for (int i = first; i > 0; i--)
        {
            foreach (var record in store.ReadStrictSegment(snapshot, i, ct, revisions))
            {
                if (record.UtcMs >= start) break;
                if (record.Direction == 0 && record.Data.AsSpan().Contains((byte)'\n')) return i;
            }
        }
        return 0;
    }

    private static IEnumerable<Line> ReadByteAnchored(ReplaySegmentStore store, long start, long end,
        DataLogFormat format, Encoding encoding, CancellationToken ct, Action<long, int>? onRawRecord,
        ReplaySegmentStore.Snapshot? snapshot, bool resumable)
    {
        snapshot ??= store.CaptureSnapshot(publishedOnly: true);
        if (format == DataLogFormat.Hex)
        {
            foreach (var record in store.Read(start, end, ct, strict: true, snapshot: snapshot))
            {
                onRawRecord?.Invoke(record.UtcMs, record.Data.Length);
                yield return new(record.UtcMs, (record.Direction == 0 ? "OUT " : "IN ") +
                    Convert.ToHexString(record.Data)) { RecordId = $"{record.SegmentId:N}:{record.FileOffset}:0" };
            }
            yield break;
        }

        var segments = snapshot.Segments;
        int first = 0;
        while (first < segments.Count && segments[first].LastUtcMs < start) first++;
        if (first == segments.Count || segments[first].FirstUtcMs > end) yield break;
        int last = first;
        while (last + 1 < segments.Count && segments[last + 1].FirstUtcMs <= end) last++;
        // 同次扫描复用连接，每段仍独立读取最新修订号。游标可能长时间空闲，不能占用连接。
        using var revisions = resumable ? null : store.OpenRevisionConnection();
        first = AlignedSegment(store, snapshot, first, start, ct, revisions);

        const int MaxLineBytes = 16384;
        var line = new byte[MaxLineBytes];
        int length = 0;
        var decoder = encoding.GetDecoder();
        var chars = new char[encoding.GetMaxCharCount(MaxLineBytes)];
        bool knownStart = first == 0 && !snapshot.Evicted && !snapshot.Missing;
        bool splitLine = false;
        long time = 0;
        string recordId = "";
        bool InRange(long utcMs) => utcMs >= start && utcMs <= end;

        string Decode(bool flush)
        {
            int count = decoder.GetChars(line, 0, length, chars, 0, flush);
            return new string(chars, 0, count);
        }

        for (int s = first; s < segments.Count; s++)
        {
            // 末段之后只补齐已命中的尾行，不把补读字节计入流量统计。
            if (s > last && (length == 0 || !InRange(time))) yield break;
            foreach (var record in store.ReadStrictSegment(snapshot, s, ct, revisions))
            {
                var data = record.Data;
                if (InRange(record.UtcMs)) onRawRecord?.Invoke(record.UtcMs, data.Length);
                if (record.Direction != 0) continue;
                int i = 0;
                // 区间外的整行不需要解码，也不为它们创建字符串和 ID。
                if (!InRange(record.UtcMs) && (length == 0 || !InRange(time)))
                {
                    int lf = Array.LastIndexOf(data, (byte)'\n');
                    if (lf >= 0)
                    {
                        i = lf + 1;
                        length = 0;
                        knownStart = true;
                        splitLine = false;
                        decoder.Reset();
                    }
                }
                while (i < data.Length)
                {
                    ct.ThrowIfCancellationRequested();
                    if (length == 0)
                    {
                        if (s > last) yield break;
                        time = record.UtcMs;
                        recordId = InRange(time) ? $"{record.SegmentId:N}:{record.FileOffset}:{i}" : "";
                    }
                    int take = Math.Min(data.Length - i, MaxLineBytes - length);
                    int newline = Array.IndexOf(data, (byte)'\n', i, take);
                    if (newline >= 0) take = newline - i;
                    Buffer.BlockCopy(data, i, line, length, take);
                    length += take;
                    i += take;
                    if (i == data.Length) continue;

                    // 达到上限时先看下一个字节。恰好 16 KiB 后接 LF 仍是一条完整行。
                    bool ended = data[i] == (byte)'\n';
                    if (InRange(time))
                    {
                        var text = Decode(ended);
                        yield return new(time, ended ? text.TrimEnd('\r') : text)
                        {
                            RecordId = recordId, Complete = ended && knownStart && !splitLine
                        };
                    }
                    else if (!ended) decoder.GetChars(line, 0, length, chars, 0, false);
                    else decoder.Reset();
                    length = 0;
                    splitLine = !ended;
                    if (ended) { knownStart = true; i++; }
                }
            }
        }
        if (length > 0 && InRange(time))
            yield return new(time, Decode(true)) { RecordId = recordId, Complete = false };
    }

    /// <summary>按回溯窗口的行首时间筛选，包含起止毫秒。不能先按串口接收块截断数据。</summary>
    public static IEnumerable<Line> ReadForExport(MappingRuntime mapping, Range range, long start, long end,
        CancellationToken ct, ReplayLineIndex? index = null)
    {
        ct.ThrowIfCancellationRequested();
        if (range.Snapshot?.Segments is not { Count: > 0 } segments ||
            range.CaptureGeneration != StorageIdentity(mapping))
            throw new IOException("日志存储已变更，请重新导出");

        // 分段按起始时间排列。起点从候选分段之前的完整换行处解码；
        // 即使接收时间在段内回退，也不能在遇到第一条超时记录时就停。
        int first = 0;
        while (first < segments.Count && segments[first].LastUtcMs < start) first++;
        if (first == segments.Count || segments[first].FirstUtcMs > end) yield break;
        long stopAfter = end;
        for (int i = first; i < segments.Count && segments[i].FirstUtcMs <= end; i++)
            stopAfter = Math.Max(stopAfter, segments[i].LastUtcMs);

        var source = first > 0 && index?.Matches(range, mapping.Config.DataLog) == true
            ? ReadIndexed(mapping, range, index.BeforeSegment(first), ct)
            : Read(mapping, long.MinValue, long.MaxValue, ct, snapshot: range.Snapshot);
        foreach (var line in source)
        {
            if (line.UtcMs > stopAfter) yield break;
            if (line.UtcMs >= start && line.UtcMs <= end) yield return line;
        }
    }

    public static IReadOnlyList<DateTime> GetDatesWithData(MappingRuntime mapping) =>
        GetDatesWithData(GetRange(mapping));

    /// <summary>导出对话框的日期、起止时间和实际读取使用同一份分段清单。</summary>
    public static IReadOnlyList<DateTime> GetDatesWithData(Range range)
    {
        if (range.Snapshot is null) return [];
        var days = new SortedSet<DateTime>();
        foreach (var segment in range.Snapshot.Segments)
        {
            var start = DateTimeOffset.FromUnixTimeMilliseconds(segment.FirstUtcMs).LocalDateTime.Date;
            var end = DateTimeOffset.FromUnixTimeMilliseconds(segment.LastUtcMs).LocalDateTime.Date;
            for (var day = start; day <= end; day = day.AddDays(1)) days.Add(day);
        }
        return [.. days];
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
        CancellationToken ct = default, Range? capturedRange = null)
    {
        if (count <= 0) return new PagedLines([], true, true, false);
        var range = capturedRange ?? GetRange(mapping);
        if (range.Earliest is not long earliest) return new PagedLines([], true, true, false);
        var start = anchorId is null ? earliest : Math.Max(earliest, anchorMs);
        var lines = new List<Line>(Math.Min(count, 4096));
        bool seen = anchorId is null;
        foreach (var line in Read(mapping, start, end, ct, snapshot: range.Snapshot, startMidLine: anchorIncomplete))
        {
            if (!seen)
            {
                if (line.UtcMs > anchorMs) break;
                if (line.RecordId != anchorId) continue;
                seen = true;
                if (!anchorIncomplete || line.Text.Length <= anchorTextLength) continue;
            }
            if (lines.Count == count) return new PagedLines(lines, true, false, false);
            lines.Add(line);
        }
        if (!seen)
        {
            // 分段已淘汰，不能把新起点的行直接拼到旧窗口之后。
            return ReadLinesAfter(mapping, null, 0, end, count, ct: ct, capturedRange: range)
                with { AnchorFound = false };
        }
        return new PagedLines(lines, true, true, lines.Count > 0 && !lines[^1].Complete);
    }

    /// <summary>从最后一个分段直接定位末页。Exhausted 表示本页已包含有效起点。</summary>
    public static PagedLines ReadLatestPage(MappingRuntime mapping, int count, Range range,
        CancellationToken ct = default) =>
        ReadBackwardPage(mapping, null, range.Latest ?? 0, count, range, ct);

    /// <summary>读取锚点之前的最后 count 行，不漏掉同一毫秒内的较早记录。</summary>
    public static PagedLines ReadLinesBefore(MappingRuntime mapping, string anchorId, long anchorMs,
        int count, CancellationToken ct = default, Range? capturedRange = null) =>
        ReadBackwardPage(mapping, anchorId, anchorMs, count, capturedRange ?? GetRange(mapping), ct);

    private static PagedLines ReadBackwardPage(MappingRuntime mapping, string? anchorId, long end,
        int count, Range range, CancellationToken ct)
    {
        if (count <= 0 || range.Snapshot?.Segments is not { Count: > 0 } segments)
            return new PagedLines([], true, true, false);

        var last = segments.Count - 1;
        long offset = long.MaxValue;
        if (anchorId is not null)
        {
            var parts = anchorId.Split(':');
            if (parts.Length == 3 && Guid.TryParse(parts[0], out var segmentId) &&
                long.TryParse(parts[1], out offset))
            {
                while (last >= 0 && segments[last].Id != segmentId) last--;
            }
            else last = -1;
        }

        if (last >= 0)
        {
            var start = FindPageStart(mapping, range.Snapshot, last, offset, end, count, ct);
            var page = new Queue<Line>(Math.Min(count, 4096));
            bool seen = anchorId is null, truncated = false;
            foreach (var line in Read(mapping, start, end, ct, snapshot: range.Snapshot))
            {
                if (line.RecordId == anchorId) { seen = true; break; }
                if (page.Count == count)
                {
                    page.Dequeue();
                    truncated = true;
                }
                page.Enqueue(line);
            }
            if (seen)
            {
                var lines = page.ToArray();
                return new PagedLines(lines, true, !truncated,
                    anchorId is null && lines.Length > 0 && !lines[^1].Complete);
            }
        }
        return ReadLinesAfter(mapping, null, 0, range.Latest ?? end, count, ct: ct, capturedRange: range)
            with { AnchorFound = false };
    }

    // 没有持久化行数索引。按分段从后往前统计换行符，凑齐一页后正向解码候选区间一次。
    // UTF-8 和 GBK 的 LF 都是单字节。多取一个行边界，避免截断的段首成为翻页锚点。
    private static long FindPageStart(MappingRuntime mapping, ReplaySegmentStore.Snapshot snapshot,
        int last, long offset, long end, int count, CancellationToken ct)
    {
        var segments = snapshot.Segments;
        if (last == 0) return segments[0].FirstUtcMs;
        var store = Open(mapping, out var owned, readOnly: true)
            ?? throw new IOException("Replay snapshot invalidated");
        try
        {
            bool hex = mapping.Config.DataLog.Format == DataLogFormat.Hex;
            int current = last;
            long remaining = count;
            foreach (var record in store.ReadFromLastSegment(snapshot, last, end, ct))
            {
                while (segments[current].Id != record.SegmentId) current--;
                if (current == 0) break;
                // 锚点所在记录内的行交给正向解码器，反查只计入它之前的完整记录。
                if (current == last && record.FileOffset >= offset) continue;
                if (hex) remaining--;
                else if (record.Direction == 0) remaining -= record.Data.AsSpan().Count((byte)'\n');
                if (remaining < 0) return segments[current].FirstUtcMs;
            }
            return segments[0].FirstUtcMs;
        }
        finally { if (owned) store.Dispose(); }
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
            var lines = new Queue<Line>(Math.Min(count, 4096));
            foreach (var line in Read(mapping, start, end, ct, strict: strict, snapshot: range.Snapshot))
            {
                if (filter is not null && !filter(line)) continue;
                if (lines.Count == count) lines.Dequeue();
                lines.Enqueue(line);
            }
            if (lines.Count >= count || start == earliest) return lines.ToArray();
            span = Math.Min(end - earliest, span > long.MaxValue / 4 ? long.MaxValue : span * 4);
            if (strict && range.Snapshot is { } snapshot)
            {
                // 下一次至少覆盖一个更早的分段，避免在空档内反复读取相同的尾部。
                long previous = earliest;
                foreach (var segment in snapshot.Segments)
                {
                    if (segment.FirstUtcMs >= start) break;
                    previous = Math.Max(previous, Math.Min(start - 1, segment.LastUtcMs));
                }
                span = Math.Max(span, end - previous);
            }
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

    private static string WithTimestamp(long utcMs, string text) =>
        $"[{DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}] {text}";

    public static string Format(Line line, bool timestamp) =>
        timestamp ? WithTimestamp(line.UtcMs, line.Text) : line.Text;

    // 仅回溯终端及其搜索使用。文件导出和 HTTP 返回值不应包含额外的光标指令。
    public static string FormatForTerminal(Line line, bool timestamp)
    {
        if (!timestamp || !line.Text.Contains('\r')) return Format(line, timestamp);

        // 部分设备用 LF CR 换行。按 LF 分行后，下一行开头的 CR 不能覆盖时间戳。
        var text = line.Text.TrimStart('\r');
        if (!text.Contains('\r')) return WithTimestamp(line.UtcMs, text);

        // 行内 CR 仍用于进度等覆写，使用 xterm 的 CHA 定位到正文首列（从 1 开始）。
        var prefix = WithTimestamp(line.UtcMs, "");
        return prefix + text.Replace("\r", $"\x1b[{prefix.Length + 1}G");
    }
}
