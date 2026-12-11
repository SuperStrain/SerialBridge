using System.IO;
using System.IO.Ports;
using System.Text.Json;
using System.Text.Json.Serialization;
using SerialBridge.Core.Logging;
using SerialBridge.Core.Models;

namespace SerialBridge.Core.Config;

/// <summary>
/// 配置持久化：JSON 存于 %AppData%\SerialBridge\config.json（与程序目录分离，
/// 升级/重装不会丢失配置）。写入采用“临时文件 + 原子替换”，加载失败时自动备份损坏文件。
/// </summary>
public sealed class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _path;

    /// <summary>上次加载是否失败（失败时禁止保存，防止默认配置覆盖用户的原始文件）。</summary>
    public bool LoadFailed { get; private set; }

    public ConfigStore(string? pathOverride = null)
    {
        _path = pathOverride ?? LogService.ConfigFilePath;
    }

    public AppSettings Load()
    {
        try
        {
            if (!File.Exists(_path))
            {
                LogX.Info("配置文件不存在，使用默认配置。");
                return new AppSettings();
            }
            var json = File.ReadAllText(_path);
            var settings = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            if (settings is null) throw new InvalidDataException("配置内容为空");
            Sanitize(settings);
            LogX.Info($"已加载配置：{settings.Mappings.Count} 条映射。");
            return settings;
        }
        catch (Exception ex)
        {
            LoadFailed = true;
            LogX.Error($"配置文件加载失败：{ex.Message}，已备份损坏文件并使用默认配置。", ex);
            try
            {
                if (File.Exists(_path))
                    File.Copy(_path, _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss"), overwrite: true);
            }
            catch { }
            return new AppSettings();
        }
    }

    public void Save(AppSettings settings)
    {
        if (LoadFailed)
        {
            LogX.Warn("配置上次加载失败，已跳过保存以保护原始配置文件。请修复或删除该文件后重启。");
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            settings.Version = AppSettings.CurrentVersion;
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(settings, JsonOptions));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex)
        {
            LogX.Error($"配置保存失败：{ex.Message}", ex);
            throw;
        }
    }

    /// <summary>对加载的数据做基本合法性修复。</summary>
    private static void Sanitize(AppSettings s)
    {
        s.General ??= new GeneralSettings();
        s.General.LogRetentionDays = Math.Clamp(s.General.LogRetentionDays, 1, 365);
        s.IpBlacklist ??= new List<BlockedIpEntry>();
        var blacklistSeen = new HashSet<string>(StringComparer.Ordinal);
        s.IpBlacklist = s.IpBlacklist.Where(entry => entry is not null &&
            SerialBridge.Core.Management.IpBlacklistService.TryNormalize(entry.IpAddress, out _) )
            .Select(entry =>
            {
                SerialBridge.Core.Management.IpBlacklistService.TryNormalize(entry.IpAddress, out var ip);
                entry.IpAddress = ip;
                entry.Remark = (entry.Remark ?? "").Trim();
                entry.Source ??= "";
                return entry;
            })
            .Where(entry => blacklistSeen.Add(entry.IpAddress)).Take(1000).ToList();
        s.CommandPresets ??= new List<CommandPreset>();
        s.CommandPresets = s.CommandPresets.Where(p => p is not null).Take(200).ToList();
        foreach (var p in s.CommandPresets)
        {
            if (p.Id == Guid.Empty) p.Id = Guid.NewGuid();
            p.Name = string.IsNullOrWhiteSpace(p.Name) ? "未命名命令" : p.Name.Trim();
            p.Steps ??= new List<CommandStep>();
            p.Steps = p.Steps.Where(step => step is not null).Take(100).ToList();
            foreach (var step in p.Steps)
            {
                step.Format = NormalizeFormat(step.Format);
                step.Ending = NormalizeEnding(step.Ending, step.Format);
            }
        }
        s.RemoteConnections ??= new List<RemoteConnectionConfig>();
        s.DiscoveryDeviceId = s.DiscoveryDeviceId == Guid.Empty ? Guid.NewGuid() : s.DiscoveryDeviceId;
        var remoteIds = new HashSet<Guid>();
        s.RemoteConnections = s.RemoteConnections.Where(c => c is not null).Take(200).ToList();
        foreach (var c in s.RemoteConnections)
        {
            if (c.Id == Guid.Empty || !remoteIds.Add(c.Id)) c.Id = Guid.NewGuid();
            c.Name = string.IsNullOrWhiteSpace(c.Name) ? "远程设备" : c.Name.Trim();
            c.Host = string.IsNullOrWhiteSpace(c.Host) ? "127.0.0.1" : c.Host.Trim();
            if (c.Port is < 1 or > 65535) c.Port = 9001;
        }
        s.Mappings ??= new List<MappingConfig>();
        var seenIds = new HashSet<Guid>();
        var usedPorts = new HashSet<int>();
        foreach (var m in s.Mappings.ToList())
        {
            if (m.Id == Guid.Empty || !seenIds.Add(m.Id)) m.Id = Guid.NewGuid();
            m.Name = string.IsNullOrWhiteSpace(m.Name) ? "新映射" : m.Name.Trim();
            if (m.ListenPort is < 1 or > 65535) m.ListenPort = 9001;
            if (m.MaxClients < 1) m.MaxClients = 1;
            if (m.ReconnectIntervalMs < 500) m.ReconnectIntervalMs = 3000;
            if (string.IsNullOrWhiteSpace(m.PortName) || !m.PortName.ToUpperInvariant().StartsWith("COM"))
                m.PortName = "COM3";
            if (string.IsNullOrWhiteSpace(m.ListenIp)) m.ListenIp = "0.0.0.0";
            m.DataLog ??= new DataLogConfig();
            m.DataLog.RetentionDays = Math.Clamp(m.DataLog.RetentionDays, 7, 365);
            m.DataLog.MaxFileMB = Math.Clamp(m.DataLog.MaxFileMB, 10, 500);
            m.DataLog.RetentionSeconds = Math.Clamp(m.DataLog.RetentionSeconds, 1, 365 * 86400);
            m.DataLog.MaxStorageMB = Math.Clamp(m.DataLog.MaxStorageMB, 64, 102400);
            if (!usedPorts.Add(m.ListenPort))
                m.ListenPort = FindFreePort(usedPorts); // 防止配置里端口重复导致启动互斥
        }
        SanitizeReplayRules(s.General);
        s.General.ReplayApiPort = s.General.ReplayApiPort is < 1024 or > 65535 ? 8765 : s.General.ReplayApiPort;
    }

    /// <summary>异常规则合法性修复，并把旧版逗号分隔关键字迁移为规则列表。</summary>
    private static void SanitizeReplayRules(GeneralSettings general)
    {
        if (!string.IsNullOrWhiteSpace(general.ReplayKeywords))
        {
            // 旧版本只有逗号分隔的普通字符串关键字；迁移后清空旧字段避免重复迁移。
            general.ReplayRules = general.ReplayKeywords
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(pattern => new ReplayRule { Pattern = pattern }).ToList();
            general.ReplayKeywords = "";
        }
        general.ReplayRules ??= GeneralSettings.CreateDefaultReplayRules();
        var seenPatterns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        general.ReplayRules = general.ReplayRules.Where(r => r is not null)
            .Where(r => !string.IsNullOrWhiteSpace(r.Pattern))
            .Where(r => seenPatterns.Add(r.Pattern.Trim()))
            .Take(100).ToList();
        foreach (var r in general.ReplayRules)
        {
            r.Pattern = r.Pattern.Trim();
            if (r.Color?.Length != 7 || r.Color[0] != '#' ||
                !Uri.IsHexDigit(r.Color[1]) || !Uri.IsHexDigit(r.Color[2]) || !Uri.IsHexDigit(r.Color[3]) ||
                !Uri.IsHexDigit(r.Color[4]) || !Uri.IsHexDigit(r.Color[5]) || !Uri.IsHexDigit(r.Color[6]))
                r.Color = "#F38BA8";
        }
    }

    /// <summary>格式归一化：仅接受 Text/Hex（大小写不敏感），其余视为 Text。</summary>
    private static string NormalizeFormat(string? format) =>
        string.Equals(format?.Trim(), "Hex", StringComparison.OrdinalIgnoreCase) ? "Hex" : "Text";

    /// <summary>换行归一化：大小写不敏感映射到 None/CR/LF/CRLF；HEX 步骤固定 None（编码器要求）。
    /// null 与空串原先被编码器视为不追加换行，归一化为 None 保留该语义。</summary>
    private static string NormalizeEnding(string? ending, string format)
    {
        if (format == "Hex") return "None";
        return ending?.Trim().ToUpperInvariant() switch
        {
            "NONE" or "" or null => "None",
            "CR" => "CR",
            "LF" => "LF",
            "CRLF" => "CRLF",
            _ => "CR",   // 串口控制台的回车标准
        };
    }

    private static int FindFreePort(HashSet<int> used)
    {
        for (var p = 9001; p < 65535; p++)
            if (used.Add(p)) return p;
        return 40000;
    }
}

/// <summary>串口枚举工具。</summary>
public static class SerialPortInfo
{
    /// <summary>枚举系统当前可用的串口名（COM1、COM7……），排序输出。</summary>
    public static List<string> GetPortNames()
    {
        try
        {
            return SerialPort.GetPortNames()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch
        {
            return new List<string>();
        }
    }
}
