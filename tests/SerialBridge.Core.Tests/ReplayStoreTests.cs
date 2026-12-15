using System.Text.Json;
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
    public void SweepOrphanDirectories_MarksOrphansWithGrace_KeepsLiveAndNonGuid()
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

        // 首次清扫：孤儿只标记不删除，宽限期内保留
        var first = ReplaySegmentStore.SweepOrphanDirectories(
            root, new HashSet<Guid> { liveId }, utcNow: DateTimeOffset.UtcNow);
        Assert.Equal(0, first.Removed);
        Assert.Equal(2, first.Marked);
        Assert.True(Directory.Exists(orphanEmpty));
        Assert.True(Directory.Exists(orphanData));
        Assert.True(File.Exists(Path.Combine(orphanData, "index.db")));
        Assert.True(Directory.Exists(liveDir));
        Assert.True(File.Exists(Path.Combine(liveDir, "data.txt")));
        Assert.True(Directory.Exists(nonGuid));
        Assert.False(File.Exists(Path.Combine(liveDir, "serialbridge-orphan.json")));   // 引用中不标记

        // 宽限期未满：仍保留。注意 liveIds 为空时，原映射目录也合法地成为
        // 新孤儿并获得自己的宽限标记（这正是“配置为空/暂时丢失”场景的保护）
        var within = ReplaySegmentStore.SweepOrphanDirectories(
            root, new HashSet<Guid>(), utcNow: DateTimeOffset.UtcNow.AddDays(6));
        Assert.Equal(0, within.Removed);
        Assert.Equal(1, within.Marked);   // liveDir 新标记
        Assert.True(Directory.Exists(orphanData));
        Assert.True(Directory.Exists(liveDir));

        // 宽限期已满（基于标记时间，与目录修改时间无关）：删除两个原孤儿；
        // liveDir 自身标记于 +6 天，尚未满 7 天，保留
        var expired = ReplaySegmentStore.SweepOrphanDirectories(
            root, new HashSet<Guid>(), utcNow: DateTimeOffset.UtcNow.AddDays(8));
        Assert.Equal(2, expired.Removed);
        Assert.False(Directory.Exists(orphanEmpty));
        Assert.False(Directory.Exists(orphanData));
        Assert.True(Directory.Exists(liveDir));   // 自己的宽限期未满
    }

    [Fact]
    public void SweepOrphanDirectories_RestoredReference_ClearsMarkAndResetsGrace()
    {
        var root = Path.Combine(_dir, "captures");
        var id = Guid.NewGuid();
        var dir = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(dir);
        var mark = Path.Combine(dir, "serialbridge-orphan.json");

        ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(), utcNow: DateTimeOffset.UtcNow);
        Assert.True(File.Exists(mark));

        // 6 天后恢复引用：标记清除；随后再次失去引用时宽限从零重新计算
        ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid> { id },
            utcNow: DateTimeOffset.UtcNow.AddDays(6));
        Assert.False(File.Exists(mark));

        ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
            utcNow: DateTimeOffset.UtcNow.AddDays(6).AddSeconds(1));
        Assert.True(File.Exists(mark));
        Assert.True(Directory.Exists(dir));   // 重新宽限，未删除

        // 若未恢复引用，原标记满 7 天会删；但重新标记后 6 天+1 秒不足 7 天
        var again = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
            utcNow: DateTimeOffset.UtcNow.AddDays(6).AddSeconds(2));
        Assert.Equal(0, again.Removed);
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void SweepOrphanDirectories_CorruptMark_ResetsGraceInsteadOfDeleting()
    {
        var root = Path.Combine(_dir, "captures");
        var id = Guid.NewGuid();
        var dir = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(dir);
        // 伪造损坏标记：无法解析 → 视为无标记，以当前时间重置（宁可多宽限）
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "serialbridge-orphan.json"), "not-json{{");

        var result = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
            utcNow: DateTimeOffset.UtcNow);
        Assert.Equal(0, result.Removed);
        Assert.Equal(1, result.Marked);   // 重置并重新标记
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void SweepOrphanDirectories_MarkTimeNotDirectoryTime_DecidesExpiry()
    {
        var root = Path.Combine(_dir, "captures");
        var id = Guid.NewGuid();
        var dir = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(dir);
        // 目录修改时间伪装成很久以前：删除决策只看标记时间
        Directory.SetLastWriteTimeUtc(dir, DateTimeOffset.UtcNow.AddDays(-30).UtcDateTime);

        var first = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
            utcNow: DateTimeOffset.UtcNow);
        Assert.Equal(0, first.Removed);   // 目录再旧，首次确认也只标记
        Assert.True(Directory.Exists(dir));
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

    [Fact]
    public void SweepOrphanDirectories_RetainedMark_KeepsDirectoryForever()
    {
        var root = Path.Combine(_dir, "captures");
        var id = Guid.NewGuid();
        var dir = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "index.db"), "keep-forever");
        // 用户显式保留标记：内容时间戳伪装成很久以前（永久保留与时间无关）
        File.WriteAllText(Path.Combine(dir, ReplaySegmentStore.RetainedMarkFile),
            JsonSerializer.Serialize(DateTimeOffset.UtcNow.AddDays(-365).ToUnixTimeMilliseconds()));

        // 多次清扫（含远超宽限期的时间点）：不标记孤儿、不删除
        for (var day = 1; day <= 3; day++)
        {
            var r = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
                utcNow: DateTimeOffset.UtcNow.AddDays(day * 10));
            Assert.Equal(0, r.Removed);
            Assert.Equal(0, r.Marked);
        }
        var last = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
            utcNow: DateTimeOffset.UtcNow.AddDays(40));
        Assert.Equal(1, last.Retained);
        Assert.True(Directory.Exists(dir));
        Assert.True(File.Exists(Path.Combine(dir, "index.db")));
        Assert.False(File.Exists(Path.Combine(dir, "serialbridge-orphan.json")));   // 不产生孤儿标记

        // 对照组：无保留标记的同布局目录在宽限期后会被正常清理
        var ctrl = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(ctrl);
        File.WriteAllText(Path.Combine(ctrl, "index.db"), "plain-orphan");
        ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(), utcNow: DateTimeOffset.UtcNow);
        var expired = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid>(),
            utcNow: DateTimeOffset.UtcNow.AddDays(8));
        Assert.Equal(1, expired.Removed);
        Assert.False(Directory.Exists(ctrl));
        Assert.True(Directory.Exists(dir));   // 保留目录不受影响
    }

    [Fact]
    public void SweepOrphanDirectories_LiveReferenceClearsRetainedMark()
    {
        var root = Path.Combine(_dir, "captures");
        var id = Guid.NewGuid();
        var dir = Path.Combine(root, id.ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ReplaySegmentStore.RetainedMarkFile), "1");

        // 恢复引用：显式保留标记失效（之后再删除映射会重新评估意图）
        var r = ReplaySegmentStore.SweepOrphanDirectories(root, new HashSet<Guid> { id },
            utcNow: DateTimeOffset.UtcNow);
        Assert.Equal(1, r.Restored);
        Assert.False(File.Exists(Path.Combine(dir, ReplaySegmentStore.RetainedMarkFile)));
        Assert.True(Directory.Exists(dir));
    }

    [Fact]
    public void Reset_PartialFileLock_ReportsFailure_PreservesData()
    {
        var store = new ReplaySegmentStore(_dir, segmentBytes: 64);
        var enc = System.Text.Encoding.UTF8;
        var pad = new string('y', 40);
        store.Append(1000, 0, enc.GetBytes("s1 " + pad + "\n"));   // 47B → 独占分段
        store.Append(2000, 0, enc.GetBytes("s2 " + pad + "\n"));   // → 新分段
        store.Dispose();

        // 重新打开并以不允许删除共享的句柄占用第一个 .seg 文件
        var segFiles = Directory.GetFiles(Path.Combine(_dir, "segments"), "*.seg").OrderBy(f => f).ToArray();
        Assert.True(segFiles.Length >= 2, "需要至少 2 个分段文件");
        var lockedFs = new FileStream(segFiles[0], FileMode.Open, FileAccess.Read,
            FileShare.Read);   // FileShare.Read 不含 Delete → File.Delete 会失败
        try
        {
            using var store2 = new ReplaySegmentStore(_dir, segmentBytes: 64);
            var fullyCleared = store2.Reset();
            Assert.False(fullyCleared);   // 部分删除失败

            // 被锁定的文件仍在磁盘上，数据完好
            Assert.True(File.Exists(segFiles[0]));
            // 已成功删除的文件从磁盘消失
            Assert.False(File.Exists(segFiles[^1]));

            // 重新打开：未被删除的数据仍在（不会因 Recover 重新出现已"清空"数据）
            using var store3 = new ReplaySegmentStore(_dir, recover: false, readOnly: true);
            var remaining = store3.Read(0, long.MaxValue).ToList();
            // 锁定文件对应的数据保留在索引中（一致状态）
            Assert.True(remaining.Count > 0);
        }
        finally { lockedFs.Dispose(); }

        // 解除占用后重新清空：全部成功
        using (var store4 = new ReplaySegmentStore(_dir, segmentBytes: 64))
        {
            var fullyCleared = store4.Reset();
            Assert.True(fullyCleared);
            Assert.False(Directory.GetFiles(Path.Combine(_dir, "segments")).Any());
        }
    }
}
