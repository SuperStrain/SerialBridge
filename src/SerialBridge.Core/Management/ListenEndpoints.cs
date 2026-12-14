using SerialBridge.Core.Models;

namespace SerialBridge.Core.Management;

/// <summary>
/// 监听端点冲突判定：串口映射（ListenIp:ListenPort）与历史日志 HTTP 服务
/// （配置端口 + 局域网/本机回环）使用同一套语义，避免两处实现漂移。
/// </summary>
public static class ListenEndpoints
{
    /// <summary>历史服务的实际绑定范围：局域网访问开启 = 全部网卡（0.0.0.0），关闭 = 仅回环。</summary>
    public const string WildcardIp = "0.0.0.0";
    public const string LoopbackIp = "127.0.0.1";

    public static string HistoryBindIp(bool remoteAccess) => remoteAccess ? WildcardIp : LoopbackIp;

    /// <summary>两个监听端点是否会在 TCP 层面冲突：端口相同且任一为通配，
    /// 或地址相同（大小写不敏感）。指定网卡 IP 与回环互不冲突。</summary>
    public static bool Conflicts(string? ipA, int portA, string? ipB, int portB)
    {
        if (portA != portB) return false;
        var a = Normalize(ipA);
        var b = Normalize(ipB);
        if (a == b) return true;
        return a == WildcardIp || b == WildcardIp;
    }

    /// <summary>已保存的串口映射中与历史服务端点冲突的第一个映射（按保存顺序，即升级前的原有端点优先）。</summary>
    public static MappingConfig? FindHistoryConflict(IEnumerable<MappingConfig> mappings,
        int historyPort, bool historyRemoteAccess, Guid? exceptId = null)
    {
        var histIp = HistoryBindIp(historyRemoteAccess);
        foreach (var m in mappings)
        {
            if (exceptId is { } id && m.Id == id) continue;
            if (Conflicts(m.ListenIp, m.ListenPort, histIp, historyPort)) return m;
        }
        return null;
    }

    private static string Normalize(string? ip) =>
        string.IsNullOrWhiteSpace(ip) ? WildcardIp : ip.Trim();
}
