namespace SerialBridge.Core.Models;

public enum DataLogFormat { Text, Hex }
public enum DataLogTextEncoding { Utf8, Gbk }

/// <summary>串口日志（数据落盘）配置。</summary>
public sealed class DataLogConfig
{
    public const int DefaultMaxStorageMB = 60;
    public const int MinStorageMB = 60;
    public const int MaxAllowedStorageMB = 102400;

    /// <summary>是否启用（启用时必须已选择存储目录）。</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>用户选择的存储目录（开启开关时弹出选择）。</summary>
    public string Directory { get; set; } = "";

    /// <summary>记录格式：Text（Xshell 式正文，仅设备输出）或 Hex（双向带标记）。</summary>
    public DataLogFormat Format { get; set; } = DataLogFormat.Text;

    /// <summary>文本模式的设备字节解码方式：Utf8（原样零损失）或 Gbk（老设备）。</summary>
    public DataLogTextEncoding TextEncoding { get; set; } = DataLogTextEncoding.Utf8;

    /// <summary>日志保留天数（仅旧版文本日志路径使用，回溯路径无时间限制）。</summary>
    public int RetentionDays { get; set; } = 30;
    /// <summary>存储容量上限（MB）：超限按最旧优先淘汰，无时间限制。</summary>
    public int MaxStorageMB { get; set; } = DefaultMaxStorageMB;

    public string ReplayDirectory(Guid mappingId) => System.IO.Path.Combine(
        string.IsNullOrWhiteSpace(Directory) ? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SerialBridge", "captures") : System.IO.Path.Combine(Directory, "SerialBridge-replay"),
        mappingId.ToString("N"));

    /// <summary>单文件大小上限（MB），超限同日分卷。</summary>
    public int MaxFileMB { get; set; } = 50;

    public DataLogConfig Clone() => (DataLogConfig)MemberwiseClone();
}
