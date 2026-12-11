using System.IO;

namespace SerialBridge.Core.Capture;

/// <summary>Raw replay payloads, sealed before publication in the time index.
/// Call from the capture worker, never from the serial forwarding thread.</summary>
public sealed class ReplaySegmentStore : IDisposable
{
    private const int HeaderSize = 13; // Int64 UTC milliseconds, direction byte, Int32 length
    private const int MaxRecordBytes = 1024 * 1024;
    private readonly object _gate = new();
    private readonly string _directory;
    private readonly ReplaySegmentIndex _index;
    private readonly long _segmentBytes;
    private FileStream? _stream;
    private BinaryWriter? _writer;
    private Guid _id;
    private long _first, _last;
    private bool _disposed;

    public sealed record Record(long UtcMs, byte Direction, byte[] Data);

    public ReplaySegmentStore(string directory, long segmentBytes = 4 * 1024 * 1024, bool recover = true)
    {
        if (segmentBytes < HeaderSize + 1) throw new ArgumentOutOfRangeException(nameof(segmentBytes));
        _directory = Path.Combine(directory, "segments");
        Directory.CreateDirectory(_directory);
        _index = new ReplaySegmentIndex(directory);
        _segmentBytes = segmentBytes;
        if (recover) Recover();
    }

    private string FilePath(Guid id, string extension) =>
        Path.Combine(_directory, id.ToString("N") + extension);

    // A crash between rename and indexing is recoverable. A partially written
    // pending file is truncated to its last complete record.
    private void Recover()
    {
        foreach (var segment in _index.Find(long.MinValue, long.MaxValue))
            if (!File.Exists(FilePath(segment.Id, ".seg"))) _index.Remove(segment.Id);
        foreach (var path in Directory.EnumerateFiles(_directory))
        {
            var ext = Path.GetExtension(path);
            if (ext is not (".pending" or ".seg") ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                continue;
            long first = long.MaxValue, last = long.MinValue, valid = 0;
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            using (var reader = new BinaryReader(stream))
            {
                while (TryRead(reader, out var record))
                {
                    first = Math.Min(first, record!.UtcMs);
                    last = Math.Max(last, record.UtcMs);
                    valid = stream.Position;
                }
                if (stream.Length != valid) stream.SetLength(valid);
            }
            if (valid == 0)
            {
                File.Delete(path);
                _index.Remove(id);
                continue;
            }
            if (ext == ".pending") File.Move(path, FilePath(id, ".seg"));
            _index.Upsert(new ReplaySegmentIndex.Segment(id, first, last, valid));
        }
    }

    private static bool TryRead(BinaryReader reader, out Record? record)
    {
        record = null;
        var stream = reader.BaseStream;
        if (stream.Length - stream.Position < HeaderSize) return false;
        var time = reader.ReadInt64();
        var direction = reader.ReadByte();
        var length = reader.ReadInt32();
        if (length <= 0 || length > MaxRecordBytes || stream.Length - stream.Position < length)
            return false;
        record = new Record(time, direction, reader.ReadBytes(length));
        return true;
    }

    public void Append(long utcMs, byte direction, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            while (!data.IsEmpty)
            {
                int count = Math.Min(data.Length, MaxRecordBytes);
                if (_stream != null && (_stream.Position + HeaderSize + count > _segmentBytes ||
                    utcMs - _first >= 60_000)) Seal();
                if (_stream == null)
                {
                    _id = Guid.NewGuid();
                    _stream = new FileStream(FilePath(_id, ".pending"), FileMode.CreateNew,
                        FileAccess.Write, FileShare.Read);
                    _writer = new BinaryWriter(_stream);
                    _first = _last = utcMs;
                }
                _writer!.Write(utcMs);
                _writer.Write(direction);
                _writer.Write(count);
                _writer.Write(data[..count]);
                _first = Math.Min(_first, utcMs);
                _last = Math.Max(_last, utcMs);
                data = data[count..];
            }
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Seal();
        }
    }

    private void Seal()
    {
        if (_stream == null) return;
        var size = _stream.Position;
        try { _stream.Flush(flushToDisk: true); }
        finally
        {
            _writer?.Dispose();
            _writer = null;
            _stream = null;
        }
        File.Move(FilePath(_id, ".pending"), FilePath(_id, ".seg"));
        _index.Upsert(new ReplaySegmentIndex.Segment(_id, _first, _last, size));
    }

    // Open read handles under the same lock as pruning. Delete sharing keeps
    // the snapshot readable even if the segment expires during enumeration.
    public IEnumerable<Record> Read(long startUtcMs, long endUtcMs, CancellationToken ct = default)
    {
        if (startUtcMs > endUtcMs) throw new ArgumentException("Invalid time range");
        var handles = new List<FileStream>();
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Seal();
                foreach (var segment in _index.Find(startUtcMs, endUtcMs))
                {
                    ct.ThrowIfCancellationRequested();
                    handles.Add(new FileStream(FilePath(segment.Id, ".seg"), FileMode.Open,
                        FileAccess.Read, FileShare.Read | FileShare.Delete));
                }
            }
            foreach (var handle in handles)
            {
                using var reader = new BinaryReader(handle);
                while (TryRead(reader, out var record))
                {
                    ct.ThrowIfCancellationRequested();
                    if (record!.UtcMs >= startUtcMs && record.UtcMs <= endUtcMs)
                        yield return record;
                }
            }
        }
        finally { foreach (var handle in handles) handle.Dispose(); }
    }

    public IReadOnlyList<ReplaySegmentIndex.Segment> GetSegments(long startUtcMs, long endUtcMs)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Seal();
            return _index.Find(startUtcMs, endUtcMs);
        }
    }

    // Whole-segment reclamation; callers must also filter reads at the exact
    // retention cutoff. Physical reclamation can lag by one segment.
    public void Prune(long cutoffUtcMs, long maxBytes)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Seal();
            var segments = _index.Find(long.MinValue, long.MaxValue);
            var total = segments.Sum(s => s.SizeBytes);
            foreach (var segment in segments)
            {
                if (segment.LastUtcMs >= cutoffUtcMs && total <= maxBytes) continue;
                File.Delete(FilePath(segment.Id, ".seg"));
                _index.Remove(segment.Id);
                total -= segment.SizeBytes;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try { Seal(); }
            finally { _disposed = true; }
        }
    }
}
