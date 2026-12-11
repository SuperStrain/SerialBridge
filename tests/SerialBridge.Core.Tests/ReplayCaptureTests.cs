using SerialBridge.Core.Capture;
using SerialBridge.Core.Config;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Tests;

/// <summary>
/// 回溯采集与兼容性测试：串口数据经采集服务落盘后的回读链路、
/// 磁盘不足时先淘汰旧数据、旧版关键字配置迁移为规则列表。
/// </summary>
public sealed class ReplayCaptureTests : IDisposable
{
    private readonly string _dir;

    public ReplayCaptureTests() =>
        _dir = Path.Combine(Path.GetTempPath(), "sbreplay-c", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private static SerialCaptureOptions ReplayOptions(string dir, long minFreeDiskBytes = 0,
        long maxStorageBytes = 64 * 1024 * 1024) => new()
    {
        Directory = dir,
        MappingName = "回溯采集",
        Replay = true,
        RetentionSeconds = 365 * 86400,
        MaxStorageBytes = maxStorageBytes,
        MinFreeDiskBytes = minFreeDiskBytes,
        QueueCapacity = 64,
        Clock = () => new DateTime(2026, 12, 11, 12, 0, 0),
    };

    [Fact]
    public async Task ReplayCapture_SerialData_PersistedAndReadable()
    {
        var runtimeConfig = new MappingConfig
        {
            Name = "回溯采集", PortName = "COM99", ListenIp = "127.0.0.1", ListenPort = 29790,
            DataLog = new DataLogConfig { Enabled = true, Directory = _dir, RetentionSeconds = 365 * 86400 },
        };
        var seedDir = runtimeConfig.DataLog.ReplayDirectory(runtimeConfig.Id);
        var options = ReplayOptions(seedDir);
        using (var svc = new SerialCaptureService(options))
        {
            svc.Start();
            svc.Enqueue(DataDirection.SerialToNet, "device boot ok\n"u8.ToArray());
            svc.Enqueue(DataDirection.NetToSerial, "cmd\n"u8.ToArray());   // 文本模式仅记录设备输出
            await Task.Run(() => svc.Dispose());   // Dispose 排队并封存
        }

        // 模拟查询端（映射停止后）：按 MappingId 目录回读
        var queryConfig = new MappingConfig
        {
            Id = runtimeConfig.Id, Name = "回溯采集", PortName = "COM99", ListenIp = "127.0.0.1", ListenPort = 29790,
            DataLog = runtimeConfig.DataLog.Clone(),
        };
        await using var runtime = new SerialBridge.Core.Bridge.MappingRuntime(queryConfig);
        var lines = ReplayQuery.Read(runtime, 0, long.MaxValue).ToList();
        Assert.Single(lines);
        Assert.Equal("device boot ok", lines[0].Text);
    }

    [Fact]
    public async Task ReplayCapture_DiskShortage_PrunesOldDataBeforePausing()
    {
        // 预置历史数据，磁盘阈值设为不可能满足 → 强制走“先清理再暂停”路径；
        // 容量上限置 0 使清理必然淘汰预置分段，可据此断言清理确实先行。
        long baseMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var seed = new ReplaySegmentStore(_dir, segmentBytes: 64))
        {
            seed.Append(baseMs - 10 * 60_000, 0, "stale\n"u8.ToArray());
            seed.Dispose();
        }
        var options = ReplayOptions(_dir, minFreeDiskBytes: long.MaxValue / 2, maxStorageBytes: 0);
        using (var svc = new SerialCaptureService(options))
        {
            svc.Start();
            svc.Enqueue(DataDirection.SerialToNet, "x\n"u8.ToArray());
            for (int i = 0; i < 100 && svc.State != CaptureState.DiskShortage; i++)
                await Task.Delay(50);
            Assert.Equal(CaptureState.DiskShortage, svc.State);
            Assert.True(svc.DroppedBlocks > 0);
        }
        // 旧数据已被先淘汰（保留策略清理先行，而不是直接放弃）
        using var verify = new ReplaySegmentStore(_dir, recover: false);
        Assert.Empty(verify.Read(0, long.MaxValue));
    }

    [Fact]
    public void ConfigLoad_MigratesLegacyKeywordsToRules()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sb-config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
        {
          "General": {
            "ReplayKeywords": "ERROR, WARN ,Kernel panic",
            "ReplayApiPort": 80,
            "ReplayApiRemote": true
          },
          "Mappings": []
        }
        """);
        try
        {
            var store = new ConfigStore(path);
            var settings = store.Load();
            Assert.Equal(["ERROR", "WARN", "Kernel panic"],
                settings.General.ReplayRules.Select(r => r.Pattern));
            Assert.All(settings.General.ReplayRules, r => Assert.False(r.IsRegex));
            Assert.True(settings.General.ReplayRules.All(r => r.Enabled));
            Assert.Equal("", settings.General.ReplayKeywords);   // 迁移后清空，避免重复迁移
            Assert.Equal(8765, settings.General.ReplayApiPort);  // 越界端口回落默认
            Assert.True(settings.General.ReplayApiRemote);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void ConfigLoad_RuleListSanitized()
    {
        var path = Path.Combine(Path.GetTempPath(), $"sb-config-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
        {
          "General": {
            "ReplayRules": [
              { "Pattern": "dup", "Color": "red" },
              { "Pattern": "dup", "Enabled": false },
              { "Pattern": "  ", "Enabled": true },
              { "Pattern": "ok\\d+", "IsRegex": true, "Color": "#A6E3A1" }
            ]
          },
          "Mappings": []
        }
        """);
        try
        {
            var store = new ConfigStore(path);
            var settings = store.Load();
            var rules = settings.General.ReplayRules;
            Assert.Equal(2, rules.Count);                       // 空白与重复被清理
            Assert.Equal("dup", rules[0].Pattern);
            Assert.Equal("#F38BA8", rules[0].Color);            // 非法颜色回落默认
            Assert.Equal("ok\\d+", rules[1].Pattern);
            Assert.True(rules[1].IsRegex);
            Assert.Equal("#A6E3A1", rules[1].Color);
        }
        finally { File.Delete(path); }
    }
}
