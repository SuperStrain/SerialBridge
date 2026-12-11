namespace SerialBridge.Core.Models;

/// <summary>一条异常关键字规则（全局共用，随设置持久化）。</summary>
public sealed class ReplayRule
{
    /// <summary>匹配内容：普通字符串或正则表达式。</summary>
    public string Pattern { get; set; } = "";

    /// <summary>true = 按 .NET 正则匹配；false = 普通字符串包含。</summary>
    public bool IsRegex { get; set; }

    /// <summary>禁用的规则不参与匹配，但仍保留配置。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>正文高亮与时间轴标记颜色（#RRGGBB）。</summary>
    public string Color { get; set; } = "#F38BA8";

    public ReplayRule Clone() => new() { Pattern = Pattern, IsRegex = IsRegex, Enabled = Enabled, Color = Color };
}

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

    /// <summary>历史日志 API 远程访问：默认关闭（仅本机回环可访问）。
    /// 显式启用后监听所有网卡，仍必须携带令牌认证。</summary>
    public bool ReplayApiRemote { get; set; }

    /// <summary>旧版逗号分隔异常关键字，仅用于向 ReplayRules 迁移。</summary>
    public string ReplayKeywords { get; set; } = "";

    /// <summary>异常关键字规则（全局共用）。</summary>
    public List<ReplayRule> ReplayRules { get; set; } = CreateDefaultReplayRules();

    public static List<ReplayRule> CreateDefaultReplayRules() =>
    [
        new() { Pattern = "ERROR", Color = "#F38BA8" },
        new() { Pattern = "WARN", Color = "#F9E2AF" },
        new() { Pattern = "Kernel panic", Color = "#F38BA8" },
        new() { Pattern = "failed", Color = "#FAB387" },
        new() { Pattern = "OOM", Color = "#F5C2E7" },
        new() { Pattern = "Segmentation fault", Color = "#F38BA8" },
    ];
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
