using SerialBridge.Core.Bridge;
using SerialBridge.Core.Logging;
using SerialBridge.Core.History;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Management;

/// <summary>
/// 映射管理器：持有全部映射运行时，负责创建/修改/删除、启动/停止
/// 以及串口与 TCP 端口的互斥检查（同一物理串口、同一监听端点不允许被两条运行中的映射同时占用）。
/// </summary>
public sealed class MappingManager : IDisposable
{
    private readonly object _gate = new();
    private readonly IpBlacklistService? _blacklist;
    public MappingManager(IpBlacklistService? blacklist = null) => _blacklist = blacklist;

    public int DisconnectIp(System.Net.IPAddress ip) =>
        Mappings.Sum(mapping => mapping.Tcp.DisconnectIp(ip));
    private readonly List<MappingRuntime> _mappings = new();

    /// <summary>映射列表变化（后台或 UI 线程触发，取决于调用线程）。</summary>
    public event Action? MappingsChanged;

    public IReadOnlyList<MappingRuntime> Mappings { get { lock (_gate) return _mappings.ToArray(); } }

    public int RunningCount { get { lock (_gate) return _mappings.Count(m => m.IsRunning); } }

    public long TotalRxBytes { get { lock (_gate) return _mappings.Sum(m => m.SerialRxBytes); } }
    public long TotalTxBytes { get { lock (_gate) return _mappings.Sum(m => m.SerialTxBytes); } }

    /// <summary>
    /// Saving a NEW configuration reserves its COM and TCP endpoint even when
    /// other mappings are stopped. Existing configurations remain compatible.
    /// </summary>
    public string? ValidateForSave(MappingConfig candidate, MappingRuntime? self = null)
        => ValidateConflict(candidate, self, includeStopped: true);

    /// <summary>
    /// Runtime admission uses only running mappings. Legacy alternate mappings
    /// that share a COM port remain usable when the other mapping is stopped.
    /// </summary>
    public string? ValidateNew(MappingConfig candidate, MappingRuntime? self = null)
        => ValidateConflict(candidate, self, includeStopped: false);

    private string? ValidateConflict(MappingConfig candidate, MappingRuntime? self,
        bool includeStopped)
    {
        lock (_gate)
        {
            foreach (var mapping in _mappings)
            {
                if (ReferenceEquals(mapping, self) ||
                    (!includeStopped && !mapping.IsRunning)) continue;
                var other = mapping.Config;
                if (string.Equals(other.PortName, candidate.PortName,
                    StringComparison.OrdinalIgnoreCase))
                    return $"COM 串口 {candidate.PortName} 已被映射「{other.Name}」占用。";
                if (other.ListenPort == candidate.ListenPort &&
                    (string.Equals(other.ListenIp, candidate.ListenIp,
                         StringComparison.OrdinalIgnoreCase) ||
                     other.ListenIp == "0.0.0.0" || candidate.ListenIp == "0.0.0.0"))
                    return $"TCP 端口 {candidate.ListenPort} 已被映射「{other.Name}」占用。";
            }
        }
        if (candidate.ListenPort is < 1 or > 65535)
            return "TCP 端口必须在 1–65535 之间。";
        return null;
    }

    public MappingRuntime CreateMapping(MappingConfig config)
    {
        var rt = new MappingRuntime(config, blacklist: _blacklist);
        lock (_gate) _mappings.Add(rt);
        LogX.Info($"已创建映射「{config.Name}」：{config.PortName} ↔ {config.ListenIp}:{config.ListenPort}");
        MappingsChanged?.Invoke();
        return rt;
    }

    /// <summary>用编辑后的配置替换映射（映射运行中则先停止）。返回校验错误，null 表示成功。</summary>
    public async Task<string?> ReplaceMappingAsync(MappingRuntime rt, MappingConfig newConfig)
    {
        if (rt.IsRemoving) return "映射正在删除。";
        var error = ValidateNew(newConfig, rt);
        if (error is not null) return error;

        var wasRunning = rt.IsRunning;
        if (wasRunning) await rt.StopAsync();
        lock (rt.ReplayLifecycleGate)
        {
            if (rt.IsRemoving) return "映射正在删除。";
            rt.Config.CopyFrom(newConfig);
        }
        LogX.Info($"映射「{rt.Config.Name}」配置已更新");
        MappingsChanged?.Invoke();
        return null;
    }

    public async Task<string?> StartMappingAsync(MappingRuntime rt)
    {
        if (rt.IsRemoving) return "映射正在删除。";
        var error = ValidateNew(rt.Config, rt);
        if (error is not null) return error;
        await rt.StartAsync();
        if (rt.IsRemoving) return "映射正在删除。";
        return rt.State == MappingState.Faulted ? rt.FaultMessage : null;
    }

    public async Task StopMappingAsync(MappingRuntime rt) => await rt.StopAsync();

    public async Task StartAllAsync()
    {
        foreach (var rt in Mappings)
            await StartMappingAsync(rt);
    }

    public async Task StopAllAsync()
    {
        foreach (var rt in Mappings)
            await rt.StopAsync();
    }

    public async Task RemoveMappingAsync(MappingRuntime rt)
    {
        if (!rt.TryBeginRemoval())
            throw new InvalidOperationException("映射正在删除或已删除。");
        try
        {
            await rt.StopAsync();
            // StopAsync may time out while a serial or capture writer still owns resources.
            if (rt.State != MappingState.Stopped || rt.Capture is { WriterCompleted: false })
                throw new InvalidOperationException("映射或日志采集尚未完全停止，请稍后重试。");

            // Always remove the mapping's replay directory, even if recording is disabled.
            // The removal flag prevents new store opens/restarts during cleanup.
            var directory = rt.Config.DataLog.ReplayDirectory(rt.Config.Id);
            await Task.Run(() =>
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                    LogX.Info($"已删除映射历史日志：{directory}");
                }
                catch (DirectoryNotFoundException) when (!Directory.Exists(directory))
                {
                    // A mapping may never have recorded any logs.
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"回溯日志清理失败（{directory}）：{ex.Message}。请释放文件占用或检查权限后重试。", ex);
                }
            });

            // Keep the stopped runtime retryable if either history deletion fails.
            if (ClientHistoryStore.Shared is { } history)
                await history.DeleteMappingAsync(rt.Config.Id);
            await rt.DisposeAsync();
            lock (_gate) _mappings.Remove(rt);
        }
        catch
        {
            rt.CancelRemoval();
            throw;
        }
        LogX.Info($"已删除映射「{rt.Config.Name}」");
        MappingsChanged?.Invoke();
    }

    /// <summary>删除所有映射（用于配置整体重置）。</summary>
    public async Task ClearAsync()
    {
        var all = Mappings;
        foreach (var rt in all) await RemoveMappingAsync(rt);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var rt in _mappings) rt.DisposeAsync().AsTask().Wait(TimeSpan.FromSeconds(3));
            _mappings.Clear();
        }
    }
}
