using SerialBridge.Core.Bridge;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Logging;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Tests;

/// <summary>
/// 回溯查询测试：行装配（跨分段多字节字符）、HEX/文本格式、
/// 保留期过滤、反向分页、分桶密度、缺失区间与异常规则匹配器。
/// 数据时间取当前时刻附近（保留策略按“现在”计算截止线）。
/// </summary>
public sealed class ReplayQueryTests : IDisposable
{
    private static readonly long Base = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private readonly string _dir;      // 根目录（DataLog.Directory）
    private readonly string _seedDir;  // ReplayDirectory(Config.Id)，查询实际读取位置
    private readonly MappingConfig _config;

    public ReplayQueryTests()
    {
        LogService.Initialize(Path.Combine(Path.GetTempPath(), "sbtest-logs"));
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        _dir = Path.Combine(Path.GetTempPath(), "sbreplay-q", Guid.NewGuid().ToString("N"));
        _config = new MappingConfig
        {
            Name = "回溯测试",
            PortName = "COM99",
            ListenIp = "127.0.0.1",
            ListenPort = 29777,
            DataLog = new DataLogConfig
            {
                Enabled = true,
                Directory = _dir,
                MaxStorageMB = 64,
            },
        };
        _seedDir = _config.DataLog.ReplayDirectory(_config.Id);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>创建查询用运行时（未启动，仅承载配置；与种子目录共享同一 MappingId）。</summary>
    private MappingRuntime Runtime(Action<DataLogConfig>? configure = null)
    {
        var config = new MappingConfig
        {
            Id = _config.Id,                    // 归属同一历史目录
            Name = _config.Name,
            PortName = "COM99",
            ListenIp = "127.0.0.1",
            ListenPort = _config.ListenPort,
        };
        config.DataLog = _config.DataLog.Clone();
        configure?.Invoke(config.DataLog);
        return new MappingRuntime(config);
    }

    /// <summary>预写入分段存储（模拟已停用映射的历史数据）。</summary>
    private ReplaySegmentStore Seed() => new(_seedDir, segmentBytes: 64);

    [Fact]
    public async Task GetDatesWithData_ListsDistinctLocalDays()
    {
        var day = 86_400_000L;
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "day one"u8.ToArray());
            store.Append(Base + day + 1000, 0, "day two"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var dates = ReplayQuery.GetDatesWithData(runtime);
        Assert.Equal(2, dates.Count);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Base).LocalDateTime.Date, dates[0]);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(Base + day).LocalDateTime.Date, dates[1]);
    }

    [Fact]
    public async Task Read_TextFormat_AssemblesLinesWithFirstByteTime()
    {
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "sys"u8.ToArray());
            store.Append(Base + 1500, 0, "tem bo"u8.ToArray());   // 同一行跨记录
            store.Append(Base + 1600, 1, "IN-DATA"u8.ToArray());  // 文本模式跳过 IN
            store.Append(Base + 2000, 0, "\not"u8.ToArray());     // 行界 + 新行
            store.Dispose();
        }
        await using var runtime = Runtime();
        var lines = ReplayQuery.Read(runtime, 0, long.MaxValue).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("system bo", lines[0].Text);   // "sys" + "tem bo" 跨记录拼行
        Assert.Equal(Base + 1000, lines[0].UtcMs);
        Assert.Equal("ot", lines[1].Text);
        Assert.Equal(Base + 2000, lines[1].UtcMs);
    }

    [Fact]
    public async Task Read_StripsTrailingCarriageReturns_KeepsInnerOnes()
    {
        // 串口控制台常把已有的 CRLF 再翻译成 CR CR LF。行文本约定：不含行结束符
        // （行尾的 CR 全部去除，导出文件在编辑器里才不会多出空行），行内的 CR（进度覆写等）保留。
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "a\r\nb\r\r\nc\rd\re\nf"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var lines = ReplayQuery.Read(runtime, 0, long.MaxValue).Select(l => l.Text).ToList();
        Assert.Equal(["a", "b", "c\rd\re", "f"], lines);
    }

    [Fact]
    public async Task Read_GbkDecoding_TranscodesDeviceBytes()
    {
        using (var store = Seed())
        {
            var bytes = System.Text.Encoding.GetEncoding("GBK").GetBytes("串口测试\n");
            store.Append(Base + 1000, 0, bytes);
            store.Dispose();
        }
        await using var runtime = Runtime(d => d.TextEncoding = DataLogTextEncoding.Gbk);
        var lines = ReplayQuery.Read(runtime, 0, long.MaxValue).ToList();
        Assert.Single(lines);
        Assert.Equal("串口测试", lines[0].Text);
    }

    [Fact]
    public async Task Read_HexFormat_ShowsBothDirections()
    {
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, [0x00, 0xAB]);
            store.Append(Base + 2000, 1, [0xFF]);
            store.Dispose();
        }
        await using var runtime = Runtime(d => d.Format = DataLogFormat.Hex);
        var lines = ReplayQuery.Read(runtime, 0, long.MaxValue).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("OUT 00AB", lines[0].Text);
        Assert.Equal("IN FF", lines[1].Text);
    }

    [Fact]
    public async Task Read_NoTimeLimit_OldDataRemainsQueryable()
    {
        // 无时间限制：几天前的数据依然可查（只会因容量淘汰消失）
        using (var store = Seed())
        {
            store.Append(Base - 10 * 24 * 3600_000, 0, "days-ago\n"u8.ToArray());
            store.Append(Base, 0, "now\n"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var lines = ReplayQuery.Read(runtime, 0, long.MaxValue).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("days-ago", lines[0].Text);
        Assert.Equal("now", lines[1].Text);
    }

    [Fact]
    public async Task ReadLastLines_ReturnsTailBeforeAnchor_WithPaging()
    {
        using (var store = Seed())
        {
            for (var i = 0; i < 10; i++)
                store.Append(Base + 1000 + i * 100, 0,
                    System.Text.Encoding.UTF8.GetBytes($"line{i}\n"));
            store.Dispose();
        }
        await using var runtime = Runtime();
        var tail = ReplayQuery.ReadLastLines(runtime, Base + 1600, 3);
        Assert.Equal(3, tail.Count);
        Assert.Equal(["line3", "line4", "line5"], tail.Select(l => l.Text));

        // 锚点之前没有那么多行：返回起点以来的全部
        var head = ReplayQuery.ReadLastLines(runtime, Base + 1300, 10);
        Assert.Equal(3, head.Count);
        Assert.Equal(["line0", "line1", "line2"], head.Select(l => l.Text));

        Assert.Empty(ReplayQuery.ReadLastLines(runtime, Base - 1000, 3));
    }

    [Fact]
    public async Task CountBytes_BucketsSumToTotalWritten()
    {
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "12345"u8.ToArray());
            store.Append(Base + 5000, 0, "678"u8.ToArray());
            store.Append(Base + 9000, 1, "90"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var from = Base; var to = Base + 10_000;
        var buckets = ReplayQuery.CountBytes(runtime, from, to, 10);
        Assert.Equal(10, buckets.Length);
        Assert.Equal(5, buckets[1]);   // 1s
        Assert.Equal(3, buckets[5]);   // 5s
        Assert.Equal(2, buckets[9]);   // 9s（IN 也计入字节量）
        Assert.Equal(10, buckets.Sum());
    }

    [Fact]
    public async Task GetGaps_DetectsMissingIntervals()
    {
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "a\n"u8.ToArray());
            store.Append(Base + 2000, 0, "b\n"u8.ToArray());
            store.Append(Base + 200_000, 0, "c\n"u8.ToArray());   // 之后 3 分钟无记录
            store.Dispose();
        }
        await using var runtime = Runtime();
        var gaps = ReplayQuery.GetGaps(runtime, gapThresholdMs: 60_000);
        Assert.Single(gaps);
        Assert.Equal(Base + 2000, gaps[0].StartUtcMs);
        Assert.Equal(Base + 200_000, gaps[0].EndUtcMs);
        // 大于剩余跨度的阈值不报
        var fine = ReplayQuery.GetGaps(runtime, gapThresholdMs: 10 * 60_000);
        Assert.Empty(fine);
    }

    [Fact]
    public async Task GetRange_ReportsEarliestLatestAndSize()
    {
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "hello\n"u8.ToArray());
            store.Append(Base + 5000, 0, "world\n"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var range = ReplayQuery.GetRange(runtime);
        Assert.Equal(Base + 1000, range.Earliest);
        Assert.Equal(Base + 5000, range.Latest);
        Assert.True(range.Bytes > 0);
    }

    [Fact]
    public async Task GetRange_EmptyDirectory_ReturnsNulls()
    {
        await using var runtime = Runtime();
        var range = ReplayQuery.GetRange(runtime);
        Assert.Null(range.Earliest);
        Assert.Null(range.Latest);
        Assert.Equal(0, range.Bytes);
    }

    [Fact]
    public void Format_TimestampUsesLocalTime()
    {
        var utcMs = DateTimeOffset.Parse("2026-12-11T04:30:56.123+00:00").ToUnixTimeMilliseconds();
        var formatted = ReplayQuery.Format(new ReplayQuery.Line(utcMs, "boot"), timestamp: true);
        var local = DateTimeOffset.FromUnixTimeMilliseconds(utcMs).ToLocalTime();
        Assert.Equal($"[{local:yyyy-MM-dd HH:mm:ss.fff}] boot", formatted);
        Assert.Equal("boot", ReplayQuery.Format(new ReplayQuery.Line(utcMs, "boot"), timestamp: false));
    }

    [Fact]
    public async Task StorageIdentity_StableAcrossRuntimeStates_DifferentAcrossPaths()
    {
        // 存储身份令牌 = 解析后的存储目录路径：映射启停（Capture 实例更换）不变，
        // 存储路径变化必然变化 —— 这正是游标跨启停可续读、路径变化即失效的依据。
        var runtime = Runtime();
        var id1 = ReplayQuery.StorageIdentity(runtime);
        var id2 = ReplayQuery.StorageIdentity(runtime);
        Assert.Equal(id1, id2);
        Assert.False(string.IsNullOrWhiteSpace(id1));

        await using var other = Runtime(d => d.Directory = Path.Combine(
            Path.GetTempPath(), "sbreplay-q-other", Guid.NewGuid().ToString("N")));
        var id3 = ReplayQuery.StorageIdentity(other);
        Assert.NotEqual(id1, id3);

        // 同一路径不同大小写/尾部分隔符归一化为同一身份
        await using var same = Runtime(d => d.Directory = other.Config.DataLog.Directory + Path.DirectorySeparatorChar);
        Assert.Equal(id3, ReplayQuery.StorageIdentity(same));
    }

    [Fact]
    public async Task ReadLinesAfter_ContinuesFromRecordAnchor_WithSameMillisecondRows()
    {
        // 同一毫秒内多条日志：锚点之后的续读从锚点行后开始，不重复、不遗漏
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "a1\na2\na3\n"u8.ToArray());
            store.Append(Base + 1000, 0, "b1\nb2\n"u8.ToArray());
            store.Append(Base + 2000, 0, "c1\n"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var page1 = ReplayQuery.ReadLinesAfter(runtime, null, 0, long.MaxValue, 3);
        Assert.True(page1.AnchorFound);
        Assert.False(page1.PendingTail);
        Assert.Equal(3, page1.Lines.Count);
        Assert.False(page1.Exhausted);

        // 以 page1 末行（a3）为锚点续读：同毫秒的 b1/b2 必须紧随其后
        var anchor = page1.Lines[^1];
        var page2 = ReplayQuery.ReadLinesAfter(runtime, anchor.RecordId, anchor.UtcMs, long.MaxValue, 10);
        Assert.True(page2.AnchorFound);
        Assert.True(page2.Exhausted);
        Assert.Equal(["b1", "b2", "c1"], page2.Lines.Select(l => l.Text));

        // 消耗完全部数据后再次续读：无新行、已耗尽
        var last = page2.Lines[^1];
        var page3 = ReplayQuery.ReadLinesAfter(runtime, last.RecordId, last.UtcMs, long.MaxValue, 10);
        Assert.Empty(page3.Lines);
        Assert.True(page3.Exhausted);
    }

    [Fact]
    public async Task ReadLinesAfter_PendingTail_IsReassembledWithSameRecordId()
    {
        // F2：先收到 "abc"（无换行），再收到 "def\nsecond\n"；
        // 续读首行与已显示尾行同 RecordId，内容为重组后的 "abcdef"。
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "abc"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var page1 = ReplayQuery.ReadLinesAfter(runtime, null, 0, long.MaxValue, 10);
        Assert.Single(page1.Lines);
        Assert.Equal("abc", page1.Lines[0].Text);
        Assert.False(page1.Lines[0].Complete);
        Assert.True(page1.PendingTail);                       // 枚举耗尽且末行未完成

        using (var store2 = Seed())
        {
            store2.Append(Base + 1500, 0, "def\nsecond\n"u8.ToArray());
            store2.Dispose();
        }
        var anchor = page1.Lines[0];
        // 宿主传入已显示尾行的长度与未完成状态：核心据此识别“增长的重组行”
        var page2 = ReplayQuery.ReadLinesAfter(runtime, anchor.RecordId, anchor.UtcMs,
            long.MaxValue, 10, anchor.Text.Length, anchorIncomplete: true);
        Assert.True(page2.AnchorFound);
        Assert.Equal(2, page2.Lines.Count);
        Assert.Equal(anchor.RecordId, page2.Lines[0].RecordId);   // 同一记录位置
        Assert.Equal("abcdef", page2.Lines[0].Text);              // 重组后内容
        Assert.True(page2.Lines[0].Complete);
        Assert.Equal("second", page2.Lines[1].Text);
        Assert.False(page2.PendingTail);                          // 尾行已完整
    }

    [Fact]
    public async Task ReadLinesBefore_WithRecordAnchor_IncludesSameMillisecondRows()
    {
        // F3：窗口首行（a2）之前、同毫秒内的 a1 必须能翻到
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, "a1\na2\n"u8.ToArray());
            store.Append(Base + 1000, 0, "a3\n"u8.ToArray());
            store.Append(Base + 2000, 0, "z1\n"u8.ToArray());
            store.Dispose();
        }
        await using var runtime = Runtime();
        var all = ReplayQuery.Read(runtime, 0, long.MaxValue).ToList();
        Assert.Equal(["a1", "a2", "a3", "z1"], all.Select(l => l.Text));
        var a2 = all[1];
        var page = ReplayQuery.ReadLinesBefore(runtime, a2.RecordId, a2.UtcMs, 10);
        Assert.True(page.AnchorFound);
        Assert.Equal(["a1"], page.Lines.Select(l => l.Text));

        // F3 核心：锚点 a3 之前同毫秒的 a1、a2 全部返回（时间锚会整批跳过它们）
        var a3 = all[2];
        var pageMid = ReplayQuery.ReadLinesBefore(runtime, a3.RecordId, a3.UtcMs, 2);
        Assert.Equal(["a1", "a2"], pageMid.Lines.Select(l => l.Text));
        var pageTight = ReplayQuery.ReadLinesBefore(runtime, a3.RecordId, a3.UtcMs, 1);
        Assert.Equal(["a2"], pageTight.Lines.Select(l => l.Text));
    }

    [Fact]
    public async Task ReadLinesAfter_AncorEvictedByPrune_ReanchorsToValidStart()
    {
        // F1：锚点所在分段被容量淘汰后，续读返回新有效起点的数据（AnchorFound=false）。
        // 每条记录 53B（> segmentBytes 64B 的一半）→ 各自独占分段，可精确淘汰最旧段。
        using (var store = Seed())
        {
            var pad = new string('y', 40);
            var enc = System.Text.Encoding.UTF8;
            store.Append(Base + 1000, 0, enc.GetBytes("old-1 " + pad + "\n"));
            store.Append(Base + 1100, 0, enc.GetBytes("old-2 " + pad + "\n"));
            store.Append(Base + 1200, 0, enc.GetBytes("keep-1 " + pad + "\n"));
            store.Dispose();
        }
        await using var runtime = Runtime();
        var page1 = ReplayQuery.ReadLinesAfter(runtime, null, 0, long.MaxValue, 10);
        var anchor = page1.Lines[0];                            // 锚定 old-1
        Assert.StartsWith("old-1", anchor.Text);

        // 容量淘汰：总占用约 159B > 120B → 淘汰最旧的 old-1 段（53B），
        // old-2/keep-1 保留 —— 锚点因此失效。
        using (var store = Seed())
        {
            store.Prune(150);   // 180B → 淘汰 old-1 段（60B）后 120B ≤ 150B，old-2/keep-1 保留
            store.Dispose();
        }
        var prunedRange = ReplayQuery.GetRange(runtime);
        Assert.True(prunedRange.Revision > 0);                  // 存储修订已变化
        var page2 = ReplayQuery.ReadLinesAfter(runtime, anchor.RecordId, anchor.UtcMs, long.MaxValue, 10);
        Assert.False(page2.AnchorFound);                        // 锚点被淘汰 → 重新定位
        Assert.StartsWith("old-2", page2.Lines.Select(l => l.Text).First());
        Assert.StartsWith("keep-1", page2.Lines.Select(l => l.Text).Last());
    }

    [Fact]
    public async Task ReadLines_HexMode_NeverReportsPendingTail()
    {
        // HEX 记录语义：每条记录独立成行，不存在文本尾行合并
        using (var store = Seed())
        {
            store.Append(Base + 1000, 0, new byte[] { 0xDE, 0xAD });   // 无换行
            store.Dispose();
        }
        await using var runtime = Runtime(d => d.Format = DataLogFormat.Hex);
        var page = ReplayQuery.ReadLinesAfter(runtime, null, 0, long.MaxValue, 10);
        Assert.Single(page.Lines);
        Assert.False(page.PendingTail);                          // HEX 不产生待完成尾行
        Assert.StartsWith("OUT DE", page.Lines[0].Text);
    }
}
