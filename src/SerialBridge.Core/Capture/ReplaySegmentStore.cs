using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SerialBridge.Core.Logging;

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
    // A failed append/flush must never be followed by another append to the same tail.
    private Guid? _faultedSegment;
    private long? _faultedRecordStart;

    public sealed record Record(long UtcMs, byte Direction, byte[] Data)
    {
        public Guid SegmentId { get; init; }
        public long FileOffset { get; init; }
    }

    public ReplaySegmentStore(string directory, long segmentBytes = 4 * 1024 * 1024, bool recover = true, bool readOnly = false)
    {
        if (segmentBytes < HeaderSize + 1) throw new ArgumentOutOfRangeException(nameof(segmentBytes));
        _directory = Path.Combine(directory, "segments");
        if (!readOnly) Directory.CreateDirectory(_directory);
        _index = new ReplaySegmentIndex(directory, readOnly);
        _segmentBytes = segmentBytes;
        if (recover && !readOnly) Recover();
        if (!readOnly) HasEvicted = _index.HasEvicted;
    }

    private string FilePath(Guid id, string extension) =>
        Path.Combine(_directory, id.ToString("N") + extension);

    // A crash between rename and indexing is recoverable. A partially written
    // pending file is truncated to its last complete record. Sealed segments
    // already in the index are trusted without a full re-read so recovery
    // stays cheap even for multi-gigabyte stores.
    private void Recover()
    {
        var seen = new HashSet<Guid>();
        foreach (var segment in _index.Find(long.MinValue, long.MaxValue))
        {
            seen.Add(segment.Id);
            // 索引行可能指向尚未封存的活跃分段（Publish 写入），两个路径都不在才算缺失
            if (!File.Exists(FilePath(segment.Id, ".seg")) && !File.Exists(FilePath(segment.Id, ".pending")))
            {
                _index.MarkMissing();
                _index.Remove(segment.Id);
            }
        }
        foreach (var path in Directory.EnumerateFiles(_directory))
        {
            var ext = Path.GetExtension(path);
            if (ext is not (".pending" or ".seg") ||
                !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id))
                continue;
            if (ext == ".seg" && seen.Contains(id)) continue;
            RecoverSegment(path, id);
        }
    }

    // Shared by startup recovery and in-process write fault recovery. A failed
    // record may have reached disk even if Write threw: never retain bytes past
    // its known starting offset.
    private void RecoverSegment(string path, Guid id, long? failedRecordStart = null)
    {
        long first = long.MaxValue, last = long.MinValue, valid = 0;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
                   FileShare.Read | FileShare.Delete))
        using (var reader = new BinaryReader(stream))
        {
            if (failedRecordStart is long boundary && stream.Length > boundary)
            {
                _index.MarkMissing();
                stream.SetLength(boundary);
            }
            while (TryRead(reader, out var record))
            {
                first = Math.Min(first, record!.UtcMs);
                last = Math.Max(last, record.UtcMs);
                valid = stream.Position;
            }
            if (stream.Length != valid)
            {
                _index.MarkMissing();
                stream.SetLength(valid);
            }
            stream.Flush(flushToDisk: true);
        }
        if (valid == 0)
        {
            File.Delete(path);
            _index.Remove(id);
            return;
        }
        if (Path.GetExtension(path) == ".pending") File.Move(path, FilePath(id, ".seg"));
        _index.Upsert(new ReplaySegmentIndex.Segment(id, first, last, valid));
    }

    // Detach the failed writer before attempting to close it. Dispose itself may
    // flush buffered bytes and throw. Keep the recovery marker even if closing
    // fails, so no later append can bypass tail repair.
    private void AbandonActiveSegment(long? failedRecordStart = null)
    {
        _faultedSegment = _id;
        _faultedRecordStart = failedRecordStart;
        var writer = _writer;
        var stream = _stream;
        _writer = null;
        _stream = null;
        try { writer?.Dispose(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogX.Warn("回溯故障分段关闭失败：" + ex.Message);
        }
        finally
        {
            try { stream?.Dispose(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogX.Warn("回溯故障分段句柄关闭失败：" + ex.Message);
            }
        }
    }

    private void RepairFaultedSegment()
    {
        if (_faultedSegment is not Guid id) return;
        // Invalidate snapshots before changing a previously published segment.
        // Retain the marker until repair AND indexing succeed.
        _index.MarkMissing();
        var sealedPath = FilePath(id, ".seg");
        var pendingPath = FilePath(id, ".pending");
        var path = File.Exists(sealedPath) ? sealedPath : pendingPath;
        try
        {
            RecoverSegment(path, id, _faultedRecordStart);
        }
        catch (FileNotFoundException) when (Directory.Exists(_directory) &&
                   !File.Exists(sealedPath) && !File.Exists(pendingPath))
        {
            // A previous repair may have deleted an empty segment before its
            // index update failed. Allow that recovery to finish on retry.
            _index.Remove(id);
        }
        _faultedSegment = null;
        _faultedRecordStart = null;
        _id = Guid.Empty;
        _first = _last = 0;
    }

    private static bool TryRead(BinaryReader reader, out Record? record)
    {
        record = null;
        var stream = reader.BaseStream;
        if (stream.Length - stream.Position < HeaderSize) return false;
        var offset = stream.Position;
        var time = reader.ReadInt64();
        var direction = reader.ReadByte();
        var length = reader.ReadInt32();
        if (length < 0 || length > MaxRecordBytes || stream.Length - stream.Position < length)
            return false;
        record = new Record(time, direction, reader.ReadBytes(length)) { FileOffset = offset };
        return true;
    }

    public void Append(long utcMs, byte direction, ReadOnlySpan<byte> data)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RepairFaultedSegment();
            // 零字节也是通信事实（如仅收到线路状态），必须原样保留一条记录
            do
            {
                int count = Math.Min(data.Length, MaxRecordBytes);
                if (_stream != null && (_stream.Position + HeaderSize + count > _segmentBytes ||
                    utcMs - _first >= 60_000)) Seal(flushToDisk: true);
                if (_stream == null)
                {
                    _id = Guid.NewGuid();
                    _stream = new FileStream(FilePath(_id, ".pending"), FileMode.CreateNew,
                        FileAccess.Write, FileShare.Read);
                    _writer = new BinaryWriter(_stream);
                    _first = _last = utcMs;
                }
                var recordStart = _stream!.Position;
                try
                {
                    _writer!.Write(utcMs);
                    _writer.Write(direction);
                    _writer.Write(count);
                    _writer.Write(data[..count]);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AbandonActiveSegment(recordStart);
                    throw;
                }
                _first = Math.Min(_first, utcMs);
                _last = Math.Max(_last, utcMs);
                data = data[count..];
            } while (!data.IsEmpty);
        }
    }

    public void Flush()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RepairFaultedSegment();
            Seal(flushToDisk: true);
        }
    }

    // Periodic durability between seals: push the FileStream buffer to the OS
    // so a process crash loses at most one flush interval, not a whole segment.
    public void FlushBuffer()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RepairFaultedSegment();
            FlushActiveBuffer();
        }
    }

    /// <summary>周期性发布：把活跃分段的当前字节范围写入索引，不封存文件。
    /// 分段只追加字节，已发布范围内的记录与 record_id 不变；分段仍按
    /// 4MB/60 秒上限正常封存。这是查询侧看到最新日志的方式——按 5 秒周期
    /// 调用（采集线程），避免每个数据块都封存成一个小文件。</summary>
    public void Publish()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            RepairFaultedSegment();
            if (_stream is null) return;
            FlushActiveBuffer();
            _index.Upsert(new ReplaySegmentIndex.Segment(_id, _first, _last, _stream.Position));
        }
    }

    private void FlushActiveBuffer()
    {
        try { _stream?.Flush(flushToDisk: false); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AbandonActiveSegment();
            throw;
        }
    }

    private void Seal(bool flushToDisk)
    {
        if (_stream == null) return;
        var size = _stream.Position;
        try
        {
            _stream.Flush(flushToDisk);
            _writer?.Dispose();
            _writer = null;
            _stream = null;
            File.Move(FilePath(_id, ".pending"), FilePath(_id, ".seg"));
            _index.Upsert(new ReplaySegmentIndex.Segment(_id, _first, _last, size));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            AbandonActiveSegment();
            throw;
        }
    }

    public sealed record Snapshot(IReadOnlyList<ReplaySegmentIndex.Segment> Segments,
        long Revision, bool Evicted, bool Missing, long DroppedBlocks, long DroppedBytes,
        IReadOnlyList<ReplaySegmentIndex.Loss> LossIntervals);

    public Snapshot CaptureSnapshot(bool publishedOnly = false)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!publishedOnly) Publish();
            return _index.ReadSnapshot();
        }
    }

    // Freeze the segment manifest under the capture lock. Strict API reads
    // open only one segment at a time and fail if the manifest is invalidated,
    // rather than pinning every file against disk reclamation between pages.
    public IEnumerable<Record> Read(long startUtcMs, long endUtcMs, CancellationToken ct = default, bool strict = false, Snapshot? snapshot = null)
        => ReadCore(startUtcMs, endUtcMs, ct, strict, snapshot, null);

    // GUI 反查页起点：分段从新到旧，段内仍按原始记录顺序读，供统计行边界。
    internal IEnumerable<Record> ReadFromLastSegment(Snapshot snapshot, int last, long endUtcMs, CancellationToken ct)
    {
        IEnumerable<ReplaySegmentIndex.Segment> Backwards()
        {
            for (int i = last; i >= 0; i--) yield return snapshot.Segments[i];
        }
        return ReadCore(long.MinValue, endUtcMs, ct, false, snapshot, Backwards());
    }

    internal IEnumerable<Record> ReadFrom(Snapshot snapshot, int segmentIndex, long fileOffset, CancellationToken ct)
    {
        return ReadCore(long.MinValue, long.MaxValue, ct, false, snapshot,
            snapshot.Segments.Skip(segmentIndex), fileOffset);
    }

    // HTTP 以分段为单位读取未按时间截断的记录。仍按快照长度和修订号严格校验。
    internal SqliteConnection OpenRevisionConnection() => _index.OpenRevisionConnection();

    internal IEnumerable<Record> ReadStrictSegment(Snapshot snapshot, int index, CancellationToken ct, SqliteConnection? revisions) =>
        ReadCore(long.MinValue, long.MaxValue, ct, true, snapshot, [snapshot.Segments[index]], revisions: revisions);

    private IEnumerable<Record> ReadCore(long startUtcMs, long endUtcMs, CancellationToken ct,
        bool strict, Snapshot? snapshot, IEnumerable<ReplaySegmentIndex.Segment>? selected, long fileOffset = 0,
        SqliteConnection? revisions = null)
    {
        if (startUtcMs > endUtcMs) throw new ArgumentException("Invalid time range");
        IEnumerable<ReplaySegmentIndex.Segment> manifest;
        long revision;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (snapshot is null)
            {
                if (!strict) Publish();
                manifest = _index.Find(startUtcMs, endUtcMs);
                revision = _index.Revision;
            }
            else
            {
                // 分页常常只消费前几个分段，不为每一页复制剩余的整个清单。
                manifest = selected ?? snapshot.Segments.Where(x => x.FirstUtcMs <= endUtcMs && x.LastUtcMs >= startUtcMs);
                revision = snapshot.Revision;
                if (!strict && _index.Revision != revision)
                    throw new IOException("Replay snapshot invalidated");
            }
        }
        foreach (var segment in manifest)
        {
            ct.ThrowIfCancellationRequested();
            FileStream? handle = null;
            lock (_gate)
            {
                if (strict && (revisions is null ? _index.Revision : _index.ReadRevision(revisions)) != revision)
                    throw new IOException("Replay snapshot invalidated");
                // 已封存分段用 .seg；索引行也可能指向尚未封存的活跃分段（.pending，
                // 由 Publish 周期写入）。封存只是重命名，两个路径都要尝试。
                try
                {
                    handle = new FileStream(FilePath(segment.Id, ".seg"), FileMode.Open, FileAccess.Read,
                        FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                }
                catch (FileNotFoundException) { }
                catch (DirectoryNotFoundException) { }
                if (handle is null)
                {
                    try
                    {
                        // 活跃分段的写方持有写句柄：共享模式必须允许其继续写入
                        handle = new FileStream(FilePath(segment.Id, ".pending"), FileMode.Open, FileAccess.Read,
                            FileShare.Read | FileShare.Write | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                    }
                    catch (FileNotFoundException) when (!strict && snapshot is null) { }
                    catch (DirectoryNotFoundException) when (!strict && snapshot is null) { }
                }
            }
            if (handle is null) continue;
            using (handle)
            using (var reader = new BinaryReader(handle))
            {
                // 分段只追加：文件比清单记录长是正常的（快照后又写入了新记录），
                // 只按快照时的字节范围读取——该范围内内容不变；变短才是损坏。
                var bounded = strict || snapshot is not null;
                if (bounded && handle.Length < segment.SizeBytes)
                    throw new IOException("Replay snapshot segment size changed");
                var limit = bounded ? segment.SizeBytes : handle.Length;
                if (fileOffset != 0)
                {
                    if (fileOffset < 0 || fileOffset >= limit) throw new IOException("Invalid replay offset");
                    handle.Position = fileOffset;
                    fileOffset = 0;
                }
                while (handle.Position < limit)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!TryRead(reader, out var record))
                    {
                        if (bounded) throw new IOException("Replay snapshot segment is corrupt");
                        break;
                    }
                    if (record!.UtcMs >= startUtcMs && record.UtcMs <= endUtcMs)
                        yield return record with { SegmentId = segment.Id };
                }
            }
        }
    }

    // Allocation-free scan for statistics (density buckets): visits each
    // record's timestamp and payload length without materializing the bytes.
    public void Scan(long startUtcMs, long endUtcMs, Action<long, int> visitor, CancellationToken ct = default)
    {
        if (startUtcMs > endUtcMs) throw new ArgumentException("Invalid time range");
        var handles = new List<FileStream>();
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                Publish();
                foreach (var segment in _index.Find(startUtcMs, endUtcMs))
                {
                    ct.ThrowIfCancellationRequested();
                    var path = FilePath(segment.Id, ".seg");
                    var pending = path.EndsWith(".pending", StringComparison.OrdinalIgnoreCase);
                    if (!File.Exists(path))
                    {
                        path = FilePath(segment.Id, ".pending");   // 活跃分段（Publish 的索引行）
                        pending = File.Exists(path);
                        if (!pending) continue;
                    }
                    handles.Add(new FileStream(path, FileMode.Open,
                        FileAccess.Read,
                        pending ? FileShare.Read | FileShare.Write | FileShare.Delete : FileShare.Read | FileShare.Delete,
                        64 * 1024, FileOptions.SequentialScan));
                }
            }
            var buffer = new byte[MaxRecordBytes];
            foreach (var handle in handles)
            {
                using var reader = new BinaryReader(handle);
                while (reader.BaseStream.Length - reader.BaseStream.Position >= HeaderSize)
                {
                    ct.ThrowIfCancellationRequested();
                    var time = reader.ReadInt64();
                    reader.ReadByte();                  // direction not needed for volume
                    var length = reader.ReadInt32();
                    if (length < 0 || length > MaxRecordBytes ||
                        reader.BaseStream.Length - reader.BaseStream.Position < length)
                        break;                          // 尾部损坏：与 TryRead 同步放弃
                    if (time >= startUtcMs && time <= endUtcMs)
                    {
                        if (length > 0) reader.BaseStream.ReadExactly(buffer, 0, length);
                        visitor(time, length);
                    }
                    else
                    {
                        reader.BaseStream.Seek(length, SeekOrigin.Current);
                    }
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
            Publish();
            return _index.Find(startUtcMs, endUtcMs);
        }
    }

    /// <summary>按容量淘汰：从最旧分段开始删除，直到总字节量不超过 maxBytes。
    /// 无时间限制——数据只因容量到达而被淘汰。</summary>
    public void Prune(long maxBytes)
    {
        if (maxBytes < 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Publish();
            var segments = _index.Find(long.MinValue, long.MaxValue);
            var total = segments.Sum(s => s.SizeBytes);
            foreach (var segment in segments)
            {
                if (total <= maxBytes) break;
                if (segment.Id == _id && _stream is not null) continue;   // 活跃分段不可淘汰
                try { File.Delete(FilePath(segment.Id, ".seg")); }
                catch (IOException) { continue; }   // 外部占用：保留，下轮再试
                _index.Remove(segment.Id, evicted: true);
                total -= segment.SizeBytes;
                HasEvicted = true;
            }
        }
    }

    /// <summary>是否发生过容量淘汰（供状态栏/API 提示最早的日志已被移除）。</summary>
    private bool? _hasEvicted;
    public bool HasEvicted { get => _hasEvicted ?? _index.HasEvicted; private set => _hasEvicted = value; }

    public bool HasMissingData => _index.HasMissingData;

    public long Revision => _index.Revision;
    public long DroppedBlocks => _index.DroppedBlocks;
    public long DroppedBytes => _index.DroppedBytes;
    public IReadOnlyList<ReplaySegmentIndex.Loss> GetLoss() => _index.GetLoss();

    public void RecordLoss(long first, long last, long blocks, long bytes)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _index.RecordLoss(first, last, blocks, bytes);
        }
    }

    /// <summary>孤儿回溯目录宽限期：配置暂时未引用（导入/恢复/重建/临时替换）
    /// 不代表用户要丢弃历史，只有持续孤儿超过该期限才认定可清理。</summary>
    public static readonly TimeSpan OrphanGracePeriod = TimeSpan.FromDays(7);
    private const string OrphanMarkFile = "serialbridge-orphan.json";
    /// <summary>用户显式保留标记：删除映射时选择“仅删除映射，保留历史日志”
    /// 后写入。带此标记的目录永久保留，不参与孤儿清扫。</summary>
    public const string RetainedMarkFile = "serialbridge-retained.json";

    /// <summary>孤儿清扫结果：Removed=已删除目录数，Marked=新标记孤儿数，
    /// Restored=恢复引用而清除标记的目录数，Retained=因显式保留而跳过的目录数。</summary>
    public readonly record struct OrphanSweepResult(int Removed, int Marked, int Restored, int Retained);

    /// <summary>清理不属于任何现存映射的回溯目录（旧版本删除映射时所留、
    /// 或配置暂时未引用）。仅处理目录名为 32 位十六进制映射 ID 的子目录，
    /// 其余内容一律不碰。
    ///
    /// 安全语义：未引用的目录不立即删除，而是写入孤儿标记（记录首次确认
    /// 时间，与目录修改时间无关）；孤儿持续超过 <see cref="OrphanGracePeriod"/>
    /// 才删除。映射恢复引用时清除标记（取消孤儿状态）。标记损坏时按当前
    /// 时间重置——宁可多宽限，不可误删。带 <see cref="RetainedMarkFile"/> 显式
    /// 保留标记的目录（用户删除映射时明确选择保留历史）永久跳过清扫。
    /// 用户删除映射时选择“删除历史”、清空历史与容量淘汰均不走此路径，
    /// 行为不变。</summary>
    public static OrphanSweepResult SweepOrphanDirectories(string root, IReadOnlySet<Guid> liveIds,
        DateTimeOffset? utcNow = null, TimeSpan? gracePeriod = null)
    {
        if (!Directory.Exists(root)) return default;
        var now = utcNow ?? DateTimeOffset.UtcNow;
        var grace = gracePeriod ?? OrphanGracePeriod;
        int removed = 0, marked = 0, restored = 0, retained = 0;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            var name = Path.GetFileName(dir);
            if (!Guid.TryParseExact(name, "N", out var id)) continue;
            var markPath = Path.Combine(dir, OrphanMarkFile);
            var retainedPath = Path.Combine(dir, RetainedMarkFile);
            if (liveIds.Contains(id))
            {
                // 恢复引用：取消孤儿状态，宽限期从头计算不再累积；
                // 显式保留标记同样失效——之后再删除映射时会重新评估意图。
                bool cleared = false;
                if (File.Exists(markPath)) { try { File.Delete(markPath); cleared = true; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
                if (File.Exists(retainedPath)) { try { File.Delete(retainedPath); cleared = true; } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
                if (cleared) restored++;
                continue;
            }
            if (File.Exists(retainedPath))
            {
                // 用户显式保留：永久保留，不标记、不清理
                retained++;
                continue;
            }
            long sinceMs;
            try
            {
                sinceMs = JsonSerializer.Deserialize<long>(File.ReadAllText(markPath));
            }
            catch (Exception ex) when (ex is IOException or JsonException)
            {
                // 无标记（首次确认孤儿）或标记损坏：以当前时间重置，重新宽限
                sinceMs = 0;
            }
            if (sinceMs <= 0)
            {
                try
                {
                    File.WriteAllText(markPath, JsonSerializer.Serialize(now.ToUnixTimeMilliseconds()));
                    marked++;
                    LogX.Info($"回溯目录 {name} 已无映射引用，标记孤儿并保留 {grace.Days} 天（到期后清理）");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                continue;
            }
            var since = DateTimeOffset.FromUnixTimeMilliseconds(sinceMs);
            if (now - since < grace) continue;   // 宽限期内：保留
            try
            {
                Directory.Delete(dir, recursive: true);
                removed++;
                LogX.Info($"已清理孤儿回溯目录：{Path.Combine(root, name)}（孤儿超过 {grace.Days} 天，自 {since:u} 起无映射引用）");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                LogX.Warn($"孤儿回溯目录清理失败（已保留）：{Path.Combine(root, name)}：{ex.Message}");
            }
        }
        return new OrphanSweepResult(removed, marked, restored, retained);
    }

    /// <summary>一键清空：丢弃未封存分片，删除全部分片文件并清空索引，恢复到空库状态。
    /// 在与写入/淘汰相同的锁内执行，映射继续记录时也可安全调用（无需先停止）。</summary>
    /// <summary>一键清空：丢弃未封存分片，删除全部分片文件并清空索引。
    /// 返回 true = 全部删除成功；false = 部分文件删除失败（文件和索引保持一致：
    /// 已删除的文件从索引移除，删除失败的文件保留索引条目和磁盘数据，
    /// Recover 不会重新发现已删除的文件。调用方应向用户报告清空未完成）。
    /// 映射运行中可安全调用（无需先停止），录制不中断。</summary>
    public bool Reset()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _writer?.Dispose();
            _writer = null;
            _stream?.Dispose();
            _stream = null;
            var failed = new List<string>();
            foreach (var path in Directory.EnumerateFiles(_directory))
            {
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed.Add(path);
                }
            }
            if (failed.Count == 0)
            {
                // 全部删除成功：正常清空索引
                _index.Clear();
            }
            else
            {
                // 部分删除失败：仅移除已删除文件的索引条目，保留失败文件的
                // 索引条目和磁盘数据（状态一致，Recover 不会重新发现已删除文件）
                var remaining = Directory.EnumerateFiles(_directory)
                    .Select(Path.GetFileNameWithoutExtension)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in _index.Find(long.MinValue, long.MaxValue))
                {
                    if (!remaining.Contains(entry.Id.ToString("N")))
                        _index.Remove(entry.Id, evicted: false);
                }
            }
            if (_faultedSegment is Guid faulted && !failed.Any(path =>
                    string.Equals(Path.GetFileNameWithoutExtension(path), faulted.ToString("N"), StringComparison.OrdinalIgnoreCase)))
            {
                _faultedSegment = null;
                _faultedRecordStart = null;
            }
            _id = Guid.Empty;
            _first = _last = 0;
            HasEvicted = failed.Count > 0 ? HasEvicted : false;
            return failed.Count == 0;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                RepairFaultedSegment();
                Seal(flushToDisk: true);
            }
            finally { _disposed = true; }
        }
    }
}
