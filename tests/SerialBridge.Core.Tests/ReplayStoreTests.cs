using SerialBridge.Core.Capture;

namespace SerialBridge.Core.Tests;

/// <summary>
/// 回溯分段存储测试：写入回读、崩溃恢复（半截 pending 文件）、
/// 保留策略清理、容量淘汰与零分配扫描。
/// </summary>
public sealed class ReplayStoreTests : IDisposable
{
    private readonly string _dir;

    public ReplayStoreTests() => _dir = Path.Combine(Path.GetTempPath(), "sbreplay", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static readonly byte[] Payload1 = "hello"u8.ToArray();
    private static readonly byte[] Payload2 = "world!"u8.ToArray();

    private static byte[] Record(long utcMs, byte direction, byte[] data)
    {
        var buffer = new byte[13 + data.Length];
        BitConverter.GetBytes(utcMs).CopyTo(buffer, 0);
        buffer[8] = direction;
        BitConverter.GetBytes(data.Length).CopyTo(buffer, 9);
        data.CopyTo(buffer, 13);
        return buffer;
    }

    [Fact]
    public void AppendRead_AcrossSealedSegments_PreservesOrderAndData()
    {
        using var store = new ReplaySegmentStore(_dir, segmentBytes: 64);
        store.Append(1000, 0, Payload1);
        store.Append(2000, 1, Payload2);   // 超过分段大小 → 封存并新建分段
        store.Append(3000, 0, Payload2);

        var records = store.Read(0, long.MaxValue).ToList();
        Assert.Equal(3, records.Count);
        Assert.Equal(1000, records[0].UtcMs);
        Assert.Equal(0, records[0].Direction);
        Assert.Equal(Payload1, records[0].Data);
        Assert.Equal(2000, records[1].UtcMs);
        Assert.Equal(1, records[1].Direction);
        Assert.Equal(Payload2, records[1].Data);
        Assert.Equal(3000, records[2].UtcMs);
        Assert.Equal(0, records[2].Direction);
        Assert.Equal(Payload2, records[2].Data);

        // 时间范围过滤
        Assert.Single(store.Read(1500, 2500));
        Assert.Empty(store.Read(4000, 5000));
    }

    [Fact]
    public void SweepOrphanDirectories_RemovesOrphans_KeepsLiveAndNonGuid()
    {
        var root = Path.Combine(_dir, "captures");
        var liveId = Guid.NewGuid();
        var orphanEmpty = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var orphanData = Path.Combine(root, Guid.NewGuid().ToString("N"), "segments");
        var liveDir = Path.Combine(root, liveId.ToString("N"));
        var nonGuid = Path.Combine(root, "notes");

        Directory.CreateDirectory(orphanEmpty);
        Directory.CreateDirectory(orphanData);
        File.WriteAllText(Path.Combine(orphanData, "index.db"), "fake");
        Directory.CreateDirectory(liveDir);
        File.WriteAllText(Path.Combine(liveDir, "data.txt"), "keep");
        Directory.CreateDirectory(nonGuid);

        var removed = ReplaySegmentStore.SweepOrphanDirectories(
            root, new HashSet<Guid> { liveId });

        Assert.Equal(2, removed);
        Assert.True(Directory.Exists(liveDir));
        Assert.True(File.Exists(Path.Combine(liveDir, "data.txt")));
        Assert.True(Directory.Exists(nonGuid));
        Assert.False(Directory.Exists(orphanEmpty));
        Assert.False(Directory.Exists(orphanData));
    }

    [Fact]
    public void Reset_EmptiesStore_AllowsFreshRecording_AndSurvivesReopen()
    {
        using (var store = new ReplaySegmentStore(_dir, segmentBytes: 64))
        {
            store.Append(1000, 0, Payload1);
            store.Append(2000, 1, Payload2);
            store.Flush();                     // 封存第一个分段
            store.Append(3000, 0, Payload1);
            Assert.Equal(2, store.GetSegments(0, long.MaxValue).Count);

            store.Reset();
            Assert.Empty(store.GetSegments(0, long.MaxValue));
            Assert.Empty(store.Read(0, long.MaxValue));
            Assert.False(store.HasEvicted);

            // 清空后可继续记录，如同全新存储
            store.Append(4000, 0, Payload2);
            var records = store.Read(0, long.MaxValue).ToList();
            Assert.Single(records);
            Assert.Equal(4000, records[0].UtcMs);
            Assert.Equal(Payload2, records[0].Data);
        }

        // 重新打开（模拟应用重启）仍只看到清空后的数据
        using (var reopened = new ReplaySegmentStore(_dir))
        {
            var records = reopened.Read(0, long.MaxValue).ToList();
            Assert.Single(records);
            Assert.Equal(4000, records[0].UtcMs);
            Assert.Equal(Payload2, records[0].Data);
        }
    }

    [Fact]
    public void Append_ZeroBytesRecord_IsPreserved()
    {
        using var store = new ReplaySegmentStore(_dir);
        store.Append(1000, 0, []);
        var records = store.Read(0, long.MaxValue).ToList();
        Assert.Single(records);
        Assert.Empty(records[0].Data);
    }

    [Fact]
    public void Recover_TruncatedPendingFile_TruncatesToLastCompleteRecord()
    {
        // 模拟崩溃：手写一个 .pending 文件，最后一条记录不完整
        Directory.CreateDirectory(Path.Combine(_dir, "segments"));
        var id = Guid.NewGuid();
        var path = Path.Combine(_dir, "segments", id.ToString("N") + ".pending");
        using (var fs = new FileStream(path, FileMode.Create))
        {
            fs.Write(Record(5000, 0, Payload1));
            var partial = Record(6000, 0, Payload2);
            fs.Write(partial, 0, partial.Length - 3);   // 截断尾部
        }

        using var store = new ReplaySegmentStore(_dir);
        var records = store.Read(0, long.MaxValue).ToList();
        Assert.Single(records);                        // 半截记录被丢弃
        Assert.Equal(5000, records[0].UtcMs);
        Assert.Null(Directory.EnumerateFiles(Path.Combine(_dir, "segments"), "*.pending").FirstOrDefault());
    }

    [Fact]
    public void Recover_IndexedSegmentMissingFile_RemovedFromIndex()
    {
        using (var store = new ReplaySegmentStore(_dir, segmentBytes: 64))
        {
            store.Append(1000, 0, Payload1);
            store.Append(2000, 0, Payload2);   // 封存第一段
        }
        // 删除已封存的文件再重开：索引条目应被移除，读不到幻影数据
        var seg = Directory.EnumerateFiles(Path.Combine(_dir, "segments"), "*.seg").Single();
        File.Delete(seg);

        using var store2 = new ReplaySegmentStore(_dir);
        Assert.Empty(store2.Read(0, long.MaxValue));
    }

    [Fact]
    public void Prune_ByCapacity_RemovesOldestFirst()
    {
        // 40B 载荷 → 每条记录 53B > 分段上限 64B 的一半，每段仅容纳一条记录
        var big = new byte[40];
        Array.Fill(big, (byte)'x');
        using var store = new ReplaySegmentStore(_dir, segmentBytes: 64);
        store.Append(1000, 0, big);
        store.Append(2000, 0, big);
        store.Append(10_000, 0, big);
        store.Append(20_000, 0, big);
        Assert.Equal(4, store.Read(0, long.MaxValue).Count());
        Assert.False(store.HasEvicted);

        // 容量只容两个分段 → 最早的（1000/2000）按时间顺序淘汰
        store.Prune(maxBytes: 128);
        var remaining = store.Read(0, long.MaxValue).ToList();
        Assert.Equal(2, remaining.Count);
        Assert.Equal(10_000, remaining[0].UtcMs);
        Assert.Equal(20_000, remaining[1].UtcMs);
        Assert.True(store.HasEvicted);   // 淘汰标记可供状态栏/API 提示

        // 容量只容一个分段 → 继续淘汰最早的（10000）
        store.Prune(maxBytes: 64);
        remaining = store.Read(0, long.MaxValue).ToList();
        Assert.Single(remaining);
        Assert.Equal(20_000, remaining[0].UtcMs);
    }

    [Fact]
    public void Prune_WithinCapacity_KeepsEverything()
    {
        // 无时间限制：容量未超限时任何数据都不会被淘汰
        using var store = new ReplaySegmentStore(_dir, segmentBytes: 64);
        store.Append(1000, 0, Payload1);
        store.Append(2000, 0, Payload2);
        store.Prune(maxBytes: long.MaxValue);
        Assert.Equal(2, store.Read(0, long.MaxValue).Count());
        Assert.False(store.HasEvicted);
    }

    [Fact]
    public void Scan_VisitsExactByteTotals_WithoutYieldingData()
    {
        using var store = new ReplaySegmentStore(_dir, segmentBytes: 64);
        store.Append(1000, 0, Payload1);
        store.Append(2000, 0, Payload2);
        store.Append(3000, 0, Payload2);

        long total = 0, count = 0;
        store.Scan(0, long.MaxValue, (_, length) => { total += length; count++; });
        Assert.Equal(3, count);
        Assert.Equal(Payload1.Length + 2 * Payload2.Length, total);

        long inRange = 0;
        store.Scan(1500, 2500, (_, length) => inRange += length);
        Assert.Equal(Payload2.Length, inRange);
    }

    [Fact]
    public void FlushBuffer_DataSurvivesStoreDisposeWithoutSeal()
    {
        // FlushBuffer 只推进 OS 缓冲，进程内数据经 Dispose 正常封存可读
        var store = new ReplaySegmentStore(_dir);
        store.Append(1000, 0, Payload1);
        store.FlushBuffer();
        store.Dispose();

        using var reopened = new ReplaySegmentStore(_dir, recover: false);
        Assert.Single(reopened.Read(0, long.MaxValue));
    }

    [Fact]
    public void Read_AfterDispose_Throws()
    {
        var store = new ReplaySegmentStore(_dir);
        store.Append(1000, 0, Payload1);
        store.Dispose();
        Assert.Throws<ObjectDisposedException>(() => store.Read(0, long.MaxValue).Any());
        Assert.Throws<ObjectDisposedException>(() => store.Append(2000, 0, Payload1));
    }

    [Fact]
    public void Publish_ExposesPendingExtent_WithoutSealing_AndKeepsRecordId()
    {
        using (var store = new ReplaySegmentStore(_dir, segmentBytes: 4 * 1024 * 1024))
        {
            store.Append(1000, 0, Payload1);
            store.Publish();   // 周期发布：活跃分段进入索引，但不产生 .seg 文件

            var snapshot = store.CaptureSnapshot(publishedOnly: true);
            var live = Assert.Single(snapshot.Segments);
            Assert.True(live.SizeBytes > 0);
            Assert.Empty(Directory.EnumerateFiles(Path.Combine(_dir, "segments"), "*.seg"));
            Assert.Single(Directory.EnumerateFiles(Path.Combine(_dir, "segments"), "*.pending"));

            var published = store.Read(0, long.MaxValue, strict: true, snapshot: snapshot).Single();
            store.Append(2000, 0, Payload2);   // 快照之后活跃分段继续增长
            store.Publish();
            // 旧快照的严格读取仍只看到发布时的字节范围，定位字段不因后续写入改变
            var again = store.Read(0, long.MaxValue, strict: true, snapshot: snapshot).Single();
            Assert.Equal(published.SegmentId, again.SegmentId);
            Assert.Equal(published.FileOffset, again.FileOffset);

            store.Flush();   // 封存同一分段：文件重命名为 .seg，record_id 保持不变
            var sealedRow = store.Read(0, long.MaxValue, strict: true, snapshot: store.CaptureSnapshot(publishedOnly: true))
                .Where(r => r.UtcMs == 1000).Single();
            Assert.Equal(published.SegmentId, sealedRow.SegmentId);
            Assert.Equal(published.FileOffset, sealedRow.FileOffset);
        }
    }

    [Fact]
    public void Prune_SkipsActiveLiveSegment()
    {
        using var store = new ReplaySegmentStore(_dir, segmentBytes: 4 * 1024 * 1024);
        store.Append(1000, 0, Payload1);
        store.Publish();

        store.Prune(maxBytes: 0);   // 活跃分段不可淘汰：即使容量为 0 也保留

        Assert.Single(store.Read(0, long.MaxValue));
        Assert.False(store.HasEvicted);
    }
}
