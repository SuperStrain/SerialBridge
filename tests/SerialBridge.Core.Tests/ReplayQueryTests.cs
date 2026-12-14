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
}
