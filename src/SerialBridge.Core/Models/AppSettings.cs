namespace SerialBridge.Core.Models;

/// <summary>软件全局设置（与映射配置一同持久化）。</summary>
public sealed class GeneralSettings
{
    /// <summary>"Light" / "Dark" / "Auto"（跟随系统）。</summary>
    public string Theme { get; set; } = "Light";

    public bool LaunchOnStartup { get; set; }

    public bool RestoreMappingsOnStartup { get; set; } = true;

    public bool MinimizeToTray { get; set; } = true;

    /// <summary>true = 点击关闭按钮隐藏到托盘；false = 直接退出。</summary>
    public bool CloseToTray { get; set; }

    public int LogRetentionDays { get; set; } = 30;

    /// <summary>自动检查更新（GitHub Releases）。</summary>
    public bool AutoCheckUpdates { get; set; } = true;

    /// <summary>串口终端底部快捷命令栏是否显示。</summary>
    public bool ShowCommandBar { get; set; } = true;

    /// <summary>Explicit opt-in for LAN discovery responses; defaults to false.</summary>
    public bool AllowLanDiscovery { get; set; }
    public int ReplayApiPort { get; set; } = 8765;
    public string ReplayApiToken { get; set; } = "";

    /// <summary>History API 的默认访问令牌：serial-tcp-uart Skill 与应用保持同一默认值，
    /// 未在设置页重新生成时即生效。泄露或需要轮换时请使用“重新生成”（随机令牌）。</summary>
    public const string DefaultReplayApiToken = "sb-history-token";

    /// <summary>历史日志 API 局域网访问：默认开启（监听所有网卡），仍必须携带令牌认证；
    /// 关闭后仅本机回环可访问。</summary>
    public bool ReplayApiRemote { get; set; } = true;

}

/// <summary>A globally blocked remote IPv4 host.</summary>
public sealed class BlockedIpEntry
{
    public string IpAddress { get; set; } = "";
    public string Remark { get; set; } = "";
    public DateTime AddedAtUtc { get; set; }
    public string Source { get; set; } = "";
}

/// <summary>整个应用的持久化根对象。</summary>
public sealed class AppSettings
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public List<MappingConfig> Mappings { get; set; } = new();

    public List<RemoteConnectionConfig> RemoteConnections { get; set; } = new();

    public Guid DiscoveryDeviceId { get; set; } = Guid.NewGuid();

    public GeneralSettings General { get; set; } = new();

    public List<BlockedIpEntry> IpBlacklist { get; set; } = new();

    /// <summary>Shared, user-defined serial command shortcuts and macros.</summary>
    public List<CommandPreset> CommandPresets { get; set; } = new();
}
