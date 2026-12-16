using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Capture;

/// <summary>一个已发布快照的逻辑行位置。只存稀疏检查点，不复制日志内容。</summary>
public sealed class ReplayLineIndex
{
    private const int Stride = 512;
    internal sealed record Point(long Row, int Segment, long Offset, int Newlines, int CharOffset);
    private sealed record Cache(int Version, DataLogFormat Format, DataLogTextEncoding Encoding,
        long Revision, int SegmentCount, long Bytes, string Signature, long Rows, Point[] Points);

    private readonly Cache _cache;
    public ReplayQuery.Range Range { get; }
    public long Count => _cache.Rows;

    private ReplayLineIndex(ReplayQuery.Range range, Cache cache)
    {
        Range = range;
        _cache = cache;
    }

    public bool Matches(ReplayQuery.Range range, DataLogConfig config) =>
        Range.CaptureGeneration == range.CaptureGeneration && Range.Revision == range.Revision &&
        Range.Bytes == range.Bytes && Range.Latest == range.Latest && Range.Earliest == range.Earliest &&
        _cache.Format == config.Format && _cache.Encoding == config.TextEncoding;

    // 最后一段可能仍在追加。除此之外，顺序、文件标识和长度必须完全一致。
    private static string Signature(IReadOnlyList<ReplaySegmentIndex.Segment> segments, int count)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> key = stackalloc byte[24];
        for (int i = 0; i < count; i++)
        {
            segments[i].Id.TryWriteBytes(key);
            BitConverter.TryWriteBytes(key[16..], i == count - 1 ? 0L : segments[i].SizeBytes);
            hash.AppendData(key);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private static bool CanResume(Cache cache, ReplayQuery.Range range, DataLogConfig config)
    {
        var segments = range.Snapshot!.Segments;
        if (cache.Version != 1 || cache.Format != config.Format || cache.Encoding != config.TextEncoding ||
            cache.Revision != range.Revision || cache.SegmentCount <= 0 || cache.SegmentCount > segments.Count ||
            cache.Bytes > range.Bytes || cache.Rows < 0 || cache.Rows > cache.Bytes ||
            cache.Points is not { Length: > 0 } || cache.Points[0] != new Point(0, 0, 0, 0, 0) ||
            cache.Signature != Signature(segments, cache.SegmentCount)) return false;

        long row = -1;
        foreach (var p in cache.Points)
        {
            if (p is null || p.Row <= row || p.Row > cache.Rows || p.Segment < 0 || p.Segment >= cache.SegmentCount ||
                p.Offset < 0 || p.Offset >= segments[p.Segment].SizeBytes ||
                p.Newlines < 0 || p.CharOffset < p.Newlines || p.CharOffset > 1_048_580) return false;
            row = p.Row;
        }
        return true;
    }

    public static ReplayLineIndex Build(MappingRuntime mapping, ReplayQuery.Range range,
        ReplayLineIndex? previous, CancellationToken ct, bool persist = true)
    {
        ct.ThrowIfCancellationRequested();
        var config = mapping.Config.DataLog.Clone();
        var directory = config.ReplayDirectory(mapping.Config.Id);
        if (range.Snapshot?.Segments is not { Count: > 0 } segments ||
            range.CaptureGeneration != ReplayQuery.StorageIdentity(mapping))
            throw new IOException("Replay snapshot invalidated");

        var cache = previous?._cache;
        if (cache is null && persist)
        {
            try
            {
                if (ReplaySegmentIndex.LinePositions(directory) is byte[] data)
                    cache = JsonSerializer.Deserialize<Cache>(data);
            }
            catch (Exception ex) when (ex is SqliteException or JsonException) { /* 可重建 */ }
        }
        if (cache is not null && !CanResume(cache, range, config)) cache = null;
        if (cache is not null && cache.Bytes == range.Bytes && cache.SegmentCount == segments.Count)
            return new ReplayLineIndex(range, cache);

        // 从最后一个确定的换行边界续读，之前的半行和跨段多字节字符会被重新组合。
        var builder = new Builder(segments, cache?.Points);
        foreach (var _ in ReplayQuery.ReadIndexed(mapping, range, builder.Last, ct, builder)) { }
        ct.ThrowIfCancellationRequested();
        var updated = new Cache(1, config.Format, config.TextEncoding, range.Revision, segments.Count,
            range.Bytes, Signature(segments, segments.Count), builder.Rows, builder.Points.ToArray());
        // 活动分段频繁变化时仅更新内存，每次换段再落盘。
        if (persist && (cache is null || cache.SegmentCount != segments.Count))
        {
            try { ReplaySegmentIndex.LinePositions(directory, JsonSerializer.SerializeToUtf8Bytes(updated)); }
            catch (SqliteException) { /* 独占或只读时仍可使用内存索引 */ }
        }
        return new ReplayLineIndex(range, updated);
    }

    internal sealed class Builder
    {
        private readonly IReadOnlyList<ReplaySegmentIndex.Segment> _segments;
        public List<Point> Points { get; }
        public Point Last => Points[^1];
        public long Rows { get; private set; }

        internal Builder(IReadOnlyList<ReplaySegmentIndex.Segment> segments, Point[]? previous)
        {
            _segments = segments;
            Points = previous is null ? [new Point(0, 0, 0, 0, 0)] : [.. previous];
            Rows = Last.Row;
        }

        private void Mark(ReplaySegmentStore.Record record, int newlines, int charOffset)
        {
            if (Rows - Last.Row < Stride) return;
            int i = Last.Segment;
            while (i < _segments.Count && _segments[i].Id != record.SegmentId) i++;
            if (i == _segments.Count) throw new IOException("Replay snapshot invalidated");
            Points.Add(new Point(Rows, i, record.FileOffset, newlines, charOffset));
        }

        internal void CountHex(ReplaySegmentStore.Record record)
        {
            Mark(record, 0, 0);
            Rows++;
        }
        internal void CountText(ReplaySegmentStore.Record record, bool lf, int newlines, int charOffset)
        {
            Rows++;
            if (lf) Mark(record, newlines, charOffset);
        }
        internal void CountTail() => Rows++;
    }

    private Point Floor(Func<Point, bool> before)
    {
        int low = 0, high = _cache.Points.Length;
        while (high - low > 1)
        {
            int mid = low + (high - low) / 2;
            if (before(_cache.Points[mid])) low = mid;
            else high = mid;
        }
        return _cache.Points[low];
    }

    internal Point BeforeSegment(int segment) => Floor(p => p.Segment < segment);

    public IEnumerable<ReplayQuery.Line> Read(MappingRuntime mapping, long first, int count, CancellationToken ct)
    {
        if (first < 0 || first >= Count || count <= 0) yield break;
        var point = Floor(p => p.Row <= first);
        long row = point.Row;
        foreach (var line in ReplayQuery.ReadIndexed(mapping, Range, point, ct))
        {
            if (row++ < first) continue;
            yield return line;
            if (--count == 0) yield break;
        }
    }

    // 首次构建索引期间仍能通过旧的记录锚点翻页。构建完成后将当前窗口对齐到全局行号。
    public long? Locate(MappingRuntime mapping, string recordId, CancellationToken ct)
    {
        var parts = recordId.Split(':');
        if (parts.Length != 3 || !Guid.TryParse(parts[0], out var id) ||
            !long.TryParse(parts[1], out var offset) || !int.TryParse(parts[2], out var pos)) return null;
        var segments = Range.Snapshot!.Segments;
        int segment = 0;
        while (segment < segments.Count && segments[segment].Id != id) segment++;
        if (segment == segments.Count) return null;
        var point = Floor(p => p.Segment < segment || p.Segment == segment &&
            (p.Offset < offset || p.Offset == offset && p.CharOffset <= pos));
        long row = point.Row;
        foreach (var line in ReplayQuery.ReadIndexed(mapping, Range, point, ct))
        {
            if (line.RecordId == recordId) return row;
            row++;
        }
        return null;
    }
}
