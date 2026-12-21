using System.IO;
using System.Threading;
using System.Threading.Tasks;
using SerialBridge.Core.Bridge;
using SerialBridge.Core.Capture;
using SerialBridge.Core.Config;
using SerialBridge.Core.Logging;
using SerialBridge.Core.History;
using SerialBridge.Core.Management;
using SerialBridge.Core.Models;
using SerialBridge.Core.Tcp;

namespace SerialBridge.App.Services;

/// <summary>
/// 全局服务容器（应用规模小，采用显式单例而非依赖注入框架）。
/// </summary>
public static class AppServices
{
    public const string GitHubUrl = "https://github.com/SuperStrain/SerialBridge";

    /// <summary>程序集版本（x.y.z），界面展示用，避免多处硬编码。</summary>
    public static string AppVersion =>
        System.Reflection.Assembly.GetExecutingAssembly().GetName().Version is { } v
            ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.0.0";

    private static readonly object _saveGate = new();
    private static readonly object _shutdownGate = new();
    private static Task? _shutdownTask;
    private static LanDiscoverySwitch? _discoverySwitch;
    private static ReplayHistoryServer? _historyServer;

    /// <summary>历史服务因与已保存映射端点冲突而未启动时的原因（null = 无冲突）。</summary>
    public static string? HistoryBlockedReason { get; private set; }
    /// <summary>持有冲突端点优先权的映射 Id（编辑该映射时允许保持其原有端口）。</summary>
    public static Guid? HistoryBlockedMappingId { get; private set; }
    /// <summary>历史服务是否已完成监听绑定（异步绑定重试成功后为 true）。</summary>
    public static bool HistoryServerBound => _historyServer?.IsBound == true;
    /// <summary>历史服务绑定最终失败的原因（重试耗尽；null = 未失败）。</summary>
    public static string? HistoryServerBindError => _historyServer?.BindError;
    /// <summary>历史服务实际运行端口（构造时使用的值，区别于设置中可能尚未生效的待生效端口）。</summary>
    public static int? HistoryActualPort { get; private set; }
    /// <summary>历史服务实际远程访问设置（同上，区别于待生效配置）。</summary>
    public static bool? HistoryActualRemote { get; private set; }

    public static AppSettings Settings { get; private set; } = new();
    public static ConfigStore ConfigStore { get; private set; } = new();
    public static MappingManager Manager { get; private set; } = new();
    public static IpBlacklistService Blacklist { get; private set; } = new();
    public static RemoteConnectionManager Remotes { get; private set; } = new();
    public static LanDiscoveryResponder? Discovery { get; private set; }

    private static bool _initialized;

    public static void Initialize()
    {
        if (_initialized) return;
        LogService.Initialize();
        try
        {
            ClientHistoryStore.ConfigureShared(Path.Combine(LogService.AppDataDir, "client-history.db"));
        }
        catch (Exception ex)
        {
            // History is optional for networking: failure must not stop normal bridging.
            LogX.Error("客户端历史数据库初始化失败，连接历史不可用：" + ex.Message, ex);
        }
        ConfigStore = new ConfigStore();
        Settings = ConfigStore.Load();
        Blacklist = new IpBlacklistService(Settings.IpBlacklist);
        Manager = new MappingManager(Blacklist);
        Remotes = new RemoteConnectionManager();
        Discovery = new LanDiscoveryResponder(() => Manager.Mappings
            .Where(m => m.Tcp.IsListening).Select(m => m.Config).ToArray(), Settings.DiscoveryDeviceId);
        _discoverySwitch = new LanDiscoverySwitch(
            Discovery.Start, Discovery.StopAsync,
            enabled =>
            {
                Settings.General.AllowLanDiscovery = enabled;
                SaveSettingsSafe();
            });
        if (Settings.General.AllowLanDiscovery)
        {
            try { Discovery.Start(); }
            catch (Exception ex) { LogX.Error("局域网发现服务启动失败：" + ex.Message, ex); }
        }
        try
        {
            if (ConfigStore.LoadFailed)
                throw new InvalidOperationException("配置加载失败，历史日志服务未启动。");
            if (string.IsNullOrWhiteSpace(Settings.General.ReplayApiToken))
            {
                Settings.General.ReplayApiToken = GeneralSettings.DefaultReplayApiToken;
                // 此时映射尚未恢复，直接保存已加载的配置，避免覆盖映射列表。
                ConfigStore.Save(Settings);
            }
            // 历史服务让位于已保存的串口映射：升级老用户可能存在与默认 8765
            // 冲突的映射端点（无论是否自动运行），原有映射端点优先。
            if (ListenEndpoints.FindHistoryConflict(Settings.Mappings,
                    Settings.General.ReplayApiPort, Settings.General.ReplayApiRemote) is { } conflict)
            {
                HistoryBlockedReason =
                    $"端口 {Settings.General.ReplayApiPort} 与映射「{conflict.Name}」" +
                    $"（{conflict.ListenIp}:{conflict.ListenPort}）冲突，历史日志服务未启动。";
                HistoryBlockedMappingId = conflict.Id;
                LogX.Warn("历史日志服务未启动：" + HistoryBlockedReason + " 调整端口后重启应用生效。");
            }
            else
            {
                HistoryBlockedReason = null;
                HistoryBlockedMappingId = null;
                _historyServer = new ReplayHistoryServer(Settings.General.ReplayApiPort, Settings.General.ReplayApiToken,
                    Settings.General.ReplayApiRemote);
                HistoryActualPort = Settings.General.ReplayApiPort;
                HistoryActualRemote = Settings.General.ReplayApiRemote;
                _historyServer.Start();
            }
        }
        catch (Exception ex) { LogX.Warn("历史日志服务启动失败：" + ex.Message); }
        _initialized = true;

        StartupHelper.SetLaunchOnStartup(Settings.General.LaunchOnStartup);
        LogX.Info($"全局服务初始化完成（主题：{Settings.General.Theme}）");
    }

    /// <summary>更换历史日志服务的访问令牌：设置页“重新生成”后立即生效，旧令牌随即失效，
    /// 不需要重启应用。服务没有启动成功时没有可更换的对象。</summary>
    public static void UpdateReplayApiToken(string token) => _historyServer?.UpdateToken(token);

    /// <summary>
    /// 启动时恢复所有已保存的映射；其中勾选了“自动运行”且允许恢复的映射自动启动。
    /// </summary>
    /// <summary>清理不属于任何现存映射的孤儿回溯目录（后台执行，不阻塞启动）。
    /// 未引用目录按 7 天宽限期处理（见 SweepOrphanDirectories）；配置加载失败
    /// 时映射清单不可信（可能为空），直接跳过清扫以免误删历史。</summary>
    public static void SweepOrphanReplayDirectories()
    {
        if (ConfigStore.LoadFailed)
        {
            LogX.Warn("配置文件加载失败，本次跳过孤儿回溯目录清理（防止误删历史日志）。");
            return;
        }
        try
        {
            var liveIds = Settings.Mappings.Select(m => m.Id).ToHashSet();
            var defaultRoot = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SerialBridge", "captures");
            var roots = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { defaultRoot };
            foreach (var m in Settings.Mappings)
                if (!string.IsNullOrWhiteSpace(m.DataLog.Directory))
                    roots.Add(Path.Combine(m.DataLog.Directory, "SerialBridge-replay"));
            foreach (var root in roots)
            {
                var result = ReplaySegmentStore.SweepOrphanDirectories(root, liveIds);
                if (result.Marked > 0)
                    LogX.Info($"孤儿回溯目录新标记 {result.Marked} 个（7 天宽限期内保留）");
                if (result.Restored > 0)
                    LogX.Info($"回溯目录恢复映射引用，取消孤儿标记 {result.Restored} 个");
                if (result.Retained > 0)
                    LogX.Info($"跳过显式保留的回溯目录 {result.Retained} 个（旧版本用户选择保留，永久保留）");
                if (result.Removed > 0)
                    LogX.Info($"已清理孤儿回溯目录 {result.Removed} 个（宽限期已满）");
            }
        }
        catch (Exception ex) { LogX.Warn($"孤儿回溯目录清理失败：{ex.Message}"); }
    }

    public static async Task RestoreMappingsAsync()
    {
        foreach (var cfg in Settings.Mappings)
        {
            var rt = Manager.CreateMapping(cfg);
            if (Settings.General.RestoreMappingsOnStartup && cfg.AutoStart)
            {
                var error = await Manager.StartMappingAsync(rt);
                if (error is not null)
                    LogX.Warn($"映射「{cfg.Name}」自动启动失败：{error}");
            }
        }
        foreach (var cfg in Settings.RemoteConnections)
        {
            try
            {
                var session = Remotes.Add(cfg);
                if (cfg.AutoConnectOnStartup)
                    _ = ConnectRemoteOnStartupAsync(session);
            }
            catch (Exception ex) { LogX.Warn("远程连接恢复失败：" + ex.Message); }
        }
        var count = Settings.Mappings.Count;
        if (count > 0)
            LogX.Info($"已恢复 {count} 条映射配置。");
    }

    private static async Task ConnectRemoteOnStartupAsync(RemoteTcpSession session)
    {
        try { await Remotes.ConnectAsync(session); }
        catch (Exception ex) { LogX.Warn("远程设备自动连接失败：" + ex.Message); }
    }

    public static Task SetLanDiscoveryEnabledAsync(bool enabled) =>
        _discoverySwitch?.SetEnabledAsync(enabled) ?? Task.CompletedTask;

    private static void PersistBlacklist(IReadOnlyList<BlockedIpEntry> entries)
    {
        lock (_saveGate)
        {
            if (ConfigStore.LoadFailed)
                throw new InvalidOperationException("原配置加载失败，禁止修改黑名单以保护配置文件。");
            var prior = Settings.IpBlacklist;
            Settings.IpBlacklist = entries.ToList();
            try { SaveSettings(); }
            catch { Settings.IpBlacklist = prior; throw; }
        }
    }

    public static bool BlockIp(string ip, string remark, string source)
    {
        var added = Blacklist.Add(ip, remark, source, PersistBlacklist, Manager.DisconnectIp);
        if (added) LogX.Warn($"已加入全局 IP 黑名单：{ip}（来源：{source}）");
        return added;
    }

    public static bool UnblockIp(string ip)
    {
        var removed = Blacklist.Remove(ip, PersistBlacklist);
        if (removed) LogX.Info($"已从全局 IP 黑名单移除：{ip}");
        return removed;
    }

    public static bool UpdateBlockedIpRemark(string ip, string remark)
    {
        var updated = Blacklist.UpdateRemark(ip, remark, PersistBlacklist);
        if (updated) LogX.Info($"已更新黑名单备注：{ip}");
        return updated;
    }

    /// <summary>保存全部配置（映射列表 + 偏好）。</summary>
    public static void SaveSettings()
    {
        lock (_saveGate)
        {
            Settings.Mappings = Manager.Mappings.Select(m => m.Config).ToList();
            Settings.RemoteConnections = Remotes.Sessions.Select(s => s.Config).ToList();
            ConfigStore.Save(Settings);
        }
    }

    /// <summary>静默保存（失败只记日志，不打断 UI 操作）。</summary>
    public static void SaveSettingsSafe()
    {
        try
        {
            SaveSettings();
        }
        catch (Exception ex)
        {
            LogX.Error("配置自动保存失败：" + ex.Message, ex);
        }
    }

    /// <summary>退出前的清理：停所有映射、保存配置、刷新日志。</summary>
    public static Task ShutdownAsync()
    {
        lock (_shutdownGate)
        {
            // 拒绝第二实例时尚未加载配置，不能把默认值写回用户配置。
            if (!_initialized) return Task.CompletedTask;

            // OnExit 也可能被 WPF/安装器直接调用。清理从线程池启动，
            // 所有嵌套 StopAsync 的 await 都不依赖即将停止的 UI 消息循环。
            return _shutdownTask ??= Task.Run(ShutdownCoreAsync);
        }
    }

    private static async Task ShutdownCoreAsync()
    {
        try
        {
            // Save before disposal to preserve remote configurations. A failed
            // save (or stop) must not prevent the remaining cleanup stages.
            await ShutdownCleanup.RunAsync(
                SaveSettings,
                async () =>
                {
                    if (_historyServer is not null) await _historyServer.DisposeAsync();
                    if (_discoverySwitch is not null) await _discoverySwitch.StopForShutdownAsync();
                    if (Discovery is not null) await Discovery.DisposeAsync();
                },
                () => Remotes.DisposeAsync().AsTask(),
                () => Manager.StopAllAsync(),
                ex => LogX.Error("退出清理异常：" + ex.Message, ex));
        }
        finally
        {
            if (ClientHistoryStore.Shared is { } history)
            {
                try { await history.DisposeAsync(); }
                catch (Exception ex) { LogX.Error("客户端历史数据库退出清理失败：" + ex.Message, ex); }
            }
            LogService.Shutdown();
        }
    }
}

/// <summary>防止多开（命名互斥体）。</summary>
public static class SingleInstanceGuard
{
    private const string MutexName = "Global\\SerialBridge.SingleInstance";
    private static Mutex? _mutex;

    public static bool TryAcquire(out IDisposable release)
    {
        _mutex = new Mutex(true, MutexName, out var createdNew);
        release = new Releaser(_mutex, createdNew);
        return createdNew;
    }

    private sealed class Releaser(Mutex mutex, bool owned) : IDisposable
    {
        public void Dispose()
        {
            if (owned) { try { mutex.ReleaseMutex(); } catch { } }
            mutex.Dispose();
        }
    }
}
